namespace HD2Mimnt.Core.Textures;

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
