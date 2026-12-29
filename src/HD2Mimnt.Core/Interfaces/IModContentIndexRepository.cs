using HD2Mimnt.Core.Analysis;
using HD2Mimnt.Core.Entities;

namespace HD2Mimnt.Core.Interfaces;

/// <summary>库内内容索引的持久化端口：按模组/补丁文件增量更新，按资源或路径查询。</summary>
public interface IModContentIndexRepository
{
    /// <summary>读取全部索引状态，并清理已删除模组残留的条目与状态行。</summary>
    Task<IReadOnlyDictionary<Guid, ModContentIndexState>> GetAllStatesAsync(CancellationToken cancellationToken = default);

    /// <summary>读取已索引的补丁主文件戳，并清理已删除模组残留的行。</summary>
    Task<IReadOnlyDictionary<(Guid ModId, string RelativePath), ModContentPatchFileState>> GetPatchFileStatesAsync(
        CancellationToken cancellationToken = default);

    /// <summary>读取单个补丁主文件的全部 TOC 资源条目；无记录返回 null。</summary>
    Task<IReadOnlyList<PatchResourceEntry>?> GetPatchResourcesAsync(Guid modId, string relativePath,
        CancellationToken cancellationToken = default);

    /// <summary>在同一事务内替换指定模组的全部内容条目与索引状态。</summary>
    Task ReplaceModAsync(Guid modId, IReadOnlyList<ModContentEntry> entries, ModContentIndexState state,
        CancellationToken cancellationToken = default);

    /// <summary>在同一事务内仅替换普通文件条目与模组索引状态，保留补丁资源条目。</summary>
    Task ReplaceFilesAndStateAsync(Guid modId, IReadOnlyList<ModContentEntry> fileEntries,
        ModContentIndexState state, CancellationToken cancellationToken = default);

    /// <summary>在同一事务内替换单个补丁的资源条目与文件戳。</summary>
    Task UpsertPatchAsync(Guid modId, string relativePath, ModContentPatchFileState fileState,
        IReadOnlyList<PatchResourceEntry> resources, CancellationToken cancellationToken = default);

    /// <summary>删除已不存在的补丁主文件及其资源条目。</summary>
    Task DeletePatchAsync(Guid modId, string relativePath, CancellationToken cancellationToken = default);

    /// <summary>按资源 ID 前缀（十六进制小写）返回补丁资源条目（即所有匹配资源及其全部提供者）。</summary>
    Task<IReadOnlyList<ModContentEntry>> FindByResourceIdPrefixAsync(string prefix,
        CancellationToken cancellationToken = default);

    /// <summary>按资源类型 ID 集合（十六进制小写）返回全部补丁资源条目。</summary>
    Task<IReadOnlyList<ModContentEntry>> FindByTypeIdsAsync(IReadOnlyCollection<string> typeIds,
        CancellationToken cancellationToken = default);

    /// <summary>读取单个模组的全部内容条目（普通文件 + 补丁资源），按路径与类型排序。</summary>
    Task<IReadOnlyList<ModContentEntry>> GetByModAsync(Guid modId, CancellationToken cancellationToken = default);

    /// <summary>按相对路径片段返回普通文件与补丁条目。</summary>
    Task<IReadOnlyList<ModContentEntry>> FindByPathFragmentAsync(string fragment,
        CancellationToken cancellationToken = default);
}
