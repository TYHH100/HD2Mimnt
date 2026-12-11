using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>IAS 2.0 产物身份：UUIDv5、私有 Unit/Bones ID、清单标题与装备 package 依赖表。</summary>
public static class Ias2Identity
{
    public static readonly Guid UrlNamespace = new("6ba7b811-9dad-11d1-80b4-00c04fd430c8");

    public static Guid Uuid5(Guid space, string name)
    {
        // 必须用 RFC 4122 大端字节序：Python uuid.NAMESPACE_URL.bytes 就是大端，
        // Guid 自带的 ToByteArray() 会把前三段倒序，哈希结果完全不同。
        var spaceBytes = space.ToByteArray(bigEndian: true);
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var buffer = new byte[16 + nameBytes.Length];
        spaceBytes.CopyTo(buffer, 0);
        nameBytes.CopyTo(buffer, 16);
        var hash = SHA1.HashData(buffer);
        Span<byte> result = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(result);
        result[6] = (byte)((result[6] & 0x0F) | 0x50);
        result[8] = (byte)((result[8] & 0x3F) | 0x80);
        return new Guid(result, bigEndian: true);
    }

    public static string Hex(Guid value) => value.ToString("N");

    /// <summary>上游 patch_title：名称末尾是 patch/配置文件时只保留主体，再统一追加 “ Patch”。</summary>
    public static string PatchTitle(string name)
    {
        var title = (name ?? string.Empty).Trim();
        while (title.Length > 0)
        {
            var baseName = System.Text.RegularExpressions.Regex.Replace(title, "(?<![a-zA-Z0-9])patch$", "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            baseName = baseName.TrimEnd(' ', '_', '·', '-');
            if (baseName == title) return title + " Patch";
            title = baseName;
        }
        return "未命名模型 Patch";
    }

    /// <summary>装备 package 的资源体：16 字节头 + 若干 (类型, 资源) 对。</summary>
    public static IReadOnlyList<(ulong Type, ulong Id)> ReadPairs(ReadOnlySpan<byte> body)
    {
        if (body.Length < 16 || (body.Length - 16) % 16 != 0)
            throw new InvalidDataException("装备依赖表长度错误。");
        var count = BinaryPrimitives.ReadUInt32LittleEndian(body[8..]);
        if (16L + (long)count * 16 != body.Length)
            throw new InvalidDataException("装备依赖表条数与长度不符。");
        var result = new List<(ulong, ulong)>((int)count);
        for (var index = 0; index < count; index++)
        {
            var offset = 16 + index * 16;
            result.Add((BinaryPrimitives.ReadUInt64LittleEndian(body[offset..]),
                BinaryPrimitives.ReadUInt64LittleEndian(body[(offset + 8)..])));
        }
        return result;
    }

    public static byte[] WritePairs(ReadOnlySpan<byte> header, IEnumerable<(ulong Type, ulong Id)> pairs)
    {
        var items = pairs.Distinct().OrderBy(pair => pair.Type).ThenBy(pair => pair.Id).ToList();
        if (header.Length < 16) throw new InvalidDataException("装备依赖表头不完整。");
        var result = new byte[16 + items.Count * 16];
        header[..8].CopyTo(result);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8), (uint)items.Count);
        header.Slice(12, 4).CopyTo(result.AsSpan(12));
        for (var index = 0; index < items.Count; index++)
        {
            var offset = 16 + index * 16;
            BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(offset), items[index].Type);
            BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(offset + 8), items[index].Id);
        }
        return result;
    }

    /// <summary>
    /// 上游 make_bones：用 Unit 自身节点表补一份 Bones 资源；rig 槽位只用于核对模型与骨架一致。
    /// </summary>
    public static byte[] MakeBones(byte[] unit, IReadOnlyList<(string Name, int Slot)> rows, ulong uid,
        IReadOnlyDictionary<uint, string> known)
    {
        if (unit.Length < 56) throw new InvalidDataException("模型 Unit 头不完整。");
        var transform = BinaryPrimitives.ReadUInt32LittleEndian(unit.AsSpan(52));
        if (transform + 4 > unit.Length) throw new InvalidDataException("模型 Unit 节点表越界。");
        var count = BinaryPrimitives.ReadUInt32LittleEndian(unit.AsSpan((int)transform));
        var hashOffset = transform + 16 + 132UL * count;
        if (hashOffset + 4UL * count > (ulong)unit.Length)
            throw new InvalidDataException("模型 Unit 节点哈希表越界。");
        var hashes = new uint[count];
        for (var index = 0; index < count; index++)
            hashes[index] = BinaryPrimitives.ReadUInt32LittleEndian(unit.AsSpan((int)hashOffset + index * 4));
        foreach (var (name, slot) in rows)
        {
            if (slot < 0 || slot >= count || hashes[slot] != IasHash.Murmur32(name))
                throw new InvalidDataException($"模型和 IAS 骨架不匹配：{uid:x16} / {name} / 槽位 {slot}");
        }
        var names = new List<string>();
        foreach (var hash in hashes)
            if (known.TryGetValue(hash, out var name)) names.Add(name);

        using var output = new MemoryStream();
        Span<byte> header = stackalloc byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)names.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], 6);
        var weights = new[] { .25f, .15f, .07f, .04f, .02f, .01f };
        for (var index = 0; index < weights.Length; index++)
            BinaryPrimitives.WriteSingleLittleEndian(header[(8 + index * 4)..], weights[index]);
        output.Write(header);
        foreach (var name in names)
        {
            Span<byte> hash = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(hash, IasHash.Murmur32(name));
            output.Write(hash);
        }
        for (var index = 0; index < 6; index++)
        {
            Span<byte> value = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(value, (uint)names.Count);
            output.Write(value);
        }
        foreach (var name in names)
        {
            output.Write(Encoding.UTF8.GetBytes(name));
            output.WriteByte(0);
        }
        return output.ToArray();
    }
}
