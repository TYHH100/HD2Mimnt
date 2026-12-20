using HD2Mimnt.Core.Entities;

namespace HD2Mimnt.Core.Interfaces;

/// <summary>库内内容索引的持久化端口：按模组增量替换，按资源或路径查询。</summary>
public interface IModContentIndexRepository
{
    /// <summary>读取全部索引状态，并清理已删除模组残留的条目与状态行。</summary>
    Task<IReadOnlyDictionary<Guid, ModContentIndexState>> GetAllStatesAsync(CancellationToken cancellationToken = default);

    /// <summary>在同一事务内替换指定模组的全部内容条目与索引状态。</summary>
    Task ReplaceModAsync(Guid modId, IReadOnlyList<ModContentEntry> entries, ModContentIndexState state,
        CancellationToken cancellationToken = default);

    /// <summary>按资源 ID 前缀（十六进制小写）返回补丁资源条目（即所有匹配资源及其全部提供者）。</summary>
    Task<IReadOnlyList<ModContentEntry>> FindByResourceIdPrefixAsync(string prefix,
        CancellationToken cancellationToken = default);

    /// <summary>按资源类型 ID 集合（十六进制小写）返回全部补丁资源条目。</summary>
    Task<IReadOnlyList<ModContentEntry>> FindByTypeIdsAsync(IReadOnlyCollection<string> typeIds,
        CancellationToken cancellationToken = default);

    /// <summary>按相对路径片段返回普通文件与补丁条目。</summary>
    Task<IReadOnlyList<ModContentEntry>> FindByPathFragmentAsync(string fragment,
        CancellationToken cancellationToken = default);
}
