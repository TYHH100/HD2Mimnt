using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HD2Mimnt.UI.Localization;
using HD2Mimnt.UI.ViewModels;

namespace HD2Mimnt.UI.Views;

/// <summary>
/// 功能引导制作器窗口。拾取与预览都在主窗口上完成，本窗口按需隐藏，
/// 让开发者在真实界面上直接点选区域而不被浮窗遮挡。
/// </summary>
public partial class TutorialMakerWindow : Window
{
    private TutorialMakerViewModel? _viewModel;
    private Window? _owner;
    private bool _opened;

    public TutorialMakerWindow()
    {
        InitializeComponent();
        Opened += (_, _) =>
        {
            _opened = true;
            // Avalonia 的 Hide() 会把 Owner 置空（见 Window.Hide），所以要单独记住归属窗口：
            // 否则拾取或预览一次后制作器会变成独立顶级窗口，任务栏按钮与主窗口的关闭联动都会失效。
            if (_owner == null && Owner is Window ownerWindow) _owner = ownerWindow;
        };
        DataContextChanged += (_, _) => AttachViewModel();
        Closed += (_, _) => DetachViewModel();
    }

    private void AttachViewModel()
    {
        DetachViewModel();
        _viewModel = DataContext as TutorialMakerViewModel;
        if (_viewModel == null) return;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void DetachViewModel()
    {
        if (_viewModel == null) return;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TutorialMakerViewModel.IsPicking) or nameof(TutorialMakerViewModel.IsPreviewing))
            ApplyVisibility();
    }

    /// <summary>拾取或预览期间隐藏制作器，结束后恢复并激活。</summary>
    private void ApplyVisibility()
    {
        if (!_opened || _viewModel == null) return;
        var shouldHide = _viewModel.IsPicking || _viewModel.IsPreviewing;
        if (shouldHide)
        {
            if (IsVisible) Hide();
            return;
        }

        if (IsVisible) return;
        // 主窗口已关闭时不再恢复；恢复时必须显式带回归属窗口，Hide() 已清空 Owner。
        if (_owner is { IsVisible: false }) return;
        if (_owner == null) Show();
        else Show(_owner);
        Activate();
    }

    private async void OnImportDemoClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel == null) return;
        try
        {
            // 演示数据是一份 JSON 对象：模组详情的名称/作者/标签、后续模型预览的模型路径都从这里来。
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = UiLocalization.Current["TutorialMaker.DemoImportDialogTitle"],
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("JSON")
                    {
                        Patterns = ["*.json"],
                        MimeTypes = ["application/json"]
                    }
                ]
            });

            var file = files.FirstOrDefault();
            if (file == null) return;
            await using var stream = await file.OpenReadAsync();
            using var reader = new StreamReader(stream);
            _viewModel.ApplyImportedDemoJson(await reader.ReadToEndAsync());
        }
        catch (Exception ex)
        {
            _viewModel.NotifyStatus(UiLocalization.Current.Format("TutorialMaker.DemoImportFailed", ex.Message));
        }
    }

    private void OnClearDemoClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel?.ClearDemoJson();

    private async void OnExportClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel == null) return;
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = UiLocalization.Current["TutorialMaker.ExportDialogTitle"],
                SuggestedFileName = $"{_viewModel.TutorialId}.json",
                DefaultExtension = "json",
                FileTypeChoices =
                [
                    new FilePickerFileType("HD2Mimnt Tutorial")
                    {
                        Patterns = ["*.json"],
                        MimeTypes = ["application/json"]
                    }
                ]
            });

            if (file == null) return;
            await using var stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream);
            await writer.WriteAsync(_viewModel.ExportJson());
            _viewModel.NotifyStatus(UiLocalization.Current.Format("TutorialMaker.Exported", file.Name));
        }
        catch (Exception ex)
        {
            _viewModel.NotifyStatus(UiLocalization.Current.Format("TutorialMaker.ExportFailed", ex.Message));
        }
    }

    private async void OnImportClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel == null) return;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = UiLocalization.Current["TutorialMaker.ImportDialogTitle"],
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("HD2Mimnt Tutorial")
                    {
                        Patterns = ["*.json"],
                        MimeTypes = ["application/json"]
                    }
                ]
            });

            var file = files.FirstOrDefault();
            if (file == null) return;
            await using var stream = await file.OpenReadAsync();
            using var reader = new StreamReader(stream);
            var json = await reader.ReadToEndAsync();
            _viewModel.ImportJson(json);
        }
        catch (Exception ex)
        {
            _viewModel.NotifyStatus(UiLocalization.Current.Format("TutorialMaker.ImportFailed", ex.Message));
        }
    }
}
