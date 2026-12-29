namespace HD2Mimnt.Core.Interfaces;

/// <summary>一次宿主事件通知：标准事件名 + 负载 JSON（camelCase，对应 PluginSDK DTO）。</summary>
public sealed record PluginEvent(string Name, string PayloadJson);

/// <summary>
/// 插件事件分发器：把宿主事件非阻塞地投递给声明了对应事件的已启用插件。
/// 事件只做通知，失败与超时只记日志，不阻断导入、删除与部署主流程。
/// </summary>
public interface IPluginEventDispatcher
{
    /// <summary>异步入队事件（立即返回，不阻塞调用方）；由后台队列逐个插件投递。</summary>
    void Publish(PluginEvent pluginEvent);

    /// <summary>立即分发事件并等待全部目标插件处理完成（测试与需要同步确认的场景使用）。</summary>
    Task DispatchNowAsync(PluginEvent pluginEvent, CancellationToken cancellationToken = default);
}
