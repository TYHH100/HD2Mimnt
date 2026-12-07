using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Tutorials;
using HD2Mimnt.UI.Controls;
using HD2Mimnt.UI.ViewModels;
using HD2Mimnt.UI.Services;
using Xunit;

namespace HD2Mimnt.UITests;

/// <summary>
/// 功能引导制作器与预览层回归：
/// 步骤编排要按顺序落到配置里，预览层要按锚点定位真实控件并显示文案，
/// 否则制作器产出的引导会在实际教程里指错位置。
/// </summary>
public sealed class TutorialMakerUiTests : IDisposable
{
    private readonly string _root;

    public TutorialMakerUiTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "hd2mimnt-tutorial-ui-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private TutorialMakerViewModel CreateMaker()
        => new(new TutorialDefinitionService(new TutorialDefinitionStore(_root)), new TutorialGuideCoordinator());

    [AvaloniaFact]
    public void AddStep_SelectsNewStepAndFillsCopy()
    {
        var maker = CreateMaker();

        maker.AddStepCommand.Execute(null);
        maker.AddStepCommand.Execute(null);

        Assert.Equal(2, maker.Steps.Count);
        Assert.Same(maker.Steps[1], maker.SelectedStep);
        Assert.Equal([0, 1], maker.Steps.Select(item => item.Index));

        maker.SelectedStep!.Title = "第二步";
        Assert.Equal("2. 第二步", maker.SelectedStep.ListLabel);
        maker.Detach();
    }

    [AvaloniaFact]
    public void MoveAndRemove_KeepOrderAndSelection()
    {
        var maker = CreateMaker();
        maker.AddStepCommand.Execute(null);
        maker.SelectedStep!.Title = "A";
        maker.AddStepCommand.Execute(null);
        maker.SelectedStep!.Title = "B";

        maker.MoveStepUpCommand.Execute(null);
        Assert.Equal(["B", "A"], maker.Steps.Select(item => item.Title));
        Assert.Equal("B", maker.SelectedStep!.Title);

        maker.RemoveStepCommand.Execute(null);
        Assert.Single(maker.Steps);
        Assert.Equal("A", maker.SelectedStep!.Title);
        maker.Detach();
    }

    [AvaloniaFact]
    public void BuildDefinition_TrimsCopyAndPreservesTarget()
    {
        var maker = CreateMaker();
        maker.TutorialTitle = "  模组库引导  ";
        maker.AddStepCommand.Execute(null);
        maker.SelectedStep!.Title = "  导入  ";
        maker.SelectedStep.Body = "  点击导入按钮  ";
        maker.SelectedStep.ApplyPick(new TutorialPickResult(
            TutorialTargetKind.Anchor,
            "name:ImportButton",
            ["name:ImportButton", "anchor:library.import"],
            null,
            "ImportButton",
            "Button",
            1));

        var definition = maker.BuildDefinition();

        Assert.Equal("模组库引导", definition.Title);
        Assert.Single(definition.Steps);
        Assert.Equal("导入", definition.Steps[0].Title);
        Assert.Equal("点击导入按钮", definition.Steps[0].Body);
        Assert.Equal("name:ImportButton", definition.Steps[0].Target.AnchorKey);
        Assert.Equal(["name:ImportButton", "anchor:library.import"], definition.Steps[0].Target.Candidates);
        Assert.Equal(1, definition.Steps[0].PageIndex);
        maker.Detach();
    }

    [AvaloniaFact]
    public void ApplyPick_Region_OverridesAnchorTarget()
    {
        var maker = CreateMaker();
        maker.AddStepCommand.Execute(null);
        var step = maker.SelectedStep!;
        step.ApplyPick(new TutorialPickResult(
            TutorialTargetKind.Anchor, "name:A", ["name:A"], null, "A", "Button", null));

        step.ApplyPick(new TutorialPickResult(
            TutorialTargetKind.Region, null, [], new TutorialRegion { X = 0.2, Y = 0.3, Width = 0.4, Height = 0.1 },
            "300×100", null, null));

        Assert.True(step.IsRegionTarget);
        Assert.Equal(string.Empty, step.AnchorKey);
        Assert.True(step.Region!.IsUsable);
        Assert.NotNull(maker.SelectedStep);
        maker.Detach();
    }

