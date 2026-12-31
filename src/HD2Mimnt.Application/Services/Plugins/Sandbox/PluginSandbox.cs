using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using HD2Mimnt.Core.Interfaces;

namespace HD2Mimnt.Application.Services;

/// <summary>OS 级插件沙箱：把策略翻译为平台隔离并启动宿主进程。</summary>
public interface IPluginSandbox
{
    /// <summary>当前平台与策略下可用的隔离方式（不启动进程）。</summary>
    PluginSandboxStatus Probe(PluginSandboxPolicy policy);

    /// <summary>
    /// 启动前准备：创建隔离身份、授予必要目录/管道权限。
    /// 失败时返回 <see cref="PluginSandboxKind.None"/> 并在 Reason 说明原因，调用方按普通进程降级启动。
    /// </summary>
    PluginSandboxLaunch Prepare(PluginSandboxPolicy policy, string pipeName, string? ipcDirectory);

    /// <summary>按启动计划拉起宿主进程；隔离启动失败时抛出 <see cref="PluginSandboxLaunchException"/>。</summary>
    Process Start(
        PluginSandboxLaunch launch,
        string executablePath,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        string workingDirectory);
}

/// <summary>一次宿主启动的沙箱准备结果，持有平台资源（SID、Job Object 等）并在释放时清理。</summary>
public sealed class PluginSandboxLaunch : IDisposable
{
    private Action? _cleanup;
    private bool _disposed;

    public required PluginSandboxPolicy Policy { get; init; }

    public required PluginSandboxStatus Status { get; init; }

    /// <summary>Windows 下供命名管道服务端使用的安全描述符（授予 AppContainer SID 访问权）。</summary>
    public PipeSecurity? PipeSecurity { get; init; }

    /// <summary>平台私有状态（AppContainer SID/Job 句柄等）。</summary>
    public object? PlatformState { get; init; }

    public Action? Cleanup
    {
        get => _cleanup;
        init => _cleanup = value;
    }

    private Action? _attachedCleanup;

    /// <summary>追加释放时执行的清理动作（如宿主进程的 Job 句柄），与构造时的 Cleanup 一同执行。</summary>
    public void AttachCleanup(Action cleanup)
    {
        if (_disposed)
        {
            try { cleanup(); } catch { }
            return;
        }
        _attachedCleanup += cleanup;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cleanup?.Invoke(); } catch { /* 清理失败不影响主流程 */ }
        try { _attachedCleanup?.Invoke(); } catch { /* 清理失败不影响主流程 */ }
    }
}

public sealed class PluginSandboxLaunchException : Exception
{
    public PluginSandboxLaunchException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>
/// 跨平台沙箱门面：Windows 使用 AppContainer + Job Object，Linux 使用 bubblewrap 命名空间隔离；
/// 其它平台或关闭沙箱时按普通进程启动并如实报告未隔离。
/// </summary>
public sealed class PluginSandbox : IPluginSandbox
{
    private readonly WindowsAppContainerSandbox _windows = new();
    private readonly LinuxBubblewrapSandbox _linux = new();

    /// <summary>Linux 上查找可用的 bwrap 可执行文件路径；非 Linux 或未安装返回 null。供启动期能力探测使用。</summary>
    public static string? FindBubblewrap()
        => OperatingSystem.IsLinux() ? LinuxBubblewrapSandbox.FindBubblewrap() : null;

    public PluginSandboxStatus Probe(PluginSandboxPolicy policy)
    {
        if (!policy.SandboxEnabled)
        {
            return PluginSandboxStatus.None("FullAccess 模式未启用 OS 沙箱");
        }

        if (OperatingSystem.IsWindows()) return _windows.Probe(policy);
        if (OperatingSystem.IsLinux()) return _linux.Probe(policy);
        return PluginSandboxStatus.None($"当前平台不支持 OS 沙箱：{RuntimeInformation.OSDescription}");
    }

    public PluginSandboxLaunch Prepare(PluginSandboxPolicy policy, string pipeName, string? ipcDirectory)
    {
        if (!policy.SandboxEnabled)
        {
            return new PluginSandboxLaunch { Policy = policy, Status = PluginSandboxStatus.None("FullAccess 模式未启用 OS 沙箱") };
        }

        if (OperatingSystem.IsWindows()) return _windows.Prepare(policy, pipeName);
        if (OperatingSystem.IsLinux()) return _linux.Prepare(policy, pipeName, ipcDirectory);

        return new PluginSandboxLaunch
        {
            Policy = policy,
            Status = PluginSandboxStatus.None($"当前平台不支持 OS 沙箱：{RuntimeInformation.OSDescription}")
        };
    }

