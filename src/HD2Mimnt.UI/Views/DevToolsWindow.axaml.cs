using Avalonia.Controls;
using Avalonia.Threading;
using HD2Mimnt.UI.Services;

namespace HD2Mimnt.UI.Views;

public partial class DevToolsWindow : Window
{
    public DevToolsWindow()
    {
        InitializeComponent();
        UiMotion.Changed += OnMotionChanged;
        ApplyMotionPreference();
        Closed += (_, _) => UiMotion.Changed -= OnMotionChanged;
    }

    private void OnMotionChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess()) ApplyMotionPreference();
        else Dispatcher.UIThread.Post(ApplyMotionPreference);
    }

    /// <summary>开发工具窗口同样按动效开关切换 motion 样式类，保证演示区与主窗口的过渡、循环动效一致。</summary>
    private void ApplyMotionPreference() => MotionRoot.Classes.Set("motion", UiMotion.IsEnabled);
}
