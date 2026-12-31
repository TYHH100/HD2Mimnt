using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using HD2Mimnt.Core.Interfaces;
using Microsoft.Win32;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// Windows AppContainer（LowBox）+ Job Object 沙箱实现：
/// - 每个插件对应一个确定性的 AppContainer 配置（按插件 id 哈希派生名称），进程令牌只有 AppContainer SID 与可选网络能力；
/// - 仅向插件目录/应用目录授予只读 ACL，向插件私有数据目录授予修改 ACL，命名管道单独授予 AppContainer SID 读写权限；
/// - Job Object 设置 KILL_ON_JOB_CLOSE，活跃进程数上限为 1 + 策略允许的额外子进程数（默认 1，即禁止子进程），可选内存上限；
/// - 环境变量使用最小集合，不继承主进程环境（避免凭据变量泄露给插件）。
/// </summary>
internal sealed class WindowsAppContainerSandbox
{
    private const int MinimumBuild = 17763; // Windows 10 1809
    private const int ProcThreadAttributeSecurityCapabilities = 0x00020009;
    private const int ProcThreadAttributeHandleList = 0x00020002;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateSuspended = 0x00000004;
    private const uint JobObjectLimitActiveProcess = 0x00000008;
    private const uint JobObjectLimitProcessMemory = 0x00000100;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int JobObjectExtendedLimitInformation = 9;
    private const int ErrorAlreadyExistsHr = unchecked((int)0x800700B7);
    private const uint SeGroupEnabled = 0x00000004;