    public Process Start(
        PluginSandboxLaunch launch,
        string executablePath,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        string workingDirectory)
    {
        if (launch.Status.Kind == PluginSandboxKind.AppContainer && OperatingSystem.IsWindows())
        {
            return _windows.Start(launch, executablePath, arguments, environment, workingDirectory);
        }

        if (launch.Status.Kind == PluginSandboxKind.Bubblewrap && OperatingSystem.IsLinux())
        {
            return _linux.Start(launch, executablePath, arguments, environment, workingDirectory);
        }

        var plainProcess = StartPlain(executablePath, arguments, environment, workingDirectory);
        AttachKillOnCloseJob(plainProcess, launch);
        return plainProcess;
    }

    /// <summary>
    /// 未隔离/降级启动的宿主进程绑定到仅设置 KILL_ON_JOB_CLOSE 的 Job Object：
    /// 宿主停止（关闭 Job 句柄）或主程序退出时，插件派生的子进程一并终止，不会残留占用插件目录。
    /// 绑定失败不影响宿主启动，停止时仍由 <see cref="KillProcessTree"/> 兜底。
    /// </summary>
    public static void AttachKillOnCloseJob(Process process, PluginSandboxLaunch launch)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var job = WindowsAppContainerSandbox.TryCreateKillOnCloseJob(process);
            if (job is not null) launch.AttachCleanup(job.Dispose);
        }
        catch
        {
            // 绑定失败不影响宿主启动，停止时由进程树强杀兜底
        }
    }

    /// <summary>
    /// 终止进程及其全部后代进程。Windows 未隔离/降级路径没有 Job 约束，单杀宿主会留下插件派生的子进程；
    /// 统一走整树强杀，整树失败时退回单进程强杀。
    /// </summary>
    public static void KillProcessTree(Process? process)
    {
        if (process is null) return;
        try
        {
            if (process.HasExited) return;
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(); } catch { /* 进程可能已退出或无权限 */ }
        }
    }

    /// <summary>
    /// 普通进程启动（未隔离或降级路径）。环境变量不继承主进程：只注入运行所需的系统变量与调用方
    /// 显式给出的变量，避免把主进程环境里的令牌类变量原样带给未隔离的插件宿主。
    /// </summary>
    public static Process StartPlain(
        string executablePath,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        string workingDirectory,
        string? dataDirectory = null,
        string? tempDirectory = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment.Clear();
        foreach (var (key, value) in BuildPlainEnvironment(environment, dataDirectory, tempDirectory))
        {
            startInfo.Environment[key] = value;
        }

        return Process.Start(startInfo) ?? throw new PluginSandboxLaunchException("无法启动插件宿主进程");
    }

    /// <summary>与 AppContainer 路径保持一致的最小环境：系统目录、.NET 运行时、插件私有目录，最后叠加调用方变量。</summary>
    private static Dictionary<string, string> BuildPlainEnvironment(
        IReadOnlyDictionary<string, string> environment,
        string? dataDirectory,
        string? tempDirectory)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (OperatingSystem.IsWindows())
        {
            var systemRoot = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
            values["SystemRoot"] = systemRoot;
            values["windir"] = systemRoot;
            values["SystemDrive"] = Path.GetPathRoot(systemRoot)?.TrimEnd('\\') ?? "C:";
            values["PATHEXT"] = ".COM;.EXE;.BAT;.CMD";

            var paths = new List<string> { Path.Combine(systemRoot, "System32"), systemRoot };
            var dotnetRoot = WindowsAppContainerSandbox.TryGetDotNetRoot();
            if (!string.IsNullOrWhiteSpace(dotnetRoot))
            {
                values["DOTNET_ROOT"] = dotnetRoot;
                paths.Add(dotnetRoot);
            }

            values["PATH"] = string.Join(';', paths);
        }
        else
        {
            var path = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(path))
            {
                values["PATH"] = path;
            }
        }

        values["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        values["DOTNET_NOLOGO"] = "1";

        if (!string.IsNullOrWhiteSpace(tempDirectory))
        {
            values["TEMP"] = tempDirectory;
            values["TMP"] = tempDirectory;
        }

        if (!string.IsNullOrWhiteSpace(dataDirectory))
        {
            values["USERPROFILE"] = dataDirectory;
            values["LOCALAPPDATA"] = dataDirectory;
            values["APPDATA"] = dataDirectory;
        }

        foreach (var (key, value) in environment)
        {
            values[key] = value;
        }

        return values;
    }

    private const int ProcessQueryLimitedInformation = 0x1000;
    private const uint StillActive = 259;

    /// <summary>
    /// 读取由 <see cref="Process.GetProcessById"/> 获取的进程退出码。
    /// 这类进程对象没有持有创建时句柄，直接读 ExitCode 会抛异常，因此 Windows 下走 Win32 查询。
    /// </summary>
    internal static int? TryGetExitCode(Process process)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var handle = OpenProcess(ProcessQueryLimitedInformation, false, process.Id);
                if (handle == IntPtr.Zero) return null;
                try
                {
                    if (!GetExitCodeProcess(handle, out var code) || code == StillActive) return null;
                    return unchecked((int)code);
                }
                finally
                {
                    CloseHandle(handle);
                }
            }

            return process.HasExited ? process.ExitCode : null;
        }
        catch
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
