namespace HD2Mimnt.UI.ViewModels;

public sealed record VersionDiffLines(IReadOnlyList<DiffLineViewModel> Lines, bool Truncated, bool Approximate);

/// <summary>
/// 把当前版本（左）与所选版本（右）的文本按行对齐。
/// 先剥离两端公共行，仅对中间变更区做 LCS 对齐，相邻的删除块与新增块按行配对形成并排的“修改”行；
/// 未更改的长段只保留上下文并折叠中间内容，避免行数上限把文件后部的差异截掉；
/// 仅当中间变更区本身仍超过 LCS 预算时才退化为按行号并列。
/// </summary>
public static class VersionDiffBuilder
{
    public const int MaxRows = 800;
    private const int ContextLines = 3;
    private const long MaxLcsCells = 16_000_000;

    public static VersionDiffLines Build(string? current, string? selected)
    {
        var left = SplitLines(current);
        var right = SplitLines(selected);
        if (left.Length == 0 && right.Length == 0) return new(Array.Empty<DiffLineViewModel>(), false, false);
        if (left.Length == 0) return Finish(SingleSide(right, rightSide: true), false);
        if (right.Length == 0) return Finish(SingleSide(left, rightSide: false), false);

        var prefix = 0;
        var commonLimit = Math.Min(left.Length, right.Length);
        while (prefix < commonLimit && left[prefix] == right[prefix]) prefix++;

        var suffix = 0;
        while (suffix < commonLimit - prefix &&
               left[left.Length - 1 - suffix] == right[right.Length - 1 - suffix]) suffix++;

        var leftMiddle = left.AsSpan(prefix, left.Length - prefix - suffix).ToArray();
        var rightMiddle = right.AsSpan(prefix, right.Length - prefix - suffix).ToArray();
        var approximate = (long)leftMiddle.Length * rightMiddle.Length > MaxLcsCells;

        var rows = new List<DiffLineViewModel>(left.Length + right.Length);
        for (var i = 0; i < prefix; i++)
            rows.Add(new DiffLineViewModel((i + 1).ToString(), (i + 1).ToString(), left[i], right[i], false, false));

        rows.AddRange(approximate
            ? BuildByIndex(leftMiddle, rightMiddle, prefix)
            : BuildAligned(leftMiddle, rightMiddle, prefix));

        for (var i = 0; i < suffix; i++)
        {
            var leftIndex = left.Length - suffix + i;
            var rightIndex = right.Length - suffix + i;
            rows.Add(new DiffLineViewModel((leftIndex + 1).ToString(), (rightIndex + 1).ToString(),
                left[leftIndex], right[rightIndex], false, false));
        }

        return Finish(rows, approximate);
    }

    private static VersionDiffLines Finish(List<DiffLineViewModel> rows, bool approximate)
    {
        var folded = FoldContext(rows);
        var truncated = folded.Count > MaxRows;
        return new(truncated ? folded.Take(MaxRows).ToArray() : folded, truncated, approximate);
    }

    /// <summary>只保留变更块前后的上下文，把大段未更改内容折叠为省略行，保证差异本身不被行数上限截掉。</summary>
    private static List<DiffLineViewModel> FoldContext(List<DiffLineViewModel> rows)
    {
        var folded = new List<DiffLineViewModel>(Math.Min(rows.Count, MaxRows * 2));
        var index = 0;
        while (index < rows.Count)
        {
            if (rows[index].LeftChanged || rows[index].RightChanged)
            {
                folded.Add(rows[index++]);
                continue;
            }

            var start = index;
            while (index < rows.Count && !rows[index].LeftChanged && !rows[index].RightChanged) index++;
            var count = index - start;
            if (count <= ContextLines * 2 + 1)
            {
                for (var i = start; i < index; i++) folded.Add(rows[i]);
            }
            else
            {
                for (var i = start; i < start + ContextLines; i++) folded.Add(rows[i]);
                folded.Add(new DiffLineViewModel(null, null, "⋮", "⋮", false, false));
                for (var i = index - ContextLines; i < index; i++) folded.Add(rows[i]);
            }
        }
        return folded;
    }

    private static string[] SplitLines(string? text)
        => string.IsNullOrEmpty(text)
            ? Array.Empty<string>()
            : text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private static List<DiffLineViewModel> SingleSide(string[] lines, bool rightSide)
        => lines.Select((text, index) => rightSide
            ? new DiffLineViewModel(null, (index + 1).ToString(), "", text, false, true)
            : new DiffLineViewModel((index + 1).ToString(), null, text, "", true, false)).ToList();

    private static List<DiffLineViewModel> BuildByIndex(string[] left, string[] right, int lineOffset)
    {
        var rows = new List<DiffLineViewModel>(Math.Max(left.Length, right.Length));
        for (var index = 0; index < Math.Max(left.Length, right.Length); index++)
        {
            var hasLeft = index < left.Length;
            var hasRight = index < right.Length;
            var same = hasLeft && hasRight && left[index] == right[index];
            rows.Add(new DiffLineViewModel(hasLeft ? (lineOffset + index + 1).ToString() : null,
                hasRight ? (lineOffset + index + 1).ToString() : null,
                hasLeft ? left[index] : "", hasRight ? right[index] : "",
                hasLeft && !same, hasRight && !same));
        }
        return rows;
    }

    private static List<DiffLineViewModel> BuildAligned(string[] left, string[] right, int lineOffset)
    {
        var lcs = new int[left.Length + 1, right.Length + 1];
        for (var i = left.Length - 1; i >= 0; i--)
            for (var j = right.Length - 1; j >= 0; j--)
                lcs[i, j] = left[i] == right[j]
                    ? lcs[i + 1, j + 1] + 1
                    : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);

        var rows = new List<DiffLineViewModel>();
        var removed = new List<(int Number, string Text)>();
        var added = new List<(int Number, string Text)>();
        int x = 0, y = 0;
        while (x < left.Length || y < right.Length)
        {
            if (x < left.Length && y < right.Length && left[x] == right[y])
            {
                Flush();
                rows.Add(new DiffLineViewModel((lineOffset + x + 1).ToString(), (lineOffset + y + 1).ToString(), left[x], right[y], false, false));
                x++;
                y++;
            }
            else if (y < right.Length && (x == left.Length || lcs[x, y + 1] >= lcs[x + 1, y]))
            {
                added.Add((lineOffset + y + 1, right[y]));
                y++;
            }
            else
            {
                removed.Add((lineOffset + x + 1, left[x]));
                x++;
            }
        }
        Flush();
        return rows;

        void Flush()
        {
            for (var index = 0; index < Math.Max(removed.Count, added.Count); index++)
            {
                var hasLeft = index < removed.Count;
                var hasRight = index < added.Count;
                rows.Add(new DiffLineViewModel(
                    hasLeft ? removed[index].Number.ToString() : null,
                    hasRight ? added[index].Number.ToString() : null,
                    hasLeft ? removed[index].Text : "",
                    hasRight ? added[index].Text : "",
                    hasLeft, hasRight));
            }
            removed.Clear();
            added.Clear();
        }
    }
}
