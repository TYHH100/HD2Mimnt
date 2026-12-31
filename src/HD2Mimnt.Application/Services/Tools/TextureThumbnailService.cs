using System.IO;
using System.Runtime.InteropServices;
using SkiaSharp;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.ModelPreview;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// 读取纹理的预览数据，供降采样列表在勾选前辨认纹理、点击后查看原图。
/// 走本地补丁检查端口（与降采样扫描同源），不经过需要引用计数的模型预览 Worker 会话；
/// 缩略图预算固定为 128×128，原图仅在用户点击时按需解码。
/// </summary>
public sealed class TextureThumbnailService(IModRepository mods, IPatchResourceInspector inspector)
{
    private const int ThumbnailPixels = 128 * 128;
    private const int OriginalPixels = 8192 * 8192; // 与读取器的显式解码上限一致。

    public async Task<TexturePreviewData?> LoadAsync(Guid modId, TextureInspectionItem texture,
        CancellationToken token = default)
    {
        var mod = await mods.GetByIdAsync(modId, token) ?? throw new KeyNotFoundException("模组已不存在。");
        return await inspector.PreviewTextureAsync(new DirectoryInfo(mod.Path), texture, ThumbnailPixels, token);
    }

    /// <summary>
    /// 点击缩略图后按需解码原始分辨率纹理并编码为 PNG，交给应用内图片预览覆盖层显示。
    /// 读取器按最大像素预算选取最高分辨率 mip，因此这里拿到的是纹理原图而非列表缩略图。
    /// </summary>
    public async Task<byte[]?> LoadOriginalPngAsync(Guid modId, TextureInspectionItem texture,
        CancellationToken token = default)
    {
        var mod = await mods.GetByIdAsync(modId, token) ?? throw new KeyNotFoundException("模组已不存在。");
        var preview = await inspector.PreviewTextureAsync(new DirectoryInfo(mod.Path), texture, OriginalPixels, token);
        if (preview is null) return null;
        if (preview.EncodedImageBytes is { } encoded) return encoded;
        if (preview.BgraPixels is not { } pixels) return null;
        if (pixels.Length < (long)preview.Width * preview.Height * 4) return null;
        return await Task.Run(() => EncodePng(pixels, preview.Width, preview.Height), token);
    }

    /// <summary>BGRA 像素编码为 PNG（SkiaSharp，跨平台）；纹理像素是非预乘 alpha，按 Unpremul 解释。</summary>
    private static byte[] EncodePng(byte[] bgra, int width, int height)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        Marshal.Copy(bgra, 0, bitmap.GetPixels(), checked(width * height * 4));
        using var pixmap = bitmap.PeekPixels();
        using var data = pixmap.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("PNG 编码失败。");
        return data.ToArray();
    }
}