    [AvaloniaFact]
    public async Task ExportThenImport_ReplacesSteps()
    {
        var maker = CreateMaker();
        maker.TutorialTitle = "导出导入";
        maker.AddStepCommand.Execute(null);
        maker.SelectedStep!.Title = "唯一一步";
        maker.SelectedStep.Body = "说明";
        maker.SelectedStep.ApplyPick(new TutorialPickResult(
            TutorialTargetKind.Anchor, "name:Only", ["name:Only"], null, "Only", "Border", null));

        var json = maker.ExportJson();
        maker.NewTutorialCommand.Execute(null);
        Assert.Empty(maker.Steps);

        var imported = maker.ImportJson(json);

        Assert.NotNull(imported);
        Assert.Single(maker.Steps);
        Assert.Equal("唯一一步", maker.Steps[0].Title);
        Assert.Equal("导出导入", maker.TutorialTitle);
        Assert.False(Directory.EnumerateFiles(_root).Any());
        await Task.CompletedTask;
        maker.Detach();
    }

    [AvaloniaFact]
    public async Task Save_InvalidStep_ReportsIssueAndWritesNothing()
    {
        var maker = CreateMaker();
        maker.AddStepCommand.Execute(null);

        await maker.SaveCommand.ExecuteAsync(null);

        Assert.Contains("1", maker.StatusMessage);
        Assert.Empty(Directory.EnumerateFiles(_root));
        maker.Detach();
    }

    [AvaloniaFact]
    public async Task SaveThenLoad_RestoresStepsFromLibrary()
    {
        var maker = CreateMaker();
        maker.TutorialTitle = "保存回读";
        maker.AddStepCommand.Execute(null);
        maker.SelectedStep!.Title = "第一步";
        maker.SelectedStep.Body = "说明一";
        maker.SelectedStep.ApplyPick(new TutorialPickResult(
            TutorialTargetKind.Anchor, "name:Target", ["name:Target"], null, "Target", "Border", 0));

        await maker.SaveCommand.ExecuteAsync(null);
        Assert.Single(maker.Library);

        maker.NewTutorialCommand.Execute(null);
        Assert.Empty(maker.Steps);

        maker.SelectedLibraryItem = maker.Library[0];
        await maker.LoadSavedCommand.ExecuteAsync(null);

        Assert.Single(maker.Steps);
        Assert.Equal("第一步", maker.Steps[0].Title);
        maker.Detach();
    }

