namespace HD2Mimnt.Core.Entities;

public enum GameUnitReferenceStatus { Found, Missing, Ambiguous, Error }

/// <summary>仅用于 Unit 版本比较；不表示布局、材质或 GPU 数据相同。</summary>
public sealed class GameUnitReference
{
    public ulong ResourceId { get; init; }
    public GameUnitReferenceStatus Status { get; init; }
    public uint? Version { get; init; }
    public IReadOnlyList<string> Packages { get; init; } = [];
    public string? ErrorMessage { get; init; }
    public byte[]? UnitData { get; init; }
    public byte[] LodGroupData { get; init; } = [];
    public uint[] MeshIds { get; init; } = [];
    public uint GpuSize { get; init; }
}

public sealed class GameUnitReferenceReport
{
    public string Source { get; init; } = string.Empty;
    public bool IndexComplete { get; set; }
    public bool IndexCacheHit { get; set; }
    public Dictionary<ulong, GameUnitReference> Units { get; init; } = [];
    public List<string> Issues { get; init; } = [];
}

/// <summary>
/// 游戏原版模型的 Unit 主数据与 GPU 载荷，用于“只替换贴图/材质”的模组在
/// 预览时补出被替换的官方网格；不包含官方材质与贴图。
/// </summary>
public sealed record GameModelReference(ulong UnitId, byte[] UnitData, byte[] GpuData)
{
    /// <summary>该 Unit 引用且未被模组替换的官方材质及其贴图资源，按需随参考补丁一起提供。</summary>
    public IReadOnlyList<GameModelResource> Dependencies { get; init; } = [];
}

/// <summary>游戏归档中的单个资源载荷（主数据 + 可选的 GPU/Stream 伴随载荷）。</summary>
public sealed record GameModelResource(ulong Id, ulong Type, byte[] Main, byte[] Gpu, byte[] Stream);
