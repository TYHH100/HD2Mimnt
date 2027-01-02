namespace HD2Mimnt.Core.ModelPreview;

/// <summary>
/// Read-only data shown by the Patch Resource Viewer. GPU payloads are represented by
/// their Unit stream metadata and a tiny vertex sample, never by loading the whole file.
/// </summary>
public sealed class PatchResourceInspectionResult
{
    public List<PatchTocInspectionItem> TocEntries { get; } = [];
    public List<GpuStreamInspectionItem> GpuStreams { get; } = [];
    public List<TextureInspectionItem> Textures { get; } = [];
    public int PatchFileCount { get; set; }
    public string? Error { get; set; }
}

public sealed class ModelPreviewResult
{
    private const long MaxAnimationResourceBytes = 32 * 1024 * 1024;
    private const long MaxTotalAnimationResourceBytes = 64 * 1024 * 1024;

    public List<ModelPreviewMesh> Meshes { get; } = [];
    public List<TextureInspectionItem> Textures { get; } = [];
    /// <summary>
    /// Armor alternatives resolved from the game package index. The model preview keeps
    /// this separate from manifest options: manifest options choose patch files, while
    /// armor alternatives choose which Unit package identities are rendered.
    /// </summary>
    public List<ModelPreviewArmorOption> Armors { get; } = [];
    public List<ModelPreviewPartGroup> Parts { get; } = [];
    public HashSet<ulong> CatalogUnitIds { get; } = [];
    public List<ModelPreviewAnimationLibrary> AnimationLibraries { get; } = [];
    /// <summary>
    /// Bones/StateMachine/Animation payloads bundled in the mod patches, keyed by the
    /// (file id, type id) resource address. Later patches override earlier ones exactly
    /// like deployment. The preview backend clears this after the animation libraries
    /// are parsed so cached results never retain the raw payload bytes.
    /// </summary>
    public Dictionary<(ulong FileId, ulong TypeId), byte[]> PatchAnimationResources { get; } = [];
    public int SkippedAnimationResources { get; set; }
    internal long PatchAnimationResourceBytes { get; private set; }
    public int PatchFileCount { get; set; }
    public int SkippedStreams { get; set; }
    public string? Error { get; set; }

    /// <summary>
    /// 插件提供的预览材质着色器扩展。Worker 只产出原始预览数据，不随打包格式传输；
    /// Application 层的 <c>ModelPreviewMaterialShaderPlugin</c> 在读取后查询插件并填入，
    /// 没有插件参与时保持 <see cref="ModelPreviewMaterialShaderExtension.Empty"/>。
    /// </summary>
    public ModelPreviewMaterialShaderExtension MaterialShader { get; set; } =
        ModelPreviewMaterialShaderExtension.Empty;

    /// <summary>
    /// Stores one animation-family resource under the bounded payload budgets. A single
    /// resource larger than <see cref="MaxAnimationResourceBytes"/> is rejected, and the
    /// combined payload size can never exceed <see cref="MaxTotalAnimationResourceBytes"/>
    /// (an override that would exceed the total keeps the previous payload).
    /// </summary>
    public bool TryAddAnimationResource(ulong fileId, ulong typeId, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length == 0 || data.Length > MaxAnimationResourceBytes)
            return false;

        var key = (fileId, typeId);
        var projectedBytes = PatchAnimationResourceBytes -
                             (PatchAnimationResources.TryGetValue(key, out var existing) ? existing.Length : 0) +
                             data.Length;
        if (projectedBytes > MaxTotalAnimationResourceBytes)
            return false;

