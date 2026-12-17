using System.Buffers.Binary;
using System.Text;
using HD2Mimnt.Core.ModelPreview;

namespace HD2Mimnt.Tests.ModelPreview;

internal static class ArmorIndexFixture
{
    public static byte[] Build(params (ulong Archive, int Type, ulong[] Units)[] sets)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write((uint)sets.Length);
        foreach (var set in sets)
        {
            var bodyCount = set.Units.Length == 0 ? 0 : 1;
            var bodyArrayOffset = bodyCount > 0 ? 64L : -1L;
            var piecesOffset = bodyCount > 0 ? 64L + 24L : -1L;
            var payloadSize = 64 + (bodyCount > 0 ? 24 + set.Units.Length * 112 : 0);

            writer.Write(Encoding.ASCII.GetBytes("LDLD"));
            writer.Write(ArmorSetIndexParser.SupportedVersion);
            writer.Write(ArmorSetIndexParser.KitTypeId);
            writer.Write((uint)payloadSize);
            writer.Write((byte)1);
            writer.Write(new byte[7]);

            writer.Write(0x11u); // Id
            writer.Write(0u); // DlcId
            writer.Write(0u); // SetId
            writer.Write(0x22u); // NameUpper
            writer.Write(0x33u); // NameCased
            writer.Write(0x44u); // Description
            writer.Write(0u); // Rarity
            writer.Write(0u); // Passive
            writer.Write(set.Archive);
            writer.Write((uint)set.Type);
            writer.Write(0u); // Unk
            writer.Write(bodyArrayOffset);
            writer.Write((ulong)bodyCount);
            if (bodyCount > 0)
            {
                writer.Write(0u); // body type
                writer.Write(0u); // padding
                writer.Write(piecesOffset);
                writer.Write((ulong)set.Units.Length);
                foreach (var unit in set.Units)
                {
                    var piece = new byte[112];
                    BinaryPrimitives.WriteUInt64LittleEndian(piece, unit);
                    writer.Write(piece);
                }
            }
        }
        return stream.ToArray();
    }

    public static ModelPreviewMesh Mesh(ulong unitId, string name = "mesh") => new()
    {
        PatchFile = name,
        UnitId = unitId,
        StreamIndex = 0,
        Positions = [0f, 0f, 0f],
        TriangleIndices = [0, 0, 0]
    };
}

public sealed class ArmorSetIndexTests
{
    private const ulong ArmorArchive = 0x1d6dc4216e7ce52d;
    private const ulong HelmetArchive = 0xa856edff49cfdd95;

    [Fact]
    public void Parse_ReadsKitsAndBuildsUnitLookup()
    {
        var data = ArmorIndexFixture.Build(
            (ArmorArchive, 0, [0x1111UL, 0x2222UL]),
            (HelmetArchive, 1, [0x2222UL, 0x3333UL]),
            (0x9999UL, 2, []));

        var index = ArmorSetIndexParser.Parse(data);

        Assert.Equal(3, index.Sets.Count);
        Assert.Equal(3, index.UnitCount);
        Assert.Equal(ArmorArchive, index.Sets[0].ArchiveHash);
        Assert.Equal(ArmorKitType.Armor, index.Sets[0].Type);
        Assert.Equal(0x22u, index.Sets[0].NameUpperHash);
        Assert.Equal(0x33u, index.Sets[0].NameCasedHash);
        Assert.Equal(0x44u, index.Sets[0].DescriptionHash);
        Assert.Equal([0x1111UL, 0x2222UL], index.Sets[0].UnitIds);
        Assert.Equal(ArmorKitType.Helmet, index.Sets[1].Type);
        Assert.Equal(ArmorKitType.Cape, index.Sets[2].Type);
        Assert.Empty(index.Sets[2].UnitIds);

        Assert.True(index.TryGetArchives(0x2222UL, out var shared));
        Assert.Equal([ArmorArchive, HelmetArchive], shared.Order());
        Assert.True(index.TryGetArchives(0x1111UL, out var armorOnly));
        Assert.Equal([ArmorArchive], armorOnly);
        Assert.False(index.TryGetArchives(0x4444UL, out var missing));
        Assert.Empty(missing);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("count-zero")]
    [InlineData("bad-magic")]
    [InlineData("bad-version")]
    [InlineData("bad-type")]
    [InlineData("truncated-payload")]
    [InlineData("truncated-file")]
    [InlineData("body-offset-outside")]
    [InlineData("piece-count-overflow")]
    public void Parse_RejectsMalformedInput(string caseName)
    {
        var valid = ArmorIndexFixture.Build((ArmorArchive, 0, [0x1111UL]));
        byte[] data = caseName switch
        {
            "empty" => [],
            "count-zero" => [0, 0, 0, 0],
            "bad-magic" => Corrupt(valid, 4, (byte)'X'),
            "bad-version" => CorruptU32(valid, 8, 2),
            "bad-type" => CorruptU32(valid, 12, 0x12345678),
            "truncated-payload" => CorruptU32(valid, 16, 0x7FFFFFFF),
            "truncated-file" => valid[..^8],
            "body-offset-outside" => CorruptI64(valid, 4 + 24 + 48, 0x10000),
            "piece-count-overflow" => CorruptU64(valid, 4 + 24 + 64 + 16, 10_000_000),
            _ => throw new InvalidOperationException(caseName)
        };

        Assert.False(ArmorSetIndexParser.TryParse(data, out var index, out var error));
        Assert.Null(index);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Throws<InvalidDataException>(() => ArmorSetIndexParser.Parse(data));
    }

