using HD2Mimnt.Core.ModelPreview;
using HD2Mimnt.Infrastructure.ModelPreview;
using HD2Mimnt.Tests.Services;

namespace HD2Mimnt.Tests.ModelPreview;

public sealed class ModelPreviewTexturePayloadSourceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "HD2Mimnt-PreviewPayloadSource-" + Guid.NewGuid().ToString("N"));
    private const ulong TextureId = 0x7777;
    private const uint BogusStreamSize = 0x5B003A5B;

    public ModelPreviewTexturePayloadSourceTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task InspectAndPreview_InvalidStreamSizeButCompleteGpuPayload_UsesGpuResources()
    {
        var payload = CreatePixelPayload(seed: 40);
        var resource = TextureResource(Dds(32, 32, mips: 1), gpu: payload);
        var patch = CompatibilityFixture.WritePatch(_root, resources: [resource]);
        CorruptStreamSize(patch, resourceIndex: 0, BogusStreamSize);

        var service = new PatchResourceInspectionService();
        var inspection = await service.InspectAsync(new DirectoryInfo(_root));
        var texture = Assert.Single(inspection.Textures);
        Assert.Equal("gpu_resources", texture.PayloadSource);
        Assert.Equal((uint)payload.Length, texture.GpuSize);
        Assert.Equal(BogusStreamSize, RawStreamSize(patch, 0));

        var decoded = await service.PreviewTextureAsync(new DirectoryInfo(_root), texture, 32 * 32);
        Assert.NotNull(decoded);
        Assert.Equal(32, decoded.Width);
        Assert.Equal(32, decoded.Height);
        Assert.Equal(payload.Length, decoded.BgraPixels!.Length);
        Assert.Contains(decoded.BgraPixels, value => value != 0);
    }

    [Fact]
    public async Task InspectAndPreview_InvalidStreamSizeAndTinyGpuPayload_DerivesStreamLengthFromDds()
    {
        // DDS 声明 32x32 RGBA8、1 级 mip，完整 mip 链恰为 4096 字节；行内 streamSize 被写成
        // 远超 .stream 长度的固定值且 gpuSize 不足以容纳顶层 mip，必须回退到按 DDS 计算长度。
        var payload = CreatePixelPayload(seed: 90);
        var resource = TextureResource(Dds(32, 32, mips: 1), gpu: new byte[4], stream: payload);
        var patch = CompatibilityFixture.WritePatch(_root, resources: [resource]);
        CorruptStreamSize(patch, resourceIndex: 0, BogusStreamSize);

        var service = new PatchResourceInspectionService();
        var inspection = await service.InspectAsync(new DirectoryInfo(_root));
        var texture = Assert.Single(inspection.Textures);
        Assert.Equal("stream", texture.PayloadSource);
        Assert.Equal((uint)payload.Length, texture.StreamSize);

        var decoded = await service.PreviewTextureAsync(new DirectoryInfo(_root), texture, 32 * 32);
        Assert.NotNull(decoded);
        Assert.Equal(32, decoded.Width);
        Assert.Equal(32, decoded.Height);
        Assert.Equal(payload.Length, decoded.BgraPixels!.Length);
        Assert.Contains(decoded.BgraPixels, value => value != 0);
    }

    private static byte[] Dds(int width, int height, int mips)
    {
        const int headerSize = 148;
        var main = new byte[0xC0 + headerSize];
        "DDS "u8.CopyTo(main.AsSpan(0xC0));
        BitConverter.GetBytes(height).CopyTo(main, 0xC0 + 12);
        BitConverter.GetBytes(width).CopyTo(main, 0xC0 + 16);
        BitConverter.GetBytes(mips).CopyTo(main, 0xC0 + 28);
        BitConverter.GetBytes(28).CopyTo(main, 0xC0 + 128); // DXGI_FORMAT_R8G8B8A8_UNORM
        return main;
    }

    private static byte[] CreatePixelPayload(byte seed)
    {
        var payload = new byte[32 * 32 * 4];
        for (var index = 0; index < payload.Length; index += 4)
        {
            payload[index] = (byte)(index / 4 + seed);
            payload[index + 1] = (byte)(seed * 3);
            payload[index + 2] = (byte)(255 - seed);
            payload[index + 3] = 255;
        }
        return payload;
    }

    private static CompatibilityFixture.Resource TextureResource(byte[] main, byte[] gpu, byte[]? stream = null) =>
        new(TextureId, PatchResourceTypeIds.Texture, main, gpu, stream);

    private static void CorruptStreamSize(string patchPath, int resourceIndex, uint value)
    {
        var data = File.ReadAllBytes(patchPath);
        var entryOffset = EntryOffset(data, resourceIndex);
        CompatibilityFixture.Put32(data, entryOffset + 60, value);
        File.WriteAllBytes(patchPath, data);
    }

    private static uint RawStreamSize(string patchPath, int resourceIndex)
    {
        var data = File.ReadAllBytes(patchPath);
        return BitConverter.ToUInt32(data, EntryOffset(data, resourceIndex) + 60);
    }

    private static int EntryOffset(byte[] patch, int resourceIndex)
    {
        var typeCount = BitConverter.ToInt32(patch, 4);
        return 72 + typeCount * 32 + resourceIndex * 80;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
