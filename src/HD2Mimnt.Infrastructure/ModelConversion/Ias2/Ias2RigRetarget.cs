using HD2Mimnt.Infrastructure.ModelConversion;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>配对路线的重定向编译结果：私有 Unit → 驱动配置行，以及共享操作表。</summary>
public sealed record Ias2RigCompilation(
    IReadOnlyDictionary<string, IReadOnlyList<Ias2ProfileRow>> Profiles,
    IReadOnlyList<Ias2Operation> Operations);

/// <summary>
/// 上游 converter/ias_retarget.compile_rigs 的移植：用 rigbin 里的源骨架/目标骨表
/// 把原版骨姿换算到作者模型上，产出 <c>profiles</c> 与共享 <c>operations</c>。
/// 只有带物理或姿态配置的部件才会生成 profile（其余部件骨架本身已经对齐）。
/// </summary>
public static class Ias2RigRetarget
{
    private const uint FullTarget = 1057;

    public static Ias2RigCompilation Compile(Ias2RigPack pack, IReadOnlyDictionary<string, string> privateIds,
        IReadOnlySet<string> active, Func<string, byte[]> donor, CancellationToken token = default)
    {
        var profiles = new Dictionary<string, IReadOnlyList<Ias2ProfileRow>>(StringComparer.Ordinal);
        var operations = new List<Ias2Operation>();
        var operationIds = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var member in pack.Members)
        {
            token.ThrowIfCancellationRequested();
            var rig = IasCompanionReader.ReadRig(pack.Read(member));
            var sourceWorld = Worlds(rig.SourceBones);
            foreach (var profile in rig.Profiles)
            {
                if (!privateIds.TryGetValue(profile.UnitId, out var key) || !active.Contains(key)) continue;
                if (profiles.ContainsKey(key))
                    throw new InvalidDataException("同一部件有两份完整骨架：" + profile.UnitId);
                profiles[key] = Chain(profile, rig.SourceBones, sourceWorld, donor(key), operations, operationIds);
            }
        }
        return new Ias2RigCompilation(profiles, operations);
    }

    private static List<Ias2ProfileRow> Chain(IasRigProfile profile, IReadOnlyList<IasSourceBone> sources,
        IReadOnlyList<double[]> sourceWorld, byte[] unit,
        List<Ias2Operation> operations, Dictionary<string, int> operationIds)
    {
        var skeleton = Ias2Retarget.Skeleton(unit);
        var targets = profile.TargetBones;
        var targetWorld = new double[targets.Count][];
        var basis = new double[targets.Count][];
        var rows = new List<Ias2ProfileRow>();
        for (var index = 0; index < targets.Count; index++)
        {
            var node = targets[index];
            var local = Matrix(node.RestLocal);
            targetWorld[index] = Multiply(node.Parent >= 0 ? targetWorld[node.Parent] : Identity(), local);
            basis[index] = Ias2Retarget.Solve(sourceWorld[node.SourceIndex], targetWorld[index]);
            if (node.Flags != FullTarget) continue;
            if (node.SourceIndex < 0 || node.SourceIndex >= sources.Count)
                throw new InvalidDataException($"rigbin 目标骨缺少源骨：{profile.UnitId} / {node.Name}");
            if (node.Name != sources[node.SourceIndex].Name)
                throw new InvalidDataException($"rigbin 目标骨与源骨名称不一致：{profile.UnitId} / {node.Name}");
            if (node.PaletteSlot < 0 || node.PaletteSlot >= skeleton.Hashes.Length)
                throw new InvalidDataException($"模型和 IAS 骨架不匹配：{profile.UnitId} / {node.Name} / 槽位 {node.PaletteSlot}");
            if (skeleton.Hashes[node.PaletteSlot] != IasHash.Murmur32(node.Name))
                throw new InvalidDataException($"模型和 IAS 骨架不匹配：{profile.UnitId} / {node.Name} / 槽位 {node.PaletteSlot}");
            if (!Close(Ias2Retarget.Transpose(skeleton.Worlds[node.PaletteSlot]), targetWorld[index]))
                throw new InvalidDataException($"模型骨架与 rigbin 的静止姿态不一致：{profile.UnitId} / {node.Name}");
            if (node.Name is "boss" or "root")
            {
                rows.Add(new Ias2ProfileRow(node.PaletteSlot + 1, node.Name, 0,
                    Ias2Retarget.FlattenTransposed3x4(basis[index])));
                continue;
            }
            if (node.Parent < 0 || node.Parent >= targets.Count || targets[node.Parent].Flags != FullTarget)
                throw new InvalidDataException($"rigbin 目标骨的父骨不是完整目标骨：{profile.UnitId} / {node.Name}");
            if (skeleton.Parents[node.PaletteSlot] != targets[node.Parent].PaletteSlot)
                throw new InvalidDataException($"模型骨架的父子关系与 rigbin 不一致：{profile.UnitId} / {node.Name}");
            var parent = targets[node.Parent];
            var operation = new Ias2Operation(parent.Name,
                Ias2Retarget.Quaternion(Ias2Retarget.Transpose3(basis[node.Parent])),
                Ias2Retarget.Quaternion(Ias2Retarget.TopLeft3(basis[index])));
            var signature = node.Name + "|" + string.Join(",", operation.ParentRotation.Concat(operation.JointRotation)
                .Select(value => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)));
            if (!operationIds.TryGetValue(signature, out var operationId))
            {
                operations.Add(operation);
                operationId = operations.Count;
                operationIds[signature] = operationId;
            }
            rows.Add(new Ias2ProfileRow(node.PaletteSlot + 1, node.Name, operationId));
        }
        if (rows.Count == 0)
            throw new InvalidDataException("rigbin 里没有可用的完整目标骨：" + profile.UnitId);
        return rows;
    }

    /// <summary>源骨静止姿态的骨骼空间世界矩阵：world = parent_world · local。</summary>
    private static List<double[]> Worlds(IReadOnlyList<IasSourceBone> bones)
    {
        var worlds = new List<double[]>(bones.Count);
        foreach (var bone in bones)
            worlds.Add(Multiply(bone.Parent >= 0 ? worlds[bone.Parent] : Identity(), Matrix(bone.RestLocal)));
        return worlds;
    }

    private static double[] Identity() => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

    /// <summary>rig 行的 12 个浮点是 3×4 的行主序，第四行补 (0,0,0,1)。</summary>
    private static double[] Matrix(IReadOnlyList<double> values)
    {
        var result = Identity();
        for (var row = 0; row < 3; row++)
        for (var column = 0; column < 4; column++)
            result[row * 4 + column] = values[row * 4 + column];
        return result;
    }

    private static double[] Multiply(double[] left, double[] right)
    {
        var result = new double[16];
        for (var row = 0; row < 4; row++)
        for (var column = 0; column < 4; column++)
        {
            var sum = 0.0;
            for (var index = 0; index < 4; index++) sum += left[row * 4 + index] * right[index * 4 + column];
            result[row * 4 + column] = sum;
        }
        return result;
    }

    private static bool Close(double[] left, double[] right)
    {
        for (var index = 0; index < left.Length; index++)
        {
            var difference = Math.Abs(left[index] - right[index]);
            if (difference > 2e-5 && difference > 2e-5 * Math.Abs(left[index])) return false;
        }
        return true;
    }
}
