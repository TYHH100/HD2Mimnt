using System;
using System.Buffers.Binary;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

public sealed record Ias2Skeleton(uint[] Hashes, double[][] Worlds, int[] Parents);

public sealed record Ias2Operation(string Parent, double[] ParentRotation, double[] JointRotation);

/// <summary>一行驱动配置：节点序号从 1 开始；Basis 为空时使用操作表序号。</summary>
public sealed record Ias2ProfileRow(int Node, string Name, int Operation, double[]? Basis = null);

/// <summary>
/// 原版装备骨架 → 作者模型的绑定换算。与上游 ordinary.profile 一致：
/// 用原版静止姿态求基变换，锚点写 12 个浮点矩阵，其余节点写操作表。
/// </summary>
public static class Ias2Retarget
{
    public static Ias2Skeleton Skeleton(byte[] unit, int? offset = null)
    {
        var transform = offset ?? (int)BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(unit, 52, 4));
        if (transform + 4 > unit.Length) throw new InvalidDataException("模型 Unit 节点表越界。");
        var count = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(unit, transform, 4));
        var start = transform + 16;
        if (start + 132L * count > unit.Length) throw new InvalidDataException("模型 Unit 节点表越界。");
        var hashes = new uint[count];
        var hashOffset = start + 132 * count;
        for (var index = 0; index < count; index++)
            hashes[index] = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(unit, (int)(hashOffset + index * 4), 4));
        var worlds = new double[count][];
        var worldOffset = start + 64 * count;
        for (var index = 0; index < count; index++)
        {
            var matrix = new double[16];
            for (var value = 0; value < 16; value++)
                matrix[value] = BinaryPrimitives.ReadSingleLittleEndian(new ReadOnlySpan<byte>(unit, (int)(worldOffset + index * 64 + value * 4), 4));
            worlds[index] = matrix;
        }
        var parents = new int[count];
        var parentOffset = start + 128 * count;
        for (var index = 0; index < count; index++)
            parents[index] = BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(unit, (int)(parentOffset + index * 4 + 2), 2));
        return new Ias2Skeleton(hashes, worlds, parents);
    }

    /// <summary>上游 stock_frames：只保留能走到 root 的标准节点，用原版世界矩阵作参考。</summary>
    public static Dictionary<uint, double[]> StockFrames(byte[] original, IReadOnlyDictionary<uint, string> known)
    {
        var skeleton = Skeleton(original);
        var source = new Dictionary<uint, double[]>();
        for (var index = 0; index < skeleton.Hashes.Length; index++)
        {
            var hash = skeleton.Hashes[index];
            var current = index;
            var visited = new HashSet<int>();
            while (current >= 0 && current < skeleton.Hashes.Length && visited.Add(current))
            {
                if (known.TryGetValue(skeleton.Hashes[current], out var name) && name == "root")
                {
                    if (known.ContainsKey(hash)) source[hash] = Transpose(skeleton.Worlds[index]);
                    break;
                }
                current = skeleton.Parents[current];
            }
        }
        return source;
    }

    /// <summary>作者绑定与原版不一致时，尝试同槽位的其他体型；只有关节全部吻合才替换。</summary>
    public static Dictionary<uint, double[]> MatchedReference(Dictionary<uint, double[]> authored,
        Dictionary<uint, double[]> source, IEnumerable<Dictionary<uint, double[]>> alternatives,
        IReadOnlyDictionary<uint, string> known)
    {
        var joints = source.Keys.Intersect(authored.Keys)
            .Where(hash => !known.TryGetValue(hash, out var name) || !name.EndsWith("_culling", StringComparison.Ordinal))
            .ToList();
        if (joints.Count == 0 || Matches(source)) return source;
        foreach (var candidate in alternatives)
        {
            if (!Matches(candidate)) continue;
            var merged = new Dictionary<uint, double[]>();
            foreach (var (hash, frame) in source)
                merged[hash] = candidate.TryGetValue(hash, out var value) ? value : frame;
            return merged;
        }
        return source;

        bool Matches(Dictionary<uint, double[]> frames)
            => joints.All(hash => frames.TryGetValue(hash, out var frame) && AllClose(frame, authored[hash]));
    }

    public static IReadOnlyList<Ias2ProfileRow> Profile(byte[] unit, Dictionary<uint, double[]> source,
        IReadOnlyDictionary<uint, string> known, List<Ias2Operation> operations,
        Dictionary<string, int> operationIds, IEnumerable<Dictionary<uint, double[]>> alternatives)
    {
        var skeleton = Skeleton(unit);
        var authored = new Dictionary<uint, double[]>();
        for (var index = 0; index < skeleton.Hashes.Length; index++)
            authored[skeleton.Hashes[index]] = Transpose(skeleton.Worlds[index]);
        source = MatchedReference(authored, source, alternatives, known);
        var basis = new Dictionary<uint, double[]>();
        for (var index = 0; index < skeleton.Hashes.Length; index++)
        {
            var hash = skeleton.Hashes[index];
            if (!source.TryGetValue(hash, out var reference)) continue;
            if (!basis.TryAdd(hash, Solve(reference, Transpose(skeleton.Worlds[index]))))
                throw new InvalidDataException("模型含重名的标准骨骼，需要配套 IAS 骨骼包：" + known[hash]);
        }
        var rows = new List<Ias2ProfileRow>();
        for (var index = 0; index < skeleton.Hashes.Length; index++)
        {
            var hash = skeleton.Hashes[index];
            if (!basis.TryGetValue(hash, out var value)) continue;
            var parentHash = skeleton.Parents[index] < skeleton.Hashes.Length
                ? skeleton.Hashes[skeleton.Parents[index]]
                : 0;
            var parentKnown = skeleton.Parents[index] < skeleton.Hashes.Length && basis.ContainsKey(parentHash);
            var name = known.TryGetValue(hash, out var bone) ? bone : $"{hash:x8}";
            if (!parentKnown || name is "root" or "boss")
            {
                rows.Add(new Ias2ProfileRow(index + 1, name, 0, FlattenTransposed3x4(value)));
                continue;
            }
            var parentName = known.TryGetValue(parentHash, out var parent) ? parent : $"{parentHash:x8}";
            var operation = new Ias2Operation(parentName,
                Quaternion(Transpose3(basis[parentHash])), Quaternion(TopLeft3(value)));
            var signature = name + "|" + string.Join(",", operation.ParentRotation.Concat(operation.JointRotation)
                .Select(number => number.ToString("R", System.Globalization.CultureInfo.InvariantCulture)));
            if (!operationIds.TryGetValue(signature, out var operationId))
            {
                operations.Add(operation);
                operationId = operations.Count;
                operationIds[signature] = operationId;
            }
            rows.Add(new Ias2ProfileRow(index + 1, name, operationId));
        }
        if (rows.Count == 0)
            throw new InvalidDataException("无法从原装备匹配模型骨骼，请选择配套 IAS 骨骼包。");
        return rows;
    }

    public static double[] Transpose(double[] matrix)
    {
        var result = new double[16];
        for (var row = 0; row < 4; row++)
        for (var column = 0; column < 4; column++)
            result[row * 4 + column] = matrix[column * 4 + row];
        return result;
    }

    public static double[] TopLeft3(double[] matrix)
    {
        var result = new double[9];
        for (var row = 0; row < 3; row++)
        for (var column = 0; column < 3; column++)
            result[row * 3 + column] = matrix[row * 4 + column];
        return result;
    }

    public static double[] Transpose3(double[] matrix)
    {
        var result = new double[9];
        for (var row = 0; row < 3; row++)
        for (var column = 0; column < 3; column++)
            result[row * 3 + column] = matrix[column * 4 + row];
        return result;
    }

    /// <summary>上游 flatten：先转置再取前三列，按行展开成 12 个浮点。</summary>
    public static double[] FlattenTransposed3x4(double[] matrix)
    {
        var result = new double[12];
        var index = 0;
        for (var row = 0; row < 4; row++)
        for (var column = 0; column < 3; column++)
            result[index++] = matrix[column * 4 + row];
        return result;
    }

    private static bool AllClose(double[] left, double[] right)
    {
        if (left.Length != right.Length) return false;
        for (var index = 0; index < left.Length; index++)
        {
            var difference = Math.Abs(left[index] - right[index]);
            if (difference > 2e-5 && difference > 2e-5 * Math.Abs(left[index])) return false;
        }
        return true;
    }

    /// <summary>4×4 线性方程组 A·X = B，按列做带主元的高斯消元。</summary>
    public static double[] Solve(double[] a, double[] b)
    {
        var result = new double[16];
        for (var column = 0; column < 4; column++)
        {
            var matrix = (double[])a.Clone();
            var vector = new double[4];
            for (var row = 0; row < 4; row++) vector[row] = b[row * 4 + column];
            var solution = SolveVector(matrix, vector);
            for (var row = 0; row < 4; row++) result[row * 4 + column] = solution[row];
        }
        return result;
    }

    private static double[] SolveVector(double[] matrix, double[] vector)
    {
        for (var pivot = 0; pivot < 4; pivot++)
        {
            var best = pivot;
            for (var row = pivot + 1; row < 4; row++)
                if (Math.Abs(matrix[row * 4 + pivot]) > Math.Abs(matrix[best * 4 + pivot])) best = row;
            if (Math.Abs(matrix[best * 4 + pivot]) < 1e-12)
                throw new InvalidDataException("模型绑定矩阵不可逆，无法生成驱动配置。");
            if (best != pivot)
            {
                for (var column = 0; column < 4; column++)
                    (matrix[pivot * 4 + column], matrix[best * 4 + column]) =
                        (matrix[best * 4 + column], matrix[pivot * 4 + column]);
                (vector[pivot], vector[best]) = (vector[best], vector[pivot]);
            }
            var scale = matrix[pivot * 4 + pivot];
            for (var row = pivot + 1; row < 4; row++)
            {
                var factor = matrix[row * 4 + pivot] / scale;
                if (factor == 0) continue;
                for (var column = pivot; column < 4; column++)
                    matrix[row * 4 + column] -= factor * matrix[pivot * 4 + column];
                vector[row] -= factor * vector[pivot];
            }
        }
        var result = new double[4];
        for (var row = 3; row >= 0; row--)
        {
            var sum = vector[row];
            for (var column = row + 1; column < 4; column++) sum -= matrix[row * 4 + column] * result[column];
            result[row] = sum / matrix[row * 4 + row];
        }
        return result;
    }

    /// <summary>3×3 旋转矩阵转四元数；符号取 w≥0，与上游 eigen 方案等价。</summary>
    public static double[] Quaternion(double[] matrix)
    {
        var m00 = matrix[0];
        var m01 = matrix[1];
        var m02 = matrix[2];
        var m10 = matrix[3];
        var m11 = matrix[4];
        var m12 = matrix[5];
        var m20 = matrix[6];
        var m21 = matrix[7];
        var m22 = matrix[8];
        double x, y, z, w;
        var trace = m00 + m11 + m22;
        if (trace > 0)
        {
            var scale = Math.Sqrt(trace + 1.0) * 2;
            w = .25 * scale;
            x = (m21 - m12) / scale;
            y = (m02 - m20) / scale;
            z = (m10 - m01) / scale;
        }
        else if (m00 > m11 && m00 > m22)
        {
            var scale = Math.Sqrt(1.0 + m00 - m11 - m22) * 2;
            w = (m21 - m12) / scale;
            x = .25 * scale;
            y = (m01 + m10) / scale;
            z = (m02 + m20) / scale;
        }
        else if (m11 > m22)
        {
            var scale = Math.Sqrt(1.0 + m11 - m00 - m22) * 2;
            w = (m02 - m20) / scale;
            x = (m01 + m10) / scale;
            y = .25 * scale;
            z = (m12 + m21) / scale;
        }
        else
        {
            var scale = Math.Sqrt(1.0 + m22 - m00 - m11) * 2;
            w = (m10 - m01) / scale;
            x = (m02 + m20) / scale;
            y = (m12 + m21) / scale;
            z = .25 * scale;
        }
        var length = Math.Sqrt(x * x + y * y + z * z + w * w);
        if (length <= 0) return [0, 0, 0, 1];
        x /= length;
        y /= length;
        z /= length;
        w /= length;
        if (w < 0)
        {
            x = -x;
            y = -y;
            z = -z;
            w = -w;
        }
        return [Round(x), Round(y), Round(z), Round(w)];
    }

    private static double Round(double value) => Math.Round(value, 10, MidpointRounding.AwayFromZero);
}
