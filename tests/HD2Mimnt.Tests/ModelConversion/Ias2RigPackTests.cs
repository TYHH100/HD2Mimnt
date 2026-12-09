using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using HD2Mimnt.Infrastructure.ModelConversion;
using HD2Mimnt.Infrastructure.ModelConversion.Ias2;

namespace HD2Mimnt.Tests.ModelConversion;

public sealed class Ias2RigPackTests
{
    private const ulong UnitId = 0x1234;

    [Fact]
    public void RigPack_ReadsManifestRigbinAndIsolation()
    {
        var root = CreatePack("body");
        try
        {
            using var pack = Ias2RigPack.Open(root);
            Assert.Equal("0x00000000000000aa", "0x" + "aa".PadLeft(16, '0'));
            Assert.True(pack.Equipment.ContainsKey("body"));
            Assert.Equal(("00000000000000aa", "00000001"), pack.Equipment["body"]);
            Assert.True(pack.Rigs.ContainsKey("0000000000001234"));
            var rows = Assert.Single(pack.Rigs["0000000000001234"].Where(row => row.Name == "root"));
            Assert.Equal(0, rows.Slot);
            Assert.Equal(1057U, rows.Flags);
            Assert.Equal("part.rigbin", Assert.Single(pack.Members));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void RigPack_RejectsTamperedMember()
    {
        var root = CreatePack("body");
        try
        {
            var tampered = Rigbin([(UnitId, "root", 0, 1057)]).Concat(new byte[] { 0 }).ToArray();
            File.WriteAllBytes(Path.Combine(root, "part.rigbin"), tampered);
            var error = Assert.Throws<InvalidDataException>(() => Ias2RigPack.Open(root).Dispose());
            Assert.Contains("校验失败", error.Message);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Appearance_MapsStockUnitToPrivatePart()
    {
        var root = CreatePack("body");
        try
        {
            using var pack = Ias2RigPack.Open(root);
            var privateIds = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["00000000000000bb"] = "1111111111111111"
            };
            var result = Ias2Appearance.Read(pack, privateIds, pack.Equipment);
            var route = Assert.Single(result.Routes);
            Assert.Equal("00000000000000bb", route.Key);
            Assert.Equal(("1111111111111111", "body"), route.Value);
            Assert.Empty(result.Domains["body"]);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Appearance_RejectsUnknownPrivatePart()
    {
        var root = CreatePack("body");
        try
        {
            using var pack = Ias2RigPack.Open(root);
            var error = Assert.Throws<InvalidDataException>(() =>
                Ias2Appearance.Read(pack, new Dictionary<string, string>(), pack.Equipment));
            Assert.Contains("找不到对应部件", error.Message);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void RigRetarget_IdentityBonesProduceRootAnchor()
    {
        var root = CreatePack("body");
        try
        {
            using var pack = Ias2RigPack.Open(root);
            var privateIds = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [$"{UnitId:x16}"] = "2222222222222222"
            };
            var unit = SyntheticUnit("root");
            var compilation = Ias2RigRetarget.Compile(pack, privateIds,
                new HashSet<string>(StringComparer.Ordinal) { "2222222222222222" }, _ => unit);
            var profile = Assert.Single(compilation.Profiles);
            Assert.Equal("2222222222222222", profile.Key);
            var row = Assert.Single(profile.Value);
            Assert.Equal(1, row.Node);
            Assert.Equal("root", row.Name);
            Assert.Equal(0, row.Operation);
            Assert.Equal(new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 }, row.Basis);
            Assert.Empty(compilation.Operations);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void RigRetarget_SkipsInactiveParts()
    {
        var root = CreatePack("body");
        try
        {
            using var pack = Ias2RigPack.Open(root);
            var privateIds = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [$"{UnitId:x16}"] = "2222222222222222"
            };
            var compilation = Ias2RigRetarget.Compile(pack, privateIds,
                new HashSet<string>(StringComparer.Ordinal), _ => SyntheticUnit("root"));
            Assert.Empty(compilation.Profiles);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void RigPack_FallsBackToImplicitManifestForNativeMods()
    {
        var root = CreatePack("body");
        try
        {
            // 原生 HD2IndependentRig 模组没有 mod_group.json，只有 rigbin + 隔离文件。
            File.Delete(Path.Combine(root, "mod_group.json"));
            using var pack = Ias2RigPack.Open(root);
            Assert.Equal(("00000000000000aa", "00000001"), pack.Equipment["body"]);
            Assert.True(pack.Rigs.ContainsKey("0000000000001234"));
            Assert.Equal("part.rigbin", Assert.Single(pack.Members));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void RigPack_RejectsDirectoryWithoutRigData()
    {
        var root = Path.Combine(Path.GetTempPath(), "ias2-empty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "readme.txt"), "nothing here");
            var error = Assert.Throws<InvalidDataException>(() => Ias2RigPack.Open(root).Dispose());
            Assert.Contains("无法当作骨骼包读取", error.Message);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static string CreatePack(string domain)
    {
        var root = Path.Combine(Path.GetTempPath(), "ias2-rig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var rig = Rigbin([(UnitId, "root", 0, 1057)]);
        File.WriteAllBytes(Path.Combine(root, "part.rigbin"), rig);
        File.WriteAllText(Path.Combine(root, "body.isolation.ini"), $"""
            domain={domain}
            archive=0x00000000000000aa
            equipment=0x00000001
            unit=0x00000000000000bb,0x00000000000000bb
            """, new UTF8Encoding(false));
        var files = new[]
        {
            ("part.rigbin", rig),
            ("body.isolation.ini", File.ReadAllBytes(Path.Combine(root, "body.isolation.ini")))
        };
        var manifest = new StringBuilder();
        manifest.Append("""{"id":"pack-id","name":"骨骼包","members":[{"archive":"0x00000000000000aa","files":[""");
        manifest.Append(string.Join(',', files.Select(file =>
            $$"""{"path":"{{file.Item1}}","sha256":"{{IasHash.Sha256Hex(file.Item2)}}"}""")));
        manifest.Append("]}]}");
        File.WriteAllText(Path.Combine(root, "mod_group.json"), manifest.ToString(), new UTF8Encoding(false));
        return root;
    }

    /// <summary>HD2IRG1：一个源骨 + 一个只含指定目标骨的 profile，指针尾随 16 字节 needle。</summary>
    private static byte[] Rigbin(IReadOnlyList<(ulong Unit, string Name, int Slot, uint Flags)> targets)
    {
        using var stream = new MemoryStream();
        var header = new byte[32];
        Encoding.ASCII.GetBytes("HD2IRG1\0").CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28), 0);
        stream.Write(header);

        var source = new byte[120];
        WriteName(source, "root");
        BinaryPrimitives.WriteInt32LittleEndian(source.AsSpan(64), -1);
        BinaryPrimitives.WriteUInt32LittleEndian(source.AsSpan(68), 0);
        WriteIdentity(source.AsSpan(72));
        stream.Write(source);

        var profile = new byte[28];
        BinaryPrimitives.WriteUInt64LittleEndian(profile, targets[0].Unit);
        BinaryPrimitives.WriteUInt32LittleEndian(profile.AsSpan(8), (uint)targets.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(profile.AsSpan(12), 16);
        BinaryPrimitives.WriteInt32LittleEndian(profile.AsSpan(16), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(profile.AsSpan(20), (uint)targets.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(profile.AsSpan(24), 0);
        stream.Write(profile);
        foreach (var (_, name, slot, flags) in targets)
        {
            var node = new byte[132];
            WriteName(node, name);
            BinaryPrimitives.WriteInt32LittleEndian(node.AsSpan(64), -1);
            BinaryPrimitives.WriteInt32LittleEndian(node.AsSpan(68), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(node.AsSpan(72), (uint)slot);
            BinaryPrimitives.WriteUInt32LittleEndian(node.AsSpan(76), flags);
            BinaryPrimitives.WriteSingleLittleEndian(node.AsSpan(80), 1f);
            WriteIdentity(node.AsSpan(84));
            stream.Write(node);
        }
        stream.Write(new byte[16]);

        var bytes = stream.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), IasBinary.Crc32(bytes.AsSpan(32)));
        return bytes;
    }

    private static void WriteName(byte[] target, string name)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        bytes.CopyTo(target, 0);
    }

    private static void WriteIdentity(Span<byte> target)
    {
        var values = new[] { 1f, 0, 0, 0, 0, 1f, 0, 0, 0, 0, 1f, 0 };
        for (var index = 0; index < values.Length; index++)
            BinaryPrimitives.WriteSingleLittleEndian(target[(index * 4)..], values[index]);
    }

    private static byte[] SyntheticUnit(string bone)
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
        BinaryPrimitives.WriteUInt32LittleEndian(unit.AsSpan(start + 132), IasHash.Murmur32(bone));
        return unit;
    }
}
