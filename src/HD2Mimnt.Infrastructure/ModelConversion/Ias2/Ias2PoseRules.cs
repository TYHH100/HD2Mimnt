using System.Buffers.Binary;
using System.Text;
using HD2Mimnt.Core.ModelConversion;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>衣物姿态的一个输入：驱动骨、参考骨与父骨局部四元数（顺序 x,y,z,w）。</summary>
public sealed record Ias2PoseInput(string Driver, string Reference, double[] Quaternion);

/// <summary>
/// 衣物姿态的一条曲线：前两项是轴符号，第三项是轴序号（1..3），第四项是角点，
/// 之后按 V2 规则追加 kind 与切线/斜率。
/// </summary>
public sealed record Ias2PoseAxis(int SignX, int SignY, int AxisIndex, IReadOnlyList<double[]> Points,
    int? Kind, IReadOnlyList<double[]>? Extra)
{
    /// <summary>序列化成上游的紧凑数组。</summary>
    public IasValue ToValue()
    {
        var items = new List<IasValue>
        {
            IasValue.Of(SignX), IasValue.Of(SignY), IasValue.Of(AxisIndex),
            IasValue.Of(Points.Select(point => IasValue.Of(point.Select(IasValue.Of).ToList())).ToList())
        };
        if (Kind is { } kind) items.Add(IasValue.Of(kind));
        if (Extra is { } extra)
            items.Add(IasValue.Of(extra.Select(row => IasValue.Of(row.Select(IasValue.Of).ToList())).ToList()));
        return IasValue.Of(items);
    }
}

public sealed record Ias2PoseRule(IReadOnlyList<Ias2PoseInput> Inputs, IReadOnlyList<Ias2PoseAxis> Axes,
    int Mode, double Influence, int Version);

/// <summary>HD2POSE1/2 的只读视图。对应上游 model_profile.pose_rules。</summary>
public static class Ias2PoseRules
{
    public const int HeaderSize = 120;

    /// <summary>
    /// 上游 <c>pose_rules(blob, rigs)</c>：姿态文件里的骨索引指向**文件头自己声明的 unit**，
    /// canonical 姿态文件索引的是 canonical 骨架，不是模型私有 unit 的骨架。
    /// 用错骨表会把驱动骨当成目标骨，得出"目标不是自定义骨"的假错误。
    /// </summary>
    public static IReadOnlyDictionary<string, Ias2PoseRule> Read(byte[] blob,
        IReadOnlyDictionary<string, IReadOnlyList<Ias2RigRow>> rigs)
    {
        if (blob.Length < HeaderSize) throw new InvalidDataException("衣物姿态文件短于文件头。");
        var unit = BinaryPrimitives.ReadUInt64LittleEndian(blob.AsSpan(32));
        var key = $"{unit:x16}";
        if (!rigs.TryGetValue(key, out var rows) || rows.Count == 0)
            throw new InvalidDataException("衣物姿态引用的骨架表不存在：" + key);
        return Read(blob, rows);
    }

