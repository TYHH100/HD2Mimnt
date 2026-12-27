using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace HD2Mimnt.UI.Services;

/// <summary>
/// 浮层表面的入场方式。遮罩等根容器用 <see cref="MotionEffects.Entrance"/> 做整体淡入，
/// 其中的卡片、抽屉再各自声明表面动效，形成“遮罩先亮、卡片随后落位”的层次。
/// </summary>
public enum SurfaceMotion
{
    /// <summary>不播放表面动效。</summary>
    None = 0,

    /// <summary>居中弹窗：淡入并轻微放大上浮。初始缩放量按尺寸自适应，大面积面板不会被缩得过小。</summary>
    Pop,

    /// <summary>贴右边缘的抽屉或面板：从右侧滑入。</summary>
    SlideFromRight,
}

/// <summary>浮层入场动效。根容器挂 <see cref="Entrance"/> 做一次淡入，容器内的表面用 <see cref="Surface"/> 声明各自的落位方式。</summary>
public static class MotionEffects
{
    /// <summary>弹窗初始缩进的上限（DIP）：边缘最多向内收缩这么多。</summary>
    private const double MaxPopInset = 40;

    /// <summary>弹窗初始缩放下限：小弹窗缩到这里为止，保证弹出感又不夸张。</summary>
    private const double MinPopScale = 0.92;

    /// <summary>尺寸未知时的初始缩放。</summary>
    private const double UnmeasuredPopScale = 0.97;

    /// <summary>抽屉尺寸未知时的起始位移。</summary>
    private const double UnmeasuredSlide = 320;

    private const double PopRise = 12;
    private static readonly TimeSpan StaggerStep = TimeSpan.FromMilliseconds(40);
    private const int MaxStaggerSteps = 3;
    private static readonly TimeSpan DebounceWindow = TimeSpan.FromMilliseconds(32);

    /// <summary>入场前把表面按在透明的时长。正常情况下布局一完成正式入场就会接管，这里只兜底。</summary>
    private static readonly TimeSpan HoldDuration = TimeSpan.FromSeconds(1);

    private static readonly CubicEaseOut FadeEase = new();
    private static readonly QuinticEaseOut MoveEase = new();
    private static readonly OvershootEase SettleEase = new(0.8);
    private static readonly ConditionalWeakTable<Control, PlayMark> PlayMarks = new();

    public static readonly AttachedProperty<bool> EntranceProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("Entrance", typeof(MotionEffects));

    public static readonly AttachedProperty<SurfaceMotion> SurfaceProperty =
        AvaloniaProperty.RegisterAttached<Control, SurfaceMotion>("Surface", typeof(MotionEffects));

    static MotionEffects()
    {
        EntranceProperty.Changed.AddClassHandler<Control>(OnEntranceChanged);
        SurfaceProperty.Changed.AddClassHandler<Control>(OnSurfaceChanged);
    }

    public static void SetEntrance(Control control, bool value) => control.SetValue(EntranceProperty, value);

    public static bool GetEntrance(Control control) => control.GetValue(EntranceProperty);

    public static void SetSurface(Control control, SurfaceMotion value) => control.SetValue(SurfaceProperty, value);

    public static SurfaceMotion GetSurface(Control control) => control.GetValue(SurfaceProperty);

    /// <summary>弹窗入场的初始缩放：边缘缩进不超过 <see cref="MaxPopInset"/> 且不低于 <see cref="MinPopScale"/>。</summary>
    public static double GetPopStartScale(double width, double height)
    {
        var shortest = Math.Min(width, height);
        if (!double.IsFinite(width) || !double.IsFinite(height) || shortest <= 0) return UnmeasuredPopScale;
        return Math.Max(MinPopScale, 1 - MaxPopInset / shortest);
    }

    private static void OnEntranceChanged(Control control, AvaloniaPropertyChangedEventArgs args)
    {
        Track(control, args.NewValue is true);
    }

    private static void OnSurfaceChanged(Control control, AvaloniaPropertyChangedEventArgs args)
    {
        Track(control, args.NewValue is not SurfaceMotion.None);
    }

    /// <summary>表面自己变为可见时也要入场（例如图片预览里晚一步出现的加载卡片）。</summary>
    private static void Track(Control control, bool track)
    {
        control.PropertyChanged -= OnControlPropertyChanged;
        if (!track) return;
        control.PropertyChanged += OnControlPropertyChanged;
        if (control.IsVisible) Schedule(control);
    }

