using Avalonia;
using HD2Mimnt.Core.Tutorials;

namespace HD2Mimnt.UI.Controls;

/// <summary>一次点击的呈现：落点与波纹进度（0~1）。</summary>
public readonly record struct TutorialClickEffect(Point At, double Progress);

/// <summary>拖动中的轨迹：起点、当前指针位置与整体进度。</summary>
public readonly record struct TutorialDragEffect(Point From, Point To, double Progress);

/// <summary>滚动提示的位置与进度。</summary>
public readonly record struct TutorialScrollEffect(Point At, double Progress);

/// <summary>
/// 操作演示的时间轴：把步骤里的动作脚本换算成“此刻指针在哪、正在做什么”。
/// 纯逻辑，不依赖控件树，预览层只负责把结果画出来；测试可以手动推进时间，不依赖定时器。
/// </summary>
public sealed class TutorialActionPlayback
{
    private sealed record Segment(TutorialActionKind Kind, double Start, double Duration, Rect? From, Rect? To)
    {
        public double End => Start + Duration;

        public Point FromPoint => Center(From!.Value);

        public Point ToPoint => To is { } rect ? Center(rect) : FromPoint;
    }

    private readonly List<Segment> _segments = [];
    private IReadOnlyList<TutorialAction> _actions = [];
    private Func<TutorialAction, Rect?>? _resolveFrom;
    private Func<TutorialAction, Rect?>? _resolveTo;
    private Rect _viewport;
    private Point _startPoint;
    private double _elapsed;
    private double _totalMs;

    /// <summary>当前是否有可播放的动作。</summary>
    public bool HasActions => _segments.Count > 0;

    public bool Loop { get; private set; }

    public bool IsFinished => HasActions && !Loop && _elapsed >= _totalMs;

    public double TotalMs => _totalMs;

    public Point Cursor { get; private set; }

    public bool CursorVisible { get; private set; }

    /// <summary>指针处于按下状态（点击或拖动中）。</summary>
    public bool IsPressed { get; private set; }

    public TutorialClickEffect? Click { get; private set; }

    public TutorialDragEffect? Drag { get; private set; }

    public TutorialScrollEffect? Scroll { get; private set; }

    /// <summary>
    /// 载入动作并开始计时。<paramref name="resolveFrom"/> / <paramref name="resolveTo"/>
    /// 返回目标在覆盖层坐标系里的矩形，null 表示这一帧还定位不到（控件消失、尚未布局）。
    /// </summary>
    public void Load(
        IReadOnlyList<TutorialAction> actions,
        Func<TutorialAction, Rect?> resolveFrom,
        Func<TutorialAction, Rect?> resolveTo,
        Rect viewport,
        bool loop)
    {
        _actions = actions;
        _resolveFrom = resolveFrom;
        _resolveTo = resolveTo;
        _viewport = viewport;
        Loop = loop;
        // 指针从窗口下方出现再飞到目标，比凭空出现在控件上更容易被理解成“演示”。
        _startPoint = new Point(viewport.Width * 0.5, viewport.Height * 0.86);
        _elapsed = 0;
        Rebuild();
        Evaluate();
    }

    /// <summary>布局变化后重新量目标位置；已播放的时间保持不变。</summary>
    public void Refresh(Rect viewport)
    {
        _viewport = viewport;
        _startPoint = new Point(viewport.Width * 0.5, viewport.Height * 0.86);
        Rebuild();
        Evaluate();
    }

    public void Restart()
    {
        _elapsed = 0;
        Evaluate();
    }

    public void Advance(TimeSpan delta)
    {
        if (!HasActions) return;
        _elapsed += delta.TotalMilliseconds;
        if (_totalMs <= 0) return;
        if (Loop)
            _elapsed %= _totalMs;
        else if (_elapsed > _totalMs)
            _elapsed = _totalMs;
        Evaluate();
    }

    public void Clear()
    {
        _actions = [];
        _segments.Clear();
        _resolveFrom = null;
        _resolveTo = null;
        _elapsed = 0;
        _totalMs = 0;
        Loop = false;
        CursorVisible = false;
        IsPressed = false;
        Click = null;
        Drag = null;
        Scroll = null;
    }

