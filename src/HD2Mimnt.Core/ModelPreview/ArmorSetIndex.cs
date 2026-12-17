using System.Buffers.Binary;

namespace HD2Mimnt.Core.ModelPreview;

/// <summary>Customization kit category stored in <c>generated_customization_armor_sets.dl_bin</c>.</summary>
public enum ArmorKitType
{
    Unknown = -1,
    Armor = 0,
    Helmet = 1,
    Cape = 2
}

/// <summary>
/// One <c>HelldiverCustomizationKit</c> record from the filediver data library index.
/// The record itself only carries string hashes; display names are resolved from the
/// online archive name table instead of being embedded in the application.
/// </summary>
public sealed class ArmorSetDefinition
{
    public required ulong ArchiveHash { get; init; }
    public ArmorKitType Type { get; init; } = ArmorKitType.Unknown;
    public uint NameCasedHash { get; init; }
    public uint NameUpperHash { get; init; }
    public uint DescriptionHash { get; init; }
    /// <summary>Unit path hashes (matching preview mesh <c>UnitId</c>) that belong to this kit.</summary>
    public IReadOnlyList<ulong> UnitIds { get; init; } = [];
}

/// <summary>
/// Parsed armor set index plus the Unit → archive lookup used by model preview.
/// A shared Unit can belong to many kits (for example the common undergarment body),
/// so the lookup keeps every archive hash that references it.
/// </summary>
public sealed class ArmorSetIndex
{
    private readonly Dictionary<ulong, IReadOnlyList<ulong>> _archivesByUnit;

    public static ArmorSetIndex Empty { get; } = new([]);

    public IReadOnlyList<ArmorSetDefinition> Sets { get; }

    /// <summary>Number of distinct Units referenced by at least one kit.</summary>
    public int UnitCount => _archivesByUnit.Count;

    public ArmorSetIndex(IReadOnlyList<ArmorSetDefinition> sets)
    {
        ArgumentNullException.ThrowIfNull(sets);
        Sets = sets;
        var lookup = new Dictionary<ulong, List<ulong>>();
        var seen = new Dictionary<ulong, HashSet<ulong>>();
        foreach (var set in sets)
        {
            foreach (var unitId in set.UnitIds)
            {
                if (!lookup.TryGetValue(unitId, out var archives))
                {
                    archives = [];
                    lookup[unitId] = archives;
                    seen[unitId] = [];
                }
                if (seen[unitId].Add(set.ArchiveHash))
                    archives.Add(set.ArchiveHash);
            }
        }
        _archivesByUnit = new Dictionary<ulong, IReadOnlyList<ulong>>(lookup.Count);
        foreach (var (unitId, archives) in lookup)
            _archivesByUnit[unitId] = archives.ToArray();
    }

    public bool TryGetArchives(ulong unitId, out IReadOnlyList<ulong> archives)
    {
        if (_archivesByUnit.TryGetValue(unitId, out var found))
        {
            archives = found;
            return true;
        }
        archives = [];
        return false;
    }
}

/// <summary>
/// Parser for the decrypted <c>generated_customization_armor_sets.dl_bin</c> file
/// (filediver data library format). The layout is validated defensively because the
/// file is downloaded at runtime.
/// </summary>
public static class ArmorSetIndexParser
{
    /// <summary>FNV/sum hash of "HelldiverCustomizationKit" used as the subdata type tag.</summary>
    public const uint KitTypeId = 0xd9a55aa0;
    public const uint SupportedVersion = 1;
    public const int MaxSets = 100_000;
    private const int HeaderSize = 24;
    private const int KitSize = 64;
    private const int BodySize = 24;
    private const int PieceSize = 112;
    private const int MaxBodies = 64;
    private const int MaxPiecesPerBody = 10_000;
    private static ReadOnlySpan<byte> Magic => "LDLD"u8;

    public static ArmorSetIndex Parse(ReadOnlySpan<byte> data)
        => TryParse(data, out var index, out var error) ? index! : throw new InvalidDataException(error);

    public static bool TryParse(ReadOnlySpan<byte> data, out ArmorSetIndex? index, out string? error)
    {
        try
        {
            index = ParseCore(data);
            error = null;
            return true;
        }
        catch (InvalidDataException ex)
        {
            index = null;
            error = ex.Message;
            return false;
        }
    }

    private static ArmorSetIndex ParseCore(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4)
            throw new InvalidDataException("护甲套装索引被截断。");
        var count = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (count == 0 || count > MaxSets)
            throw new InvalidDataException($"护甲套装数量无效：{count}。");
        if (4L + (long)count * HeaderSize > data.Length)
            throw new InvalidDataException("护甲套装索引被截断。");