    private static void OnControlPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Visual.IsVisibleProperty || sender is not Control control) return;
        if (e.NewValue is true) Schedule(control);
        else if (PlayMarks.TryGetValue(control, out var mark)) Release(control, mark);
    }

    /// <summary>
    /// 可见性一变就先把表面按在透明，等布局排好再正式入场。可见性变化排的渲染提交（Render 优先级）
    /// 先于这里投递的入场（Loaded 优先级），不先按住的话浮层会以落位状态闪一帧再淡入。
    /// </summary>
    private static void Schedule(Control control)
    {
        if (!UiMotion.IsEnabled) return;
        var mark = GetMark(control);
        Hold(control, mark);
        // 同一表面既挂 Entrance 又挂 Surface 时会排两次，只投递一次，免得淡入被重放。
        if (mark.PlayQueued) return;
        mark.PlayQueued = true;
        // 等布局把新浮层排好再取基准位置与尺寸，避免偏移动画从旧坐标开始、缩放按旧尺寸计算。
        Dispatcher.UIThread.Post(() =>
        {
            mark.PlayQueued = false;
            Play(control, mark);
        }, DispatcherPriority.Loaded);
    }

    private static PlayMark GetMark(Control control)
    {
        if (!PlayMarks.TryGetValue(control, out var mark))
        {
            mark = new PlayMark();
            PlayMarks.AddOrUpdate(control, mark);
        }
        return mark;
    }

    private static void Play(Control control, PlayMark mark)
    {
        if (!UiMotion.IsEnabled || !control.IsEffectivelyVisible)
        {
            Release(control, mark);
            return;
        }

        var entrance = GetEntrance(control);
        var replaced = false;
        if (entrance && TryGetVisual(control, out var visual))
        {
            FadeIn(visual);
            replaced = true;
        }

        var kind = GetSurface(control);
        if (kind != SurfaceMotion.None) replaced |= PlaySurface(control, kind, TimeSpan.Zero);
        // 正式入场已经接管了透明度；没接管成（例如被去重拦下）就撤掉按住，不能把表面留在透明。
        if (replaced) mark.Held = false;
        else Release(control, mark);

        if (!entrance) return;
        // 遮罩先起头，容器内的表面依次跟进；数量再多也只错开有限的几拍。
        var delay = StaggerStep;
        foreach (var descendant in control.GetVisualDescendants().OfType<Control>())
        {
            kind = GetSurface(descendant);
            if (kind == SurfaceMotion.None || !descendant.IsEffectivelyVisible) continue;
            PlaySurface(descendant, kind, delay);
            if (delay < TimeSpan.FromTicks(MaxStaggerSteps * StaggerStep.Ticks)) delay += StaggerStep;
        }
    }

    /// <summary>让一个已显示的表面再播放一次弹入，例如原图解码完成后浮现、切换到另一张图。</summary>
    internal static void PlayPop(Control control)
    {
        if (!control.IsEffectivelyVisible) return;
        Schedule(control);
    }

    /// <summary>
    /// 用一段停在 0 的透明度组合动画把表面按住：组合动画优先于每次提交的属性同步，
    /// 直到被正式入场替换，或被 <see cref="Release"/> 撤掉。
    /// </summary>
    private static void Hold(Control control, PlayMark mark)
    {
        if (!TryGetVisual(control, out var visual)) return;
        var hold = visual.Compositor.CreateScalarKeyFrameAnimation();
        hold.Duration = HoldDuration;
        hold.InsertKeyFrame(0f, 0f);
        hold.InsertKeyFrame(1f, 0f);
        visual.StartAnimation("Opacity", hold);
        mark.Held = true;
    }

    /// <summary>
    /// 撤掉按住动画并让透明度回到属性值：没播放入场就收场时（动效被关闭、浮层又被隐藏），表面不能停在透明。
    /// 停掉组合动画后属性会留在最后一帧的动画值，而客户端的属性值本来就没变、重新赋值不会被同步，
    /// 所以用一条停在属性值上的极短动画来接管。
    /// </summary>
    private static void Release(Control control, PlayMark mark)
    {
        if (!mark.Held) return;
        mark.Held = false;
        if (!TryGetVisual(control, out var visual)) return;
        var reveal = visual.Compositor.CreateScalarKeyFrameAnimation();
        reveal.Duration = TimeSpan.FromMilliseconds(16);
        reveal.InsertKeyFrame(0f, (float)control.Opacity);
        reveal.InsertKeyFrame(1f, (float)control.Opacity);
        visual.StartAnimation("Opacity", reveal);
    }

    private static bool TryGetVisual(Control control, [NotNullWhen(true)] out CompositionVisual? visual)
    {
        visual = ElementComposition.GetElementVisual(control);
        return visual is { IsDisposed: false };
    }

    private static void FadeIn(CompositionVisual visual)
    {
        var opacity = visual.Compositor.CreateScalarKeyFrameAnimation();
        opacity.Duration = UiMotion.StandardDuration;
        opacity.InsertKeyFrame(0f, 0f);
        opacity.InsertKeyFrame(1f, visual.Opacity, FadeEase);
        visual.StartAnimation("Opacity", opacity);
    }

    /// <summary>淡入并从下方轻微上浮落位；切页的内容面使用，不做横向位移。</summary>
    internal static void PlayRise(Control control, double rise)
    {
        if (!TryGetVisual(control, out var visual)) return;

        FadeIn(visual);

        var offset = visual.Compositor.CreateVector3DKeyFrameAnimation();
        offset.Duration = UiMotion.DecelerateDuration;
        offset.InsertKeyFrame(0f, visual.Offset + new Vector3D(0, rise, 0));
        offset.InsertKeyFrame(1f, visual.Offset, MoveEase);
        visual.StartAnimation("Offset", offset);
    }

    /// <returns>是否真的起了动画。</returns>
    private static bool PlaySurface(Control control, SurfaceMotion kind, TimeSpan delay)
    {
        if (!TryGetVisual(control, out var visual)) return false;

        var mark = GetMark(control);
        // 根容器入场与表面自身变为可见可能排在同一批，同一表面只播一遍；
        // 但表面还按在透明时必须播，否则没有别的动画来接管透明度。
        var now = Environment.TickCount64;
        if (!mark.Held && now - mark.Tick < DebounceWindow.TotalMilliseconds) return false;
        mark.Tick = now;

        var width = control.Bounds.Width;
        var height = control.Bounds.Height;

        var opacity = visual.Compositor.CreateScalarKeyFrameAnimation();
        opacity.Duration = UiMotion.StandardDuration;
        Delay(opacity, delay);
        opacity.InsertKeyFrame(0f, 0f);
        opacity.InsertKeyFrame(1f, visual.Opacity, FadeEase);
        visual.StartAnimation("Opacity", opacity);
        // 这条透明度动画已经接管了同一表面上的按住。
        mark.Held = false;

        var offset = visual.Compositor.CreateVector3DKeyFrameAnimation();
        offset.Duration = UiMotion.DecelerateDuration;
        Delay(offset, delay);
        offset.InsertKeyFrame(0f, kind == SurfaceMotion.Pop
            ? visual.Offset + new Vector3D(0, PopRise, 0)
            : visual.Offset + new Vector3D(width > 0 ? width : UnmeasuredSlide, 0, 0));
        offset.InsertKeyFrame(1f, visual.Offset, MoveEase);
        visual.StartAnimation("Offset", offset);

        if (kind != SurfaceMotion.Pop) return true;

        var from = (float)GetPopStartScale(width, height);
        var baseScale = visual.Scale;
        var scale = visual.Compositor.CreateVector3DKeyFrameAnimation();
        scale.Duration = UiMotion.DecelerateDuration;
        Delay(scale, delay);
        scale.InsertKeyFrame(0f, new Vector3D(baseScale.X * from, baseScale.Y * from, baseScale.Z));
        scale.InsertKeyFrame(1f, baseScale, SettleEase);

        var originalCenter = visual.CenterPoint;
        visual.CenterPoint = new Vector3D(width / 2, height / 2, 0);
        visual.StartAnimation("Scale", scale);
        // 组合器动画没有完成回调；落位后缩放回到原值，中心点不再影响显示，定时还原以免留下残留。
        DispatcherTimer.RunOnce(() =>
        {
            if (!visual.IsDisposed) visual.CenterPoint = originalCenter;
        }, UiMotion.DecelerateDuration + delay);
        return true;
    }

    private static void Delay(KeyFrameAnimation animation, TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero) return;
        animation.DelayTime = delay;
        // 延迟期间就停在首帧（透明、起始位移与缩放）：否则错后的子表面会先跟着根容器半透明地露出来，轮到它时再跳回去。
        animation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
    }

    private sealed class PlayMark
    {
        public long Tick { get; set; } = long.MinValue / 2;

        /// <summary>表面正被按在透明，等待正式入场接管。</summary>
        public bool Held { get; set; }

        /// <summary>已有一次入场在调度队列里。</summary>
        public bool PlayQueued { get; set; }
    }

    /// <summary>减速收尾并轻微过冲的缓动，用于弹窗缩放落位；过冲幅度按 <paramref name="amplitude"/> 缩放。</summary>
    private sealed class OvershootEase(double amplitude) : Easing
    {
        public override double Ease(double progress)
        {
            var shifted = progress - 1;
            var tension = 1.70158 * amplitude;
            return 1 + (tension + 1) * shifted * shifted * shifted + tension * shifted * shifted;
        }
    }
}
