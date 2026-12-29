using Avalonia.Controls;
using Avalonia.Interactivity;
using HD2Mimnt.UI.ViewModels;

namespace HD2Mimnt.UI.Views;

/// <summary>
/// 插件操作审计窗口：按调用链展示该插件的全部审计记录
/// （命令、事件、数据、AI、存储、配置、界面、主题、宿主与安全事件），
/// 并显示哈希链完整性校验结果与自动脱敏标记。
/// </summary>
public partial class PluginAuditDialog : Window
{
    public PluginAuditDialog()
    {
        InitializeComponent();
    }

    public static async Task ShowAsync(Window owner, PluginAuditViewModel viewModel)
    {
        var dialog = new PluginAuditDialog { DataContext = viewModel };
        await dialog.ShowDialog(owner);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
