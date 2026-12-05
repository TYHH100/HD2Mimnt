using HD2Mimnt.Core.Interfaces;

namespace HD2Mimnt.Core.Interfaces;

/// <summary>
/// 应用主库的维护入口：快照、完整性校验、在线导入与初始化。
/// SQLite 连接、WAL 与 VACUUM INTO 都属基础设施实现，Application 只描述维护动作。
/// </summary>
public interface IAppDatabase
{
    /// <summary>当前生效的数据库文件路径。</summary>
    string DatabasePath { get; }

    /// <summary>用 VACUUM INTO 生成一份一致快照，供备份打包使用。</summary>
    Task CreateSnapshotAsync(string destinationPath, CancellationToken cancellationToken = default);

    /// <summary>校验指定数据库文件是否通过完整性检查；坏库不能覆盖在线库。</summary>
    Task<bool> IsHealthyAsync(string databasePath, CancellationToken cancellationToken = default);

    /// <summary>以事务方式把外部数据库内容导入当前库（在线替换，不关闭其它连接）。</summary>
    Task ImportFromAsync(string databasePath, CancellationToken cancellationToken = default);

    /// <summary>建表并补齐缺失的结构，恢复备份后必须调用。</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>打开指定数据库文件上的设置仓储（用于备份内旧设置的一次性迁移）。</summary>
    ISettingsRepository OpenSettingsRepository(string databasePath);
}
