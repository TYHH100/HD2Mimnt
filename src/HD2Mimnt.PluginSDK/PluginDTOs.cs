namespace HD2Mimnt.PluginSDK;

/// <summary>
/// Safe DTO representing mod information (no internal implementation details)
/// </summary>
public class PluginModInfo
{
    /// <summary>
    /// Unique mod identifier
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Mod name
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Mod description
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Mod version
    /// </summary>
    public string? Version { get; set; }

    /// <summary>
    /// Mod author
    /// </summary>
    public string? Author { get; set; }

    /// <summary>
    /// Mod category
    /// </summary>
    public string? Category { get; set; }

    /// <summary>
    /// Mod tags
    /// </summary>
    public List<string> Tags { get; set; } = new();

    /// <summary>
    /// Mod source path.
    /// 1.6.0 起不再填充宿主文件路径（保持为空字符串），保留字段仅为兼容旧插件；
    /// 需要读取模组内容请使用 <see cref="IPluginArchiveAccess"/>。
    /// </summary>
    public string SourcePath { get; set; } = string.Empty;

    /// <summary>
    /// File count in the mod
    /// </summary>
    public int FileCount { get; set; }

    /// <summary>
    /// Total size in bytes
    /// </summary>
    public long TotalSize { get; set; }

    /// <summary>
    /// Import date
    /// </summary>
    public DateTime ImportedAt { get; set; }

    /// <summary>
    /// Custom metadata (key-value pairs)
    /// </summary>
    public Dictionary<string, string> Metadata { get; set; } = new();
}

/// <summary>
/// Safe DTO representing profile information
/// </summary>
public class PluginProfileInfo
{
    /// <summary>
    /// Unique profile identifier
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Profile name
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Profile description
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Whether this profile is currently active
    /// </summary>
    public bool IsActive { get; set; }

    /// <summary>
    /// Number of mods in this profile
    /// </summary>
    public int ModCount { get; set; }

    /// <summary>
    /// Creation date
    /// </summary>
    public DateTime CreatedAt { get; set; }
}

/// <summary>模组搜索分页结果。</summary>
public class PluginModSearchResult
{
    public List<PluginModInfo> Items { get; set; } = new();
    public int Total { get; set; }
    public int Skip { get; set; }
    public int Take { get; set; }
}

/// <summary>模组目录内的普通文件条目（相对路径，不含宿主绝对路径）。</summary>
public class PluginModFileInfo
{
    /// <summary>相对模组根目录的路径（正斜杠）。</summary>
    public string RelativePath { get; set; } = string.Empty;
    public long Size { get; set; }
    public string Extension { get; set; } = string.Empty;
    public DateTime LastModified { get; set; }
}

/// <summary>模组补丁 TOC 中的资源条目。</summary>
public class PluginModResourceInfo
{
    /// <summary>补丁主文件相对模组根目录的路径。</summary>
    public string RelativePath { get; set; } = string.Empty;
    /// <summary>16 位小写十六进制资源类型 ID。</summary>
    public string TypeId { get; set; } = string.Empty;
    /// <summary>16 位小写十六进制资源 ID。</summary>
    public string ResourceId { get; set; } = string.Empty;
    /// <summary>资源类型内部名（来自资源类型目录，未知类型为空）。</summary>
    public string TypeName { get; set; } = string.Empty;
    /// <summary>资源类型显示名（未知类型为空）。</summary>
    public string DisplayName { get; set; } = string.Empty;
    public uint DataSize { get; set; }
    public uint StreamSize { get; set; }
    public uint GpuSize { get; set; }
    public ulong DataOffset { get; set; }
}

