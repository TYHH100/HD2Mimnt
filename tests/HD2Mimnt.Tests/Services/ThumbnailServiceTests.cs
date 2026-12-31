using HD2Mimnt.Application.Services;
using SkiaSharp;

namespace HD2Mimnt.Tests.Services;

/// <summary>缩略图生成改用 SkiaSharp 后：尺寸比例、像素与透明通道保持不变，输出为 PNG。</summary>
public sealed class ThumbnailServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "HD2Mimnt-ThumbnailTests-" + Guid.NewGuid().ToString("N"));

    public ThumbnailServiceTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* 清理失败不影响测试结论 */ }
    }

    [Theory]
    [InlineData(400, 200, 256, 128)]
    [InlineData(200, 400, 128, 256)]
    [InlineData(128, 128, 256, 256)]
    public async Task GenerateThumbnail_KeepsAspectRatio(int sourceWidth, int sourceHeight, int expectedWidth, int expectedHeight)
    {
        var source = Path.Combine(_root, $"src_{sourceWidth}x{sourceHeight}.png");
        SaveSolidPng(source, sourceWidth, sourceHeight, SKColors.Red);
        var service = new ThumbnailService(Path.Combine(_root, "thumbnails"));

        var thumbnailPath = await service.GenerateThumbnailAsync(Guid.NewGuid(), _root, iconPath: source);

        Assert.NotNull(thumbnailPath);
        using var decoded = SKBitmap.Decode(thumbnailPath);
        Assert.NotNull(decoded);
        Assert.Equal(expectedWidth, decoded.Width);
        Assert.Equal(expectedHeight, decoded.Height);
        Assert.Equal(SKColors.Red, decoded.GetPixel(decoded.Width / 2, decoded.Height / 2));
        // PNG 文件头：89 50 4E 47
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, File.ReadAllBytes(thumbnailPath).Take(4).ToArray());
    }

    [Fact]
    public async Task GenerateThumbnail_PreservesTransparency()
    {
        var source = Path.Combine(_root, "transparent.png");
        SaveSolidPng(source, 64, 64, SKColors.Transparent);
        var service = new ThumbnailService(Path.Combine(_root, "thumbnails"));

        var thumbnailPath = await service.GenerateThumbnailAsync(Guid.NewGuid(), _root, iconPath: source);

        Assert.NotNull(thumbnailPath);
        using var decoded = SKBitmap.Decode(thumbnailPath);
        Assert.NotNull(decoded);
        Assert.Equal(0, decoded.GetPixel(10, 10).Alpha);
    }

    private static void SaveSolidPng(string path, int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(color);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = File.Create(path);
        data.SaveTo(stream);
    }
}
