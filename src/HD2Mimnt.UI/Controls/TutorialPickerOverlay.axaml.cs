using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HD2Mimnt.Core.Tutorials;

namespace HD2Mimnt.UI.Controls;

/// <summary>
/// 制作器的目标拾取层。覆盖整个主窗口，点击选中功能控件、拖动框选任意矩形，
/// 结果只回报给制作器，不会真正触发被选中的按钮。
/// </summary>
public partial class TutorialPickerOverlay : UserControl
{
    /// <summary>判断“拖动框选”与“单击拾取”的最小位移。</summary>
    private const double DragThreshold = 4;

    public static readonly StyledProperty<Control?> SourceProperty =
        AvaloniaProperty.Register<TutorialPickerOverlay, Control?>(nameof(Source));

    private Point? _pressOrigin;
    private bool _dragging;
    private Control? _hoverControl;
    /// <summary>指针下的原始命中元素：导航项等没有语义名称的容器只能靠它识别。</summary>
    private Control? _hoverHit;
    private string? _hoverKey;
    private ScrollViewer? _scrollHost;
    private int? _pageIndex;
    private Rect? _hoverFrame;

    public TutorialPickerOverlay()
    {
        InitializeComponent();
        AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerWheelChangedEvent, OnPointerWheelChanged, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        LayoutUpdated += (_, _) => { if (IsVisible) PlaceHint(); };
        DetachedFromVisualTree += (_, _) => Reset();
    }

    /// <summary>被拾取的界面根（主窗口内容区），命中测试与坐标换算都以它为准。</summary>
    public Control? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public event EventHandler<TutorialPickResult>? Picked;

    public event EventHandler? Cancelled;

    /// <summary>
    /// 实时读取当前页面编号。拾取期间用户可能切页（点导航或被宿主切走），
    /// 只用 <see cref="Begin"/> 记下的页号会让步骤页与真实目标所在页错位，预览也就不切页。
    /// </summary>
    public Func<int?>? PageIndexProvider { get; set; }

    /// <summary>
    /// 命中导航项时交给宿主切页并返回 true。拾取层盖住整个窗口，导航点击本来会被吞掉，
    /// 用户在拾取过程中就无法换页；放行导航相当于给拾取补一个“先切页、再选元素”的入口。
    /// </summary>
    public Func<Control, bool>? TryNavigate { get; set; }

    /// <summary>本次拾取是否已注入演示数据：提示条上说明看到的是虚拟内容，可直接点选/框选。</summary>
    public bool ShowDemoHint
    {
        get => DemoHint.IsVisible;
        set
        {
            if (DemoHint.IsVisible == value) return;
            DemoHint.IsVisible = value;
            PlaceHint();
        }
    }

    /// <summary>进入拾取状态；<paramref name="pageIndex"/> 是起始页号，后续以 <see cref="PageIndexProvider"/> 为准。</summary>
    public void Begin(int? pageIndex)
    {
        _pageIndex = pageIndex;
        _pressOrigin = null;
        _dragging = false;
        _hoverControl = null;
        _hoverHit = null;
        _hoverKey = null;
        _scrollHost = null;
        _hoverFrame = null;
        HoverFrame.IsVisible = false;
        HoverLabel.IsVisible = false;
        SelectionBand.IsVisible = false;
        IsVisible = true;
        PlaceHint();
        Cursor = new Cursor(StandardCursorType.Cross);
        Dispatcher.UIThread.Post(() => { if (IsVisible) Focus(); }, DispatcherPriority.Input);
    }

    public void End()
    {
        if (IsVisible) Reset();
        IsVisible = false;
    }

    /// <summary>外部（例如制作器窗口关闭）要求取消本次拾取。</summary>
    public void CancelPick()
    {
        if (IsVisible) Cancel();
    }

    private void Reset()
    {
        _pressOrigin = null;
        _dragging = false;
        _hoverControl = null;
        _hoverHit = null;
        _hoverKey = null;
        _scrollHost = null;
        _hoverFrame = null;
        HoverFrame.IsVisible = false;
        HoverLabel.IsVisible = false;
        SelectionBand.IsVisible = false;
        Cursor = Cursor.Default;
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsVisible) return;
        var point = e.GetCurrentPoint(this);
        if (point.Properties.IsRightButtonPressed)
        {
            Cancel();
            e.Handled = true;
            return;
        }

