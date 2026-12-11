using System.Buffers.Binary;
using System.Text;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>物理骨链。<c>PatchSegments</c> 与 <c>DynamicFollow</c> 只在对应 capability 存在时才有值。</summary>
public sealed record Ias2PhysicsChain(string Name, int Start, int Count, double Stiffness, double Damping,
    double[] Gravity, double[] Wind, uint GroupMask, uint CollisionMask, bool SegmentContacts, bool SelfContacts,
    bool RootSwing, bool LocalBend, bool TailRecovery, int[]? PatchSegments, double? DynamicFollow);

public sealed record Ias2PhysicsJoint(string Bone, int PaletteSlot, double Radius, int LimitKind,
    double LimitAngle, double LimitAngle2, double[] LimitAxis, double StiffnessScale, double DampingScale,
    double[] RestHead, int ReferenceMode, double[] ReferenceDirection, double[] ReferenceFrame,
    string Chain, int LocalIndex, bool OverrideCollisionFilter, uint GroupMask, uint CollisionMask);

public sealed record Ias2PhysicsCollider(string Name, string Bone, int PaletteSlot, string Kind,
    uint GroupMask, uint CollisionMask, bool Inside, bool Dynamic, double[] A, double[] B, double Radius,
    int PaletteSlotB);

public sealed record Ias2PhysicsLinkCollision(int LocalJointIndex, double Radius, uint GroupMask, uint CollisionMask);

public sealed record Ias2PhysicsLink(int ChainAIndex, int ChainBIndex, string ChainA, string ChainB,
    double Coupling, double MaxCorrection, uint Flags, IReadOnlyList<Ias2PhysicsLinkCollision> Collisions);

