using System.Buffers.Binary;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;
using CommunityToolkit.HighPerformance;
using HD2Mimnt.Core.ModelPreview;
using HD2Mimnt.Infrastructure.ModelConversion;
using HD2Mimnt.Infrastructure.Textures;
using HD2Mimnt.Core.Textures;

namespace HD2Mimnt.Tests.Services;

public sealed class TextureDownscaleServiceTests
{
    private const int TocSize = 12 + 15 * 12 + 148;
    private const ulong TextureId = 0x1234;

    [Fact]
    public async Task DownscaleAsync_Bc7_RewritesHeadersMipTableAndPayload()
    {
        using var fixture = new TexturePatchFixture();
        var pixels = new byte[512 * 512 * 4];
        for (var index = 0; index < 512 * 512; index++)
        {
            pixels[index * 4] = (byte)(index % 251);
            pixels[index * 4 + 1] = (byte)(index * 7 % 233);
            pixels[index * 4 + 2] = (byte)(index * 13 % 197);
            pixels[index * 4 + 3] = 255;
        }
        var item = fixture.Write(512, 512, 98, pixels, CompressionFormat.Bc7);

        var result = await new TextureDownscaleService().DownscaleAsync(
            fixture.PatchPath, item, fixture.BackupRoot, targetSize: 256);

        Assert.Equal(512, result.WidthBefore);
        Assert.Equal(512, result.HeightBefore);
        Assert.Equal(256, result.WidthAfter);
        Assert.Equal(256, result.HeightAfter);
        Assert.Equal(9, result.MipCount);
        Assert.True(result.PayloadBytesAfter < result.PayloadBytesBefore);

        var toc = File.ReadAllBytes(fixture.PatchPath);
        var row = Assert.Single(IasArchive.ReadRows(toc)).Value;
        var textureToc = toc.AsSpan((int)row.TocOffset, (int)row.TocSize);
        Assert.Equal(TocSize, textureToc.Length);
        Assert.Equal(0x12345678u, BinaryPrimitives.ReadUInt32LittleEndian(textureToc[..4]));
        var dds = textureToc[0xC0..];
        Assert.Equal(256, BinaryPrimitives.ReadInt32LittleEndian(dds[16..]));
        Assert.Equal(256, BinaryPrimitives.ReadInt32LittleEndian(dds[12..]));
        Assert.Equal(9, BinaryPrimitives.ReadInt32LittleEndian(dds[28..]));
        Assert.Equal(256 * 256, BinaryPrimitives.ReadInt32LittleEndian(dds[20..])); // BC7 线性尺寸
        foreach (var value in textureToc[12..0xC0]) Assert.Equal(0, value); // 保留区原样保留

        var gpuLength = new FileInfo(fixture.PatchPath + ".gpu_resources").Length;
        Assert.Equal(gpuLength, row.GpuSize);
        var expectedLength = Enumerable.Range(0, 9).Sum(level =>
        {
            var side = 256 >> level;
            return Math.Max(1, side / 4) * Math.Max(1, side / 4) * 16;
        });
        Assert.Equal(expectedLength, gpuLength);
        Assert.True(Directory.EnumerateFiles(fixture.BackupRoot, "*.patch_*", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public async Task DownscaleAsync_Rgba8_PreservesConstantChannels()
    {
        using var fixture = new TexturePatchFixture();
        var pixels = new byte[512 * 512 * 4];
        for (var index = 0; index < 512 * 512; index++)
        {
            pixels[index * 4] = (byte)(index % 256);
            pixels[index * 4 + 1] = (byte)(index / 256);
            pixels[index * 4 + 2] = 73;
            pixels[index * 4 + 3] = 199;
        }
        var item = fixture.Write(512, 512, 28, pixels, CompressionFormat.Rgba);

        await new TextureDownscaleService().DownscaleAsync(fixture.PatchPath, item, fixture.BackupRoot, targetSize: 256);

        var payload = await File.ReadAllBytesAsync(fixture.PatchPath + ".gpu_resources");
        var expectedLength = Enumerable.Range(0, 9).Sum(level =>
        {
            var side = 256 >> level;
            return side * side * 4;
        });
        Assert.Equal(expectedLength, payload.Length);
        var toc = File.ReadAllBytes(fixture.PatchPath);
        var row = Assert.Single(IasArchive.ReadRows(toc)).Value;
        Assert.Equal(256 * 4, BinaryPrimitives.ReadInt32LittleEndian(toc.AsSpan((int)row.TocOffset + 0xC0 + 20)));
        var center = 128 * 256 * 4 + 128 * 4;
        Assert.Equal(73, payload[center + 2]);
        Assert.Equal(199, payload[center + 3]);
    }

    [Fact]
    public async Task DownscaleAsync_4KSource_Produces2KArchive()
    {
        using var fixture = new TexturePatchFixture();
        var pixels = new byte[4096 * 4096 * 4];
        for (var index = 0; index < 4096 * 4096; index++)
        {
            pixels[index * 4] = (byte)(index % 256);
            pixels[index * 4 + 1] = (byte)(index >> 8);
            pixels[index * 4 + 2] = 42;
            pixels[index * 4 + 3] = 255;
        }
        var item = fixture.Write(4096, 4096, 28, pixels, CompressionFormat.Rgba);

        var result = await new TextureDownscaleService().DownscaleAsync(
            fixture.PatchPath, item, fixture.BackupRoot, targetSize: 2048);

        Assert.Equal(4096, result.WidthBefore);
        Assert.Equal(2048, result.WidthAfter);
        Assert.Equal(2048, result.HeightAfter);
        Assert.Equal(12, result.MipCount);
        Assert.True(result.PayloadBytesAfter < result.PayloadBytesBefore / 3);

        var toc = File.ReadAllBytes(fixture.PatchPath);
        var row = Assert.Single(IasArchive.ReadRows(toc)).Value;
        var dds = toc.AsSpan((int)row.TocOffset + 0xC0, 148);
        Assert.Equal(2048, BinaryPrimitives.ReadInt32LittleEndian(dds[16..]));
        Assert.Equal(2048, BinaryPrimitives.ReadInt32LittleEndian(dds[12..]));
        Assert.Equal(new FileInfo(fixture.PatchPath + ".gpu_resources").Length, row.GpuSize);
    }

    [Theory]
    [InlineData(28, CompressionFormat.Rgba, 4)]
    [InlineData(98, CompressionFormat.Bc7, 16)]
    public async Task DownscaleAsync_Target1X1_WritesSinglePixelMip(int dxgiFormat, CompressionFormat compression,
        int expectedBytes)
    {
        using var fixture = new TexturePatchFixture();
        var pixels = new byte[512 * 512 * 4];
        Array.Fill(pixels, (byte)137);
        var item = fixture.Write(512, 512, dxgiFormat, pixels, compression);

        var result = await new TextureDownscaleService().DownscaleAsync(
            fixture.PatchPath, item, fixture.BackupRoot, targetSize: 1);

        Assert.Equal(1, result.WidthAfter);
        Assert.Equal(1, result.HeightAfter);
        Assert.Equal(1, result.MipCount);
        Assert.Equal(expectedBytes, result.PayloadBytesAfter);
        var toc = File.ReadAllBytes(fixture.PatchPath);
        var row = Assert.Single(IasArchive.ReadRows(toc)).Value;
        var dds = toc.AsSpan((int)row.TocOffset + 0xC0, 148);
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(dds[16..]));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(dds[12..]));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(dds[28..]));
    }

