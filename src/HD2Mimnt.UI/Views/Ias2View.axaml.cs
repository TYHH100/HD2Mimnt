using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using HD2Mimnt.UI.Localization;
using HD2Mimnt.UI.ViewModels;

namespace HD2Mimnt.UI.Views;

public partial class Ias2View : UserControl
{
    public Ias2View()
    {
        InitializeComponent();
    }

    private async void OnPickRigPackClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Ias2CandidateItem candidate } button ||
            DataContext is not Ias2ViewModel viewModel ||
            TopLevel.GetTopLevel(button) is not Window owner)
        {
            return;
        }
        if (viewModel.IsBusy) return;
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = UiLocalization.Current["UI.Ias2RigPackPickTitle"],
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("IAS rig pack") { Patterns = ["*.hd2irpack.zip", "*.zip"] }
            ]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
            viewModel.SetRigPack(candidate, path);
    }

    private async void OnExportClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Ias2CandidateItem candidate } button ||
            DataContext is not Ias2ViewModel viewModel ||
            TopLevel.GetTopLevel(button) is not Window owner)
        {
            return;
        }
        if (viewModel.IsBusy) return;
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = UiLocalization.Current["UI.Ias2ExportPickTitle"],
            AllowMultiple = false,
            SuggestedStartLocation = string.IsNullOrWhiteSpace(viewModel.SuggestedExportDirectory)
                ? null
                : await owner.StorageProvider.TryGetFolderFromPathAsync(viewModel.SuggestedExportDirectory)
        });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path)
            await viewModel.ExportAsync(candidate, path);
    }
}
