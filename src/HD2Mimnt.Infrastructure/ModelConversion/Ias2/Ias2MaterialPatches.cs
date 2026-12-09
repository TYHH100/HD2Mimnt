using System.Buffers.Binary;
using System.Security.Cryptography;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>
/// 上游 <c>material_layers.py</c> / <c>patch_layout.py</c> 的材质层规则：
/// 旧版 Basic+ 材质迁移、Patch 槽位之间的"纯材质覆盖"判定、材质与贴图的依赖闭包。
/// 这些规则决定一个模型包里的多套互斥选项能否合法合并，必须与上游逐字节一致。
/// </summary>
public static class Ias2MaterialPatches
{
    /// <summary>murmur64("render_config")：独立渲染配置资源，原样拷贝、不进任何依赖表。</summary>
    public static ulong RenderConfigType { get; } = IasHash.Murmur64("render_config");

    private const ulong BasicPlusParent = 0x7712EE7808E0EC50;

    /// <summary>当前 SDK 里 Basic+ 材质的父材质 ID；即使没有自带该资源也要保留这条依赖边。</summary>
    public const ulong BasicPlusParentId = BasicPlusParent;

    private const string BasicPlusSignature = "55c017bfc01389e5ab4271e604d3e550b5b1b887216d4da11e3139d469c1511c";

    private static readonly int[] SharedVariables = [1, 4, 9];