    [Fact]
    public void Resolver_AppliesMembershipAndMergesOptionsByArchiveName()
    {
        var index = ArmorSetIndexParser.Parse(ArmorIndexFixture.Build(
            (ArmorArchive, 0, [0x1111UL, 0x2222UL]),
            (HelmetArchive, 1, [0x2222UL]),
            (0xdeadbeefUL, 2, [0x4444UL])));
        var result = new ModelPreviewResult();
        result.Meshes.Add(ArmorIndexFixture.Mesh(0x1111UL));
        result.Meshes.Add(ArmorIndexFixture.Mesh(0x2222UL));
        result.Meshes.Add(ArmorIndexFixture.Mesh(0x4444UL));
        result.Meshes.Add(ArmorIndexFixture.Mesh(0x9999UL));
        var names = new Dictionary<ulong, string>
        {
            [ArmorArchive] = "A-9 Helljumper",
            [HelmetArchive] = "A-9 Helljumper"
        };

        ModelPreviewArmorResolver.Apply(result, index, names);

        Assert.Equal(["1d6dc4216e7ce52d"], result.Meshes[0].ArmorIds);
        Assert.Equal(["1d6dc4216e7ce52d", "a856edff49cfdd95"], result.Meshes[1].ArmorIds);
        Assert.Equal(["00000000deadbeef"], result.Meshes[2].ArmorIds);
        Assert.Empty(result.Meshes[3].ArmorIds);

        Assert.Equal(3, result.Armors.Count);
        var all = result.Armors[0];
        Assert.True(all.IsAll);
        Assert.Equal(ModelPreviewArmorSelection.AllId, all.Id);
        Assert.Equal(ModelPreviewArmorResolver.DefaultAllName, all.Name);
        Assert.Equal(4, all.MeshCount);

        var merged = result.Armors.Single(option => option.Name == "A-9 Helljumper");
        Assert.False(merged.IsAll);
        Assert.Equal(["1d6dc4216e7ce52d", "a856edff49cfdd95"], merged.Ids);
        Assert.Equal("1d6dc4216e7ce52d", merged.Id);
        Assert.Equal(2, merged.MeshCount);

        var fallback = result.Armors.Single(option => option.Name == "Armor 00000000deadbeef");
        Assert.Equal(["00000000deadbeef"], fallback.Ids);
        Assert.Equal(1, fallback.MeshCount);
    }

    [Fact]
    public void Selection_FilterKeepsSelectedArmorAndSharedMeshes()
    {
        var armorMesh = ArmorIndexFixture.Mesh(0x1111UL, "armor");
        armorMesh.ArmorIds = ["1d6dc4216e7ce52d"];
        var helmetMesh = ArmorIndexFixture.Mesh(0x2222UL, "helmet");
        helmetMesh.ArmorIds = ["1d6dc4216e7ce52d", "a856edff49cfdd95"];
        var sharedMesh = ArmorIndexFixture.Mesh(0x3333UL, "shared");
        var otherMesh = ArmorIndexFixture.Mesh(0x4444UL, "other");
        otherMesh.ArmorIds = ["00000000deadbeef"];
        IReadOnlyList<ModelPreviewMesh> meshes = [armorMesh, helmetMesh, sharedMesh, otherMesh];

        Assert.Same(meshes, ModelPreviewArmorSelection.Filter(meshes, null));
        Assert.Same(meshes, ModelPreviewArmorSelection.Filter(meshes, []));
        Assert.Same(meshes, ModelPreviewArmorSelection.Filter(meshes, [ModelPreviewArmorSelection.AllId]));

        var merged = ModelPreviewArmorSelection.Filter(meshes, ["1d6dc4216e7ce52d", "a856edff49cfdd95"]);
        Assert.Equal([armorMesh, helmetMesh, sharedMesh], merged);

        var helmetOnly = ModelPreviewArmorSelection.Filter(meshes, ["a856edff49cfdd95"]);
        Assert.Equal([helmetMesh, sharedMesh], helmetOnly);

        var otherOnly = ModelPreviewArmorSelection.Filter(meshes, ["00000000deadbeef"]);
        Assert.Equal([sharedMesh, otherMesh], otherOnly);
    }

    private static byte[] Corrupt(byte[] source, int offset, byte value)
    {
        var copy = (byte[])source.Clone();
        copy[offset] = value;
        return copy;
    }

    private static byte[] CorruptU32(byte[] source, int offset, uint value)
    {
        var copy = (byte[])source.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(offset), value);
        return copy;
    }

    private static byte[] CorruptI64(byte[] source, int offset, long value)
    {
        var copy = (byte[])source.Clone();
        BinaryPrimitives.WriteInt64LittleEndian(copy.AsSpan(offset), value);
        return copy;
    }

    private static byte[] CorruptU64(byte[] source, int offset, ulong value)
    {
        var copy = (byte[])source.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(copy.AsSpan(offset), value);
        return copy;
    }
}
