using BCnEncoder.Decoder;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;
using CommunityToolkit.HighPerformance;
using HD2Mimnt.Core.ModelPreview;

namespace HD2Mimnt.Infrastructure.Textures;

/// <summary>
/// 纹理像素级转换：把单个 mip 解码为 RGBA8、盒式降采样、再按原格式族重新编码。
/// 只处理现有预览已经能够解码的格式；BC6H 与未知格式明确拒绝，不产生静默降级。
/// </summary>
internal static class TextureMipCodec
{
    public static bool IsSupported(PreviewTextureFormat format, int dxgiFormat)
        => format switch
        {
            PreviewTextureFormat.Unknown => false,
            PreviewTextureFormat.Bc6h => dxgiFormat is 95 or 96,
            _ => true
        };

    public static int TopMipByteCount(PreviewTextureFormat format, int width, int height)
    {
        // BC6H 在预览格式表里没有登记块大小，但 HDR 编解码链路按 16B/块处理。
        var unit = format == PreviewTextureFormat.Bc6h
            ? 16
            : DxgiTextureFormats.GetBlockByteCount(format);
        if (unit <= 0) return 0;
        if (!IsBlockCompressedForCodec(format))
            return checked(width * height * unit);
        var blockWidth = Math.Max(1, (width + 3) / 4);
        var blockHeight = Math.Max(1, (height + 3) / 4);
        return checked(blockWidth * blockHeight * unit);
    }

    public static byte[]? DecodeToRgba(byte[] payload, int width, int height, PreviewTextureFormat format)
    {
        var required = TopMipByteCount(format, width, height);
        if (required <= 0 || payload.Length < required) return null;

        if (IsBlockCompressedForCodec(format))
        {
            var compression = ToCompression(format);
            if (compression == CompressionFormat.Unknown) return null;
            var colors = new BcDecoder().DecodeRaw(payload, width, height, compression);
            var rgba = new byte[checked(colors.Length * 4)];
            for (var index = 0; index < colors.Length; index++)
            {
                rgba[index * 4] = colors[index].r;
                rgba[index * 4 + 1] = colors[index].g;
                rgba[index * 4 + 2] = colors[index].b;
                rgba[index * 4 + 3] = colors[index].a;
            }
            return rgba;
        }

        var bgra = new byte[checked(width * height * 4)];
        if (!DxgiTextureFormats.TryDecodeRawToBgra(payload, width, height, format, bgra)) return null;
        var result = new byte[bgra.Length];
        for (var offset = 0; offset < bgra.Length; offset += 4)
        {
            result[offset] = bgra[offset + 2];
            result[offset + 1] = bgra[offset + 1];
            result[offset + 2] = bgra[offset];
            result[offset + 3] = bgra[offset + 3];
        }
        return result;
    }

    public static byte[]? EncodeFromRgba(byte[] rgba, int width, int height, PreviewTextureFormat format)
    {
        if (IsBlockCompressedForCodec(format))
        {
            var compression = ToCompression(format);
            return compression == CompressionFormat.Unknown
                ? null
                : new BcEncoder(compression).EncodeToRawBytes(rgba, width, height, PixelFormat.Rgba32, 0, out _, out _);
        }
        return EncodeRaw(rgba, width, height, format);
    }

