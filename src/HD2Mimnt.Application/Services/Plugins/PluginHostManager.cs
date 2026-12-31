using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using HD2Mimnt.Core;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.IPC;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.Platforms;
using HD2Mimnt.Application.Services.Plugins.Sandbox;
using Microsoft.Extensions.Logging;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// Manages plugin host processes
/// </summary>
public class PluginHostManager : IPluginHostManager
{
    private readonly StorageSettingsService? _storage;
    private readonly ILogger<PluginHostManager>? _logger;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly ConcurrentDictionary<string, ILogger> _pluginLoggers = new(StringComparer.Ordinal);
    private readonly IPluginAiBroker? _aiBroker;
    private readonly IPluginDataBroker? _dataBroker;
    private readonly IPluginSecurityReporter? _securityReporter;
    private readonly IPluginSecretGuard _secretGuard;
    private readonly IPluginPermissionChecker? _permissionChecker;
    private readonly IPluginAuditService? _auditService;
    private readonly PluginAuditContext? _auditContext;
    private readonly IPluginSandbox _sandbox;
    private readonly IPluginRepository? _pluginRepository;
    private readonly ConcurrentDictionary<string, PluginSandboxStatus> _sandboxStatuses = new(StringComparer.Ordinal);

    public PluginHostManager(
        StorageSettingsService? storage = null,
        ILogger<PluginHostManager>? logger = null,
        IPluginAiBroker? aiBroker = null,
        IPluginSecurityReporter? securityReporter = null,
        IPluginSecretGuard? secretGuard = null,
        ILoggerFactory? loggerFactory = null,
        IPluginPermissionChecker? permissionChecker = null,
        IPluginDataBroker? dataBroker = null,
        IPluginAuditService? auditService = null,
        PluginAuditContext? auditContext = null,
        IPluginSandbox? sandbox = null,
        IPluginRepository? pluginRepository = null)
    {
        _storage = storage;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _aiBroker = aiBroker;
        _dataBroker = dataBroker;
        _securityReporter = securityReporter;
        _secretGuard = secretGuard ?? new PluginSecretGuard();
        _permissionChecker = permissionChecker;
        _auditService = auditService;
        _auditContext = auditContext;
        _sandbox = sandbox ?? new PluginSandbox();
        _pluginRepository = pluginRepository;
    }

    private readonly ConcurrentDictionary<string, PluginHostProcess> _runningHosts = new();

    public async Task<PluginOperationResult> StartPluginAsync(string pluginId, string assemblyPath, string manifestPath, CancellationToken cancellationToken = default)
    {
        // 标识校验前置：进程启动后才校验只会留下无法清理的孤儿
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            return PluginOperationResult.ErrorResult("Invalid plugin id", pluginId);
        }
        if (_runningHosts.ContainsKey(pluginId))
        {
            return PluginOperationResult.ErrorResult("Plugin already running", pluginId);
        }

        var hostId = Guid.NewGuid();
        var pipeName = $"HD2Mimnt.PluginHost.{hostId}";

        // 权限快照提前读取：既用于下发加载命令，也决定沙箱策略（Sandbox 启用 OS 沙箱，FullAccess 不启用）
        string permissionMode = string.Empty;
        List<string> granted = new();
        if (_permissionChecker is { } checker)
        {
            permissionMode = await checker.GetPermissionModeAsync(pluginId, cancellationToken);
            granted = (await checker.GetGrantedAsync(pluginId, cancellationToken)).ToList();
        }

        var runtimeDataPath = _storage?.Current.AppDataPath
                              ?? Environment.GetEnvironmentVariable("HD2MIMNT_RUNTIME_DATA_PATH")
                              ?? RuntimeDataPaths.GetDefaultApplicationDataPath();
        var pluginDataDirectory = Path.Combine(runtimeDataPath, "Plugins", pluginId);
        var ipcDirectory = Path.Combine(runtimeDataPath, "Ipc");
        var hostExePath = ExecutablePathResolver.Resolve(AppDomain.CurrentDomain.BaseDirectory, "HD2Mimnt.PluginHost");
        var isFullAccess = string.Equals(permissionMode, "FullAccess", StringComparison.OrdinalIgnoreCase);
        var hasSubprocessesPermission = isFullAccess
                                        || granted.Contains(HD2Mimnt.PluginSDK.PluginPermissions.Subprocesses, StringComparer.OrdinalIgnoreCase);
        var pluginRecord = _pluginRepository is not null
            ? await _pluginRepository.GetByIdAsync(pluginId, cancellationToken)
            : null;
        // 仅本次授权（AllowOnce）不写库，此时按默认 1 个子进程放行；已保存的上限以数据库为准
        var maxChildProcesses = hasSubprocessesPermission
            ? Math.Clamp(
                pluginRecord is { MaxChildProcesses: > 0 } ? pluginRecord.MaxChildProcesses : HD2Mimnt.PluginSDK.PluginPermissions.DefaultMaxChildProcesses,
                1,
                HD2Mimnt.PluginSDK.PluginPermissions.MaxAllowedChildProcesses)
            : 0;

        // 只读目录：应用目录（宿主与运行时）、插件安装目录，以及授权后的 Steam/游戏目录
        var hasSteamAccess = isFullAccess
                             || granted.Contains(HD2Mimnt.PluginSDK.PluginPermissions.SteamAccess, StringComparer.OrdinalIgnoreCase);
        var steamAccess = hasSteamAccess ? SteamAccessResolver.Resolve() : null;
        if (steamAccess is { IsSupported: false })
            _logger?.LogWarning("插件 {PluginId} 申请 Steam 采集权限：{Reason}", pluginId, steamAccess.UnsupportedReason);
        var baseReadOnlyDirectories = new[]
        {
            AppDomain.CurrentDomain.BaseDirectory,
            Path.GetDirectoryName(Path.GetFullPath(manifestPath)) ?? AppDomain.CurrentDomain.BaseDirectory,
            Path.GetDirectoryName(Path.GetFullPath(assemblyPath)) ?? AppDomain.CurrentDomain.BaseDirectory
        }
        .Where(directory => !string.IsNullOrWhiteSpace(directory));
        var readOnlyDirectories = baseReadOnlyDirectories.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var customReadPaths = hasSteamAccess && _pluginRepository is not null
            ? await _pluginRepository.GetReadPathsAsync(pluginId, cancellationToken)
            : new List<PluginReadPath>();
        // 精确白名单：只授予 Steam 必需文件 + Arrowhead 用户配置目录 + 用户手动添加的位置
        var extraReadOnlyFiles = (steamAccess?.ReadOnlyFiles ?? Array.Empty<string>())
            .Concat(customReadPaths.Where(p => !p.IsDirectory).Select(p => p.Path))
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var extraReadOnlyDirectories = (steamAccess?.ReadOnlyDirectories ?? Array.Empty<string>())
            .Concat(customReadPaths.Where(p => p.IsDirectory).Select(p => p.Path))
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var sandboxPolicy = new PluginSandboxPolicy
        {
            PluginId = pluginId,
            HostExecutablePath = hostExePath,
            WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory,
            ReadOnlyDirectories = readOnlyDirectories,
            ReadWriteDirectories = [pluginDataDirectory, Path.Combine(pluginDataDirectory, "tmp")],
            RuntimeDataPath = runtimeDataPath,
            AllowNetwork = granted.Contains(HD2Mimnt.PluginSDK.PluginPermissions.Network, StringComparer.OrdinalIgnoreCase) || isFullAccess,
            MaxChildProcesses = maxChildProcesses,
            AllowSteamAccess = steamAccess is { IsSupported: true },
            SteamDirectory = steamAccess?.SteamDirectory,
            ExtraReadOnlyFiles = extraReadOnlyFiles,
            ExtraReadOnlyDirectories = extraReadOnlyDirectories,
            MaxMemoryBytes = GetPluginMemoryLimitBytes(),
            SandboxEnabled = !isFullAccess
        };

