using HD2Mimnt.Core.Entities;

namespace HD2Mimnt.Core.Interfaces;

/// <summary>
/// 插件审计日志仓库：仅追加与查询，不提供修改或删除方法，
/// 从接口层面保证插件与其它调用方无法改写既有审计记录。
/// </summary>
public interface IPluginAuditRepository
{
    /// <summary>追加一条记录并维护该插件的哈希链；实现方负责串行化写入与设置 PrevHash/Hash。</summary>
    Task AddAsync(PluginAuditEntry entry, CancellationToken cancellationToken = default);

    /// <summary>按开始时间倒序查询插件的审计记录；<paramref name="limit"/> 小于等于 0 时返回全部。</summary>
    Task<List<PluginAuditEntry>> GetByPluginIdAsync(string pluginId, int limit = 0, CancellationToken cancellationToken = default);

    /// <summary>按写入顺序返回插件的完整哈希链，用于完整性校验。</summary>
    Task<List<PluginAuditEntry>> GetChainAsync(string pluginId, CancellationToken cancellationToken = default);

    /// <summary>校验该插件审计日志的哈希链与链头计数是否完整。</summary>
    Task<PluginAuditIntegrity> VerifyChainAsync(string pluginId, CancellationToken cancellationToken = default);
}

/// <summary>审计日志完整性校验结果。</summary>
public sealed record PluginAuditIntegrity(bool Valid, int EntryCount, int? BrokenIndex, string? Message)
{
    public static PluginAuditIntegrity Ok(int entryCount) => new(true, entryCount, null, null);

    public static PluginAuditIntegrity Broken(int entryCount, int? brokenIndex, string message)
        => new(false, entryCount, brokenIndex, message);
}

/// <summary>
/// 插件审计服务：主程序侧唯一的审计写入入口。
/// 写入前统一执行敏感信息脱敏与敏感操作分类，插件进程不持有该服务也无法调用它。
/// </summary>
public interface IPluginAuditService
{
    /// <summary>记录一条审计条目；写入前会脱敏并标记是否敏感/已脱敏。</summary>
    Task RecordAsync(PluginAuditEntry entry, CancellationToken cancellationToken = default);

    /// <summary>按开始时间倒序查询插件的审计记录；<paramref name="limit"/> 小于等于 0 时返回全部。</summary>
    Task<List<PluginAuditEntry>> GetEntriesAsync(string pluginId, int limit = 0, CancellationToken cancellationToken = default);

    /// <summary>校验插件的审计日志完整性（哈希链与链头计数）。</summary>
    Task<PluginAuditIntegrity> VerifyIntegrityAsync(string pluginId, CancellationToken cancellationToken = default);
}