    /// <summary>
    /// 上游 <c>upgrade_basic_plus</c>：把 SDK 的旧 OLD_SEAF 布局翻译成当前布局，
    /// 仅当七个已废弃的取值仍是默认值时才迁移；返回 null 表示这条材质不需要/不能迁移。
    /// </summary>
    public static byte[]? UpgradeBasicPlus(ReadOnlySpan<byte> data)
    {
        if (data.Length != 416) return null;
        if (BinaryPrimitives.ReadUInt32LittleEndian(data) != 264) return null;
        if (BinaryPrimitives.ReadUInt64LittleEndian(data[24..]) != BasicPlusParent) return null;
        var signature = data.ToArray();
        signature.AsSpan(148, 24).Clear();
        foreach (var index in SharedVariables)
            BinaryPrimitives.WriteUInt32LittleEndian(signature.AsSpan(372 + 4 * index), 0);
        if (Convert.ToHexStringLower(SHA256.HashData(signature)) != BasicPlusSignature) return null;
        var result = new byte[256];
        data[..172].CopyTo(result);
        foreach (var (offset, value) in new (int Offset, uint Value)[] { (0, 288), (12, 220), (104, 3), (120, 12) })
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(offset), value);
        for (var destination = 0; destination < SharedVariables.Length; destination++)
        {
            var field = 172 + 20 * destination;
            var source = 172 + 20 * SharedVariables[destination];
            data.Slice(source, 20).CopyTo(result.AsSpan(field, 20));
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(field + 12), (uint)(destination * 4));
            data.Slice(372 + 4 * SharedVariables[destination], 4).CopyTo(result.AsSpan(232 + 4 * destination, 4));
        }
        return result;
    }

    /// <summary>
    /// 读取 Unit 的材质槽表：<c>offset = u32@112</c>，随后是 <c>count</c> 个槽位号与 <c>count</c> 个材质 ID。
    /// 上游 <c>material_dict</c> 会断言槽位号与序号一致，这里遇到异常表直接判定为不可比较。
    /// </summary>
    public static bool TryMaterialDict(ReadOnlySpan<byte> unit, out uint[] slots, out ulong[] ids)
    {
        slots = [];
        ids = [];
        if (unit.Length < 116) return false;
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(unit[112..]);
        if (offset == 0 || offset + 4 > unit.Length) return false;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(unit[(int)offset..]);
        var start = (long)offset + 4;
        if (count > 4096 || start + 12L * count > unit.Length) return false;
        var table = unit.Slice((int)start, (int)(12 * count));
        slots = new uint[count];
        ids = new ulong[count];
        for (var index = 0; index < count; index++)
        {
            slots[index] = BinaryPrimitives.ReadUInt32LittleEndian(table[(4 * index)..]);
            ids[index] = BinaryPrimitives.ReadUInt64LittleEndian(table[(4 * (int)count + 8 * index)..]);
        }
        return true;
    }

    /// <summary>
    /// 上游 <c>is_material_overlay</c>：两个槽位里的同一个 Unit，除了材质槽引用的材质 ID 之外
    /// 完全一致，且改动后的材质都由当前槽位自己提供，才算合法的"材质覆盖"版本。
    /// </summary>
    public static bool IsMaterialOverlay(IasResource previous, IasResource current, IReadOnlySet<ulong> materials)
    {
        if (materials.Count == 0) return false;
        if (current.Toc.Length != previous.Toc.Length) return false;
        if (current.Gpu.Length != previous.Gpu.Length || current.Stream.Length != previous.Stream.Length) return false;
        if (!TryMaterialDict(previous.Toc, out var oldSlots, out var oldIds)) return false;
        if (!TryMaterialDict(current.Toc, out var slots, out var ids)) return false;
        if (oldSlots.Length != slots.Length || !oldSlots.AsSpan().SequenceEqual(slots)) return false;
        var changed = new HashSet<ulong>();
        for (var index = 0; index < ids.Length; index++)
            if (oldIds[index] != ids[index]) changed.Add(ids[index]);
        if (changed.Count == 0 || !changed.IsSubsetOf(materials)) return false;
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(previous.Toc.AsSpan(112));
        var start = (long)offset + 4 + 4L * slots.Length;
        var end = start + 8L * slots.Length;
        if (start > previous.Toc.Length || end > previous.Toc.Length) return false;
        return previous.Toc.AsSpan(0, (int)start).SequenceEqual(current.Toc.AsSpan(0, (int)start))
               && previous.Toc.AsSpan((int)end).SequenceEqual(current.Toc.AsSpan((int)end));
    }

    /// <summary>
    /// 上游 <c>check_dependencies</c>：按 Unit 自己的材质表补齐依赖，
    /// 头盔可以使用只在同套身体归档里出现的材质，即使作者没在装备 package 里写出这条边。
    /// </summary>
    public static IEnumerable<ulong> ReferencedMaterials(ReadOnlySpan<byte> unit)
    {
        if (!TryMaterialDict(unit, out _, out var ids)) return [];
        return ids;
    }

    /// <summary>材质自身引用的父材质与贴图，用于把依赖表补齐到整条材质链。</summary>
    public static (ulong? Parent, IReadOnlyList<ulong> Textures) MaterialLinks(ReadOnlySpan<byte> blob)
    {
        ulong? parent = null;
        IReadOnlyList<ulong> textures = [];
        if (blob.Length >= 32) parent = BinaryPrimitives.ReadUInt64LittleEndian(blob[24..]);
        if (blob.Length >= 136)
        {
            var count = BinaryPrimitives.ReadUInt32LittleEndian(blob[64..]);
            if (count <= 4096 && 136 + 12L * count <= blob.Length)
            {
                var table = blob.Slice(136 + 4 * (int)count, 8 * (int)count);
                var list = new ulong[count];
                for (var index = 0; index < count; index++)
                    list[index] = BinaryPrimitives.ReadUInt64LittleEndian(table[(8 * index)..]);
                textures = list;
            }
        }
        return (parent, textures);
    }

    /// <summary>
    /// 上游 <c>check_dependencies</c> 的闭包部分：先按 Unit 自己的材质表补齐依赖——头盔可以使用
    /// 只在同套身体归档里出现的材质，即使作者没在装备 package 里写出这条边；再沿材质父链与贴图表
    /// 补全。原版自带的绑定保持不动。<paramref name="origin"/> 返回该资源在本次转换里的最高槽位内容，
    /// 没有自带则返回 null。
    /// </summary>
    public static void ExpandDependencies(HashSet<(ulong Type, ulong Id)> requested,
        IReadOnlyDictionary<(ulong Type, ulong Id), IasResource> records,
        Func<(ulong Type, ulong Id), byte[]?> origin)
    {
        foreach (var key in requested.ToList())
        {
            if (key.Type != IasResourceTypes.Unit || !records.TryGetValue(key, out var unit)) continue;
            foreach (var id in ReferencedMaterials(unit.Toc))
            {
                var material = (IasResourceTypes.Material, id);
                if (origin(material) is not null) requested.Add(material);
            }
        }
        var pending = requested.Where(key => key.Type == IasResourceTypes.Material && origin(key) is not null).ToList();
        var seen = new HashSet<(ulong Type, ulong Id)>();
        while (pending.Count > 0)
        {
            var key = pending[^1];
            pending.RemoveAt(pending.Count - 1);
            if (!seen.Add(key)) continue;
            var blob = origin(key);
            if (blob is null || blob.Length < 32) continue;
            var parent = (IasResourceTypes.Material, BinaryPrimitives.ReadUInt64LittleEndian(blob.AsSpan(24)));
            if (origin(parent) is not null)
            {
                requested.Add(parent);
                pending.Add(parent);
            }
            else if (parent.Item2 == BasicPlusParentId)
            {
                requested.Add(parent);
            }
            if (blob.Length < 136) continue;
            var count = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(64));
            if (count > 4096 || 136 + 12L * count > blob.Length) continue;
            for (var index = 0; index < count; index++)
            {
                var id = BinaryPrimitives.ReadUInt64LittleEndian(blob.AsSpan(136 + 4 * (int)count + 8 * index));
                var texture = (IasResourceTypes.Texture, id);
                if (origin(texture) is not null) requested.Add(texture);
            }
        }
    }
}
