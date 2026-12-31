using HD2Mimnt.UI.Localization;
using HD2Mimnt.Core.Interfaces;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using HD2Mimnt.UI.ViewModels;

namespace HD2Mimnt.UI.Views;

public partial class PluginManagementView : UserControl
{
    public PluginManagementView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) =>
        {
            if (DataContext is PluginManagementViewModel viewModel)
            {
                viewModel.PermissionEditorRequested -= OnPermissionEditorRequested;
                viewModel.PermissionEditorRequested += OnPermissionEditorRequested;
                viewModel.ExecutionHistoryRequested -= OnExecutionHistoryRequested;
                viewModel.ExecutionHistoryRequested += OnExecutionHistoryRequested;
                viewModel.AuditRequested -= OnAuditRequested;
                viewModel.AuditRequested += OnAuditRequested;
            }
        };
    }

    private async void OnAuditRequested(object? sender, PluginAuditViewModel audit)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        await PluginAuditDialog.ShowAsync(owner, audit);
    }

    private async void OnExecutionHistoryRequested(object? sender, PluginExecutionHistoryViewModel history)
    {
        if (DataContext is not PluginManagementViewModel viewModel ||
            TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        await PluginExecutionHistoryDialog.ShowAsync(owner, history);
        viewModel.CloseHistoryCommand.Execute(null);
    }

    private async void OnPermissionEditorRequested(object? sender, PluginItemViewModel plugin)
    {
        if (DataContext is not PluginManagementViewModel viewModel ||
            TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        var readPaths = await viewModel.GetReadPathsAsync(plugin.PluginId);
        var dialogViewModel = await PluginPermissionDialog.ShowManagementAsync(owner, plugin, readPaths);
        if (dialogViewModel.Result == PluginPermissionDialogResult.AllowAlways)
        {
            await viewModel.ApplyPermissionsAsync(
                plugin,
                dialogViewModel.RequestedPermissions,
                dialogViewModel.SelectedPermissionMode,
                dialogViewModel.SelectedCustomReadPaths);
        }
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }

    private async void OnInstallPluginClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not PluginManagementViewModel vm) return;
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider is null || topLevel is not Window owner) return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = UiLocalization.Current.Translate("选择插件 manifest 或压缩包"),
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType(UiLocalization.Current.Translate("插件 manifest")) { Patterns = new[] { "*.json" } },
                new FilePickerFileType(UiLocalization.Current.Translate("插件压缩包"))
                {
                    Patterns = new[] { "*.zip", "*.7z", "*.rar", "*.tar", "*.gz", "*.tgz", "*.bz2", "*.tbz2", "*.xz" }
                },
                new FilePickerFileType(UiLocalization.Current.Translate("所有文件")) { Patterns = new[] { "*" } }
            }
        });

        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;

        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            await InstallFromManifestAsync(vm, owner, path);
        }
        else
        {
            await InstallFromArchiveAsync(vm, owner, path);
        }
    }

    /// <summary>manifest 路径安装：预览 → 权限对话框 → 安装。</summary>
    private async Task InstallFromManifestAsync(PluginManagementViewModel vm, Window owner, string manifestPath)
    {
        var manifest = await vm.GetManifestPreviewAsync(manifestPath);
        if (manifest == null) return;
        await InstallWithConsentAsync(vm, owner, manifestPath, manifest);
    }

    /// <summary>
    /// 压缩包安装：解压到临时目录并定位 manifest，安装后（含失败与取消）清理临时目录。
    /// 准备失败时 PrepareArchiveInstallAsync 已把原因写入状态栏。
    /// </summary>
    private async Task InstallFromArchiveAsync(PluginManagementViewModel vm, Window owner, string archivePath)
    {
        var preparation = await vm.PrepareArchiveInstallAsync(archivePath);
        if (preparation == null) return;
        try
        {
            var manifest = await vm.GetManifestPreviewAsync(preparation.ManifestPath);
            if (manifest == null) return;
            await InstallWithConsentAsync(vm, owner, preparation.ManifestPath, manifest);
        }
        finally
        {
            await vm.CleanupArchiveInstallAsync(preparation.ExtractDirectory);
        }
    }

    /// <summary>权限对话框与授权落库；用户拒绝授权时静默返回。</summary>
    private async Task InstallWithConsentAsync(
        PluginManagementViewModel vm,
        Window owner,
        string manifestPath,
        PluginManifestPreview manifest)
    {
        var dialogViewModel = await PluginPermissionDialog.ShowAsync(
            owner,
            manifest.Name,
            manifest.Version,
            manifest.Author,
            manifest.Description,
            manifest.PermissionMode.ToString(),
            manifest.RequestedPermissions);

        if (dialogViewModel.Result == PluginPermissionDialogResult.Deny) return;

        // 用户勾选的权限集合与模式直接决定安装后的授权：
        // 始终允许写入数据库；“仅本次允许”只在本进程有效。
        var consent = new HD2Mimnt.Core.Interfaces.PluginInstallConsent
        {
            PersistGrants = dialogViewModel.Result == PluginPermissionDialogResult.AllowAlways,
            GrantedPermissions = dialogViewModel.SelectedPermissions,
            PermissionMode = dialogViewModel.SelectedPermissionMode,
            MaxChildProcesses = dialogViewModel.SelectedMaxChildProcesses
        };

        await vm.InstallPluginAsync(manifestPath, consent);
    }
}
