namespace HD2Mimnt.Core.Interfaces;

/// <summary>部署状态迁移的结果计数，用于日志与启动提示。</summary>
public sealed record DeploymentStateMigrationResult(int AdoptedRecords, int MergedRecords, int RemovedOrphanFiles,
    int AmbiguousRecords, int RemovedCorruptRows);

/// <summary>
/// 把旧会话式部署记录收养为“当前安装状态”的数据迁移。读写 SQLite 的具体实现属基础设施层，
/// Application 只在部署/快照前确保迁移已完成。
/// </summary>
public interface IDeploymentStateMigration
{
    Task<DeploymentStateMigrationResult> EnsureMigratedAsync(string? effectiveGamePath = null,
        CancellationToken cancellationToken = default);
}