        PatchAnimationResourceBytes = projectedBytes;
        PatchAnimationResources[key] = data;
        return true;
    }

    /// <summary>
    /// Explicit user opt-in ("force decode oversized streams" checkbox on the mesh tab).
    /// It raises the budgets below instead of removing them: admission control remains so
    /// a single toggle can never turn into an unbounded multi-gigabyte decode.
    /// </summary>
    public bool ForceDecodeOversizedStreams { get; init; }

    private int MaxMeshes => ForceDecodeOversizedStreams ? 4_096 : 512;
    private int MaxVertices => ForceDecodeOversizedStreams ? 8_000_000 : 1_000_000;
    private int MaxIndices => ForceDecodeOversizedStreams ? 24_000_000 : 3_000_000;

    internal int PreviewVertexCount { get; private set; }
    internal int PreviewIndexCount { get; private set; }
    public bool IsAtCapacity => Meshes.Count >= MaxMeshes || PreviewVertexCount >= MaxVertices || PreviewIndexCount >= MaxIndices;

    public bool TryAddMesh(ModelPreviewMesh mesh)
    {
        if (Meshes.Count >= MaxMeshes ||
            PreviewVertexCount > MaxVertices - mesh.VertexCount ||
            PreviewIndexCount > MaxIndices - mesh.TriangleIndices.Length)
            return false;

        Meshes.Add(mesh);
        PreviewVertexCount += mesh.VertexCount;
        PreviewIndexCount += mesh.TriangleIndices.Length;
        return true;
    }
}

/// <summary>
/// A decoded triangle mesh whose arrays are independent from UI-specific 3D types.
/// </summary>
public sealed class ModelPreviewMesh : System.ComponentModel.INotifyPropertyChanged
{
    public required string PatchFile { get; init; }
    public required ulong UnitId { get; init; }
    public required int StreamIndex { get; init; }
    public int MeshInfoIndex { get; init; } = -1;
    public uint SourceVertexOffset { get; init; }
    public uint SourceVertexCount { get; init; }
    public uint SourceIndexOffset { get; init; }
    public uint SourceIndexCount { get; init; }
    public ModelPreviewBodyShape BodyShape { get; init; } = ModelPreviewBodyShape.Unknown;
    public ModelPreviewCustomizationSlot CustomizationSlot { get; init; } = ModelPreviewCustomizationSlot.Unknown;
    public required float[] Positions { get; init; }
    public float[]? Normals { get; init; }
    public float[]? TextureCoordinates { get; init; }
    public ModelPreviewSkinningData? Skinning { get; init; }
    public required int[] TriangleIndices { get; init; }
    public IReadOnlyList<ulong> TextureIds { get; init; } = [];
    public ulong? ColorTextureId { get; init; }
    public ulong? MaterialId { get; init; }
    /// <summary>
    /// All material inputs referenced by this section. ColorTextureId is retained as the
    /// preferred diffuse input for compatibility, while this collection lets the new
    /// material pipeline load normal/mask/emissive inputs without guessing globally.
    /// </summary>
    public ModelPreviewMaterialTextureSet MaterialTextures { get; init; } = ModelPreviewMaterialTextureSet.Empty;
    /// <summary>
    /// Preview shading class resolved from the material's parent-material fingerprint. The
    /// renderer cannot execute the game's shader programs, so this drives the closest static
    /// approximation (additive glow, unlit HUD, blended glass) with the generic preview shader.
    /// </summary>
    public ModelPreviewMaterialRenderClass RenderClass { get; init; } = ModelPreviewMaterialRenderClass.Opaque;
    /// <summary>
    /// Normalized archive IDs of armor packages that reuse this Unit. Empty means shared
    /// or unresolved and is deliberately kept visible for every armor selection.
    /// </summary>
    public IReadOnlyList<string> ArmorIds { get; set; } = [];
    public bool IsCullingBody { get; init; }

    /// <summary>
    /// The automatic preview deliberately excludes only extreme size outliers. The source
    /// mesh remains selectable, so a heuristic can never make an otherwise valid stream
    /// inaccessible to the user.
    /// </summary>
    public ModelPreviewMeshRenderStatus RenderStatus { get; set; } = ModelPreviewMeshRenderStatus.Visible;
    public double BoundsDiagonal { get; set; }

