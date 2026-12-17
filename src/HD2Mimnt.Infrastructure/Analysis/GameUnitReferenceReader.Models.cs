using System.Buffers.Binary;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Infrastructure.ModelPreview;

namespace HD2Mimnt.Infrastructure.Analysis;

/// <summary>
/// 为“只替换贴图或材质”的模组寻找游戏原版 Unit：建立材质引用索引（Unit → 材质 ID、
/// 材质 → 贴图 ID 的独立按需缓存），再按模组资源的引用关系取回原版 Unit 主数据与 GPU 载荷。
/// 同时解析官方 Unit 的可见 LOD 网格引用的材质/贴图依赖，以及官方 LOD 分组，避免把
/// 阴影、碰撞体等非可见网格一并带入预览。
/// </summary>
public sealed partial class GameUnitReferenceReader
{
    private const ulong MaterialTypeId = 0xeac0b497876adedf;
    private const ulong TextureTypeId = 0xcd4238c6a0c69e32;
    // 同一材质可能被多个 Unit 共享（例如通用载具材质）；限制补入预览的原版模型数量，
    // 避免把整套官方资产拉进场景。
    private const int MaxReferenceModels = 6;
    // 参考模型的官方贴图原始载荷（Main/GPU/Stream）上限，避免临时参考补丁无限膨胀。
    private const long MaxModelDependencyBytes = 256L * 1024 * 1024;
    private const uint LodGroupHash = 0x0C5BC110; // murmur64("lod") 的高 32 位
    private const int UnitMaterialCacheMagic = 0x554D4449; // "UMDI"
    private const int MaterialTextureCacheMagic = 0x4D544449; // "MTDI"
    private const int ReferenceIndexCacheVersion = 1;