        var launch = _sandbox.Prepare(sandboxPolicy, pipeName, OperatingSystem.IsWindows() ? null : ipcDirectory);
        if (sandboxPolicy.SandboxEnabled && !launch.Status.IsIsolated && IsStrictSandboxRequired())
        {
            launch.Dispose();
            return PluginOperationResult.ErrorResult(
                $"已启用严格沙箱模式，但 OS 沙箱不可用，已拒绝启动插件：{launch.Status.Reason}", pluginId);
        }

        var pipeServer = new PluginHostPipeServer(pipeName, launch.PipeSecurity, ipcDirectory);

        var arguments = new List<string> { "--plugin-id", pluginId, "--pipe-name", pipeName };
        // 握手令牌：管道/Socket 服务端只接受首个连接，宿主连上后必须先回传它，证明自己是本次启动的进程
        var ipcToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HD2MIMNT_RUNTIME_DATA_PATH"] = runtimeDataPath,
            ["HD2MIMNT_IPC_DIR"] = ipcDirectory,
            [PluginHello.TokenEnvironmentVariable] = ipcToken
        };
        if (steamAccess is { IsSupported: true })
        {
            // 宿主最小环境不继承主进程变量：显式透传探测到的 Steam 路径，供采集器直接定位 DLL
            if (steamAccess.SteamApiDllPath is not null)
                environment["HD2_STEAM_API_DLL"] = steamAccess.SteamApiDllPath;
            if (steamAccess.GameDirectory is not null)
                environment["HD2_GAME_DIR"] = steamAccess.GameDirectory;
            if (steamAccess.SteamDirectory is not null)
                environment["SteamPath"] = steamAccess.SteamDirectory;
        }
        if (OperatingSystem.IsLinux())
        {
            // bwrap 内 /tmp 为私有 tmpfs：HOME 与临时目录指向插件可写数据目录
            environment["HOME"] = pluginDataDirectory;
            environment["TMPDIR"] = Path.Combine(pluginDataDirectory, "tmp");
        }

        Process? process = null;
        PluginHostProcess? hostProcess = null;
        try
        {
            // 启动握手（连接 + 加载响应）整体受 10 秒超时约束
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, cancellationToken);

            var started = await StartHostProcessAsync(
                pluginId,
                sandboxPolicy,
                launch,
                pipeServer,
                pipeName,
                ipcDirectory,
                hostExePath,
                arguments,
                environment,
                ipcToken,
                linkedCts.Token).ConfigureAwait(false);
            launch = started.Launch;
            pipeServer = started.PipeServer;
            process = started.Process;
            _sandboxStatuses[pluginId] = launch.Status;

            if (!started.Connected)
            {
                launch.Dispose();
                await CleanupProcessAsync(process, pipeServer);
                return PluginOperationResult.ErrorResult("Plugin host exited before connecting");
            }

            hostProcess = new PluginHostProcess(hostId, pluginId, process, pipeServer, launch);
            if (!_runningHosts.TryAdd(pluginId, hostProcess))
            {
                await TerminateHostAsync(hostProcess, cancellationToken);
                return PluginOperationResult.ErrorResult("Plugin already running", pluginId);
            }

            EnsureIdleReaper();

            // 初始化期间的存储/配置操作归入宿主启动链路
            using var initAuditScope = _auditContext?.BeginTrace(pluginId, hostProcess.InitializationTraceId);

            // 监听器独占读取管道；初始加载结果同样由它投递
            _ = Task.Run(() => ListenForMessagesAsync(hostProcess, hostProcess.ListenerCts.Token));

            // Send load plugin command
            // 权限快照随加载命令下发：宿主侧 storage/config/mods 按快照本地判定，
            // 避免宿主在命令执行期间发起权限请求与接收循环死锁。撤销/授予会停宿主刷新快照。
            var loadCommand = new LoadPluginCommand
            {
                Type = nameof(LoadPluginCommand),
                PluginId = pluginId,
                PluginPath = assemblyPath,
                ManifestPath = manifestPath,
                PermissionMode = permissionMode,
                GrantedPermissions = granted
            };
            await pipeServer.SendMessageAsync(loadCommand, linkedCts.Token);

            var response = await hostProcess.WaitForResultAsync().WaitAsync(linkedCts.Token);
            // 加载握手结束：此后只有命令/事件执行期间才接受插件发起的 AI 请求
            hostProcess.EndOperation();
            if (!response.Success)
            {
                await RecordHostStartAuditAsync(pluginId, hostProcess, false, response.Error ?? response.Message);
                await TerminateHostAsync(hostProcess, cancellationToken);
                return PluginOperationResult.ErrorResult($"Failed to load plugin: {response.Error}");
            }

            await RecordHostStartAuditAsync(pluginId, hostProcess, true, null);
            return PluginOperationResult.SuccessResult("Plugin started successfully", hostId);
        }
        catch (OperationCanceledException)
        {
            if (hostProcess != null)
            {
                hostProcess.EndOperation();
                await RecordHostStartAuditAsync(pluginId, hostProcess, false,
                    cancellationToken.IsCancellationRequested ? "插件启动已取消" : "插件宿主连接超时");
                await TerminateHostAsync(hostProcess, CancellationToken.None);
            }
            else
            {
                launch.Dispose();
                await CleanupProcessAsync(process, pipeServer);
            }
            var exitDetail = string.Empty;
            if (process is not null)
            {
                try
                {
                    if (process.HasExited) exitDetail = "（宿主进程已退出）";
                }
                catch
                {
                    // 进程对象来自 GetProcessById 时可能无法读取退出信息，仅保留通用提示
                }
            }
            return PluginOperationResult.ErrorResult(cancellationToken.IsCancellationRequested
                ? "Plugin start was cancelled"
                : $"Plugin host failed to connect within timeout{exitDetail}");
        }
        catch (Exception ex)
        {
            if (hostProcess != null)
            {
                hostProcess.EndOperation();
                await RecordHostStartAuditAsync(pluginId, hostProcess, false, ex.Message);
                await TerminateHostAsync(hostProcess, CancellationToken.None);
            }
            else
            {
                launch.Dispose();
                await CleanupProcessAsync(process, pipeServer);
            }
            return PluginOperationResult.ErrorResult($"Failed to start plugin host: {ex.Message}");
        }
    }

    private readonly record struct HostLaunchResult(
        Process Process,
        PluginSandboxLaunch Launch,
        PluginHostPipeServer PipeServer,
        bool Connected);

    private enum HostConnectionOutcome
    {
        Connected,
        ExitedBeforeConnect,
        HandshakeFailed,
    }

    /// <summary>
    /// 启动宿主进程并等待其连接管道并完成握手。隔离启动抛错或隔离宿主在连接前退出时，
    /// 清理隔离资源后按普通进程降级重试一次，并在返回的 Launch 中如实记录降级原因；
    /// 握手失败（连上的不是本次启动的宿主）不降级，直接抛出。
    /// </summary>
    private async Task<HostLaunchResult> StartHostProcessAsync(
        string pluginId,
        PluginSandboxPolicy sandboxPolicy,
        PluginSandboxLaunch launch,
        PluginHostPipeServer pipeServer,
        string pipeName,
        string ipcDirectory,
        string hostExePath,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        string ipcToken,
        CancellationToken cancellationToken)
    {
        Process? process = null;
        string? degradeReason = null;
        var sandboxName = launch.Status.DisplayName;

        if (launch.Status.IsIsolated)
        {
            try
            {
                process = _sandbox.Start(launch, hostExePath, arguments, environment, sandboxPolicy.WorkingDirectory);
            }
            catch (Exception ex) when (ex is PluginSandboxLaunchException or Win32Exception)
            {
                degradeReason = ex.Message;
            }
        }

        if (process is not null)
        {
            var connection = await WaitForHostConnectionAsync(pipeServer, process, cancellationToken, ipcToken).ConfigureAwait(false);
            if (connection == HostConnectionOutcome.Connected)
            {
                return new HostLaunchResult(process, launch, pipeServer, true);
            }

            if (connection == HostConnectionOutcome.HandshakeFailed)
            {
                // 连上的不是本次启动的宿主：不做降级重试，否则冒充者可以再抢一次
                launch.Dispose();
                try { pipeServer.Dispose(); } catch { }
                PluginSandbox.KillProcessTree(process);
                process.Dispose();
                throw new PluginSandboxLaunchException(HandshakeFailureMessage);
            }

            if (!launch.Status.IsIsolated)
            {
                return new HostLaunchResult(process, launch, pipeServer, false);
            }

            // 隔离宿主在连接前退出（如系统版本/安全策略禁止 AppContainer 启动宿主）：
            // 记录退出码后降级为普通进程，避免插件完全不可用
            var exitCode = PluginSandbox.TryGetExitCode(process);
            degradeReason = $"进程退出码 {(exitCode is int code ? $"0x{code:X8}" : "未知")}";
        }

        // 严格沙箱模式下不降级：隔离宿主没能就绪就按启动失败处理，不以普通进程运行插件
        if (launch.Status.IsIsolated && IsStrictSandboxRequired())
        {
            launch.Dispose();
            try { pipeServer.Dispose(); } catch { }
            if (process is not null)
            {
                PluginSandbox.KillProcessTree(process);
                process.Dispose();
            }

            throw new PluginSandboxLaunchException($"严格沙箱模式下 {sandboxName} 宿主未能就绪：{degradeReason}");
        }

        if (launch.Status.IsIsolated)
        {
            _logger?.LogWarning("插件 {PluginId} 的 {Sandbox} 宿主未能就绪（{Reason}），降级为普通进程",
                pluginId, sandboxName, degradeReason);
        }

        // 清理隔离启动占用的资源与进程
        launch.Dispose();
        try { pipeServer.Dispose(); } catch { }
        if (process is not null)
        {
            PluginSandbox.KillProcessTree(process);
            process.Dispose();
        }

        var degradedLaunch = new PluginSandboxLaunch
        {
            Policy = sandboxPolicy,
            Status = PluginSandboxStatus.None($"{sandboxName} 启动失败，已降级：{degradeReason}")
        };
        var fallbackPipe = new PluginHostPipeServer(pipeName, null, ipcDirectory);
        Process fallbackProcess;
        try
        {
            fallbackProcess = PluginSandbox.StartPlain(
                hostExePath,
                arguments,
                environment,
                sandboxPolicy.WorkingDirectory,
                sandboxPolicy.ReadWriteDirectories.FirstOrDefault(),
                sandboxPolicy.ReadWriteDirectories.Skip(1).FirstOrDefault());
            // 降级宿主没有 AppContainer 的 Job 约束：单独绑定 KILL_ON_JOB_CLOSE，停止时子进程随宿主一起结束
            PluginSandbox.AttachKillOnCloseJob(fallbackProcess, degradedLaunch);
        }
        catch
        {
            degradedLaunch.Dispose();
            try { fallbackPipe.Dispose(); } catch { }
            throw;
        }

        var fallbackConnection = await WaitForHostConnectionAsync(fallbackPipe, fallbackProcess, cancellationToken, ipcToken).ConfigureAwait(false);
        if (fallbackConnection == HostConnectionOutcome.HandshakeFailed)
        {
            degradedLaunch.Dispose();
            try { fallbackPipe.Dispose(); } catch { }
            PluginSandbox.KillProcessTree(fallbackProcess);
            fallbackProcess.Dispose();
            throw new PluginSandboxLaunchException(HandshakeFailureMessage);
        }

        return new HostLaunchResult(fallbackProcess, degradedLaunch, fallbackPipe, fallbackConnection == HostConnectionOutcome.Connected);
    }

    private const string HandshakeFailureMessage = "插件宿主握手校验失败：连接来源不是本次启动的宿主进程";

    /// <summary>
    /// 等待宿主连接管道并校验握手；宿主在连接前退出时提前返回 <see cref="HostConnectionOutcome.ExitedBeforeConnect"/>，
    /// 避免空等握手超时。超时或调用方取消时抛出 <see cref="OperationCanceledException"/>。
    /// </summary>
    private static async Task<HostConnectionOutcome> WaitForHostConnectionAsync(
        PluginHostPipeServer pipeServer,
        Process process,
        CancellationToken cancellationToken,
        string expectedToken)
    {
        var connectTask = pipeServer.WaitForConnectionAsync(cancellationToken);
        // 宿主提前退出后连接等待会被放弃，观察其异常避免成为未观察任务异常
        _ = connectTask.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        while (true)
        {
            var completed = await Task.WhenAny(connectTask, Task.Delay(150, cancellationToken)).ConfigureAwait(false);
            if (completed == connectTask)
            {
                await connectTask.ConfigureAwait(false);
                return await VerifyHostHelloAsync(pipeServer, expectedToken, cancellationToken).ConfigureAwait(false)
                    ? HostConnectionOutcome.Connected
                    : HostConnectionOutcome.HandshakeFailed;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                await connectTask.ConfigureAwait(false);
                return HostConnectionOutcome.Connected;
            }

            bool exited;
            try { exited = process.HasExited; }
            catch { exited = true; }
            if (exited) return HostConnectionOutcome.ExitedBeforeConnect;
        }
    }

    /// <summary>
    /// 校验宿主握手：连接后的第一帧必须是携带本次启动令牌的 <see cref="PluginHello"/>。
    /// 令牌不符、首帧是别的消息或连接随即断开，都按握手失败处理。
    /// </summary>
    internal static async Task<bool> VerifyHostHelloAsync(
        PluginHostPipeServer pipeServer,
        string expectedToken,
        CancellationToken cancellationToken)
    {
        try
        {
            var json = await pipeServer.ReceiveRawAsync(cancellationToken).ConfigureAwait(false);
            return json is not null
                   && PluginHostMessage.ParseFromHost(json) is PluginHello hello
                   && string.Equals(hello.Token, expectedToken, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            return false;
        }
    }

    private static Task CleanupProcessAsync(Process? process, PluginHostPipeServer pipeServer)
    {
        try { pipeServer.Dispose(); } catch { }
        PluginSandbox.KillProcessTree(process);
        return Task.CompletedTask;
    }

    /// <summary>停止宿主进程：条件移除字典项、唤醒等待者、关闭管道、等待退出（超时强杀）。</summary>
    private async Task TerminateHostAsync(PluginHostProcess hostProcess, CancellationToken cancellationToken)
    {
        // 条件移除：条目已被监听器清理或从未注册时不动其它实例
        _runningHosts.TryRemove(new KeyValuePair<string, PluginHostProcess>(hostProcess.PluginId, hostProcess));
        hostProcess.SetCrashed();
        try { hostProcess.PipeServer.Dispose(); } catch { }
        try
        {
            if (!hostProcess.Process.HasExited)
            {
                using var exitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                exitCts.CancelAfter(TimeSpan.FromSeconds(5));
                try { await hostProcess.Process.WaitForExitAsync(exitCts.Token); }
                catch (OperationCanceledException) { PluginSandbox.KillProcessTree(hostProcess.Process); }
            }
        }
        catch { /* 进程可能已自行退出 */ }
        hostProcess.SandboxLaunch?.Dispose();
        hostProcess.ListenerCts.Cancel();
    }

    public async Task StopPluginAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        if (_runningHosts.TryRemove(pluginId, out var hostProcess))
        {
            await TerminateHostAsync(hostProcess, cancellationToken);
        }
    }

    public async Task<PluginOperationResult> ExecutePluginCommandAsync(string pluginId, string methodName, string? argumentsJson = null, CancellationToken cancellationToken = default)
    {
        if (!_runningHosts.TryGetValue(pluginId, out var hostProcess))
        {
            return PluginOperationResult.ErrorResult("Plugin host not found", pluginId);
        }

        hostProcess.StartNewCommand();
        hostProcess.BeginOperation();
        try
        {
            var command = new ExecutePluginCommand
            {
                Type = nameof(ExecutePluginCommand),
                PluginId = hostProcess.PluginId,
                MethodName = methodName,
                ArgumentsJson = argumentsJson
            };

            await hostProcess.PipeServer.SendMessageAsync(command, cancellationToken);

            return await hostProcess.WaitForResultAsync().WaitAsync(cancellationToken);
        }
        finally
        {
            hostProcess.EndOperation();
        }
    }

    public async Task<PluginOperationResult> ExecutePluginEventAsync(
        string pluginId,
        string eventName,
        string? payloadJson,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (!_runningHosts.TryGetValue(pluginId, out var hostProcess))
        {
            return PluginOperationResult.ErrorResult("Plugin host not found", pluginId);
        }

        hostProcess.StartNewCommand();
        hostProcess.BeginOperation();

        var message = new PluginEventMessage
        {
            Type = nameof(PluginEventMessage),
            PluginId = hostProcess.PluginId,
            EventName = eventName,
            PayloadJson = payloadJson
        };

        try
        {
            await hostProcess.PipeServer.SendMessageAsync(message, cancellationToken);
            return await hostProcess.WaitForResultAsync().WaitAsync(timeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            // 事件超时：宿主可能仍卡在插件代码里，迟到的回执无法与后续命令区分，
            // 直接回收宿主进程，下次命令按需重启，避免污染下一条命令的结果。
            _logger?.LogWarning("插件 {PluginId} 事件 {Event} 处理超时（{Timeout} 秒），回收宿主进程",
                pluginId, eventName, timeout.TotalSeconds);
            await StopPluginAsync(pluginId, CancellationToken.None).ConfigureAwait(false);
            return PluginOperationResult.ErrorResult(
                $"事件处理超时（{timeout.TotalSeconds:0} 秒），已回收插件宿主", pluginId);
        }
        finally
        {
            hostProcess.EndOperation();
        }
    }

    public IReadOnlyList<PluginHostInfo> GetRunningPlugins()
    {
        return _runningHosts.Values.Select(p => new PluginHostInfo
        {
            HostId = p.HostId,
            PluginId = p.PluginId,
            StartedAt = p.StartedAt,
            IsRunning = p.IsRunning
        }).ToList();
    }

    public void ForceTerminate(string pluginId)
    {
        if (_runningHosts.TryRemove(pluginId, out var hostProcess))
        {
            try
            {
                hostProcess.SetCrashed();
                hostProcess.PipeServer.Dispose();
                PluginSandbox.KillProcessTree(hostProcess.Process);
            }
            catch
            {
                // Ignore cleanup errors
            }
            hostProcess.SandboxLaunch?.Dispose();
            hostProcess.ListenerCts.Cancel();
        }
    }

    public PluginSandboxStatus GetSandboxStatus(string pluginId)
        => _sandboxStatuses.TryGetValue(pluginId, out var status)
            ? status
            : PluginSandboxStatus.None("插件宿主尚未启动");

    /// <summary>
    /// 严格沙箱开关：置为 1/true 时，Sandbox 模式插件在 OS 沙箱不可用或启动失败时拒绝运行，
    /// 不再自动降级为普通进程。
    /// </summary>
    public const string StrictSandboxEnvironmentVariable = "HD2MIMNT_PLUGIN_REQUIRE_SANDBOX";

    private static bool IsStrictSandboxRequired()
    {
        var value = Environment.GetEnvironmentVariable(StrictSandboxEnvironmentVariable);
        return value is "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 插件宿主的内存上限（仅在 OS 沙箱生效时约束进程）：
    /// <see cref="MemoryLimitEnvironmentVariable"/> 以 MB 为单位覆盖，0 表示不限制；未设置时默认 4096 MB。
    /// </summary>
    public const string MemoryLimitEnvironmentVariable = "HD2MIMNT_PLUGIN_MAX_MEMORY_MB";

    private const int DefaultMemoryLimitMb = 4096;

    private static long GetPluginMemoryLimitBytes()
    {
        var raw = Environment.GetEnvironmentVariable(MemoryLimitEnvironmentVariable);
        var megabytes = int.TryParse(raw, out var parsed) && parsed >= 0 ? parsed : DefaultMemoryLimitMb;
        return (long)megabytes * 1024 * 1024;
    }

    /// <summary>宿主没有命令/事件在执行且持续空闲超过该时长后回收进程，下次使用按需重启。</summary>
    private static readonly TimeSpan HostIdleTimeout = TimeSpan.FromMinutes(10);

    private Timer? _idleReaper;

    /// <summary>启动空闲回收计时器；每个管理器实例只建一次。</summary>
    private void EnsureIdleReaper()
    {
        if (Volatile.Read(ref _idleReaper) is not null) return;
        var created = new Timer(ReapIdleHosts, null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
        if (Interlocked.CompareExchange(ref _idleReaper, created, null) is not null)
        {
            created.Dispose();
        }
    }

    /// <summary>定时扫描：回收空闲超时的宿主。计时器回调里的异常必须吞掉，否则会终止进程。</summary>
    private void ReapIdleHosts(object? state)
    {
        try
        {
            foreach (var hostProcess in _runningHosts.Values)
            {
                if (hostProcess.IsIdleFor(HostIdleTimeout))
                {
                    _ = ReapIdleHostAsync(hostProcess);
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "扫描空闲插件宿主失败");
        }
    }

    private async Task ReapIdleHostAsync(PluginHostProcess hostProcess)
    {
        try
        {
            await StopPluginAsync(hostProcess.PluginId, CancellationToken.None).ConfigureAwait(false);
            _logger?.LogInformation("插件 {PluginId} 宿主空闲超过 {Minutes} 分钟，已回收", hostProcess.PluginId, HostIdleTimeout.TotalMinutes);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "回收空闲插件 {PluginId} 宿主失败", hostProcess.PluginId);
        }
    }

    private async Task ListenForMessagesAsync(PluginHostProcess hostProcess, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var json = await hostProcess.PipeServer.ReceiveRawAsync(cancellationToken);
                if (json is null) break; // 管道已关闭

                switch (PluginHostMessage.ParseFromHost(json))
                {
                    case PluginCompletedResponse completed:
                    {
                        var (message, messageViolation) = Sanitize(completed.ResultJson);
                        if (messageViolation is not null)
                        {
                            await HandleViolationAsync(hostProcess, $"命令结果包含真实密钥：{messageViolation}", cancellationToken);
                            return;
                        }

                        var (errors, errorsViolation) = Sanitize(completed.Errors is null
                            ? null
                            : string.Join("; ", completed.Errors));
                        if (errorsViolation is not null)
                        {
                            await HandleViolationAsync(hostProcess, $"命令错误信息包含真实密钥：{errorsViolation}", cancellationToken);
                            return;
                        }

                        // 声明式界面同属插件输出，同样要过密钥扫描：一旦回传内容含真实密钥立即终止
                        var (uiJson, uiViolation) = Sanitize(completed.UiJson);
                        if (uiViolation is not null)
                        {
                            await HandleViolationAsync(hostProcess, $"界面内容包含真实密钥：{uiViolation}", cancellationToken);
                            return;
                        }

                        var (dataJson, dataViolation) = Sanitize(completed.DataJson);
                        if (dataViolation is not null)
                        {
                            await HandleViolationAsync(hostProcess, $"界面数据包含真实密钥：{dataViolation}", cancellationToken);
                            return;
                        }

                        hostProcess.SetCompleted(new PluginOperationResult
                        {
                            Success = completed.Success,
                            Message = message,
                            Error = string.IsNullOrEmpty(errors) ? null : errors,
                            UiJson = uiJson,
                            DataJson = dataJson
                        });
                        break;
                    }

                    case PluginErrorResponse error:
                    {
                        var (text, violation) = Sanitize($"{error.ErrorMessage}\n{error.StackTrace}");
                        if (violation is not null)
                        {
                            await HandleViolationAsync(hostProcess, $"错误信息包含真实密钥：{violation}", cancellationToken);
                            return;
                        }

                        hostProcess.SetError(text ?? "插件执行失败");
                        break;
                    }

                    case PluginLogMessage log:
                    {
                        var (message, violation) = Sanitize(log.Message);
                        if (violation is not null)
                        {
                            await HandleViolationAsync(hostProcess, $"日志包含真实密钥：{violation}", cancellationToken);
                            return;
                        }

                        var (exception, exceptionViolation) = Sanitize(log.Exception);
                        if (exceptionViolation is not null)
                        {
                            await HandleViolationAsync(hostProcess, $"异常信息包含真实密钥：{exceptionViolation}", cancellationToken);
                            return;
                        }

                        // 级别只由 LogLevel 表达，正文不再重复 [Info]，避免与行首级别列打架；
                        // 插件身份改由 ILogger 类别承担（Plugin.<id>），从而可以按插件过滤。
                        var pluginLogger = ResolvePluginLogger(hostProcess.PluginId);
                        var pluginLevel = ParseLogLevel(log.Level);
                        if (pluginLogger is null || !pluginLogger.IsEnabled(pluginLevel)) break;

                        var pluginText = string.IsNullOrEmpty(exception)
                            ? message ?? string.Empty
                            : $"{message}{Environment.NewLine}{exception}";
                        pluginLogger.Log(pluginLevel, "{Message}", pluginText);
                        break;
                    }

                    case PluginAiRequest aiRequest:
                    {
                        var auditStartedAt = DateTime.UtcNow;
                        PluginAiOutcome outcome;
                        if (!hostProcess.IsOperationInFlight)
                        {
                            // AI 只在命令/事件执行期间可用：宿主空闲时后台线程发起的调用一律拒绝，
                            // 防止插件在用户无感知的情况下持续消耗额度
                            outcome = PluginAiOutcome.Fail("已拒绝：AI 调用只能在插件命令或事件处理期间发起");
                            await RecordAiAuditAsync(hostProcess, aiRequest, outcome, auditStartedAt);
                            await hostProcess.PipeServer.SendMessageAsync(new PluginAiResponse
                            {
                                Type = nameof(PluginAiResponse),
                                PluginId = hostProcess.PluginId,
                                RequestId = aiRequest.RequestId,
                                Success = false,
                                Error = outcome.Error
                            }, cancellationToken);
                            break;
                        }

                        if (_aiBroker is null)
                        {
                            outcome = PluginAiOutcome.Fail("AI 能力未启用");
                            await RecordAiAuditAsync(hostProcess, aiRequest, outcome, auditStartedAt);
                            await hostProcess.PipeServer.SendMessageAsync(new PluginAiResponse
                            {
                                Type = nameof(PluginAiResponse),
                                PluginId = hostProcess.PluginId,
                                RequestId = aiRequest.RequestId,
                                Success = false,
                                Error = "AI 能力未启用"
                            }, cancellationToken);
                            break;
                        }

                        outcome = await _aiBroker.HandleAsync(aiRequest, hostProcess.PluginId, cancellationToken);
                        // 无论成功、被拒绝还是触发安全策略，AI 调用都先落审计再决定后续处理
                        await RecordAiAuditAsync(hostProcess, aiRequest, outcome, auditStartedAt);
                        if (outcome.Fatal)
                        {
                            await HandleViolationAsync(
                                hostProcess,
                                outcome.FatalReason ?? "插件 AI 请求触发安全策略",
                                cancellationToken);
                            return;
                        }

                        await hostProcess.PipeServer.SendMessageAsync(new PluginAiResponse
                        {
                            Type = nameof(PluginAiResponse),
                            PluginId = hostProcess.PluginId,
                            RequestId = aiRequest.RequestId,
                            Success = outcome.Success,
                            Content = outcome.Content,
                            Error = outcome.Error,
                            TokensUsed = outcome.TokensUsed
                        }, cancellationToken);
                        break;
                    }

                    case PluginDataRequest dataRequest:
                    {
                        // 负载由插件构造，属于插件出口文本：命中真实密钥按安全违规终止，疑似格式脱敏后继续
                        var (payload, payloadViolation) = Sanitize(dataRequest.PayloadJson);
                        if (payloadViolation is not null)
                        {
                            await HandleViolationAsync(hostProcess, $"数据请求包含真实密钥：{payloadViolation}", cancellationToken);
                            return;
                        }

                        var auditStartedAt = DateTime.UtcNow;
                        PluginDataOutcome outcome;
                        if (_dataBroker is null)
                        {
                            outcome = PluginDataOutcome.Fail("插件数据能力未启用");
                        }
                        else
                        {
                            try
                            {
                                outcome = await _dataBroker.HandleAsync(
                                    dataRequest.Capability, dataRequest.Operation, payload,
                                    hostProcess.PluginId, cancellationToken)
                                    ?? PluginDataOutcome.Fail("数据代理未返回结果");
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                // 代理异常只拒绝本次请求，不能让监听循环退出（否则宿主会被误判为崩溃）
                                _logger?.LogWarning(ex, "插件 {PluginId} 数据请求处理异常：{Capability}/{Operation}",
                                    hostProcess.PluginId, dataRequest.Capability, dataRequest.Operation);
                                outcome = PluginDataOutcome.Fail(ex.Message);
                            }
                        }

                        await RecordDataAuditAsync(hostProcess, dataRequest, payload, outcome, auditStartedAt);

                        // 回传给插件的结果同样脱敏疑似凭据（模组描述等用户数据可能包含敏感格式串）
                        await hostProcess.PipeServer.SendMessageAsync(new PluginDataResponse
                        {
                            Type = nameof(PluginDataResponse),
                            PluginId = hostProcess.PluginId,
                            RequestId = dataRequest.RequestId,
                            Success = outcome.Success,
                            ResultJson = outcome.ResultJson is null ? null : _secretGuard.Redact(outcome.ResultJson),
                            Error = outcome.Error is null ? null : _secretGuard.Redact(outcome.Error)
                        }, cancellationToken);
                        break;
                    }

                    case PluginAuditMessage auditMessage:
                    {
                        await RecordHostReportedAuditAsync(hostProcess, auditMessage);
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            return; // 正常停止路径由 TerminateHostAsync 负责清理
        }
        catch
        {
            // 管道断开或读取失败：宿主异常退出，落到底部统一清理
        }

        // 宿主异常退出：条件移除后清理进程与管道，避免残留
        if (_runningHosts.TryRemove(new KeyValuePair<string, PluginHostProcess>(hostProcess.PluginId, hostProcess)))
        {
            hostProcess.SetCrashed();
            try { hostProcess.PipeServer.Dispose(); } catch { }
            PluginSandbox.KillProcessTree(hostProcess.Process);
            hostProcess.SandboxLaunch?.Dispose();
            hostProcess.ListenerCts.Cancel();
        }
    }

    private string ResolveAuditTraceId(PluginHostProcess hostProcess)
        => _auditContext?.CurrentTraceId(hostProcess.PluginId) ?? hostProcess.InitializationTraceId;

    private static string SerializeAuditDetail(object detail)
        => JsonSerializer.Serialize(detail, PluginDataJson.Options);

    private static object? ParseJsonOrRaw(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static string TruncateForAudit(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length <= maxLength ? text : text[..maxLength] + "…";
    }

    private static string DescribeResult(string? resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson)) return "无返回数据";
        try
        {
            using var document = JsonDocument.Parse(resultJson);
            return document.RootElement.ValueKind switch
            {
                JsonValueKind.Array => $"返回 {document.RootElement.GetArrayLength()} 项",
                JsonValueKind.Object => "返回对象",
                JsonValueKind.String => "返回文本",
                _ => "返回数据"
            };
        }
        catch (JsonException)
        {
            return "返回非 JSON 文本";
        }
    }

    private async Task RecordHostStartAuditAsync(string pluginId, PluginHostProcess hostProcess, bool success, string? error)
    {
        if (_auditService is null) return;

        var traceId = hostProcess.InitializationTraceId;
        var now = DateTime.UtcNow;
        var sandbox = hostProcess.SandboxLaunch?.Status ?? PluginSandboxStatus.None("未记录");
        await _auditService.RecordAsync(new PluginAuditEntry
        {
            Id = traceId,
            TraceId = traceId,
            PluginId = pluginId,
            Kind = PluginAuditKinds.Host,
            Action = "host.start",
            Summary = success
                ? $"插件宿主进程已启动（沙箱：{sandbox.DisplayName}）"
                : $"插件宿主进程启动失败：{error}",
            DetailJson = SerializeAuditDetail(new Dictionary<string, object?>
            {
                ["hostId"] = hostProcess.HostId.ToString(),
                ["success"] = success,
                ["error"] = error,
                ["sandbox"] = sandbox.Kind.ToString(),
                ["sandboxIsolated"] = sandbox.IsIsolated,
                ["sandboxReason"] = sandbox.Reason
            }),
            Status = success ? PluginAuditStatuses.Success : PluginAuditStatuses.Failed,
            StartedAt = hostProcess.StartedAt,
            DurationMs = Math.Max(0, (long)(now - hostProcess.StartedAt).TotalMilliseconds)
        });

        // Sandbox 模式下没能隔离就运行：单独落一条安全记录，不让降级原因淹没在 host.start 的详情里
        if (success
            && hostProcess.SandboxLaunch?.Policy.SandboxEnabled == true
            && !sandbox.IsIsolated)
        {
            await _auditService.RecordAsync(new PluginAuditEntry
            {
                PluginId = pluginId,
                TraceId = traceId,
                ParentId = traceId,
                Kind = PluginAuditKinds.Security,
                Action = "sandbox.degraded",
                Summary = $"OS 沙箱未生效，插件以普通进程运行：{sandbox.Reason}",
                DetailJson = SerializeAuditDetail(new Dictionary<string, object?>
                {
                    ["sandbox"] = sandbox.Kind.ToString(),
                    ["isolated"] = false,
                    ["reason"] = sandbox.Reason
                }),
                Status = PluginAuditStatuses.Failed,
                IsSensitive = true,
                StartedAt = now,
                DurationMs = 0
            });
        }
    }

    private async Task RecordChildAuditAsync(
        PluginHostProcess hostProcess,
        string kind,
        string action,
        string summary,
        object? detail,
        string status,
        DateTime startedAt,
        long durationMs,
        bool sensitive = false)
    {
        if (_auditService is null) return;

        var traceId = ResolveAuditTraceId(hostProcess);
        await _auditService.RecordAsync(new PluginAuditEntry
        {
            PluginId = hostProcess.PluginId,
            TraceId = traceId,
            ParentId = traceId,
            Kind = kind,
            Action = action,
            Summary = summary,
            DetailJson = detail is null ? null : SerializeAuditDetail(detail),
            Status = status,
            IsSensitive = sensitive,
            StartedAt = startedAt,
            DurationMs = Math.Max(0, durationMs)
        });
    }

    private async Task RecordAiAuditAsync(PluginHostProcess hostProcess, PluginAiRequest request, PluginAiOutcome outcome, DateTime startedAt)
    {
        if (_auditService is null) return;

        var status = outcome.Fatal
            ? PluginAuditStatuses.Blocked
            : outcome.Success
                ? PluginAuditStatuses.Success
                : IsDeniedError(outcome.Error) ? PluginAuditStatuses.Denied : PluginAuditStatuses.Failed;

        var summary = outcome.Success
            ? $"调用 AI（消耗 {outcome.TokensUsed} tokens）"
            : outcome.Fatal
                ? $"AI 调用被安全策略拦截：{outcome.FatalReason ?? outcome.Error}"
                : $"AI 调用失败：{outcome.Error}";

        var detail = new Dictionary<string, object?>
        {
            ["promptPreview"] = TruncateForAudit(request.Prompt, 300),
            ["systemPromptPreview"] = TruncateForAudit(request.SystemPrompt, 160),
            ["success"] = outcome.Success,
            ["tokensUsed"] = outcome.TokensUsed,
            ["responsePreview"] = TruncateForAudit(outcome.Content, 400),
            ["error"] = outcome.Error,
            ["blocked"] = outcome.Fatal
        };

        await RecordChildAuditAsync(
            hostProcess,
            PluginAuditKinds.Ai,
            "ai.complete",
            summary,
            detail,
            status,
            startedAt,
            (long)(DateTime.UtcNow - startedAt).TotalMilliseconds,
            sensitive: true);
    }

    private async Task RecordDataAuditAsync(
        PluginHostProcess hostProcess,
        PluginDataRequest request,
        string? sanitizedPayload,
        PluginDataOutcome outcome,
        DateTime startedAt)
    {
        if (_auditService is null) return;

        var action = $"{request.Capability}.{request.Operation}";
        var status = outcome.Success
            ? PluginAuditStatuses.Success
            : IsDeniedError(outcome.Error) ? PluginAuditStatuses.Denied : PluginAuditStatuses.Failed;

        var summary = outcome.Success
            ? $"读取 {action}（{DescribeResult(outcome.ResultJson)}）"
            : $"数据请求 {action} 失败：{outcome.Error}";

        var detail = new Dictionary<string, object?>
        {
            ["capability"] = request.Capability,
            ["operation"] = request.Operation,
            ["request"] = ParseJsonOrRaw(sanitizedPayload),
            ["success"] = outcome.Success,
            ["resultBytes"] = outcome.ResultJson?.Length ?? 0,
            ["resultSummary"] = outcome.Success ? DescribeResult(outcome.ResultJson) : null,
            ["error"] = outcome.Error
        };

        // 文件内容读取不保留内容摘要，仅记录字节数，避免把模组内容写入审计日志
        var isFileRead = string.Equals(request.Operation, PluginDataOperations.ReadFile, StringComparison.OrdinalIgnoreCase);
        await RecordChildAuditAsync(
            hostProcess,
            PluginAuditKinds.Data,
            action,
            summary,
            detail,
            status,
            startedAt,
            (long)(DateTime.UtcNow - startedAt).TotalMilliseconds,
            sensitive: isFileRead);
    }

    private async Task RecordHostReportedAuditAsync(PluginHostProcess hostProcess, PluginAuditMessage message)
    {
        if (_auditService is null) return;

        // 宿主只能上报存储/配置两类本地操作；其它类别一律归为 host 并加前缀，
        // 插件不能借此伪造 command、security、ai 等类别的审计记录
        var reportedKind = message.Kind?.Trim().ToLowerInvariant();
        var isKnownKind = reportedKind is PluginAuditKinds.Storage or PluginAuditKinds.Config;
        var kind = isKnownKind ? reportedKind! : PluginAuditKinds.Host;
        var reportedAction = string.IsNullOrWhiteSpace(message.Action) ? "unknown" : message.Action;
        var action = isKnownKind
            ? reportedAction
            : $"report.{(reportedAction.Length > 64 ? reportedAction[..64] : reportedAction)}";

        // 配额：超出每分钟上限的上报直接丢弃，被丢弃的条数在下一个窗口合并成一条记录
        if (!hostProcess.TryTakeAuditQuota(out var suppressed))
        {
            return;
        }

        if (suppressed > 0)
        {
            await RecordChildAuditAsync(
                hostProcess,
                PluginAuditKinds.Host,
                "audit.suppressed",
                $"宿主上报过于频繁，上一分钟已丢弃 {suppressed} 条审计上报",
                new Dictionary<string, object?> { ["suppressed"] = suppressed },
                PluginAuditStatuses.Failed,
                DateTime.UtcNow,
                0);
        }

        var summary = string.IsNullOrWhiteSpace(message.Target)
            ? $"{kind} {action}"
            : $"{kind} {action}：{message.Target}";

        if (!message.Success && !string.IsNullOrWhiteSpace(message.Error))
        {
            summary += $" 失败：{message.Error}";
        }

        await RecordChildAuditAsync(
            hostProcess,
            kind,
            action,
            summary,
            new Dictionary<string, object?>
            {
                ["target"] = message.Target,
                ["detail"] = message.Detail,
                ["success"] = message.Success,
                ["error"] = message.Error
            },
            message.Success
                ? PluginAuditStatuses.Success
                : IsDeniedError(message.Error) ? PluginAuditStatuses.Denied : PluginAuditStatuses.Failed,
            DateTime.UtcNow,
            0,
            sensitive: true);
    }

    private async Task RecordSecurityAuditAsync(PluginHostProcess hostProcess, string reason)
    {
        if (_auditService is null) return;

        var traceId = ResolveAuditTraceId(hostProcess);
        await _auditService.RecordAsync(new PluginAuditEntry
        {
            PluginId = hostProcess.PluginId,
            TraceId = traceId,
            ParentId = traceId,
            Kind = PluginAuditKinds.Security,
            Action = "security.violation",
            Summary = $"安全策略拦截：{reason}",
            DetailJson = SerializeAuditDetail(new Dictionary<string, object?>
            {
                ["reason"] = reason,
                ["blocked"] = true
            }),
            Status = PluginAuditStatuses.Blocked,
            IsSensitive = true,
            StartedAt = DateTime.UtcNow
        });
    }

    private static bool IsDeniedError(string? error)
        => error is not null
           && (error.Contains("权限", StringComparison.Ordinal)
               || error.Contains("拒绝", StringComparison.Ordinal)
               || error.Contains("未启用", StringComparison.Ordinal)
               || error.Contains("disabled", StringComparison.OrdinalIgnoreCase)
               || error.Contains("not found", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 每个插件一个 ILogger 类别（Plugin.&lt;id&gt;）：日志里显示为 plugin:hello，
    /// 同时为“按插件单独配置/过滤级别”留下入口。未注入工厂时退回宿主 logger。
    /// </summary>
    private ILogger? ResolvePluginLogger(string pluginId) =>
        _loggerFactory is null
            ? _logger
            : _pluginLoggers.GetOrAdd(pluginId, id => _loggerFactory.CreateLogger($"Plugin.{id}"));

    /// <summary>
    /// 插件自报级别 → 宿主 LogLevel。显式覆盖所有已知写法，
    /// 避免以后新增级别（Fatal/Critical/Trace）落进 default 被静默降级。
    /// </summary>
    private static LogLevel ParseLogLevel(string level) => level?.Trim().ToLowerInvariant() switch
    {
        "trace" => LogLevel.Trace,
        "debug" => LogLevel.Debug,
        "info" or "information" => LogLevel.Information,
        "warn" or "warning" => LogLevel.Warning,
        "error" => LogLevel.Error,
        "fatal" or "critical" => LogLevel.Critical,
        _ => LogLevel.Information,
    };

    /// <summary>
    /// 插件可控文本的统一出口：命中真实密钥返回违规原因（调用方负责终止），
    /// 命中凭据格式则脱敏后继续，避免把可疑内容原样落库或写日志。
    /// </summary>
    private (string? Text, string? Violation) Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return (text, null);
        }

        var scan = _secretGuard.Scan(text);
        if (scan.IsFatal)
        {
            return (null, scan.Reason);
        }

        if (scan.IsViolation)
        {
            _logger?.LogWarning("插件输出包含疑似凭据，已脱敏：{Reason}", scan.Reason);
        }

        return (_secretGuard.Redact(text), null);
    }

    /// <summary>
    /// 立即掐断：给出明确结果 → 停用插件并记录安全事件 → 强杀宿主进程。
    /// 顺序不可颠倒，否则停用过程中的重试可能重新拉起宿主。
    /// </summary>
    private async Task HandleViolationAsync(
        PluginHostProcess hostProcess,
        string reason,
        CancellationToken cancellationToken)
    {
        _logger?.LogCritical(
            "插件 {PluginId} 触发密钥安全策略，立即终止：{Reason}",
            hostProcess.PluginId,
            reason);

        hostProcess.SetSecurityViolation(reason);

        await RecordSecurityAuditAsync(hostProcess, reason);

        if (_securityReporter is not null)
        {
            try
            {
                await _securityReporter.ReportViolationAsync(hostProcess.PluginId, reason, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "记录插件 {PluginId} 安全事件失败", hostProcess.PluginId);
            }
        }

        ForceTerminate(hostProcess.PluginId);
    }
}