    public string UnitIdText => $"0x{UnitId:X16}";
    public int VertexCount => Positions.Length / 3;
    public int TriangleCount => TriangleIndices.Length / 3;
    public string DisplayName => MeshInfoIndex >= 0
        ? $"{PatchFile} / {UnitIdText} / Mesh {MeshInfoIndex} / Stream {StreamIndex}"
        : $"{PatchFile} / {UnitIdText} / Stream {StreamIndex}";
    public bool HasTextureCoordinates => TextureCoordinates?.Length == VertexCount * 2;
    private string _uvStatusText = string.Empty;
    public string UvStatusText
    {
        get => _uvStatusText;
        set
        {
            if (_uvStatusText == value)
                return;
            _uvStatusText = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(UvStatusText)));
        }
    }
    public string BoundsText => BoundsDiagonal > 0 && double.IsFinite(BoundsDiagonal)
        ? BoundsDiagonal.ToString("0.###")
        : "-";
    private string _previewStatusText = string.Empty;
    public string PreviewStatusText
    {
        get => _previewStatusText;
        set
        {
            if (_previewStatusText == value)
                return;
            _previewStatusText = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(PreviewStatusText)));
        }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

public sealed class ModelPreviewPartOption
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public IReadOnlyList<ulong> UnitIds { get; init; } = [];
}

public sealed class ModelPreviewPartGroup
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public int SelectedIndex { get; set; }
    public List<ModelPreviewPartOption> Options { get; init; } = [];
}

public static class ModelPreviewPartSelection
{
    public static IReadOnlyList<ModelPreviewMesh> Filter(
        IReadOnlyList<ModelPreviewMesh> meshes,
        IReadOnlyList<ModelPreviewPartGroup> groups,
        IReadOnlyList<int> selectedIndices)
    {
        ArgumentNullException.ThrowIfNull(meshes);
        ArgumentNullException.ThrowIfNull(groups);
        ArgumentNullException.ThrowIfNull(selectedIndices);
        if (groups.Count == 0) return meshes;

        var controlledUnits = new HashSet<ulong>();
        var visibleUnits = new HashSet<ulong>();
        for (var groupIndex = 0; groupIndex < groups.Count; groupIndex++)
        {
            var group = groups[groupIndex];
            foreach (var option in group.Options)
                controlledUnits.UnionWith(option.UnitIds);
            var selectedIndex = groupIndex < selectedIndices.Count ? selectedIndices[groupIndex] : group.SelectedIndex;
            if (selectedIndex >= 0 && selectedIndex < group.Options.Count)
                visibleUnits.UnionWith(group.Options[selectedIndex].UnitIds);
        }

        return meshes.Where(mesh => !controlledUnits.Contains(mesh.UnitId) || visibleUnits.Contains(mesh.UnitId)).ToArray();
    }
}

public sealed class ModelPreviewArmorOption : System.ComponentModel.INotifyPropertyChanged
{
    public required string Id { get; init; }
    /// <summary>
    /// 该选项包含的全部 archive ID。同一套装的护甲本体与头盔（以及轻重中变体）
    /// 解析出的显示名相同，会被合并为一个选项；此处携带该套装的全部 archive ID。
    /// </summary>
    public IReadOnlyList<string> Ids { get; init; } = [];
    private string _name = string.Empty;
    public required string Name
    {
        get => _name;
        set
        {
            if (_name == value)
                return;
            _name = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Name)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DisplayName)));
        }
    }
    public int MeshCount { get; init; }
    public bool IsAll { get; init; }
    public string DisplayName => IsAll ? Name : $"{Name} ({MeshCount})";

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

public enum ModelPreviewMeshRenderStatus
{
    Visible,
    HiddenCullingBody,
    HiddenLargeOutlier,
    HiddenProxyGeometry,
    HiddenCollisionSphere
}