    /// <summary>2×2 盒式降采样；源和目标都按像素对齐，不依赖显卡或 Windows 图像组件。</summary>
    public static byte[] Downscale(byte[] rgba, int width, int height, int targetWidth, int targetHeight)
    {
        if (targetWidth <= 0 || targetHeight <= 0 || targetWidth > width || targetHeight > height)
            throw new ArgumentException("降采样目标尺寸必须为正且不大于源尺寸。");

        var result = new byte[checked(targetWidth * targetHeight * 4)];
        for (var targetY = 0; targetY < targetHeight; targetY++)
        {
            var sourceY0 = (int)((long)targetY * height / targetHeight);
            var sourceY1 = Math.Max(sourceY0 + 1, (int)((long)(targetY + 1) * height / targetHeight));
            for (var targetX = 0; targetX < targetWidth; targetX++)
            {
                var sourceX0 = (int)((long)targetX * width / targetWidth);
                var sourceX1 = Math.Max(sourceX0 + 1, (int)((long)(targetX + 1) * width / targetWidth));
                long red = 0;
                long green = 0;
                long blue = 0;
                long alpha = 0;
                for (var sourceY = sourceY0; sourceY < sourceY1; sourceY++)
                {
                    for (var sourceX = sourceX0; sourceX < sourceX1; sourceX++)
                    {
                        var source = (sourceY * width + sourceX) * 4;
                        red += rgba[source];
                        green += rgba[source + 1];
                        blue += rgba[source + 2];
                        alpha += rgba[source + 3];
                    }
                }
                var count = (long)(sourceY1 - sourceY0) * (sourceX1 - sourceX0);
                var destination = (targetY * targetWidth + targetX) * 4;
                result[destination] = (byte)((red + count / 2) / count);
                result[destination + 1] = (byte)((green + count / 2) / count);
                result[destination + 2] = (byte)((blue + count / 2) / count);
                result[destination + 3] = (byte)((alpha + count / 2) / count);
            }
        }
        return result;
    }

    /// <summary>枚举里 Bc6h 排在 Bc7 之后，不能套用预览端“Bc1..Bc7”的范围判断。</summary>
    public static bool IsBlockCompressedForCodec(PreviewTextureFormat format)
        => format == PreviewTextureFormat.Bc6h || DxgiTextureFormats.IsBlockCompressed(format);

    /// <summary>BC6H 走 HDR 浮点链路：UF16/SF16 分别对应 BC6U/BC6S，不能当作 8 位图处理。</summary>
    public static ColorRgbFloat[]? DecodeHdrToFloat(byte[] payload, int width, int height, int dxgiFormat)
    {
        var required = TopMipByteCount(PreviewTextureFormat.Bc6h, width, height);
        var compression = ToHdrCompression(dxgiFormat);
        if (compression == CompressionFormat.Unknown || required <= 0 || payload.Length < required)
            return null;
        var colors = new BcDecoder().DecodeRawHdr(payload, width, height, compression);
        if (colors.Length != checked(width * height)) return null;
        foreach (var color in colors)
            if (!float.IsFinite(color.r) || !float.IsFinite(color.g) || !float.IsFinite(color.b))
                return null;
        return colors;
    }

    public static byte[]? EncodeFromHdr(ColorRgbFloat[] colors, int width, int height, int dxgiFormat)
    {
        var compression = ToHdrCompression(dxgiFormat);
        if (compression == CompressionFormat.Unknown || colors.Length != checked(width * height))
            return null;
        return new BcEncoder(compression).EncodeToRawBytesHdr(
            new ReadOnlyMemory2D<ColorRgbFloat>(colors, height, width), 0, out _, out _);
    }

    public static ColorRgbFloat[] DownscaleHdr(ColorRgbFloat[] colors, int width, int height,
        int targetWidth, int targetHeight)
    {
        if (targetWidth <= 0 || targetHeight <= 0 || targetWidth > width || targetHeight > height)
            throw new ArgumentException("降采样目标尺寸必须为正且不大于源尺寸。");

        var result = new ColorRgbFloat[checked(targetWidth * targetHeight)];
        for (var targetY = 0; targetY < targetHeight; targetY++)
        {
            var sourceY0 = (int)((long)targetY * height / targetHeight);
            var sourceY1 = Math.Max(sourceY0 + 1, (int)((long)(targetY + 1) * height / targetHeight));
            for (var targetX = 0; targetX < targetWidth; targetX++)
            {
                var sourceX0 = (int)((long)targetX * width / targetWidth);
                var sourceX1 = Math.Max(sourceX0 + 1, (int)((long)(targetX + 1) * width / targetWidth));
                float red = 0;
                float green = 0;
                float blue = 0;
                for (var sourceY = sourceY0; sourceY < sourceY1; sourceY++)
                {
                    for (var sourceX = sourceX0; sourceX < sourceX1; sourceX++)
                    {
                        var color = colors[sourceY * width + sourceX];
                        red += color.r;
                        green += color.g;
                        blue += color.b;
                    }
                }
                var count = (sourceY1 - sourceY0) * (sourceX1 - sourceX0);
                result[targetY * targetWidth + targetX] = new ColorRgbFloat
                {
                    r = red / count,
                    g = green / count,
                    b = blue / count
                };
            }
        }
        return result;
    }