    [Fact]
    public async Task DownscaleAsync_AlreadySmall_DoesNotTouchFiles()
    {
        using var fixture = new TexturePatchFixture();
        var pixels = new byte[128 * 128 * 4];
        Array.Fill(pixels, (byte)128);
        var item = fixture.Write(128, 128, 28, pixels, CompressionFormat.Rgba);
        var before = await File.ReadAllBytesAsync(fixture.PatchPath + ".gpu_resources");

        var result = await new TextureDownscaleService().DownscaleAsync(
            fixture.PatchPath, item, fixture.BackupRoot, targetSize: 256);

        Assert.Equal(128, result.WidthAfter);
        Assert.Equal(128, result.HeightAfter);
        Assert.Equal(before, await File.ReadAllBytesAsync(fixture.PatchPath + ".gpu_resources"));
        Assert.False(Directory.Exists(fixture.BackupRoot));
    }

    [Fact]
    public async Task DownscaleAsync_SingleMipTexture_DoesNotExpandChain()
    {
        using var fixture = new TexturePatchFixture();
        var pixels = new byte[512 * 512 * 4];
        Array.Fill(pixels, (byte)200);
        var item = fixture.Write(512, 512, 98, pixels, CompressionFormat.Bc7, mipCount: 1);

        var result = await new TextureDownscaleService().DownscaleAsync(
            fixture.PatchPath, item, fixture.BackupRoot, targetSize: 256);

        Assert.Equal(1, result.MipCount);
        Assert.Equal(256 * 256, result.PayloadBytesAfter);
        var toc = File.ReadAllBytes(fixture.PatchPath);
        var row = Assert.Single(IasArchive.ReadRows(toc)).Value;
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(toc.AsSpan((int)row.TocOffset + 0xC0 + 28)));
    }

    [Theory]
    [InlineData(95, CompressionFormat.Bc6U)]
    [InlineData(96, CompressionFormat.Bc6S)]
    public async Task DownscaleAsync_Bc6H_PreservesHdrFormat(int dxgiFormat, CompressionFormat compression)
    {
        using var fixture = new TexturePatchFixture();
        var pixels = new byte[512 * 512 * 4];
        var item = fixture.Write(512, 512, dxgiFormat, pixels, compression, mipCount: 2);

        var result = await new TextureDownscaleService().DownscaleAsync(
            fixture.PatchPath, item, fixture.BackupRoot, targetSize: 256);

        Assert.Equal(256, result.WidthAfter);
        Assert.Equal(2, result.MipCount);
        Assert.Equal(dxgiFormat, result.DxgiFormat);
        Assert.Equal((256 / 4) * (256 / 4) * 16 + (128 / 4) * (128 / 4) * 16, result.PayloadBytesAfter);

        var payload = await File.ReadAllBytesAsync(fixture.PatchPath + ".gpu_resources");
        var compressionFormat = dxgiFormat == 95 ? CompressionFormat.Bc6U : CompressionFormat.Bc6S;
        var colors = new BCnEncoder.Decoder.BcDecoder().DecodeRawHdr(payload, 256, 256, compressionFormat);
        Assert.All(colors, color => Assert.True(float.IsFinite(color.r) && color.r > 0.5f));
        var toc = File.ReadAllBytes(fixture.PatchPath);
        var row = Assert.Single(IasArchive.ReadRows(toc)).Value;
        Assert.Equal(256 * 256, BinaryPrimitives.ReadInt32LittleEndian(toc.AsSpan((int)row.TocOffset + 0xC0 + 20)));
    }

    [Fact]
    public async Task DownscaleBatchAsync_TwoTexturesInOnePatch_CommitsOnceAndReportsProgress()
    {
        using var fixture = new TexturePatchFixture();
        var pixels = new byte[512 * 512 * 4];
        Array.Fill(pixels, (byte)128);
        var (first, second) = fixture.WritePair(512, 512, 28, pixels, mipCount: 3);

        var progress = new List<TextureDownscaleProgress>();
        var result = await new TextureDownscaleService().DownscaleBatchAsync(
            fixture.PatchPath, [first, second], fixture.BackupRoot, 256,
            new CollectingProgress(progress));

        Assert.Equal(2, result.Succeeded.Count);
        Assert.Empty(result.Failed);
        Assert.All(result.Succeeded, item => Assert.Equal(256, item.WidthAfter));
        var tocBytes = File.ReadAllBytes(fixture.PatchPath);
        var rows = IasArchive.ReadRows(tocBytes);
        Assert.Equal(2, rows.Count);
        foreach (var row in rows.Values)
        {
            var dds = tocBytes.AsSpan((int)row.TocOffset + 0xC0, 148);
            Assert.Equal(256, BinaryPrimitives.ReadInt32LittleEndian(dds[16..]));
        }
        Assert.Contains(progress, item => item.Stage.StartsWith("生成 mip", StringComparison.Ordinal));
        Assert.Equal("写入补丁文件并校验", progress[^2].Stage);
        Assert.Equal(100, progress[^1].Percent);
    }

    private sealed class CollectingProgress(List<TextureDownscaleProgress> items) : IProgress<TextureDownscaleProgress>
    {
        public void Report(TextureDownscaleProgress value) => items.Add(value);
    }

    private sealed class TexturePatchFixture : IDisposable
    {
        public DirectoryInfo Root { get; } = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "hd2tex-" + Guid.NewGuid().ToString("N")));
        public string PatchPath => Path.Combine(Root.FullName, "body.patch_0");
        public string BackupRoot => Path.Combine(Root.FullName, "backup");

        public TextureInspectionItem Write(int width, int height, int dxgiFormat, byte[] pixels,
            CompressionFormat compression, int mipCount = 15)
        {
            var hdrColors = Enumerable.Repeat(
                new ColorRgbFloat { r = 1.2f, g = 0.8f, b = 0.4f }, width * height).ToArray();
            var payload = compression == CompressionFormat.Bc7
                ? new BcEncoder(compression).EncodeToRawBytes(pixels, width, height, PixelFormat.Rgba32, 0, out _, out _)
                : compression is CompressionFormat.Bc6U or CompressionFormat.Bc6S
                    ? new BcEncoder(compression).EncodeToRawBytesHdr(
                        new ReadOnlyMemory2D<ColorRgbFloat>(hdrColors, height, width), 0, out _, out _)
                    : pixels;

            var textureToc = new byte[TocSize];
            BinaryPrimitives.WriteUInt32LittleEndian(textureToc, 0x12345678);

            var dds = textureToc.AsSpan(0xC0, 148);
            "DDS "u8.CopyTo(dds);
            BinaryPrimitives.WriteInt32LittleEndian(dds[4..], 124);
            BinaryPrimitives.WriteInt32LittleEndian(dds[12..], height);
            BinaryPrimitives.WriteInt32LittleEndian(dds[16..], width);
            BinaryPrimitives.WriteInt32LittleEndian(dds[28..], mipCount);
            BinaryPrimitives.WriteInt32LittleEndian(dds[76..], 32);
            BinaryPrimitives.WriteUInt32LittleEndian(dds[84..], 0x30315844);
            BinaryPrimitives.WriteInt32LittleEndian(dds[128..], dxgiFormat);
            BinaryPrimitives.WriteInt32LittleEndian(dds[132..], 3);
            BinaryPrimitives.WriteInt32LittleEndian(dds[140..], 1);

            var buffers = IasArchive.Write(new Dictionary<(ulong, ulong), IasResource>
            {
                [(PatchResourceTypeIds.Texture, TextureId)] = new IasResource(textureToc, payload, [])
            });
            File.WriteAllBytes(PatchPath, buffers.Toc);
            File.WriteAllBytes(PatchPath + ".gpu_resources", buffers.Gpu);
            File.WriteAllBytes(PatchPath + ".stream", buffers.Stream);

            return new TextureInspectionItem
            {
                PatchFile = Path.GetFileName(PatchPath),
                PatchPath = PatchPath,
                PatchOrder = 0,
                TocEntryIndex = 1,
                TextureId = TextureId,
                MainOffset = 0,
                MainSize = (uint)TocSize,
                GpuOffset = 0,
                GpuSize = (uint)payload.Length,
                StreamOffset = 0,
                StreamSize = 0,
                Width = width,
                Height = height,
                MipCount = mipCount,
                DxgiFormat = dxgiFormat,
                PayloadKind = "DDS",
                PayloadSource = "gpu_resources"
            };
        }

        /// <summary>在同一个补丁里写入两张纹理，用于验证批量合并写回。</summary>
        public (TextureInspectionItem First, TextureInspectionItem Second) WritePair(
            int width, int height, int dxgiFormat, byte[] pixels, CompressionFormat? compression = null, int mipCount = 15)
        {
            var payload = compression == CompressionFormat.Bc7
                ? new BcEncoder(compression.Value).EncodeToRawBytes(pixels, width, height, PixelFormat.Rgba32, 0, out _, out _)
                : pixels;

            (byte[] Toc, TextureInspectionItem Item) Make(ulong id, uint magic)
            {
                var toc = new byte[TocSize];
                BinaryPrimitives.WriteUInt32LittleEndian(toc, magic);
                var dds = toc.AsSpan(0xC0, 148);
                "DDS "u8.CopyTo(dds);
                BinaryPrimitives.WriteInt32LittleEndian(dds[4..], 124);
                BinaryPrimitives.WriteInt32LittleEndian(dds[12..], height);
                BinaryPrimitives.WriteInt32LittleEndian(dds[16..], width);
                BinaryPrimitives.WriteInt32LittleEndian(dds[28..], mipCount);
                BinaryPrimitives.WriteInt32LittleEndian(dds[76..], 32);
                BinaryPrimitives.WriteUInt32LittleEndian(dds[84..], 0x30315844);
                BinaryPrimitives.WriteInt32LittleEndian(dds[128..], dxgiFormat);
                BinaryPrimitives.WriteInt32LittleEndian(dds[132..], 3);
                BinaryPrimitives.WriteInt32LittleEndian(dds[140..], 1);
                return (toc, new TextureInspectionItem
                {
                    PatchFile = Path.GetFileName(PatchPath),
                    PatchPath = PatchPath,
                    PatchOrder = 0,
                    TocEntryIndex = 1,
                    TextureId = id,
                    MainOffset = 0,
                    MainSize = (uint)TocSize,
                    GpuOffset = 0,
                    GpuSize = (uint)payload.Length,
                    StreamOffset = 0,
                    StreamSize = 0,
                    Width = width,
                    Height = height,
                    MipCount = mipCount,
                    DxgiFormat = dxgiFormat,
                    PayloadKind = "DDS",
                    PayloadSource = "gpu_resources"
                });
            }

            var first = Make(0x1234, 0x12345678);
            var second = Make(0x5678, 0x87654321);
            var buffers = IasArchive.Write(new Dictionary<(ulong, ulong), IasResource>
            {
                [(PatchResourceTypeIds.Texture, 0x1234)] = new IasResource(first.Toc, IasPayload.From(payload), IasPayload.Empty),
                [(PatchResourceTypeIds.Texture, 0x5678)] = new IasResource(second.Toc, IasPayload.From(payload), IasPayload.Empty)
            });
            File.WriteAllBytes(PatchPath, buffers.Toc);
            File.WriteAllBytes(PatchPath + ".gpu_resources", buffers.Gpu);
            File.WriteAllBytes(PatchPath + ".stream", buffers.Stream);
            return (first.Item, second.Item);
        }

        public void Dispose() => Root.Delete(recursive: true);
    }
}
