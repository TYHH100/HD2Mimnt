using System.Diagnostics;
using HD2Mimnt.Core.Interfaces;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// Represents a running plugin host process
/// </summary>
internal class PluginHostProcess
{
    public Guid HostId { get; }
    public string PluginId { get; }
    public Process Process { get; }
    public PluginHostPipeServer PipeServer { get; }
    public DateTime StartedAt { get; }
    public bool IsRunning { get; private set; } = true;

    /// <summary>监听循环的取消源，与宿主同生命周期，不随启动调用方令牌取消。</summary>
    public CancellationTokenSource ListenerCts { get; } = new();

    private TaskCompletionSource<PluginOperationResult> _currentCommand =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public PluginHostProcess(Guid hostId, string pluginId, Process process, PluginHostPipeServer pipeServer)
    {
        HostId = hostId;
        PluginId = pluginId;
        Process = process;
        PipeServer = pipeServer;
        StartedAt = DateTime.UtcNow;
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
