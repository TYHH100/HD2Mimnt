using Avalonia.Controls;
using Avalonia.Interactivity;
using HD2Mimnt.UI.ViewModels;

namespace HD2Mimnt.UI.Views;

/// <summary>
/// 插件运行记录窗口：列出该插件的全部执行记录（命令与事件），
/// 展示状态、开始时间、耗时以及完整的结果或错误文本。
/// </summary>
public partial class PluginExecutionHistoryDialog : Window
{
    public PluginExecutionHistoryDialog()
    {
        InitializeComponent();
    }

    public static async Task ShowAsync(Window owner, PluginExecutionHistoryViewModel viewModel)
    {
        var dialog = new PluginExecutionHistoryDialog { DataContext = viewModel };
        await dialog.ShowDialog(owner);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