    public static IReadOnlyDictionary<string, Ias2PoseRule> Read(byte[] blob, IReadOnlyList<Ias2RigRow> rows)
    {
        if (blob.Length < HeaderSize) throw new InvalidDataException("衣物姿态文件短于文件头。");
        var header = new ReadOnlySpan<byte>(blob, 0, HeaderSize);
        var version = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
        if (!(header[..8].SequenceEqual("HD2POSE1"u8) && version == 1)
            && !(header[..8].SequenceEqual("HD2POSE2"u8) && version == 2))
            throw new InvalidDataException("衣物姿态资源标识或版本不受支持。");
        if (headerSize != HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(header[16..]) != (uint)blob.Length)
            throw new InvalidDataException("衣物姿态资源长度与文件头不符。");
        if (IasBinary.Crc32(blob.AsSpan(HeaderSize)) != BinaryPrimitives.ReadUInt32LittleEndian(header[20..]))
            throw new InvalidDataException("衣物姿态资源 CRC32 不匹配。");
        var count = BinaryPrimitives.ReadUInt32LittleEndian(header[24..]);
        var names = rows.Select(row => row.Name).ToList();
        var rules = new Dictionary<string, Ias2PoseRule>(StringComparer.Ordinal);
        var offset = HeaderSize;
        for (var index = 0; index < count; index++)
        {
            var rule = Slice(blob, offset, 60);
            var primary = (int)BinaryPrimitives.ReadUInt32LittleEndian(rule);
            var target = (int)BinaryPrimitives.ReadUInt32LittleEndian(rule[4..]);
            var secondary = (int)BinaryPrimitives.ReadUInt32LittleEndian(rule[8..]);
            // wire 顺序是 (src, target, secondary_src, primary_ref, secondary_ref, mode, influence)：
            // 主输入的参考骨在 +12，次输入的参考骨在 +16，两者不能互换。
            var reference = BinaryPrimitives.ReadInt32LittleEndian(rule[12..]);
            var secondaryReference = BinaryPrimitives.ReadInt32LittleEndian(rule[16..]);
            var mode = (int)BinaryPrimitives.ReadUInt32LittleEndian(rule[20..]);
            var influence = (double)BinaryPrimitives.ReadSingleLittleEndian(rule[24..]);
            var first = IasBinary.ReadFloats(rule, 28, 4);
            var second = IasBinary.ReadFloats(rule, 44, 4);
            offset += 60;
            var inputs = new List<Ias2PoseInput>
            {
                new(Name(names, primary), Name(names, reference), Reorder(first))
            };
            if (mode != 0) inputs.Add(new(Name(names, secondary), Name(names, secondaryReference), Reorder(second)));

            var chainVersion = 1;
            var targets = new List<(int Index, double Weight)> { (target, 1.0) };
            if (version == 2)
            {
                var extra = Slice(blob, offset, 8);
                chainVersion = (int)BinaryPrimitives.ReadUInt32LittleEndian(extra);
                var entries = (int)BinaryPrimitives.ReadUInt32LittleEndian(extra[4..]);
                offset += 8;
                var table = Slice(blob, offset, entries * 8);
                for (var entry = 0; entry < entries; entry++)
                {
                    var node = (int)BinaryPrimitives.ReadUInt32LittleEndian(table[(entry * 8)..]);
                    var weight = (double)BinaryPrimitives.ReadSingleLittleEndian(table[(entry * 8 + 4)..]);
                    targets.Add((node, weight));
                }
                offset += entries * 8;
            }

            var axes = new List<Ias2PoseAxis>(3);
            for (var axis = 0; axis < 3; axis++)
            {
                var config = Slice(blob, offset, 16);
                var flags = BinaryPrimitives.ReadUInt32LittleEndian(config);
                var channel = (int)BinaryPrimitives.ReadUInt32LittleEndian(config[4..]);
                var points = (int)BinaryPrimitives.ReadUInt32LittleEndian(config[8..]);
                var kind = (int)BinaryPrimitives.ReadUInt32LittleEndian(config[12..]);
                offset += 16;
                var table = Slice(blob, offset, points * 16);
                var rowsOfPoints = new List<double[]>(points);
                for (var point = 0; point < points; point++)
                    rowsOfPoints.Add(IasBinary.ReadFloats(table, point * 16, 4));
                offset += points * 16;
                IReadOnlyList<double[]>? extraRows = null;
                int? extraKind = null;
                if (version == 2 && chainVersion == 2)
                {
                    extraKind = kind;
                    if (kind == 2) extraRows = Pchip(rowsOfPoints);
                    if (kind == 3)
                    {
                        var tangents = Slice(blob, offset, points * 12);
                        var list = new List<double[]>(points);
                        for (var point = 0; point < points; point++)
                            list.Add(IasBinary.ReadFloats(tangents, point * 12, 3));
                        offset += points * 12;
                        extraRows = list;
                    }
                }
                axes.Add(new Ias2PoseAxis((flags & 1) != 0 ? -1 : 1, (flags & 2) != 0 ? -1 : 1, channel + 1,
                    rowsOfPoints, extraKind, extraRows));
            }

            foreach (var (node, weight) in targets)
            {
                if (node < 0 || node >= names.Count)
                    throw new InvalidDataException("衣物姿态的目标骨索引越界。");
                var name = names[node];
                var value = influence * weight;
                rules[name] = new Ias2PoseRule(inputs, axes, mode, value, chainVersion == 2 ? 2 : 1);
            }
        }
        if (offset != blob.Length) throw new InvalidDataException("衣物姿态资源长度错误。");
        return rules;
    }

