using CommunityToolkit.Mvvm.ComponentModel;
using HD2Mimnt.Core.Tutorials;
using HD2Mimnt.UI.Controls;
using HD2Mimnt.UI.Localization;

namespace HD2Mimnt.UI.ViewModels;

/// <summary>动作类型下拉项；语言切换时整体重建。</summary>
public sealed record TutorialActionKindOption(TutorialActionKind Value, string Label);

/// <summary>
/// 一个演示动作的编辑项：类型、起点/终点目标与时长。
/// 起点留空表示跟随步骤目标，作者不必为“点一下当前高亮的按钮”重复拾取。
/// </summary>
public sealed partial class TutorialActionItem : ObservableObject
{
    private readonly IReadOnlyList<TutorialActionKindOption> _kindOptions;
    private TutorialTarget? _source;
    private TutorialTarget? _destination;

    public TutorialActionItem(TutorialActionKind kind, IReadOnlyList<TutorialActionKindOption> kindOptions)
    {
        _kindOptions = kindOptions;
        _kind = kind;
        _durationMs = TutorialAction.DefaultDuration(kind);
        _kindSelection = kindOptions.FirstOrDefault(option => option.Value == kind);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KindLabel))]
    [NotifyPropertyChangedFor(nameof(IsDrag))]
    private TutorialActionKind _kind;

    [ObservableProperty]
    private double _durationMs;

    [ObservableProperty]
    private TutorialActionKindOption? _kindSelection;

    public bool IsDrag => Kind == TutorialActionKind.Drag;

    public string KindLabel => KindLabelOf(Kind);

    /// <summary>起点摘要：未指定时明确写“跟随步骤目标”，避免看起来像漏配。</summary>
    public string SourceSummary => _source == null
        ? UiLocalization.Current["TutorialMaker.Action.FollowStep"]
        : Describe(_source);

    public string DestinationSummary => _destination == null
        ? UiLocalization.Current["TutorialMaker.Action.DestinationUnset"]
        : Describe(_destination);

    public bool HasDestination => _destination != null;

    public static string KindLabelOf(TutorialActionKind kind) => kind switch
    {
        TutorialActionKind.Move => UiLocalization.Current["TutorialMaker.Action.Move"],
        TutorialActionKind.Click => UiLocalization.Current["TutorialMaker.Action.Click"],
        TutorialActionKind.DoubleClick => UiLocalization.Current["TutorialMaker.Action.DoubleClick"],
        TutorialActionKind.Drag => UiLocalization.Current["TutorialMaker.Action.Drag"],
        TutorialActionKind.Scroll => UiLocalization.Current["TutorialMaker.Action.Scroll"],
        TutorialActionKind.Wait => UiLocalization.Current["TutorialMaker.Action.Wait"],
        _ => UiLocalization.Current["TutorialMaker.Action.Move"]
    };

    partial void OnKindSelectionChanged(TutorialActionKindOption? value)
    {
        if (value == null || Kind == value.Value) return;
        Kind = value.Value;
        // 换类型时回到该类型的建议时长，避免把“拖动 1.4 秒”带到单击上。
        DurationMs = TutorialAction.DefaultDuration(value.Value);
    }

    partial void OnKindChanged(TutorialActionKind value)
    {
        var option = _kindOptions.FirstOrDefault(item => item.Value == value);
        if (option != null && !ReferenceEquals(option, KindSelection)) KindSelection = option;
        OnPropertyChanged(nameof(KindLabel));
        OnPropertyChanged(nameof(IsDrag));
    }

    /// <summary>写入一次起点拾取结果。</summary>
    public void ApplySourcePick(TutorialPickResult result)
    {
        _source = result.ToTarget();
        OnPropertyChanged(nameof(SourceSummary));
    }

    /// <summary>写入一次终点拾取结果（仅拖动使用）。</summary>
    public void ApplyDestinationPick(TutorialPickResult result)
    {
        _destination = result.ToTarget();
        OnPropertyChanged(nameof(DestinationSummary));
        OnPropertyChanged(nameof(HasDestination));
    }

    public void ClearDestination()
    {
        _destination = null;
        OnPropertyChanged(nameof(DestinationSummary));
        OnPropertyChanged(nameof(HasDestination));
    }

    public TutorialAction ToModel() => new()
    {
        Kind = Kind,
        Target = _source?.Clone(),
        ToTarget = Kind == TutorialActionKind.Drag ? _destination?.Clone() : null,
        DurationMs = DurationMs
    };

    public static TutorialActionItem FromModel(TutorialAction action, IReadOnlyList<TutorialActionKindOption> kindOptions)
    {
        var item = new TutorialActionItem(action.Kind, kindOptions)
        {
            DurationMs = action.DurationMs > 0 ? action.DurationMs : TutorialAction.DefaultDuration(action.Kind)
        };
        item._source = action.Target?.Clone();
        item._destination = action.ToTarget?.Clone();
        return item;
    }

    public void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(KindLabel));
        OnPropertyChanged(nameof(SourceSummary));
        OnPropertyChanged(nameof(DestinationSummary));
    }

    /// <summary>语言切换后下拉项是新建的实例：把选中项指到新列表里的同值项。</summary>
    public void SyncKindOptions()
        => KindSelection = _kindOptions.FirstOrDefault(option => option.Value == Kind);

    private static string Describe(TutorialTarget target)
    {
        if (target.Kind == TutorialTargetKind.Region)
            return UiLocalization.Current["TutorialMaker.Action.Region"];
        var name = string.IsNullOrWhiteSpace(target.DisplayName)
            ? target.EnumerateAnchorKeys() is { Count: > 0 } keys
                ? TutorialAnchorKeys.Split(keys[0]).Value
                : string.Empty
            : target.DisplayName;
        return string.IsNullOrWhiteSpace(target.ControlType) ? name : $"{name} · {target.ControlType}";
    }
}
