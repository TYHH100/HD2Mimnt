using System.Buffers.Binary;
using HD2Mimnt.Core.ModelPreview;
using HD2Mimnt.Infrastructure.ModelConversion;

namespace HD2Mimnt.Infrastructure.Textures;

/// <summary>一次纹理降采样的结果摘要，供任务进度与详情展示使用。</summary>
public sealed record TextureDownscaleResult(
    string PatchPath,
    ulong TextureId,
    int WidthBefore,
    int HeightBefore,
    int WidthAfter,
    int HeightAfter,
    int MipCount,
    long PayloadBytesBefore,
    long PayloadBytesAfter,
    int DxgiFormat);

/// <summary>长任务的细粒度进度，Index/Total 为当前纹理在整个批次中的位置。</summary>
public sealed record TextureDownscaleProgress(
    int Index,
    int Total,
    ulong TextureId,
    string Stage,
    double Percent);

/// <summary>批次内单张纹理的失败记录；单张失败不影响同批其它纹理写回。</summary>
public sealed record TextureDownscaleFailure(ulong TextureId, string Error);

/// <summary>一次批次的汇总结果。</summary>
public sealed record TextureDownscaleBatchResult(
    IReadOnlyList<TextureDownscaleResult> Succeeded,
    IReadOnlyList<TextureDownscaleFailure> Failed);

/// <summary>
/// 把 patch 内 4K/8K 纹理降采样到目标分辨率。同一补丁的多张纹理共用一次整包重建与备份，
/// 载荷按资源段流式读写，只有正在处理的纹理像素进入内存。
/// </summary>
public sealed class TextureDownscaleService
{
    private const int TextureTocFixedFields = 12;
    private const int MipEntryCount = 15;
    private const int DdsHeaderOffset = 0xC0;
    private const int DdsHeaderSize = 148;
    private const int TextureTocSize = TextureTocFixedFields + MipEntryCount * 12 + DdsHeaderSize;
    private const int MinTargetSize = 256;
    private const int MaxTargetSize = 4096;

    /// <summary>供 UI 扫描时提前判断某纹理能否降采样，与写入前校验使用同一套规则。</summary>
    public static bool IsFormatSupported(PreviewTextureFormat format, int dxgiFormat)
        => TextureMipCodec.IsSupported(format, dxgiFormat);

    /// <summary>保留单张调用方式；异常直接抛出，便于调用方按原有语义处理。</summary>
    public async Task<TextureDownscaleResult> DownscaleAsync(
        string patchPath,
        TextureInspectionItem texture,
        string backupRoot,
        int targetSize = 2048,
        CancellationToken token = default)
    {
        var batch = await DownscaleBatchAsync(patchPath, [texture], backupRoot, targetSize, null, token);
        if (batch.Succeeded.Count == 1) return batch.Succeeded[0];
        throw new InvalidOperationException(batch.Failed.Count > 0
            ? batch.Failed[0].Error
            : "纹理降采样未产生结果。");
    }

