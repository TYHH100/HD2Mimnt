using System.Buffers.Binary;
using HD2Mimnt.Infrastructure.ModelConversion;
using HD2Mimnt.Infrastructure.ModelConversion.Ias2;

namespace HD2Mimnt.Tests.ModelConversion;

public sealed class Ias2ConversionTests
{
    [Fact]
    public void Uuid5_MatchesUpstream()
    {
        var value = Ias2Identity.Uuid5(Ias2Identity.UrlNamespace, "hd2/ordinary/test");
        Assert.Equal(Guid.Parse("4c9c324c-252c-5669-8720-ff03ada61130"), value);
        Assert.Equal("4c9c324c252c56698720ff03ada61130", Ias2Identity.Hex(value));
    }

    [Theory]
    [InlineData("BFM-16", "BFM-16 Patch")]
    [InlineData("BFM-16 patch", "BFM-16 Patch")]
    [InlineData("A-9 地狱伞兵", "A-9 地狱伞兵 Patch")]
    [InlineData("", "未命名模型 Patch")]
    public void PatchTitle_AppendsMarker(string name, string expected)
        => Assert.Equal(expected, Ias2Identity.PatchTitle(name));

    [Fact]
    public void Catalog_LoadsStockContractsAndBones()
    {
        Assert.Equal(298, Ias2Catalog.Contracts.Count);
        Assert.True(Ias2Catalog.Owners.ContainsKey("d760c26d3a21c955"));
        Assert.Equal("root", Ias2Catalog.Bones[3167719909]);
    }

