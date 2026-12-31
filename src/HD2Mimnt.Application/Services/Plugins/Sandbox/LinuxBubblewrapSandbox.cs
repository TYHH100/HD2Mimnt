using System.Diagnostics;
using System.Runtime.InteropServices;
using HD2Mimnt.Core.Interfaces;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// Linux bubblewrap（bwrap）沙箱实现：
/// - 用户/挂载/PID/IPC/UTS/cgroup 命名空间隔离，默认同时隔离网络（除非策略允许网络）；
/// - 系统目录、应用目录与插件安装目录只读挂载，仅插件私有数据目录与 IPC 目录可写；
/// - 私有 /tmp，清空环境变量后仅注入最小集合；
/// - 未安装 bwrap 时返回未隔离状态与原因，由调用方降级启动。
/// </summary>
internal sealed class LinuxBubblewrapSandbox
{
    private static readonly string[] SystemReadOnlyDirectories = ["/usr", "/etc"];
    private static readonly (string Link, string Target)[] MergedUsrLinks =
    [
        ("/bin", "usr/bin"),
        ("/sbin", "usr/sbin"),
        ("/lib", "usr/lib"),
        ("/lib64", "usr/lib64"),
        ("/lib32", "usr/lib32"),
    ];

    public PluginSandboxStatus Probe(PluginSandboxPolicy policy)
    {
        if (!OperatingSystem.IsLinux())
        {
            return PluginSandboxStatus.None("非 Linux 平台");
        }

        return FindBubblewrap() is null
            ? PluginSandboxStatus.None("未找到 bubblewrap（bwrap），请安装 bubblewrap 后重试")
            : PluginSandboxStatus.Bubblewrap();
    }

