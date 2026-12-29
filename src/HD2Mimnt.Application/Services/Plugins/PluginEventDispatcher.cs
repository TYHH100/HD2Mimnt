using System.Text.Json;
using System.Threading.Channels;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.IPC;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.PluginSDK;
using Microsoft.Extensions.Logging;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// 插件事件分发器：把宿主事件非阻塞地投递给声明了对应事件的已启用插件。
///
/// 语义：
/// - <see cref="Publish"/> 只入队，立即返回，不阻塞导入/删除/部署主流程；
/// - 后台消费者逐个事件分发，每个插件经 <see cref="IPluginService.ExecutePluginEventAsync"/> 投递，
///   由服务层做启用/声明校验、按需拉起宿主并串行化；
/// - 插件失败、超时或崩溃只记日志与执行历史，不向调用方抛出。
/// </summary>
public sealed class PluginEventDispatcher : IPluginEventDispatcher
{
    private readonly IPluginService _pluginService;
    private readonly IPluginRepository _pluginRepository;
    private readonly ILogger<PluginEventDispatcher>? _logger;
    private readonly Channel<PluginEvent> _queue = Channel.CreateUnbounded<PluginEvent>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly object _consumerLock = new();
    private Task? _consumer;

    public PluginEventDispatcher(
        IPluginService pluginService,
        IPluginRepository pluginRepository,
        ILogger<PluginEventDispatcher>? logger = null)
    {
        _pluginService = pluginService;
        _pluginRepository = pluginRepository;
        _logger = logger;
    }

    public void Publish(PluginEvent pluginEvent)
    {
        if (pluginEvent is null || string.IsNullOrWhiteSpace(pluginEvent.Name))
        {
            return;
        }

        EnsureConsumer();
        if (!_queue.Writer.TryWrite(pluginEvent))
        {
            _logger?.LogWarning("插件事件入队失败：{Event}", pluginEvent.Name);
        }
    }

    private void EnsureConsumer()
    {
        if (_consumer is not null)
        {
            return;
        }

        lock (_consumerLock)
        {
            _consumer ??= Task.Run(ConsumeAsync);
        }
    }

    private async Task ConsumeAsync()
    {
        try
        {
            await foreach (var pluginEvent in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    await DispatchNowAsync(pluginEvent, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "分发插件事件失败：{Event}", pluginEvent.Name);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 进程退出，忽略
        }
    }

    public async Task DispatchNowAsync(PluginEvent pluginEvent, CancellationToken cancellationToken = default)
    {
        var normalized = PluginEventNames.Normalize(pluginEvent.Name);
        if (normalized is null)
        {
            _logger?.LogWarning("忽略未知插件事件：{Event}", pluginEvent.Name);
            return;
        }

        var plugins = await _pluginRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
        foreach (var plugin in plugins)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!plugin.Enabled)
            {
                continue;
            }

            if (!DeclaresEvent(plugin, normalized))
            {
                continue;
            }

            // 事件投递同样受权限门控：未授予 events.receive 的插件不会因此被拉起宿主
            if (!await _pluginService.CheckPermissionAsync(plugin.Id, PluginPermissions.EventsReceive, cancellationToken)
                    .ConfigureAwait(false))
            {
                _logger?.LogDebug("插件 {PluginId} 未授权 {Permission}，跳过事件 {Event}",
                    plugin.Id, PluginPermissions.EventsReceive, normalized);
                continue;
            }

            try
            {
                var result = await _pluginService.ExecutePluginEventAsync(
                    plugin.Id, normalized, pluginEvent.PayloadJson, cancellationToken).ConfigureAwait(false);

                if (!result.Success)
                {
                    _logger?.LogWarning("插件 {PluginId} 处理事件 {Event} 失败：{Error}",
                        plugin.Id, normalized, result.Error ?? result.Message);
                }
                else
                {
                    LogEventOutcome(plugin.Id, normalized, result);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "插件 {PluginId} 处理事件 {Event} 异常", plugin.Id, normalized);
            }
        }
    }

    private bool DeclaresEvent(Plugin plugin, string normalizedEvent)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(plugin.ManifestPath) || !File.Exists(plugin.ManifestPath))
            {
                return false;
            }

            var manifest = PluginManifestJson.Deserialize(File.ReadAllText(plugin.ManifestPath));
            if (manifest is null || manifest.IsWebPlugin)
            {
                return false;
            }

            return manifest.Events.Any(e =>
                string.Equals(PluginEventNames.Normalize(e), normalizedEvent, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger?.LogWarning(ex, "读取插件 {PluginId} 清单失败，跳过事件 {Event}", plugin.Id, normalizedEvent);
            return false;
        }
    }

    private void LogEventOutcome(string pluginId, string eventName, PluginOperationResult result)
    {
        if (string.IsNullOrWhiteSpace(result.Message) && string.IsNullOrWhiteSpace(result.DataJson))
        {
            return;
        }

        if (eventName == PluginEventNames.ModAnalyze && !string.IsNullOrWhiteSpace(result.DataJson))
        {
            try
            {
                var analysis = JsonSerializer.Deserialize<PluginAnalysisResult>(result.DataJson, PluginDataJson.Options);
                if (analysis is not null)
                {
                    _logger?.LogInformation(
                        "插件 {PluginId} 分析结果：问题 {IssueCount} 条，警告 {WarningCount} 条，建议 {RecommendationCount} 条",
                        pluginId, analysis.Issues.Count, analysis.Warnings.Count, analysis.Recommendations.Count);
                    foreach (var issue in analysis.Issues.Take(20))
                    {
                        _logger?.LogWarning("插件 {PluginId} 分析问题：{Issue}", pluginId, issue);
                    }
                    return;
                }
            }
            catch (JsonException)
            {
                // 非分析结果格式，按普通消息记录
            }
        }

        if (!string.IsNullOrWhiteSpace(result.Message))
        {
            _logger?.LogInformation("插件 {PluginId} 事件 {Event}：{Message}", pluginId, eventName, result.Message);
        }
    }
}