/// <summary>
/// Produces the conservative default model-preview set. Unit resources contain more than
/// final visible geometry (for example proxy and collision streams), but this code does not
/// try to guess an undocumented LOD layout. It removes only low-complexity proxies,
/// regular collision spheres, and meshes whose bounds are extreme outliers relative to
/// meshes from the same Unit.
/// </summary>
public static class ModelPreviewMeshSelector
{
    private const double LargeOutlierScale = 8.0;
    private const int MinimumPeerCount = 3;
    private const int MaxProxyVertices = 24;
    private const int MaxProxyTriangles = 12;
    private const int MinimumCollisionSphereVertices = 96;
    private const int MaximumCollisionSphereVertices = 4_096;
    private const double MaximumCollisionSphereAxisRatio = 1.05;
    private const double MaximumCollisionSphereRelativeRadiusDeviation = 0.03;

    public static ModelPreviewSelection Select(IReadOnlyList<ModelPreviewMesh> meshes,
        IReadOnlySet<ulong>? partUnitIds = null)
    {
        ArgumentNullException.ThrowIfNull(meshes);

        foreach (var mesh in meshes)
        {
            mesh.BoundsDiagonal = CalculateBoundsDiagonal(mesh.Positions);
            var isPartUnit = partUnitIds?.Contains(mesh.UnitId) == true;
            mesh.RenderStatus = isPartUnit
                ? IsDegeneratePointGeometry(mesh) || IsBoxProxyGeometry(mesh)
                    ? ModelPreviewMeshRenderStatus.HiddenProxyGeometry
                    : IsLikelyCollisionSphere(mesh)
                        ? ModelPreviewMeshRenderStatus.HiddenCollisionSphere
                        : mesh.IsCullingBody
                            ? ModelPreviewMeshRenderStatus.HiddenCullingBody
                            : ModelPreviewMeshRenderStatus.Visible
                : mesh.IsCullingBody
                    ? ModelPreviewMeshRenderStatus.HiddenCullingBody
                    : IsLikelyProxyGeometry(mesh)
                        ? ModelPreviewMeshRenderStatus.HiddenProxyGeometry
                        : IsLikelyCollisionSphere(mesh)
                            ? ModelPreviewMeshRenderStatus.HiddenCollisionSphere
                            : ModelPreviewMeshRenderStatus.Visible;
        }

        foreach (var unitMeshes in meshes.GroupBy(static mesh => mesh.UnitId))
        {
            if (partUnitIds?.Contains(unitMeshes.Key) == true) continue;
            var measurable = unitMeshes
                .Where(static mesh => mesh.RenderStatus == ModelPreviewMeshRenderStatus.Visible &&
                                      mesh.BoundsDiagonal > 0 &&
                                      double.IsFinite(mesh.BoundsDiagonal))
                .OrderBy(static mesh => mesh.BoundsDiagonal)
                .ToArray();
            if (measurable.Length < MinimumPeerCount)
                continue;

            var median = measurable[measurable.Length / 2].BoundsDiagonal;
            if (median <= 0)
                continue;

            foreach (var mesh in measurable)
            {
                if (mesh.BoundsDiagonal > median * LargeOutlierScale)
                    mesh.RenderStatus = ModelPreviewMeshRenderStatus.HiddenLargeOutlier;
            }
        }

        var visible = meshes
            .Where(static mesh => mesh.RenderStatus == ModelPreviewMeshRenderStatus.Visible)
            .ToArray();
        return new ModelPreviewSelection(visible, meshes.Count - visible.Length);
    }

    /// <summary>
    /// Isolation is an inspection tool, not a way to accidentally re-enable a hidden
    /// collision mesh. A hidden selection becomes renderable only after the user has
    /// explicitly enabled the show-hidden control.
    /// </summary>
    public static IReadOnlyList<ModelPreviewMesh> GetRenderMeshes(
        ModelPreviewSelection selection,
        IReadOnlyList<ModelPreviewMesh> allMeshes,
        ModelPreviewMesh? selectedMesh,
        bool isolateSelectedMesh,
        bool showFilteredMeshes)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(allMeshes);

        if (isolateSelectedMesh && selectedMesh is not null &&
            (showFilteredMeshes || selectedMesh.RenderStatus == ModelPreviewMeshRenderStatus.Visible))
            return [selectedMesh];

