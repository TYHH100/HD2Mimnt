using System.Buffers.Binary;
using HD2Mimnt.Core.ModelConversion;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>物理/姿态配置编译结果：Lua 模块路径 → 模块源码，以及用于推导最低运行时的摘要。</summary>
public sealed record Ias2CompiledProfile(string Unit, string Path, string Source, IasValue Definition);

/// <summary>
/// 上游 model_profile.compile_profile + export_profiles.compile_models 的移植：
/// 把作者的物理链、碰撞体与衣物姿态规则换算成模型自带的 IAS v1 运行期配置。
/// </summary>
public static class Ias2ProfileCompiler
{
    public const string Prefix = "mods/lc/ias_patch_physics/profiles/v1/";

    private const int ModeAnimatedSegment = 0;
    private const int ModeParentRest = 1;
    private const int ModeExplicitLocal = 2;
    private const int ModeExplicitFrame = 3;

    private const int LimitNone = 0;
    private const int LimitCone = 1;
    private const int LimitHinge = 2;
    private const int LimitSpherical = 3;

    /// <summary>按上游顺序编译一个部件的配置；返回 null 表示没有可驱动的骨链或规则。</summary>
    public static Ias2CompiledProfile? Compile(string unitKey, byte[] unit, IReadOnlyList<Ias2RigRow> rows,
        Ias2Physics? physics, IReadOnlyDictionary<string, Ias2PoseRule>? rules,
        IReadOnlyList<Ias2RigRow>? sourceRows)
    {
        var definition = Build(unitKey, unit, rows, physics, rules, sourceRows);
        if (definition is null) return null;
        var revision = definition.Member("revision") ?? IasValue.Of(1L);
        var packed = Pack(definition);
        var source = "return " + IasLua.Literal(IasValue.Obj(
            ("version", revision), ("unit", IasValue.Of(unitKey)), ("definition", packed))) + "\n";
        return new Ias2CompiledProfile(unitKey, Prefix + unitKey, source, definition);
    }

    /// <summary>
    /// 上游 export_profiles.minimum_runtime：按编译产物实际用到的字段推导最低运行时。
    /// 衣物 V2 曲线（Hermite/PCHIP）需要 RC3.7.19；其余 V2 衣物需要 RC3.7.18；
    /// 补段、尾端恢复、链间跟随与双端/内侧/平面动态形体需要 RC3.7.14。
    /// </summary>
    public static string? MinimumRuntime(IReadOnlyList<Ias2CompiledProfile> profiles)
    {
        if (profiles.Count == 0) return null;
        var garments = profiles.Where(profile => profile.Definition.Has("poseVersion")).ToList();
        if (garments.Count > 0)
        {
            foreach (var garment in garments)
            foreach (var rule in garment.Definition.Obj("rules")!.Items)
            foreach (var axis in rule.Obj("axes")!.Items)
            {
                var items = axis.Elements();
                if (items.Count > 4 && items[4] is IasValue.Integer { Value: 3 or 4 }) return "RC3.7.19";
            }
            return "RC3.7.18";
        }
        foreach (var profile in profiles)
        {
            var definition = profile.Definition;
            if (definition.Has("tailRecovery")) return "RC3.7.14";
            foreach (var chain in definition.Obj("chains")!.Items)
                if (chain.Has("segment_count") || chain.Has("dynamic_follow"))
                    return "RC3.7.14";
            var dynamic = definition.Obj("dynamic");
            if (dynamic is null) continue;
            var cols = definition.Obj("cols")!.Items;
            foreach (var row in dynamic.Items)
            {
                var entry = row.Elements();
                var shape = cols[(int)((IasValue.Integer)entry[0]).Value - 1].Elements();
                if (entry.Count > 2
                    || shape[0].Integer() != shape[1].Integer()
                    || shape[9].Integer() == 2
                    || (shape.Count > 10 && shape[10] is IasValue.Bool { Value: true }))
                    return "RC3.7.14";
            }
        }
        return "RC3.7.12";
    }

    private static IasValue? Build(string unitKey, byte[] unit, IReadOnlyList<Ias2RigRow> rows,
        Ias2Physics? physics, IReadOnlyDictionary<string, Ias2PoseRule>? rules,
        IReadOnlyList<Ias2RigRow>? sourceRows)
    {
        var chainsSource = physics?.Chains ?? [];
        var jointsSource = physics?.Joints ?? [];
        var colliders = (physics?.Colliders ?? []).ToList();
        var dt = physics?.FixedDt ?? 1.0 / 60;
        if (Math.Abs(dt - 1.0 / 60) < 1e-8) dt = 1.0 / 60;
        var extended = Math.Abs(dt - 1.0 / 60) > 1e-12;

        var filters = new Dictionary<int, (uint Group, uint Mask)>();
        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        var flags = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            names[row.Name] = row.Slot + 1;
            flags[row.Name] = row.Flags;
        }

