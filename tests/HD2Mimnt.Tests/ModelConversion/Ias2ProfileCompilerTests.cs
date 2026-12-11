using System.Buffers.Binary;
using System.Text;
using HD2Mimnt.Core.ModelConversion;
using HD2Mimnt.Infrastructure.ModelConversion;
using HD2Mimnt.Infrastructure.ModelConversion.Ias2;

namespace HD2Mimnt.Tests.ModelConversion;

/// <summary>物理/姿态配置编译：HD2PHY1 + HD2POSE1 → IAS v1 运行期 Lua 模块。</summary>
public sealed class Ias2ProfileCompilerTests
{
    [Fact]
    public void Compile_PhysicsChainProducesRuntimeModule()
    {
        var unit = SyntheticUnit("root", "a", "b", "c");
        var rows = Rows("root", "a", "b", "c");
        var physics = Physics("a", "b");

        var profile = Ias2ProfileCompiler.Compile("0000000000001234", unit, rows, physics, null, null);

        Assert.NotNull(profile);
        Assert.Equal("mods/lc/ias_patch_physics/profiles/v1/0000000000001234", profile!.Path);
        Assert.StartsWith("return ", profile.Source);
        Assert.Contains("[\"sources\"]={2}", profile.Source);
        Assert.Contains("[\"count\"]=4", profile.Source);
        Assert.DoesNotContain("root_swing", profile.Source);
        Assert.Contains("[\"version\"]=1", profile.Source);

        var chains = Items(Member(profile.Definition, "chains"));
        Assert.Single(chains);
        var joints = Items(Member(chains[0], "j"));
        Assert.Equal(2, joints.Count);
        // 一行是 [节点, 刚度, 阻尼, cos, sin, 半径, 接触表]。
        var first = Items(joints[0]);
        Assert.Equal(2, Number(Items(first[0])[0]));
        Assert.Equal(0.1, Value(first[5]), 6);
        Assert.Empty(Items(first[6]));

        // 序列化副本里 guards 会剔除被 localBones 覆盖的条目，只剩驱动骨。
        Assert.Contains("[\"guards\"]={{2,\"a\"}}", profile.Source);
        Assert.Equal(2, Items(Member(profile.Definition, "guards")).Count);
    }

    [Fact]
    public void Compile_PoseRuleProducesRuleTable()
    {
        var unit = SyntheticUnit("root", "a", "b", "c");
        var rows = Rows("root", "a", "b", "c");
        var physics = Physics("a", "b");
        var rules = Ias2PoseRules.Read(Pose(rows), rows);

        var profile = Ias2ProfileCompiler.Compile("0000000000001234", unit, rows, physics, rules, null);

        Assert.NotNull(profile);
        var applied = Items(Member(profile!.Definition, "rules"));
        Assert.Single(applied);
        var rule = applied[0];
        Assert.Equal(0, Number(Member(rule, "mode")));
        Assert.Equal(1.0, Value(Member(rule, "influence")), 6);
        var axes = Items(Member(rule, "axes"));
        Assert.Equal(3, axes.Count);
        Assert.Equal(2, Items(Items(axes[0])[3]).Count);
        Assert.Equal(1, Number(Items(axes[0])[2]));
        var input = Items(Items(Member(rule, "inputs"))[0]);
        Assert.Equal(2, Number(input[0]));
        Assert.Equal(1, Number(input[1]));
        Assert.Equal(4, Items(input[2]).Count);
        // 姿态目标与物理骨分开登记。
        Assert.Equal(2, Items(Member(profile.Definition, "localBones")).Count);
        Assert.Null(TryMember(profile.Definition, "poseVersion"));
    }