    /// <summary>上游把 wire 里的 (q0,q1,q2,q3) 重排成 (q1,q2,q3,q0)。</summary>
    private static double[] Reorder(double[] value) => [value[1], value[2], value[3], value[0]];

    private static string Name(IReadOnlyList<string> names, int index)
        => index >= 0 && index < names.Count
            ? names[index]
            : throw new InvalidDataException("衣物姿态引用了不存在的骨：" + index);

    /// <summary>形状保持切线（PCHIP），用于 V2 的 kind=2 曲线。</summary>
    private static List<double[]> Pchip(IReadOnlyList<double[]> points)
    {
        if (points.Count < 2) throw new InvalidDataException("PCHIP 需要至少两个严格递增的输入角。");
        var widths = new double[points.Count - 1];
        for (var index = 0; index < widths.Length; index++)
        {
            widths[index] = points[index + 1][0] - points[index][0];
            if (widths[index] <= 0) throw new InvalidDataException("PCHIP 需要至少两个严格递增的输入角。");
        }
        var rows = new List<double[]>(points.Count);
        var components = new List<double[]>(4);
        for (var axis = 1; axis <= 3; axis++)
        {
            var slopes = new double[widths.Length];
            for (var index = 0; index < widths.Length; index++)
                slopes[index] = (points[index + 1][axis] - points[index][axis]) / widths[index];
            if (slopes.Length == 1)
            {
                components.Add([slopes[0], slopes[0]]);
                continue;
            }
            var values = new double[slopes.Length + 1];
            values[0] = Endpoint(widths[0], widths[1], slopes[0], slopes[1]);
            for (var index = 1; index < slopes.Length; index++)
            {
                var left = slopes[index - 1];
                var right = slopes[index];
                if (left * right <= 0)
                {
                    values[index] = 0;
                    continue;
                }
                var w1 = 2 * widths[index] + widths[index - 1];
                var w2 = widths[index] + 2 * widths[index - 1];
                values[index] = (w1 + w2) / (w1 / left + w2 / right);
            }
            values[^1] = Endpoint(widths[^1], widths[^2], slopes[^1], slopes[^2]);
            components.Add(values);
        }
        for (var point = 0; point < points.Count; point++)
            rows.Add([components[0][point], components[1][point], components[2][point]]);
        return rows;

        static double Endpoint(double h0, double h1, double d0, double d1)
        {
            var value = ((2 * h0 + h1) * d0 - h0 * d1) / (h0 + h1);
            if (value * d0 <= 0) return 0;
            if (d0 * d1 < 0 && Math.Abs(value) > 3 * Math.Abs(d0)) return 3 * d0;
            return value;
        }
    }

    private static ReadOnlySpan<byte> Slice(byte[] blob, int offset, int size)
        => offset < 0 || size < 0 || offset + size > blob.Length
            ? throw new InvalidDataException("衣物姿态资源被截断。")
            : new ReadOnlySpan<byte>(blob, offset, size);

    internal static string Describe(byte[] blob) => Encoding.ASCII.GetString(blob, 0, 8);
}
