using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Services;

namespace HD2Mimnt.Core.Analysis;

public sealed record ModContentScanResult(IReadOnlyList<ModContentEntry> Entries, string? Warning);

/// <summary>
/// 扫描单个模组目录的库内内容指纹：补丁主文件只读 TOC 资源索引，其余文件只记相对路径；
/// 不读取资源载荷，不执行 Lua，不反解资源哈希名称。
/// </summary>
public static class ModContentScanner
{
    private static readonly Regex PatchFileRegex = new(
        @"^[0-9a-f]{16}\.patch_[0-9]+(?<suffix>\.stream|\.gpu_resources)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private const int MaxWarningLength = 1000;

    /// <summary>是否为补丁主文件（排除 .stream / .gpu_resources 伴生文件）。</summary>
    public static bool IsPatchMainFile(string fileName)
    {
        var match = PatchFileRegex.Match(fileName);
        return match.Success && !match.Groups["suffix"].Success;
    }

    /// <summary>按相对路径、长度与修改时间计算目录内容戳；目录不存在返回空串。</summary>
    public static string ComputeStamp(string root, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(root)) return string.Empty;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var path in EnumerateContentFiles(root, cancellationToken))
        {
            var info = new FileInfo(path);
            if (!info.Exists) continue;
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/').ToLowerInvariant();
            hash.AppendData(Encoding.UTF8.GetBytes(
                $"{relative}\0{info.Length}\0{info.LastWriteTimeUtc.Ticks}\n"));
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>扫描模组目录；损坏补丁记入 Warning 并跳过，不阻断其余文件。</summary>
    public static ModContentScanResult Scan(string root, CancellationToken cancellationToken = default)
    {
        var entries = new List<ModContentEntry>();
        if (!Directory.Exists(root)) return new(entries, "模组目录不可访问");
        var warnings = new List<string>();
        foreach (var path in EnumerateContentFiles(root, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/').ToLowerInvariant();
            if (PatchFileRegex.IsMatch(name))
            {
                // 伴生文件（.stream/.gpu_resources）内容归属主补丁，不单独索引。
                if (!IsPatchMainFile(name)) continue;
                IReadOnlyList<PatchResourceEntry> resources;
                try
                {
                    resources = PatchResourceIndexReader.Read(path, cancellationToken);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    warnings.Add($"{relative}: {ex.Message}");
                    continue;
                }
                foreach (var entry in resources)
                    entries.Add(ToPatchEntry(relative, entry));
                continue;
            }
            entries.Add(new ModContentEntry
            {
                Kind = ModContentKind.File,
                RelativePath = relative
            });
        }
        entries.Sort((left, right) =>
        {
            var byPath = StringComparer.Ordinal.Compare(left.RelativePath, right.RelativePath);
            if (byPath != 0) return byPath;
            var byKind = left.Kind.CompareTo(right.Kind);
            return byKind != 0 ? byKind : StringComparer.Ordinal.Compare(left.ResourceId, right.ResourceId);
        });
        string? warning = warnings.Count == 0 ? null : string.Join("; ", warnings);
        if (warning is { Length: > MaxWarningLength }) warning = warning[..MaxWarningLength];
        return new(entries, warning);
    }

    /// <summary>把补丁 TOC 条目映射为统一内容索引行（含冲突检测与引用分析所需字段）。</summary>
    public static ModContentEntry ToPatchEntry(string relativePath, PatchResourceEntry entry) => new()
    {
        Kind = ModContentKind.PatchResource,
        TypeId = entry.TypeId.ToString("x16"),
        ResourceId = entry.ResourceId.ToString("x16"),
        RelativePath = relativePath,
        DataSize = entry.DataSize,
        StreamSize = entry.StreamSize,
        GpuSize = entry.GpuSize,
        UnitVersion = entry.UnitVersion,
        DataOffset = entry.DataOffset
    };

    /// <summary>枚举参与内容索引的文件：跳过派生 Lua 拆包目录与重解析点。</summary>
    public static IEnumerable<string> EnumerateContentFiles(string root, CancellationToken cancellationToken = default)
    {
        var luaRoot = Path.Combine(root, ModDerivedContent.LuaFolderName);
        foreach (var path in Directory.EnumerateFiles(root, "*", new EnumerationOptions
                 {
                     RecurseSubdirectories = true,
                     IgnoreInaccessible = true,
                     AttributesToSkip = FileAttributes.ReparsePoint
                 }))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 拆包输出是派生审查产物，与内容身份一样不参与内容索引。
            if (path.StartsWith(luaRoot, StringComparison.OrdinalIgnoreCase)
                && (path.Length == luaRoot.Length || path[luaRoot.Length] is '\\' or '/')) continue;
            yield return path;
        }
    }
}