    [Fact]
    public void MinimumRuntime_FollowsFeatureUsage()
    {
        Assert.Null(Ias2ProfileCompiler.MinimumRuntime([]));

        var basic = Ias2ProfileCompiler.Compile("0000000000001234", SyntheticUnit("root", "a", "b", "c"),
            Rows("root", "a", "b", "c"), Physics("a", "b"), null, null)!;
        Assert.Equal("RC3.7.12", Ias2ProfileCompiler.MinimumRuntime([basic]));

        var recovery = Fabricate(IasValue.Obj(
            ("chains", IasValue.Of([IasValue.Obj(("j", IasValue.Of([])))])),
            ("cols", IasValue.Of([])),
            ("tailRecovery", IasValue.Of([IasValue.Of(1L)]))));
        Assert.Equal("RC3.7.14", Ias2ProfileCompiler.MinimumRuntime([recovery]));

        var garment = Fabricate(IasValue.Obj(
            ("chains", IasValue.Of([])),
            ("cols", IasValue.Of([])),
            ("poseVersion", IasValue.Of(2L)),
            ("rules", IasValue.Of([IasValue.Obj(("axes", IasValue.Of([
                IasValue.Of([IasValue.Of(1.0), IasValue.Of(1.0), IasValue.Of(1L), IasValue.Of([]), IasValue.Of(3L)])])))]))));
        Assert.Equal("RC3.7.19", Ias2ProfileCompiler.MinimumRuntime([garment]));
    }

