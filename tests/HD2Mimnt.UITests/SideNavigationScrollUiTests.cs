using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using HD2Mimnt.UI;
using HD2Mimnt.UI.ViewModels;
using HD2Mimnt.UI.Views;
using Microsoft.Extensions.DependencyInjection;

namespace HD2Mimnt.UITests;

/// <summary>
/// 侧边分类/导航列表滚动回归。
/// 曾经的缺陷：设置页、工具页把分类 ListBox 放在纵向 StackPanel 里，被无限高度测量后整列溢出屏幕，
/// 最小窗口下末尾分类（设置页“关于”“入口自定义”、工具页“开发工具”）看不到也滚不到；
/// HellForge 左侧按钮列同样缺少滚动容器。这里在受限高度下用真实滚轮滚到底并点击末尾项。
/// </summary>
public sealed partial class FluentAvaloniaUiTests
{
    [AvaloniaFact]
    public async Task SideNavigationLists_ShouldScrollToLastItemAtSmallWindowSize()
    {
        await using var scope = await UiScope.CreateAsync();
        var main = scope.Services.GetRequiredService<MainWindowViewModel>();
        await main.InitializeAsync();
        var window = new MainWindow { DataContext = main, Width = 960, Height = 600 };
        try
        {
            window.Show();
            LayoutSideWindow(window);
            main.NotificationPanelViewModel.DismissAllToasts();
            LayoutSideWindow(window);

            // 设置页：最小窗口下分类列表超出可视高度，滚轮滚到底后“关于”与末尾“入口自定义”都应可达。
            main.NavigateToSettingsCommand.Execute(null);
            LayoutSideWindow(window);
            var settingsView = window.GetVisualDescendants().OfType<SettingsView>().Single();
            var settingsList = settingsView.FindControl<ListBox>("SettingsCategoryList")!;
            var settingsScroll = settingsList.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.True(settingsScroll.Extent.Height > settingsScroll.Viewport.Height + 0.5,
                $"最小窗口下设置分类应超出可视高度：extent={settingsScroll.Extent.Height:0.#} viewport={settingsScroll.Viewport.Height:0.#}");
            WheelSideListToEnd(window, settingsList, settingsScroll);

            var aboutItem = RequireSideListItem(window, settingsList, "关于");
            ClickSideListItem(window, aboutItem);
            Assert.Equal("关于", main.SettingsViewModel.SelectedCategory);
            Assert.True(settingsView.FindControl<FASettingsExpander>("AboutSettings")!.IsEffectivelyVisible);
            RequireSideListItem(window, settingsList, "入口自定义");

            // 工具页：同样在最小窗口下滚到底点击末尾“开发工具”。
            main.NavigateToToolsCommand.Execute(null);
            LayoutSideWindow(window);
            var moreView = window.GetVisualDescendants().OfType<MoreView>().Single();
            var toolsList = moreView.GetVisualDescendants().OfType<ListBox>()
                .Single(box => ReferenceEquals(box.ItemsSource, main.MoreViewModel.Categories));
            var toolsScroll = toolsList.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.True(toolsScroll.Extent.Height > toolsScroll.Viewport.Height + 0.5,
                $"最小窗口下工具分类应超出可视高度：extent={toolsScroll.Extent.Height:0.#} viewport={toolsScroll.Viewport.Height:0.#}");
            WheelSideListToEnd(window, toolsList, toolsScroll);

            var devToolsItem = RequireSideListItem(window, toolsList, "开发工具");
            ClickSideListItem(window, devToolsItem);
            Assert.Equal("开发工具", main.MoreViewModel.SelectedCategory);
        }
        finally { window.DataContext = null; window.Close(); }

        // HellForge 页左侧分类按钮：低高度窗口下滚到底点击最后的“日志”分类。
        var hf = scope.Services.GetRequiredService<HellForgeViewModel>();
        var hfView = new HellForgeView { DataContext = hf };
        var hfWindow = new Window { Width = 960, Height = 320, Content = hfView };
        try
        {
            hfWindow.Show();
            LayoutSideWindow(hfWindow);
            var navButtons = hfView.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Classes.Contains("side-nav")).ToArray();
            Assert.NotEmpty(navButtons);
            var hfScroll = navButtons[0].GetVisualAncestors().OfType<ScrollViewer>().First();
            Assert.True(hfScroll.Extent.Height > hfScroll.Viewport.Height + 0.5,
                $"低高度窗口下 HellForge 分类应超出可视高度：extent={hfScroll.Extent.Height:0.#} viewport={hfScroll.Viewport.Height:0.#}");
            WheelSideListToEnd(hfWindow, hfScroll, hfScroll);

            var logsButton = navButtons[^1];
            ClickSideListItem(hfWindow, logsButton);
            Assert.True(hf.IsLogsCategoryVisible);
        }
        finally { hfWindow.DataContext = null; hfWindow.Close(); hf.Dispose(); }
    }

    private static void LayoutSideWindow(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static void WheelSideListToEnd(Window window, Control target, ScrollViewer scroll)
    {
        LayoutSideWindow(window);
        var center = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
        for (var step = 0; step < 30; step++)
        {
            window.MouseWheel(center, new Vector(0, -3));
            LayoutSideWindow(window);
        }
        Assert.True(scroll.Offset.Y > 0, "滚轮应能滚动侧边列表");
        Assert.True(scroll.Offset.Y + scroll.Viewport.Height >= scroll.Extent.Height - 0.5,
            $"滚轮应能滚到列表末尾：offset={scroll.Offset.Y:0.#} viewport={scroll.Viewport.Height:0.#} extent={scroll.Extent.Height:0.#}");
    }

    private static ListBoxItem RequireSideListItem(Window window, ListBox list, string text)
    {
        LayoutSideWindow(window);
        var item = list.GetVisualDescendants().OfType<ListBoxItem>()
            .SingleOrDefault(box => box.DataContext as string == text);
        Assert.True(item != null, $"分类“{text}”未在滚动后创建");
        var topLeft = item!.TranslatePoint(new Point(0, 0), list)!.Value;
        Assert.True(topLeft.Y >= -0.5 && topLeft.Y + item.Bounds.Height <= list.Bounds.Height + 0.5,
            $"分类“{text}”未完整落在列表可视区域内：y={topLeft.Y:0.#} height={item.Bounds.Height:0.#} list={list.Bounds.Height:0.#}");
        return item;
    }

    private static void ClickSideListItem(Window window, Control control)
    {
        LayoutSideWindow(window);
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        Assert.True(point.X >= 0 && point.Y >= 0 && point.X <= window.Bounds.Width && point.Y <= window.Bounds.Height,
            $"目标不在窗口范围内：{point}");
        var hit = window.InputHitTest(point) as Visual;
        Assert.True(hit != null && (ReferenceEquals(hit, control) || control.IsVisualAncestorOf(hit)),
            $"点击命中 {hit?.GetType().Name ?? "null"}，不是目标 {control.GetType().Name}");
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        LayoutSideWindow(window);
    }
}
