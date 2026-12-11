using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using HD2Mimnt.UI.ViewModels;
using HD2Mimnt.UI.Views;
using Microsoft.Extensions.DependencyInjection;

namespace HD2Mimnt.UITests;

public sealed partial class FluentAvaloniaUiTests
{
    [AvaloniaFact]
    public async Task SettingsExpanders_ShouldAllStartCollapsed()
    {
        await using var scope = await UiScope.CreateAsync();
        var vm = scope.Services.GetRequiredService<SettingsViewModel>();
        await vm.LoadAsync();
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Content = view, Width = 1100, Height = 800 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();

            // 设置页分组默认全部折叠（含配置文件与部署），避免长页面；只验证各分类内实际可见的分组。
            foreach (var category in new[] { "游戏", "配置文件", "模组库", "存储位置", "外观", "关于", "入口自定义" })
            {
                vm.SelectedCategory = category;
                Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                var expanders = view.GetVisualDescendants().OfType<FASettingsExpander>()
                    .Where(expander => expander.IsEffectivelyVisible).ToArray();
                Assert.NotEmpty(expanders);
                Assert.All(expanders, expander => Assert.False(expander.IsExpanded));
            }
        }
        finally { window.DataContext = null; window.Close(); }
    }
}
