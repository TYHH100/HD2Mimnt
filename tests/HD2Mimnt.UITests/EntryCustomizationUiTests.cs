using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.UI;
using HD2Mimnt.UI.ViewModels;
using HD2Mimnt.UI.Views;
using Microsoft.Extensions.DependencyInjection;

namespace HD2Mimnt.UITests;

public sealed partial class FluentAvaloniaUiTests
{
    [AvaloniaFact]
    public async Task EntryCustomization_ShouldHideRestoreAndKeepNavigationTagsAcrossThemesAndLanguages()
    {
        await using var scope = await UiScope.CreateAsync();
        var main = scope.Services.GetRequiredService<MainWindowViewModel>();
        await main.InitializeAsync();
        main.NavigateToSettingsCommand.Execute(null);
        var vm = main.SettingsViewModel;
        vm.GamePath = "invalid-game-path";
        var app = Avalonia.Application.Current!;
        var originalTheme = app.RequestedThemeVariant;
        var window = new MainWindow { DataContext = main, Width = 1100, Height = 800 };
        try
        {
            window.Show();
            void Layout()
            {
                Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                using var frame = window.CaptureRenderedFrame();
            }
            void Click(Control control)
            {
                Layout();
                var point = control.TranslatePoint(new Point(16, control.Bounds.Height / 2), window)!.Value;
                Assert.Same(control, (window.InputHitTest(point) as Visual)?.GetSelfAndVisualAncestors().OfType<Control>().FirstOrDefault(item => ReferenceEquals(item, control)));
                window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); Layout();
            }
            main.NotificationPanelViewModel.DismissAllToasts(); Layout();
            var settings = window.GetVisualDescendants().OfType<SettingsView>().Single();
            var categories = settings.FindControl<ListBox>("SettingsCategoryList")!;
            Click(categories.GetVisualDescendants().OfType<ListBoxItem>().Single(item => item.DataContext as string == "入口自定义"));
            Assert.True(vm.IsEntriesCategoryVisible);
            // 设置分组默认折叠，交互前先展开当前页的入口分组。
            settings.FindControl<FASettingsExpander>("EntryNavigationSettings")!.IsExpanded = true;
            Layout();
            Assert.Equal(MoreViewModel.AllCategories.Count, vm.ToolEntries.Count);
            var navigationOptions = settings.FindControl<ItemsControl>("NavigationEntryOptions")!;
            var browse = navigationOptions.GetVisualDescendants().OfType<ToggleSwitch>()
                .Single(toggle => toggle.DataContext is EntryVisibilityOption { Id: "navigation.browse" });
            Click(browse);
            Assert.False(vm.NavigationEntries.Single(entry => entry.Id == "navigation.browse").IsVisible);
            vm.SettingsEntries.Single(entry => entry.Id == "settings.cache").IsVisible = false;
            vm.ToolEntries.Single(entry => entry.Id == "tools.logs").IsVisible = false;
            Click(settings.FindControl<Button>("SaveSettingsButton")!);
            await vm.SaveCommand.ExecutionTask!; Layout();
            var navigation = window.FindControl<FANavigationView>("NavigationView")!;
            var browseEntry = navigation.MenuItems.OfType<FANavigationViewItem>().Single(item => item.Tag?.ToString() == "5");
            Assert.False(browseEntry.IsVisible);
            Assert.DoesNotContain("缓存", categories.Items.Cast<string>());
            Assert.Contains("存储位置", categories.Items.Cast<string>());
            Assert.False(vm.IsCacheCategoryVisible);
            Assert.Equal("入口自定义", categories.SelectedItem);
            Assert.True(navigation.MenuItems.OfType<FANavigationViewItem>().Single(item => item.Tag?.ToString() == "4").IsVisible);
            Assert.Contains("navigation.browse", scope.Services.GetRequiredService<SettingsService>().GetSetting(SettingKeys.HiddenEntries, Array.Empty<string>()));
            Assert.Contains("tools.logs", scope.Services.GetRequiredService<SettingsService>().GetSetting(SettingKeys.HiddenEntries, Array.Empty<string>()));
            Assert.DoesNotContain("日志", main.MoreViewModel.Categories);

            var localization = scope.Services.GetRequiredService<ILocalizationService>();
            foreach (var language in new[] { "zh-CN", "zh-TW", "en-US" })
            {
                await localization.SetLanguageAsync(language);
                foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
                {
                    app.RequestedThemeVariant = theme;
                    window.Width = 960; Layout();
                    main.NotificationPanelViewModel.DismissAllToasts(); Layout();
                    Assert.True(browse.IsEffectivelyVisible);
                    Assert.True(browse.Bounds.Width > 0);
                    Capture(window, theme.ToString(), $"entry-customization-{language}");
                }
            }

            await vm.ResetCommand.ExecuteAsync(null); Layout();
            Assert.True(browseEntry.IsVisible);
            Assert.Contains("存储位置", categories.Items.Cast<string>());
            Assert.Contains("日志", main.MoreViewModel.Categories);
            Click(navigation.MenuItems.OfType<FANavigationViewItem>().Single(item => item.Tag?.ToString() == "1"));
            Assert.Equal(1, main.SelectedTabIndex);
        }
        finally { window.DataContext = null; window.Close(); app.RequestedThemeVariant = originalTheme; }
    }

    [AvaloniaFact]
    public async Task EntryCustomization_ShouldFilterToolsCategoriesAndRestoreOnReset()
    {
        await using var scope = await UiScope.CreateAsync();
        var main = scope.Services.GetRequiredService<MainWindowViewModel>();
        await main.InitializeAsync();
        var vm = main.SettingsViewModel;

        main.SelectedTabIndex = 3;
        var window = new MainWindow { DataContext = main, Width = 1100, Height = 800 };
        try
        {
            window.Show();
            void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
            Layout();
            var more = window.GetVisualDescendants().OfType<MoreView>().Single();
            var tools = more.GetVisualDescendants().OfType<ListBox>()
                .Single(box => ReferenceEquals(box.ItemsSource, main.MoreViewModel.Categories));
            Assert.Equal("插件", tools.SelectedItem);

            vm.SelectedCategory = "入口自定义";
            vm.ToolEntries.Single(entry => entry.Id == "tools.logs").IsVisible = false;
            await vm.SaveCommand.ExecuteAsync(null); Layout();
            Assert.DoesNotContain("日志", main.MoreViewModel.Categories);
            Assert.DoesNotContain("日志", tools.Items.Cast<string>());
            Assert.Contains("外部工具", tools.Items.Cast<string>());
            // 隐藏非当前分类后，列表重绑不能丢掉原来的选中项。
            Assert.Equal("插件", tools.SelectedItem);

            await vm.ResetCommand.ExecuteAsync(null); Layout();
            Assert.Contains("日志", tools.Items.Cast<string>());
            // IAS 2.0 模型转换默认是实验功能，未开启时不应出现在工具页。
            var available = MoreViewModel.AllCategories.Count(category => category.Id != MoreViewModel.Ias2CategoryId);
            Assert.Equal(available, tools.ItemCount);
            Assert.Equal("插件", tools.SelectedItem);
        }
        finally { window.DataContext = null; window.Close(); }
    }

    [AvaloniaFact]
    public async Task ExperimentalIas2_ShouldHideToolCategoryUntilEnabled()
    {
        await using var scope = await UiScope.CreateAsync();
        var main = scope.Services.GetRequiredService<MainWindowViewModel>();
        await main.InitializeAsync();

        // 默认关闭：工具页不出现 IAS 2.0 分类。
        Assert.DoesNotContain("IAS 2.0 模型转换", main.MoreViewModel.Categories);

        var settings = scope.Services.GetRequiredService<SettingsService>();
        await settings.SetSettingAsync(SettingKeys.Ias2ConversionEnabled, true);
        Assert.Contains("IAS 2.0 模型转换", main.MoreViewModel.Categories);

        await settings.SetSettingAsync(SettingKeys.Ias2ConversionEnabled, false);
        Assert.DoesNotContain("IAS 2.0 模型转换", main.MoreViewModel.Categories);
    }
}