    [Fact]
    public void Retarget_IdentityProducesRootRow()
    {
        var unit = SyntheticUnit(out var hash);
        var known = new Dictionary<uint, string> { [hash] = "root" };
        var skeleton = Ias2Retarget.Skeleton(unit);
        Assert.Single(skeleton.Hashes);
        Assert.Equal(hash, skeleton.Hashes[0]);
        var source = Ias2Retarget.StockFrames(unit, known);
        Assert.True(source.ContainsKey(hash));
        var rows = Ias2Retarget.Profile(unit, source, known, [], new Dictionary<string, int>(), []);
        var row = Assert.Single(rows);
        Assert.Equal(1, row.Node);
        Assert.Equal("root", row.Name);
        Assert.Equal(0, row.Operation);
        Assert.Equal(12, row.Basis!.Length);
        // 上游是 basis.T[:, :3].flatten()：单位矩阵展开后 1 落在 0 / 4 / 8。
        Assert.Equal(new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 }, row.Basis);
    }

    [Fact]
    public void Quaternion_IdentityIsUnitW()
    {
        var value = Ias2Retarget.Quaternion([1, 0, 0, 0, 1, 0, 0, 0, 1]);
        Assert.Equal(new double[] { 0, 0, 0, 1 }, value);
    }

    [Fact]
    public void Source_ReadsPatchTriplet()
    {
        var root = Path.Combine(Path.GetTempPath(), "ias2-source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var lua = new byte[] { 1, 0, 0, 0, 2, 0, 0, 0, 42 };
            var entries = new Dictionary<(ulong Type, ulong Id), IasResource>
            {
                [(IasResourceTypes.Lua, 0x1234)] = new(lua, [], [], [0, 0, 16, 16])
            };
            var buffers = IasArchive.Write(entries);
            var stem = Path.Combine(root, "9ba626afa44a3aa3.patch_0");
            File.WriteAllBytes(stem, buffers.Toc);
            File.WriteAllBytes(stem + ".stream", buffers.Stream);
            File.WriteAllBytes(stem + ".gpu_resources", buffers.Gpu);

            using var source = Ias2Source.Open(root, null, default);
            var group = Assert.Single(source.Groups);
            Assert.Equal("9ba626afa44a3aa3", group.Archive);
            Assert.Equal(0, group.Slot);
            Assert.Equal(lua, group.Records[(IasResourceTypes.Lua, 0x1234UL)].Toc);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Source_ToleratesEmptyTypeRecord()
    {
        var root = Path.Combine(Path.GetTempPath(), "ias2-empty-type-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // 作者工具会在类型表里留下计数为 0 的空条目；上游 Counter 比较不计零值，不能因此拒绝。
            var entries = new Dictionary<(ulong Type, ulong Id), IasResource>
            {
                [(IasResourceTypes.Lua, 0x1234)] = new(new byte[] { 1, 2, 3 }, [], [], [0, 0, 16, 16])
            };
            var buffers = IasArchive.Write(entries);
            var stem = Path.Combine(root, "9ba626afa44a3aa3.patch_0");
            File.WriteAllBytes(stem, WithEmptyTypeRecord(buffers.Toc, IasResourceTypes.Material));
            File.WriteAllBytes(stem + ".stream", buffers.Stream);
            File.WriteAllBytes(stem + ".gpu_resources", buffers.Gpu);

            using var source = Ias2Source.Open(root, null, default);
            var group = Assert.Single(source.Groups);
            Assert.Equal(new byte[] { 1, 2, 3 }, group.Records[(IasResourceTypes.Lua, 0x1234UL)].Toc);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Source_CollectsDuplicateSlotsOnlyWhenAllowed()
    {
        var root = Path.Combine(Path.GetTempPath(), "ias2-dup-slot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // 模块化外观：每个部件目录各带一份 patch_0，部署时会被顺序重编号成 patch_0…patch_N。
            foreach (var folder in new[] { "内裤", "本体" })
            {
                var entries = new Dictionary<(ulong Type, ulong Id), IasResource>
                {
                    [(IasResourceTypes.Lua, (ulong)folder.Length)] = new([(byte)folder.Length], [], [], [0, 0, 16, 16])
                };
                var buffers = IasArchive.Write(entries);
                var stem = Path.Combine(root, folder, "9ba626afa44a3aa3.patch_0");
                Directory.CreateDirectory(Path.GetDirectoryName(stem)!);
                File.WriteAllBytes(stem, buffers.Toc);
                File.WriteAllBytes(stem + ".stream", buffers.Stream);
                File.WriteAllBytes(stem + ".gpu_resources", buffers.Gpu);
            }

            Assert.Throws<InvalidDataException>(() => Ias2Source.Open(root, null, default));
            using var source = Ias2Source.Open(root, null, default, allowDuplicateSlots: true);
            Assert.Equal(2, source.Groups.Count);
            Assert.Equal([0, 1], source.Groups.Select(group => group.Sequence).Order().ToList());
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static byte[] WithEmptyTypeRecord(byte[] toc, ulong kind)
    {
        var typeCount = BinaryPrimitives.ReadUInt32LittleEndian(toc.AsSpan(4));
        var rowCount = BinaryPrimitives.ReadUInt32LittleEndian(toc.AsSpan(8));
        var tableEnd = IasArchive.HeaderSize + IasArchive.TypeRecordSize * (int)typeCount;
        var result = new byte[toc.Length + IasArchive.TypeRecordSize];
        toc.AsSpan(0, IasArchive.HeaderSize).CopyTo(result);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), typeCount + 1);
        toc.AsSpan(IasArchive.HeaderSize, tableEnd - IasArchive.HeaderSize).CopyTo(result.AsSpan(IasArchive.HeaderSize));
        var extra = IasArchive.HeaderSize + IasArchive.TypeRecordSize * (int)typeCount;
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(extra + 8), kind);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(extra + 16), 0);
        toc.AsSpan(tableEnd).CopyTo(result.AsSpan(tableEnd + IasArchive.TypeRecordSize));
        for (var index = 0; index < rowCount; index++)
        {
            var offset = tableEnd + IasArchive.TypeRecordSize + IasArchive.RowSize * index + 16;
            var value = BinaryPrimitives.ReadUInt64LittleEndian(result.AsSpan(offset));
            BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(offset), value + (ulong)IasArchive.TypeRecordSize);
        }
        return result;
    }

    private static byte[] SyntheticUnit(out uint hash)
    {
        // 节点表四段紧凑排列（与 Ias2Retarget.Skeleton / 上游 ordinary.skeleton 一致）：
        // [count × 64 局部矩阵][count × 64 世界矩阵][count × 4 父索引+保留][count × 4 哈希]，
        // 表头是 4 字节条数 + 12 字节保留，偏移 52 存放表头位置。
        const int transform = 68;
        const int start = transform + 16;
        var unit = new byte[start + 132 + 4];
        BinaryPrimitives.WriteUInt32LittleEndian(unit.AsSpan(52), transform);
        BinaryPrimitives.WriteUInt32LittleEndian(unit.AsSpan(transform), 1);
        var values = new[] { 1f, 0, 0, 0, 0, 1f, 0, 0, 0, 0, 1f, 0, 0, 0, 0, 1f };
        var local = start;
        var world = start + 64;
        for (var index = 0; index < values.Length; index++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(unit.AsSpan(local + index * 4), values[index]);
            BinaryPrimitives.WriteSingleLittleEndian(unit.AsSpan(world + index * 4), values[index]);
        }
        BinaryPrimitives.WriteUInt16LittleEndian(unit.AsSpan(start + 128 + 2), 0);
        hash = IasHash.Murmur32("root");
        BinaryPrimitives.WriteUInt32LittleEndian(unit.AsSpan(start + 132), hash);
        return unit;
    }
}
