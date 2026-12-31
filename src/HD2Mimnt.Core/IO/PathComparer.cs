namespace HD2Mimnt.Core.IO;

/// <summary>
/// 按运行平台习惯比较文件系统路径：Windows 不区分大小写，Linux 区分大小写。
/// 仅用于路径（目录、文件全路径）的相等/包含/集合比较；协议名、扩展名、资源后缀等与文件系统无关的标识仍用自己的比较规则。
/// </summary>
public static class PathComparer
{
    /// <summary>用于 HashSet/Dictionary 等集合的路径比较器。</summary>
    public static StringComparer Comparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>用于 string.Equals/StartsWith 等方法的路径比较规则。</summary>
    public static StringComparison Comparison { get; } =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static new bool Equals(string? left, string? right) => string.Equals(left, right, Comparison);

    public static bool StartsWith(string value, string prefix) => value.StartsWith(prefix, Comparison);

    public static bool EndsWith(string value, string suffix) => value.EndsWith(suffix, Comparison);

    /// <summary>按当前平台大小写规则归一化用于缓存的键（Windows 转大写，Linux 保持原样）。</summary>
    public static string NormalizeKey(string path) => OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
}
