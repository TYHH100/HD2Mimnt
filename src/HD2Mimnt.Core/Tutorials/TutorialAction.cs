namespace HD2Mimnt.Core.Tutorials;

/// <summary>
/// 步骤内的单个演示动作：预览时用一枚虚拟指针演示“移到哪、点了什么、怎么拖”。
/// 只是动画，不会真的操作被高亮的控件，因此可以安全地演示有副作用的操作。
/// </summary>
public enum TutorialActionKind
{
    /// <summary>把指针移到目标中心，不点击。</summary>
    Move,
    /// <summary>移到目标并单击，带一圈点击波纹。</summary>
    Click,
    /// <summary>移到目标并双击，波纹出现两次。</summary>
    DoubleClick,
    /// <summary>从起点拖到终点：按下、移动、松开，途中画出虚线轨迹。</summary>
    Drag,
    /// <summary>停在目标上演示滚动，配合滚轮图标与上下箭头。</summary>
    Scroll,
    /// <summary>原地停顿，用来在复杂操作之间留出阅读时间。</summary>
    Wait
}

/// <summary>
/// 一步动作的配置。<see cref="Target"/> 为空表示沿用步骤目标——
/// 常见情况（点一下当前高亮的按钮）就不用重复拾取一次。
/// </summary>
public sealed class TutorialAction
{
    public const double MinDurationMs = 150;
    public const double MaxDurationMs = 6000;

    public TutorialActionKind Kind { get; set; } = TutorialActionKind.Click;

    /// <summary>动作起点；null 表示使用步骤自己的目标。</summary>
    public TutorialTarget? Target { get; set; }

    /// <summary>拖动终点，只有 <see cref="TutorialActionKind.Drag"/> 使用。</summary>
    public TutorialTarget? ToTarget { get; set; }

    /// <summary>动作时长（毫秒），包含指针移动与手势本身。</summary>
    public double DurationMs { get; set; } = DefaultDuration(TutorialActionKind.Click);

    public static double DefaultDuration(TutorialActionKind kind) => kind switch
    {
        TutorialActionKind.Move => 600,
        TutorialActionKind.Click => 640,
        TutorialActionKind.DoubleClick => 900,
        TutorialActionKind.Drag => 1400,
        TutorialActionKind.Scroll => 1000,
        TutorialActionKind.Wait => 400,
        _ => 600
    };

    /// <summary>
    /// 拖动需要终点，缺了就演不出来；其余动作只要有起点（或沿用步骤目标）即可。
    /// 校验层会用它报 <see cref="TutorialValidationCode.IncompleteAction"/>。
    /// </summary>
    public bool IsComplete(TutorialStepDefinition step)
    {
        if (Kind != TutorialActionKind.Drag) return true;
        var hasSource = Target?.HasLocator == true
            || (Target == null && step.Target.Kind != TutorialTargetKind.None && step.Target.HasLocator);
        return hasSource && ToTarget?.HasLocator == true;
    }

    public TutorialAction Clone() => new()
    {
        Kind = Kind,
        Target = Target?.Clone(),
        ToTarget = ToTarget?.Clone(),
        DurationMs = DurationMs
    };

    /// <summary>收敛时长、清掉非拖动动作残留的终点，返回新对象。</summary>
    public TutorialAction Normalize()
    {
        if (Kind != TutorialActionKind.Drag) ToTarget = null;
        if (double.IsNaN(DurationMs) || DurationMs <= 0) DurationMs = DefaultDuration(Kind);
        DurationMs = Math.Clamp(DurationMs, MinDurationMs, MaxDurationMs);
        return this;
    }
}
