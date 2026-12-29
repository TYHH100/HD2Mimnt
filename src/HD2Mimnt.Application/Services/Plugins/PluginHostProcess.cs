using System.Diagnostics;
using HD2Mimnt.Core.Interfaces;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// Represents a running plugin host process
/// </summary>
internal class PluginHostProcess
{
    /// <summary>宿主每分钟最多上报的审计条数；超出部分直接丢弃，防止插件刷库。</summary>
    public const int MaxHostAuditEntriesPerMinute = 300;

    public Guid HostId { get; }
    public string PluginId { get; }
    public Process Process { get; }
    public PluginHostPipeServer PipeServer { get; }
    public DateTime StartedAt { get; }
    public bool IsRunning { get; private set; } = true;

    /// <summary>监听循环的取消源，与宿主同生命周期，不随启动调用方令牌取消。</summary>
    public CancellationTokenSource ListenerCts { get; } = new();

    /// <summary>宿主启动/初始化阶段的审计追踪标识：初始化期间产生的存储、配置操作归入这条链路。</summary>
    public string InitializationTraceId { get; } = Guid.NewGuid().ToString("N");

    private TaskCompletionSource<PluginOperationResult> _currentCommand =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// 正在执行的操作数（加载握手、命令、事件）。构造时为 1 表示加载握手正在进行；
    /// 只有操作进行期间才接受插件发起的 AI 请求，宿主空闲时后台线程的调用一律拒绝。
    /// </summary>
    private int _operationsInFlight = 1;

    /// <summary>最近一次进入空闲的时刻；有操作在执行时为 <see cref="DateTime.MaxValue"/>。</summary>
    private DateTime _idleSinceUtc = DateTime.MaxValue;

    public PluginHostProcess(Guid hostId, string pluginId, Process process, PluginHostPipeServer pipeServer, PluginSandboxLaunch? sandboxLaunch = null)
    {
        HostId = hostId;
        PluginId = pluginId;
        Process = process;
        PipeServer = pipeServer;
        SandboxLaunch = sandboxLaunch;
        StartedAt = DateTime.UtcNow;
    }

    /// <summary>本次宿主启动的沙箱资源（SID/Job Object 等），随宿主停止释放。</summary>
    public PluginSandboxLaunch? SandboxLaunch { get; }

    public bool IsOperationInFlight => Volatile.Read(ref _operationsInFlight) > 0;

    public void BeginOperation()
    {
        _idleSinceUtc = DateTime.MaxValue;
        Interlocked.Increment(ref _operationsInFlight);
    }

    public void EndOperation()
    {
        if (Interlocked.Decrement(ref _operationsInFlight) <= 0 && Volatile.Read(ref _operationsInFlight) == 0)
        {
            _idleSinceUtc = DateTime.UtcNow;
        }
    }

    /// <summary>是否已持续空闲达到 <paramref name="idleTimeout"/>。</summary>
    public bool IsIdleFor(TimeSpan idleTimeout)
    {
        var idleSince = _idleSinceUtc;
        return !IsOperationInFlight && idleSince != DateTime.MaxValue && DateTime.UtcNow - idleSince >= idleTimeout;
    }

    private long _auditWindowStartTicks = DateTime.UtcNow.Ticks;
    private int _auditWindowCount;
    private int _auditSuppressed;

    /// <summary>
    /// 宿主上报审计的每分钟配额。监听循环单线程逐条处理，这里不需要加锁。
    /// 返回 false 表示本条丢弃；<paramref name="suppressed"/> 给出刚结束的窗口里被丢弃的条数。
    /// </summary>
    public bool TryTakeAuditQuota(out int suppressed)
    {
        suppressed = 0;
        var now = DateTime.UtcNow.Ticks;
        if (now - _auditWindowStartTicks > TimeSpan.TicksPerMinute)
        {
            suppressed = _auditSuppressed;
            _auditSuppressed = 0;
            _auditWindowCount = 0;
            _auditWindowStartTicks = now;
        }

        if (_auditWindowCount >= MaxHostAuditEntriesPerMinute)
        {
            _auditSuppressed++;
            return false;
        }

        _auditWindowCount++;
        return true;
    }

    public void SetCompleted(PluginOperationResult result)
    {
        _currentCommand.TrySetResult(result);
    }

    public void SetError(string error)
    {
        _currentCommand.TrySetResult(new PluginOperationResult { Success = false, Error = error });
    }

    public void SetCrashed()
    {
        IsRunning = false;
        _currentCommand.TrySetResult(new PluginOperationResult { Success = false, Error = "Plugin host process crashed" });
    }

    /// <summary>安全违规：给出明确原因，避免上层只看到“进程崩溃”。</summary>
    public void SetSecurityViolation(string reason)
    {
        IsRunning = false;
        _currentCommand.TrySetResult(new PluginOperationResult { Success = false, Error = reason });
    }

    public Task<PluginOperationResult> WaitForResultAsync() => _currentCommand.Task;

    public void StartNewCommand()
    {
        // 旧等待者立即取消，避免被替换后永久挂起
        _currentCommand.TrySetCanceled();
        _currentCommand = new TaskCompletionSource<PluginOperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
