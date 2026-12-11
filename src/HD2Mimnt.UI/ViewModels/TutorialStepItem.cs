using System.Collections.ObjectModel;
using System.Text.Encodings.Web;
using System.Text.Json;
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
    [NotifyPropertyChangedFor(nameof(NoTarget))]
    [NotifyPropertyChangedFor(nameof(HasTarget))]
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

    /// <summary>自由定位时卡片左上角的归一化 X；null 表示还没拖动过，预览按窗口居中。</summary>
    [ObservableProperty]
    private double? _cardPositionX;

    [ObservableProperty]
    private double? _cardPositionY;

    [ObservableProperty]
    private double _targetPadding = 6;

    [ObservableProperty]
    private bool _advanceOnTargetClick;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ListLabel))]
    [NotifyPropertyChangedFor(nameof(PageText))]
    private int? _pageIndex;

    /// <summary>演示场景：预览该步骤前注入虚拟数据，方便展示依赖真实数据的页面。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDemo))]
    [NotifyPropertyChangedFor(nameof(IsDemoJsonValid))]
    [NotifyPropertyChangedFor(nameof(DemoSummary))]
    private TutorialDemoKind _demoKind = TutorialDemoKind.None;

    /// <summary>演示数据原文（JSON 对象）；由「导入示例数据」写入，保存或预览时解析成配置。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDemoJsonValid))]
    private string _demoJson = string.Empty;

    /// <summary>操作演示脚本：预览时按顺序播放虚拟指针的移动、点击与拖拽。</summary>
    public ObservableCollection<TutorialActionItem> Actions { get; } = [];

    /// <summary>动作脚本播完后是否从头循环。</summary>
    [ObservableProperty]
    private bool _actionLoop;

    public bool HasActions => Actions.Count > 0;

    /// <summary>步骤列表里的动作数量提示，让作者一眼看出这步带动画。</summary>
    public string ActionSummary => Actions.Count == 0
        ? string.Empty
        : UiLocalization.Current.Format("TutorialMaker.ActionCount", Actions.Count);

    public void NotifyActionsChanged()
    {
        OnPropertyChanged(nameof(HasActions));
        OnPropertyChanged(nameof(ActionSummary));
    }

    public bool HasDemo => DemoKind != TutorialDemoKind.None;

    /// <summary>
    /// 勾了演示场景但 JSON 还空着/写错时给出即时反馈，不必等到保存才报错。
    /// 空内容只在“不需要数据”的场景（入列）合法；填了内容就仍必须是 JSON 对象。
    /// </summary>
    public bool IsDemoJsonValid => !HasDemo
        || (string.IsNullOrWhiteSpace(DemoJson)
            ? !TutorialDemoKinds.RequiresData(DemoKind)
            : ParseDemoJson(DemoJson) != null);

    /// <summary>步骤列表与提示用的简短说明：有演示数据时标注出来，避免误以为在展示真实数据。</summary>
    public string DemoSummary => HasDemo
        ? UiLocalization.Current["TutorialMaker.DemoBadge"]
        : string.Empty;

    private List<string> _candidates = [];

    /// <summary>勾选「无需目标区域」之前的定位方式，取消勾选时用它还原。</summary>
    private TutorialTargetKind _kindBeforeNoTarget = TutorialTargetKind.Anchor;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ListLabel))]
    private int _index;

    public bool IsAnchorTarget => TargetKind == TutorialTargetKind.Anchor;

    public bool IsRegionTarget => TargetKind == TutorialTargetKind.Region;

    /// <summary>
    /// 「无需目标区域」勾选状态：勾上后该步骤不再指向任何控件，卡片独立展示，适用于开场介绍。
    /// 取消勾选时恢复勾选前的定位方式，已拾取到的锚点/区域仍然可用，不必重新拾取一次。
    /// </summary>
    public bool NoTarget
    {
        get => TargetKind == TutorialTargetKind.None;
        set
        {
            if (value == NoTarget) return;
            if (value)
            {
                _kindBeforeNoTarget = TargetKind;
                TargetKind = TutorialTargetKind.None;
            }
            else
            {
                TargetKind = _kindBeforeNoTarget == TutorialTargetKind.None
                    ? TutorialTargetKind.Anchor
                    : _kindBeforeNoTarget;
            }

            OnPropertyChanged();
        }
    }

    /// <summary>当前步骤是否需要目标区域；界面据此禁用拾取、隐藏锚点与高亮设置。</summary>
    public bool HasTarget => !NoTarget;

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
            if (TargetKind == TutorialTargetKind.None)
                return UiLocalization.Current["TutorialMaker.NoTargetSummary"];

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

    public static TutorialStepItem FromModel(
        TutorialStepDefinition step,
        int index,
        IReadOnlyList<TutorialActionKindOption>? actionKindOptions = null)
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
            CardPositionX = step.CardPosition?.X,
            CardPositionY = step.CardPosition?.Y,
            TargetPadding = step.TargetPadding,
            AdvanceOnTargetClick = step.AdvanceOnTargetClick,
            PageIndex = step.PageIndex,
            DemoKind = step.Demo?.Kind ?? TutorialDemoKind.None,
            DemoJson = step.Demo?.Data is { } demoData ? FormatDemoJson(demoData) : string.Empty,
            ActionLoop = step.ActionLoop
        };
        item._candidates = [.. step.Target.Candidates];
        foreach (var action in step.Actions)
            item.Actions.Add(TutorialActionItem.FromModel(action, actionKindOptions ?? []));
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
        CardPosition = CardPositionX is { } x && CardPositionY is { } y
            ? new TutorialCardPosition { X = x, Y = y }
            : null,
        TargetPadding = TargetPadding,
        AdvanceOnTargetClick = AdvanceOnTargetClick,
        PageIndex = PageIndex,
        Demo = DemoKind == TutorialDemoKind.None
            ? null
            : new TutorialDemo { Kind = DemoKind, Data = ParseDemoJson(DemoJson) },
        Actions = [.. Actions.Select(action => action.ToModel())],
        ActionLoop = ActionLoop
    };

    /// <summary>当前步骤要注入的演示场景；没选场景时返回 null。</summary>
    public TutorialDemo? ToDemo() => DemoKind == TutorialDemoKind.None
        ? null
        : new TutorialDemo { Kind = DemoKind, Data = ParseDemoJson(DemoJson) };

    /// <summary>把演示数据原文解析成配置；空内容或非对象 JSON 返回 null，由校验报出具体原因。</summary>
    private static JsonElement? ParseDemoJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.Clone()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>导出与展示都用缩进格式，方便作者直接改数值。</summary>
    private static string FormatDemoJson(JsonElement data)
        => JsonSerializer.Serialize(data, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });

    /// <summary>写回一次拾取结果，并同步外观相关通知。</summary>
    public void ApplyPick(TutorialPickResult result)
    {
        TargetKind = result.Kind;
        AnchorKey = result.AnchorKey ?? string.Empty;
        TargetDisplayName = result.DisplayName ?? string.Empty;
        TargetControlType = result.ControlType ?? string.Empty;
        _candidates = [.. result.Candidates];
        Region = result.Region?.Clone();
        // 每次拾取都以本次所在页为准：重复拾取另一个页面的元素后，
        // 页号若停在第一次的值，预览就会“点下一步不切页”。
        if (result.PageIndex is { } pageIndex) PageIndex = pageIndex;

        OnPropertyChanged(nameof(TargetSummary));
        OnPropertyChanged(nameof(IsAnchorTarget));
        OnPropertyChanged(nameof(IsRegionTarget));
        OnPropertyChanged(nameof(NoTarget));
        OnPropertyChanged(nameof(HasTarget));
        OnPropertyChanged(nameof(Candidates));
    }

    /// <summary>语言切换后刷新含占位文案的展示属性。</summary>
    public void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(ListLabel));
        OnPropertyChanged(nameof(PageText));
        OnPropertyChanged(nameof(TargetSummary));
        OnPropertyChanged(nameof(DemoSummary));
        OnPropertyChanged(nameof(ActionSummary));
        foreach (var action in Actions) action.RefreshLocalizedText();
    }

    public void ClearTarget()
    {
        TargetKind = TutorialTargetKind.Anchor;
        _kindBeforeNoTarget = TutorialTargetKind.Anchor;
        AnchorKey = string.Empty;
        TargetDisplayName = string.Empty;
        TargetControlType = string.Empty;
        _candidates = [];
        Region = null;
        OnPropertyChanged(nameof(TargetSummary));
        OnPropertyChanged(nameof(NoTarget));
        OnPropertyChanged(nameof(HasTarget));
        OnPropertyChanged(nameof(Candidates));
    }
}
