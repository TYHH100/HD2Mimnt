using HD2Mimnt.Core.Entities;

namespace HD2Mimnt.Core.Storage;

/// <summary>
/// 启动期存储搬迁：校验目标位置、检查联动部署、提交搬迁与清理。
/// 目录搬运、SQLite 快照与提交日志都属基础设施实现，Application 只编排时机与提示。
/// </summary>
public interface IStorageMigrator
{
    /// <summary>规范化并校验目标位置（同盘、非根目录、非定位文件所在目录）。</summary>
    StorageLocations Validate(StorageLocations locations);

    /// <summary>目标位置是否与已部署的联动目录冲突；冲突时抛出。</summary>
    Task CheckLinkedDeploymentsAsync(StorageLocations locations, CancellationToken cancellationToken = default);

    /// <summary>执行待提交的搬迁，返回需要展示给用户的启动提示。</summary>
    Task<string?> ApplyAsync(CancellationToken cancellationToken = default);

    /// <summary>只重试已提交迁移的清理，不再搬目录。</summary>
    Task<string?> CleanupCommittedAsync(CancellationToken cancellationToken = default);
}
