using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using HD2Mimnt.Core.Tutorials;
using HD2Mimnt.UI.Localization;
using HD2Mimnt.UI.Services;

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
    private int _stepVersion;
    private bool _sessionActive;
    private bool _updateQueued;
    /// <summary>本步骤的演示数据是否真的注入成功；卡片据此显示“演示数据”徽标或失败说明。</summary>
    private bool _demoInjected;
    private bool _demoUnavailable;
    private Point? _cardPressOrigin;
    private (double Left, double Top) _cardDragOrigin;
    private bool _cardDragging;

    /// <summary>当前步骤的动作演示时间轴；空脚本时保持停止。</summary>
    private readonly TutorialActionPlayback _playback = new();
    private DispatcherTimer? _actionTimer;
    private string _playbackStepId = string.Empty;
    private long _lastPlaybackRefresh;
    private long _lastTickTimestamp;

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
        // 说明卡片可拖动：按钮自己会把按下事件标记 Handled，因此点按钮不会误触发拖动。
        Card.AddHandler(PointerPressedEvent, OnCardPointerPressed, RoutingStrategies.Bubble);
        Card.AddHandler(PointerMovedEvent, OnCardPointerMoved, RoutingStrategies.Bubble, handledEventsToo: true);
        Card.AddHandler(PointerReleasedEvent, OnCardPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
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

    /// <summary>
    /// 演示数据注入：步骤切换时先让场景准备好虚拟数据，再切页与定位，
    /// 否则第一次测量会落空、高亮要等下一次布局才出现。
    /// 返回 false 表示场景缺数据或注入失败，卡片上提示作者，避免“以为虚拟数据在、其实没进来”。
    /// </summary>
    public Func<TutorialStepDefinition, Task<bool>>? EnsureDemoAsync { get; set; }

    /// <summary>预览结束（走完步骤、关闭或按 Esc）。</summary>
    public event EventHandler? SessionEnded;

    /// <summary>拖动卡片后回传归一化位置：拖动即把该步骤切换为自由定位。</summary>
    public event EventHandler<TutorialCardMovedEventArgs>? CardMoved;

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
        _stepVersion++;
        IsVisible = false;
        _steps.Clear();
        _demoInjected = false;
        _demoUnavailable = false;
        DemoBadge.IsVisible = false;
        DemoUnavailableHint.IsVisible = false;
        _cardPressOrigin = null;
        _cardDragging = false;
        Cursor = Cursor.Default;
        StopPlayback();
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
        if (EnsureDemoAsync == null)
        {
            _demoInjected = false;
            _demoUnavailable = false;
            ApplyStepCore(navigate);
            return;
        }

        // 注入演示数据是异步的：期间用户可能已经翻页或退出，用版本号丢弃过期的应用。
        var version = ++_stepVersion;
        _ = ApplyStepWithDemoAsync(_steps[_index], navigate, version);
    }

    private async Task ApplyStepWithDemoAsync(TutorialStepDefinition step, bool navigate, int version)
    {
        var ready = false;
        try
        {
            ready = await EnsureDemoAsync!(step);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 演示数据只影响展示，注入失败仍按真实数据继续引导。
            System.Diagnostics.Debug.WriteLine($"演示数据注入失败：{ex.Message}");
        }

        if (!_sessionActive || version != _stepVersion) return;

        // 只有步骤确实要求演示时才显示反馈；场景没注册或数据不对都要明说，
        // 否则作者会以为“虚拟数据已经在里面了”，实际看到的是真实库。
        var wantsDemo = step.Demo is { Kind: not TutorialDemoKind.None };
        _demoInjected = wantsDemo && ready;
        _demoUnavailable = wantsDemo && !ready;

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_sessionActive && version == _stepVersion) ApplyStepCore(navigate);
            }, DispatcherPriority.Loaded);
            return;
        }

        ApplyStepCore(navigate);
    }

    private void ApplyStepCore(bool navigate)
    {
        if (!_sessionActive) return;
        var step = _steps[_index];
        // 回到同一步骤（上一页/下一页）时动画要重新播一遍，先停掉上一轮。
        StopPlayback();
        CardTitle.Text = step.Title;
        CardBody.Text = step.Body;
        CardCounter.Text = $"{_index + 1} / {_steps.Count}";
        PreviousButton.IsEnabled = _index > 0;
        NextButton.Content = _index < _steps.Count - 1
            ? UiLocalization.Current["TutorialMaker.NextStep"]
            : UiLocalization.Current["TutorialMaker.Finish"];
        Card.IsVisible = true;
        DemoBadge.IsVisible = _demoInjected;
        DemoUnavailableHint.IsVisible = _demoUnavailable;
        ReplayButton.IsVisible = step.Actions.Count > 0;
        TargetClickZone.IsVisible = step.AdvanceOnTargetClick;

        // 演示场景自己负责把界面切到它需要的页面（虚拟模组详情会切到模组库），
        // 这里再按 pageIndex 切一次会把刚注入的虚拟界面切走。
        // 入列场景不接管切页：它把模组放进列表，仍按步骤页号跳到目标页（通常是模组库）。
        var demoKind = step.Demo?.Kind;
        var demoActive = demoKind is { } kind && TutorialDemoKinds.ManagesNavigation(kind);
        if (navigate && !demoActive && NavigateToPageAsync != null)
        {
            if (step.PageIndex is { } pageIndex) _ = NavigateToPageAsync(pageIndex);
            // 入列场景没有记录页号（例如「无需目标」步骤保存时被清空）时不能留在当前页：
            // 虚拟模组只存在于模组库列表，留在工具页之类的地方就什么也看不到。
            else if (demoKind == TutorialDemoKind.ModListed)
                _ = NavigateToPageAsync(ModDetailDemoScene.LibraryPageIndex);
        }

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

        // 无目标步骤（开场介绍）：整窗遮罩、卡片居中，不去解析任何控件。
        var targetless = step.Target.Kind == TutorialTargetKind.None;
        var raw = targetless ? null : TutorialTargetResolver.Measure(this, source, step.Target);
        var hole = raw is { } rect ? rect.Inflate(Math.Clamp(step.TargetPadding, 0, 48)) : (Rect?)null;
        if (hole is { } value)
        {
            var control = TutorialTargetResolver.Resolve(source, step.Target);
            if (control != null) control.BringIntoView();
            value = value.Intersect(Bounds);
            if (value.Width < 2 || value.Height < 2) hole = null;
            else hole = value;
        }

        // 没有挖洞有两种含义：配置为无目标（正常），或目标控件已消失（需要提示）。
        UnavailableHint.IsVisible = !targetless && hole == null;
        PositionScrims(hole);
        PositionFrame(hole);
        PositionClickZone(step, hole);
        PositionCard(step, hole);
        SyncPlayback(step);
    }

    // ── 操作演示动画 ──

    /// <summary>
    /// 步骤切换时装载动作脚本，布局变化时按节奏重新量一次目标。
    /// 指针位置每秒刷新多次，每帧全树解析锚点代价太高，所以只在布局变动后限频刷新。
    /// </summary>
    private void SyncPlayback(TutorialStepDefinition step)
    {
        if (!_sessionActive) return;
        if (step.Actions.Count == 0)
        {
            if (_playbackStepId.Length > 0) StopPlayback();
            return;
        }

        if (_playbackStepId != step.Id || !_playback.HasActions)
        {
            StartPlayback(step);
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (now - _lastPlaybackRefresh < Stopwatch.Frequency / 2) return;
        _lastPlaybackRefresh = now;
        _playback.Refresh(new Rect(Bounds.Size));
        RenderPlayback();
    }

    private void StartPlayback(TutorialStepDefinition step)
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;

        _playback.Load(
            step.Actions,
            ResolveActionSource,
            ResolveActionDestination,
            new Rect(Bounds.Size),
            step.ActionLoop);
        _playbackStepId = step.Id;
        _lastPlaybackRefresh = Stopwatch.GetTimestamp();

        if (!_playback.HasActions)
        {
            ActionLayer.IsVisible = false;
            return;
        }

        _lastTickTimestamp = 0;
        if (_actionTimer == null)
        {
            _actionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _actionTimer.Tick += OnActionTick;
        }

        _actionTimer.Start();
        RenderPlayback();
    }

    /// <summary>动作起点：动作自己没配目标时跟随步骤目标。</summary>
    private Rect? ResolveActionSource(TutorialAction action)
    {
        if (Source is not { } source) return null;
        var target = action.Target ?? _steps[_index].Target;
        if (target.Kind == TutorialTargetKind.None) return null;
        return TutorialTargetResolver.Measure(this, source, target);
    }

    private Rect? ResolveActionDestination(TutorialAction action)
    {
        if (Source is not { } source || action.ToTarget is not { } target) return null;
        return TutorialTargetResolver.Measure(this, source, target);
    }

    private void OnActionTick(object? sender, EventArgs e)
    {
        var now = Stopwatch.GetTimestamp();
        var delta = _lastTickTimestamp == 0
            ? TimeSpan.FromMilliseconds(16)
            : TimeSpan.FromSeconds((now - _lastTickTimestamp) / (double)Stopwatch.Frequency);
        _lastTickTimestamp = now;

        _playback.Advance(delta);
        RenderPlayback();

        // 不循环时播完就停：最后一帧画完再隐藏，别让指针一直压在界面上。
        if (_playback.IsFinished) _actionTimer?.Stop();
    }

    private void StopPlayback()
    {
        _actionTimer?.Stop();
        _lastTickTimestamp = 0;
        _playback.Clear();
        _playbackStepId = string.Empty;
        _lastPlaybackRefresh = 0;
        ActionLayer.IsVisible = false;
        Pointer.IsVisible = false;
        PointerHalo.IsVisible = false;
        ClickRipple.IsVisible = false;
        DragTrail.IsVisible = false;
        ScrollBadge.IsVisible = false;
    }

    private void RenderPlayback()
    {
        if (!_playback.CursorVisible || _playback.IsFinished)
        {
            ActionLayer.IsVisible = false;
            return;
        }

        ActionLayer.IsVisible = true;
        var cursor = _playback.Cursor;
        Pointer.IsVisible = true;
        Canvas.SetLeft(Pointer, cursor.X - 2);
        Canvas.SetTop(Pointer, cursor.Y - 2);

        PointerHalo.IsVisible = _playback.IsPressed;
        if (PointerHalo.IsVisible)
        {
            Canvas.SetLeft(PointerHalo, cursor.X - PointerHalo.Width / 2);
            Canvas.SetTop(PointerHalo, cursor.Y - PointerHalo.Height / 2);
        }

        if (_playback.Click is { } click)
        {
            // 波纹随进度扩散并淡出，读起来就是“按下去又松开”。
            var size = 18 + 28 * click.Progress;
            ClickRipple.IsVisible = true;
            ClickRipple.Width = size;
            ClickRipple.Height = size;
            ClickRipple.Opacity = Math.Clamp(1 - click.Progress, 0, 1);
            Canvas.SetLeft(ClickRipple, click.At.X - size / 2);
            Canvas.SetTop(ClickRipple, click.At.Y - size / 2);
        }
        else
        {
            ClickRipple.IsVisible = false;
        }

        if (_playback.Drag is { } drag)
        {
            DragTrail.IsVisible = true;
            DragTrail.StartPoint = drag.From;
            DragTrail.EndPoint = drag.To;
            DragTrail.Opacity = drag.Progress < 0.85
                ? 0.9
                : Math.Clamp((1 - drag.Progress) / 0.15, 0, 1) * 0.9;
        }
        else
        {
            DragTrail.IsVisible = false;
        }

        if (_playback.Scroll is { } scroll)
        {
            ScrollBadge.IsVisible = true;
            // 上下轻微起伏，替代滚轮图标的循环旋转。
            var offset = Math.Sin(scroll.Progress * Math.PI * 4) * 4;
            Canvas.SetLeft(ScrollBadge, scroll.At.X + 14);
            Canvas.SetTop(ScrollBadge, scroll.At.Y - ScrollBadge.Height / 2 + offset);
            ScrollBadge.Opacity = 0.75 + 0.25 * Math.Abs(Math.Sin(scroll.Progress * Math.PI * 4));
        }
        else
        {
            ScrollBadge.IsVisible = false;
        }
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
        // 拖动中由指针事件直接摆放；布局回调若再摆一次会把卡片拉回原位，手感变成“拖不动”。
        if (_cardDragging) return;

        var width = Math.Clamp(Bounds.Width - 24, CardMinWidth, CardMaxWidth);
        Card.Width = width;
        Card.Measure(new Size(width, double.PositiveInfinity));
        var height = Card.DesiredSize.Height;

        if (step.CardPlacement == TutorialCardPlacement.Free)
        {
            // 自由位置存的是卡片左上角的归一化坐标；没有记录过就退到窗口居中。
            var position = step.CardPosition ?? new TutorialCardPosition();
            Canvas.SetLeft(Card, Math.Clamp(position.X * Bounds.Width, 12, Math.Max(12, Bounds.Width - width - 12)));
            Canvas.SetTop(Card, Math.Clamp(position.Y * Bounds.Height, 12, Math.Max(12, Bounds.Height - height - 12)));
            return;
        }

        if (hole is not { } target)
        {
            Canvas.SetLeft(Card, Math.Max(12, (Bounds.Width - width) / 2));
            Canvas.SetTop(Card, Math.Max(12, (Bounds.Height - height) / 2));
            return;
        }

        var placement = step.CardPlacement == TutorialCardPlacement.Auto
            ? ChooseAutoPlacement(target, width, height)
            : step.CardPlacement;

        var (left, top) = ResolveCardPosition(placement, target, width, height);

        Canvas.SetLeft(Card, Math.Clamp(left, 12, Math.Max(12, Bounds.Width - width - 12)));
        Canvas.SetTop(Card, Math.Clamp(top, 12, Math.Max(12, Bounds.Height - height - 12)));
    }

    /// <summary>
    /// 按方位给出卡片位置。每个方位先按几何意图取位，放不下时沿同一侧退化
    /// （左上 → 上方、右上 → 上方、左下/右下 → 下方），仍放不下才走全局兜底。
    /// 这样对角方位在窄窗口下不会突然跳到遮住目标的位置。
    /// </summary>
    private (double Left, double Top) ResolveCardPosition(
        TutorialCardPlacement placement, Rect target, double width, double height)
    {
        const double margin = 12;
        var candidates = new List<(double Left, double Top)>();

        switch (placement)
        {
            case TutorialCardPlacement.Center:
                // 居中是与目标无关的窗口居中：目标占满窗口时仍能稳定读卡片。
                return ((Bounds.Width - width) / 2, (Bounds.Height - height) / 2);

            case TutorialCardPlacement.Right:
                candidates.Add((target.Right + CardGap, target.Y));
                candidates.Add((target.Right + CardGap, target.Y + (target.Height - height) / 2));
                break;

            case TutorialCardPlacement.Left:
                candidates.Add((target.X - CardGap - width, target.Y));
                candidates.Add((target.X - CardGap - width, target.Y + (target.Height - height) / 2));
                break;

            case TutorialCardPlacement.Top:
                candidates.Add((target.X, target.Y - CardGap - height));
                candidates.Add((target.X + (target.Width - width) / 2, target.Y - CardGap - height));
                break;

            case TutorialCardPlacement.Bottom:
                candidates.Add((target.X, target.Bottom + CardGap));
                candidates.Add((target.X + (target.Width - width) / 2, target.Bottom + CardGap));
                break;

            case TutorialCardPlacement.TopLeft:
                candidates.Add((target.X - CardGap - width, target.Y - CardGap - height));
                candidates.Add((target.X, target.Y - CardGap - height));
                candidates.Add((target.X - CardGap - width, target.Y));
                break;

            case TutorialCardPlacement.TopRight:
                candidates.Add((target.Right + CardGap, target.Y - CardGap - height));
                candidates.Add((target.Right - width, target.Y - CardGap - height));
                candidates.Add((target.Right + CardGap, target.Y));
                break;

            case TutorialCardPlacement.BottomLeft:
                candidates.Add((target.X - CardGap - width, target.Bottom + CardGap));
                candidates.Add((target.X, target.Bottom + CardGap));
                candidates.Add((target.X - CardGap - width, target.Bottom - height));
                break;

            case TutorialCardPlacement.BottomRight:
                candidates.Add((target.Right + CardGap, target.Bottom + CardGap));
                candidates.Add((target.Right - width, target.Bottom + CardGap));
                candidates.Add((target.Right + CardGap, target.Bottom - height));
                break;
        }

        foreach (var candidate in candidates)
            if (Fits(candidate.Left, candidate.Top, width, height, margin))
                return candidate;

        // 所有方位候选都放不下：回到“下方/上方优先”的兜底，最后夹回可视范围。
        return ChooseFallback(target, width, height);
    }

    private bool Fits(double left, double top, double width, double height, double margin)
        => left >= margin
           && top >= margin
           && left + width <= Bounds.Width - margin
           && top + height <= Bounds.Height - margin;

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

    private void OnCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_sessionActive) return;
        if (!e.GetCurrentPoint(Card).Properties.IsLeftButtonPressed) return;

        _cardPressOrigin = e.GetPosition(this);
        _cardDragOrigin = (Canvas.GetLeft(Card), Canvas.GetTop(Card));
        // 不标记 Handled：卡片里的按钮、关窗与翻页按钮要照常可点。
    }

    private void OnCardPointerMoved(object? sender, PointerEventArgs e)
    {
        // 按下/释放成对维护拖动状态：部分平台与测试宿主在移动事件里不带按键状态，
        // 只依赖 IsLeftButtonPressed 会让拖动在真实窗口之外（如 Headless）永远不启动。
        if (!_sessionActive || _cardPressOrigin is not { } origin) return;

        var position = e.GetPosition(this);
        if (!_cardDragging)
        {
            if (Math.Abs(position.X - origin.X) <= 4 && Math.Abs(position.Y - origin.Y) <= 4) return;
            if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
            _cardDragging = true;
            Cursor = new Cursor(StandardCursorType.SizeAll);
            e.Pointer.Capture(Card);
        }

        var left = Math.Clamp(_cardDragOrigin.Left + (position.X - origin.X),
            8, Math.Max(8, Bounds.Width - Card.Bounds.Width - 8));
        var top = Math.Clamp(_cardDragOrigin.Top + (position.Y - origin.Y),
            8, Math.Max(8, Bounds.Height - Card.Bounds.Height - 8));
        Canvas.SetLeft(Card, left);
        Canvas.SetTop(Card, top);
        e.Handled = true;
    }

    private void OnCardPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_sessionActive) return;

        var dragged = _cardDragging;
        _cardPressOrigin = null;
        _cardDragging = false;
        if (!dragged) return;

        Cursor = Cursor.Default;
        e.Pointer.Capture(null);
        e.Handled = true;

        if (_steps.Count == 0 || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var step = _steps[_index];
        var x = Math.Clamp(Canvas.GetLeft(Card) / Bounds.Width, 0, 1);
        var y = Math.Clamp(Canvas.GetTop(Card) / Bounds.Height, 0, 1);
        // 拖动即自由定位：位置写回本次预览的步骤副本，翻页回来仍停在这里。
        step.CardPlacement = TutorialCardPlacement.Free;
        step.CardPosition = new TutorialCardPosition { X = x, Y = y };
        CardMoved?.Invoke(this, new TutorialCardMovedEventArgs(_index, x, y));
    }

    private void OnTargetClickZonePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_sessionActive) return;
        e.Handled = true;
        var step = _steps[_index];
        if (step.AdvanceOnTargetClick) Next();
    }

    private void OnNextClick(object? sender, RoutedEventArgs e) => Next();

    /// <summary>重播当前步骤的动作：讲完一遍再点一次，不必翻页回来。</summary>
    private void OnReplayActionClick(object? sender, RoutedEventArgs e)
    {
        if (!_sessionActive || _steps.Count == 0) return;
        if (!_playback.HasActions)
        {
            // 目标暂时量不到（页面还没布局完）：重新走一遍定位，播放会在 UpdateTarget 里装载。
            _playbackStepId = string.Empty;
            UpdateTarget();
            return;
        }

        _playback.Restart();
        _lastTickTimestamp = 0;
        _actionTimer?.Start();
        RenderPlayback();
    }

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

/// <summary>卡片被拖到的新位置：归一化左上角坐标与所在步骤序号。</summary>
public sealed record TutorialCardMovedEventArgs(int StepIndex, double X, double Y);
