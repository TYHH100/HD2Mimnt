namespace HD2Mimnt.Core.Hd2IAS;

/// <summary>工具页里 IAS 2.0 转换的输入分类。</summary>
public enum Ias2InputKind
{
    /// <summary>已经是 IAS 2.0 成品，无需重复转换。</summary>
    Ready,
    /// <summary>含 HD2IndependentRig 配套，可走配对路线（模型 + 骨骼包）。</summary>
    RigPack,
    /// <summary>普通护甲替换，可直接按原版装备目录生成 F4 外观。</summary>
    Ordinary,
    /// <summary>有模型 Unit 但需要配套骨骼包才能绑定。</summary>
    Model,
    /// <summary>清单含多个目录，需要先选择组件。</summary>
    Options,
    /// <summary>不是可转换的护甲模型。</summary>
    Unsupported
}

/// <summary>可转换的模组。<paramref name="RigPack"/> 是自动找到的骨骼包路径（压缩包或目录）。</summary>
public sealed record Ias2Candidate(
    Guid ModId,
    string Name,
    string Path,
    Ias2InputKind Kind,
    string Detail,
    int PatchGroups,
    string? RigPack = null);

public sealed record Ias2Variant(string Id, string Name, IReadOnlyList<string> Folders);

public sealed record Ias2ConversionResult(Guid ModId, string Name, Guid? ProfileId, bool SourceDisabled,
    IReadOnlyList<string>? Notes = null);

public sealed record Ias2ExportResult(string Name, string ArchivePath, IReadOnlyList<string>? Notes = null);

public interface IIas2ConversionService
{
    /// <summary>列出模组库中可转换的模型包，并给出输入分类。</summary>
    Task<IReadOnlyList<Ias2Candidate>> GetCandidatesAsync(CancellationToken token = default);

    /// <summary>只识别一个模组，供右键菜单这类单条入口使用，不必扫描整个模组库。</summary>
    Task<Ias2Inspection> InspectAsync(Guid modId, CancellationToken token = default);

    /// <summary>识别合集模组的多个可转换版本；普通模组返回单个版本。</summary>
    Task<IReadOnlyList<Ias2Variant>> GetVariantsAsync(Guid modId, CancellationToken token = default);

    /// <summary>
    /// 转换为标准 HD2MM 模型 ZIP：导入模组库、打 IAS 2.0 标记，并在当前配置中禁用源模组。
    /// <paramref name="rigPackPath"/> 为空时自动在模组目录里找骨骼包。
    /// </summary>
    Task<Ias2ConversionResult> ConvertAsync(Guid modId, IReadOnlyList<string>? componentFolders = null,
        string? productName = null, string? rigPackPath = null, IProgress<string>? progress = null,
        CancellationToken token = default);

    /// <summary>只导出 ZIP，不导入模组库、不修改当前配置。</summary>
    Task<Ias2ExportResult> ExportAsync(Guid modId, string outputDirectory,
        IReadOnlyList<string>? componentFolders = null, string? productName = null, string? rigPackPath = null,
        IProgress<string>? progress = null, CancellationToken token = default);
}
