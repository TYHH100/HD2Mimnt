using System.Buffers.Binary;
using System.Text;
using HD2Mimnt.Core.Analysis;

namespace HD2Mimnt.Tests.Analysis;

public sealed class ResourceReferenceScannerTests : IDisposable
{
    private const ulong Unit = ResourceReferenceScanner.UnitTypeId;
    private const ulong Material = ResourceReferenceScanner.MaterialTypeId;
    private const ulong Texture = ResourceReferenceScanner.TextureTypeId;
    private const ulong Lua = ResourceReferenceScanner.LuaTypeId;
    private const ulong Prefab = 0xab2f78e885f513c6;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"HD2Mimnt-References-{Guid.NewGuid():N}");

    public ResourceReferenceScannerTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void ReadUnitMaterialIds_ShouldParseMaterialsTableAndRejectInvalidRanges()
    {
        var materialA = 0x1111111111111111UL;
        var materialB = 0x2222222222222222UL;
        var data = BuildUnitData(materialA, materialB);
        Assert.Equal([materialA, materialB], ResourceReferenceScanner.ReadUnitMaterialIds(data));

        Assert.Empty(ResourceReferenceScanner.ReadUnitMaterialIds(new byte[0x70]));
        var invalid = BuildUnitData(materialA);
        BinaryPrimitives.WriteInt32LittleEndian(invalid.AsSpan(0x70), invalid.Length);
        Assert.Empty(ResourceReferenceScanner.ReadUnitMaterialIds(invalid));
        var truncated = BuildUnitData(materialA);
        BinaryPrimitives.WriteInt32LittleEndian(truncated.AsSpan(0x80), 4096);
        Assert.Empty(ResourceReferenceScanner.ReadUnitMaterialIds(truncated));
    }

    [Fact]
    public void ReadMaterialTextureIds_ShouldParseTextureTable()
    {
        var textureA = 0x3333333333333333UL;
        var textureB = 0x4444444444444444UL;
        var data = BuildMaterialData(textureA, textureB);
        Assert.Equal([textureA, textureB], ResourceReferenceScanner.ReadMaterialTextureIds(data));

        Assert.Empty(ResourceReferenceScanner.ReadMaterialTextureIds(new byte[0x40]));
        var truncated = BuildMaterialData(textureA);
        BinaryPrimitives.WriteInt32LittleEndian(truncated.AsSpan(0x40), 4096);
        Assert.Empty(ResourceReferenceScanner.ReadMaterialTextureIds(truncated));
    }

    [Fact]
    public void ReadLuaReferenceIds_ShouldResolveNumericHexAndResourceNameHash()
    {
        var hexId = 0xabcdef0123456789UL;
        var decimalId = 0x1234567890abcdefUL;
        var resourceName = "mods/example/shared";
        var hashId = BslModDetector.ResourceHash(resourceName);
        var matcher = new ResourceIdMatcher([hexId, decimalId, hashId]);
        var body = $"local a = 0x{hexId:X16}\nlocal b = {decimalId}\nrequire(\"{resourceName}\")\n";
        var ids = ResourceReferenceScanner.ReadLuaReferenceIds(BuildLuaData(body), matcher);
        Assert.Contains(hexId, ids);
        Assert.Contains(decimalId, ids);
        Assert.Contains(hashId, ids);
        Assert.Equal(3, ids.Count);
    }

    [Fact]
    public void ReadLuaReferenceIds_ShouldFindRawIdsInBinaryBody()
    {
        var target = 0x0102030405060708UL;
        var matcher = new ResourceIdMatcher([target]);
        var body = new byte[] { 1, 2, 3, 4, 5, 6, 7 };
        var data = BuildLuaData(body);
        Assert.Empty(ResourceReferenceScanner.ReadLuaReferenceIds(data, matcher));
        var payload = body.Concat(BitConverter.GetBytes(target)).ToArray();
        Assert.Equal([target], ResourceReferenceScanner.ReadLuaReferenceIds(BuildLuaData(payload), matcher));
    }

    [Fact]
    public void ReadLuaReferenceIds_ShouldIgnoreBareHexTokensFromDataLists()
    {
        // HD2CL_MODEL_V1 等数据清单中的裸 16 位十六进制 ID 会被其它模组覆盖原版资源时误判为依赖。
        var materialId = 0x07f849f5503f411cUL;
        var matcher = new ResourceIdMatcher([materialId]);
        var body = $"local data = {{\"materials\":[\"{materialId:x16}\"]}}\n";
        Assert.Empty(ResourceReferenceScanner.ReadLuaReferenceIds(BuildLuaData(body), matcher));
        // 显式 0x 前缀仍视为脚本主动引用。
        var explicitBody = $"local id = 0x{materialId:x16}\n";
        Assert.Equal([materialId], ResourceReferenceScanner.ReadLuaReferenceIds(BuildLuaData(explicitBody), matcher));
    }

    [Fact]
    public void ReadLuaReferenceIds_ShouldOnlyResolveRealRequireCalls()
    {
        var moduleName = "mods/example/registry";
        var hashId = BslModDetector.ResourceHash(moduleName);
        var matcher = new ResourceIdMatcher([hashId]);
        // 普通字符串、表项键名与拼接标识符都不是 require 调用。
        var body = $"local a = \"{moduleName}\"\nlocal t = {{[\"{moduleName}\"] = 1}}\nmyrequire(\"{moduleName}\")\n"
            + $"local b = require('{moduleName}')\n";
        var ids = ResourceReferenceScanner.ReadLuaReferenceIds(BuildLuaData(body), matcher);
        Assert.Equal([hashId], ids);
    }

    [Fact]
    public void ReadLuaBundledModules_ShouldParseBracketTableEntries()
    {
        var body = Encoding.UTF8.GetBytes(
            "local modules = {\n  [\"mods/lc/ias_appearance/registry\"] = [=[ return {} ]=],\n"
            + "  ['mods/lc/ias_patch_physics'] = { x = 1 },\n  [\"plain\"] = 1,\n}\n");
        var modules = ResourceReferenceScanner.ReadLuaBundledModules(body);
        Assert.Equal(2, modules.Count);
        Assert.Contains("mods/lc/ias_appearance/registry", modules);
        Assert.Contains("mods/lc/ias_patch_physics", modules);
        Assert.DoesNotContain("plain", modules);
    }

    [Fact]
    public void ReadMaterialParentIds_ShouldReadParentIdAtOffset()
    {
        var materialId = 0x5151515151515151UL;
        var parentId = 0x5252525252525252UL;
        var data = BuildMaterialData(0x5353535353535353UL);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(0x18), parentId);
        var patch = WritePatch("parent.patch_0", (materialId, Material, data));
        var parents = ResourceReferenceScanner.ReadMaterialParentIds(patch, PatchResourceIndexReader.Read(patch));
        Assert.Equal(parentId, Assert.Single(parents).Value);
        Assert.Equal(materialId, Assert.Single(parents).Key);
    }

    [Fact]
    public void ScanPatchFile_ShouldExtractStructuralAndGenericReferences()
    {
        var unitId = 0xaaaaaaaaaaaaaaaaUL;
        var materialId = 0xbbbbbbbbbbbbbbbbUL;
        var textureId = 0xccccccccccccccccUL;
        var prefabId = 0xddddddddddddddddUL;
        var patch = WritePatch("structural.patch_0",
            (unitId, Unit, BuildUnitData(materialId)),
            (materialId, Material, BuildMaterialData(textureId)),
            (textureId, Texture, new byte[64]),
            (prefabId, Prefab, BitConverter.GetBytes(textureId)));
        var matcher = new ResourceIdMatcher([unitId, materialId, textureId, prefabId]);
        var entries = PatchResourceIndexReader.Read(patch);
        var references = ResourceReferenceScanner.ScanPatchFile(patch, entries, matcher);

        Assert.Contains(references, reference => reference.SourceResourceId == unitId
            && reference.TargetResourceId == materialId && reference.Kind == ResourceReferenceKind.Material);
        Assert.Contains(references, reference => reference.SourceResourceId == materialId
            && reference.TargetResourceId == textureId && reference.Kind == ResourceReferenceKind.Texture);
        Assert.Contains(references, reference => reference.SourceResourceId == prefabId
            && reference.TargetResourceId == textureId && reference.Kind == ResourceReferenceKind.Embedded);
        // 贴图不读取载荷，也不会把自身 ID 当作引用。
        Assert.DoesNotContain(references, reference => reference.SourceResourceId == textureId);
        Assert.DoesNotContain(references, reference => reference.SourceResourceId == reference.TargetResourceId);
    }

    [Fact]
    public void ScanPatchFile_ShouldResolveLuaReferencesAndIgnoreSelf()
    {
        var luaId = 0xeeeeeeeeeeeeeeeeUL;
        var targetId = 0xffffffffffffffffUL;
        var body = $"local id = 0x{targetId:X16}\nlocal self = 0x{luaId:X16}\n";
        var patch = WritePatch("lua.patch_0",
            (luaId, Lua, BuildLuaData(body)),
            (targetId, Texture, new byte[64]));
        var matcher = new ResourceIdMatcher([luaId, targetId]);
        var references = ResourceReferenceScanner.ScanPatchFile(patch, PatchResourceIndexReader.Read(patch), matcher);

        var reference = Assert.Single(references);
        Assert.Equal(luaId, reference.SourceResourceId);
        Assert.Equal(targetId, reference.TargetResourceId);
        Assert.Equal(ResourceReferenceKind.Lua, reference.Kind);
    }

    [Fact]
    public void Reader_ShouldExposeDataOffsetForReferenceScanning()
    {
        var id = 0x9999999999999999UL;
        var data = BuildMaterialData(0x8888888888888888UL);
        var patch = WritePatch("offset.patch_0", (id, Material, data));
        var entry = Assert.Single(PatchResourceIndexReader.Read(patch));
        Assert.Equal(184UL, entry.DataOffset);
        Assert.Equal((uint)data.Length, entry.DataSize);
    }

    private string WritePatch(string name, params (ulong Id, ulong Type, byte[] Data)[] resources)
    {
        var path = Path.Combine(_root, name);
        const int headerSize = 72 + 32;
        var dataStart = (ulong)(headerSize + resources.Length * 80);
        var offsets = new ulong[resources.Length];
        var cursor = dataStart;
        for (var index = 0; index < resources.Length; index++)
        {
            offsets[index] = cursor;
            cursor += (ulong)resources[index].Data.Length;
        }
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(0xF0000011u);
        writer.Write(1u);
        writer.Write((uint)resources.Length);
        writer.Write(new byte[60]);
        writer.Write(new byte[32]);
        for (var index = 0; index < resources.Length; index++)
        {
            writer.Write(resources[index].Id);
            writer.Write(resources[index].Type);
            writer.Write(offsets[index]);
            writer.Write(new byte[32]);
            writer.Write((uint)resources[index].Data.Length);
            writer.Write(0u);
            writer.Write(0u);
            writer.Write(new byte[12]);
        }
        foreach (var resource in resources) writer.Write(resource.Data);
        return path;
    }

    private static byte[] BuildUnitData(params ulong[] materialIds)
    {
        const int materialsTableOffset = 0x70;
        const int tableOffset = 0x80;
        var data = new byte[tableOffset + sizeof(int) + materialIds.Length * sizeof(uint) + materialIds.Length * sizeof(ulong)];
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(materialsTableOffset), tableOffset);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(tableOffset), materialIds.Length);
        var idsStart = tableOffset + sizeof(int) + materialIds.Length * sizeof(uint);
        for (var index = 0; index < materialIds.Length; index++)
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(idsStart + index * sizeof(ulong)), materialIds[index]);
        return data;
    }

    private static byte[] BuildMaterialData(params ulong[] textureIds)
    {
        const int textureCountOffset = 0x40;
        const int textureTableOffset = 0x88;
        var data = new byte[textureTableOffset + textureIds.Length * sizeof(uint) + textureIds.Length * sizeof(ulong)];
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(textureCountOffset), textureIds.Length);
        var idsStart = textureTableOffset + textureIds.Length * sizeof(uint);
        for (var index = 0; index < textureIds.Length; index++)
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(idsStart + index * sizeof(ulong)), textureIds[index]);
        return data;
    }

    private static byte[] BuildLuaData(string body) => BuildLuaData(Encoding.UTF8.GetBytes(body));

    private static byte[] BuildLuaData(byte[] body)
    {
        var data = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(data, (uint)body.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 2);
        body.CopyTo(data, 8);
        return data;
    }

    public void Dispose() => Directory.Delete(_root, true);
}