/// <summary>当前部署状态中的单个模组记录。</summary>
public class PluginDeploymentRecordInfo
{
    public Guid ModId { get; set; }
    public string ModName { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string DeploymentMethod { get; set; } = string.Empty;
    public string? ModVersion { get; set; }
    public string Workflow { get; set; } = string.Empty;
    public int FileCount { get; set; }
    public DateTime? AppliedAt { get; set; }
}

/// <summary>部署计划预览（只读，不写入游戏目录）。</summary>
public class PluginDeploymentPlanInfo
{
    public Guid ProfileId { get; set; }
    public string ProfileName { get; set; } = string.Empty;
    public string Method { get; set; } = string.Empty;
    public string Order { get; set; } = string.Empty;
    public int ModCount { get; set; }
    public int FileCount { get; set; }
    public List<string> SkippedModNames { get; set; } = new();
    public List<PluginDeploymentPlanMod> Mods { get; set; } = new();
}

public class PluginDeploymentPlanMod
{
    public Guid ModId { get; set; }
    public string ModName { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public int FileCount { get; set; }
    public List<PluginDeploymentPlanFile> Files { get; set; } = new();
}

public class PluginDeploymentPlanFile
{
    public string SourceRelativePath { get; set; } = string.Empty;
    /// <summary>相对游戏安装根目录的目标路径（正斜杠）。</summary>
    public string TargetRelativePath { get; set; } = string.Empty;
    public string Method { get; set; } = string.Empty;
}

/// <summary>模组内单个文件的内容读取结果。</summary>
public class PluginModFileContent
{
    public string RelativePath { get; set; } = string.Empty;
    /// <summary>文件总大小（字节）。</summary>
    public long Size { get; set; }
    /// <summary>本次实际返回的字节数。</summary>
    public int ReturnedBytes { get; set; }
    public bool IsTruncated { get; set; }
    /// <summary>true 表示内容按 Base64 返回（二进制或非 UTF-8 文本）。</summary>
    public bool IsBinary { get; set; }
    /// <summary>文本内容（<see cref="IsBinary"/> 为 false 时）。</summary>
    public string? Text { get; set; }
    /// <summary>Base64 内容（<see cref="IsBinary"/> 为 true 时）。</summary>
    public string? Base64 { get; set; }
}

/// <summary>模组哈希信息。</summary>
public class PluginModHashInfo
{
    public Guid ModId { get; set; }
    public string Hash { get; set; } = string.Empty;
    public string ContentFingerprint { get; set; } = string.Empty;
}

/// <summary>资源类型目录条目。</summary>
public class PluginResourceTypeInfo
{
    public ulong Id { get; set; }
    public string HexId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
}

/// <summary>模组兼容性检查摘要（持久化结果）。</summary>
public class PluginModCompatibilityInfo
{
    public Guid ModId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public int UnitCount { get; set; }
    public int ComparedUnitCount { get; set; }
    public bool HasBlockingIssues { get; set; }
    public string ReferenceSource { get; set; } = string.Empty;
    public List<string> Issues { get; set; } = new();
    public DateTime CheckedAtUtc { get; set; }
}

/// <summary>两个模组之间的文件级差异（按相对路径与大小比较）。</summary>
public class PluginModDiffInfo
{
    public Guid LeftModId { get; set; }
    public Guid RightModId { get; set; }
    public List<string> AddedPaths { get; set; } = new();
    public List<string> RemovedPaths { get; set; } = new();
    public List<string> ChangedPaths { get; set; } = new();
    public int UnchangedCount { get; set; }
}

/// <summary>
/// Context for deployment operations
/// </summary>
public class PluginDeploymentContext
{
    /// <summary>
    /// Profile being deployed
    /// </summary>
    public PluginProfileInfo Profile { get; set; } = new();

    /// <summary>
    /// Mods being deployed
    /// </summary>
    public List<PluginModInfo> Mods { get; set; } = new();

    /// <summary>
    /// Deployment method (Copy, Symlink, Hardlink)
    /// </summary>
    public string DeploymentMethod { get; set; } = string.Empty;

    /// <summary>
    /// Target directory
    /// </summary>
    public string TargetDirectory { get; set; } = string.Empty;
}