    /// <summary>重新解析目标并重建时间轴；跳过定位不到的动作（该动作的时长也不占用）。</summary>
    private void Rebuild()
    {
        _segments.Clear();
        var start = 0d;
        foreach (var action in _actions)
        {
            if (action.Kind == TutorialActionKind.Wait)
            {
                var wait = Math.Max(MinDuration, action.DurationMs);
                _segments.Add(new Segment(action.Kind, start, wait, null, null));
                start += wait;
                continue;
            }

            var from = _resolveFrom?.Invoke(action);
            if (from is not { Width: > 0, Height: > 0 }) continue;

            var to = action.Kind == TutorialActionKind.Drag ? _resolveTo?.Invoke(action) : null;
            var duration = Math.Max(MinDuration, action.DurationMs);
            _segments.Add(new Segment(action.Kind, start, duration, from, to));
            start += duration;
        }

        _totalMs = start;
    }

    private const double MinDuration = 150;

    private void Evaluate()
    {
        Click = null;
        Drag = null;
        Scroll = null;
        IsPressed = false;

        if (_segments.Count == 0)
        {
            CursorVisible = false;
            return;
        }

        CursorVisible = true;
        var position = _startPoint;
        var elapsed = _elapsed;

        foreach (var segment in _segments)
        {
            if (elapsed >= segment.End)
            {
                position = EndPosition(segment, position);
                continue;
            }

            var local = Math.Clamp((elapsed - segment.Start) / segment.Duration, 0, 1);
            position = ApplySegment(segment, position, local);
            break;
        }

        Cursor = position;
    }

    private static Point EndPosition(Segment segment, Point previous) => segment.Kind switch
    {
        TutorialActionKind.Move => segment.FromPoint,
        TutorialActionKind.Click or TutorialActionKind.DoubleClick or TutorialActionKind.Drag => segment.ToPoint,
        TutorialActionKind.Scroll => segment.FromPoint,
        _ => previous
    };

    private Point ApplySegment(Segment segment, Point position, double local)
    {
        // 停顿没有目标，指针停在原地即可。
        if (segment.Kind == TutorialActionKind.Wait) return position;

        var from = segment.FromPoint;
        switch (segment.Kind)
        {
            case TutorialActionKind.Move:
                return Lerp(position, from, EaseInOut(local));

            case TutorialActionKind.Click:
                position = local < 0.3 ? Lerp(position, from, EaseInOut(local / 0.3)) : from;
                if (local is >= 0.32 and < 0.75)
                    Click = new TutorialClickEffect(from, (local - 0.32) / 0.43);
                IsPressed = local is >= 0.3 and < 0.48;
                return position;

            case TutorialActionKind.DoubleClick:
                position = local < 0.25 ? Lerp(position, from, EaseInOut(local / 0.25)) : from;
                // 两次点击各自一圈波纹，间隔 0.08 留出抬起。
                if (local is >= 0.28 and < 0.55)
                    Click = new TutorialClickEffect(from, (local - 0.28) / 0.27);
                else if (local is >= 0.62 and < 0.9)
                    Click = new TutorialClickEffect(from, (local - 0.62) / 0.28);
                IsPressed = local is (>= 0.27 and < 0.42) or (>= 0.61 and < 0.76);
                return position;

            case TutorialActionKind.Drag:
                var to = segment.ToPoint;
                if (local < 0.18)
                {
                    position = Lerp(position, from, EaseInOut(local / 0.18));
                }
                else if (local < 0.3)
                {
                    position = from;
                }
                else if (local < 0.86)
                {
                    position = Lerp(from, to, EaseInOut((local - 0.3) / 0.56));
                }
                else
                {
                    position = to;
                }

                if (local >= 0.2)
                    Drag = new TutorialDragEffect(from, position, Math.Clamp((local - 0.2) / 0.66, 0, 1));
                IsPressed = local is >= 0.2 and < 0.92;
                return position;

            case TutorialActionKind.Scroll:
                position = local < 0.25 ? Lerp(position, from, EaseInOut(local / 0.25)) : from;
                if (local >= 0.25)
                    Scroll = new TutorialScrollEffect(from, (local - 0.25) / 0.75);
                return position;

            default:
                return position;
        }
    }

    private static Point Lerp(Point a, Point b, double t)
        => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

    private static double EaseInOut(double t)
        => t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;

    private static Point Center(Rect rect)
        => new(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
}
