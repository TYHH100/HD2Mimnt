using System.Buffers.Binary;
using HD2Mimnt.Core.ModelPreview;
using HD2Mimnt.Infrastructure.Analysis;
using HD2Mimnt.Infrastructure.ModelPreview;
using HD2Mimnt.Tests.Services;

namespace HD2Mimnt.Tests.ModelPreview;

public sealed class ModelPreviewGameReferenceTests : IDisposable
{
    private const ulong LodGroupHash = 0x0C5BC110;
    private const ulong ShadowGroupHash = 0xCEE1D68C;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "HD2Mimnt-PreviewReference-" + Guid.NewGuid().ToString("N"));
    private string GameRoot => Path.Combine(_root, "game");
    private string CacheRoot => Path.Combine(_root, "cache");

    public ModelPreviewGameReferenceTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task ReadModelReferences_VisibleLodDependencies_SkipReplacedShadowAndLowerLodResources()
    {
        const ulong unitId = 0x1001, officialMaterial = 0x2001, modMaterial = 0x2002, shadowMaterial = 0x2003;
        const ulong streamTexture = 0x3001, gpuTexture = 0x3002, shadowTexture = 0x3003;
        var unitGpu = new byte[] { 11, 12, 13 };
        var unitData = SyntheticUnit(
            [(0, officialMaterial), (1, modMaterial), (2, shadowMaterial)],
            [(0, 0), (0, 1), (0, 2), (0, 0)],
            [
                (LodGroupHash, [(1f, 0.5f, [0, 1]), (0.5f, 0f, [3])]),
                (ShadowGroupHash, [(1f, 0f, [2])])
            ]);
        var officialBytes = Material(0x8F669F365F24594E, (0xAC652E43, streamTexture), (0x4C567810, gpuTexture));
        var shadowBytes = Material(0x8F669F365F24594E, (0xAC652E43, shadowTexture));
        var streamPayload = new byte[] { 1, 2, 3, 4, 5, 6 };
        var gpuPayload = new byte[] { 9, 8, 7, 6 };
        CompatibilityFixture.WriteGame(GameRoot,
            new CompatibilityFixture.Resource(unitId, CompatibilityFixture.UnitType, unitData, unitGpu),
            new(streamTexture, PatchResourceTypeIds.Texture, new byte[] { 31, 32 }, null, streamPayload),
            new(gpuTexture, PatchResourceTypeIds.Texture, new byte[] { 33, 34, 35 }, gpuPayload, null),
            new(shadowTexture, PatchResourceTypeIds.Texture, new byte[] { 36 }, null, new byte[] { 5, 5 }),
            new(officialMaterial, PatchResourceTypeIds.Material, officialBytes),
            new(shadowMaterial, PatchResourceTypeIds.Material, shadowBytes));

        var reader = new GameUnitReferenceReader(CacheRoot);
        var models = await reader.ReadModelReferencesAsync(GameRoot, [modMaterial], [gpuTexture], default);

        var model = Assert.Single(models);
        Assert.Equal(unitId, model.UnitId);
        Assert.Equal(unitData, model.UnitData);
        Assert.Equal(unitGpu, model.GpuData);
        Assert.Equal(
            [(PatchResourceTypeIds.Material, officialMaterial), (PatchResourceTypeIds.Texture, streamTexture)],
            model.Dependencies.Select(dependency => (dependency.Type, dependency.Id)).ToArray());
        var material = model.Dependencies[0];
        Assert.Equal(officialBytes, material.Main);
        Assert.Empty(material.Gpu);
        Assert.Empty(material.Stream);
        var texture = model.Dependencies[1];
        Assert.Equal(new byte[] { 31, 32 }, texture.Main);
        Assert.Equal(streamPayload, texture.Stream);
        Assert.Empty(texture.Gpu);

        // 不跳过贴图时，可见材质引用的 GPU 载荷贴图也一并取回；阴影材质仍不参与。
        var complete = await new GameUnitReferenceReader(CacheRoot)
            .ReadModelReferencesAsync(GameRoot, [modMaterial], [], default);
        var completeModel = Assert.Single(complete);
        Assert.Equal(
            [
                (PatchResourceTypeIds.Material, officialMaterial),
                (PatchResourceTypeIds.Texture, streamTexture),
                (PatchResourceTypeIds.Texture, gpuTexture)
            ],
            completeModel.Dependencies.Select(dependency => (dependency.Type, dependency.Id)).ToArray());
        var gpuTextureDependency = completeModel.Dependencies[2];
        Assert.Equal(new byte[] { 33, 34, 35 }, gpuTextureDependency.Main);
        Assert.Equal(gpuPayload, gpuTextureDependency.Gpu);
        Assert.Empty(gpuTextureDependency.Stream);
        Assert.DoesNotContain(completeModel.Dependencies, dependency => dependency.Id is shadowMaterial or shadowTexture);

        // 纯贴图模组：没有任何材质 ID 时经官方材质的贴图引用反查 Unit。
        var pureTexture = await new GameUnitReferenceReader(CacheRoot)
            .ReadModelReferencesAsync(GameRoot, [], [gpuTexture], default);
        var pureModel = Assert.Single(pureTexture);
        Assert.Equal(
            [(PatchResourceTypeIds.Material, officialMaterial), (PatchResourceTypeIds.Texture, streamTexture)],
            pureModel.Dependencies.Select(dependency => (dependency.Type, dependency.Id)).ToArray());

        Assert.Empty(await new GameUnitReferenceReader(CacheRoot)
            .ReadModelReferencesAsync(GameRoot, [], [0x9999], default));
    }

    [Fact]
    public async Task PreviewModelWithReference_SyntheticOfficialUnit_InjectsReferenceAndReleasesTemporaryDirectory()
    {
        const ulong unitId = 0x4444, materialId = 0x5555, textureId = 0x6666;
        CompatibilityFixture.WriteGame(GameRoot, UnitWithMaterialSlot(unitId, materialId));
        var modRoot = Path.Combine(_root, "mod");
        var patch = CompatibilityFixture.WritePatch(modRoot, resources:
        [
            new CompatibilityFixture.Resource(materialId, PatchResourceTypeIds.Material,
                Material(0x8F669F365F24594E, (0xAC652E43, textureId))),
            Rgba8Texture(textureId)
        ]);
        var modDirectory = new DirectoryInfo(modRoot);
        var patchFile = new FileInfo(patch);

        // 补丁内只有材质/贴图且没有提供游戏参考：保持原有行为，不凭空生成网格。
        var withoutReference = await new PatchResourceInspectionService()
            .PreviewModelWithReferenceAsync(modDirectory, [patchFile], GameRoot, false, default);
        Assert.Empty(withoutReference.Meshes);

        var referenceParent = Path.Combine(Path.GetTempPath(), "HD2Mimnt.ReferencePreview");
        var before = ExistingReferenceDirectories(referenceParent);
        string? createdDirectory = null;
        var service = new PatchResourceInspectionService(new GameUnitReferenceReader(CacheRoot));
        try
        {
            var missingGameResult = await service.PreviewModelWithReferenceAsync(
                modDirectory, [patchFile], Path.Combine(_root, "missing-game"), false, default);
            Assert.Empty(missingGameResult.Meshes);
            Assert.Equal(before, ExistingReferenceDirectories(referenceParent));

            var result = await service.PreviewModelWithReferenceAsync(modDirectory, [patchFile], GameRoot, false, default);
            Assert.Null(result.Error);
            var mesh = Assert.Single(result.Meshes);
            Assert.Equal(unitId, mesh.UnitId);
            Assert.Equal(materialId, mesh.MaterialId);
            Assert.Equal(textureId, mesh.ColorTextureId);
            Assert.Equal(3, mesh.VertexCount);
            Assert.Equal(1, result.PatchFileCount);
            Assert.Contains(result.Textures, texture => texture.TextureId == textureId);

            createdDirectory = Assert.Single(ExistingReferenceDirectories(referenceParent).Except(before));
            Assert.True(File.Exists(Path.Combine(createdDirectory, "game-reference.patch_0")));
            Assert.True(File.Exists(Path.Combine(createdDirectory, "game-reference.patch_0.gpu_resources")));
            Assert.True(File.Exists(Path.Combine(createdDirectory, "game-reference.patch_0.stream")));
        }
        finally
        {
            service.Dispose();
        }

        Assert.NotNull(createdDirectory);
        Assert.False(Directory.Exists(createdDirectory));
    }

    [Fact]
    public void TryReadUnitMaterialSections_HighestLodEntryOnly_ExcludesShadowAndUngroupedMeshes()
    {
        var data = SyntheticUnit(
            [(0, 0x2001), (1, 0x2002), (2, 0x2003), (3, 0x2004), (4, 0x2005)],
            [(0, 0), (0, 1), (0, 2), (0, 3), (0, 4)],
            [
                (LodGroupHash, [(1f, 0.5f, [0]), (0.5f, 0f, [1, 2])]),
                (ShadowGroupHash, [(1f, 0f, [3])])
            ]);

        var sections = PatchResourceInspectionService.TryReadUnitMaterialSections(data, new Dictionary<ulong, ModelPreviewMaterialTextures>());

        var stream = Assert.Single(sections);
        Assert.Equal(0, stream.Key);
        Assert.Equal([0], stream.Value.Select(section => section.MeshInfoIndex).ToArray());
    }

    [Fact]
    public void TryReadUnitMaterialSections_NoVisibleLodGroup_KeepsAllMeshes()
    {
        var meshes = new (int, uint)[] { (0, 0), (0, 1), (0, 2), (0, 3), (0, 4) };
        var materials = new (uint, ulong)[] { (0, 0x2001), (1, 0x2002), (2, 0x2003), (3, 0x2004), (4, 0x2005) };

        var emptyGroups = SyntheticUnit(materials, meshes, []);
        var shadowOnly = SyntheticUnit(materials, meshes, [(ShadowGroupHash, [(1f, 0f, [0, 1])])]);

        foreach (var data in new[] { emptyGroups, shadowOnly })
        {
            var sections = PatchResourceInspectionService.TryReadUnitMaterialSections(
                data, new Dictionary<ulong, ModelPreviewMaterialTextures>());
            Assert.Equal([0, 1, 2, 3, 4], Assert.Single(sections).Value.Select(section => section.MeshInfoIndex).ToArray());
        }
    }

    private static string[] ExistingReferenceDirectories(string parent) =>
        Directory.Exists(parent)
            ? Directory.GetDirectories(parent)
            : [];

    /// <summary>
    /// 合成带材质表、MeshInfo 表与 LOD 分组表的 Unit 主数据。每个 mesh 只有一个 section，
    /// section 的材质槽直接写入 materialSlot 对应的 Unit 材质表槽位。
    /// </summary>
    private static byte[] SyntheticUnit(
        (uint Slot, ulong MaterialId)[] materials,
        (int Stream, uint MaterialSlot)[] meshes,
        (ulong Hash, (float Max, float Min, int[] Meshes)[] Entries)[] lodGroups)
    {
        const int headerSize = 0x78;
        const int meshBlockSize = 128 + 24 + 4;
        var materialsOffset = headerSize;
        var materialsSize = 4 + materials.Length * 4 + materials.Length * 8;
        var meshInfoOffset = materialsOffset + materialsSize;
        var blocksOffset = meshInfoOffset + 4 + meshes.Length * 4;
        var lodOffset = blocksOffset + meshes.Length * meshBlockSize;
        var lodBytes = BuildLodList(lodGroups);
        var data = new byte[lodOffset + lodBytes.Length];
        CompatibilityFixture.Put32(data, 0x2C, CompatibilityFixture.CurrentVersion);
        CompatibilityFixture.Put32(data, 0x30, (uint)lodOffset);
        CompatibilityFixture.Put32(data, 0x60, (uint)data.Length - 8);
        CompatibilityFixture.Put32(data, 0x64, (uint)meshInfoOffset);
        CompatibilityFixture.Put32(data, 0x70, (uint)materialsOffset);

        CompatibilityFixture.Put32(data, materialsOffset, (uint)materials.Length);
        for (var i = 0; i < materials.Length; i++)
        {
            CompatibilityFixture.Put32(data, materialsOffset + 4 + i * 4, materials[i].Slot);
            CompatibilityFixture.Put64(data, materialsOffset + 4 + materials.Length * 4 + i * 8, materials[i].MaterialId);
        }

        CompatibilityFixture.Put32(data, meshInfoOffset, (uint)meshes.Length);
        for (var i = 0; i < meshes.Length; i++)
        {
            var meshOffset = blocksOffset + i * meshBlockSize;
            CompatibilityFixture.Put32(data, meshInfoOffset + 4 + i * 4, (uint)(meshOffset - meshInfoOffset));
            CompatibilityFixture.Put32(data, meshOffset + 48, unchecked((uint)-1)); // transformIndex
            CompatibilityFixture.Put32(data, meshOffset + 56, 0);                  // SkeletonMapIdx
            CompatibilityFixture.Put32(data, meshOffset + 60, (uint)meshes[i].Stream);
            CompatibilityFixture.Put32(data, meshOffset + 104, 1);                // materialCount
            CompatibilityFixture.Put32(data, meshOffset + 108, 152);              // materials 相对偏移
            CompatibilityFixture.Put32(data, meshOffset + 120, 1);                // sectionCount
            CompatibilityFixture.Put32(data, meshOffset + 124, 128);              // sections 相对偏移
            var sectionsOffset = meshOffset + 128;
            CompatibilityFixture.Put32(data, meshOffset + 152, meshes[i].MaterialSlot);
            CompatibilityFixture.Put32(data, sectionsOffset + 0, 0);  // materialIndex
            CompatibilityFixture.Put32(data, sectionsOffset + 4, 0);  // vertexOffset
            CompatibilityFixture.Put32(data, sectionsOffset + 8, 3);  // vertexCount
            CompatibilityFixture.Put32(data, sectionsOffset + 12, 0); // indexOffset
            CompatibilityFixture.Put32(data, sectionsOffset + 16, 3); // indexCount
        }
        lodBytes.CopyTo(data, lodOffset);
        return data;
    }

    private static byte[] BuildLodList((ulong Hash, (float Max, float Min, int[] Meshes)[] Entries)[] groups)
    {
        var total = 4 + groups.Length * 4;
        foreach (var group in groups)
        {
            total += 20 + group.Entries.Length * 4;
            foreach (var entry in group.Entries) total += 12 + entry.Meshes.Length * 4;
        }
        var bytes = new byte[total];
        CompatibilityFixture.Put32(bytes, 0, (uint)groups.Length);
        var groupStart = 4 + groups.Length * 4;
        for (var groupIndex = 0; groupIndex < groups.Length; groupIndex++)
        {
            var (hash, entries) = groups[groupIndex];
            CompatibilityFixture.Put32(bytes, 4 + groupIndex * 4, (uint)groupStart);
            CompatibilityFixture.Put32(bytes, groupStart + 4, (uint)hash);
            CompatibilityFixture.Put32(bytes, groupStart + 12, 0); // footerCount
            CompatibilityFixture.Put32(bytes, groupStart + 16, (uint)entries.Length);
            var entryPosition = groupStart + 20 + entries.Length * 4;
            for (var entryIndex = 0; entryIndex < entries.Length; entryIndex++)
            {
                CompatibilityFixture.Put32(bytes, groupStart + 20 + entryIndex * 4, (uint)(entryPosition - groupStart));
                var (max, min, meshes) = entries[entryIndex];
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(entryPosition), BitConverter.SingleToUInt32Bits(max));
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(entryPosition + 4), BitConverter.SingleToUInt32Bits(min));
                CompatibilityFixture.Put32(bytes, entryPosition + 8, (uint)meshes.Length);
                for (var meshIndex = 0; meshIndex < meshes.Length; meshIndex++)
                    CompatibilityFixture.Put32(bytes, entryPosition + 12 + meshIndex * 4, (uint)meshes[meshIndex]);
                entryPosition += 12 + meshes.Length * 4;
            }
            groupStart = entryPosition;
        }
        return bytes;
    }

    private static byte[] Material(ulong parentMaterialId, params (uint Semantic, ulong TextureId)[] inputs)
    {
        var data = new byte[0x88 + inputs.Length * 4 + inputs.Length * 8];
        CompatibilityFixture.Put64(data, 0x18, parentMaterialId);
        CompatibilityFixture.Put32(data, 0x40, (uint)inputs.Length);
        for (var index = 0; index < inputs.Length; index++)
            CompatibilityFixture.Put32(data, 0x88 + index * 4, inputs[index].Semantic);
        var textureIdsOffset = 0x88 + inputs.Length * 4;
        for (var index = 0; index < inputs.Length; index++)
            CompatibilityFixture.Put64(data, textureIdsOffset + index * 8, inputs[index].TextureId);
        return data;
    }

    private static CompatibilityFixture.Resource Rgba8Texture(ulong textureId)
    {
        const int headerSize = 148;
        var main = new byte[0xC0 + headerSize];
        "DDS "u8.CopyTo(main.AsSpan(0xC0));
        BitConverter.GetBytes(32).CopyTo(main, 0xC0 + 12);  // height
        BitConverter.GetBytes(32).CopyTo(main, 0xC0 + 16);  // width
        BitConverter.GetBytes(1).CopyTo(main, 0xC0 + 28);   // mip count
        BitConverter.GetBytes(28).CopyTo(main, 0xC0 + 128); // DXGI_FORMAT_R8G8B8A8_UNORM
        var payload = new byte[32 * 32 * 4];
        Array.Fill(payload, (byte)255);
        return new CompatibilityFixture.Resource(textureId, PatchResourceTypeIds.Texture, main, payload);
    }

    /// <summary>三角形 Unit，带 layout 流与 GPU 载荷，与材质渲染分类测试的合成夹具一致。</summary>
    private static CompatibilityFixture.Resource TriangleUnit(ulong id, float offsetX)
    {
        var resource = CompatibilityFixture.GpuUnit();
        const int streamInfo = 0x98;
        const int vertexBytes = 3 * 3 * sizeof(float);
        CompatibilityFixture.Put32(resource.Data, streamInfo + 0x160, 3);
        CompatibilityFixture.Put32(resource.Data, streamInfo + 0x1a4, vertexBytes);
        CompatibilityFixture.Put32(resource.Data, streamInfo + 0x1a8, vertexBytes);
        var gpu = new byte[vertexBytes + 6];
        float[] positions = [offsetX, 0, 0, offsetX + 1, 0, 0, offsetX, 1, 0];
        for (var index = 0; index < positions.Length; index++)
            CompatibilityFixture.Put32(gpu, index * sizeof(float), BitConverter.SingleToUInt32Bits(positions[index]));
        new byte[] { 0, 0, 1, 0, 2, 0 }.CopyTo(gpu, vertexBytes);
        return resource with { Id = id, Gpu = gpu };
    }

    /// <summary>在三角形 Unit 上追加 MeshInfo 与 Unit 材质表，使三角形 section 绑定指定材质。</summary>
    private static CompatibilityFixture.Resource UnitWithMaterialSlot(ulong unitId, ulong materialId)
    {
        var resource = TriangleUnit(unitId, 0);
        var data = resource.Data;
        var materialsOffset = data.Length;
        var meshInfoOffset = materialsOffset + 16;
        var meshEntryOffset = meshInfoOffset + 8;
        var slotsOffset = meshEntryOffset + 128;
        var sectionOffset = slotsOffset + 4;
        var extended = new byte[sectionOffset + 24];
        data.CopyTo(extended, 0);
        CompatibilityFixture.Put32(extended, 0x60, (uint)extended.Length - 8);
        CompatibilityFixture.Put32(extended, 0x64, (uint)meshInfoOffset);
        CompatibilityFixture.Put32(extended, 0x70, (uint)materialsOffset);

        CompatibilityFixture.Put32(extended, materialsOffset, 1);
        CompatibilityFixture.Put32(extended, materialsOffset + 4, 0);
        CompatibilityFixture.Put64(extended, materialsOffset + 8, materialId);

        CompatibilityFixture.Put32(extended, meshInfoOffset, 1);
        CompatibilityFixture.Put32(extended, meshInfoOffset + 4, 8);
        CompatibilityFixture.Put32(extended, meshEntryOffset + 48, unchecked((uint)-1));
        CompatibilityFixture.Put32(extended, meshEntryOffset + 56, 0);
        CompatibilityFixture.Put32(extended, meshEntryOffset + 60, 0);
        CompatibilityFixture.Put32(extended, meshEntryOffset + 104, 1);
        CompatibilityFixture.Put32(extended, meshEntryOffset + 108, (uint)(slotsOffset - meshEntryOffset));
        CompatibilityFixture.Put32(extended, meshEntryOffset + 120, 1);
        CompatibilityFixture.Put32(extended, meshEntryOffset + 124, (uint)(sectionOffset - meshEntryOffset));

        CompatibilityFixture.Put32(extended, slotsOffset, 0);
        CompatibilityFixture.Put32(extended, sectionOffset + 0, 0);
        CompatibilityFixture.Put32(extended, sectionOffset + 4, 0);
        CompatibilityFixture.Put32(extended, sectionOffset + 8, 3);
        CompatibilityFixture.Put32(extended, sectionOffset + 12, 0);
        CompatibilityFixture.Put32(extended, sectionOffset + 16, 3);
        return resource with { Data = extended };
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