/// <summary>HD2PHY1 的只读视图。对应上游 physics_wire.format_v1.parse。</summary>
public sealed record Ias2Physics(string UnitId, double FixedDt, IReadOnlyList<Ias2PhysicsChain> Chains,
    IReadOnlyList<Ias2PhysicsJoint> Joints, IReadOnlyList<Ias2PhysicsCollider> Colliders,
    IReadOnlyList<Ias2PhysicsLink> ChainLinks)
{
    public const int HeaderSize = 80;
    private const int ChainSize = 120;
    private const int JointSize = 164;
    private const int ColliderSize = 188;
    private const int LinkSize = 32;
    private const int LinkCollisionSize = 32;
    private const int FilterSize = 8;

    private const uint CapCollisionFilters = 1 << 10;
    private const uint CapDynamicFollow = 1 << 15;
    private const uint ChainFlagSegmentContacts = 1 << 0;
    private const uint ChainFlagSelfContacts = 1 << 1;
    private const uint ChainFlagRootSwing = 1 << 2;
    private const uint ChainFlagLocalBend = 1 << 3;
    private const uint ChainFlagTailRecovery = 1 << 4;
    private const uint ColliderFlagInside = 1 << 0;
    private const uint ColliderFlagDynamic = 1 << 1;
    private const uint ColliderFlagDual = 1 << 2;

    public static readonly string[] LimitNames = ["NONE", "CONE", "HINGE", "SPHERICAL"];

    public static Ias2Physics Parse(byte[] blob)
    {
        if (blob.Length < HeaderSize) throw new InvalidDataException("物理文件短于文件头。");
        var header = new ReadOnlySpan<byte>(blob, 0, HeaderSize);
        if (!header[..8].SequenceEqual("HD2PHY1\0"u8)) throw new InvalidDataException("物理文件标识错误。");
        if (BinaryPrimitives.ReadUInt32LittleEndian(header[8..]) != 1) throw new InvalidDataException("物理文件版本错误。");
        if (BinaryPrimitives.ReadUInt32LittleEndian(header[12..]) != HeaderSize)
            throw new InvalidDataException("物理文件头长度错误。");
        if (BinaryPrimitives.ReadUInt32LittleEndian(header[16..]) != (uint)blob.Length)
            throw new InvalidDataException("物理文件长度与文件头不符。");
        if (IasBinary.Crc32(blob.AsSpan(HeaderSize)) != BinaryPrimitives.ReadUInt32LittleEndian(header[20..]))
            throw new InvalidDataException("物理文件 CRC32 不匹配。");

        var unitId = BinaryPrimitives.ReadUInt64LittleEndian(header[24..]);
        var paletteSlots = (int)BinaryPrimitives.ReadUInt32LittleEndian(header[40..]);
        var chainCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(header[48..]);
        var jointCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(header[52..]);
        var colliderCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(header[56..]);
        var linkCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(header[60..]);
        var linkCollisionCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(header[64..]);
        var fixedDt = (double)BinaryPrimitives.ReadSingleLittleEndian(header[68..]);
        var capabilities = BinaryPrimitives.ReadUInt32LittleEndian(header[72..]);

        var offset = HeaderSize;
        var chains = new List<Ias2PhysicsChain>(chainCount);
        var chainForJoint = new (string Name, int Local)[jointCount];
        for (var index = 0; index < chainCount; index++)
        {
            var raw = Slice(blob, offset, ChainSize);
            var name = Name64(raw);
            var start = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw[64..]);
            var count = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw[68..]);
            var stiffness = BinaryPrimitives.ReadSingleLittleEndian(raw[72..]);
            var damping = BinaryPrimitives.ReadSingleLittleEndian(raw[76..]);
            var gravity = IasBinary.ReadFloats(raw, 80, 3);
            var wind = IasBinary.ReadFloats(raw, 92, 3);
            var groupMask = BinaryPrimitives.ReadUInt32LittleEndian(raw[104..]);
            var collisionMask = BinaryPrimitives.ReadUInt32LittleEndian(raw[108..]);
            var flags = BinaryPrimitives.ReadUInt32LittleEndian(raw[112..]);
            var reserved = BinaryPrimitives.ReadUInt32LittleEndian(raw[116..]);
            var firstSegment = (int)(reserved & 0xff);
            var segmentCount = (int)(reserved >> 8);
            if (start < 0 || count < 0 || start + count > jointCount)
                throw new InvalidDataException("物理骨链的节点范围越界：" + name);
            chains.Add(new Ias2PhysicsChain(name, start, count, stiffness, damping, gravity, wind, groupMask,
                collisionMask, (flags & ChainFlagSegmentContacts) != 0, (flags & ChainFlagSelfContacts) != 0,
                (flags & ChainFlagRootSwing) != 0, (flags & ChainFlagLocalBend) != 0,
                (flags & ChainFlagTailRecovery) != 0,
                reserved != 0 ? Enumerable.Range(firstSegment, segmentCount).ToArray() : null, null));
            for (var local = 0; local < count; local++) chainForJoint[start + local] = (name, local);
            offset += ChainSize;
        }

        var joints = new List<Ias2PhysicsJoint>(jointCount);
        for (var index = 0; index < jointCount; index++)
        {
            var raw = Slice(blob, offset, JointSize);
            var bone = Name64(raw);
            var palette = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw[72..]);
            var radius = BinaryPrimitives.ReadSingleLittleEndian(raw[76..]);
            var kind = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw[80..]);
            var angle = BinaryPrimitives.ReadSingleLittleEndian(raw[84..]);
            var angle2 = BinaryPrimitives.ReadSingleLittleEndian(raw[88..]);
            var axis = IasBinary.ReadFloats(raw, 92, 3);
            var stiffnessScale = BinaryPrimitives.ReadSingleLittleEndian(raw[104..]);
            var dampingScale = BinaryPrimitives.ReadSingleLittleEndian(raw[108..]);
            var head = IasBinary.ReadFloats(raw, 112, 3);
            var mode = raw[128];
            var direction = Normalize(IasBinary.ReadFloats(raw, 132, 3), "参考方向");
            var frame = NormalizeQuaternion(IasBinary.ReadFloats(raw, 144, 4));
            if (palette < 0 || palette >= Math.Max(paletteSlots, 1))
                throw new InvalidDataException($"物理关节槽位越界：{bone}");
            var (chainName, localIndex) = chainForJoint[index];
            joints.Add(new Ias2PhysicsJoint(bone, palette, radius, kind, angle, angle2, axis, stiffnessScale,
                dampingScale, head, mode, direction, frame, chainName, localIndex, false, 0, 0));
            offset += JointSize;
        }

        var colliders = new List<Ias2PhysicsCollider>(colliderCount);
        for (var index = 0; index < colliderCount; index++)
        {
            var raw = Slice(blob, offset, ColliderSize);
            var name = Name64(raw);
            var bone = Name(raw[64..], allowEmpty: true);
            var palette = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw[136..]);
            var kind = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw[140..]);
            var groupMask = BinaryPrimitives.ReadUInt32LittleEndian(raw[144..]);
            var collisionMask = BinaryPrimitives.ReadUInt32LittleEndian(raw[148..]);
            var flags = BinaryPrimitives.ReadUInt32LittleEndian(raw[152..]);
            var a = IasBinary.ReadFloats(raw, 156, 3);
            var b = IasBinary.ReadFloats(raw, 168, 3);
            var radius = BinaryPrimitives.ReadSingleLittleEndian(raw[180..]);
            var reserved = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw[184..]);
            colliders.Add(new Ias2PhysicsCollider(name, bone, palette,
                kind switch { 1 => "CAPSULE", 2 => "PLANE", _ => "SPHERE" }, groupMask, collisionMask,
                (flags & ColliderFlagInside) != 0, (flags & ColliderFlagDynamic) != 0, a, b, radius,
                (flags & ColliderFlagDual) != 0 ? reserved - 1 : -1));
            offset += ColliderSize;
        }

        var followSize = (capabilities & CapDynamicFollow) != 0 ? chainCount * 4 : 0;
        var filterSize = (capabilities & CapCollisionFilters) != 0 ? jointCount * FilterSize : 0;
        if (filterSize > 0)
        {
            var start = blob.Length - followSize - filterSize;
            for (var index = 0; index < jointCount; index++)
            {
                var group = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(start + index * FilterSize));
                var mask = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(start + index * FilterSize + 4));
                joints[index] = joints[index] with
                {
                    OverrideCollisionFilter = group != 0, GroupMask = group, CollisionMask = mask
                };
            }
        }

        var links = new List<Ias2PhysicsLink>(linkCount);
        var pending = new List<(int First, int Count)>(linkCount);
        for (var index = 0; index < linkCount; index++)
        {
            var raw = Slice(blob, offset, LinkSize);
            var chainA = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw);
            var chainB = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw[4..]);
            var coupling = BinaryPrimitives.ReadSingleLittleEndian(raw[8..]);
            var correction = BinaryPrimitives.ReadSingleLittleEndian(raw[12..]);
            var flags = BinaryPrimitives.ReadUInt32LittleEndian(raw[16..]);
            var first = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw[20..]);
            var children = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw[24..]);
            if (chainA >= chains.Count || chainB >= chains.Count)
                throw new InvalidDataException("物理链间约束的骨链索引越界。");
            links.Add(new Ias2PhysicsLink(chainA, chainB, chains[chainA].Name, chains[chainB].Name,
                coupling, correction, flags, []));
            pending.Add((first, children));
            offset += LinkSize;
        }

        var collisions = new List<Ias2PhysicsLinkCollision>[links.Count];
        for (var index = 0; index < links.Count; index++) collisions[index] = [];
        for (var index = 0; index < linkCollisionCount; index++)
        {
            var raw = Slice(blob, offset, LinkCollisionSize);
            var owner = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw);
            var local = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw[4..]);
            var group = BinaryPrimitives.ReadUInt32LittleEndian(raw[8..]);
            var radius = BinaryPrimitives.ReadSingleLittleEndian(raw[12..]);
            var mask = BinaryPrimitives.ReadUInt32LittleEndian(raw[16..]);
            if (owner >= links.Count) throw new InvalidDataException("物理链间碰撞的归属越界。");
            collisions[owner].Add(new Ias2PhysicsLinkCollision(local, radius, group, mask));
            offset += LinkCollisionSize;
        }
        for (var index = 0; index < links.Count; index++)
            links[index] = links[index] with { Collisions = collisions[index] };

        offset += filterSize;
        if (followSize > 0)
        {
            for (var index = 0; index < chains.Count; index++)
            {
                var weight = BinaryPrimitives.ReadSingleLittleEndian(blob.AsSpan(offset));
                offset += 4;
                if (weight > 0) chains[index] = chains[index] with { DynamicFollow = weight };
            }
        }

        return new Ias2Physics($"{unitId:x16}", fixedDt, chains, joints, colliders, links);
    }

    private static ReadOnlySpan<byte> Slice(byte[] blob, int offset, int size)
        => offset < 0 || offset + size > blob.Length
            ? throw new InvalidDataException("物理文件表被截断。")
            : new ReadOnlySpan<byte>(blob, offset, size);

    private static string Name64(ReadOnlySpan<byte> raw)
    {
        var separator = raw[..64].IndexOf((byte)0);
        if (separator <= 0) throw new InvalidDataException("物理文件里的名称无效。");
        return Encoding.UTF8.GetString(raw[..separator]);
    }

    private static string Name(ReadOnlySpan<byte> raw, bool allowEmpty)
    {
        var separator = raw[..64].IndexOf((byte)0);
        if (separator == 0) return allowEmpty ? string.Empty : throw new InvalidDataException("物理文件里的名称无效。");
        if (separator < 0) throw new InvalidDataException("物理文件里的名称无效。");
        return Encoding.UTF8.GetString(raw[..separator]);
    }

    private static double[] Normalize(double[] values, string where)
    {
        var magnitude = Math.Sqrt(values.Sum(value => value * value));
        if (!double.IsFinite(magnitude) || magnitude < 1e-6)
            throw new InvalidDataException(where + "：长度必须大于 1e-6。");
        return values.Select(value => value / magnitude).ToArray();
    }

    private static double[] NormalizeQuaternion(double[] values)
    {
        var magnitude = Math.Sqrt(values.Sum(value => value * value));
        if (!double.IsFinite(magnitude) || magnitude < 1e-6)
            throw new InvalidDataException("参考 frame：四元数长度必须大于 1e-6。");
        var normalized = values.Select(value => value / magnitude).ToArray();
        foreach (var value in normalized)
        {
            if (Math.Abs(value) < 1e-6) continue;
            if (value < 0) return normalized.Select(item => -item).ToArray();
            break;
        }
        return normalized;
    }
}
