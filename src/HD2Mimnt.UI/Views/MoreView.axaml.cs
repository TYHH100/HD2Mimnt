using HD2Mimnt.UI.Localization;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using HD2Mimnt.UI.ViewModels;
namespace HD2Mimnt.UI.Views;
public partial class MoreView : UserControl
{
    public MoreView() => InitializeComponent();

    private async void OnCopyMcpConfigurationClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not MainWindowViewModel mainViewModel ||
            TopLevel.GetTopLevel(button)?.Clipboard is not { } clipboard)
        {
            return;
        }

        try
        {
            await clipboard.SetTextAsync(mainViewModel.McpSupportViewModel.ConfigurationJson);
            mainViewModel.McpSupportViewModel.NotifyConfigurationCopied();
        }
        catch (Exception ex)
        {
            mainViewModel.McpSupportViewModel.NotifyCopyFailed(ex.Message);
        }
    }

    private async void OnLaunchToolClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ExternalToolItemViewModel tool } button ||
            DataContext is not MainWindowViewModel mainViewModel ||
            TopLevel.GetTopLevel(button) is not Window owner)
        {
            return;
        }

        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = UiLocalization.Current.Translate($"选择要交给 {tool.Name} 打开的文件"),
            AllowMultiple = false
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            await mainViewModel.ExternalToolsViewModel.LaunchToolAsync(tool.Id, path);
        }
    }
}