        return showFilteredMeshes ? allMeshes : selection.VisibleMeshes;
    }

    private static bool IsDegeneratePointGeometry(ModelPreviewMesh mesh)
    {
        if (mesh.VertexCount != 3 || mesh.TriangleIndices.Length != 3) return false;
        var a = mesh.TriangleIndices[0];
        var b = mesh.TriangleIndices[1];
        var c = mesh.TriangleIndices[2];
        if ((uint)a >= mesh.VertexCount || (uint)b >= mesh.VertexCount || (uint)c >= mesh.VertexCount) return false;
        var abX = mesh.Positions[b * 3] - mesh.Positions[a * 3];
        var abY = mesh.Positions[b * 3 + 1] - mesh.Positions[a * 3 + 1];
        var abZ = mesh.Positions[b * 3 + 2] - mesh.Positions[a * 3 + 2];
        var acX = mesh.Positions[c * 3] - mesh.Positions[a * 3];
        var acY = mesh.Positions[c * 3 + 1] - mesh.Positions[a * 3 + 1];
        var acZ = mesh.Positions[c * 3 + 2] - mesh.Positions[a * 3 + 2];
        var crossX = abY * acZ - abZ * acY;
        var crossY = abZ * acX - abX * acZ;
        var crossZ = abX * acY - abY * acX;
        return crossX * crossX + crossY * crossY + crossZ * crossZ <= 1e-12f;
    }

    private static bool IsBoxProxyGeometry(ModelPreviewMesh mesh)
    {
        if (mesh.MaterialId.HasValue || mesh.VertexCount != 24 || mesh.TriangleIndices.Length != 36 ||
            mesh.Positions.Length != mesh.VertexCount * 3) return false;
        var min = new double[3] { double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity };
        var max = new double[3] { double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity };
        for (var index = 0; index < mesh.Positions.Length; index++)
        {
            var axis = index % 3;
            min[axis] = Math.Min(min[axis], mesh.Positions[index]);
            max[axis] = Math.Max(max[axis], mesh.Positions[index]);
        }
        var extent = Math.Max(max[0] - min[0], Math.Max(max[1] - min[1], max[2] - min[2]));
        if (!double.IsFinite(extent) || extent <= 0) return false;
        var tolerance = extent * 1e-4 + 1e-6;
        var toleranceSquared = tolerance * tolerance;
        var points = new List<(double X, double Y, double Z)>();
        var counts = new List<int>();
        for (var vertex = 0; vertex < mesh.VertexCount; vertex++)
        {
            var x = mesh.Positions[vertex * 3];
            var y = mesh.Positions[vertex * 3 + 1];
            var z = mesh.Positions[vertex * 3 + 2];
            var pointIndex = -1;
            for (var index = 0; index < points.Count; index++)
            {
                var dx = x - points[index].X;
                var dy = y - points[index].Y;
                var dz = z - points[index].Z;
                if (dx * dx + dy * dy + dz * dz <= toleranceSquared)
                {
                    pointIndex = index;
                    break;
                }
            }
            if (pointIndex < 0)
            {
                points.Add((x, y, z));
                counts.Add(1);
            }
            else
            {
                counts[pointIndex]++;
            }
        }
        return points.Count == 8 && counts.All(count => count == 3);
    }

    private static bool IsLikelyProxyGeometry(ModelPreviewMesh mesh) =>
        mesh.VertexCount <= MaxProxyVertices && mesh.TriangleCount <= MaxProxyTriangles;

    /// <summary>
    /// Several armor Units include generated collision spheres at different tessellation
    /// levels alongside the visible mesh. The defining shape is equal axis extents and an
    /// almost constant radius measured from the bounding-box center, not a fixed count.
    /// A normal head or rounded clothing part has visible features and fails the tight
    /// radial-deviation test.
    /// </summary>
    private static bool IsLikelyCollisionSphere(ModelPreviewMesh mesh)
    {
        if (mesh.VertexCount is < MinimumCollisionSphereVertices or > MaximumCollisionSphereVertices ||
            mesh.TriangleCount < mesh.VertexCount ||
            mesh.Positions.Length != mesh.VertexCount * 3)
            return false;

        var minX = double.PositiveInfinity;
        var minY = double.PositiveInfinity;
        var minZ = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var maxY = double.NegativeInfinity;
        var maxZ = double.NegativeInfinity;
        for (var index = 0; index < mesh.Positions.Length; index += 3)
        {
            var x = mesh.Positions[index];
            var y = mesh.Positions[index + 1];
            var z = mesh.Positions[index + 2];
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                return false;

            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            minZ = Math.Min(minZ, z);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
            maxZ = Math.Max(maxZ, z);
        }

        var extentX = maxX - minX;
        var extentY = maxY - minY;
        var extentZ = maxZ - minZ;
        var minExtent = Math.Min(extentX, Math.Min(extentY, extentZ));
        var maxExtent = Math.Max(extentX, Math.Max(extentY, extentZ));
        if (minExtent <= 0 || maxExtent / minExtent > MaximumCollisionSphereAxisRatio)
            return false;

        // Vertex samples are not necessarily uniformly distributed around a collision
        // sphere, so their arithmetic mean can be off-center. The bounding-box center is
        // stable for the primitive and recognizes the 439-, 878- and other tessellations.
        var centerX = (minX + maxX) / 2;
        var centerY = (minY + maxY) / 2;
        var centerZ = (minZ + maxZ) / 2;
        var radii = new double[mesh.VertexCount];
        var meanRadius = 0d;
        for (var vertex = 0; vertex < mesh.VertexCount; vertex++)
        {
            var offset = vertex * 3;
            var radius = Math.Sqrt(
                Math.Pow(mesh.Positions[offset] - centerX, 2) +
                Math.Pow(mesh.Positions[offset + 1] - centerY, 2) +
                Math.Pow(mesh.Positions[offset + 2] - centerZ, 2));
            radii[vertex] = radius;
            meanRadius += radius;
        }

        meanRadius /= mesh.VertexCount;
        if (meanRadius <= 0 || !double.IsFinite(meanRadius))
            return false;

        var squaredDeviation = radii.Sum(radius => Math.Pow(radius - meanRadius, 2)) / mesh.VertexCount;
        return Math.Sqrt(squaredDeviation) / meanRadius <= MaximumCollisionSphereRelativeRadiusDeviation;
    }

    private static double CalculateBoundsDiagonal(float[] positions)
    {
        if (positions.Length < 3)
            return 0;

        var minX = double.PositiveInfinity;
        var minY = double.PositiveInfinity;
        var minZ = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var maxY = double.NegativeInfinity;
        var maxZ = double.NegativeInfinity;
        for (var index = 0; index < positions.Length; index += 3)
        {
            var x = positions[index];
            var y = positions[index + 1];
            var z = positions[index + 2];
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                return 0;

            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            minZ = Math.Min(minZ, z);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
            maxZ = Math.Max(maxZ, z);
        }

        return Math.Sqrt(
            Math.Pow(maxX - minX, 2) +
            Math.Pow(maxY - minY, 2) +
            Math.Pow(maxZ - minZ, 2));
    }
}

