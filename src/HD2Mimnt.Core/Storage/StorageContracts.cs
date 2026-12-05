using HD2Mimnt.Core.Entities;

namespace HD2Mimnt.Core.Storage;

/// <summary>存储位置状态：当前生效位置、待提交的迁移与清理项。</summary>
public sealed record StorageState(StorageLocations Current)
{
    public StorageLocations? Pending { get; init; }
    public string? MigrationId { get; init; }
    public bool ReadyToCommit { get; init; }
    public List<StorageMove> Moves { get; init; } = [];
    public List<string> CleanupFiles { get; init; } = [];
}

/// <summary>一次迁移中的单个目录搬运。</summary>
public sealed record StorageMove(string Source, string Target);

/// <summary>模组元数据文件（metadata.json）的文档模型。</summary>
public sealed record ModMetadataDocument(Guid ModId, ModPlatformLink? Source, IReadOnlyList<string>? UserTags);