    public PluginSandboxLaunch Prepare(PluginSandboxPolicy policy, string pipeName, string? ipcDirectory)
    {
        if (!OperatingSystem.IsLinux())
        {
            return new PluginSandboxLaunch { Policy = policy, Status = PluginSandboxStatus.None("非 Linux 平台") };
        }

        var bwrap = FindBubblewrap();
        if (bwrap is null)
        {
            return new PluginSandboxLaunch
            {
                Policy = policy,
                Status = PluginSandboxStatus.None("未找到 bubblewrap（bwrap），请安装 bubblewrap 后重试")
            };
        }

        try
        {
            foreach (var directory in policy.ReadWriteDirectories)
            {
                Directory.CreateDirectory(directory);
            }

            if (!string.IsNullOrWhiteSpace(ipcDirectory))
            {
                Directory.CreateDirectory(ipcDirectory);
            }

            return new PluginSandboxLaunch
            {
                Policy = policy,
                Status = PluginSandboxStatus.Bubblewrap(),
                PlatformState = new BubblewrapState(bwrap, ipcDirectory)
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new PluginSandboxLaunch
            {
                Policy = policy,
                Status = PluginSandboxStatus.None($"bubblewrap 准备失败：{ex.Message}")
            };
        }
    }

    public Process Start(
        PluginSandboxLaunch launch,
        string executablePath,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        string workingDirectory)
    {
        var state = launch.PlatformState as BubblewrapState;
        var bwrap = state?.BubblewrapPath ?? FindBubblewrap()
            ?? throw new PluginSandboxLaunchException("未找到 bubblewrap（bwrap）");

        var sandboxArguments = BuildArguments(
            launch.Policy,
            executablePath,
            arguments,
            environment,
            state?.IpcDirectory);

        var startInfo = new ProcessStartInfo
        {
            FileName = bwrap,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory
        };
        foreach (var argument in sandboxArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return Process.Start(startInfo) ?? throw new PluginSandboxLaunchException("bubblewrap 启动插件宿主失败");
    }

    /// <summary>构造 bwrap 参数列表（独立方法便于单元测试参数拼装）。</summary>
    internal static List<string> BuildArguments(
        PluginSandboxPolicy policy,
        string executablePath,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        string? ipcDirectory)
    {
        var result = new List<string>
        {
            "--die-with-parent",
            "--new-session",
            "--unshare-user",
            "--unshare-pid",
            "--unshare-ipc",
            "--unshare-uts",
            "--unshare-cgroup"
        };

        if (!policy.AllowNetwork)
        {
            result.Add("--unshare-net");
        }

        // 内存上限：与 Windows 的 Job Object 进程内存限制对应，0 表示不限制
        if (policy.MaxMemoryBytes > 0)
        {
            result.Add("--rlimit-as");
            result.Add(policy.MaxMemoryBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        result.Add("--proc");
        result.Add("/proc");
        result.Add("--dev");
        result.Add("/dev");
        result.Add("--tmpfs");
        result.Add("/tmp");

        // 系统目录只读挂载；merged-usr 发行版的 /bin、/lib 等为符号链接，按目标建立同名链接
        foreach (var directory in SystemReadOnlyDirectories)
        {
            if (Directory.Exists(directory))
            {
                AddReadOnlyBind(result, directory);
            }
        }

        foreach (var (link, target) in MergedUsrLinks)
        {
            AddSystemLinkOrBind(result, link, target);
        }

        // 非 /usr 下安装的 .NET 运行时（例如 /opt/dotnet 或自包含发布目录）
        foreach (var directory in ResolveRuntimeReadOnlyDirectories())
        {
            AddReadOnlyBind(result, directory);
        }

        foreach (var directory in policy.ReadOnlyDirectories)
        {
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
            {
                AddReadOnlyBind(result, directory);
            }
        }

        foreach (var path in policy.ExtraReadOnlyFiles.Concat(policy.ExtraReadOnlyDirectories))
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            if (File.Exists(path) || Directory.Exists(path)) AddReadOnlyBind(result, path);
        }

        foreach (var directory in policy.ReadWriteDirectories)
        {
            if (string.IsNullOrWhiteSpace(directory)) continue;
            result.Add("--bind");
            result.Add(directory);
            result.Add(directory);
        }

        if (!string.IsNullOrWhiteSpace(ipcDirectory))
        {
            result.Add("--bind");
            result.Add(ipcDirectory);
            result.Add(ipcDirectory);
        }

        result.Add("--clearenv");
        foreach (var (key, value) in environment)
        {
            result.Add("--setenv");
            result.Add(key);
            result.Add(value);
        }

        result.Add("--");
        result.Add(executablePath);
        result.AddRange(arguments);
        return result;
    }

    private static void AddReadOnlyBind(List<string> arguments, string directory)
    {
        arguments.Add("--ro-bind");
        arguments.Add(directory);
        arguments.Add(directory);
    }

    private static void AddSystemLinkOrBind(List<string> arguments, string linkPath, string target)
    {
        try
        {
            if (!Directory.Exists(linkPath) && !File.Exists(linkPath)) return;

            var attributes = File.GetAttributes(linkPath);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                arguments.Add("--symlink");
                arguments.Add(target);
                arguments.Add(linkPath);
            }
            else
            {
                AddReadOnlyBind(arguments, linkPath);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static IEnumerable<string> ResolveRuntimeReadOnlyDirectories()
    {
        var directories = new List<string>();
        try
        {
            var runtimeDirectory = RuntimeEnvironment.GetRuntimeDirectory().TrimEnd(Path.DirectorySeparatorChar);
            var directory = new DirectoryInfo(runtimeDirectory);
            for (var i = 0; i < 3 && directory?.Parent is not null; i++)
            {
                directory = directory.Parent;
            }

            if (directory is not null
                && Directory.Exists(directory.FullName)
                && !directory.FullName.StartsWith("/usr/", StringComparison.Ordinal)
                && directory.FullName != "/usr")
            {
                directories.Add(directory.FullName);
            }
        }
        catch
        {
            // 运行时目录解析失败时仍可依赖系统只读挂载
        }

        return directories;
    }

    internal static string? FindBubblewrap()
    {
        foreach (var candidate in new[] { "/usr/bin/bwrap", "/bin/bwrap", "/usr/local/bin/bwrap" })
        {
            if (File.Exists(candidate)) return candidate;
        }

        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return null;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, "bwrap");
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    private sealed record BubblewrapState(string BubblewrapPath, string? IpcDirectory);
}