public sealed record ModelPreviewSelection(IReadOnlyList<ModelPreviewMesh> VisibleMeshes, int HiddenMeshCount);

public sealed class TextureInspectionItem : System.ComponentModel.INotifyPropertyChanged
{
    public required string PatchFile { get; init; }
    public required string PatchPath { get; init; }
    /// <summary>
    /// Deployment order of the source patch within the currently selected mod options.
    /// When a resource id is patched more than once, the later patch is the effective one.
    /// </summary>
    public required int PatchOrder { get; init; }
    public required int TocEntryIndex { get; init; }
    public required ulong TextureId { get; init; }
    public required ulong MainOffset { get; init; }
    public required uint MainSize { get; init; }
    public required ulong GpuOffset { get; init; }
    public required uint GpuSize { get; init; }
    public required ulong StreamOffset { get; init; }
    public required uint StreamSize { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int MipCount { get; init; }
    public required int DxgiFormat { get; init; }
    public required string PayloadKind { get; init; }
    public required string PayloadSource { get; init; }

    /// <summary>数据贴图（Nar 这类法线 xy + 遮蔽 + 粗糙度打包图）的 Alpha 承载的是材质
    /// 参数而不是透明度，解码时必须跳过"假 alpha 回填不透明"。由读取器在解析材质时标记，
    /// 随资源条目传递，调用方不需要再关心。</summary>
    public bool AlphaIsMaterialParameter { get; set; }
    public string TextureIdText => $"0x{TextureId:X16}";
    public string SizeText => $"{Width:N0} × {Height:N0}";
    public string FormatText => PayloadKind == "PNG" ? "PNG" : $"DXGI {DxgiFormat}";
    public TexturePreviewRole PreviewRole { get; set; } = TexturePreviewRole.Unknown;
    private string _previewRoleText = string.Empty;
    public string PreviewRoleText
    {
        get => _previewRoleText;
        set
        {
            if (_previewRoleText == value)
                return;
            _previewRoleText = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(PreviewRoleText)));
        }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

public enum TexturePreviewRole
{
    Unknown,
    ColorCandidate,
    LikelyNormalMap
}

public sealed class TexturePreviewData
{
    public required int Width { get; init; }
    public required int Height { get; init; }
    private byte[]? _bgraPixels;
    private byte[]? _encodedImageBytes;
    public byte[]? BgraPixels { get => _bgraPixels; init => _bgraPixels = value; }
    public byte[]? EncodedImageBytes { get => _encodedImageBytes; init => _encodedImageBytes = value; }
    public required string Description { get; init; }

