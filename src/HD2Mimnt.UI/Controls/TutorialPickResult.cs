using HD2Mimnt.Core.Tutorials;

namespace HD2Mimnt.UI.Controls;

/// <summary>制作器一次拾取的结果；制作器据此写回步骤目标。</summary>
public sealed record TutorialPickResult(
    TutorialTargetKind Kind,
    string? AnchorKey,
    IReadOnlyList<string> Candidates,
    TutorialRegion? Region,
    string? DisplayName,
    string? ControlType,
    int? PageIndex)
{
    public TutorialTarget ToTarget() => new()
    {
        Kind = Kind,
        AnchorKey = AnchorKey,
        Candidates = [.. Candidates],
        Region = Region,
        DisplayName = DisplayName,
        ControlType = ControlType
    };
}
