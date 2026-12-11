using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using HD2Mimnt.Core;
using HD2Mimnt.UI;
using HD2Mimnt.UI.ViewModels;
using HD2Mimnt.UI.Views;
using Microsoft.Extensions.DependencyInjection;

namespace HD2Mimnt.UITests;

public sealed partial class FluentAvaloniaUiTests
{
    [AvaloniaFact]
    public async Task VersionDisplays_ShouldFollowSingleBuildVersion()
    {
        await using var scope = await UiScope.CreateAsync();
        Assert.NotEmpty(AppInfo.Version);
        Assert.DoesNotContain("+", AppInfo.Version);
        var main = scope.Services.GetRequiredService<MainWindowViewModel>();
        await main.InitializeAsync();
        var window = new MainWindow { DataContext = main, Width = 1000, Height = 700 };
        try
        {
            window.Show();
            window.UpdateLayout();
            var badge = window.FindControl<Border>("VersionBadge")!;
            Assert.Equal($"v{AppInfo.Version}", badge.GetVisualDescendants().OfType<TextBlock>().Single().Text);

            main.SettingsViewModel.SelectedCategory = "关于";
            main.SelectedTabIndex = 4;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var settingsView = window.GetVisualDescendants().OfType<SettingsView>().Single();
            // 关于与许可证分组默认折叠，先展开再读取版本与许可证内容。
            settingsView.FindControl<FASettingsExpander>("AboutSettings")!.IsExpanded = true;
            settingsView.FindControl<FASettingsExpander>("LicenseSettings")!.IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var aboutLines = settingsView
                .GetVisualDescendants().OfType<TextBlock>()
                .Select(text => text.Text ?? string.Empty)
                .Where(text => text.Contains("Helldivers 2", StringComparison.Ordinal))
                .ToArray();
            Assert.Contains(aboutLines, text => text.Contains(AppInfo.Version, StringComparison.Ordinal));
            Assert.NotNull(settingsView.FindControl<Button>("OpenRepositoryButton"));
            var licenses = settingsView.FindControl<ItemsControl>("ThirdPartyLicenseList");
            Assert.NotNull(licenses);
            Assert.NotEmpty((IEnumerable<ThirdPartyLicense>)licenses.ItemsSource!);
        }
        finally { window.Content = null; window.Close(); }
    }
}
