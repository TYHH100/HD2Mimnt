using System.Text.Json;
using System.Text.RegularExpressions;

namespace HD2Mimnt.Application.Services;

/// <summary>发布包清单中的单个程序文件：相对路径统一用 '/'，哈希为小写 SHA-256。</summary>
internal sealed record AppUpdateManifestFile(string Path, long Size, string Sha256);

/// <summary>
/// 发布包程序文件清单（app-manifest.json）：构建期生成，更新时用于校验包内文件集合、
/// 保护安装目录内的用户存储根，以及计算旧版本废弃文件清单。清单内容按不可信输入校验。
/// </summary>
internal sealed class AppUpdateManifest
{
    public const string FileName = "app-manifest.json";
    public const string RemoveListFileName = "remove-files.txt";
    private const int SupportedSchemaVersion = 1;
    private static readonly Regex Sha256Pattern = new("^[0-9a-fA-F]{64}$", RegexOptions.Compiled);

    public string AppVersion { get; }
    public string RuntimeIdentifier { get; }
    public bool SelfContained { get; }
    public IReadOnlyList<AppUpdateManifestFile> Files { get; }

    private AppUpdateManifest(string appVersion, string runtimeIdentifier, bool selfContained,
        IReadOnlyList<AppUpdateManifestFile> files)
    {
        AppVersion = appVersion;
        RuntimeIdentifier = runtimeIdentifier;
        SelfContained = selfContained;
        Files = files;
    }

    public static bool TryLoad(string path, bool isWindows, out AppUpdateManifest? manifest, out string? error)
    {
        manifest = null;
        error = null;
        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "清单根节点不是对象";
                return false;
            }
            if (!root.TryGetProperty("schemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number ||
                !schema.TryGetInt32(out var schemaVersion) || schemaVersion != SupportedSchemaVersion)
            {
                error = "不支持的清单 schemaVersion";
                return false;
            }
            if (!root.TryGetProperty("appVersion", out var version) || version.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(version.GetString()))
            {
                error = "清单缺少 appVersion";
                return false;
            }
            if (!root.TryGetProperty("runtimeIdentifier", out var runtime) || runtime.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(runtime.GetString()))
            {
                error = "清单缺少 runtimeIdentifier";
                return false;
            }
            if (!root.TryGetProperty("selfContained", out var selfContained) ||
                selfContained.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = "清单缺少 selfContained";
                return false;
            }
            if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
            {
                error = "清单缺少 files 数组";
                return false;
            }

            var comparer = isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var seen = new HashSet<string>(comparer);
            var list = new List<AppUpdateManifestFile>();
            foreach (var item in files.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("path", out var pathProperty) || pathProperty.ValueKind != JsonValueKind.String ||
                    !item.TryGetProperty("size", out var sizeProperty) || sizeProperty.ValueKind != JsonValueKind.Number ||
                    !sizeProperty.TryGetInt64(out var size) || size < 0 ||
                    !item.TryGetProperty("sha256", out var hashProperty) || hashProperty.ValueKind != JsonValueKind.String)
                {
                    error = "清单文件条目字段不完整";
                    return false;
                }
                var relativePath = pathProperty.GetString();
                if (relativePath == FileName || !IsSafeRelativePath(relativePath))
                {
                    error = $"清单包含非法路径：{relativePath}";
                    return false;
                }
                if (!seen.Add(relativePath!))
                {
                    error = $"清单路径重复：{relativePath}";
                    return false;
                }
                var hash = hashProperty.GetString()!;
                if (!Sha256Pattern.IsMatch(hash))
                {
                    error = $"清单哈希格式非法：{relativePath}";
                    return false;
                }
                list.Add(new AppUpdateManifestFile(relativePath!, size, hash.ToLowerInvariant()));
            }

            manifest = new AppUpdateManifest(version.GetString()!, runtime.GetString()!, selfContained.GetBoolean(), list);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>清单路径必须是相对 POSIX 路径：不含反斜杠、控制字符、盘符/冒号，且各段不为空或 . / ..。</summary>
    public static bool IsSafeRelativePath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 1024) return false;
        if (path[0] == '/' || path.Contains('\\') || path.Contains(':')) return false;
        foreach (var c in path)
        {
            if (char.IsControl(c)) return false;
        }
        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..") return false;
        }
        return true;
    }
}
