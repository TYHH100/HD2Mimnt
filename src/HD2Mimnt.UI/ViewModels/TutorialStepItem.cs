using CommunityToolkit.Mvvm.ComponentModel;
using HD2Mimnt.Core.Tutorials;
using HD2Mimnt.UI.Controls;
using HD2Mimnt.UI.Localization;

namespace HD2Mimnt.UI.ViewModels;

/// <summary>
/// 步骤编辑项：把配置模型包装成可双向绑定的对象，
/// 只保存界面需要改动的字段，保存时再拼回 <see cref="TutorialStepDefinition"/>。
/// </summary>
public partial class TutorialStepItem : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ListLabel))]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _body = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnchorTarget))]
    [NotifyPropertyChangedFor(nameof(IsRegionTarget))]
    [NotifyPropertyChangedFor(nameof(TargetSummary))]
    private TutorialTargetKind _targetKind = TutorialTargetKind.Anchor;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TargetSummary))]
    private string _anchorKey = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TargetSummary))]
    private string _targetDisplayName = string.Empty;

    [ObservableProperty]
    private string _targetControlType = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TargetSummary))]
    private TutorialRegion? _region;

    [ObservableProperty]
    private TutorialCardPlacement _cardPlacement = TutorialCardPlacement.Auto;

    [ObservableProperty]
    private double _targetPadding = 6;

    [ObservableProperty]
    private bool _advanceOnTargetClick;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ListLabel))]
    [NotifyPropertyChangedFor(nameof(PageText))]
    private int? _pageIndex;

    private List<string> _candidates = [];

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ListLabel))]
    private int _index;

    public bool IsAnchorTarget => TargetKind == TutorialTargetKind.Anchor;

    public bool IsRegionTarget => TargetKind == TutorialTargetKind.Region;

    /// <summary>列表里的一行：序号 + 标题（空标题时用占位文案）。</summary>
    public string ListLabel
    {
        get
        {
            var text = string.IsNullOrWhiteSpace(Title)
                ? UiLocalization.Current["TutorialMaker.UntitledStep"]
                : Title.Trim();
            return $"{Index + 1}. {text}";
        }
    }

    public string PageText => PageIndex is { } index
        ? UiLocalization.Current.Format("TutorialMaker.PageText", index)
        : UiLocalization.Current["TutorialMaker.PageUnspecified"];

    /// <summary>目标摘要：制作器用它一眼看出步骤指向哪里。</summary>
    public string TargetSummary
    {
        get
        {
            if (TargetKind == TutorialTargetKind.Region)
            {
                var region = Region;
                if (region is not { IsUsable: true })
                    return UiLocalization.Current["TutorialMaker.TargetUnset"];
                return UiLocalization.Current.Format(
                    "TutorialMaker.RegionSummary",
                    Math.Round(region.X * 100, 1),
                    Math.Round(region.Y * 100, 1),
                    Math.Round(region.Width * 100, 1),
                    Math.Round(region.Height * 100, 1));
            }

            if (string.IsNullOrWhiteSpace(AnchorKey))
                return UiLocalization.Current["TutorialMaker.TargetUnset"];

            var name = string.IsNullOrWhiteSpace(TargetDisplayName)
                ? TutorialAnchorKeys.Split(AnchorKey).Value
                : TargetDisplayName;
            return string.IsNullOrWhiteSpace(TargetControlType) ? name : $"{name} · {TargetControlType}";
        }
    }

    /// <summary>预览与保存共用的定位信息。</summary>
    public IReadOnlyList<string> Candidates => _candidates;

    public static TutorialStepItem FromModel(TutorialStepDefinition step, int index)
    {
        var item = new TutorialStepItem
        {
            Id = step.Id,
            Index = index,
            Title = step.Title,
            Body = step.Body,
            TargetKind = step.Target.Kind,
            AnchorKey = step.Target.AnchorKey ?? string.Empty,
            TargetDisplayName = step.Target.DisplayName ?? string.Empty,
            TargetControlType = step.Target.ControlType ?? string.Empty,
            Region = step.Target.Region?.Clone(),
            CardPlacement = step.CardPlacement,
            TargetPadding = step.TargetPadding,
            AdvanceOnTargetClick = step.AdvanceOnTargetClick,
            PageIndex = step.PageIndex
        };
        item._candidates = [.. step.Target.Candidates];
        return item;
    }

    public TutorialStepDefinition ToModel() => new()
    {
        Id = Id,
        Title = Title?.Trim() ?? string.Empty,
        Body = Body?.Trim() ?? string.Empty,
        Target = new TutorialTarget
        {
            Kind = TargetKind,
            AnchorKey = TargetKind == TutorialTargetKind.Anchor && !string.IsNullOrWhiteSpace(AnchorKey)
                ? AnchorKey.Trim()
                : null,
            Candidates = [.. _candidates],
            Region = TargetKind == TutorialTargetKind.Region ? Region?.Clone() : null,
            DisplayName = string.IsNullOrWhiteSpace(TargetDisplayName) ? null : TargetDisplayName,
            ControlType = string.IsNullOrWhiteSpace(TargetControlType) ? null : TargetControlType
        },
        CardPlacement = CardPlacement,
        TargetPadding = TargetPadding,
        AdvanceOnTargetClick = AdvanceOnTargetClick,
        PageIndex = PageIndex
    };

    /// <summary>写回一次拾取结果，并同步外观相关通知。</summary>
    public void ApplyPick(TutorialPickResult result)
    {
        TargetKind = result.Kind;
        AnchorKey = result.AnchorKey ?? string.Empty;
        TargetDisplayName = result.DisplayName ?? string.Empty;
        TargetControlType = result.ControlType ?? string.Empty;
        _candidates = [.. result.Candidates];
        Region = result.Region?.Clone();
        if (PageIndex == null) PageIndex = result.PageIndex;

        OnPropertyChanged(nameof(TargetSummary));
        OnPropertyChanged(nameof(IsAnchorTarget));
        OnPropertyChanged(nameof(IsRegionTarget));
        OnPropertyChanged(nameof(Candidates));
    }

    /// <summary>语言切换后刷新含占位文案的展示属性。</summary>
    public void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(ListLabel));
        OnPropertyChanged(nameof(PageText));
        OnPropertyChanged(nameof(TargetSummary));
    }

    public void ClearTarget()
    {
        TargetKind = TutorialTargetKind.Anchor;
        AnchorKey = string.Empty;
        TargetDisplayName = string.Empty;
        TargetControlType = string.Empty;
        _candidates = [];
        Region = null;
        OnPropertyChanged(nameof(TargetSummary));
        OnPropertyChanged(nameof(Candidates));
    }
}
