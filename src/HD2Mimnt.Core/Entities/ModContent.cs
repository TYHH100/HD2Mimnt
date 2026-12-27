namespace HD2Mimnt.Core.Entities;

/// <summary>库内内容索引条目的来源类别。</summary>
public enum ModContentKind
{
    /// <summary>补丁 TOC 中的资源条目：TypeId + ResourceId 标识一个可被其它模组覆盖的资源。</summary>
    PatchResource = 0,
    /// <summary>模组目录中的普通文件：仅索引相对路径，不读取载荷。</summary>
    File = 1
}

/// <summary>库内内容索引行：来源模组、资源或路径。</summary>
public sealed class ModContentEntry
{
    public Guid ModId { get; set; }
    public ModContentKind Kind { get; set; }
    /// <summary>16 位小写十六进制资源类型 ID；普通文件为 null。</summary>
    public string? TypeId { get; set; }
    /// <summary>16 位小写十六进制资源 ID；普通文件为 null。</summary>
    public string? ResourceId { get; set; }
    /// <summary>模组内相对路径（小写、正斜杠）；补丁资源行为补丁主文件的相对路径。</summary>
    public string RelativePath { get; set; } = string.Empty;
    /// <summary>补丁主数据大小；普通文件行为 0。</summary>
    public uint DataSize { get; set; }
    /// <summary>TOC 中的 streamSize 字段；普通文件行为 0。</summary>
    public uint StreamSize { get; set; }
    /// <summary>TOC 中的 gpuSize 字段；普通文件行为 0。</summary>
    public uint GpuSize { get; set; }
    /// <summary>Unit 资源版本；仅 Unit 类型且存在主数据时有值。</summary>
    public uint? UnitVersion { get; set; }
    /// <summary>补丁主数据偏移；普通文件行为 0。</summary>
    public ulong DataOffset { get; set; }
}

/// <summary>单个已索引补丁主文件的文件戳：用于跨进程跳过未变化的 TOC 解析。</summary>
public sealed record ModContentPatchFileState(
    Guid ModId, string RelativePath, long Length, DateTime ModifiedUtc, DateTime CreatedUtc);

/// <summary>单个模组内容索引的构建状态，用于按目录内容戳增量重扫。</summary>
public sealed class ModContentIndexState
{
    public Guid ModId { get; set; }
    /// <summary>目录内容戳；空串表示模组目录不可访问。</summary>
    public string Stamp { get; set; } = string.Empty;
    public DateTime IndexedAtUtc { get; set; }
    /// <summary>扫描时跳过的损坏补丁等提示；无提示为 null。</summary>
    public string? Warning { get; set; }
}

/// <summary>内容搜索命中模组相对当前配置的生效状态。</summary>
public enum ModContentMatchState
{
    /// <summary>没有当前配置或尚未做配置组合判定。</summary>
    Unknown,
    /// <summary>命中条目在部署顺序中生效。</summary>
    Effective,
    /// <summary>命中条目均被配置中后部署的模组覆盖，或补丁文件未被选项选中。</summary>
    Overridden,
    /// <summary>命中模组不在当前配置中。</summary>
    NotInProfile,
    /// <summary>命中模组在当前配置中但已停用。</summary>
    Disabled
}

/// <summary>单个模组的当前内容搜索命中摘要。</summary>
public sealed class ModContentSearchHit
{
    public Mod Mod { get; init; } = null!;
    /// <summary>命中的条目数（补丁资源条目或文件路径条目）。</summary>
    public int MatchedCount { get; init; }
    /// <summary>第一条命中条目的可读摘要，用于卡片提示。</summary>
    public string Sample { get; init; } = string.Empty;
    public ModContentMatchState State { get; init; }
}

/// <summary>一次内容搜索的解析与查询结果。</summary>
public sealed class ModContentSearchResult
{
    /// <summary>false 表示输入不是受支持的 # 内容查询，调用方应保持普通搜索行为。</summary>
    public bool Recognized { get; init; }
    public IReadOnlyList<ModContentSearchHit> Hits { get; init; } = [];
    /// <summary>查询时发现的配置/扫描提示（不阻断搜索）。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}
