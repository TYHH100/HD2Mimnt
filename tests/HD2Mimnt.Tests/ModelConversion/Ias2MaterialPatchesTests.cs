using System.Buffers.Binary;
using System.Text;
using HD2Mimnt.Infrastructure.ModelConversion;
using HD2Mimnt.Infrastructure.ModelConversion.Ias2;

namespace HD2Mimnt.Tests.ModelConversion;

/// <summary>
/// 上游 material_layers / patch_layout 的材质层规则移植校验：多套互斥选项能否合并、
/// 旧版 Basic+ 材质迁移的签名门、衣物姿态按文件自己的骨架取骨表。
/// </summary>
public sealed class Ias2MaterialPatchesTests
{
    private const ulong UnitType = IasResourceTypes.Unit;

    [Fact]
    public void Overlay_AcceptsMaterialSlotChange()
    {
        var before = Unit([0x11, 0x22]);
        var after = Unit([0x11, 0x33]);
        Assert.True(Ias2MaterialPatches.IsMaterialOverlay(Resource(before), Resource(after), new HashSet<ulong> { 0x33 }));
    }

    [Fact]
    public void Overlay_RejectsMaterialOutsideCurrentSlot()
    {
        var before = Unit([0x11, 0x22]);
        var after = Unit([0x11, 0x33]);
        Assert.False(Ias2MaterialPatches.IsMaterialOverlay(Resource(before), Resource(after), new HashSet<ulong> { 0x44 }));
        Assert.False(Ias2MaterialPatches.IsMaterialOverlay(Resource(before), Resource(after), new HashSet<ulong>()));
    }

    [Fact]
    public void Overlay_RejectsStructuralChange()
    {
        var before = Unit([0x11, 0x22]);
        var after = Unit([0x11, 0x33]);
        after[4] ^= 0xFF; // 材质槽表以外的字节：不是纯材质覆盖
        Assert.False(Ias2MaterialPatches.IsMaterialOverlay(Resource(before), Resource(after), new HashSet<ulong> { 0x33 }));
    }

    [Fact]
    public void Overlay_RejectsDifferentLength()
    {
        var before = Unit([0x11, 0x22]);
        var after = Unit([0x11, 0x33]).Concat(new byte[4]).ToArray();
        Assert.False(Ias2MaterialPatches.IsMaterialOverlay(Resource(before), Resource(after), new HashSet<ulong> { 0x33 }));
    }

    [Fact]
    public void Upgrade_OnlyMigratesSignedOldLayout()
    {
        // 长度或父材质不符时一律不动：迁移只看签名，不按"看起来像"猜。
        Assert.Null(Ias2MaterialPatches.UpgradeBasicPlus(new byte[256]));
        var retired = new byte[416];
        BinaryPrimitives.WriteUInt32LittleEndian(retired, 264);
        BinaryPrimitives.WriteUInt64LittleEndian(retired.AsSpan(24), Ias2MaterialPatches.BasicPlusParentId);
        Assert.Null(Ias2MaterialPatches.UpgradeBasicPlus(retired));
    }

    [Fact]
    public void PoseRules_ResolveThroughOwnUnitTable()
    {
        var pose = Pose(target: 2, driver: 1, reference: 0);
        var canonical = "3c2ddf7e6859899e";
        var model = "60494fbb3fa1610b";
        var rigs = new Dictionary<string, IReadOnlyList<Ias2RigRow>>(StringComparer.Ordinal)
        {
            [canonical] = Rows("hips", "r_thigh", "Skirt_R_002"),
            [model] = Rows("hips", "r_thigh", "SomethingElse")
        };
        var rules = Ias2PoseRules.Read(pose, rigs);
        Assert.True(rules.ContainsKey("Skirt_R_002"));
        Assert.Equal("r_thigh", rules["Skirt_R_002"].Inputs[0].Driver);
        Assert.Equal("hips", rules["Skirt_R_002"].Inputs[0].Reference);
    }

    [Fact]
    public void PoseRules_MissingOwnTableIsReported()
    {
        var pose = Pose(target: 2, driver: 1, reference: 0);
        var rigs = new Dictionary<string, IReadOnlyList<Ias2RigRow>>(StringComparer.Ordinal)
        {
            ["60494fbb3fa1610b"] = Rows("hips", "r_thigh", "SomethingElse")
        };
        var error = Assert.Throws<InvalidDataException>(() => Ias2PoseRules.Read(pose, rigs));
        Assert.Contains("3c2ddf7e6859899e", error.Message);
    }

    [Fact]
    public void PoseDrivesBones_IntersectsTargetsWithModelBones()
    {
        var pose = Pose(target: 2, driver: 1, reference: 0);
        var rigs = new Dictionary<string, IReadOnlyList<Ias2RigRow>>(StringComparer.Ordinal)
        {
            ["3c2ddf7e6859899e"] = Rows("hips", "r_thigh", "Skirt_R_002")
        };
        Assert.True(Ias2Binding.PoseDrivesBones(pose, rigs,
            new HashSet<string> { "hips", "r_thigh", "Skirt_R_002" }));
        Assert.False(Ias2Binding.PoseDrivesBones(pose, rigs, new HashSet<string> { "hips", "r_thigh" }));
    }

    private static IasResource Resource(byte[] toc)
        => new(toc, IasPayload.Empty, IasPayload.Empty);

    /// <summary>材质槽表在 112 偏移：120 起是 count、槽位号与材质 ID。</summary>
    private static byte[] Unit(ulong[] materials)
    {
        var blob = new byte[148];
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(112), 120);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(120), (uint)materials.Length);
        for (var index = 0; index < materials.Length; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(124 + 4 * index), (uint)index);
            BinaryPrimitives.WriteUInt64LittleEndian(blob.AsSpan(124 + 4 * materials.Length + 8 * index),
                materials[index]);
        }
        return blob;
    }

    private static IReadOnlyList<Ias2RigRow> Rows(params string[] names)
        => names.Select((name, index) => new Ias2RigRow(name, index, index == 0 ? 0u : 288u)).ToList();

    /// <summary>HD2POSE1 单规则：target/driver/reference 都是骨表下标。</summary>
    private static byte[] Pose(int target, int driver, int reference)
    {
        const int header = 120;
        const int ruleSize = 60;
        const int axes = 3;
        const int points = 2;
        var blob = new byte[header + ruleSize + axes * (16 + points * 16)];
        Encoding.ASCII.GetBytes("HD2POSE1").CopyTo(blob, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(12), header);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(16), (uint)blob.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(24), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(blob.AsSpan(32), 0x3C2DDF7E6859899E);
        var offset = header;
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(offset), (uint)driver);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(offset + 4), (uint)target);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(offset + 8), 0);
        BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(offset + 12), reference);
        BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(offset + 16), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(offset + 20), 0);
        BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(offset + 24), 1f);
        for (var index = 0; index < 8; index++)
            BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(offset + 28 + 4 * index), index == 0 ? 1f : 0f);
        offset += ruleSize;
        for (var axis = 0; axis < axes; axis++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(offset + 4), (uint)axis);
            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(offset + 8), points);
            offset += 16;
            for (var point = 0; point < points; point++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(offset), point);
                BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(offset + 4), point * 2f);
                offset += 16;
            }
        }
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(20), IasBinary.Crc32(blob.AsSpan(header)));
        return blob;
    }
}