    /// <summary>
    /// 批量就地改写同一补丁内的多张纹理：所有解码/编码完成后只重建三件套一次、备份一次，
    /// 比逐张改写少 N-1 次整包 I/O。每张纹理独立判定，失败记入 Failed 后继续处理下一张。
    /// </summary>
    public async Task<TextureDownscaleBatchResult> DownscaleBatchAsync(
        string patchPath,
        IReadOnlyList<TextureInspectionItem> textures,
        string backupRoot,
        int targetSize = 2048,
        IProgress<TextureDownscaleProgress>? progress = null,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(patchPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupRoot);
        if (targetSize < MinTargetSize || targetSize > MaxTargetSize || (targetSize & (targetSize - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(targetSize), "目标尺寸必须是 256 至 4096 之间的 2 的幂。");
        if (!File.Exists(patchPath))
            throw new FileNotFoundException("补丁主文件不存在。", patchPath);
        if (textures.Count == 0) return new([], []);

        var gpuPath = patchPath + ".gpu_resources";
        var streamPath = patchPath + ".stream";
        var tocBytes = await File.ReadAllBytesAsync(patchPath, token);
        var entries = IasArchive.ReadEntries(tocBytes, PayloadFor(gpuPath), PayloadFor(streamPath));

        var rewritten = new Dictionary<(ulong, ulong), IasResource>(entries);
        var changedKeys = new List<(ulong, ulong)>();
        var succeeded = new List<TextureDownscaleResult>(textures.Count);
        var failed = new List<TextureDownscaleFailure>();
        var total = textures.Count;

        for (var index = 0; index < textures.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var texture = textures[index];
            var basePercent = index * 90.0 / total;
            progress?.Report(new TextureDownscaleProgress(index + 1, total, texture.TextureId,
                "解析纹理头", basePercent + 2));

            try
            {
                var (key, replacement, result) = BuildReplacement(
                    patchPath, entries, texture, backupRoot, targetSize,
                    (level, count) => progress?.Report(new TextureDownscaleProgress(index + 1, total,
                        texture.TextureId, $"生成 mip {level}/{count}",
                        basePercent + 10 + 65.0 * level / Math.Max(1, count))),
                    token);
                if (result.WidthAfter != result.WidthBefore || result.HeightAfter != result.HeightBefore)
                {
                    rewritten[key] = replacement;
                    changedKeys.Add(key);
                }
                succeeded.Add(result);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                failed.Add(new TextureDownscaleFailure(texture.TextureId, ex.Message));
            }
        }

        if (changedKeys.Count == 0) return new(succeeded, failed);

        token.ThrowIfCancellationRequested();
        progress?.Report(new TextureDownscaleProgress(total, total, 0, "写入补丁文件并校验", 93));
        await CommitAsync(patchPath, tocBytes, rewritten, changedKeys.ToHashSet(), backupRoot, token);
        progress?.Report(new TextureDownscaleProgress(total, total, 0, "完成", 100));
        return new(succeeded, failed);
    }

    /// <summary>解析纹理、解码、降采样、重建 mip 链；不触碰磁盘，返回可替换的归档条目。</summary>
    private static ((ulong Type, ulong Id) Key, IasResource Replacement, TextureDownscaleResult Result) BuildReplacement(
        string patchPath,
        IReadOnlyDictionary<(ulong, ulong), IasResource> entries,
        TextureInspectionItem texture,
        string backupRoot,
        int targetSize,
        Action<int, int>? onMip,
        CancellationToken token)
    {
        var format = DxgiTextureFormats.FromDxgiFormat(texture.DxgiFormat);
        if (!TextureMipCodec.IsSupported(format, texture.DxgiFormat))
            throw new NotSupportedException($"DXGI {texture.DxgiFormat} 纹理不在可降采样范围内；未知格式保持原样。");

        var gpuPath = patchPath + ".gpu_resources";
        var streamPath = patchPath + ".stream";
        var useStream = texture.PayloadSource.Equals("stream", StringComparison.OrdinalIgnoreCase);
        var payloadPath = useStream ? streamPath : gpuPath;
        if (!File.Exists(payloadPath))
            throw new FileNotFoundException("纹理伴随文件不存在。", payloadPath);

        var key = (PatchResourceTypeIds.Texture, texture.TextureId);
        if (!entries.TryGetValue(key, out var sourceEntry))
            throw new InvalidDataException($"补丁中没有纹理资源 {texture.TextureId:x16}，拒绝按偏移盲写。");
        if (sourceEntry.Toc.Length != TextureTocSize)
            throw new InvalidDataException("纹理 TOC 段长度不符合 340 字节布局，拒绝改写。");

        var dds = sourceEntry.Toc.AsSpan(DdsHeaderOffset, DdsHeaderSize);
        if (!dds[..4].SequenceEqual("DDS "u8))
            throw new InvalidDataException("纹理资源中缺少 DDS 头，拒绝改写。");
        var width = BinaryPrimitives.ReadInt32LittleEndian(dds[12..]);
        var height = BinaryPrimitives.ReadInt32LittleEndian(dds[16..]);
        var sourceMipCount = Math.Clamp(BinaryPrimitives.ReadInt32LittleEndian(dds[28..]), 1, MipEntryCount);
        if (width <= 0 || height <= 0)
            throw new InvalidDataException("DDS 头中的尺寸无效。");
        // Stingray 这段 180B 保留区在真实模组中全零，mip 布局由 DDS 头推导；
        // 出现非零值时无法确认其语义，拒绝改写而不是留下指向旧载荷的偏移。
        foreach (var value in sourceEntry.Toc.AsSpan(TextureTocFixedFields, DdsHeaderOffset - TextureTocFixedFields))
            if (value != 0)
                throw new NotSupportedException("纹理 TOC 保留区含非零数据，拒绝按隐式 mip 链改写。");
        if (BinaryPrimitives.ReadUInt32LittleEndian(dds[84..]) == 0x30315844)
        {
            var dimension = BinaryPrimitives.ReadUInt32LittleEndian(dds[132..]);
            var arraySize = BinaryPrimitives.ReadUInt32LittleEndian(dds[140..]);
            if (dimension != 3 || arraySize != 1)
                throw new NotSupportedException("仅支持 2D 单阵列纹理；数组、立方体和体积纹理保持原样。");
        }

        var scale = Math.Max(1, (int)Math.Ceiling(Math.Max(width, height) / (double)targetSize));
        var targetWidth = Math.Max(1, width / scale);
        var targetHeight = Math.Max(1, height / scale);
        var sourceBytes = sourceEntry.Gpu.Length + sourceEntry.Stream.Length;
        if (targetWidth >= width && targetHeight >= height)
            return (key, sourceEntry, new TextureDownscaleResult(patchPath, texture.TextureId, width, height,
                width, height, sourceMipCount, sourceBytes, sourceBytes, texture.DxgiFormat));

        var topMipBytes = TextureMipCodec.TopMipByteCount(format, width, height);
        var sourcePayload = useStream ? sourceEntry.Stream : sourceEntry.Gpu;
        if (topMipBytes <= 0 || sourcePayload.Length < topMipBytes)
            throw new InvalidDataException("纹理载荷不足以容纳最高分辨率 mip，拒绝改写。");
        token.ThrowIfCancellationRequested();

        var topMip = new byte[topMipBytes];
        sourcePayload.CopyTo(0, topMip);

        var mips = format == PreviewTextureFormat.Bc6h
            ? BuildHdrMips(topMip, width, height, targetWidth, targetHeight, texture.DxgiFormat, sourceMipCount, onMip)
            : BuildRgbaMips(
                TextureMipCodec.DecodeToRgba(topMip, width, height, format)
                    ?? throw new NotSupportedException("纹理解码失败，拒绝改写。"),
                width, height, targetWidth, targetHeight, format, texture.DxgiFormat, sourceMipCount, onMip);

        var newPayload = mips.SelectMany(mip => mip.Data).ToArray();
        var newTextureToc = BuildTextureToc(sourceEntry.Toc, mips, format);
        var replacement = new IasResource(
            newTextureToc,
            useStream ? IasPayload.Empty : IasPayload.From(newPayload),
            useStream ? IasPayload.From(newPayload) : IasPayload.Empty,
            sourceEntry.EntryMetadata,
            sourceEntry.Origin);
        return (key, replacement, new TextureDownscaleResult(
            patchPath, texture.TextureId, width, height, targetWidth, targetHeight, mips.Count,
            sourceBytes, newPayload.Length, texture.DxgiFormat));
    }

    /// <summary>把替换后的条目一次性写回三件套，备份、回读校验、失败回滚。</summary>
    private static async Task CommitAsync(string patchPath, byte[] tocBytes,
        IReadOnlyDictionary<(ulong, ulong), IasResource> rewritten,
        IReadOnlySet<(ulong, ulong)> changedKeys,
        string backupRoot, CancellationToken token)
    {
        var gpuPath = patchPath + ".gpu_resources";
        var streamPath = patchPath + ".stream";
        var suffix = $".hd2tex-{Guid.NewGuid():N}.tmp";
        var temporaryToc = patchPath + suffix;
        var temporaryGpu = gpuPath + suffix;
        var temporaryStream = streamPath + suffix;
        try
        {
            await WriteArchiveAsync(rewritten, temporaryToc, temporaryGpu, temporaryStream, token);
            IasArchive.VerifyReadback(temporaryToc, temporaryGpu, temporaryStream, rewritten);

            var backupDirectory = Path.Combine(backupRoot, "TextureDownscale", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(backupDirectory);
            var swaps = new List<(string Temporary, string Original, string? Backup)>();
            foreach (var (temporary, original) in new[]
                     {
                         (temporaryToc, patchPath),
                         (temporaryGpu, gpuPath),
                         (temporaryStream, streamPath)
                     })
            {
                string? backup = null;
                if (File.Exists(original))
                {
                    backup = Path.Combine(backupDirectory, Path.GetFileName(original));
                    File.Copy(original, backup, overwrite: true);
                }
                swaps.Add((temporary, original, backup));
            }

            // 替换后原路径已经是新文件，条目里的文件视图不能再作为期望值；
            // 备份副本与替换前逐字节一致，用它重建校验视图。
            var backups = swaps.ToDictionary(item => item.Original, item => item.Backup);
            var originalRows = IasArchive.ReadRows(tocBytes);
            var postSwapExpected = new Dictionary<(ulong, ulong), IasResource>(rewritten.Count);
            foreach (var (entryKey, value) in rewritten)
            {
                if (changedKeys.Contains(entryKey))
                {
                    postSwapExpected[entryKey] = value;
                    continue;
                }
                if (!originalRows.TryGetValue(entryKey, out var row))
                    throw new InvalidDataException("归档在改写后出现了原始 TOC 中不存在的资源。");
                postSwapExpected[entryKey] = new IasResource(
                    value.Toc,
                    BackupPayload(gpuPath, backups[gpuPath], row.GpuOffset, row.GpuSize),
                    BackupPayload(streamPath, backups[streamPath], row.StreamOffset, row.StreamSize),
                    value.EntryMetadata,
                    value.Origin);
            }

            try
            {
                token.ThrowIfCancellationRequested();
                foreach (var (temporary, original, _) in swaps)
                    File.Move(temporary, original, overwrite: true);
                IasArchive.VerifyReadback(patchPath, gpuPath, streamPath, postSwapExpected);
            }
            catch
            {
                foreach (var (_, original, backup) in swaps.AsEnumerable().Reverse())
                {
                    if (backup is null)
                    {
                        if (File.Exists(original)) File.Delete(original);
                    }
                    else
                    {
                        File.Copy(backup, original, overwrite: true);
                    }
                }
                throw;
            }
        }
        finally
        {
            foreach (var temporary in new[] { temporaryToc, temporaryGpu, temporaryStream })
                if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static List<(byte[] Data, int Width, int Height)> BuildRgbaMips(
        byte[] pixels, int width, int height, int targetWidth, int targetHeight,
        PreviewTextureFormat format, int dxgiFormat, int sourceMipCount, Action<int, int>? onMip)
    {
        var mips = new List<(byte[] Data, int Width, int Height)>();
        var current = TextureMipCodec.Downscale(pixels, width, height, targetWidth, targetHeight);
        var currentWidth = targetWidth;
        var currentHeight = targetHeight;
        while (mips.Count < sourceMipCount)
        {
            var encoded = TextureMipCodec.EncodeFromRgba(current, currentWidth, currentHeight, format)
                ?? throw new NotSupportedException($"DXGI {dxgiFormat} 没有安全的重编码路径，拒绝改写。");
            mips.Add((encoded, currentWidth, currentHeight));
            onMip?.Invoke(mips.Count, sourceMipCount);
            if (currentWidth == 1 && currentHeight == 1) break;
            var nextWidth = Math.Max(1, currentWidth / 2);
            var nextHeight = Math.Max(1, currentHeight / 2);
            current = TextureMipCodec.Downscale(current, currentWidth, currentHeight, nextWidth, nextHeight);
            currentWidth = nextWidth;
            currentHeight = nextHeight;
        }
        return mips;
    }

    private static List<(byte[] Data, int Width, int Height)> BuildHdrMips(
        byte[] topMip, int width, int height, int targetWidth, int targetHeight,
        int dxgiFormat, int sourceMipCount, Action<int, int>? onMip)
    {
        var decoded = TextureMipCodec.DecodeHdrToFloat(topMip, width, height, dxgiFormat)
            ?? throw new NotSupportedException("BC6H 解码失败或含非有限值，拒绝改写。");
        var mips = new List<(byte[] Data, int Width, int Height)>();
        var current = TextureMipCodec.DownscaleHdr(decoded, width, height, targetWidth, targetHeight);
        var currentWidth = targetWidth;
        var currentHeight = targetHeight;
        while (mips.Count < sourceMipCount)
        {
            var encoded = TextureMipCodec.EncodeFromHdr(current, currentWidth, currentHeight, dxgiFormat)
                ?? throw new NotSupportedException($"DXGI {dxgiFormat} 没有安全的 HDR 重编码路径，拒绝改写。");
            mips.Add((encoded, currentWidth, currentHeight));
            onMip?.Invoke(mips.Count, sourceMipCount);
            if (currentWidth == 1 && currentHeight == 1) break;
            var nextWidth = Math.Max(1, currentWidth / 2);
            var nextHeight = Math.Max(1, currentHeight / 2);
            current = TextureMipCodec.DownscaleHdr(current, currentWidth, currentHeight, nextWidth, nextHeight);
            currentWidth = nextWidth;
            currentHeight = nextHeight;
        }
        return mips;
    }

    private static IasPayload BackupPayload(string path, string? backup, ulong offset, uint size)
        => backup is null ? IasPayload.Empty : IasPayload.From(backup, (long)offset, size);

    private static IasPayload PayloadFor(string path)
        => File.Exists(path) ? IasPayload.From(path, 0, new FileInfo(path).Length) : IasPayload.Empty;

    private static async Task WriteArchiveAsync(
        IReadOnlyDictionary<(ulong, ulong), IasResource> entries,
        string tocPath, string gpuPath, string streamPath, CancellationToken token)
    {
        await using var toc = new FileStream(tocPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
        await using var gpu = new FileStream(gpuPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
        await using var stream = new FileStream(streamPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
        IasArchive.WriteTo(entries, toc, gpu, stream, token);
        await toc.FlushAsync(token);
        await gpu.FlushAsync(token);
        await stream.FlushAsync(token);
    }

    /// <summary>
    /// 真实 Stingray 纹理把 0xC0 之前的 180B 作为保留区（全零），mip 布局由 DDS 头推导；
    /// 这里原样保留该区域，只更新 DDS 的尺寸、pitch 与 mip 数。
    /// </summary>
    private static byte[] BuildTextureToc(byte[] source, IReadOnlyList<(byte[] Data, int Width, int Height)> mips,
        PreviewTextureFormat format)
    {
        var result = new byte[TextureTocSize];
        source.AsSpan(0, DdsHeaderOffset).CopyTo(result);
        source.AsSpan(DdsHeaderOffset, DdsHeaderSize).CopyTo(result.AsSpan(DdsHeaderOffset));
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(DdsHeaderOffset + 12), mips[0].Height);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(DdsHeaderOffset + 16), mips[0].Width);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(DdsHeaderOffset + 28), mips.Count);

        // DX10 头里 pitch/linear size 的语义随格式族变化：未压缩是行字节数，
        // BCn 是顶层 mip 的线性字节数。真实样本两种写法都能找到对应实例。
        var pitch = TextureMipCodec.IsBlockCompressedForCodec(format)
            ? mips[0].Data.Length
            : checked((long)mips[0].Width * DxgiTextureFormats.GetBlockByteCount(format));
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(DdsHeaderOffset + 20), checked((int)pitch));
        return result;
    }
}