        // 双端/内侧/平面碰撞体、补段或尾端恢复都会切到“动态形体”语义。
        var bars = colliders.Any(item => item.Dynamic && (item.PaletteSlotB != -1 || item.Inside || item.Kind == "PLANE"));
        var dynamicBody = bars || chainsSource.Any(chain => chain.PatchSegments is not null || chain.TailRecovery);
        var dynamicShapes = dynamicBody && colliders.Any(item => item.Dynamic);
        var authoredV2 = rules is not null && rules.Values.Any(rule => rule.Version == 2);

        var chainJoints = new List<(Ias2PhysicsChain Chain, List<Ias2PhysicsJoint> Joints)>();
        foreach (var chain in chainsSource)
        {
            var joints = jointsSource.Skip(chain.Start).Take(chain.Count).ToList();
            if (chain.PatchSegments is not null || dynamicShapes || authoredV2)
            {
                var prefix = joints.FindIndex(joint => !names.ContainsKey(joint.Bone));
                if (prefix < 0) prefix = joints.Count;
                joints = joints.Take(prefix).ToList();
                if (joints.Count < 2) continue;
            }
            else
            {
                if (!joints.Skip(1).Any(joint => names.ContainsKey(joint.Bone))) continue;
                if (!joints.All(joint => names.ContainsKey(joint.Bone)))
                    throw new InvalidDataException($"物理链 {chain.Name} 的骨不在模型骨架里。");
            }
            chainJoints.Add((chain, joints));
        }

        if (dynamicShapes)
        {
            var simulated = chainJoints
                .SelectMany(pair => pair.Chain.RootSwing ? pair.Joints : pair.Joints.Skip(1))
                .Select(joint => joint.Bone).ToHashSet(StringComparer.Ordinal);
            var jointNames = physics!.Joints.GroupBy(joint => joint.PaletteSlot)
                .ToDictionary(group => group.Key, group => group.First().Bone);
            colliders = colliders.Where(item => !item.Dynamic
                || (simulated.Contains(item.Bone)
                    && (item.PaletteSlotB == -1 || (jointNames.TryGetValue(item.PaletteSlotB, out var end) && simulated.Contains(end)))))
                .ToList();
        }