    [Fact]
    public void Cover_BuildsMipChainForPanelTexture()
    {
        byte[] png;
        using (var bitmap = new System.Drawing.Bitmap(64, 32))
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
        using (var output = new MemoryStream())
        {
            graphics.Clear(System.Drawing.Color.Red);
            bitmap.Save(output, System.Drawing.Imaging.ImageFormat.Png);
            png = output.ToArray();
        }

        var cover = Ias2Cover.Build("icon.png", png);

        Assert.Same(png, cover.Preview);
        Assert.Equal(340, cover.TextureToc.Length);
        // 384 → 192 → 96 → 48 → 24 → 12 → 6 → 3 → 1 的 RGBA 全链。
        Assert.Equal((384 * 384 + 192 * 192 + 96 * 96 + 48 * 48 + 24 * 24 + 12 * 12 + 6 * 6 + 9 + 1) * 4,
            cover.TextureStream.Length);
        // 等比缩放居中：左上角是背景色 (23,30,37,255)。
        Assert.Equal(new byte[] { 23, 30, 37, 255 }, cover.TextureStream[..4]);
        // 中心像素被原图覆盖成红色。
        var center = (192 * 384 + 192) * 4;
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, cover.TextureStream[center..(center + 4)]);
    }

    private static Ias2CompiledProfile Fabricate(IasValue definition)
        => new("0000000000001234", "p", "s", definition);

    private static IasValue Member(IasValue value, string key)
        => ((IasValue.Object)value).Entries.First(pair => pair.Key == key).Value;

    private static IasValue? TryMember(IasValue value, string key)
        => ((IasValue.Object)value).Entries.FirstOrDefault(pair => pair.Key == key).Value;

    private static IReadOnlyList<IasValue> Items(IasValue value) => ((IasValue.Array)value).Items;

    private static long Number(IasValue value) => ((IasValue.Integer)value).Value;

    private static double Value(IasValue value) => ((IasValue.Float)value).Value;

    private static string Text(IasValue value) => ((IasValue.Text)value).Value;

    private static IReadOnlyList<Ias2RigRow> Rows(params string[] names)
        => names.Select((name, index) => new Ias2RigRow(name, index, index == 0 ? 0u : 288u)).ToList();

    /// <summary>四节点 Unit：局部矩阵是 3×3 + 位置 + 缩放，世界矩阵是列主序 4×4。</summary>
    private static byte[] SyntheticUnit(params string[] names)
    {
        const int transform = 68;
        const int start = transform + 16;
        var count = names.Length;
        var unit = new byte[start + 136 * count];
        BinaryPrimitives.WriteUInt32LittleEndian(unit.AsSpan(52), transform);
        BinaryPrimitives.WriteUInt32LittleEndian(unit.AsSpan(transform), (uint)count);
        for (var index = 0; index < count; index++)
        {
            var local = start + 64 * index;
            double[] rotation = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 1, 1, 0];
            for (var value = 0; value < rotation.Length; value++)
                BinaryPrimitives.WriteSingleLittleEndian(unit.AsSpan(local + value * 4), (float)rotation[value]);
            var world = start + 64 * count + 64 * index;
            double[] matrix = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
            for (var value = 0; value < matrix.Length; value++)
                BinaryPrimitives.WriteSingleLittleEndian(unit.AsSpan(world + value * 4), (float)matrix[value]);
            // 父节点：0 号自指，其余串成 root → a → b → c。
            BinaryPrimitives.WriteUInt16LittleEndian(unit.AsSpan(start + 128 * count + 4 * index + 2),
                (ushort)(index == 0 ? 0 : index - 1));
            BinaryPrimitives.WriteUInt32LittleEndian(
                unit.AsSpan(start + 132 * count + 4 * index), IasHash.Murmur32(names[index]));
        }
        return unit;
    }

    /// <summary>HD2PHY1：一条两节点骨链，无碰撞体、无扩展能力。</summary>
    private static Ias2Physics Physics(string driver, string simulated)
    {
        const int headerSize = 80;
        const int chainSize = 120;
        const int jointSize = 164;
        var blob = new byte[headerSize + chainSize + 2 * jointSize];
        Encoding.ASCII.GetBytes("HD2PHY1\0").CopyTo(blob, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(12), headerSize);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(16), (uint)blob.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(blob.AsSpan(24), 0x0000000000005678);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(40), 4);   // palette_slots
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(44), 4);   // bone_count
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(48), 1);   // chain_count
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(52), 2);   // joint_count
        BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(68), 1f / 60);

        var chain = headerSize;
        Encoding.UTF8.GetBytes("cloth").CopyTo(blob, chain);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(chain + 64), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(chain + 68), 2);
        BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(chain + 72), 0.5f);
        BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(chain + 76), 0.5f);
        BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(chain + 84), -1f);   // gravity y
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(chain + 104), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(chain + 108), 1);

        WriteJoint(blob, headerSize + chainSize, driver, 1);
        WriteJoint(blob, headerSize + chainSize + jointSize, simulated, 2);

        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(20), IasBinary.Crc32(blob.AsSpan(headerSize)));
        return Ias2Physics.Parse(blob);
    }

    private static void WriteJoint(byte[] blob, int offset, string bone, int slot)
    {
        Encoding.UTF8.GetBytes(bone).CopyTo(blob, offset);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(offset + 72), (uint)slot);
        BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(offset + 76), 0.1f);
        BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(offset + 104), 1f);
        BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(offset + 108), 1f);
        BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(offset + 136), 1f);  // direction y
        BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(offset + 156), 1f);  // quaternion w
    }

    /// <summary>HD2POSE1：单输入规则，目标 c、驱动 a、参考 root，X 轴两点曲线。</summary>
    private static byte[] Pose(IReadOnlyList<Ias2RigRow> rows)
    {
        const int headerSize = 120;
        const int ruleSize = 60;
        const int axisSize = 16;
        var blob = new byte[headerSize + ruleSize + 3 * axisSize + 2 * 16];
        Encoding.ASCII.GetBytes("HD2POSE1").CopyTo(blob, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(12), headerSize);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(16), (uint)blob.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(24), 1);

        var rule = headerSize;
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(rule), (uint)rows[1].Slot);      // driver = a
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(rule + 4), (uint)rows[3].Slot);  // target = c
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(rule + 8), 0);
        BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(rule + 12), rows[0].Slot);         // reference = root
        BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(rule + 16), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(rule + 20), 0);                   // mode
        BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(rule + 24), 1f);                  // influence
        BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(rule + 40), 1f);                  // q1.w

        var axis = rule + ruleSize;
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(axis + 8), 2);                    // 两个角点
        BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(axis + axisSize), 0f);
        BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(axis + axisSize + 16), 90f);

        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(20), IasBinary.Crc32(blob.AsSpan(headerSize)));
        return blob;
    }
}
