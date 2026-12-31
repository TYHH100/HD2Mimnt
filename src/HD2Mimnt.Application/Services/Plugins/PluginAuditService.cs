using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// 插件审计服务：主程序侧唯一的审计写入入口。
/// 所有条目在落库前统一经过 <see cref="PluginAuditRedactor"/> 脱敏与敏感操作分类；
/// 仓库仅支持追加与查询，插件进程也没有任何访问该服务或审计表的通道。
/// </summary>
public sealed class PluginAuditService : IPluginAuditService
{
    private readonly IPluginAuditRepository _repository;
    private readonly PluginAuditRedactor _redactor;
    private readonly ILogger<PluginAuditService>? _logger;

    public PluginAuditService(
        IPluginAuditRepository repository,
        IPluginSecretGuard secretGuard,
        ILogger<PluginAuditService>? logger = null)
    {
        _repository = repository;
        _redactor = new PluginAuditRedactor(secretGuard);
        _logger = logger;
    }

    public async Task RecordAsync(PluginAuditEntry entry, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(entry.PluginId))
        {
            return;
        }

        try
        {
            if (string.IsNullOrWhiteSpace(entry.Id))
            {
                entry.Id = Guid.NewGuid().ToString("N");
            }

            if (string.IsNullOrWhiteSpace(entry.TraceId))
            {
                entry.TraceId = entry.Id;
            }

            if (entry.StartedAt == default)
            {
                entry.StartedAt = DateTime.UtcNow;
            }

            if (entry.DurationMs < 0)
            {
                entry.DurationMs = 0;
            }

            var action = _redactor.RedactText(entry.Action, out var actionChanged, 200);
            var summary = _redactor.RedactText(entry.Summary, out var summaryChanged, PluginAuditRedactor.MaxSummaryLength);
            string? detail = null;
            var detailChanged = false;
            if (!string.IsNullOrWhiteSpace(entry.DetailJson))
            {
                detail = _redactor.RedactJson(entry.DetailJson, out detailChanged);
            }

            entry.Action = action;
            entry.Summary = summary;
            entry.DetailJson = detail;
            entry.IsSensitive = entry.IsSensitive || IsSensitiveOperation(entry.Kind, entry.Action);
            entry.IsRedacted = entry.IsRedacted || actionChanged || summaryChanged || detailChanged;

            await _repository.AddAsync(entry, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 审计写入失败不能反向中断插件主流程，但必须留下宿主日志便于排查
            _logger?.LogError(ex, "写入插件 {PluginId} 审计记录失败：{Kind}/{Action}", entry.PluginId, entry.Kind, entry.Action);
        }
    }

    public Task<List<PluginAuditEntry>> GetEntriesAsync(string pluginId, int limit = 0, int offset = 0, CancellationToken cancellationToken = default)
        => _repository.GetByPluginIdAsync(pluginId, limit, offset, cancellationToken);

    public Task<int> TrimAsync(string pluginId, int keepLatest, CancellationToken cancellationToken = default)
        => _repository.TrimAsync(pluginId, keepLatest, cancellationToken);

    public Task<PluginAuditIntegrity> VerifyIntegrityAsync(string pluginId, CancellationToken cancellationToken = default)
        => _repository.VerifyChainAsync(pluginId, cancellationToken);

    /// <summary>敏感操作自动分类：AI、存储、配置、安全事件与文件内容读取默认标记为敏感。</summary>
    public static bool IsSensitiveOperation(string? kind, string? action)
    {
        if (string.Equals(kind, PluginAuditKinds.Ai, StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, PluginAuditKinds.Storage, StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, PluginAuditKinds.Config, StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, PluginAuditKinds.Security, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(kind, PluginAuditKinds.Data, StringComparison.OrdinalIgnoreCase)
            && action is not null
            && (action.Contains("readFile", StringComparison.OrdinalIgnoreCase)
                || action.Contains("getCompatibilityResults", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }
}