    [AvaloniaFact]
    public void MakerWindow_LoadsXamlAndReflectsStepSelection()
    {
        var maker = CreateMaker();
        var window = new HD2Mimnt.UI.Views.TutorialMakerWindow { DataContext = maker };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var stepList = window.FindControl<ListBox>("StepsList");
            Assert.NotNull(stepList);

            // 制作器要是独立工具窗口：任务栏能看见，拾取隐藏再恢复后仍挂在主窗口上。
            Assert.True(window.ShowInTaskbar);

            maker.AddStepCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Single(stepList!.ItemsSource!.Cast<object>());
            Assert.Equal(maker.SelectedStep, stepList.SelectedItem);
        }
        finally
        {
            window.Close();
            maker.Detach();
        }
    }

    [AvaloniaFact]
    public void MakerWindow_KeepsOwnerAndTaskbarEntryAfterPickingHide()
    {
        var owner = new Window { Width = 640, Height = 480 };
        var maker = CreateMaker();
        var window = new HD2Mimnt.UI.Views.TutorialMakerWindow { DataContext = maker };
        try
        {
            owner.Show();
            window.Show(owner);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(owner, window.Owner);

            // Avalonia 的 Hide() 会清空 Owner，恢复时若不显式带回归属窗口，制作器会脱离主窗口。
            maker.IsPicking = true;
            Dispatcher.UIThread.RunJobs();
            Assert.False(window.IsVisible);

            maker.IsPicking = false;
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.IsVisible);
            Assert.Same(owner, window.Owner);
            Assert.True(window.ShowInTaskbar);
        }
        finally
        {
            window.Close();
            owner.Close();
            maker.Detach();
        }
    }

    [AvaloniaFact]
    public void Resolver_PrefersInteractiveContainerAndBuildsCandidateChain()
    {
        var label = new TextBlock { Name = "ImportLabel" };
        var button = new Button { Name = "ImportButton", Content = label };
        var toolbar = new Border { Name = "LibraryToolbar", Child = button };
        var surface = new Grid { Children = { toolbar } };
        var window = new Window { Width = 400, Height = 300, Content = surface };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var found = TutorialTargetResolver.FindPickTarget(label, surface);

            Assert.NotNull(found);
            Assert.Same(button, found!.Value.Target);
            Assert.Equal("name:ImportButton", found.Value.Key);
            Assert.Equal(
                ["name:ImportButton", "name:LibraryToolbar"],
                TutorialTargetResolver.BuildCandidates(found.Value.Target, surface));
        }
        finally
        {
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Resolver_ExplicitAnchorKeyWinsOverName()
    {
        var label = new TextBlock { Name = "ImportLabel" };
        var button = new Button { Name = "ImportButton", Content = label };
        TutorialAnchor.SetKey(button, "library.import");
        var surface = new Grid { Children = { button } };
        var window = new Window { Width = 400, Height = 300, Content = surface };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var found = TutorialTargetResolver.FindPickTarget(label, surface);

            Assert.NotNull(found);
            Assert.Same(button, found!.Value.Target);
            Assert.Equal("anchor:library.import", found.Value.Key);
        }
        finally
        {
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Resolver_PrefersVisibleMatchWhenNameRepeats()
    {
        var hidden = new Border { Name = "Duplicate", Width = 40, Height = 40, IsVisible = false };
        var visible = new Border { Name = "Duplicate", Width = 40, Height = 40 };
        var surface = new Grid { Children = { hidden, visible } };
        var window = new Window { Width = 400, Height = 300, Content = surface };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var resolved = TutorialTargetResolver.Resolve(
                surface,
                new TutorialTarget { AnchorKey = "name:Duplicate" });

            Assert.Same(visible, resolved);
        }
        finally
        {
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Picker_HintAvoidsNavigationBandAndHoveredTarget()
    {
        // 不绘制背景的 Border 不参与命中测试，这里给一块实色背景模拟可拾取的功能区。
        var navItem = new Border
        {
            Name = "NavItem", Width = 90, Height = 40, Background = Brushes.DimGray,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top
        };
        var bottomItem = new Border
        {
            Name = "BottomItem", Width = 90, Height = 40, Background = Brushes.DimGray,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom
        };
        var surface = new Grid { Width = 600, Height = 400, Children = { navItem, bottomItem } };
        var overlay = new TutorialPickerOverlay { Source = surface };
        var root = new Grid { Children = { surface, overlay } };
        var window = new Window { Width = 600, Height = 400, Content = root };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
            overlay.Begin(pageIndex: 0);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);

            var hint = overlay.FindControl<Border>("HintCard")!;
            var frame = overlay.FindControl<Border>("HoverFrame")!;

            // 悬停顶部导航项：提示条不能进入导航带，也不能压住高亮框与标签。
            window.MouseMove(new Point(20, 20));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(frame.IsVisible, "悬停顶部导航项时未解析到目标控件");
            Assert.True(hint.Bounds.Y >= 104, $"提示条压住导航栏：{hint.Bounds}");
            Assert.False(hint.Bounds.Intersects(frame.Bounds), $"提示条压住高亮框：{hint.Bounds} / {frame.Bounds}");

            // 悬停底部元素：底部位置被占用时提示条应换到导航带下方。
            window.MouseMove(new Point(20, 380));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(frame.IsVisible, "悬停底部元素时未解析到目标控件");
            Assert.True(hint.Bounds.Y <= 160, $"提示条未避让底部目标：{hint.Bounds}");
            Assert.False(hint.Bounds.Intersects(frame.Bounds), $"提示条压住高亮框：{hint.Bounds} / {frame.Bounds}");
        }
        finally
        {
            overlay.End();
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void GuideOverlay_AnchorStep_HighlightsTargetAndShowsCopy()
    {
        var target = new Border { Name = "TourTarget", Width = 120, Height = 40 };
        var surface = new Canvas { Width = 600, Height = 400 };
        Canvas.SetLeft(target, 50);
        Canvas.SetTop(target, 60);
        surface.Children.Add(target);
        var overlay = new TutorialGuideOverlay { Source = surface };
        var root = new Grid();
        root.Children.Add(surface);
        root.Children.Add(overlay);
        var window = new Window { Width = 600, Height = 400, Content = root };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);

            var definition = new TutorialDefinition
            {
                Title = "预览",
                Steps =
                [
                    new TutorialStepDefinition
                    {
                        Title = "这一步讲导入",
                        Body = "点击左上角的导入按钮。",
                        Target = new TutorialTarget { AnchorKey = "name:TourTarget" },
                        TargetPadding = 6
                    }
                ]
            };

            overlay.Show(definition, 0);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);

            Assert.True(overlay.IsSessionActive);
            var frame = overlay.FindControl<Border>("TargetFrame");
            Assert.NotNull(frame);
            Assert.True(frame!.IsVisible);
            // 目标位于 (50,60) 120×40，外扩 6 像素后应为 (44,54) 132×52。
            Assert.Equal(44, frame.Bounds.X, 1);
            Assert.Equal(54, frame.Bounds.Y, 1);
            Assert.Equal(132, frame.Bounds.Width, 1);
            Assert.Equal(52, frame.Bounds.Height, 1);

            Assert.Equal("这一步讲导入", overlay.FindControl<TextBlock>("CardTitle")!.Text);
            Assert.Equal("点击左上角的导入按钮。", overlay.FindControl<TextBlock>("CardBody")!.Text);
            Assert.Equal("1 / 1", overlay.FindControl<TextBlock>("CardCounter")!.Text);
        }
        finally
        {
            overlay.Hide();
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void GuideOverlay_RegionStep_UsesNormalizedArea()
    {
        var surface = new Grid { Width = 600, Height = 400 };
        var overlay = new TutorialGuideOverlay { Source = surface };
        var root = new Grid();
        root.Children.Add(surface);
        root.Children.Add(overlay);
        var window = new Window { Width = 600, Height = 400, Content = root };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var definition = new TutorialDefinition
            {
                Steps =
                [
                    new TutorialStepDefinition
                    {
                        Title = "区域步骤",
                        Body = "这里是一块区域。",
                        Target = new TutorialTarget
                        {
                            Kind = TutorialTargetKind.Region,
                            Region = new TutorialRegion { X = 0.5, Y = 0.25, Width = 0.25, Height = 0.5 }
                        },
                        TargetPadding = 0
                    }
                ]
            };

            overlay.Show(definition, 0);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var frame = overlay.FindControl<Border>("TargetFrame")!;
            Assert.True(frame.IsVisible);
            Assert.Equal(300, frame.Bounds.X, 1);
            Assert.Equal(100, frame.Bounds.Y, 1);
            Assert.Equal(150, frame.Bounds.Width, 1);
            Assert.Equal(200, frame.Bounds.Height, 1);
        }
        finally
        {
            overlay.Hide();
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task GuideOverlay_MissingTarget_ShowsFallbackHint()
    {
        var surface = new Grid { Width = 600, Height = 400 };
        var overlay = new TutorialGuideOverlay { Source = surface };
        var root = new Grid();
        root.Children.Add(surface);
        root.Children.Add(overlay);
        var window = new Window { Width = 600, Height = 400, Content = root };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            overlay.Show(new TutorialDefinition
            {
                Steps =
                [
                    new TutorialStepDefinition
                    {
                        Title = "已消失的功能",
                        Body = "说明",
                        Target = new TutorialTarget { AnchorKey = "name:NotThere" }
                    }
                ]
            }, 0);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.False(overlay.FindControl<Border>("TargetFrame")!.IsVisible);
            Assert.True(overlay.FindControl<TextBlock>("UnavailableHint")!.IsVisible);
        }
        finally
        {
            overlay.Hide();
            window.Content = null;
            window.Close();
        }
        await Task.CompletedTask;
    }
}
