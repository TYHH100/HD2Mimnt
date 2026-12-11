using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using HD2Mimnt.Core.Hd2IAS;
using HD2Mimnt.Infrastructure.ModelConversion;
using HD2Mimnt.Infrastructure.ModelConversion.Ias2;

namespace HD2Mimnt.Tests.ModelConversion;

/// <summary>配对路线端到端：模型补丁 + 隐式骨骼包 → 标准模型 ZIP。</summary>
public sealed class Ias2PairedConverterTests
{
    [Fact]
    public async Task Build_WritesPrivateUnitBonesEntryAndPackage()
    {
        var contract = Ias2Catalog.Contracts.First(item =>
            item.Domain == "body" && item.Recipes.Any(recipe => recipe.Parts.Count > 0));
        var recipe = contract.Recipes.First(item => item.Parts.Count > 0);
        var stock = recipe.Parts[0].Resource;
        const ulong unitId = 0x0000000000001234;

        var root = Path.Combine(Path.GetTempPath(), "ias2-paired-" + Guid.NewGuid().ToString("N"));
        var mod = Path.Combine(root, "mod");
        var pack = Path.Combine(root, "pack");
        var data = Path.Combine(root, "data");
        var output = Path.Combine(root, "out");
        foreach (var folder in new[] { mod, pack, data, output }) Directory.CreateDirectory(folder);
        try
        {
            var unit = SyntheticUnit();
            var entries = new Dictionary<(ulong Type, ulong Id), IasResource>
            {
                [(IasResourceTypes.Unit, unitId)] = new(unit, [], [])
            };
            var buffers = IasArchive.Write(entries);
            var stem = Path.Combine(mod, "Addon", contract.Archive + ".patch_0");
            Directory.CreateDirectory(Path.GetDirectoryName(stem)!);
            File.WriteAllBytes(stem, buffers.Toc);
            File.WriteAllBytes(stem + ".stream", buffers.Stream);
            File.WriteAllBytes(stem + ".gpu_resources", buffers.Gpu);

            var rig = Rigbin(unitId);
            File.WriteAllBytes(Path.Combine(pack, "part.rigbin"), rig);
            var isolation = new StringBuilder();
            isolation.AppendLine("domain=body");
            isolation.AppendLine("archive=0x" + contract.Archive);
            isolation.AppendLine("equipment=0x" + recipe.Key);
            foreach (var part in contract.Recipes
                         .Where(item => item.Domain != "helmet")
                         .SelectMany(item => item.Parts).Select(item => item.Resource)
                         .Distinct(StringComparer.Ordinal))
                isolation.AppendLine($"unit=0x{part},0x{unitId:x16}");
            File.WriteAllText(Path.Combine(pack, "body.isolation.ini"), isolation.ToString(), new UTF8Encoding(false));

            var packageBody = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(packageBody.AsSpan(8), 0);
            var native = IasArchive.Write(new Dictionary<(ulong Type, ulong Id), IasResource>
            {
                [(IasResourceTypes.Package, ulong.Parse(contract.Archive, System.Globalization.NumberStyles.HexNumber))] =
                    new(packageBody, [], [])
            });
            File.WriteAllBytes(Path.Combine(data, contract.Archive), native.Toc);

            var result = await Ias2PairedConverter.BuildAsync(new Ias2ConvertRequest(
                mod, "测试模型", "作者", data, output, null, pack), null, CancellationToken.None);

            Assert.True(File.Exists(result.OutputPath));
            using var archive = ZipFile.OpenRead(result.OutputPath);
            Assert.NotNull(archive.GetEntry("manifest.json"));
            var core = archive.GetEntry("Addon/9ba626afa44a3aa3.patch_0");
            Assert.NotNull(core);
            using var stream = core!.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var rows = IasArchive.ReadRows(buffer.ToArray());
            Assert.Contains(rows.Keys, key => key.Type == IasResourceTypes.Unit);
            Assert.Contains(rows.Keys, key => key.Type == IasResourceTypes.Bones);
            Assert.Contains(rows.Keys, key => key.Type == IasResourceTypes.Lua);
            Assert.Contains(rows.Keys, key => key.Type == IasResourceTypes.Package);
            var lua = rows.First(pair => pair.Key.Type == IasResourceTypes.Lua).Value;
            var code = Encoding.UTF8.GetString(buffer.ToArray(), (int)lua.TocOffset + 8, (int)lua.TocSize - 8);
            Assert.Contains("-- HD2-Addon: mods/ias_port/ias_", code);
            Assert.Contains("bus.register", code);
            Assert.Contains("[\"rig\"]=\"legacy\"", code);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    /// <summary>差分配置里的自由部件树要写进 descriptor 的 model.domains，而不是被写死成空表。</summary>
    [Fact]
    public async Task Build_WritesFreePartsDomainsIntoDescriptor()
    {
        var contract = Ias2Catalog.Contracts.First(item =>
            item.Domain == "body" && item.Recipes.Any(recipe => recipe.Parts.Count > 0));
        var recipe = contract.Recipes.First(item => item.Parts.Count > 0);
        const ulong unitId = 0x0000000000001234;

        var root = Path.Combine(Path.GetTempPath(), "ias2-paired-domains-" + Guid.NewGuid().ToString("N"));
        var mod = Path.Combine(root, "mod");
        var pack = Path.Combine(root, "pack");
        var data = Path.Combine(root, "data");
        var output = Path.Combine(root, "out");
        foreach (var folder in new[] { mod, pack, data, output }) Directory.CreateDirectory(folder);
        try
        {
            var unit = SyntheticUnit();
            var entries = new Dictionary<(ulong Type, ulong Id), IasResource>
            {
                [(IasResourceTypes.Unit, unitId)] = new(unit, [], [])
            };
            var buffers = IasArchive.Write(entries);
            var stem = Path.Combine(mod, "Addon", contract.Archive + ".patch_0");
            Directory.CreateDirectory(Path.GetDirectoryName(stem)!);
            File.WriteAllBytes(stem, buffers.Toc);
            File.WriteAllBytes(stem + ".stream", buffers.Stream);
            File.WriteAllBytes(stem + ".gpu_resources", buffers.Gpu);

            var rig = Rigbin(unitId);
            File.WriteAllBytes(Path.Combine(pack, "part.rigbin"), rig);
            var isolation = new StringBuilder();
            isolation.AppendLine("domain=body");
            isolation.AppendLine("archive=0x" + contract.Archive);
            isolation.AppendLine("equipment=0x" + recipe.Key);
            foreach (var part in contract.Recipes
                         .Where(item => item.Domain != "helmet")
                         .SelectMany(item => item.Parts).Select(item => item.Resource)
                         .Distinct(StringComparer.Ordinal))
                isolation.AppendLine($"unit=0x{part},0x{unitId:x16}");
            File.WriteAllText(Path.Combine(pack, "body.isolation.ini"), isolation.ToString(), new UTF8Encoding(false));

            // 自由部件：一个部件两个选项，选项路由把原版部件指到私有部件。
            var difference = new StringBuilder();
            difference.AppendLine("domain=body");
            difference.AppendLine("archive=0x" + contract.Archive);
            difference.AppendLine("equipment=0x" + recipe.Key);
            difference.AppendLine("difference_logic=free_parts");
            difference.AppendLine("free_part=fp_t,部件甲,fo_a");
            difference.AppendLine("free_option=fp_t,fo_a,");
            difference.AppendLine("free_option=fp_t,fo_b,");
            difference.AppendLine($"free_route=fp_t,fo_a,0x{recipe.Parts[0].Resource},0x{unitId:x16},0x{unitId:x16}");
            difference.AppendLine("free_part_display_name=fp_t,部件甲名称");
            File.WriteAllText(Path.Combine(pack, "body.difference.ini"), difference.ToString(), new UTF8Encoding(false));

            var packageBody = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(packageBody.AsSpan(8), 0);
            var native = IasArchive.Write(new Dictionary<(ulong Type, ulong Id), IasResource>
            {
                [(IasResourceTypes.Package, ulong.Parse(contract.Archive, System.Globalization.NumberStyles.HexNumber))] =
                    new(packageBody, [], [])
            });
            File.WriteAllBytes(Path.Combine(data, contract.Archive), native.Toc);

            var result = await Ias2PairedConverter.BuildAsync(new Ias2ConvertRequest(
                mod, "测试模型", "作者", data, output, null, pack), null, CancellationToken.None);

            using var archive = ZipFile.OpenRead(result.OutputPath);
            var core = archive.GetEntry("Addon/9ba626afa44a3aa3.patch_0");
            Assert.NotNull(core);
            using var stream = core!.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var rows = IasArchive.ReadRows(buffer.ToArray());
            var lua = rows.First(pair => pair.Key.Type == IasResourceTypes.Lua).Value;
            var code = Encoding.UTF8.GetString(buffer.ToArray(), (int)lua.TocOffset + 8, (int)lua.TocSize - 8);
            // domains 不再为空：部件、选项与路由都进了 descriptor。
            Assert.Contains("[\"domains\"]={", code);
            Assert.Contains("fp_t", code);
            Assert.Contains("fo_a", code);
            Assert.Contains("fo_b", code);
            Assert.Contains("[\"default\"]=\"fo_a", code);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    /// <summary>单节点 Unit：节点表四段紧凑排列，世界矩阵为单位矩阵。</summary>
    private static byte[] SyntheticUnit()
    {
        const int transform = 68;
        const int start = transform + 16;
        var unit = new byte[start + 132 + 4];
        BinaryPrimitives.WriteUInt32LittleEndian(unit.AsSpan(52), transform);
        BinaryPrimitives.WriteUInt32LittleEndian(unit.AsSpan(transform), 1);
        var values = new[] { 1f, 0, 0, 0, 0, 1f, 0, 0, 0, 0, 1f, 0, 0, 0, 0, 1f };
        for (var index = 0; index < values.Length; index++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(unit.AsSpan(start + index * 4), values[index]);
            BinaryPrimitives.WriteSingleLittleEndian(unit.AsSpan(start + 64 + index * 4), values[index]);
        }
        BinaryPrimitives.WriteUInt16LittleEndian(unit.AsSpan(start + 128 + 2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(unit.AsSpan(start + 132), IasHash.Murmur32("root"));
        return unit;
    }

    private static byte[] Rigbin(ulong unit)
    {
        using var stream = new MemoryStream();
        var header = new byte[32];
        Encoding.ASCII.GetBytes("HD2IRG1\0").CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), 1);
        stream.Write(header);

        var source = new byte[120];
        Encoding.UTF8.GetBytes("root").CopyTo(source, 0);
        BinaryPrimitives.WriteInt32LittleEndian(source.AsSpan(64), -1);
        WriteIdentity(source.AsSpan(72));
        stream.Write(source);

        var profile = new byte[28];
        BinaryPrimitives.WriteUInt64LittleEndian(profile, unit);
        BinaryPrimitives.WriteUInt32LittleEndian(profile.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(profile.AsSpan(12), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(profile.AsSpan(20), 1);
        stream.Write(profile);

        var node = new byte[132];
        Encoding.UTF8.GetBytes("root").CopyTo(node, 0);
        BinaryPrimitives.WriteInt32LittleEndian(node.AsSpan(64), -1);
        BinaryPrimitives.WriteInt32LittleEndian(node.AsSpan(68), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(node.AsSpan(72), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(node.AsSpan(76), 1057);
        BinaryPrimitives.WriteSingleLittleEndian(node.AsSpan(80), 1f);
        WriteIdentity(node.AsSpan(84));
        stream.Write(node);
        stream.Write(new byte[16]);

        var bytes = stream.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), IasBinary.Crc32(bytes.AsSpan(32)));
        return bytes;
    }

    private static void WriteIdentity(Span<byte> target)
    {
        var values = new[] { 1f, 0, 0, 0, 0, 1f, 0, 0, 0, 0, 1f, 0 };
        for (var index = 0; index < values.Length; index++)
            BinaryPrimitives.WriteSingleLittleEndian(target[(index * 4)..], values[index]);
    }
}
