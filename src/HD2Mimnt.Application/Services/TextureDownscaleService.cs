using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.ModelPreview;
using HD2Mimnt.Infrastructure.ModelPreview;
using HD2Mimnt.Infrastructure.Textures;

namespace HD2Mimnt.Application.Services;

/// <summary>可降采样纹理的扫描结果，供 UI 列表展示与用户挑选。</summary>
public sealed record TextureDownscaleCandidate(
    TextureInspectionItem Texture,
    string ModName,
    bool Supported,
    string Reason);

/// <summary>
/// 纹理降采样的应用编排：扫描模组中的大纹理、执行降采样、同步缓存失效。
/// 磁盘改写由 Infrastructure 层事务完成，本服务只负责选择目标与调用方一致性。
/// </summary>
public sealed class TextureDownscaleService(IModRepository repository, ModService mods,
    ModGpuUsageService gpuUsage, string backupRoot)
{
    public const int DefaultTargetSize = 2048;

    public async Task<IReadOnlyList<TextureDownscaleCandidate>> ScanAsync(Guid modId,
        int minSize = DefaultTargetSize, CancellationToken token = default)
    {
        var mod = await repository.GetByIdAsync(modId, token) ?? throw new KeyNotFoundException("模组已不存在。");
        var inspection = await Task.Run(
            () => new PatchResourceInspectionService().InspectAsync(new DirectoryInfo(mod.Path), token), token);
        token.ThrowIfCancellationRequested();
        if (!string.IsNullOrEmpty(inspection.Error)) throw new InvalidDataException(inspection.Error);

        return inspection.Textures
            .Where(texture => Math.Max(texture.Width, texture.Height) >= minSize)
            .Select(texture =>
            {
                var format = DxgiTextureFormats.FromDxgiFormat(texture.DxgiFormat);
                var supported = Infrastructure.Textures.TextureDownscaleService.IsFormatSupported(format, texture.DxgiFormat);
                var reason = supported ? string.Empty : $"DXGI {texture.DxgiFormat} 暂不支持降采样";
                return new TextureDownscaleCandidate(texture, mod.Name, supported, reason);
            })
            .OrderByDescending(candidate => Math.Max(candidate.Texture.Width, candidate.Texture.Height))
            .ToArray();
    }

    public Task<TextureDownscaleResult> DownscaleAsync(Guid modId, TextureInspectionItem texture,
        int targetSize = DefaultTargetSize, CancellationToken token = default)
        => mods.MutateTextureDownscaleAsync(modId,
            (_, ct) => new Infrastructure.Textures.TextureDownscaleService()
                .DownscaleAsync(texture.PatchPath, texture, backupRoot, targetSize, ct), token);

    /// <summary>
    /// 批量降采样：按补丁文件分组，同一补丁的多张纹理共用一次整包写回与备份。
    /// 进度由调用方在 UI 线程创建并传入，回调会自动回到 UI 线程。
    /// </summary>
    public async Task<TextureDownscaleBatchResult> DownscaleAsync(Guid modId,
        IReadOnlyList<TextureInspectionItem> textures,
        int targetSize = DefaultTargetSize,
        IProgress<TextureDownscaleProgress>? progress = null,
        CancellationToken token = default)
    {
        if (textures.Count == 0) return new([], []);
        return await mods.MutateTextureDownscaleBatchAsync(modId,
            (_, ct) => DownscaleGroupsAsync(textures, targetSize, progress, ct), token);
    }

    private async Task<TextureDownscaleBatchResult> DownscaleGroupsAsync(
        IReadOnlyList<TextureInspectionItem> textures,
        int targetSize,
        IProgress<TextureDownscaleProgress>? progress,
        CancellationToken token)
    {
        var service = new Infrastructure.Textures.TextureDownscaleService();
        var succeeded = new List<TextureDownscaleResult>();
        var failed = new List<TextureDownscaleFailure>();
        var offset = 0;
        foreach (var group in textures.GroupBy(item => item.PatchPath, StringComparer.OrdinalIgnoreCase))
        {
            var items = group.ToArray();
            var forwarded = progress is null
                ? null
                : new OffsetProgress(offset, textures.Count, progress);
            var result = await service.DownscaleBatchAsync(group.Key, items, backupRoot, targetSize, forwarded, token);
            succeeded.AddRange(result.Succeeded);
            failed.AddRange(result.Failed);
            offset += items.Length;
        }
        return new(succeeded, failed);
    }

    /// <summary>把补丁内局部进度换算成整批进度，避免 UI 显示的序号在切换补丁时重置。</summary>
    private sealed class OffsetProgress(int offset, int total, IProgress<TextureDownscaleProgress> target)
        : IProgress<TextureDownscaleProgress>
    {
        public void Report(TextureDownscaleProgress value)
            => target.Report(value with { Index = offset + value.Index, Total = total });
    }

    /// <summary>模组分批改写后清理 GPU 统计扫描缓存，下一次查询会按新哈希重新扫描。</summary>
    public void InvalidateGpuUsage() => gpuUsage.InvalidateScans();
}
