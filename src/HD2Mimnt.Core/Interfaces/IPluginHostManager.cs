using HD2Mimnt.Core.IPC;

namespace HD2Mimnt.Core.Interfaces;

/// <summary>
/// Result of a plugin operation (Core layer version)
/// </summary>
public class PluginOperationResult
{
    public bool Success { get; set; }
    public string? Message { get; set; }
    public string? Error { get; set; }
    public object? Data { get; set; }

    /// <summary>插件回传的声明式界面更新（PluginUiUpdate 的 JSON），由 UI 层反序列化渲染。</summary>
    public string? UiJson { get; set; }

    /// <summary>WebView2 等富界面命令的结构化 JSON 结果。</summary>
    public string? DataJson { get; set; }

    public static PluginOperationResult SuccessResult(string? message = null, object? data = null)
    {
        return new PluginOperationResult
        {
            Success = true,
            Message = message,
            Data = data
        };
    }

    public static PluginOperationResult ErrorResult(string error, string? message = null)
    {
        return new PluginOperationResult
        {
            Success = false,
            Error = error,
            Message = message
        };
    }
}

/// <summary>
/// Manager for plugin host processes
/// </summary>
public interface IPluginHostManager
{
    /// <summary>
    /// Start a plugin host process
    /// </summary>
    Task<PluginOperationResult> StartPluginAsync(string pluginId, string assemblyPath, string manifestPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stop a running plugin
    /// </summary>
    Task StopPluginAsync(string pluginId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Execute a plugin command
    /// </summary>
    Task<PluginOperationResult> ExecutePluginCommandAsync(string pluginId, string methodName, string? argumentsJson = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// 向插件宿主投递事件通知。超时后宿主进程会被回收，避免迟到的回执污染后续命令。
    /// </summary>
    Task<PluginOperationResult> ExecutePluginEventAsync(string pluginId, string eventName, string? payloadJson, TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get all running plugin hosts
    /// </summary>
    IReadOnlyList<PluginHostInfo> GetRunningPlugins();

    /// <summary>
    /// Force terminate a plugin host
    /// </summary>
    void ForceTerminate(string pluginId);

    /// <summary>获取插件宿主最近一次启动使用的 OS 沙箱状态（未启动或 FullAccess 时 IsIsolated 为 false）。</summary>
    PluginSandboxStatus GetSandboxStatus(string pluginId);
}

/// <summary>
/// Information about a running plugin host
/// </summary>
public class PluginHostInfo
{
    public Guid HostId { get; set; }
    public string PluginId { get; set; } = string.Empty;
    public DateTime StartedAt { get; set; }
    public bool IsRunning { get; set; }
}
