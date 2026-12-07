using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using HD2Mimnt.Core.Tutorials;
using HD2Mimnt.UI.Localization;

namespace HD2Mimnt.UI.Controls;

/// <summary>
/// 引导预览层：按步骤高亮真实控件或框选区域，并显示说明卡片。
/// 只呈现与切页，不执行被高亮的控件；点击目标是否前进由步骤配置决定。
/// </summary>
public partial class TutorialGuideOverlay : UserControl
{
    private const double CardGap = 16;
    private const double CardMaxWidth = 360;
    private const double CardMinWidth = 280;

    private readonly List<TutorialStepDefinition> _steps = [];
    private int _index;
    private bool _sessionActive;
    private bool _updateQueued;

    public TutorialGuideOverlay()
    {
        InitializeComponent();
        LayoutUpdated += (_, _) =>
        {
            if (!_sessionActive) return;
            QueueUpdate();
        };
        AddHandler(PointerPressedEvent, (_, _) => Focus(), RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        TargetClickZone.AddHandler(PointerPressedEvent, OnTargetClickZonePressed, RoutingStrategies.Tunnel);
        DetachedFromVisualTree += (_, _) => Hide();
    }

    /// <summary>被引导的界面根（主窗口内容区）。</summary>
    public static readonly StyledProperty<Control?> SourceProperty =
        AvaloniaProperty.Register<TutorialGuideOverlay, Control?>(nameof(Source));

    public Control? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <summary>切页委托：预览目标不在当前页时先切到目标页，再定位控件。</summary>
    public Func<int, Task>? NavigateToPageAsync { get; set; }

    /// <summary>预览结束（走完步骤、关闭或按 Esc）。</summary>
    public event EventHandler? SessionEnded;

    public bool IsSessionActive => _sessionActive;

    public int CurrentIndex => _index;

    public void Show(TutorialDefinition definition, int startIndex)
    {
        ArgumentNullException.ThrowIfNull(definition);
        _steps.Clear();
        _steps.AddRange(definition.Clone().Normalize().Steps);
        if (_steps.Count == 0) return;

        _index = Math.Clamp(startIndex, 0, _steps.Count - 1);
        _sessionActive = true;
        IsVisible = true;
        Dispatcher.UIThread.Post(() => { if (_sessionActive) Focus(); }, DispatcherPriority.Input);
        ApplyStep(navigate: true);
    }

    public void Hide()
    {
        if (!_sessionActive && !IsVisible) return;
        _sessionActive = false;
        IsVisible = false;
        _steps.Clear();
        Card.IsVisible = false;
        TargetFrame.IsVisible = false;
        TargetClickZone.IsVisible = false;
        UnavailableHint.IsVisible = false;
        foreach (var scrim in Scrims()) scrim.IsVisible = false;
    }

    private IEnumerable<Rectangle> Scrims()
    {
        yield return ScrimTop;
        yield return ScrimBottom;
        yield return ScrimLeft;
        yield return ScrimRight;
    }

    private void ApplyStep(bool navigate)
    {
        if (!_sessionActive) return;
        var step = _steps[_index];
        CardTitle.Text = step.Title;
        CardBody.Text = step.Body;
        CardCounter.Text = $"{_index + 1} / {_steps.Count}";
        PreviousButton.IsEnabled = _index > 0;
        NextButton.Content = _index < _steps.Count - 1
            ? UiLocalization.Current["TutorialMaker.NextStep"]
            : UiLocalization.Current["TutorialMaker.Finish"];
        Card.IsVisible = true;
        TargetClickZone.IsVisible = step.AdvanceOnTargetClick;

        if (navigate && step.PageIndex is { } pageIndex && NavigateToPageAsync != null)
            _ = NavigateToPageAsync(pageIndex);

        // 切页与滚动都在布局之后生效，定位延后一拍再算一次，最终由 LayoutUpdated 兜底。
        Dispatcher.UIThread.Post(UpdateTarget, DispatcherPriority.Loaded);
        Dispatcher.UIThread.Post(UpdateTarget, DispatcherPriority.Background);
    }

    private void QueueUpdate()
    {
        if (_updateQueued) return;
        _updateQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _updateQueued = false;
            UpdateTarget();
        }, DispatcherPriority.Background);
    }

    private void UpdateTarget()
    {
        if (!_sessionActive || _steps.Count == 0) return;
        var step = _steps[_index];
        var source = Source;
        if (source == null || Bounds.Width <= 0 || Bounds.Height <= 0) return;

        var raw = TutorialTargetResolver.Measure(this, source, step.Target);
        var hole = raw is { } rect ? rect.Inflate(Math.Clamp(step.TargetPadding, 0, 48)) : (Rect?)null;
        if (hole is { } value)
        {
            var control = TutorialTargetResolver.Resolve(source, step.Target);
            if (control != null) control.BringIntoView();
            value = value.Intersect(Bounds);
            if (value.Width < 2 || value.Height < 2) hole = null;
            else hole = value;
        }

        UnavailableHint.IsVisible = hole == null;
        PositionScrims(hole);
        PositionFrame(hole);
        PositionClickZone(step, hole);
        PositionCard(step, hole);
    }

    private void PositionScrims(Rect? hole)
    {
        var full = new Rect(0, 0, Bounds.Width, Bounds.Height);
        if (hole is not { } target)
        {
            SetRect(ScrimTop, full);
            ScrimBottom.IsVisible = false;
            ScrimLeft.IsVisible = false;
            ScrimRight.IsVisible = false;
            return;
        }

        SetRect(ScrimTop, new Rect(0, 0, full.Width, Math.Max(0, target.Y)));
        SetRect(ScrimBottom, new Rect(0, target.Bottom, full.Width, Math.Max(0, full.Height - target.Bottom)));
        SetRect(ScrimLeft, new Rect(0, target.Y, Math.Max(0, target.X), target.Height));
        SetRect(ScrimRight, new Rect(target.Right, target.Y, Math.Max(0, full.Width - target.Right), target.Height));
    }

    private void PositionFrame(Rect? hole)
    {
        if (hole is not { } target)
        {
            TargetFrame.IsVisible = false;
            return;
        }

        SetRect(TargetFrame, target);
        TargetFrame.IsVisible = true;
    }

    private void PositionClickZone(TutorialStepDefinition step, Rect? hole)
    {
        if (!step.AdvanceOnTargetClick || hole is not { } target)
        {
            TargetClickZone.IsVisible = false;
            return;
        }

        SetRect(TargetClickZone, target);
        TargetClickZone.IsVisible = true;
    }

    private void PositionCard(TutorialStepDefinition step, Rect? hole)
    {
        var width = Math.Clamp(Bounds.Width - 24, CardMinWidth, CardMaxWidth);
        Card.Width = width;
        Card.Measure(new Size(width, double.PositiveInfinity));
        var height = Card.DesiredSize.Height;

        if (hole is not { } target)
        {
            Canvas.SetLeft(Card, Math.Max(12, (Bounds.Width - width) / 2));
            Canvas.SetTop(Card, Math.Max(12, (Bounds.Height - height) / 2));
            return;
        }

        var placement = step.CardPlacement == TutorialCardPlacement.Auto
            ? ChooseAutoPlacement(target, width, height)
            : step.CardPlacement;

        var (left, top) = placement switch
        {
            TutorialCardPlacement.Right when target.Right + CardGap + width <= Bounds.Width - 12 =>
                (target.Right + CardGap, target.Y),
            TutorialCardPlacement.Left when target.X - CardGap - width >= 12 =>
                (target.X - CardGap - width, target.Y),
            TutorialCardPlacement.Bottom when target.Bottom + CardGap + height <= Bounds.Height - 12 =>
                (target.X, target.Bottom + CardGap),
            TutorialCardPlacement.Top when target.Y - CardGap - height >= 12 =>
                (target.X, target.Y - CardGap - height),
            _ => ChooseFallback(target, width, height)
        };

        Canvas.SetLeft(Card, Math.Clamp(left, 12, Math.Max(12, Bounds.Width - width - 12)));
        Canvas.SetTop(Card, Math.Clamp(top, 12, Math.Max(12, Bounds.Height - height - 12)));
    }

    private TutorialCardPlacement ChooseAutoPlacement(Rect target, double width, double height)
    {
        if (target.Right + CardGap + width <= Bounds.Width - 12) return TutorialCardPlacement.Right;
        if (target.X - CardGap - width >= 12) return TutorialCardPlacement.Left;
        if (target.Bottom + CardGap + height <= Bounds.Height - 12) return TutorialCardPlacement.Bottom;
        if (target.Y - CardGap - height >= 12) return TutorialCardPlacement.Top;
        return TutorialCardPlacement.Bottom;
    }

    private (double Left, double Top) ChooseFallback(Rect target, double width, double height)
    {
        if (target.Bottom + CardGap + height <= Bounds.Height - 12)
            return (target.X, target.Bottom + CardGap);
        if (target.Y - CardGap - height >= 12)
            return (target.X, target.Y - CardGap - height);
        return (target.X, Math.Max(12, Bounds.Height - height - 12));
    }

    private static void SetRect(Control control, Rect rect)
    {
        Canvas.SetLeft(control, rect.X);
        Canvas.SetTop(control, rect.Y);
        control.Width = Math.Max(0, rect.Width);
        control.Height = Math.Max(0, rect.Height);
        control.IsVisible = rect.Width > 0 && rect.Height > 0;
    }

    private void OnTargetClickZonePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_sessionActive) return;
        e.Handled = true;
        var step = _steps[_index];
        if (step.AdvanceOnTargetClick) Next();
    }

    private void OnNextClick(object? sender, RoutedEventArgs e) => Next();

    private void OnPreviousClick(object? sender, RoutedEventArgs e)
    {
        if (!_sessionActive || _index == 0) return;
        _index--;
        ApplyStep(navigate: true);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => CloseSession();

    private void Next()
    {
        if (!_sessionActive) return;
        if (_index < _steps.Count - 1)
        {
            _index++;
            ApplyStep(navigate: true);
            return;
        }

        CloseSession();
    }

    private void CloseSession()
    {
        if (!_sessionActive) return;
        Hide();
        SessionEnded?.Invoke(this, EventArgs.Empty);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_sessionActive) return;
        switch (e.Key)
        {
            case Key.Escape:
                CloseSession();
                break;
            case Key.Right:
            case Key.Down:
            case Key.Enter:
                Next();
                break;
            case Key.Left:
            case Key.Up:
                if (_index > 0)
                {
                    _index--;
                    ApplyStep(navigate: true);
                }
                break;
            default:
                return;
        }

        e.Handled = true;
    }
}
