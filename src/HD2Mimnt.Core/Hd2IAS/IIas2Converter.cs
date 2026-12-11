namespace HD2Mimnt.Core.Hd2IAS;

/// <summary>转换输入。骨骼包为空时走普通替换路线，否则走配对路线。</summary>
/// <param name="PackageAsZip">
/// 是否把成品打成 ZIP。转换后直接入库时为 false：写出文件夹，省掉压缩再解压这一趟；
/// 导出压缩包时才为 true。
/// </param>
/// <param name="ThumbnailPath">
/// 源模组在管理器里的卡片图。带上它成品才有预览图，为空时退回源清单的 <c>IconPath</c>。
/// </param>
public sealed record Ias2ConvertRequest(
    string ModPath,
    string Name,
    string Author,
    string GameDataRoot,
    string OutputDirectory,
    IReadOnlyList<string>? Components = null,
    string? RigPackPath = null,
    bool PackageAsZip = true,
    string? ThumbnailPath = null);

public sealed record Ias2BuildProgress(int Percent, string Stage);

public sealed record Ias2ArtifactResult(string Name, string OutputPath, IReadOnlyList<string>? Notes = null);

/// <summary>扫描结果：分类、说明、补丁组数量与自动找到的骨骼包路径。</summary>
public sealed record Ias2Inspection(Ias2InputKind Kind, string Detail, int Groups, string? RigPack = null);

/// <summary>
/// 模型包识别与转换。实现在 Infrastructure（需要读补丁与骨骼包二进制），
/// 应用层只依赖这个接口，保持分层不变。
/// </summary>
public interface IIas2Converter
{
    /// <summary>读取模组目录，判断它属于哪条转换路线；不可转换时返回 <see cref="Ias2InputKind.Unsupported"/>。</summary>
    Ias2Inspection Inspect(string modPath, CancellationToken token = default);

    /// <summary>执行转换并写出标准 HD2MM 模型：入库写文件夹，导出写 ZIP。</summary>
    Task<Ias2ArtifactResult> BuildAsync(Ias2ConvertRequest request, IProgress<Ias2BuildProgress>? progress,
        CancellationToken token = default);
}