        var skeleton = Ias2Retarget.Skeleton(unit);
        var count = skeleton.Hashes.Length;
        var transform = (int)BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(unit, 52, 4));
        int Bind(string name)
        {
            if (!names.TryGetValue(name, out var node))
                throw new InvalidDataException("物理或姿态引用了模型里不存在的骨：" + name);
            if (node < 1 || node > count)
                throw new InvalidDataException($"{name}: 目标节点超出模型骨架范围。");
            if (skeleton.Hashes[node - 1] != IasHash.Murmur32(name))
                throw new InvalidDataException($"模型骨架与物理数据不一致：{name}");
            return node;
        }

        var sources = new HashSet<int>();
        var driven = new Dictionary<int, string>();
        var chainDrafts = new List<ChainDraft>();
        var colliderRows = new List<IasValue>();
        var selected = new List<string>();

        foreach (var (chain, joints) in chainJoints)
        {
            var draft = new ChainDraft(chain.Name);
            for (var index = 0; index < joints.Count; index++)
            {
                var joint = joints[index];
                var name = joint.Bone;
                var node = Bind(name);
                if (index > 0 || chain.RootSwing)
                {
                    var eligible = index == 0
                        ? (flags[name] & 256) != 0 && (flags[name] & 64) == 0
                        : flags[name] == 288;
                    if (!eligible || driven.ContainsKey(node))
                        throw new InvalidDataException($"{chain.Name}/{name}: 摆动骨必须是独立的可驱动自定义骨。");
                    driven[node] = name;
                }
                else
                {
                    sources.Add(node);
                }
                if (index > 0)
                {
                    var parent = ParentOf(skeleton, count, node);
                    if (parent != Bind(joints[index - 1].Bone))
                        throw new InvalidDataException($"{chain.Name}/{name}: 模型骨架的父子关系与物理链不一致。");
                }
                var group = joint.OverrideCollisionFilter ? joint.GroupMask : chain.GroupMask;
                var mask = joint.OverrideCollisionFilter ? joint.CollisionMask : chain.CollisionMask;
                var hits = new List<IasValue>();
                for (var candidate = 0; candidate < colliders.Count; candidate++)
                {
                    var collider = colliders[candidate];
                    if (!collider.Dynamic && (collider.GroupMask & mask) != 0 && (collider.CollisionMask & group) != 0)
                        hits.Add(IasValue.Of(candidate + 1));
                }
                if (index > 0 && joint.Radius > 0) filters[node] = (group, mask);
                var angle = joint.LimitKind == LimitCone ? joint.LimitAngle : Math.PI;
                var row = new List<IasValue>
                {
                    IasValue.Of([IasValue.Of(node)]),
                    IasValue.Of(1 - Math.Exp(-chain.Stiffness * joint.StiffnessScale * dt)),
                    IasValue.Of(Math.Min(.999, chain.Damping * joint.DampingScale)),
                    IasValue.Of(Math.Cos(angle)),
                    IasValue.Of(Math.Sin(angle)),
                    IasValue.Of(joint.Radius),
                    IasValue.Of(hits)
                };
                switch (joint.ReferenceMode)
                {
                    case ModeExplicitLocal:
                        foreach (var value in joint.ReferenceDirection) row.Add(IasValue.Of(value));
                        break;
                    case ModeParentRest:
                    case ModeExplicitFrame:
                        foreach (var value in ResolveForward(joint)) row.Add(IasValue.Of(value));
                        break;
                    case ModeAnimatedSegment:
                        break;
                    default:
                        throw new InvalidDataException($"{chain.Name}/{name}: 不支持的角限参考模式。");
                }
                if (joint.LimitKind is LimitHinge or LimitSpherical)
                {
                    extended = true;
                    while (row.Count < 10) row.Add(IasValue.Of(false));
                    var axis = joint.LimitAxis;
                    if (joint.ReferenceMode == ModeExplicitFrame) axis = Rotate(joint.ReferenceFrame, axis);
                    row.Add(IasValue.Of(joint.LimitKind switch
                    {
                        LimitHinge => "HINGE",
                        _ => "SPHERICAL"
                    }));
                    row.Add(IasValue.Of(joint.LimitAngle));
                    row.Add(IasValue.Of(joint.LimitAngle2));
                    foreach (var value in axis) row.Add(IasValue.Of(value));
                }
                draft.Joints.Add(IasValue.Of(row));
            }
            draft.Bend = chain.LocalBend;
            draft.Force = [.. chain.Gravity.Zip(chain.Wind, (gravity, wind) => (gravity + wind) * dt * dt)];
            if (chain.PatchSegments is { Length: > 0 } segments)
            {
                var first = segments[0];
                var last = Math.Min(segments[^1], draft.Joints.Count - 1);
                if (first <= last)
                {
                    draft.SegmentStart = first;
                    draft.SegmentCount = last - first + 1;
                }
            }
            if (chain.DynamicFollow is { } follow && draft.Joints.Count > 2) draft.DynamicFollow = follow;
            if (chain.RootSwing) draft.RootSwing = true;
            chainDrafts.Add(draft);
            selected.Add(chain.Name);
        }

        var sourceSlots = new Dictionary<int, HashSet<string>>();
        foreach (var row in sourceRows ?? [])
        {
            if (!sourceSlots.TryGetValue(row.Slot, out var set))
                sourceSlots[row.Slot] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(row.Name);
        }
        if (dynamicBody && chainDrafts.Count > 0 && colliders.Any(item => item.PaletteSlotB != -1))
        {
            foreach (var record in physics!.Joints.Cast<object>().Concat(colliders))
            {
                var (name, slot) = record switch
                {
                    Ias2PhysicsJoint joint => (joint.Bone, joint.PaletteSlot),
                    Ias2PhysicsCollider collider => (collider.Bone, collider.PaletteSlot),
                    _ => (string.Empty, -1)
                };
                if (string.IsNullOrEmpty(name) || !sourceSlots.TryGetValue(slot, out var mapped)) continue;
                if (!mapped.Contains(name))
                    throw new InvalidDataException($"源骨架 {physics.UnitId} 槽 {slot} 不匹配：物理数据为 {name}，"
                                                   + $"rig 数据为 {string.Join(", ", mapped.Order(StringComparer.Ordinal))}。");
            }
        }

        var dynamic = new List<IasValue>();
        var neighbours = new Dictionary<int, HashSet<int>>();
        foreach (var draft in chainDrafts)
        {
            var nodes = draft.Nodes();
            for (var index = 0; index + 1 < nodes.Count; index++)
            {
                AddNeighbour(neighbours, nodes[index], nodes[index + 1]);
                AddNeighbour(neighbours, nodes[index + 1], nodes[index]);
            }
        }
        var jointNamesBySlot = physics is null
            ? new Dictionary<int, string>()
            : physics.Joints.GroupBy(joint => joint.PaletteSlot)
                .ToDictionary(group => group.Key, group => group.First().Bone);
        var simulatedNames = chainDrafts.SelectMany(draft => draft.SimulatedNodes())
            .Select(node => driven.GetValueOrDefault(node) ?? node.ToString())
            .ToHashSet(StringComparer.Ordinal);

        foreach (var collider in chainDrafts.Count > 0 ? colliders : [])
        {
            var label = $"{collider.Name} ({collider.Kind})";
            if (collider.Kind == "PLANE")
            {
                var length = Math.Sqrt(collider.B.Sum(value => value * value));
                if (!double.IsFinite(length) || length < 1e-6)
                    throw new InvalidDataException($"{label}: 平面法线必须是有限的非零向量。");
                var node = string.IsNullOrEmpty(collider.Bone) ? 1 : Bind(collider.Bone);
                var sign = collider.Inside ? -1 : 1;
                var normal = collider.B.Select(value => sign * value / length).ToArray();
                colliderRows.Add(IasValue.Of(new IasValue[]
                {
                    IasValue.Of(node), IasValue.Of(node),
                    IasValue.Of(collider.A[0]), IasValue.Of(collider.A[1]), IasValue.Of(collider.A[2]),
                    IasValue.Of(normal[0]), IasValue.Of(normal[1]), IasValue.Of(normal[2]),
                    IasValue.Of(0), IasValue.Of(2)
                }));
            }
            else if (collider.Kind is "SPHERE" or "CAPSULE")
            {
                var node = string.IsNullOrEmpty(collider.Bone) ? 1 : Bind(collider.Bone);
                var end = node;
                if (collider.PaletteSlotB != -1)
                {
                    var matches = sourceRows is not null || !collider.Dynamic
                        ? sourceSlots.GetValueOrDefault(collider.PaletteSlotB) ?? []
                        : new HashSet<string>(StringComparer.Ordinal) { jointNamesBySlot.GetValueOrDefault(collider.PaletteSlotB, string.Empty) };
                    if (collider.Kind != "CAPSULE" || string.IsNullOrEmpty(collider.Bone) || matches.Count != 1)
                        throw new InvalidDataException($"{label}: 无法在源骨架 {physics!.UnitId} 唯一解析终点槽 {collider.PaletteSlotB}。");
                    var endName = matches.First();
                    if (!names.ContainsKey(endName))
                        throw new InvalidDataException($"{label}: 目标骨架缺少终点骨 {endName}。");
                    end = Bind(endName);
                    sources.Add(end);
                }
                var row = new List<IasValue>
                {
                    IasValue.Of(node), IasValue.Of(end),
                    IasValue.Of(collider.A[0]), IasValue.Of(collider.A[1]), IasValue.Of(collider.A[2]),
                    IasValue.Of(collider.B[0]), IasValue.Of(collider.B[1]), IasValue.Of(collider.B[2]),
                    IasValue.Of(collider.Radius), IasValue.Of(collider.Kind == "CAPSULE" ? 1 : 0)
                };
                if (collider.Inside)
                {
                    extended = true;
                    row.Add(IasValue.Of(true));
                }
                colliderRows.Add(IasValue.Of(row));
                if (collider.Dynamic && !dynamicBody)
                {
                    if (!driven.ContainsKey(node))
                        throw new InvalidDataException($"{label}: 动态碰撞体需要所属模拟骨。");
                    dynamic.Add(IasValue.Of(new IasValue[]
                    {
                        IasValue.Of(colliderRows.Count),
                        IasValue.Of(Contacts(collider.GroupMask, collider.CollisionMask, [node]).Select(IasValue.Of).ToList())
                    }));
                }
                if (collider.Dynamic && dynamicBody)
                {
                    var last = (IasValue.Array)colliderRows[^1];
                    var endNode = (int)((IasValue.Integer)last.Items[1]).Value;
                    if (!driven.ContainsKey(node) || !driven.ContainsKey(endNode))
                        throw new InvalidDataException($"{label}: 动态碰撞体的挂点必须属于模拟节点。");
                    var excluded = new HashSet<int> { node, endNode };
                    if (endNode != node)
                    {
                        if (neighbours.TryGetValue(node, out var first)) excluded.UnionWith(first);
                        if (neighbours.TryGetValue(endNode, out var second)) excluded.UnionWith(second);
                    }
                    var hits = Contacts(collider.GroupMask, collider.CollisionMask, excluded);
                    var staticHits = collider.Kind != "PLANE" && !collider.Inside
                        ? colliders.Select((item, index) => (item, index))
                            .Where(pair => !pair.item.Dynamic
                                           && (pair.item.GroupMask & collider.CollisionMask) != 0
                                           && (collider.GroupMask & pair.item.CollisionMask) != 0)
                            .Select(pair => IasValue.Of(pair.index + 1)).ToList()
                        : [];
                    if (hits.Count > 0 || staticHits.Count > 0)
                    {
                        var entry = new List<IasValue>
                        {
                            IasValue.Of(colliderRows.Count),
                            IasValue.Of(hits.Select(IasValue.Of).ToList())
                        };
                        if (staticHits.Count > 0) entry.Add(IasValue.Of(staticHits));
                        dynamic.Add(IasValue.Of(entry));
                    }
                }
                sources.Add(node);
            }
            else
            {
                throw new InvalidDataException($"{label}: 当前版本不支持此碰撞体类型。");
            }
        }

        var applied = new List<IasValue>();
        var targets = new Dictionary<int, int>();
        var physicalNodes = new HashSet<int>(driven.Keys);
        var authoredSimulated = authoredV2
            ? physics!.Chains.SelectMany(chain => physics.Joints
                    .Skip(chain.Start + (chain.RootSwing ? 0 : 1)).Take(chain.Count - (chain.RootSwing ? 0 : 1)))
                .Select(joint => joint.Bone).ToHashSet(StringComparer.Ordinal)
            : [];
        if (rules is not null)
        {
            foreach (var (name, rule) in rules)
            {
                if (!names.ContainsKey(name)) continue;
                var node = Bind(name);
                var modern = rule.Version == 2;
                if (modern && authoredSimulated.Contains(name) && !physicalNodes.Contains(node)) continue;
                if (modern)
                {
                    if (!physicalNodes.Contains(node) && flags[name] != 288)
                        throw new InvalidDataException("衣物目标必须是可驱动自定义骨：" + name);
                    if (rule.Inputs.Any(input => !names.ContainsKey(input.Driver) || !names.ContainsKey(input.Reference)
                                                 || (authoredSimulated.Contains(input.Driver) && !physicalNodes.Contains(names[input.Driver]))
                                                 || (authoredSimulated.Contains(input.Reference) && !physicalNodes.Contains(names[input.Reference]))))
                        throw new InvalidDataException($"{name}: 消费骨架缺少 V2 衣物规则所需的源骨、参考骨或模拟链。");
                }
                else if (driven.ContainsKey(node) || flags[name] != 288)
                {
                    throw new InvalidDataException("衣物姿态目标必须是模拟关节之外的自定义骨：" + name);
                }
                driven[node] = name;
                targets[node] = applied.Count + 1;
                var item = new List<(string, IasValue)>
                {
                    ("mode", IasValue.Of(rule.Mode)),
                    ("influence", IasValue.Of(rule.Influence)),
                    ("axes", IasValue.Of(rule.Axes.Select(axis => axis.ToValue()).ToList())),
                    ("inputs", IasValue.Of(rule.Inputs.Select(input => IasValue.Of(new IasValue[]
                    {
                        IasValue.Of(Bind(input.Driver)), IasValue.Of(Bind(input.Reference)),
                        IasValue.Of(input.Quaternion.Select(IasValue.Of).ToList())
                    })).ToList()))
                };
                if (modern)
                {
                    item.Add(("version", IasValue.Of(2L)));
                    if (physicalNodes.Contains(node)) item.Add(("physical", IasValue.Of(true)));
                }
                applied.Add(IasValue.Obj(item.ToArray()));
            }
        }
        var v2 = applied.Any(item => item.Has("version"));
        if (v2)
        {
            for (var index = 0; index < applied.Count; index++)
            {
                var node = targets.First(pair => pair.Value == index + 1).Key;
                applied[index] = With(applied[index], ("target", IasValue.Of(node)));
            }
        }
        if (!v2)
        {
            foreach (var item in applied)
            {
                foreach (var input in item.Obj("inputs")!.Items)
                {
                    // 输入表第三项是中性四元数，只检查前两项（驱动骨与参考骨）。
                    foreach (var value in input.Elements().Take(2))
                    {
                        var node = (int)((IasValue.Integer)value).Value;
                        if (driven.ContainsKey(node))
                            throw new InvalidDataException("衣物姿态与物理控制出现重叠。");
                    }
                }
            }
        }

        // 嵌套链：最近的有主祖先决定父坐标系，路径上的被动骨贡献自身实时姿态。
        var passive = new HashSet<int>();
        if (chainDrafts.Count > 0)
        {
            var owner = new Dictionary<int, int>();
            for (var index = 0; index < chainDrafts.Count; index++)
            foreach (var node in chainDrafts[index].OwnedNodes()) owner[node] = index;
            var depths = new List<int>(chainDrafts.Count);
            foreach (var draft in chainDrafts)
            {
                var root = draft.RootNode();
                var path = new List<int>();
                var seen = new HashSet<int> { root };
                var node = ParentOf(skeleton, count, root);
                while (node >= 1 && node <= count && seen.Add(node))
                {
                    if (owner.TryGetValue(node, out var index) && draft.Attach == 0)
                    {
                        draft.Attach = node;
                        foreach (var item in path.Where(item => !driven.ContainsKey(item))) passive.Add(item);
                        if (!driven.ContainsKey(root)) passive.Add(root);
                    }
                    path.Add(node);
                    node = ParentOf(skeleton, count, node);
                }
                depths.Add(path.Count);
            }
            if (chainDrafts.Any(draft => draft.Attach != 0))
            {
                var order = Enumerable.Range(0, chainDrafts.Count)
                    .OrderBy(index => depths[index]).ThenBy(index => index).ToList();
                var reordered = order.Select(index => chainDrafts[index]).ToList();
                chainDrafts.Clear();
                chainDrafts.AddRange(reordered);
                selected = order.Select(index => selected[index]).ToList();
            }
        }
        if (v2)
        {
            var inputs = applied.SelectMany(item => item.Obj("inputs")!.Items)
                .SelectMany(input => input.Elements().Take(2))
                .Select(value => (int)((IasValue.Integer)value).Value).ToHashSet();
            foreach (var node in inputs.Concat(driven.Keys.Select(node => ParentOf(skeleton, count, node))))
            {
                var path = new List<int>();
                var current = node;
                while (current >= 1 && current <= count && !driven.ContainsKey(current) && !passive.Contains(current))
                {
                    if (path.Contains(current)) break;
                    path.Add(current);
                    current = ParentOf(skeleton, count, current);
                }
                if (driven.ContainsKey(current) || passive.Contains(current)) passive.UnionWith(path);
                else if (inputs.Contains(node)) sources.Add(node);
            }
        }

        var nodeNames = rows.ToDictionary(row => row.Slot + 1, row => row.Name);
        var localBones = new List<IasValue>();
        var done = new HashSet<int>();
        void Visit(int node)
        {
            if (!done.Add(node)) return;
            var parent = ParentOf(skeleton, count, node);
            if (driven.ContainsKey(parent) || passive.Contains(parent)) Visit(parent);
            else sources.Add(parent);
            var local = Local(unit, transform, node);
            if (Math.Abs(local[12] - 1) > 1e-4 || Math.Abs(local[13] - 1) > 1e-4 || Math.Abs(local[14] - 1) > 1e-4)
                throw new InvalidDataException($"节点 {node} 的局部矩阵缩放不是 1。");
            var row = new List<IasValue>
            {
                IasValue.Of(node), IasValue.Of(parent),
                IasValue.Of([IasValue.Of(local[9]), IasValue.Of(local[10]), IasValue.Of(local[11])]),
                IasValue.Of(Ias2Retarget.Quaternion(Rotation3x3(local)).Select(IasValue.Of).ToList()),
                targets.TryGetValue(node, out var target) ? IasValue.Of(target) : IasValue.Of(false),
                IasValue.Of(driven.GetValueOrDefault(node, nodeNames.GetValueOrDefault(node, node.ToString())))
            };
            if (passive.Contains(node)) row.Add(IasValue.Of(true));
            localBones.Add(IasValue.Of(row));
        }
        foreach (var node in driven.Keys) Visit(node);
        if (v2) foreach (var node in passive.Order()) Visit(node);

        var entries = new List<(string, IasValue)>
        {
            ("chains", IasValue.Of(chainDrafts.Select(draft => draft.ToValue()).ToList())),
            ("cols", IasValue.Of(colliderRows)),
            ("localBones", IasValue.Of(localBones)),
            ("sources", IasValue.Of(sources.Where(node => !driven.ContainsKey(node) && !passive.Contains(node))
                .Order().Select(IasValue.Of).ToList())),
            ("rules", IasValue.Of(applied)),
            ("count", IasValue.Of(count))
        };

        var recovery = physics is null
            ? []
            : physics.Chains.Where(chain => chain.TailRecovery).Select(chain => chain.Name).ToHashSet(StringComparer.Ordinal);
        var recoveryIndices = new List<IasValue>();
        for (var index = 0; index < selected.Count; index++)
            if (recovery.Contains(selected[index]) && chainDrafts[index].Joints.Count >= 3)
                recoveryIndices.Add(IasValue.Of(index + 1));
        if (recoveryIndices.Count > 0) entries.Add(("tailRecovery", IasValue.Of(recoveryIndices)));

        var links = new List<IasValue>();
        var byName = chainDrafts.ToDictionary(draft => draft.Name, StringComparer.Ordinal);
        foreach (var link in physics?.ChainLinks ?? [])
        {
            if (!byName.TryGetValue(link.ChainA, out var a) && !byName.TryGetValue(link.ChainB, out var b)) continue;
            if (!byName.TryGetValue(link.ChainA, out a) || !byName.TryGetValue(link.ChainB, out b))
                throw new InvalidDataException("链间约束需要两条骨链都在同一个目标骨架中。");
            var capsules = new List<IasValue>();
            foreach (var collision in link.Collisions)
            {
                var ends = new[] { a.Nodes()[collision.LocalJointIndex], b.Nodes()[collision.LocalJointIndex] };
                capsules.Add(IasValue.Of(new IasValue[]
                {
                    IasValue.Of(collision.LocalJointIndex + 1),
                    IasValue.Of(collision.Radius),
                    IasValue.Of(Contacts(collision.GroupMask, collision.CollisionMask, ends).Select(IasValue.Of).ToList())
                }));
            }
            links.Add(IasValue.Of(new IasValue[]
            {
                IasValue.Of(chainDrafts.IndexOf(a) + 1), IasValue.Of(chainDrafts.IndexOf(b) + 1),
                IasValue.Of(link.Coupling), IasValue.Of(link.MaxCorrection),
                IasValue.Of((link.Flags & 1) != 0), IasValue.Of(capsules)
            }));
        }
        if (links.Count > 0) entries.Add(("links", IasValue.Of(links)));
        if (dynamic.Count > 0) entries.Add(("dynamic", IasValue.Of(dynamic)));
        if (Math.Abs(dt - 1.0 / 60) > 1e-12) entries.Add(("fixed_dt", IasValue.Of(dt)));
        if (extended || links.Count > 0 || dynamic.Count > 0
            || chainDrafts.Any(draft => draft.RootSwing || draft.Attach != 0))
            entries.Add(("revision", IasValue.Of(2L)));
        if (v2)
        {
            entries.Add(("revision", IasValue.Of(3L)));
            entries.Add(("poseVersion", IasValue.Of(2L)));
            entries.Add(("poseChainOrder", IasValue.Of(
                ChainOrder(chainDrafts, applied, localBones).Select(IasValue.Of).ToList())));
        }
        if (chainDrafts.Any(draft => draft.Attach != 0)) entries.Add(("nested", IasValue.Of(true)));

        if (localBones.Count == 0)
            throw new InvalidDataException("没有匹配的物理链或衣物姿态规则。");
        // 上游 required 用序列化后的 sources，已剔除 driven 与 passive。
        var required = sources.Where(node => !driven.ContainsKey(node) && !passive.Contains(node)).ToHashSet();
        required.UnionWith(driven.Keys);
        foreach (var item in applied)
        foreach (var input in item.Obj("inputs")!.Items)
        foreach (var value in input.Elements().Take(2))
            required.Add((int)((IasValue.Integer)value).Value);
        entries.Add(("guards", IasValue.Of(rows.Where(row => required.Contains(row.Slot + 1))
            .Select(row => IasValue.Of(new IasValue[] { IasValue.Of(row.Slot + 1), IasValue.Of(row.Name) }))
            .ToList())));

        _ = unitKey;
        return IasValue.Obj(entries.ToArray());

        List<int> Contacts(uint group, uint mask, IEnumerable<int> exclude)
        {
            var skip = new HashSet<int>(exclude);
            return filters.Where(pair => !skip.Contains(pair.Key)
                                         && (pair.Value.Group & mask) != 0 && (pair.Value.Mask & group) != 0)
                .Select(pair => pair.Key).Order().ToList();
        }
    }

    private static void AddNeighbour(Dictionary<int, HashSet<int>> map, int node, int other)
    {
        if (!map.TryGetValue(node, out var set)) map[node] = set = [];
        set.Add(other);
    }

    private static IasValue With(IasValue value, params (string Key, IasValue Value)[] extra)
    {
        var entries = value.Entries().Select(pair => (pair.Key, pair.Value)).ToList();
        entries.AddRange(extra);
        return IasValue.Obj(entries.ToArray());
    }

    /// <summary>去掉 bend=false 与已被 localBones 覆盖的 guards，再序列化。</summary>
    private static IasValue Pack(IasValue definition)
    {
        var entries = definition.Entries().Select(pair => (pair.Key, pair.Value)).ToList();
        var chains = definition.Obj("chains")!.Items.Select(item =>
        {
            var rows = item.Entries()
                .Where(pair => pair.Key != "bend" || pair.Value is not IasValue.Bool { Value: false })
                .Select(pair => (pair.Key, pair.Value));
            return IasValue.Obj(rows.ToArray());
        }).ToList();
        var local = definition.Obj("localBones")!.Items
            .Select(item => (Slot: (int)((IasValue.Integer)item.Elements()[0]).Value, Name: ((IasValue.Text)item.Elements()[5]).Value))
            .ToHashSet();
        var guards = definition.Obj("guards")!.Items
            .Where(item => !local.Contains(((int)((IasValue.Integer)item.Elements()[0]).Value, ((IasValue.Text)item.Elements()[1]).Value)))
            .ToList();
        for (var index = 0; index < entries.Count; index++)
        {
            if (entries[index].Key == "chains") entries[index] = ("chains", IasValue.Of(chains));
            if (entries[index].Key == "guards") entries[index] = ("guards", IasValue.Of(guards));
        }
        return IasValue.Obj(entries.ToArray());
    }

    /// <summary>上游 pose_chain_order：先按骨依赖排序，再按整链调度。</summary>
    private static List<int> ChainOrder(List<ChainDraft> chains, List<IasValue> rules, List<IasValue> localBones)
    {
        var parents = localBones.ToDictionary(
            item => (int)((IasValue.Integer)item.Elements()[0]).Value,
            item => (int)((IasValue.Integer)item.Elements()[1]).Value);
        var deps = parents.ToDictionary(pair => pair.Key, pair => new HashSet<int> { pair.Value });
        var owner = new Dictionary<int, int>();
        for (var index = 0; index < chains.Count; index++)
        foreach (var node in chains[index].OwnedNodes()) owner[node] = index + 1;
        var before = Enumerable.Range(1, chains.Count).ToDictionary(index => index, _ => new HashSet<int>());
        var visiting = new HashSet<int>();
        var seen = new Dictionary<int, HashSet<int>>();
        foreach (var node in deps.Keys.ToList()) Collect(node);
        for (var index = 0; index < chains.Count; index++)
            if (chains[index].Attach != 0) before[index + 1].UnionWith(Collect(chains[index].Attach).Where(item => item != index + 1));
        var order = new List<int>();
        var done = new HashSet<int>();
        while (done.Count < chains.Count)
        {
            var ready = before.Keys.Where(index => !done.Contains(index) && before[index].IsSubsetOf(done)).Order().ToList();
            if (ready.Count == 0) throw new InvalidDataException("衣物规则在两条物理链间形成循环依赖。");
            order.AddRange(ready);
            done.UnionWith(ready);
        }
        _ = rules;
        return order;

        HashSet<int> Collect(int node)
        {
            if (seen.TryGetValue(node, out var cached)) return cached;
            if (!visiting.Add(node)) throw new InvalidDataException("衣物姿态定义中存在骨依赖环。");
            var upstream = new HashSet<int>();
            foreach (var parent in deps.GetValueOrDefault(node) ?? []) upstream.UnionWith(Collect(parent));
            if (owner.TryGetValue(node, out var chain))
            {
                before[chain].UnionWith(upstream.Where(item => item != chain));
                upstream = [chain];
            }
            visiting.Remove(node);
            seen[node] = upstream;
            return upstream;
        }
    }

    private static double[] ResolveForward(Ias2PhysicsJoint joint)
    {
        if (joint.ReferenceMode == ModeParentRest) return joint.ReferenceDirection;
        return Rotate(joint.ReferenceFrame, [0, 1, 0]);
    }

    /// <summary>右手系主动旋转：q · v · q⁻¹。</summary>
    private static double[] Rotate(double[] quaternion, double[] vector)
    {
        var (x, y, z, w) = (quaternion[0], quaternion[1], quaternion[2], quaternion[3]);
        var (vx, vy, vz) = (vector[0], vector[1], vector[2]);
        var tx = 2.0 * (y * vz - z * vy);
        var ty = 2.0 * (z * vx - x * vz);
        var tz = 2.0 * (x * vy - y * vx);
        return
        [
            vx + w * tx + y * tz - z * ty,
            vy + w * ty + z * tx - x * tz,
            vz + w * tz + x * ty - y * tx
        ];
    }

    /// <summary>上游 parent_of：节点表里每 4 字节的第二个 u16 是父节点序号，0 表示无父。</summary>
    private static int ParentOf(Ias2Skeleton skeleton, int count, int node)
        => node >= 1 && node <= count ? skeleton.Parents[node - 1] + 1 : 0;

    private static double[] Local(byte[] unit, int transform, int node)
    {
        var offset = transform + 16 + 64 * (node - 1);
        if (offset < 0 || offset + 64 > unit.Length) throw new InvalidDataException("模型 Unit 节点矩阵越界。");
        return IasBinary.ReadFloats(unit, offset, 16);
    }

    /// <summary>上游从局部矩阵前 9 个浮点按 3×3 还原旋转。</summary>
    private static double[] Rotation3x3(double[] local)
    {
        var result = new double[9];
        for (var row = 0; row < 3; row++)
        for (var column = 0; column < 3; column++)
            result[row * 3 + column] = local[column * 3 + row];
        return result;
    }

    private sealed class ChainDraft(string name)
    {
        public string Name { get; } = name;

        public List<IasValue> Joints { get; } = [];

        public bool Bend { get; set; }

        public double[] Force { get; set; } = [];

        public int? SegmentStart { get; set; }

        public int? SegmentCount { get; set; }

        public double? DynamicFollow { get; set; }

        public bool RootSwing { get; set; }

        public int Attach { get; set; }

        public List<int> Nodes()
            => Joints.Select(item => (int)((IasValue.Integer)item.Elements()[0].Elements()[0]).Value).ToList();

        public IEnumerable<int> SimulatedNodes() => RootSwing ? Nodes() : Nodes().Skip(1);

        public IEnumerable<int> OwnedNodes() => SimulatedNodes();

        public int RootNode() => Nodes()[0];

        public IasValue ToValue()
        {
            var entries = new List<(string, IasValue)>
            {
                ("j", IasValue.Of(Joints)),
                ("bend", IasValue.Of(Bend)),
                ("force", IasValue.Of(Force.Select(IasValue.Of).ToList()))
            };
            if (SegmentStart is { } start) entries.Add(("segment_start", IasValue.Of(start)));
            if (SegmentCount is { } length) entries.Add(("segment_count", IasValue.Of(length)));
            if (DynamicFollow is { } follow) entries.Add(("dynamic_follow", IasValue.Of(follow)));
            if (RootSwing) entries.Add(("root_swing", IasValue.Of(true)));
            if (Attach != 0) entries.Add(("attach", IasValue.Of(Attach)));
            return IasValue.Obj(entries.ToArray());
        }
    }
}
