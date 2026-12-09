using System.Text.Json;
using HD2Mimnt.Core.IO;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>
/// 成品卡片预览图：把源模组在管理器里显示的那张图原样带进成品。
/// 转换前是一张图，转换后变成空白卡片，用户会以为转换把内容丢了。
/// </summary>
public sealed record Ias2Preview(string Name, byte[] Data)
{
    /// <summary>超过这个尺寸就不带：预览图不该让成品体积翻倍。</summary>
    private const long MaxBytes = 16L * 1024 * 1024;

    private static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp"];
    private static readonly string[] Preferred = ["thumbnail", "preview", "cover", "icon"];

    /// <summary>
    /// 依次尝试：管理器记录缩略图 → 源清单的 <c>IconPath</c> → 模组根目录的图片。
    /// 找不到或读不出来都返回 null，转换照常进行。
    /// </summary>
    public static Ias2Preview? Resolve(string modRoot, string? thumbnailPath)
    {
        foreach (var candidate in Candidates(modRoot, thumbnailPath))
        {
            try
            {
                var info = new FileInfo(candidate);
                if (!info.Exists || info.Length == 0 || info.Length > MaxBytes) continue;
                if (!Extensions.Contains(info.Extension, StringComparer.OrdinalIgnoreCase)) continue;
                return new Ias2Preview("preview" + info.Extension.ToLowerInvariant(), File.ReadAllBytes(candidate));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    private static IEnumerable<string> Candidates(string modRoot, string? thumbnailPath)
    {
        if (!string.IsNullOrWhiteSpace(thumbnailPath) && File.Exists(thumbnailPath)) yield return thumbnailPath;
        if (DeclaredIcon(modRoot) is { } declared) yield return declared;
        foreach (var file in RootImages(modRoot)) yield return file;
    }

    /// <summary>源清单声明的图标；越出模组目录的一律不认。</summary>
    private static string? DeclaredIcon(string modRoot)
    {
        var manifest = Path.Combine(modRoot, "manifest.json");
        if (!File.Exists(manifest)) return null;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(manifest));
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("IconPath", out var icon)
                || icon.GetString() is not { Length: > 0 } value) return null;
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modRoot));
            var image = Path.GetFullPath(value.Replace('/', Path.DirectorySeparatorChar), root);
            return PathGuard.IsInsideRoot(root, image) && File.Exists(image) ? image : null;
        }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
    }

    /// <summary>与导入时的卡片回退规则一致：只看模组根目录，常用名优先。</summary>
    private static IEnumerable<string> RootImages(string modRoot)
    {
        if (!Directory.Exists(modRoot)) return [];
        return Directory.EnumerateFiles(modRoot, "*", SearchOption.TopDirectoryOnly)
            .Where(file => Extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
            .OrderBy(file => Preferred.Contains(Path.GetFileNameWithoutExtension(file).ToLowerInvariant()) ? 0 : 1)
            .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
    }
}