    public async Task<IReadOnlyList<GameModelReference>> ReadModelReferencesAsync(string gameDirectory,
        IReadOnlyCollection<ulong> materialIds, IReadOnlyCollection<ulong> textureIds,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => ReadModelReferencesCore(gameDirectory, materialIds, textureIds, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private IReadOnlyList<GameModelReference> ReadModelReferencesCore(string gameDirectory,
        IReadOnlyCollection<ulong> materialIds, IReadOnlyCollection<ulong> textureIds, CancellationToken token)
    {
        var skipMaterials = materialIds.ToHashSet();
        var skipTextures = textureIds.ToHashSet();
        var targets = skipMaterials;
        if (targets.Count == 0 && skipTextures.Count == 0) return [];
        var snapshot = GetSnapshot(gameDirectory, token);
        using var session = new ArchiveSession(snapshot, token);
        if (targets.Count == 0)
        {
            // 纯贴图模组：先由官方材质反查引用了这些贴图的材质 ID。
            var materialTextures = LoadOrBuildMaterialTextureIndex(gameDirectory, snapshot, session, token);
            targets = materialTextures.Where(pair => pair.Value.Any(skipTextures.Contains))
                .Select(static pair => pair.Key).ToHashSet();
            if (targets.Count == 0) return [];
        }

        var unitMaterials = LoadOrBuildUnitMaterialIndex(gameDirectory, snapshot, session, token);
        var candidates = unitMaterials
            .Where(pair => pair.Value.Length > 0 && pair.Value.Any(targets.Contains))
            .Select(pair => (UnitId: pair.Key, Matched: pair.Value.Count(targets.Contains), Total: pair.Value.Length))
            .OrderByDescending(item => item.Matched)
            .ThenByDescending(item => item.Matched * 1.0 / Math.Max(item.Total, 1))
            .ThenBy(item => item.UnitId)
            .Take(MaxReferenceModels)
            .ToArray();
        if (candidates.Length == 0) return [];

        var packageNames = snapshot.Packages
            .Select((package, index) => (package.Name, index))
            .GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().index, StringComparer.OrdinalIgnoreCase);
        var results = new List<GameModelReference>();
        var dependencyCache = new Dictionary<(ulong Type, ulong Id), GameModelResource?>();
        foreach (var (unitId, _, _) in candidates)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (ReadReferenceModel(snapshot, session, packageNames, unitId, targets, skipMaterials, skipTextures,
                        dependencyCache, token) is { } model)
                    results.Add(model);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OverflowException)
            {
                // 单个候选读取失败不影响其他候选；没有可用候选时预览保持原有空场景。
            }
        }
        return results;
    }

    private static GameModelReference? ReadReferenceModel(ArchiveSnapshot snapshot, ArchiveSession session,
        Dictionary<string, int> packageNames, ulong unitId, HashSet<ulong> targets, HashSet<ulong> skipMaterials,
        HashSet<ulong> skipTextures, Dictionary<(ulong Type, ulong Id), GameModelResource?> dependencyCache,
        CancellationToken token)
    {
        if (!snapshot.Units.TryGetValue(unitId, out var locators)) return null;
        byte[]? selectedData = null;
        int selectedPackage = 0;
        UnitLocator selectedLocator = default;
        uint selectedVersion = 0;
        foreach (var locator in locators)
        {
            if (locator.Package < 0 || locator.Package >= snapshot.Packages.Length ||
                locator.Size < 0x30 || locator.Size > MaxResourceBytes)
                continue;
            var data = session.ReadRange(snapshot.Packages[locator.Package].Items, locator.Offset, (int)locator.Size);
            var materials = TryReadUnitMaterialIds(data);
            if (materials is null || !materials.Any(targets.Contains)) continue;
            var version = U32(data, 0x2c);
            // 同一 Unit 有多个版本时取较新的可读版本。
            if (selectedData is null || version >= selectedVersion)
            {
                selectedData = data;
                selectedPackage = locator.Package;
                selectedLocator = locator;
                selectedVersion = version;
            }
        }
        if (selectedData is null) return null;

        var package = snapshot.Packages[selectedPackage];
        var gpu = ReadUnitGpuPayload(snapshot, session, packageNames, package, selectedLocator, unitId, token);
        var dependencies = ReadReferenceDependencies(snapshot, session, packageNames, selectedData,
            skipMaterials, skipTextures, dependencyCache, token);
        return new GameModelReference(unitId, selectedData, gpu) { Dependencies = dependencies };
    }

    /// <summary>
    /// 读取原版 Unit 中“可见 LOD 网格”引用的官方材质（未被模组替换的）及这些材质引用的
    /// 官方贴图（未被模组替换的）资源载荷。阴影/碰撞等非可见网格的材质不会被引用。
    /// </summary>
    private static IReadOnlyList<GameModelResource> ReadReferenceDependencies(ArchiveSnapshot snapshot,
        ArchiveSession session, Dictionary<string, int> packageNames, byte[] unitData,
        HashSet<ulong> skipMaterials, HashSet<ulong> skipTextures,
        Dictionary<(ulong Type, ulong Id), GameModelResource?> dependencyCache, CancellationToken token)
    {
        var materialIds = TryReadUnitVisibleMaterialIds(unitData);
        if (materialIds is null || materialIds.Count == 0) return [];
        var dependencies = new List<GameModelResource>();
        var queuedTextures = new HashSet<ulong>();
        long totalBytes = 0;
        foreach (var materialId in materialIds.Order())
        {
            token.ThrowIfCancellationRequested();
            if (skipMaterials.Contains(materialId)) continue;
            var material = ReadCachedResource(snapshot, session, packageNames, dependencyCache,
                MaterialTypeId, materialId, token);
            if (material is null) continue;
            totalBytes += ResourceBytes(material);
            if (totalBytes > MaxModelDependencyBytes) break;
            dependencies.Add(material);

            var textures = PatchResourceInspectionService.TryReadMaterialTextures(material.Main, null);
            if (textures is null) continue;
            foreach (var textureId in textures.TextureIds.Distinct().Order())
            {
                token.ThrowIfCancellationRequested();
                if (skipTextures.Contains(textureId) || !queuedTextures.Add(textureId)) continue;
                var texture = ReadCachedResource(snapshot, session, packageNames, dependencyCache,
                    TextureTypeId, textureId, token);
                if (texture is null) continue;
                totalBytes += ResourceBytes(texture);
                if (totalBytes > MaxModelDependencyBytes) break;
                dependencies.Add(texture);
            }
        }
        return dependencies;
    }

    private static long ResourceBytes(GameModelResource resource) =>
        (long)resource.Main.Length + resource.Gpu.Length + resource.Stream.Length;

    private static GameModelResource? ReadCachedResource(ArchiveSnapshot snapshot, ArchiveSession session,
        Dictionary<string, int> packageNames, Dictionary<(ulong Type, ulong Id), GameModelResource?> cache,
        ulong typeId, ulong id, CancellationToken token)
    {
        if (cache.TryGetValue((typeId, id), out var cached)) return cached;
        GameModelResource? resource = null;
        try
        {
            resource = TryReadArchiveResource(snapshot, session, packageNames, typeId, id, token);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OverflowException)
        {
        }
        cache[(typeId, id)] = resource;
        return resource;
    }

    /// <summary>按资源 ID/类型在主包 TOC 中定位并读取主数据与对应伴随载荷。</summary>
    private static GameModelResource? TryReadArchiveResource(ArchiveSnapshot snapshot, ArchiveSession session,
        Dictionary<string, int> packageNames, ulong typeId, ulong id, CancellationToken token)
    {
        foreach (var package in snapshot.Packages)
        {
            token.ThrowIfCancellationRequested();
            if (!IsMainPackage(package.Name) || !FilterContains(package.Filter, id)) continue;
            var (toc, start, count) = session.ReadToc(package);
            for (var i = 0; i < count; i++)
            {
                var entry = start + i * 80;
                if (U64(toc, entry) != id || U64(toc, entry + 8) != typeId) continue;
                var mainSize = U32(toc, entry + 56);
                var streamSize = U32(toc, entry + 60);
                var gpuSize = U32(toc, entry + 64);
                if (mainSize == 0 || mainSize > MaxResourceBytes ||
                    streamSize > MaxResourceBytes || gpuSize > MaxResourceBytes)
                    continue;
                try
                {
                    var main = session.ReadRange(package.Items, U64(toc, entry + 16), (int)mainSize);
                    var stream = Array.Empty<byte>();
                    var gpu = Array.Empty<byte>();
                    if (streamSize > 0)
                    {
                        if (!packageNames.TryGetValue(package.Name + ".stream", out var streamPackage))
                            continue;
                        stream = session.ReadRange(snapshot.Packages[streamPackage].Items, U64(toc, entry + 24),
                            (int)streamSize);
                    }
                    else if (gpuSize > 0)
                    {
                        if (!packageNames.TryGetValue(package.Name + ".gpu_resources", out var gpuPackage))
                            continue;
                        gpu = session.ReadRange(snapshot.Packages[gpuPackage].Items, U64(toc, entry + 32),
                            (int)gpuSize);
                    }
                    return new GameModelResource(id, typeId, main, gpu, stream);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or OverflowException)
                {
                }
            }
        }
        return null;
    }

    private static byte[] ReadUnitGpuPayload(ArchiveSnapshot snapshot, ArchiveSession session,
        Dictionary<string, int> packageNames, Package package, UnitLocator locator, ulong unitId, CancellationToken token)
    {
        if (locator.GpuSize == 0 || locator.GpuSize > MaxResourceBytes) return [];
        if (!packageNames.TryGetValue(package.Name + ".gpu_resources", out var companionIndex)) return [];
        var companion = snapshot.Packages[companionIndex];
        var (toc, start, count) = session.ReadToc(package);
        for (var i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = start + i * 80;
            if (U64(toc, entry) != unitId || U64(toc, entry + 8) != UnitTypeId ||
                U64(toc, entry + 16) != locator.Offset || U32(toc, entry + 56) != locator.Size)
                continue;
            var gpuOffset = U64(toc, entry + 32);
            var gpuSize = U32(toc, entry + 64);
            if (gpuSize == 0 || gpuSize > MaxResourceBytes) return [];
            return session.ReadRange(companion.Items, gpuOffset, (int)gpuSize);
        }
        return [];
    }

    /// <summary>读取 Unit 的材质槽表（槽位 → 材质 ID）；结构不可解析时返回 null。</summary>
    private static Dictionary<uint, ulong>? TryReadUnitMaterialTable(byte[] data)
    {
        const int unitMaterialsOffset = 0x70;
        if (data.Length < unitMaterialsOffset + sizeof(int)) return null;
        var materialsOffset = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(unitMaterialsOffset));
        if (materialsOffset < 0 || materialsOffset > data.Length - sizeof(int)) return null;
        var count = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(materialsOffset));
        if (count < 0 || count > 4096) return null;
        var slotsBytes = (long)count * sizeof(uint);
        var idsStart = materialsOffset + (long)sizeof(int) + slotsBytes;
        if (idsStart + (long)count * sizeof(ulong) > data.Length) return null;
        var table = new Dictionary<uint, ulong>(count);
        for (var i = 0; i < count; i++)
        {
            var slot = BinaryPrimitives.ReadUInt32LittleEndian(
                data.AsSpan(materialsOffset + sizeof(int) + i * sizeof(uint)));
            var id = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan((int)(idsStart + i * sizeof(ulong))));
            table.TryAdd(slot, id);
        }
        return table;
    }

    private static ulong[]? TryReadUnitMaterialIds(byte[] data) => TryReadUnitMaterialTable(data)?.Values
        .Distinct().ToArray();

    /// <summary>
    /// 收集原版 Unit 中可见网格引用的材质 ID：有可见 LOD 分组时只取每组最高细节档的网格，
    /// 阴影/碰撞等其他分组与未入组网格（碰撞体、包围盒）不参与；无 LOD 分组时回退到全部网格。
    /// </summary>
    private static HashSet<ulong>? TryReadUnitVisibleMaterialIds(byte[] data)
    {
        const int meshInfoOffsetPtr = 0x64;
        var materialTable = TryReadUnitMaterialTable(data);
        if (materialTable is null) return null;
        if (data.Length < meshInfoOffsetPtr + sizeof(int)) return [];
        var meshInfoOffset = ModelI32(data, meshInfoOffsetPtr);
        if (!ModelBounds(meshInfoOffset, sizeof(int), data.Length)) return [];
        var meshCount = ModelI32(data, meshInfoOffset);
        if (meshCount < 0 || meshCount > 4096 ||
            !ModelBounds((long)meshInfoOffset + sizeof(int), (long)meshCount * sizeof(int), data.Length))
            return [];

        var preferredMeshIndices = TryReadPreferredLodMeshIndices(data, meshCount);
        var materials = new HashSet<ulong>();
        for (var meshIndex = 0; meshIndex < meshCount; meshIndex++)
        {
            if (preferredMeshIndices is not null && !preferredMeshIndices.Contains(meshIndex)) continue;
            var relativeOffset = ModelI32(data, meshInfoOffset + sizeof(int) + meshIndex * sizeof(int));
            if (relativeOffset < 0) continue;
            var meshOffset = (long)meshInfoOffset + relativeOffset;
            if (!ModelBounds(meshOffset, 128, data.Length)) continue;
            var materialCount = ModelI32(data, (int)meshOffset + 104);
            var materialRelative = ModelI32(data, (int)meshOffset + 108);
            var sectionCount = ModelI32(data, (int)meshOffset + 120);
            var sectionsRelative = ModelI32(data, (int)meshOffset + 124);
            if (materialCount < 0 || materialCount > 4096 || sectionCount < 0 || sectionCount > 4096 ||
                materialRelative < 0 || sectionsRelative < 0)
                continue;
            var materialOffset = meshOffset + materialRelative;
            var sectionsOffset = meshOffset + sectionsRelative;
            if (!ModelBounds(materialOffset, (long)materialCount * sizeof(uint), data.Length) ||
                !ModelBounds(sectionsOffset, (long)sectionCount * 24L, data.Length))
                continue;
            for (var sectionIndex = 0; sectionIndex < sectionCount; sectionIndex++)
            {
                var sectionOffset = checked((int)(sectionsOffset + sectionIndex * 24L));
                var materialIndex = ModelI32(data, sectionOffset);
                if (materialIndex < 0 || materialIndex >= materialCount) continue;
                var slot = ModelU32(data, checked((int)(materialOffset + materialIndex * sizeof(uint))));
                if (materialTable.TryGetValue(slot, out var materialId)) materials.Add(materialId);
            }
        }
        return materials;
    }

    /// <summary>
    /// 读取 LOD 分组列表里 hash 为 murmur64("lod") 的可见分组，并取每组距离区间最高（Max 最大）
    /// 那一档的网格索引集合；阴影等其他分组（如 thin("shadow")）不参与。无可见分组返回 null。
    /// </summary>
    private static HashSet<int>? TryReadPreferredLodMeshIndices(byte[] data, int meshCount)
    {
        const int lodGroupListOffset = 0x30;
        if (data.Length < lodGroupListOffset + sizeof(int)) return null;
        var listOffset = ModelI32(data, lodGroupListOffset);
        if (!ModelBounds(listOffset, sizeof(int), data.Length)) return null;
        var groupCount = ModelI32(data, listOffset);
        if (groupCount <= 0 || groupCount > 1024 ||
            !ModelBounds((long)listOffset + sizeof(int), (long)groupCount * sizeof(int), data.Length))
            return null;

        HashSet<int>? preferred = null;
        for (var groupIndex = 0; groupIndex < groupCount; groupIndex++)
        {
            var groupOffset = ModelI32(data, listOffset + sizeof(int) + groupIndex * sizeof(int));
            if (groupOffset < 0) continue;
            var group = (long)listOffset + groupOffset;
            if (!ModelBounds(group, 20, data.Length)) continue;
            // LODGroup.Header = {Unk00 u32, UnkHash ThinHash u32, Unk01 u32}，随后是 footerCount、entryCount。
            if (ModelU32(data, (int)group + 4) != LodGroupHash) continue;
            var footerCount = ModelI32(data, (int)group + 12);
            var entryCount = ModelI32(data, (int)group + 16);
            if (footerCount < 0 || footerCount > 1024 || entryCount <= 0 || entryCount > 4096) continue;
            var entryOffsetsStart = group + 20;
            var footerOffsetsStart = entryOffsetsStart + (long)entryCount * sizeof(int);
            if (!ModelBounds(footerOffsetsStart, (long)footerCount * sizeof(int), data.Length)) continue;

            var bestMax = float.NegativeInfinity;
            var bestMin = float.NegativeInfinity;
            List<int>? bestMeshes = null;
            for (var entryIndex = 0; entryIndex < entryCount; entryIndex++)
            {
                var relativeOffset = ModelI32(data, checked((int)(entryOffsetsStart + entryIndex * sizeof(int))));
                if (relativeOffset < 0) continue;
                var entry = group + relativeOffset;
                if (!ModelBounds(entry, 12, data.Length)) continue;
                var max = ModelF32(data, (int)entry);
                var min = ModelF32(data, (int)entry + 4);
                var indexCount = ModelI32(data, (int)entry + 8);
                if (indexCount <= 0 || indexCount > 16_384 ||
                    !ModelBounds(entry + 12, (long)indexCount * sizeof(int), data.Length))
                    continue;
                if (!float.IsFinite(max) || !float.IsFinite(min)) continue;
                if (bestMeshes is not null && (max < bestMax || (max == bestMax && min <= bestMin))) continue;

                var meshes = new List<int>(indexCount);
                for (var index = 0; index < indexCount; index++)
                {
                    var meshIndex = ModelI32(data, checked((int)(entry + 12 + index * sizeof(int))));
                    if ((uint)meshIndex < (uint)meshCount) meshes.Add(meshIndex);
                }
                if (meshes.Count == 0) continue;
                bestMax = max;
                bestMin = min;
                bestMeshes = meshes;
            }
            if (bestMeshes is null) continue;
            preferred ??= [];
            foreach (var meshIndex in bestMeshes) preferred.Add(meshIndex);
        }
        return preferred;
    }

    private static int ModelI32(byte[] data, int offset) =>
        BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, sizeof(int)));

    private static uint ModelU32(byte[] data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, sizeof(uint)));

    private static float ModelF32(byte[] data, int offset) => BitConverter.ToSingle(data, offset);

    private static bool ModelBounds(long offset, long length, int dataLength) =>
        offset >= 0 && length >= 0 && offset <= dataLength - length;

    private Dictionary<ulong, ulong[]> LoadOrBuildUnitMaterialIndex(string gameDirectory, ArchiveSnapshot snapshot,
        ArchiveSession session, CancellationToken token)
    {
        var cachePath = ReferenceCachePath("unit-material-index.bin");
        if (cachePath is not null && TryLoadUlongArrayMap(cachePath, UnitMaterialCacheMagic, snapshot.Fingerprint,
                out var cached))
            return cached;

        // 按包和资源偏移顺序读取，尽量复用同一 DSAR 块解压结果。
        var locators = snapshot.Units
            .Select(pair => (pair.Key, Locator: pair.Value[0]))
            .OrderBy(item => item.Locator.Package).ThenBy(item => item.Locator.Offset)
            .ToArray();
        var index = new Dictionary<ulong, ulong[]>(snapshot.Units.Count);
        foreach (var (unitId, locator) in locators)
        {
            token.ThrowIfCancellationRequested();
            if (locator.Package < 0 || locator.Package >= snapshot.Packages.Length ||
                locator.Size < 0x78 || locator.Size > MaxResourceBytes)
                continue;
            try
            {
                var data = session.ReadRange(snapshot.Packages[locator.Package].Items, locator.Offset, (int)locator.Size);
                var materials = TryReadUnitMaterialIds(data);
                if (materials is not null && materials.Length > 0)
                    index[unitId] = materials.Distinct().ToArray();
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OverflowException)
            {
                // 个别损坏条目不影响其余 Unit 的引用索引。
            }
        }
        Require(snapshot.Fingerprint == GetFingerprint(gameDirectory), "游戏归档在构建材质索引期间发生变化。");
        if (cachePath is not null) TrySaveUlongArrayMap(cachePath, UnitMaterialCacheMagic, snapshot.Fingerprint, index);
        return index;
    }

    private Dictionary<ulong, ulong[]> LoadOrBuildMaterialTextureIndex(string gameDirectory, ArchiveSnapshot snapshot,
        ArchiveSession session, CancellationToken token)
    {
        var cachePath = ReferenceCachePath("material-texture-index.bin");
        if (cachePath is not null && TryLoadUlongArrayMap(cachePath, MaterialTextureCacheMagic, snapshot.Fingerprint,
                out var cached))
            return cached;

        var index = new Dictionary<ulong, ulong[]>();
        foreach (var package in snapshot.Packages)
        {
            token.ThrowIfCancellationRequested();
            if (!IsMainPackage(package.Name)) continue;
            var (toc, start, count) = session.ReadToc(package);
            for (var i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var entry = start + i * 80;
                if (U64(toc, entry + 8) != MaterialTypeId) continue;
                var size = U32(toc, entry + 56);
                if (size == 0 || size > MaxResourceBytes) continue;
                try
                {
                    var data = session.ReadRange(package.Items, U64(toc, entry + 16), (int)size);
                    var textures = PatchResourceInspectionService.TryReadMaterialTextures(data, null);
                    if (textures is not null && textures.TextureIds.Count > 0)
                        index[U64(toc, entry)] = textures.TextureIds.Distinct().ToArray();
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or OverflowException)
                {
                }
            }
        }
        Require(snapshot.Fingerprint == GetFingerprint(gameDirectory), "游戏归档在构建材质贴图索引期间发生变化。");
        if (cachePath is not null) TrySaveUlongArrayMap(cachePath, MaterialTextureCacheMagic, snapshot.Fingerprint, index);
        return index;
    }

    private string? ReferenceCachePath(string fileName) =>
        _cachePath is null ? null : Path.Combine(Path.GetDirectoryName(_cachePath)!, fileName);

    private static bool TryLoadUlongArrayMap(string path, int magic, string fingerprint,
        out Dictionary<ulong, ulong[]> map)
    {
        map = [];
        try
        {
            if (!File.Exists(path)) return false;
            using var file = File.OpenRead(path);
            if (file.Length is < 24 or > MaxIndexBytes) return false;
            using var reader = new BinaryReader(file, System.Text.Encoding.UTF8);
            if (reader.ReadInt32() != magic || reader.ReadInt32() != ReferenceIndexCacheVersion) return false;
            if (reader.ReadString() != fingerprint) return false;
            var count = reader.ReadInt32();
            if (count < 0 || count > 10_000_000) return false;
            var result = new Dictionary<ulong, ulong[]>(count);
            for (var i = 0; i < count; i++)
            {
                var id = reader.ReadUInt64();
                var length = reader.ReadInt32();
                if (length < 0 || length > 4096 || length > file.Length - file.Position) return false;
                var values = new ulong[length];
                for (var j = 0; j < length; j++) values[j] = reader.ReadUInt64();
                result[id] = values;
            }
            if (file.Position != file.Length) return false;
            map = result;
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OverflowException)
        {
            return false;
        }
    }

    private static void TrySaveUlongArrayMap(string path, int magic, string fingerprint,
        Dictionary<ulong, ulong[]> map)
    {
        string? temp = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            using (var writer = new BinaryWriter(file, System.Text.Encoding.UTF8))
            {
                writer.Write(magic);
                writer.Write(ReferenceIndexCacheVersion);
                writer.Write(fingerprint);
                writer.Write(map.Count);
                foreach (var (id, values) in map)
                {
                    writer.Write(id);
                    writer.Write(values.Length);
                    foreach (var value in values) writer.Write(value);
                }
            }
            File.Move(temp, path, overwrite: true);
            temp = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // 缓存写入失败只影响下一次读取速度，不阻断预览。
        }
        finally
        {
            if (temp is not null)
            {
                try { File.Delete(temp); } catch (IOException) { }
            }
        }
    }
}
