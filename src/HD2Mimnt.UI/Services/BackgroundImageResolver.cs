namespace HD2Mimnt.UI.Services;

/// <summary>
/// 背景图片来源解析：单张图片、图片文件夹与启动随机。
/// 启动阶段（窗口创建前判断毛玻璃互斥）与主窗口应用外观共用同一套规则。
/// </summary>
public static class BackgroundImageResolver
{
    /// <summary>与设置页文件选择器保持一致的受支持图片扩展名。</summary>
    private static readonly string[] SupportedExtensions = [".png", ".jpg", ".jpeg", ".webp", ".bmp"];

    public static bool IsSupportedImage(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var extension = Path.GetExtension(path);
        return SupportedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>枚举文件夹顶层（不递归子目录）内的受支持图片，按路径排序；目录不可访问时返回空集合。</summary>
    public static IReadOnlyList<string> EnumerateImages(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return Array.Empty<string>();
        try
        {
            if (!Directory.Exists(folder)) return Array.Empty<string>();
            return Directory.EnumerateFiles(folder)
                .Where(IsSupportedImage)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// 解析最终使用的背景图路径。
    /// 开启启动随机且文件夹内有可用图片时从文件夹随机选取；否则优先使用有效的单张图片，
    /// 单张图片不可用时回退到文件夹内第一张图片；均不可用返回 null。
    /// </summary>
    public static string? Resolve(string? imagePath, string? folder, bool randomOnStartup, Random? random = null)
    {
        var images = EnumerateImages(folder);
        if (randomOnStartup && images.Count > 0)
            return images[(random ?? Random.Shared).Next(images.Count)];
        if (!string.IsNullOrWhiteSpace(imagePath) && File.Exists(imagePath))
            return imagePath;
        return images.Count > 0 ? images[0] : null;
    }
}
