using HD2Mimnt.Core.Entities;

namespace HD2Mimnt.Core.Interfaces;

/// <summary>
/// Repository for plugin data
/// </summary>
public interface IPluginRepository
{
    Task<Plugin?> GetByIdAsync(string pluginId, CancellationToken cancellationToken = default);
    Task<List<Plugin>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<List<Plugin>> GetEnabledAsync(CancellationToken cancellationToken = default);
    Task AddAsync(Plugin plugin, CancellationToken cancellationToken = default);
    Task UpdateAsync(Plugin plugin, CancellationToken cancellationToken = default);
    Task DeleteAsync(string pluginId, CancellationToken cancellationToken = default);
    Task<bool> ExistsAsync(string pluginId, CancellationToken cancellationToken = default);

    /// <summary>用户在权限页为该插件手动添加的额外只读位置。</summary>
    Task<List<PluginReadPath>> GetReadPathsAsync(string pluginId, CancellationToken cancellationToken = default);
    Task AddReadPathAsync(PluginReadPath readPath, CancellationToken cancellationToken = default);
    Task DeleteReadPathAsync(string id, CancellationToken cancellationToken = default);
}

/// <summary>
/// Repository for plugin permissions
/// </summary>
public interface IPluginPermissionRepository
{
    Task<List<PluginPermission>> GetByPluginIdAsync(string pluginId, CancellationToken cancellationToken = default);
    Task AddAsync(PluginPermission permission, CancellationToken cancellationToken = default);
    Task UpdateAsync(PluginPermission permission, CancellationToken cancellationToken = default);
    Task DeleteByPluginIdAsync(string pluginId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Repository for plugin execution history
/// </summary>
public interface IPluginExecutionRepository
{
    /// <summary>按开始时间倒序分页查询插件的执行记录；<paramref name="limit"/> 小于等于 0 时从偏移量起返回剩余全部记录。</summary>
    Task<List<PluginExecutionHistory>> GetByPluginIdAsync(string pluginId, int limit = 100, int offset = 0, CancellationToken cancellationToken = default);
    Task AddAsync(PluginExecutionHistory execution, CancellationToken cancellationToken = default);
    Task UpdateAsync(PluginExecutionHistory execution, CancellationToken cancellationToken = default);
    /// <summary>清理旧执行记录；keepLatest &lt;= 0 时清空全部，否则保留最近 keepLatest 条。返回删除条数。</summary>
    Task<int> TrimAsync(string pluginId, int keepLatest, CancellationToken cancellationToken = default);
}
