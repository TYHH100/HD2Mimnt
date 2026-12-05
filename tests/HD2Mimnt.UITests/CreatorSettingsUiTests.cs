using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using HD2Mimnt.Application.Services;
using HD2Mimnt.UI;
using HD2Mimnt.UI.ViewModels;
using HD2Mimnt.UI.Views;
using Microsoft.Extensions.DependencyInjection;

namespace HD2Mimnt.UITests;

public sealed partial class FluentAvaloniaUiTests
{
    [AvaloniaFact]
    public async Task CreatorSettings_ShouldExposeTreeAndNavigationToggles()
    {
        await using var scope = await UiScope.CreateAsync();
        var main = scope.Services.GetRequiredService<MainWindowViewModel>();
        await main.InitializeAsync();
        main.NavigateToSettingsCommand.Execute(null);
        var vm = main.SettingsViewModel;
        var window = new MainWindow { DataContext = main, Width = 1100, Height = 800 };
        try
        {
            window.Show();
            void Layout()
            {
                Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                using var frame = window.CaptureRenderedFrame();
            }
            void Click(Control control)
            {
                Layout();
                var point = control.TranslatePoint(new Point(16, control.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); Layout();
            }
            main.NotificationPanelViewModel.DismissAllToasts(); Layout();
            var settings = window.GetVisualDescendants().OfType<SettingsView>().Single();
            var categories = settings.FindControl<ListBox>("SettingsCategoryList")!;
            Click(categories.GetVisualDescendants().OfType<ListBoxItem>().Single(item => item.DataContext as string == "模组创建"));
            Assert.True(vm.IsCreatorCategoryVisible);
            var expander = settings.FindControl<FASettingsExpander>("CreatorSettings")!;
            Assert.True(expander.IsVisible);
            expander.IsExpanded = true; Layout();
            var treeToggle = settings.FindControl<ToggleSwitch>("CreatorEnableOptionTreeToggle")!;
            var expandToggle = settings.FindControl<ToggleSwitch>("CreatorAutoExpandOptionTreeToggle")!;
            // 四项联动默认开启；这里只验证新增的树状图两项能被保存。
            Assert.True(treeToggle.IsChecked == true);
            Assert.True(expandToggle.IsChecked == true);
            treeToggle.IsChecked = false; expandToggle.IsChecked = false; Layout();
            Click(settings.FindControl<Button>("SaveSettingsButton")!);
            await vm.SaveCommand.ExecutionTask!;
            var service = scope.Services.GetRequiredService<SettingsService>();
            Assert.False(service.GetSetting(SettingKeys.CreatorEnableOptionTree, true));
            Assert.False(service.GetSetting(SettingKeys.CreatorAutoExpandOptionTree, true));
            Capture(window, "Dark", "settings-creator");

            treeToggle.IsChecked = true; expandToggle.IsChecked = true; Layout();
            Click(settings.FindControl<Button>("SaveSettingsButton")!);
            await vm.SaveCommand.ExecutionTask!;
            Assert.True(service.GetSetting(SettingKeys.CreatorEnableOptionTree, true));
            Assert.True(service.GetSetting(SettingKeys.CreatorAutoExpandOptionTree, true));
        }
        finally { window.DataContext = null; window.Close(); }
    }
}
