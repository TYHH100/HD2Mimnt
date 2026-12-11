using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>封面产物：ZIP 里的 <c>preview.png</c> 与 F4 面板用的 384px RGBA 贴图。</summary>
public sealed record Ias2CoverTexture(byte[] Preview, byte[] TextureToc, byte[] TextureStream);

/// <summary>
/// 上游 converter/cover.py 的移植：把骨骼包里的 <c>icon.png</c> 转成 F4 面板使用的
/// 384×384 RGBA 贴图（9 级 mip），同时保留一份 PNG 预览图。
/// 贴图 TOC 是固定模板（Stingray 纹理前导 + DDS 头），像素数据写进 stream。
/// </summary>
[SupportedOSPlatform("windows")]
public static class Ias2Cover
{
    private const int Width = 384;
    private const int Height = 384;
    private const int Levels = 9;
    private const int MaxBytes = 32 * 1024 * 1024;
    private const long MaxPixels = 32_000_000;

    /// <summary>固定 340 字节纹理 TOC：384×384、RGBA8、9 级 mip。</summary>
    private const string Template =
        "AAAAAAAAAAD/////AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
        + "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
        + "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAARERTIHwAAAAHEAIAgAEAAIABAAAABgAA"
        + "AAAAAAkAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACAAAAAEAAAARFgxMAAAAAAAAAAA"
        + "AAAAAAAAAAAAAAAACBBAAAAAAAAAAAAAAAAAAAAAAAAcAAAAAwAAAAAAAAABAAAAAAAAAA==";

    public static readonly string[] Names = ["icon.png", "icon.jpg", "icon.jpeg"];

    /// <summary>解码并生成封面；图片不合格时抛 <see cref="InvalidDataException"/>。</summary>
    public static Ias2CoverTexture Build(string member, byte[] raw)
    {
        if (raw.Length > MaxBytes) throw new InvalidDataException("封面文件超过 32 MiB。");
        using var buffer = new MemoryStream(raw, writable: false);
        using var source = Image.FromStream(buffer, useEmbeddedColorManagement: false, validateImageData: true);
        if ((long)source.Width * source.Height > MaxPixels)
            throw new InvalidDataException("封面图片超过 3200 万像素。");
        var pixels = Compose(source);
        var stream = Mips(pixels);
        var preview = string.Equals(member, "icon.png", StringComparison.OrdinalIgnoreCase)
            ? raw
            : Encode(source);
        return new Ias2CoverTexture(preview, Convert.FromBase64String(Template), stream);
    }

    /// <summary>等比缩放后居中铺在深色底上，输出顶行优先的 RGBA。</summary>
    private static byte[] Compose(Image source)
    {
        using var canvas = new Bitmap(Width, Height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(canvas))
        {
            graphics.Clear(Color.FromArgb(255, 23, 30, 37));
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.CompositingQuality = CompositingQuality.HighQuality;
            var scale = Math.Min((double)Width / source.Width, (double)Height / source.Height);
            var width = Math.Max(1, (int)Math.Round(source.Width * scale));
            var height = Math.Max(1, (int)Math.Round(source.Height * scale));
            using var attributes = new ImageAttributes();
            attributes.SetWrapMode(WrapMode.TileFlipXY);
            graphics.DrawImage(source,
                new Rectangle((Width - width) / 2, (Height - height) / 2, width, height),
                0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attributes);
        }
        var data = canvas.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.ReadOnly,
            PixelFormat.Format32bppArgb);
        try
        {
            var bgra = new byte[Width * Height * 4];
            for (var row = 0; row < Height; row++)
                Marshal.Copy(data.Scan0 + row * data.Stride, bgra, row * Width * 4, Width * 4);
            var rgba = new byte[bgra.Length];
            for (var index = 0; index < bgra.Length; index += 4)
            {
                rgba[index] = bgra[index + 2];
                rgba[index + 1] = bgra[index + 1];
                rgba[index + 2] = bgra[index];
                rgba[index + 3] = bgra[index + 3];
            }
            return rgba;
        }
        finally
        {
            canvas.UnlockBits(data);
        }
    }

    /// <summary>逐级减半的 mip 链，最后一级收敛到 1×1。</summary>
    private static byte[] Mips(byte[] pixels)
    {
        using var stream = new MemoryStream();
        var current = pixels;
        var width = Width;
        var height = Height;
        for (var level = 0; level < Levels; level++)
        {
            stream.Write(current);
            if (level + 1 == Levels) break;
            current = Downsample(current, width, height, Math.Max(1, width / 2), Math.Max(1, height / 2));
            width = Math.Max(1, width / 2);
            height = Math.Max(1, height / 2);
        }
        return stream.ToArray();
    }

    /// <summary>BOX 缩放：每个目标像素取对应源区域的面积平均。</summary>
    private static byte[] Downsample(byte[] source, int width, int height, int targetWidth, int targetHeight)
    {
        var result = new byte[targetWidth * targetHeight * 4];
        for (var y = 0; y < targetHeight; y++)
        {
            var top = y * height / targetHeight;
            var bottom = Math.Max(top + 1, (y + 1) * height / targetHeight);
            for (var x = 0; x < targetWidth; x++)
            {
                var left = x * width / targetWidth;
                var right = Math.Max(left + 1, (x + 1) * width / targetWidth);
                long red = 0, green = 0, blue = 0, alpha = 0;
                var count = 0;
                for (var row = top; row < bottom && row < height; row++)
                for (var column = left; column < right && column < width; column++)
                {
                    var offset = (row * width + column) * 4;
                    red += source[offset];
                    green += source[offset + 1];
                    blue += source[offset + 2];
                    alpha += source[offset + 3];
                    count++;
                }
                if (count == 0) count = 1;
                var target = (y * targetWidth + x) * 4;
                result[target] = (byte)((red + count / 2) / count);
                result[target + 1] = (byte)((green + count / 2) / count);
                result[target + 2] = (byte)((blue + count / 2) / count);
                result[target + 3] = (byte)((alpha + count / 2) / count);
            }
        }
        return result;
    }

    private static byte[] Encode(Image source)
    {
        using var output = new MemoryStream();
        source.Save(output, ImageFormat.Png);
        return output.ToArray();
    }
}