        if (!point.Properties.IsLeftButtonPressed) return;
        Focus();
        _pressOrigin = point.Position;
        _dragging = false;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!IsVisible) return;
        var position = e.GetPosition(this);

        if (_pressOrigin is { } origin && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            if (!_dragging && (Math.Abs(position.X - origin.X) > DragThreshold || Math.Abs(position.Y - origin.Y) > DragThreshold))
            {
                _dragging = true;
                HoverFrame.IsVisible = false;
                HoverLabel.IsVisible = false;
            }

            if (_dragging)
            {
                DrawBand(origin, position);
                e.Handled = true;
                return;
            }
        }

        UpdateHover(position);
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!IsVisible || _pressOrigin is not { } origin) return;
        var position = e.GetPosition(this);
        var wasDragging = _dragging;
        _pressOrigin = null;
        _dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;

        if (wasDragging)
        {
            CompleteRegionPick(origin, position);
            return;
        }

        // 顶部导航本身也是常见引导目标，普通点击按“拾取”处理；
        // 按住 Ctrl 才是“切页后继续拾取”，用来去别的页面选元素。
        var navCandidate = _hoverHit ?? _hoverControl;
        if (navCandidate != null && e.KeyModifiers.HasFlag(KeyModifiers.Control) && TryNavigate?.Invoke(navCandidate) == true)
        {
            _hoverControl = null;
            _hoverKey = null;
            _hoverHit = null;
            _hoverFrame = null;
            HoverFrame.IsVisible = false;
            HoverLabel.IsVisible = false;
            _pageIndex = CurrentPageIndex();
            // 页面内容是切完页才换的，下一拍再解析悬停目标。
            Dispatcher.UIThread.Post(() => { if (IsVisible) UpdateHover(position); }, DispatcherPriority.Loaded);
            return;
        }

        if (_hoverControl == null) return;
        CompleteAnchorPick(_hoverControl, _hoverKey!);
    }

    private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!IsVisible || _dragging) return;
        // 拾取层吞掉了滚轮；把滚动转发给指针下的滚动容器，仍能翻看需要引导的区域。
        var position = e.GetPosition(this);
        UpdateHover(position);
        if (_scrollHost == null) return;
        if (e.Delta.Y < 0) _scrollHost.LineDown();
        else if (e.Delta.Y > 0) _scrollHost.LineUp();
        e.Handled = true;
        Dispatcher.UIThread.Post(() => UpdateHover(position), DispatcherPriority.Loaded);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (!IsVisible) return;
        if (e.Key == Key.Escape) Cancel();
        else return;
        e.Handled = true;
    }

    private void UpdateHover(Point position)
    {
        var source = Source;
        if (source == null || !source.IsEffectivelyVisible) return;

        var sourcePoint = this.TranslatePoint(position, source) ?? position;
        var hit = source.InputHitTest(sourcePoint) as Visual;
        _hoverHit = hit as Control;
        var resolved = TutorialTargetResolver.FindPickTarget(hit as InputElement, source);
        _scrollHost = hit is Visual visual
            ? visual.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault()
            : null;

        if (resolved == null)
        {
            _hoverControl = null;
            _hoverKey = null;
            _hoverFrame = null;
            HoverFrame.IsVisible = false;
            HoverLabel.IsVisible = false;
            Cursor = new Cursor(StandardCursorType.Cross);
            PlaceHint();
            return;
        }

        _hoverControl = resolved.Value.Target;
        _hoverKey = resolved.Value.Key;
        Cursor = new Cursor(StandardCursorType.Hand);

        var origin = _hoverControl.TranslatePoint(default, this);
        if (origin == null) return;

        var frame = new Rect(origin.Value, _hoverControl.Bounds.Size).Inflate(2);
        _hoverFrame = frame;
        Canvas.SetLeft(HoverFrame, frame.X);
        Canvas.SetTop(HoverFrame, frame.Y);
        HoverFrame.Width = Math.Max(1, frame.Width);
        HoverFrame.Height = Math.Max(1, frame.Height);
        HoverFrame.IsVisible = true;

        var (keyPrefix, keyValue) = TutorialAnchorKeys.Split(_hoverKey!);
        // 相对路径键的值是一长串层级，标签里只留可读名称，避免压住整个区域。
        HoverText.Text = keyPrefix == TutorialAnchorKeys.PathPrefix
            ? TutorialTargetResolver.Describe(_hoverControl)
            : $"{TutorialTargetResolver.Describe(_hoverControl)} · {keyValue}";
        HoverLabel.IsVisible = true;
        HoverLabel.Measure(Size.Infinity);
        var labelWidth = HoverLabel.DesiredSize.Width;
        var labelHeight = HoverLabel.DesiredSize.Height;
        var labelLeft = Math.Clamp(frame.X, 0, Math.Max(0, Bounds.Width - labelWidth - 4));
        // 默认贴在目标下方：目标多在导航栏/工具栏附近，向上会盖住同一行的其它入口。
        var labelTop = frame.Bottom + 4;
        if (labelTop + labelHeight > Bounds.Height - 4) labelTop = Math.Max(4, frame.Y - labelHeight - 4);
        Canvas.SetLeft(HoverLabel, labelLeft);
        Canvas.SetTop(HoverLabel, labelTop);
        PlaceHint();
    }

    /// <summary>
    /// 提示条动态避让：优先贴在窗口底部（状态栏上方），
    /// 与当前悬停的高亮框重叠时换到导航栏下方，两侧仍重叠时退到左上侧，最后夹回可视范围。
    /// 固定贴在顶部会压住导航项和悬停标签，这也是本条提示存在的意义。
    /// </summary>
    private void PlaceHint()
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;

        var maxWidth = Math.Min(560, Math.Max(220, Bounds.Width - 24));
        HintCard.Width = maxWidth;
        HintCard.Measure(new Size(maxWidth, double.PositiveInfinity));
        var size = HintCard.DesiredSize;
        if (size.Width <= 0 || size.Height <= 0) return;

        const double margin = 12;
        // 标题栏 40 + 顶部导航：提示条默认不进入这条带，避免遮挡页面入口。
        const double navBandBottom = 104;
        // 底部预留状态栏，提示条压在状态栏上同样属于遮挡。
        const double bottomReserve = 44;
        var centeredLeft = Math.Max(margin, (Bounds.Width - size.Width) / 2);
        var bottomY = Math.Max(navBandBottom, Bounds.Height - size.Height - bottomReserve);
        var topY = Math.Min(navBandBottom, Math.Max(margin, Bounds.Height - size.Height - margin));

        var candidates = new List<Rect>
        {
            new(centeredLeft, bottomY, size.Width, size.Height),
            new(centeredLeft, topY, size.Width, size.Height),
            new(margin, bottomY, size.Width, size.Height),
            new(centeredLeft, Math.Max(margin, (Bounds.Height - size.Height) / 2), size.Width, size.Height)
        };

        var avoid = _hoverFrame?.Inflate(8);
        var chosen = candidates[0];
        foreach (var candidate in candidates)
        {
            if (avoid is not { } blocked || !candidate.Intersects(blocked))
            {
                chosen = candidate;
                break;
            }
        }

        var left = Math.Clamp(chosen.X, margin, Math.Max(margin, Bounds.Width - size.Width - margin));
        var top = Math.Clamp(chosen.Y, margin, Math.Max(margin, Bounds.Height - size.Height - margin));
        Canvas.SetLeft(HintCard, left);
        Canvas.SetTop(HintCard, top);
    }

    private void DrawBand(Point start, Point current)
    {
        var x = Math.Min(start.X, current.X);
        var y = Math.Min(start.Y, current.Y);
        var width = Math.Abs(current.X - start.X);
        var height = Math.Abs(current.Y - start.Y);
        Canvas.SetLeft(SelectionBand, x);
        Canvas.SetTop(SelectionBand, y);
        SelectionBand.Width = Math.Max(1, width);
        SelectionBand.Height = Math.Max(1, height);
        SelectionBand.IsVisible = true;
    }

    /// <summary>当前页号：优先实时读取，读不到才退回进入拾取时的值。</summary>
    private int? CurrentPageIndex() => PageIndexProvider?.Invoke() ?? _pageIndex;

    private void CompleteAnchorPick(Control control, string key)
    {
        var source = Source;
        if (source == null) return;
        var candidates = TutorialTargetResolver.BuildCandidates(control, source);
        var result = new TutorialPickResult(
            TutorialTargetKind.Anchor,
            key,
            candidates,
            null,
            TutorialTargetResolver.Describe(control),
            control.GetType().Name,
            CurrentPageIndex());
        End();
        Picked?.Invoke(this, result);
    }

    private void CompleteRegionPick(Point start, Point end)
    {
        var source = Source;
        if (source == null) return;

        var origin = this.TranslatePoint(default, source);
        if (origin == null) return;
        var width = source.Bounds.Width;
        var height = source.Bounds.Height;
        if (width <= 0 || height <= 0) return;

        var left = Math.Min(start.X, end.X) - origin.Value.X;
        var top = Math.Min(start.Y, end.Y) - origin.Value.Y;
        var rect = new Rect(
            Math.Clamp(left, 0, width),
            Math.Clamp(top, 0, height),
            Math.Clamp(Math.Abs(end.X - start.X), 1, width),
            Math.Clamp(Math.Abs(end.Y - start.Y), 1, height)).Intersect(new Rect(0, 0, width, height));

        if (rect.Width < 4 || rect.Height < 4)
        {
            // 拖动过小按单击处理：直接采用指针下的控件，避免产生无意义的细条区域。
            if (_hoverControl != null) CompleteAnchorPick(_hoverControl, _hoverKey!);
            else UpdateHover(end);
            return;
        }

        var region = new TutorialRegion
        {
            X = rect.X / width,
            Y = rect.Y / height,
            Width = rect.Width / width,
            Height = rect.Height / height
        }.Normalized();

        var result = new TutorialPickResult(
            TutorialTargetKind.Region,
            null,
            [],
            region,
            $"{Math.Round(rect.Width)}×{Math.Round(rect.Height)}",
            null,
            CurrentPageIndex());
        End();
        Picked?.Invoke(this, result);
    }

    private void Cancel()
    {
        var handler = Cancelled;
        End();
        handler?.Invoke(this, EventArgs.Empty);
    }
}