    public PluginSandboxStatus Probe(PluginSandboxPolicy policy)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, MinimumBuild))
        {
            return PluginSandboxStatus.None("需要 Windows 10 1809 或更高版本才支持 AppContainer");
        }

        return PluginSandboxStatus.AppContainer();
    }

    public PluginSandboxLaunch Prepare(PluginSandboxPolicy policy, string pipeName)
    {
        AppContainerState? state = null;
        try
        {
            var sid = EnsureProfile(policy.PluginId);
            state = new AppContainerState(policy, sid, GetSidString(sid));

            foreach (var directory in policy.ReadOnlyDirectories)
            {
                GrantDirectory(state.SecurityIdentifier, directory, FileSystemRights.ReadAndExecute, recursive: true);
            }

            foreach (var directory in policy.ReadWriteDirectories)
            {
                Directory.CreateDirectory(directory);
                GrantDirectory(state.SecurityIdentifier, directory, FileSystemRights.Modify, recursive: true);
            }

            foreach (var file in policy.ExtraReadOnlyFiles)
            {
                GrantFile(state.SecurityIdentifier, file, FileSystemRights.ReadAndExecute);
            }

            foreach (var directory in policy.ExtraReadOnlyDirectories)
            {
                GrantDirectory(state.SecurityIdentifier, directory, FileSystemRights.ReadAndExecute, recursive: true);
            }

            if (policy.AllowSteamAccess)
            {
                // SteamAPI_Init 通过 Valve 注册表键定位 Steam 客户端；AppContainer 默认无权读取
                GrantRegistryKey(state.SecurityIdentifier, Registry.CurrentUser, @"Software\Valve\Steam");
                GrantRegistryKey(state.SecurityIdentifier, Registry.LocalMachine, @"Software\WOW6432Node\Valve\Steam");
            }

            Directory.CreateDirectory(state.TempDirectory);

            // 命名管道：AppContainer SID 仅获得读写权限，当前用户保留完全控制（降级路径仍可连接）
            var pipeSecurity = new PipeSecurity();
            pipeSecurity.AddAccessRule(new PipeAccessRule(state.SecurityIdentifier, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser is not null)
            {
                pipeSecurity.AddAccessRule(new PipeAccessRule(currentUser, PipeAccessRights.FullControl, AccessControlType.Allow));
            }

            return new PluginSandboxLaunch
            {
                Policy = policy,
                Status = PluginSandboxStatus.AppContainer(),
                PipeSecurity = pipeSecurity,
                PlatformState = state,
                Cleanup = state.Dispose
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            state?.Dispose();
            return new PluginSandboxLaunch
            {
                Policy = policy,
                Status = PluginSandboxStatus.None($"AppContainer 准备失败：{ex.Message}")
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
        if (launch.PlatformState is not AppContainerState state)
        {
            throw new PluginSandboxLaunchException("缺少 AppContainer 启动状态");
        }

        var environmentBlock = BuildEnvironmentBlock(environment, state);
        var environmentPointer = Marshal.StringToHGlobalUni(environmentBlock);
        var commandLine = BuildCommandLine(executablePath, arguments);

        var startupInfo = new STARTUPINFOEX();
        startupInfo.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();

        IntPtr attributeList = IntPtr.Zero;
        IntPtr capabilitiesPointer = IntPtr.Zero;
        IntPtr securityCapabilitiesPointer = IntPtr.Zero;
        IntPtr handleListPointer = IntPtr.Zero;
        IntPtr stderrHandle = IntPtr.Zero;
        IntPtr stdinHandle = IntPtr.Zero;
        PROCESS_INFORMATION processInfo = default;
        var created = false;
        try
        {
            // 捕获宿主 stderr 便于排查沙箱内运行时启动失败（文件位于插件私有数据目录）
            var logPath = Path.Combine(state.DataDirectory, "host.stderr.log");
            var securityAttributes = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = true };
            stderrHandle = CreateFileW(logPath, 0x40000000, 3, ref securityAttributes, 4, 0x80, IntPtr.Zero);
            // STARTF_USESTDHANDLES 要求标准句柄全部有效，hStdInput 不能为 NULL：
            // 主程序是 GUI 进程，这里显式打开可继承的 NUL 作为 stdin，避免把无效值复制进 AppContainer 宿主。
            stdinHandle = CreateFileW("NUL", 0x80000000, 3, ref securityAttributes, 4, 0x80, IntPtr.Zero);

            var inheritedHandles = BuildInheritedHandles(stdinHandle, stderrHandle, stderrHandle);
            var inheritHandles = inheritedHandles.Length > 0;
            if (inheritHandles)
            {
                startupInfo.StartupInfo.dwFlags |= 0x00000100; // STARTF_USESTDHANDLES
                startupInfo.StartupInfo.hStdInput = stdinHandle;
                startupInfo.StartupInfo.hStdOutput = stderrHandle;
                startupInfo.StartupInfo.hStdError = stderrHandle;
            }

            var attributeSize = IntPtr.Zero;
            // 属性列表两项：安全能力 + 句柄继承白名单（后者仅在需要传入标准句柄时启用）
            var attributeCount = inheritedHandles is { Length: > 0 } ? 2 : 1;
            InitializeProcThreadAttributeList(IntPtr.Zero, attributeCount, 0, ref attributeSize);
            attributeList = Marshal.AllocHGlobal(attributeSize);
            if (!InitializeProcThreadAttributeList(attributeList, attributeCount, 0, ref attributeSize))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "初始化进程属性列表失败");
            }

            startupInfo.lpAttributeList = attributeList;

            SECURITY_CAPABILITIES securityCapabilities;
            if (state.Policy.AllowNetwork)
            {
                // internetClient（S-1-15-3-1）：仅放行出站网络，不授予私有网络/服务端能力
                var capabilitySid = state.AllocateCapabilitySid("S-1-15-3-1");
                var sidAndAttributes = new SID_AND_ATTRIBUTES { Sid = capabilitySid, Attributes = SeGroupEnabled };
                capabilitiesPointer = Marshal.AllocHGlobal(Marshal.SizeOf<SID_AND_ATTRIBUTES>());
                Marshal.StructureToPtr(sidAndAttributes, capabilitiesPointer, false);
                securityCapabilities = new SECURITY_CAPABILITIES
                {
                    AppContainerSid = state.Sid,
                    Capabilities = capabilitiesPointer,
                    CapabilityCount = 1,
                    Reserved = 0
                };
            }
            else
            {
                securityCapabilities = new SECURITY_CAPABILITIES
                {
                    AppContainerSid = state.Sid,
                    Capabilities = IntPtr.Zero,
                    CapabilityCount = 0,
                    Reserved = 0
                };
            }

            securityCapabilitiesPointer = Marshal.AllocHGlobal(Marshal.SizeOf<SECURITY_CAPABILITIES>());
            Marshal.StructureToPtr(securityCapabilities, securityCapabilitiesPointer, false);

            if (!UpdateProcThreadAttribute(
                    attributeList,
                    0,
                    (IntPtr)ProcThreadAttributeSecurityCapabilities,
                    securityCapabilitiesPointer,
                    (IntPtr)Marshal.SizeOf<SECURITY_CAPABILITIES>(),
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "设置 AppContainer 安全能力失败");
            }

            // 句柄继承白名单：开启 bInheritHandles 时若不限定列表，主进程所有可继承句柄都会进入
            // LowBox 宿主。这里只放行 stdin(NUL) 与 stderr 日志句柄
            if (inheritedHandles is { Length: > 0 })
            {
                handleListPointer = Marshal.AllocHGlobal(IntPtr.Size * inheritedHandles.Length);
                for (var i = 0; i < inheritedHandles.Length; i++)
                {
                    Marshal.WriteIntPtr(handleListPointer, IntPtr.Size * i, inheritedHandles[i]);
                }

                if (!UpdateProcThreadAttribute(
                        attributeList,
                        0,
                        (IntPtr)ProcThreadAttributeHandleList,
                        handleListPointer,
                        (IntPtr)(IntPtr.Size * inheritedHandles.Length),
                        IntPtr.Zero,
                        IntPtr.Zero))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "设置句柄继承白名单失败");
                }
            }

            var flags = ExtendedStartupInfoPresent | CreateUnicodeEnvironment | CreateNoWindow | CreateSuspended;
            if (!CreateProcessW(
                    executablePath,
                    new StringBuilder(commandLine),
                    IntPtr.Zero,
                    IntPtr.Zero,
                    inheritHandles,
                    flags,
                    environmentPointer,
                    workingDirectory,
                    ref startupInfo,
                    out processInfo))
            {
                throw new PluginSandboxLaunchException(
                    $"AppContainer 启动宿主失败：{new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            }

            created = true;

            // Job Object：关闭句柄即终止宿主；默认禁止子进程，可选内存上限
            // Job Object 是隔离的一部分（禁止子进程、随句柄终止）：创建或绑定失败时不能带着
            // “已隔离”的状态继续运行，按隔离启动失败处理，由调用方决定是否降级
            var job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
            {
                throw new PluginSandboxLaunchException("创建 Job Object 失败，无法约束插件宿主进程");
            }

            if (!TryConfigureJob(job, state.Policy) || !AssignProcessToJobObject(job, processInfo.hProcess))
            {
                var jobError = new Win32Exception(Marshal.GetLastWin32Error()).Message;
                CloseHandle(job);
                throw new PluginSandboxLaunchException($"配置 Job Object 失败：{jobError}");
            }

            state.AttachJob(job);

            ResumeThread(processInfo.hThread);
            return Process.GetProcessById(processInfo.dwProcessId);
        }
        catch
        {
            if (created)
            {
                try { TerminateProcess(processInfo.hProcess, 1); } catch { }
            }

            throw;
        }
        finally
        {
            if (created)
            {
                CloseHandle(processInfo.hThread);
                CloseHandle(processInfo.hProcess);
            }

            if (attributeList != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(attributeList);
                Marshal.FreeHGlobal(attributeList);
            }
            if (securityCapabilitiesPointer != IntPtr.Zero) Marshal.FreeHGlobal(securityCapabilitiesPointer);
            if (handleListPointer != IntPtr.Zero) Marshal.FreeHGlobal(handleListPointer);
            if (capabilitiesPointer != IntPtr.Zero) Marshal.FreeHGlobal(capabilitiesPointer);
            if (IsValidHandle(stderrHandle)) CloseHandle(stderrHandle);
            if (IsValidHandle(stdinHandle)) CloseHandle(stdinHandle);
            Marshal.FreeHGlobal(environmentPointer);
        }
    }

    /// <summary>
    /// 构造 STARTF_USESTDHANDLES 的继承句柄白名单：标准句柄必须全部有效且去重。
    /// NULL 标准输入或重复句柄会让 CreateProcessW 以 ERROR_INVALID_PARAMETER (87) 失败。
    /// </summary>
    internal static IntPtr[] BuildInheritedHandles(IntPtr stdin, IntPtr stdout, IntPtr stderr)
    {
        if (!IsValidHandle(stdin) || !IsValidHandle(stdout) || !IsValidHandle(stderr))
        {
            return [];
        }

        return new[] { stdin, stdout, stderr }.Distinct().ToArray();
    }

    private static bool IsValidHandle(IntPtr handle)
        => handle != IntPtr.Zero && handle != new IntPtr(-1);

    /// <summary>
    /// 计算 Job Object 的活跃进程数上限：宿主自身占 1 个名额，其余为允许的子进程数。
    /// ActiveProcessLimit 统计整个 Job 内进程总数，因此必须加 1，否则授权的 1 个子进程仍会被拒绝。
    /// </summary>
    internal static uint ComputeActiveProcessLimit(int maxChildProcesses)
        => (uint)(1 + Math.Clamp(maxChildProcesses, 0, HD2Mimnt.PluginSDK.PluginPermissions.MaxAllowedChildProcesses));

    private static bool TryConfigureJob(IntPtr job, PluginSandboxPolicy policy)
    {
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        var flags = JobObjectLimitKillOnJobClose | JobObjectLimitActiveProcess;
        info.BasicLimitInformation.ActiveProcessLimit = ComputeActiveProcessLimit(policy.MaxChildProcesses);
        if (policy.MaxMemoryBytes > 0)
        {
            flags |= JobObjectLimitProcessMemory;
            info.ProcessMemoryLimit = (UIntPtr)policy.MaxMemoryBytes;
        }

        info.BasicLimitInformation.LimitFlags = flags;
        return SetInformationJobObject(
            job,
            JobObjectExtendedLimitInformation,
            ref info,
            (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
    }

    /// <summary>
    /// 为未隔离/降级启动的宿主创建仅带 KILL_ON_JOB_CLOSE 的 Job Object 并绑定进程：
    /// 句柄关闭（宿主停止或主程序退出）时宿主及全部子进程一并终止。不额外限制子进程数或内存，
    /// 避免改变 FullAccess / 降级路径原有的运行语义；创建或绑定失败返回 null，由进程树强杀兜底。
    /// </summary>
    internal static IDisposable? TryCreateKillOnCloseJob(Process process)
    {
        if (!OperatingSystem.IsWindows()) return null;

        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return null;

        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
        var configured = SetInformationJobObject(
            job,
            JobObjectExtendedLimitInformation,
            ref info,
            (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());

        bool assigned;
        try
        {
            assigned = configured && AssignProcessToJobObject(job, process.Handle);
        }
        catch
        {
            assigned = false;
        }

        if (!assigned)
        {
            CloseHandle(job);
            return null;
        }

        return new JobHandle(job);
    }

    /// <summary>持有 Job 句柄，释放时关闭；KILL_ON_JOB_CLOSE 保证关闭即终止 Job 内全部进程。</summary>
    private sealed class JobHandle : IDisposable
    {
        private IntPtr _handle;

        public JobHandle(IntPtr handle) => _handle = handle;

        public void Dispose()
        {
            var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
            if (handle != IntPtr.Zero) CloseHandle(handle);
        }
    }

    private static string BuildEnvironmentBlock(IReadOnlyDictionary<string, string> environment, AppContainerState state)
    {
        var systemRoot = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
        var values = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = systemRoot,
            ["windir"] = systemRoot,
            ["PATH"] = Path.Combine(systemRoot, "System32") + ";" + systemRoot,
            ["TEMP"] = state.TempDirectory,
            ["TMP"] = state.TempDirectory,
            ["USERPROFILE"] = state.DataDirectory,
            ["LOCALAPPDATA"] = state.DataDirectory,
            ["APPDATA"] = state.DataDirectory,
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1"
        };

        var dotnetRoot = TryGetDotNetRoot();
        if (!string.IsNullOrEmpty(dotnetRoot))
        {
            values["DOTNET_ROOT"] = dotnetRoot;
        }

        foreach (var (key, value) in environment)
        {
            values[key] = value;
        }

        // 授权 Steam 访问时把 Steam 客户端目录加入 PATH，便于 steam_api64.dll 加载 steamclient64.dll
        var steamDirectory = state.Policy.SteamDirectory;
        if (!string.IsNullOrWhiteSpace(steamDirectory) && Directory.Exists(steamDirectory))
        {
            values["PATH"] += ";" + steamDirectory;
        }

        var builder = new StringBuilder();
        foreach (var (key, value) in values)
        {
            builder.Append(key).Append('=').Append(value).Append('\0');
        }
        builder.Append('\0');
        return builder.ToString();
    }

    internal static string? TryGetDotNetRoot()
    {
        try
        {
            var directory = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory().TrimEnd(Path.DirectorySeparatorChar));
            for (var i = 0; i < 3 && directory?.Parent is not null; i++)
            {
                directory = directory.Parent;
            }

            if (directory is null) return null;
            return Directory.Exists(Path.Combine(directory.FullName, "host", "fxr")) ? directory.FullName : null;
        }
        catch
        {
            return null;
        }
    }

    private static string BuildCommandLine(string executablePath, IReadOnlyList<string> arguments)
    {
        var builder = new StringBuilder(QuoteArgument(executablePath));
        foreach (var argument in arguments)
        {
            builder.Append(' ').Append(QuoteArgument(argument));
        }
        return builder.ToString();
    }

    /// <summary>按 Windows 命令行规则转义单个参数（反斜杠与引号规则）。</summary>
    internal static string QuoteArgument(string argument)
    {
        if (argument.Length == 0) return "\"\"";

        var needsQuotes = argument.IndexOfAny([' ', '\t', '"']) >= 0;
        if (!needsQuotes) return argument;

        var builder = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var ch in argument)
        {
            if (ch == '\\')
            {
                backslashes++;
                continue;
            }

            if (ch == '"')
            {
                builder.Append('\\', backslashes * 2 + 1);
                builder.Append('"');
                backslashes = 0;
                continue;
            }

            if (backslashes > 0)
            {
                builder.Append('\\', backslashes);
                backslashes = 0;
            }

            builder.Append(ch);
        }

        if (backslashes > 0) builder.Append('\\', backslashes * 2);
        builder.Append('"');
        return builder.ToString();
    }

    private static IntPtr EnsureProfile(string pluginId)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pluginId))).ToLowerInvariant();
        var name = "hd2mimnt.plugin." + hash[..24];
        var hr = CreateAppContainerProfile(
            name,
            "HD2Mimnt Plugin Host",
            "HD2Mimnt sandboxed plugin host",
            IntPtr.Zero,
            0,
            out var sid);
        if (hr == 0) return sid;

        if (hr == ErrorAlreadyExistsHr)
        {
            hr = DeriveAppContainerSidFromAppContainerName(name, out sid);
            if (hr == 0) return sid;
        }

        throw new Win32Exception(hr, $"创建 AppContainer 配置失败（0x{hr:X8}）");
    }

    private static string GetSidString(IntPtr sid)
    {
        if (!ConvertSidToStringSidW(sid, out var pointer))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "转换 AppContainer SID 失败");
        }

        try
        {
            return Marshal.PtrToStringUni(pointer) ?? string.Empty;
        }
        finally
        {
            LocalFree(pointer);
        }
    }

    private static void GrantDirectory(SecurityIdentifier sid, string? path, FileSystemRights rights, bool recursive)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;

        var info = new DirectoryInfo(path);
        var security = info.GetAccessControl();
        var inheritance = recursive
            ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit
            : InheritanceFlags.None;
        security.AddAccessRule(new FileSystemAccessRule(
            sid,
            rights,
            inheritance,
            PropagationFlags.None,
            AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    private static void GrantFile(SecurityIdentifier sid, string? path, FileSystemRights rights)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        var info = new FileInfo(path);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(sid, rights, AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    private static void GrantRegistryKey(SecurityIdentifier sid, RegistryKey baseKey, string subKey)
    {
        try
        {
            using var key = baseKey.OpenSubKey(subKey, writable: true);
            if (key is null) return;
            var security = key.GetAccessControl();
            security.AddAccessRule(new RegistryAccessRule(
                sid,
                RegistryRights.ReadKey,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            key.SetAccessControl(security);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or ArgumentException)
        {
            // HKLM 项可能需要管理员权限；HKCU 可写时已足够定位 Steam 客户端
        }
    }

    private sealed class AppContainerState : IDisposable
    {
        private readonly List<IntPtr> _capabilitySids = new();
        private IntPtr _job;

        public AppContainerState(PluginSandboxPolicy policy, IntPtr sid, string sidString)
        {
            Policy = policy;
            Sid = sid;
            SidString = sidString;
            SecurityIdentifier = new SecurityIdentifier(sidString);
            DataDirectory = policy.ReadWriteDirectories.FirstOrDefault()
                            ?? Path.Combine(Path.GetTempPath(), "HD2Mimnt.Plugin." + sidString);
            TempDirectory = Path.Combine(DataDirectory, "tmp");
        }

        public PluginSandboxPolicy Policy { get; }

        public IntPtr Sid { get; }

        public string SidString { get; }

        public SecurityIdentifier SecurityIdentifier { get; }

        public string DataDirectory { get; }

        public string TempDirectory { get; }

        public void AttachJob(IntPtr job) => _job = job;

        public IntPtr AllocateCapabilitySid(string sidString)
        {
            if (!ConvertStringSidToSidW(sidString, out var pointer))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "解析能力 SID 失败");
            }

            _capabilitySids.Add(pointer);
            return pointer;
        }

        public void Dispose()
        {
            if (_job != IntPtr.Zero)
            {
                CloseHandle(_job);
                _job = IntPtr.Zero;
            }

            foreach (var capability in _capabilitySids)
            {
                if (capability != IntPtr.Zero) LocalFree(capability);
            }
            _capabilitySids.Clear();

            if (Sid != IntPtr.Zero) FreeSid(Sid);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_CAPABILITIES
    {
        public IntPtr AppContainerSid;
        public IntPtr Capabilities;
        public uint CapabilityCount;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int CreateAppContainerProfile(
        string pszAppContainerName,
        string pszDisplayName,
        string pszDescription,
        IntPtr pCapabilities,
        uint dwCapabilityCount,
        out IntPtr ppSidAppContainerSid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int DeriveAppContainerSidFromAppContainerName(
        string pszAppContainerName,
        out IntPtr ppSidAppContainerSid);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr stringSid);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSidToSidW(string stringSid, out IntPtr sid);

    [DllImport("advapi32.dll")]
    private static extern IntPtr FreeSid(IntPtr sid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(
        IntPtr attributeList,
        int attributeCount,
        int flags,
        ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr attributeList,
        uint flags,
        IntPtr attribute,
        IntPtr value,
        IntPtr size,
        IntPtr previousValue,
        IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr attributeList);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        ref SECURITY_ATTRIBUTES securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(
        string? applicationName,
        StringBuilder commandLine,
        IntPtr processAttributes,
        IntPtr threadAttributes,
        bool inheritHandles,
        uint creationFlags,
        IntPtr environment,
        string? currentDirectory,
        ref STARTUPINFOEX startupInfo,
        out PROCESS_INFORMATION processInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr jobAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        IntPtr job,
        int informationClass,
        ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION information,
        uint informationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
