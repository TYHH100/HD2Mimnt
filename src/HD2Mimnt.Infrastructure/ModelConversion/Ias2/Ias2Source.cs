using System.Buffers.Binary;
using System.Text.RegularExpressions;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>一个 <c>&lt;归档ID&gt;.patch_N</c> 三件套及其解析后的资源。</summary>
public sealed record Ias2Group(
    string Archive,
    int Slot,
    string MainName,
    string? StreamName,
    string? GpuName,
    byte[] Toc,
    IasPayload Stream,
    IasPayload Gpu,
    IReadOnlyDictionary<(ulong Type, ulong Id), IasResource> Records,
    int Sequence = 0)
{
    public string Stem => Path.GetFileName(MainName);
}

/// <summary>
/// 读取作者模型包（管理器库里的文件夹）中的补丁三件套。
/// 只做格式校验和按需载荷视图，不重排、不合并作者文件。
/// </summary>
public sealed class Ias2Source : IDisposable
{
    private static readonly Regex GroupPattern = new(
        "([0-9a-f]{16})\\.patch_(\\d+)(\\.stream|\\.gpu_resources)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private Ias2Source(string root, IReadOnlyList<Ias2Group> groups, IReadOnlyList<string> notes)
    {
        Root = root;
        Groups = groups;
        Notes = notes;
    }

    public string Root { get; }

    public IReadOnlyList<Ias2Group> Groups { get; }

    /// <summary>读取阶段自动完成的兼容迁移记录，供调用方写进转换备注。</summary>
    public IReadOnlyList<string> Notes { get; }

    /// <param name="ordinaryStreamCompat">
    /// 普通 MOD 兼容读取：.stream 记录长度越界时按实际可读范围截断，而不是直接拒绝。
    /// 上游 <c>ordinary.py</c> 对普通替换路线开启，配对路线保持严格校验。
    /// </param>
    /// <param name="allowDuplicateSlots">
    /// 允许不同组件目录各自带同槽位补丁。管理器部署时会把它们顺序重编号成连续的
    /// <c>patch_0…patch_N</c>（游戏按槽序加载，高槽位覆盖低槽位），所以模块化外观的
    /// 每个部件都能有自己的 <c>patch_0</c>；这里保留扫描顺序交给上层按同样规则合并。
    /// </param>
    public static Ias2Source Open(string path, IReadOnlyList<string>? components, CancellationToken token,
        bool ordinaryStreamCompat = false, bool allowDuplicateSlots = false)
    {
        var root = Path.GetFullPath(path);
        if (!Directory.Exists(root))
            throw new InvalidOperationException("模型目录不存在：" + root);
        var folders = ResolveFolders(root, components);
        var groups = new List<Ias2Group>();
        var notes = new List<string>();
        var occupied = new Dictionary<(string Archive, int Slot), string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sequence = 0;
        foreach (var folder in folders)
        {
            token.ThrowIfCancellationRequested();
            var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Select(file => (Full: file, Name: Path.GetFileName(file)))
                .Where(file => GroupPattern.IsMatch(file.Name))
                .OrderBy(file => file.Name, StringComparer.Ordinal)
                .ToList();
            foreach (var (full, name) in files)
            {
                token.ThrowIfCancellationRequested();
                var match = GroupPattern.Match(name);
                if (match.Groups[3].Success) continue; // 边车由主文件一并读取
                // 组件目录可能互相包含（既选父目录又选子目录），同一份文件只读一次。
                if (!seen.Add(Path.GetFullPath(full))) continue;
                var archive = match.Groups[1].Value.ToLowerInvariant();
                var slot = int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
                if (occupied.TryGetValue((archive, slot), out var previous) && !allowDuplicateSlots)
                    throw new InvalidDataException($"模型包内有两份同槽位补丁：{previous} / {name}。请分开转换。");
                occupied[(archive, slot)] = name;
                groups.Add(ReadGroup(full, archive, slot, notes, ordinaryStreamCompat, token) with
                {
                    Sequence = sequence++
                });
            }
        }
        if (groups.Count == 0)
            throw new InvalidOperationException("模型包内没有 .patch_N 三件套，无法转换。");
        return new Ias2Source(root, groups.OrderBy(group => group.MainName, StringComparer.Ordinal).ToList(), notes);
    }

    private static IReadOnlyList<string> ResolveFolders(string root, IReadOnlyList<string>? components)
    {
        if (components is not { Count: > 0 }) return [root];
        var result = new List<string>();
        foreach (var component in components)
        {
            var full = Path.GetFullPath(Path.Combine(root, component.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(full))
                throw new InvalidOperationException("模型组件目录无效：" + component);
            result.Add(full);
        }
        return result;
    }

    private static Ias2Group ReadGroup(string mainPath, string archive, int slot, List<string> notes,
        bool ordinaryStreamCompat, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var toc = File.ReadAllBytes(mainPath);
        if (toc.Length < IasArchive.HeaderSize)
            throw new InvalidDataException("补丁目录不完整：" + Path.GetFileName(mainPath));
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(toc);
        var typeCount = BinaryPrimitives.ReadUInt32LittleEndian(toc.AsSpan(4));
        var rowCount = BinaryPrimitives.ReadUInt32LittleEndian(toc.AsSpan(8));
        if (magic != IasArchive.Magic || typeCount > 1024 || rowCount > 100_000)
            throw new InvalidDataException("补丁目录不完整：" + Path.GetFileName(mainPath));
        var dataStart = IasArchive.HeaderSize + (long)IasArchive.TypeRecordSize * typeCount
                        + (long)IasArchive.RowSize * rowCount;
        if (dataStart > toc.Length)
            throw new InvalidDataException("补丁目录越界：" + Path.GetFileName(mainPath));

        var declared = new Dictionary<ulong, uint>();
        for (var index = 0; index < typeCount; index++)
        {
            var offset = IasArchive.HeaderSize + IasArchive.TypeRecordSize * index;
            var kind = BinaryPrimitives.ReadUInt64LittleEndian(toc.AsSpan(offset + 8));
            var count = BinaryPrimitives.ReadUInt32LittleEndian(toc.AsSpan(offset + 16));
            if (!declared.TryAdd(kind, count))
                throw new InvalidDataException("补丁类型表重复：" + Path.GetFileName(mainPath));
        }

        var streamPath = mainPath + ".stream";
        var gpuPath = mainPath + ".gpu_resources";
        var stream = File.Exists(streamPath)
            ? IasPayload.From(streamPath, 0, new FileInfo(streamPath).Length)
            : IasPayload.Empty;
        var gpu = File.Exists(gpuPath)
            ? IasPayload.From(gpuPath, 0, new FileInfo(gpuPath).Length)
            : IasPayload.Empty;
        var rows = IasArchive.ReadRows(toc);
        var clipped = ordinaryStreamCompat ? ClipStream(rows, stream.Length) : null;
        var records = clipped is null
            ? new Dictionary<(ulong Type, ulong Id), IasResource>(IasArchive.ReadEntries(toc, gpu, stream))
            : ReadClipped(toc, rows, clipped, gpu, stream);
        if (clipped is { Count: > 0 })
            notes.Add($"{Path.GetFileName(mainPath)}：{clipped.Count} 条 .stream 记录长度越界，" +
                      $"已按实际可读范围读取（文件 {stream.Length} 字节）。");
        // 上游 read_group：旧版 Basic+ 材质在读取时就迁移到当前布局，
        // 主文件原地改写（新数据补零到原长度、行里只缩小 TocSize），贴图引用保持不变。
        var migrated = 0;
        foreach (var (key, row) in rows)
        {
            if (key.Type != IasResourceTypes.Material || row.StreamSize != 0 || row.GpuSize != 0) continue;
            var updated = Ias2MaterialPatches.UpgradeBasicPlus(records[key].Toc);
            if (updated is null) continue;
            var offset = (int)row.TocOffset;
            toc.AsSpan(offset, (int)row.TocSize).Clear();
            updated.CopyTo(toc, offset);
            var rowOffset = IasArchive.HeaderSize + IasArchive.TypeRecordSize * (int)typeCount + IasArchive.RowSize * (int)row.Index;
            BinaryPrimitives.WriteUInt32LittleEndian(toc.AsSpan(rowOffset + 56), (uint)updated.Length);
            records[key] = records[key] with { Toc = updated };
            migrated++;
        }
        if (migrated > 0) notes.Add($"{Path.GetFileName(mainPath)}：已把 {migrated} 个旧版 Basic+ 材质转换为当前布局。");
        // 上游 read_group 的目录校验：类型表不能重复、资源行不能重复，类型表里的计数必须与实际行数
        // 一致。作者工具偶尔会留下计数为 0 的空类型条目，那种条目不计入比较。
        if (rows.Count != rowCount)
            throw new InvalidDataException("补丁资源目录不完整或类型计数不符：" + Path.GetFileName(mainPath));
        var actual = records.Keys.GroupBy(key => key.Type).ToDictionary(group => group.Key, group => (uint)group.Count());
        if (declared.Any(pair => pair.Value != 0 && actual.GetValueOrDefault(pair.Key) != pair.Value))
            throw new InvalidDataException("补丁资源目录不完整或类型计数不符：" + Path.GetFileName(mainPath));
        foreach (var (key, resource) in records)
        {
            if (resource.Toc.Length > 0 && rows[key].TocOffset < (ulong)dataStart)
                throw new InvalidDataException(
                    $"补丁资源位于目录区：{Path.GetFileName(mainPath)} / {key.Type:x16}/{key.Id:x16}");
        }
        return new Ias2Group(archive, slot, mainPath, File.Exists(streamPath) ? streamPath : null,
            File.Exists(gpuPath) ? gpuPath : null, toc, stream, gpu, records);
    }

    /// <summary>
    /// 上游 <c>ordinary_stream_rows</c>：只恢复越界的 .stream 切片，不改写作者的目录表。
    /// 中间某条长度写错时按「到下一个有效起点」的实际可读范围截断，不能吞掉后面的资源。
    /// </summary>
    private static Dictionary<(ulong Type, ulong Id), uint>? ClipStream(
        IReadOnlyDictionary<(ulong Type, ulong Id), IasArchiveRow> rows, long streamLength)
    {
        var overflow = rows.Where(pair => pair.Value.StreamSize > 0
                                          && pair.Value.StreamOffset + pair.Value.StreamSize > (ulong)streamLength)
            .Select(pair => pair.Key).ToList();
        if (overflow.Count == 0) return null;
        var starts = rows.Values
            .Where(row => row.StreamSize > 0 && row.StreamOffset < (ulong)streamLength)
            .Select(row => row.StreamOffset).Distinct().OrderBy(value => value).ToList();
        var ends = new Dictionary<ulong, ulong>();
        for (var index = 0; index < starts.Count; index++)
            ends[starts[index]] = index + 1 < starts.Count ? starts[index + 1] : (ulong)streamLength;
        var result = new Dictionary<(ulong Type, ulong Id), uint>();
        foreach (var key in overflow)
        {
            var row = rows[key];
            result[key] = ends.TryGetValue(row.StreamOffset, out var end) && end > row.StreamOffset
                ? (uint)(end - row.StreamOffset)
                : 0u;
        }
        return result;
    }

    private static Dictionary<(ulong Type, ulong Id), IasResource> ReadClipped(byte[] toc,
        IReadOnlyDictionary<(ulong Type, ulong Id), IasArchiveRow> rows,
        IReadOnlyDictionary<(ulong Type, ulong Id), uint> clipped, IasPayload gpu, IasPayload stream)
    {
        var result = new Dictionary<(ulong Type, ulong Id), IasResource>(rows.Count);
        foreach (var (key, row) in rows)
        {
            var streamSize = clipped.TryGetValue(key, out var size) ? size : row.StreamSize;
            result[key] = new IasResource(
                row.TocSize == 0 ? [] : toc.AsSpan((int)row.TocOffset, (int)row.TocSize).ToArray(),
                row.GpuSize == 0 ? IasPayload.Empty : gpu.Slice((long)row.GpuOffset, row.GpuSize),
                streamSize == 0 ? IasPayload.Empty : stream.Slice((long)row.StreamOffset, streamSize),
                [(int)row.Meta0, (int)row.Meta1, (int)row.Meta2, (int)row.Meta3]);
        }
        return result;
    }

    public void Dispose()
    {
    }
}
