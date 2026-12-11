namespace HD2Mimnt.Core.ModelConversion.Mmd;

/// <summary>MMD 转换时对单个资源的替换声明（把 Later 资源覆盖到 Type/Id 上）。</summary>
public sealed record MmdResourceOverride(string Type, string Id, string Later);

public sealed record MmdInspectionTrack(
    string Id, string Title, int Fps, double Duration, string IdlePlayback, int Frames,
    bool Music, bool Camera, IReadOnlyList<string> OriginalSlots, string Playback);

public sealed record MmdInspection(
    string Kind, string Name, string Source, IReadOnlyList<MmdSourceOption> SourceOptions,
    string? SelectedOption, string IdlePlayback, string Status, IReadOnlyList<MmdInspectionTrack> Tracks,
    IReadOnlyList<string> Warnings, IReadOnlyList<MmdResourceOverride> Overrides,
    int OutputNativeReplacements, IReadOnlyList<string> UnreferencedPatches, bool HasPreview);

public sealed record MmdConvertResult(
    string OutputDirectory, string Id, string Title, string Delivery, int Fps, string IdlePlayback,
    int Frames, double Duration, IReadOnlyList<string> OriginalSlots, int Resources);

/// <summary>检查阶段识别出的可选源（同一动画的多套候选素材）。</summary>
public sealed record MmdSourceOption(string Key, string Name, IReadOnlyList<string> Patches);
