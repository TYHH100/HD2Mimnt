namespace HD2Mimnt.Core.ModelConversion;

/// <summary>成品的一个互斥选项，对应源模组 V1 选项下的一个分支。</summary>
public sealed record Hd2ClOptionChoice(string Name, string? Image, string SourceDirectory);

/// <summary>成品的一个互斥选项组，对应源模组的一个 V1 选项；分支目录里只允许材质与贴图。</summary>
public sealed record Hd2ClOptionGroup(string Name, string? Description, string? Image, bool Enabled,
    int DefaultIndex, IReadOnlyList<Hd2ClOptionChoice> Choices);

/// <summary>一次 HD2CL 产物构建的结果。</summary>
public sealed record Hd2ClArtifactResult(string Name, string OutputDirectory);

/// <summary>合集模组拆分出的一个版本计划：版本标识、显示名与包含的组件目录。</summary>
public sealed record Hd2ClVariantPlan(string Id, string Name, IReadOnlyList<string> Folders);

/// <summary>一次 HD2CL 产物构建所需的全部输入；路径均由主程序解析后传入。</summary>
public sealed record Hd2ClArtifactRequest(
    string Seed,
    string Name,
    string Author,
    string Description,
    string ModPath,
    string GameDataRoot,
    string OutputDirectory,
    string? ThumbnailPath = null,
    string? ManifestIconPath = null,
    IReadOnlyList<string>? ComponentSelection = null,
    IReadOnlyList<Hd2ClOptionGroup>? OptionGroups = null);

/// <summary>产物构建进度：完成百分比、当前阶段与可选的明细。</summary>
public readonly record struct Hd2ClBuildProgress(double Percent, string Stage, string? Message = null);
