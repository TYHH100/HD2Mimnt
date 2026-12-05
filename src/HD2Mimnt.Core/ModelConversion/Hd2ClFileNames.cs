using System.Text.RegularExpressions;

namespace HD2Mimnt.Core.ModelConversion;

/// <summary>
/// HD2IAS/HD2CL 包内文件名的判定规则：哪些是原生伴生成员、哪些是补丁本体。
/// 规则只依赖文件名，主程序（选项分组）与 Worker（产物构建）必须使用同一套判定，
/// 因此放在 Core，避免两侧各写一份而逐渐分叉。
/// </summary>
public static class Hd2ClFileNames
{
    private static readonly Regex PatchName = new("[0-9a-fA-F]{16}\\.patch_\\d+\\z", RegexOptions.Compiled);

    /// <summary>原生伴生成员：骨骼、物理、共享资源、姿态、形变、预览与分组声明。</summary>
    public static bool IsCompanionFile(string name)
        => name.EndsWith(".rigbin", StringComparison.OrdinalIgnoreCase)
           || name.EndsWith(".hd2phys", StringComparison.OrdinalIgnoreCase)
           || name.EndsWith(".hd2shared", StringComparison.OrdinalIgnoreCase)
           || name.EndsWith(".hd2pose", StringComparison.OrdinalIgnoreCase)
           || name.EndsWith(".hd2morph", StringComparison.OrdinalIgnoreCase)
           || name.EndsWith(".hd2preview", StringComparison.OrdinalIgnoreCase)
           || name.EndsWith(".isolation.ini", StringComparison.OrdinalIgnoreCase)
           || Path.GetFileName(name).Equals("mod_group.json", StringComparison.OrdinalIgnoreCase);

    /// <summary>补丁本体：16 位十六进制资源编号加 <c>.patch_N</c> 序号。</summary>
    public static bool IsPatchFile(string name) => PatchName.IsMatch(Path.GetFileName(name));
}
