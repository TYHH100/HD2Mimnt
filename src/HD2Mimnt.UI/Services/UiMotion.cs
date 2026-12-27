namespace HD2Mimnt.UI.Services;

/// <summary>界面动效总开关。设置页保存或应用启动时同步，窗口用 <c>motion</c> 样式类承载。</summary>
public static class UiMotion
{
    /// <summary>悬停、按下与底色等即时反馈。超过约 180 ms 会显得拖沓。</summary>
    public static readonly TimeSpan FastDuration = TimeSpan.FromMilliseconds(150);

    /// <summary>切页、遮罩与表面淡入等整体过渡。</summary>
    public static readonly TimeSpan StandardDuration = TimeSpan.FromMilliseconds(240);

    /// <summary>带减速收尾的位移：弹窗落位、抽屉滑入、通知滑入。比淡入略长，让“到位”的感觉落在淡入之后。</summary>
    public static readonly TimeSpan DecelerateDuration = TimeSpan.FromMilliseconds(320);

    public static event EventHandler? Changed;

    public static bool IsEnabled { get; private set; } = true;

    public static void Apply(bool enabled)
    {
        if (IsEnabled == enabled) return;
        IsEnabled = enabled;
        Changed?.Invoke(null, EventArgs.Empty);
    }
}