    /// <summary>
    /// 贴图已经上传 GPU 后释放 CPU 像素，避免原版分辨率下主进程长期持有整份 BGRA。
    /// 返回 false 表示已经没有可释放的数据。
    /// </summary>
    public bool ReleasePixelData()
    {
        var released = _bgraPixels is not null || _encodedImageBytes is not null;
        _bgraPixels = null;
        _encodedImageBytes = null;
        return released;
    }
}

public sealed class PatchTocInspectionItem
{
    public required string PatchFile { get; init; }
    public required string PatchPath { get; init; }
    public required int PatchOrder { get; init; }
    public required int EntryIndex { get; init; }
    public required ulong FileId { get; init; }
    public required ulong TypeId { get; init; }
    public required uint MainSize { get; init; }
    public required uint GpuSize { get; init; }
    public required uint StreamSize { get; init; }
    public required ulong MainOffset { get; init; }
    public required ulong GpuOffset { get; init; }
    public required ulong StreamOffset { get; init; }

    public string FileIdText => $"0x{FileId:X16}";
    public string TypeIdText => $"0x{TypeId:X16}";
    public string TypeNameText => PatchResourceTypeIds.GetDisplayName(TypeId);
    public string MainRangeText => $"0x{MainOffset:X} + {MainSize:N0}";
    public string GpuRangeText => GpuSize == 0 ? "-" : $"0x{GpuOffset:X} + {GpuSize:N0}";
    public string StreamRangeText => StreamSize == 0 ? "-" : $"0x{StreamOffset:X} + {StreamSize:N0}";
}

public sealed class GpuStreamInspectionItem
{
    public required string PatchFile { get; init; }
    public required int TocEntryIndex { get; init; }
    public required ulong UnitId { get; init; }
    public required uint UnitVersion { get; init; }
    public required int StreamIndex { get; init; }
    public required uint VertexCount { get; init; }
    public required uint VertexStride { get; init; }
    public required uint IndexCount { get; init; }
    public required string IndexFormat { get; init; }
    public required string Components { get; init; }
    public required string VertexBuffer { get; init; }
    public required string IndexBuffer { get; init; }
    public required string VertexSample { get; init; }

    public string UnitIdText => $"0x{UnitId:X16}";
}