        var sets = new List<ArmorSetDefinition>((int)count);
        long position = 4;
        for (var index = 0; index < (int)count; index++)
        {
            var header = Slice(data, position, HeaderSize, "护甲套装头");
            if (!header[..4].SequenceEqual(Magic))
                throw new InvalidDataException($"第 {index} 条护甲套装的魔数无效。");
            var version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            if (version != SupportedVersion)
                throw new InvalidDataException($"第 {index} 条护甲套装的版本不受支持：{version}。");
            var typeId = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
            if (typeId != KitTypeId)
                throw new InvalidDataException($"第 {index} 条护甲套装的类型标记无效。");
            var size = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
            if (size < KitSize)
                throw new InvalidDataException($"第 {index} 条护甲套装载荷过小。");

            var baseOffset = position + HeaderSize;
            if (size > data.Length - baseOffset)
                throw new InvalidDataException($"第 {index} 条护甲套装载荷被截断。");
            var itemEnd = baseOffset + size;
            var kit = Slice(data, baseOffset, KitSize, "护甲套装载荷");

            var archive = BinaryPrimitives.ReadUInt64LittleEndian(kit[32..]);
            var kitTypeValue = BinaryPrimitives.ReadUInt32LittleEndian(kit[40..]);
            var nameUpper = BinaryPrimitives.ReadUInt32LittleEndian(kit[12..]);
            var nameCased = BinaryPrimitives.ReadUInt32LittleEndian(kit[16..]);
            var description = BinaryPrimitives.ReadUInt32LittleEndian(kit[20..]);
            var bodyArrayOffset = BinaryPrimitives.ReadInt64LittleEndian(kit[48..]);
            var bodyArrayCount = BinaryPrimitives.ReadUInt64LittleEndian(kit[56..]);

            var units = new List<ulong>();
            if (bodyArrayOffset >= 0 && bodyArrayCount > 0)
            {
                if (bodyArrayCount > MaxBodies)
                    throw new InvalidDataException($"第 {index} 条护甲套装的体型数组过大。");
                var bodyStart = ResolveArrayStart(baseOffset, size, bodyArrayOffset, bodyArrayCount, BodySize, index, "体型");
                for (var bodyIndex = 0; bodyIndex < (int)bodyArrayCount; bodyIndex++)
                {
                    var body = Slice(data, bodyStart + (long)bodyIndex * BodySize, BodySize, "护甲体型");
                    var piecesOffset = BinaryPrimitives.ReadInt64LittleEndian(body[8..]);
                    var piecesCount = BinaryPrimitives.ReadUInt64LittleEndian(body[16..]);
                    if (piecesOffset < 0 || piecesCount == 0) continue;
                    if (piecesCount > MaxPiecesPerBody)
                        throw new InvalidDataException($"第 {index} 条护甲套装的部件数组过大。");
                    var pieceStart = ResolveArrayStart(baseOffset, size, piecesOffset, piecesCount, PieceSize, index, "部件");
                    for (var pieceIndex = 0; pieceIndex < (int)piecesCount; pieceIndex++)
                    {
                        var unitId = BinaryPrimitives.ReadUInt64LittleEndian(
                            Slice(data, pieceStart + (long)pieceIndex * PieceSize, 8, "护甲部件"));
                        // 空槽位用全零路径占位，不属于任何真实 Unit。
                        if (unitId != 0) units.Add(unitId);
                    }
                }
            }

            sets.Add(new ArmorSetDefinition
            {
                ArchiveHash = archive,
                Type = Enum.IsDefined(typeof(ArmorKitType), (int)kitTypeValue)
                    ? (ArmorKitType)kitTypeValue
                    : ArmorKitType.Unknown,
                NameCasedHash = nameCased,
                NameUpperHash = nameUpper,
                DescriptionHash = description,
                UnitIds = Deduplicate(units)
            });
            position = itemEnd;
        }

        return new ArmorSetIndex(sets);
    }

    private static long ResolveArrayStart(long baseOffset, uint itemSize, long arrayOffset,
        ulong count, int elementSize, int index, string what)
    {
        if (arrayOffset < 0 || arrayOffset > itemSize)
            throw new InvalidDataException($"第 {index} 条护甲套装的{what}数组偏移越界。");
        var remaining = (ulong)(itemSize - arrayOffset);
        if (count > remaining / (ulong)elementSize)
            throw new InvalidDataException($"第 {index} 条护甲套装的{what}数组越界。");
        return baseOffset + arrayOffset;
    }

    private static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> data, long offset, int length, string what)
    {
        if (offset < 0 || offset > data.Length - length)
            throw new InvalidDataException($"护甲套装索引中的{what}被截断。");
        return data.Slice((int)offset, length);
    }

    private static IReadOnlyList<ulong> Deduplicate(List<ulong> values)
    {
        if (values.Count <= 1) return values.ToArray();
        var seen = new HashSet<ulong>();
        var result = new List<ulong>(values.Count);
        foreach (var value in values)
            if (seen.Add(value)) result.Add(value);
        return result.ToArray();
    }
}
