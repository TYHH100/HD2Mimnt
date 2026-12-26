namespace HD2Mimnt.Core.Analysis;

/// <summary>
/// 补丁资源索引中的一条资源记录：由 <c>PatchResourceIndexReader</c> 解析索引文件产生，
/// 供冲突检测、显存估算与贴图降采样复用。纯数据，不携带文件句柄。
/// </summary>
public readonly record struct PatchResourceEntry(ulong ResourceId, ulong TypeId, uint DataSize,
    uint StreamSize, uint GpuSize, uint? UnitVersion)
{
    public ulong DataOffset { get; init; }
    public ulong StreamOffset { get; init; }
    public ulong GpuOffset { get; init; }
    public DdsTextureMemoryInfo? TextureMemory { get; init; }
}

/// <summary>Lua 提取结果统计：源文件数与字节码文件数。</summary>
public readonly record struct LuaExtractionSummary(int SourceCount, int BytecodeCount);

/// <summary>DDS 贴图的显存占用估算：总字节数与头部字节数。</summary>
public readonly record struct DdsTextureMemoryInfo(long Bytes, int HeaderBytes);