    private static CompressionFormat ToHdrCompression(int dxgiFormat) => dxgiFormat switch
    {
        95 => CompressionFormat.Bc6U,
        96 => CompressionFormat.Bc6S,
        _ => CompressionFormat.Unknown
    };

    private static CompressionFormat ToCompression(PreviewTextureFormat format) => format switch
    {
        PreviewTextureFormat.Bc1 => CompressionFormat.Bc1WithAlpha,
        PreviewTextureFormat.Bc2 => CompressionFormat.Bc2,
        PreviewTextureFormat.Bc3 => CompressionFormat.Bc3,
        PreviewTextureFormat.Bc4 => CompressionFormat.Bc4,
        PreviewTextureFormat.Bc5 => CompressionFormat.Bc5,
        PreviewTextureFormat.Bc7 => CompressionFormat.Bc7,
        _ => CompressionFormat.Unknown
    };

    /// <summary>
    /// 未压缩格式按原通道布局回写。16 位与浮点格式缺少无损回写路径，返回 null 让调用方
    /// 明确跳过，而不是把 HDR 数据错误地压成 8 位。
    /// </summary>
    private static byte[]? EncodeRaw(byte[] rgba, int width, int height, PreviewTextureFormat format)
    {
        var pixels = checked(width * height);
        switch (format)
        {
            case PreviewTextureFormat.Rgba8:
                return rgba;
            case PreviewTextureFormat.Rgba8Snorm:
                return rgba.Select(value => (byte)(value ^ 0x80)).ToArray();
            case PreviewTextureFormat.Bgra8:
            case PreviewTextureFormat.Bgra8X:
                var bgra = new byte[checked(pixels * 4)];
                for (var index = 0; index < pixels; index++)
                {
                    bgra[index * 4] = rgba[index * 4 + 2];
                    bgra[index * 4 + 1] = rgba[index * 4 + 1];
                    bgra[index * 4 + 2] = rgba[index * 4];
                    bgra[index * 4 + 3] = format == PreviewTextureFormat.Bgra8X
                        ? byte.MaxValue
                        : rgba[index * 4 + 3];
                }
                return bgra;
            case PreviewTextureFormat.R8:
                var r8 = new byte[pixels];
                for (var index = 0; index < pixels; index++) r8[index] = rgba[index * 4];
                return r8;
            case PreviewTextureFormat.R8Snorm:
                var r8s = new byte[pixels];
                for (var index = 0; index < pixels; index++) r8s[index] = (byte)(rgba[index * 4] ^ 0x80);
                return r8s;
            case PreviewTextureFormat.R8G8:
                var rg8 = new byte[checked(pixels * 2)];
                for (var index = 0; index < pixels; index++)
                {
                    rg8[index * 2] = rgba[index * 4];
                    rg8[index * 2 + 1] = rgba[index * 4 + 1];
                }
                return rg8;
            case PreviewTextureFormat.R8G8Snorm:
                var rg8s = new byte[checked(pixels * 2)];
                for (var index = 0; index < pixels; index++)
                {
                    rg8s[index * 2] = (byte)(rgba[index * 4] ^ 0x80);
                    rg8s[index * 2 + 1] = (byte)(rgba[index * 4 + 1] ^ 0x80);
                }
                return rg8s;
            case PreviewTextureFormat.A8:
                var a8 = new byte[pixels];
                for (var index = 0; index < pixels; index++) a8[index] = rgba[index * 4 + 3];
                return a8;
            default:
                return null;
        }
    }
}
