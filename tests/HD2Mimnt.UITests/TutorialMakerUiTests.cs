using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Tutorials;
using HD2Mimnt.UI.Controls;
using HD2Mimnt.UI.Localization;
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
    public void MakerWindow_ActionRow_ExposesPickCommands()
    {
        var maker = CreateMaker();
        var window = new HD2Mimnt.UI.Views.TutorialMakerWindow { DataContext = maker };
        try
        {
            window.Show();
            maker.AddStepCommand.Execute(null);
            maker.SelectedStep!.Title = "拖动排序";
            maker.SelectedStep.Body = "拖到列表顶部。";

            maker.NewActionKindSelection = maker.ActionKindOptions.First(option => option.Value == TutorialActionKind.Drag);
            maker.AddActionCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // 动作行里的拾取按钮必须真的接到制作器命令上：绑定路径（$parent[Window]）写错时按钮会变成死的。
            var pickLabel = UiLocalization.Current["TutorialMaker.ActionPick"];
            var pickButtons = window.GetVisualDescendants().OfType<Button>()
                .Where(button => Equals(button.Content, pickLabel) && button.IsEffectivelyVisible)
                .ToList();

            Assert.True(pickButtons.Count >= 2, "拖动动作应有起点与终点两个拾取按钮");
            Assert.Contains(pickButtons, button => ReferenceEquals(button.Command, maker.PickActionSourceCommand));
            Assert.Contains(pickButtons, button => ReferenceEquals(button.Command, maker.PickActionDestinationCommand));

            // 起点未拾取时显示“跟随步骤目标”，避免作者以为漏配了目标。
            Assert.Contains(
                window.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible),
                text => text.Text == UiLocalization.Current["TutorialMaker.Action.FollowStep"]);
        }
        finally
        {
            window.Close();
            maker.Detach();
        }
    }

    [AvaloniaFact]
    public void MakerWindow_NoTargetToggle_HidesTargetEditorsAndKeepsPickDisabled()
    {
        var maker = CreateMaker();
        var window = new HD2Mimnt.UI.Views.TutorialMakerWindow { DataContext = maker };
        try
        {
            window.Show();
            maker.AddStepCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // 勾选后高亮外扩、锚点键这些只对目标区域有意义的设置应当隐藏，拾取命令也要失效。
            var toggle = window.GetVisualDescendants().OfType<CheckBox>()
                .First(control => control.Content is string text && text.Contains("无需目标", StringComparison.Ordinal));
            Assert.False(toggle.IsChecked ?? false);

            toggle.IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.True(maker.SelectedStep!.NoTarget);
            // 可见性绑在包裹 Grid 上，子控件自身的 IsVisible 仍是 true，只能看 IsEffectivelyVisible。
            Assert.False(window.GetVisualDescendants().OfType<Slider>().First().IsEffectivelyVisible);
            Assert.False(maker.PickTargetCommand.CanExecute(null));

            toggle.IsChecked = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(maker.SelectedStep!.NoTarget);
            Assert.True(window.GetVisualDescendants().OfType<Slider>().First().IsEffectivelyVisible);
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
    public void Resolver_PicksListItemContainerByRelativePath()
    {
        // 模组列表是 ItemsControl + 卡片模板：卡片里的 PART_ContentPresenter 每个项都同名，
        // 不能按名字当锚点；但也不该把整块列表当成目标——点哪一行就该选中哪一行，
        // 所以这类模板控件用“具名列表 → 容器”的相对路径键。
        var list = new ListBox
        {
            Name = "ModsList",
            Width = 320,
            Height = 220,
            ItemsSource = new[] { "甲", "乙" },
            ItemTemplate = new FuncDataTemplate<string>((_, _) => new TextBlock { Text = "模组" }, supportsRecycling: true)
        };
        var root = new Grid { Children = { list } };
        var window = new Window { Width = 480, Height = 360, Content = root };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);

            var container = list.ContainerFromIndex(0);
            Assert.NotNull(container);
            var part = container!.GetVisualDescendants().OfType<ContentPresenter>().FirstOrDefault();
            Assert.NotNull(part);

            var found = TutorialTargetResolver.FindPickTarget(part, root);
            Assert.NotNull(found);
            Assert.Same(container, found!.Value.Target);
            Assert.StartsWith(TutorialAnchorKeys.PathPrefix, found.Value.Key);
            Assert.DoesNotContain(
                found.Value.Key, "PART_", StringComparison.OrdinalIgnoreCase);

            // 路径键能原样解析回同一张卡片（预览高亮的正是制作时点中的那一行）。
            var resolved = TutorialTargetResolver.Resolve(
                root, new TutorialTarget { AnchorKey = found.Value.Key });
            Assert.Same(container, resolved);

            // 模板部件名不能作为解析目标：旧配置里的 name:PART_ContentPresenter 必须落空，
            // 否则预览会把高亮画到第一个同名模板元素上。
            var loosePart = new Border { Name = "PART_ContentPresenter", Width = 40, Height = 20 };
            root.Children.Add(loosePart);
            window.UpdateLayout();
            Assert.Null(TutorialTargetResolver.Resolve(
                root, new TutorialTarget { AnchorKey = "name:PART_ContentPresenter" }));
        }
        finally
        {
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Resolver_PicksControlInsideListItemByNestedPath()
    {
        // 行内的开关也要能单独选中：路径键必须能穿过列表容器继续往下走到控件。
        var list = new ListBox
        {
            Name = "ModsList",
            Width = 320,
            Height = 220,
            ItemsSource = new[] { "甲" },
            ItemTemplate = new FuncDataTemplate<string>((_, _) =>
                new StackPanel { Children = { new ToggleSwitch(), new TextBlock { Text = "模组" } } }, supportsRecycling: true)
        };
        var root = new Grid { Children = { list } };
        var window = new Window { Width = 480, Height = 360, Content = root };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);

            var container = list.ContainerFromIndex(0);
            Assert.NotNull(container);
            var toggle = container!.GetVisualDescendants().OfType<ToggleSwitch>().FirstOrDefault();
            Assert.NotNull(toggle);

            var found = TutorialTargetResolver.FindPickTarget(toggle, root);
            Assert.NotNull(found);
            Assert.Same(toggle, found!.Value.Target);
            Assert.StartsWith(TutorialAnchorKeys.PathPrefix, found.Value.Key);
            Assert.Same(toggle, TutorialTargetResolver.Resolve(
                root, new TutorialTarget { AnchorKey = found.Value.Key }));
        }
        finally
        {
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void GuideOverlay_CenterPlacement_CentersCardInWindow()
    {
        var target = new Border { Name = "TourTarget", Width = 120, Height = 40 };
        var surface = new Canvas { Width = 600, Height = 400 };
        Canvas.SetLeft(target, 50);
        Canvas.SetTop(target, 60);
        surface.Children.Add(target);
        var overlay = new TutorialGuideOverlay { Source = surface };
        var root = new Grid { Children = { surface, overlay } };
        var window = new Window { Width = 600, Height = 400, Content = root };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);

            overlay.Show(new TutorialDefinition
            {
                Title = "居中",
                Steps =
                [
                    new TutorialStepDefinition
                    {
                        Title = "居中卡片",
                        Body = "看中间。",
                        Target = new TutorialTarget { AnchorKey = "name:TourTarget" },
                        CardPlacement = TutorialCardPlacement.Center
                    }
                ]
            }, 0);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);

            var card = overlay.FindControl<Border>("Card");
            Assert.NotNull(card);
            Assert.Equal((600 - card!.Bounds.Width) / 2, card.Bounds.X, 1);
            Assert.Equal((400 - card.Bounds.Height) / 2, card.Bounds.Y, 1);
        }
        finally
        {
            overlay.Hide();
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void GuideOverlay_DiagonalPlacement_SitsBesideTargetCorner()
    {
        // 目标放在右下，左上方位才有足够空间；卡片应完整落在目标左上角外侧。
        var target = new Border { Name = "TourTarget", Width = 120, Height = 40 };
        var surface = new Canvas { Width = 600, Height = 400 };
        Canvas.SetLeft(target, 420);
        Canvas.SetTop(target, 300);
        surface.Children.Add(target);
        var overlay = new TutorialGuideOverlay { Source = surface };
        var root = new Grid { Children = { surface, overlay } };
        var window = new Window { Width = 600, Height = 400, Content = root };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);

            overlay.Show(new TutorialDefinition
            {
                Title = "对角",
                Steps =
                [
                    new TutorialStepDefinition
                    {
                        Title = "左上方卡片",
                        Body = "看左上。",
                        Target = new TutorialTarget { AnchorKey = "name:TourTarget" },
                        // 关掉高亮外扩，断言才能直接用目标矩形换算卡片位置。
                        TargetPadding = 0,
                        CardPlacement = TutorialCardPlacement.TopLeft
                    }
                ]
            }, 0);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);

            var card = overlay.FindControl<Border>("Card");
            Assert.NotNull(card);
            const double gap = 16;
            Assert.Equal(420 - gap - card!.Bounds.Width, card.Bounds.X, 1);
            Assert.Equal(300 - gap - card.Bounds.Height, card.Bounds.Y, 1);
        }
        finally
        {
            overlay.Hide();
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void StepItem_RoundTripsFreeCardPosition()
    {
        var model = new TutorialStepDefinition
        {
            Title = "自由",
            Body = "说明",
            Target = new TutorialTarget { AnchorKey = "name:A" },
            CardPlacement = TutorialCardPlacement.Free,
            CardPosition = new TutorialCardPosition { X = 0.24, Y = 0.68 }
        };

        var item = TutorialStepItem.FromModel(model, 0);
        Assert.Equal(TutorialCardPlacement.Free, item.CardPlacement);
        Assert.Equal(0.24, item.CardPositionX!.Value, 3);
        Assert.Equal(0.68, item.CardPositionY!.Value, 3);

        var restored = item.ToModel();
        Assert.NotNull(restored.CardPosition);
        Assert.Equal(0.24, restored.CardPosition!.X, 3);
        Assert.Equal(0.68, restored.CardPosition.Y, 3);
    }

    [AvaloniaFact]
    public void PlacementOptions_IncludeFreeAndDiagonals()
    {
        var maker = CreateMaker();
        try
        {
            var values = maker.PlacementOptions.Select(option => option.Value).ToList();
            Assert.Contains(TutorialCardPlacement.Free, values);
            Assert.Contains(TutorialCardPlacement.Center, values);
            Assert.Contains(TutorialCardPlacement.TopLeft, values);
            Assert.Contains(TutorialCardPlacement.TopRight, values);
            Assert.Contains(TutorialCardPlacement.BottomLeft, values);
            Assert.Contains(TutorialCardPlacement.BottomRight, values);

            maker.AddStepCommand.Execute(null);
            maker.PlacementSelection = maker.PlacementOptions.First(option => option.Value == TutorialCardPlacement.Free);
            Assert.Equal(TutorialCardPlacement.Free, maker.SelectedStep!.CardPlacement);
            Assert.True(maker.IsFreePlacementSelected);
        }
        finally
        {
            maker.Detach();
        }
    }

    [AvaloniaFact]
    public void GuideOverlay_FreePlacement_UsesStoredPositionAndReportsDrag()
    {
        var target = new Border { Name = "TourTarget", Width = 60, Height = 30 };
        var surface = new Canvas { Width = 600, Height = 400 };
        Canvas.SetLeft(target, 20);
        Canvas.SetTop(target, 20);
        surface.Children.Add(target);
        var overlay = new TutorialGuideOverlay { Source = surface };
        var root = new Grid { Children = { surface, overlay } };
        var window = new Window { Width = 600, Height = 400, Content = root };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);

            overlay.Show(new TutorialDefinition
            {
                Title = "自由",
                Steps =
                [
                    new TutorialStepDefinition
                    {
                        Title = "自由卡片",
                        Body = "拖动看看。",
                        Target = new TutorialTarget { AnchorKey = "name:TourTarget" },
                        CardPlacement = TutorialCardPlacement.Free,
                        CardPosition = new TutorialCardPosition { X = 0.25, Y = 0.2 }
                    }
                ]
            }, 0);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);

            var card = overlay.FindControl<Border>("Card")!;
            // 归一化 0.25 / 0.2 应换算成窗口内的 (150, 80)。
            Assert.Equal(150, card.Bounds.X, 1);
            Assert.Equal(80, card.Bounds.Y, 1);

            TutorialCardMovedEventArgs? moved = null;
            overlay.CardMoved += (_, e) => moved = e;

            var beforeLeft = Canvas.GetLeft(card);
            var start = new Point(card.Bounds.X + 24, card.Bounds.Y + 12);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(new Point(start.X + 60, start.Y + 40));
            Dispatcher.UIThread.RunJobs();
            Assert.True(Canvas.GetLeft(card) > beforeLeft, "卡片未跟随拖动");
            window.MouseUp(new Point(start.X + 60, start.Y + 40), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.NotNull(moved);
            Assert.Equal(0, moved!.StepIndex);
            Assert.True(moved.X > 0.25, $"拖动后 X 应右移，实际 {moved.X}");
            Assert.True(moved.Y > 0.2, $"拖动后 Y 应下移，实际 {moved.Y}");
        }
        finally
        {
            overlay.Hide();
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
    public void StepItem_NoTargetToggle_KeepsPickedTargetForRestore()
    {
        var item = TutorialStepItem.FromModel(new TutorialStepDefinition
        {
            Title = "导入",
            Body = "点导入按钮。",
            Target = new TutorialTarget
            {
                AnchorKey = "name:ImportButton",
                Candidates = ["name:ImportButton"],
                DisplayName = "ImportButton"
            }
        }, 0);

        Assert.True(item.HasTarget);

        item.NoTarget = true;
        Assert.Equal(TutorialTargetKind.None, item.TargetKind);
        Assert.False(item.HasTarget);
        Assert.Equal(UiLocalization.Current["TutorialMaker.NoTargetSummary"], item.TargetSummary);
        // 无目标步骤不应把残留锚点写进配置，否则导出文件里同时存在“无目标”和具体控件。
        Assert.Null(item.ToModel().Target.AnchorKey);

        item.NoTarget = false;
        Assert.Equal(TutorialTargetKind.Anchor, item.TargetKind);
        Assert.Equal("name:ImportButton", item.AnchorKey);
        Assert.True(item.HasTarget);
    }

    [AvaloniaFact]
    public async Task Maker_NoTargetStep_DisablesPickAndSavesWithoutLocator()
    {
        var maker = CreateMaker();
        try
        {
            maker.AddStepCommand.Execute(null);
            var step = maker.SelectedStep!;
            step.Title = "开场介绍";
            step.Body = "这一节先说明整体流程。";
            step.ApplyPick(new TutorialPickResult(
                TutorialTargetKind.Anchor, "name:ImportButton", ["name:ImportButton"], null, "ImportButton", "Button", 1));

            Assert.False(maker.IsTargetlessStep);
            Assert.True(maker.PickTargetCommand.CanExecute(null));

            step.NoTarget = true;
            Assert.True(maker.IsTargetlessStep);
            Assert.False(maker.PickTargetCommand.CanExecute(null));

            var definition = maker.BuildDefinition();
            Assert.Equal(TutorialTargetKind.None, definition.Steps[0].Target.Kind);
            Assert.Null(definition.Steps[0].Target.AnchorKey);

            await maker.SaveCommand.ExecuteAsync(null);
            var loaded = await new TutorialDefinitionService(new TutorialDefinitionStore(_root)).LoadAsync(definition.Id);
            Assert.Equal(TutorialTargetKind.None, loaded.Steps[0].Target.Kind);
        }
        finally
        {
            maker.Detach();
        }
    }

    [AvaloniaFact]
    public async Task DemoRegistry_SwitchesScenesAndExitsOnPreviewEnd()
    {
        var scene = new RecordingDemoScene();
        var registry = new TutorialDemoSceneRegistry([scene]);

        using var first = JsonDocument.Parse("""{ "name": "A" }""");
        await registry.SwitchToAsync(new TutorialDemo { Kind = TutorialDemoKind.ModDetail, Data = first.RootElement.Clone() });
        Assert.Equal(["enter:A"], scene.Log);

        // 同一份数据重复应用（例如布局重算）不应反复进出场景。
        await registry.SwitchToAsync(new TutorialDemo { Kind = TutorialDemoKind.ModDetail, Data = first.RootElement.Clone() });
        Assert.Equal(["enter:A"], scene.Log);

        using var second = JsonDocument.Parse("""{ "name": "B" }""");
        await registry.SwitchToAsync(new TutorialDemo { Kind = TutorialDemoKind.ModDetail, Data = second.RootElement.Clone() });
        Assert.Equal(["enter:A", "exit", "enter:B"], scene.Log);

        registry.Exit();
        registry.Exit();
        Assert.Equal(["enter:A", "exit", "enter:B", "exit"], scene.Log);
    }

    [AvaloniaFact]
    public async Task DemoRegistry_DatalessScene_RunsWithEmptyObject()
    {
        var scene = new DatalessRecordingScene();
        var registry = new TutorialDemoSceneRegistry([scene]);

        // 入列场景不需要数据：作者只选场景、不填 JSON 也要能注入，否则“直接加进来”变成了必须准备文件。
        await registry.SwitchToAsync(new TutorialDemo { Kind = TutorialDemoKind.ModListed });
        Assert.Equal(["enter:{}"], scene.Log);

        registry.Exit();
        Assert.Equal(["enter:{}", "exit"], scene.Log);
    }

    [AvaloniaFact]
    public async Task DemoRegistry_ReportsWhetherSceneIsReady()
    {
        var registry = new TutorialDemoSceneRegistry([new RecordingDemoScene(), new DatalessRecordingScene()]);

        // 没配场景 = 不需要演示数据，视为就绪。
        Assert.True(await registry.SwitchToAsync(null));
        // 场景没注册（例如插件提供的场景缺失）：要如实报告，作者才知道虚拟数据没进来。
        Assert.False(await registry.SwitchToAsync(new TutorialDemo { Kind = TutorialDemoKind.ModelPreview }));

        using var payload = JsonDocument.Parse("""{ "name": "A" }""");
        Assert.True(await registry.SwitchToAsync(new TutorialDemo
        {
            Kind = TutorialDemoKind.ModDetail,
            Data = payload.RootElement.Clone()
        }));

        registry.Exit();
    }

    [AvaloniaFact]
    public void GuideOverlay_MarksInjectedDemoAndWarnsWhenSceneFails()
    {
        var surface = new Canvas { Width = 600, Height = 400 };
        var overlay = new TutorialGuideOverlay { Source = surface };
        overlay.EnsureDemoAsync = step => Task.FromResult(step.Title == "成功");

        var definition = new TutorialDefinition
        {
            Steps =
            [
                new TutorialStepDefinition
                {
                    Title = "成功",
                    Body = "虚拟数据已注入。",
                    Target = new TutorialTarget { Kind = TutorialTargetKind.None },
                    Demo = new TutorialDemo { Kind = TutorialDemoKind.ModListed }
                },
                new TutorialStepDefinition
                {
                    Title = "失败",
                    Body = "虚拟数据没注入。",
                    Target = new TutorialTarget { Kind = TutorialTargetKind.None },
                    Demo = new TutorialDemo { Kind = TutorialDemoKind.ModListed }
                }
            ]
        };
        var root = new Grid { Children = { surface, overlay } };
        var window = new Window { Width = 600, Height = 400, Content = root };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            overlay.Show(definition, 0);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var badge = overlay.FindControl<Border>("DemoBadge")!;
            var warning = overlay.FindControl<TextBlock>("DemoUnavailableHint")!;
            Assert.True(badge.IsVisible);
            Assert.False(warning.IsVisible);

            // 注入失败时改成提示作者：否则“看不到虚拟数据”会被误当成界面问题。
            overlay.Show(definition, 1);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.False(badge.IsVisible);
            Assert.True(warning.IsVisible);
        }
        finally
        {
            overlay.Hide();
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void GuideOverlay_ListedModWithoutPage_JumpsToLibrary()
    {
        var surface = new Grid { Width = 600, Height = 400 };
        var overlay = new TutorialGuideOverlay { Source = surface };
        overlay.EnsureDemoAsync = _ => Task.FromResult(true);
        var visited = new List<int>();
        overlay.NavigateToPageAsync = index =>
        {
            visited.Add(index);
            return Task.CompletedTask;
        };
        var root = new Grid { Children = { surface, overlay } };
        var window = new Window { Width = 600, Height = 400, Content = root };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // 入列场景没记页号：虚拟模组只在模组库列表里，留在当前页会什么都看不到。
            overlay.Show(new TutorialDefinition
            {
                Steps =
                [
                    new TutorialStepDefinition
                    {
                        Title = "库里有内容",
                        Body = "虚拟模组在列表顶部。",
                        Target = new TutorialTarget { Kind = TutorialTargetKind.None },
                        Demo = new TutorialDemo { Kind = TutorialDemoKind.ModListed }
                    }
                ]
            }, 0);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Equal([ModDetailDemoScene.LibraryPageIndex], visited);
        }
        finally
        {
            overlay.Hide();
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void StepItem_ToDemo_ReturnsSceneAndPayloadForPicking()
    {
        var plain = TutorialStepItem.FromModel(new TutorialStepDefinition(), 0);
        Assert.Null(plain.ToDemo());

        using var payload = JsonDocument.Parse("""{ "name": "示例模组" }""");
        var withDemo = TutorialStepItem.FromModel(new TutorialStepDefinition
        {
            Demo = new TutorialDemo { Kind = TutorialDemoKind.ModDetail, Data = payload.RootElement.Clone() }
        }, 0);

        // 拾取前要把同一份演示数据注入，作者才能在虚拟内容上框选。
        var demo = withDemo.ToDemo();
        Assert.NotNull(demo);
        Assert.Equal(TutorialDemoKind.ModDetail, demo!.Kind);
        Assert.Equal("示例模组", demo.Data!.Value.GetProperty("name").GetString());
    }

    [AvaloniaFact]
    public void StepItem_ListedModScene_AllowsEmptyJson()
    {
        var item = TutorialStepItem.FromModel(new TutorialStepDefinition
        {
            Title = "虚拟模组入列",
            Body = "列表里多了一条模组。",
            Target = new TutorialTarget { AnchorKey = "name:ModItemsControl" },
            Demo = new TutorialDemo { Kind = TutorialDemoKind.ModListed }
        }, 0);

        Assert.True(item.HasDemo);
        // 留空不是错误：预览会用内置示例模组。
        Assert.True(item.IsDemoJsonValid);
        Assert.Null(item.ToModel().Demo!.Data);

        Assert.True(TutorialDefinitionJson.Validate(new TutorialDefinition { Steps = [item.ToModel()] }).IsValid);
    }

    [AvaloniaFact]
    public void Library_AddsDemoModToListAndRemovesIt()
    {
        // 只测内存集合行为；服务为空即可，演示模组不会碰它们。
        var library = new LibraryViewModel(null!, null!, null!, null!, null!, null!, null!);
        var demo = TutorialDemoModFactory.Create(default);

        library.AddDemoMod(demo);
        var item = Assert.Single(library.FilteredMods);
        Assert.Equal(TutorialDemoModFactory.DemoModId, item.Id);
        Assert.False(library.IsEmpty);

        // 重复注入同一条不应叠出两份。
        library.AddDemoMod(demo);
        Assert.Single(library.FilteredMods);

        // 详情面板的删除对演示模组只在内存移除，不会走到真实删除。
        Assert.NotNull(item.DeleteCommand);
        item.DeleteCommand!.Execute(null);
        Assert.Empty(library.FilteredMods);
    }

    [AvaloniaFact]
    public void StepItem_RoundTripsDemoPayloadAndFlagsInvalidJson()
    {
        using var payload = JsonDocument.Parse("""{ "name": "示例模组", "tags": ["Armor"] }""");
        var item = TutorialStepItem.FromModel(new TutorialStepDefinition
        {
            Title = "虚拟详情",
            Body = "看这里。",
            Target = new TutorialTarget { AnchorKey = "name:A" },
            Demo = new TutorialDemo { Kind = TutorialDemoKind.ModDetail, Data = payload.RootElement.Clone() }
        }, 0);

        Assert.True(item.HasDemo);
        Assert.True(item.IsDemoJsonValid);
        Assert.Contains("示例模组", item.DemoJson, StringComparison.Ordinal);

        var restored = item.ToModel().Demo;
        Assert.NotNull(restored);
        Assert.Equal(TutorialDemoKind.ModDetail, restored!.Kind);
        Assert.Equal("示例模组", restored.Data!.Value.GetProperty("name").GetString());

        item.DemoJson = "{ 不是对象 }";
        Assert.False(item.IsDemoJsonValid);
        Assert.Null(item.ToModel().Demo!.Data);
    }

    [AvaloniaFact]
    public void Maker_DemoOptions_ListOnlyRegisteredScenes()
    {
        var maker = new TutorialMakerViewModel(
            new TutorialDefinitionService(new TutorialDefinitionStore(_root)),
            new TutorialGuideCoordinator(new TutorialDemoSceneRegistry([new RecordingDemoScene()])));
        try
        {
            var values = maker.DemoKindOptions.Select(option => option.Value).ToList();
            Assert.Contains(TutorialDemoKind.None, values);
            Assert.Contains(TutorialDemoKind.ModDetail, values);
            // 场景没实现就不该出现在下拉里，否则选了也没人执行。
            Assert.DoesNotContain(TutorialDemoKind.ModelPreview, values);

            maker.AddStepCommand.Execute(null);
            maker.DemoKindSelection = maker.DemoKindOptions.First(option => option.Value == TutorialDemoKind.ModDetail);
            Assert.Equal(TutorialDemoKind.ModDetail, maker.SelectedStep!.DemoKind);
            Assert.True(maker.IsDemoSelected);
        }
        finally
        {
            maker.Detach();
        }
    }

    [AvaloniaFact]
    public async Task ModelPreviewScene_RequiresExistingModelFile()
    {
        var scene = new ModelPreviewDemoScene(() => null);
        using var withoutPath = JsonDocument.Parse("{}");
        Assert.False(await scene.EnterAsync(withoutPath.RootElement.Clone()));

        using var missingFile = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            modelPath = Path.Combine(_root, "not-there.mdl")
        }));
        Assert.False(await scene.EnterAsync(missingFile.RootElement.Clone()));
    }

    [AvaloniaFact]
    public void Maker_DemoOptions_ListModelPreviewWhenSceneRegistered()
    {
        var maker = new TutorialMakerViewModel(
            new TutorialDefinitionService(new TutorialDefinitionStore(_root)),
            new TutorialGuideCoordinator(new TutorialDemoSceneRegistry(
                [new RecordingDemoScene(), new ModelPreviewDemoScene(() => null)])));
        try
        {
            var values = maker.DemoKindOptions.Select(option => option.Value).ToList();
            Assert.Contains(TutorialDemoKind.ModDetail, values);
            Assert.Contains(TutorialDemoKind.ModelPreview, values);
        }
        finally
        {
            maker.Detach();
        }
    }

    [AvaloniaFact]
    public void DemoModFactory_FillsDefaultsForMissingFields()
    {
        using var payload = JsonDocument.Parse("""{ "name": "  示例模组  " }""");
        var mod = TutorialDemoModFactory.Create(payload.RootElement);

        Assert.Equal("  示例模组  ", mod.Name);
        Assert.Equal("示例作者", mod.Author);
        Assert.Equal("1.0.0", mod.Version);
        Assert.Equal(TutorialDemoModFactory.DemoModId, mod.Id);
        Assert.Equal(HD2Mimnt.Core.Enums.ModCategory.Other, mod.Category);
        Assert.NotEmpty(mod.Description);
    }

    [AvaloniaFact]
    public void GuideOverlay_InjectsDemoDataBeforeLocatingTarget()
    {
        var target = new Border { Name = "DemoOnly", Width = 120, Height = 40, Background = Brushes.Red };
        var surface = new Canvas { Width = 600, Height = 400 };
        var overlay = new TutorialGuideOverlay { Source = surface };
        var injected = false;
        overlay.EnsureDemoAsync = _ =>
        {
            if (!injected)
            {
                injected = true;
                Canvas.SetLeft(target, 100);
                Canvas.SetTop(target, 80);
                surface.Children.Add(target);
            }

            return Task.FromResult(true);
        };
        var root = new Grid { Children = { surface, overlay } };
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
                        Title = "虚拟页面",
                        Body = "演示数据先就位。",
                        Target = new TutorialTarget { AnchorKey = "name:DemoOnly" },
                        TargetPadding = 0,
                        Demo = new TutorialDemo { Kind = TutorialDemoKind.ModDetail }
                    }
                ]
            }, 0);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);

            Assert.True(injected);
            var frame = overlay.FindControl<Border>("TargetFrame")!;
            Assert.True(frame.IsVisible, "演示数据注入后应能定位到目标");
            Assert.Equal(100, frame.Bounds.X, 1);
        }
        finally
        {
            overlay.Hide();
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void GuideOverlay_TargetlessStep_KeepsCurrentPageInsteadOfRecordedPage()
    {
        var surface = new Grid { Width = 600, Height = 400 };
        var overlay = new TutorialGuideOverlay { Source = surface };
        var visited = new List<int>();
        overlay.NavigateToPageAsync = index =>
        {
            visited.Add(index);
            return Task.CompletedTask;
        };
        var root = new Grid { Children = { surface, overlay } };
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
                        Title = "开场介绍",
                        Body = "先说明整体流程。",
                        Target = new TutorialTarget { Kind = TutorialTargetKind.None },
                        // 拾取时记录的页号（3 = 工具页）：勾选无目标后预览不能自己跳回去。
                        PageIndex = 3
                    },
                    new TutorialStepDefinition
                    {
                        Title = "模组库",
                        Body = "打开模组库。",
                        Target = new TutorialTarget { AnchorKey = "name:TourTarget" },
                        PageIndex = 1
                    },
                    new TutorialStepDefinition
                    {
                        Title = "虚拟详情",
                        Body = "这条靠演示数据撑起来。",
                        Target = new TutorialTarget { AnchorKey = "name:TourTarget" },
                        PageIndex = 3,
                        Demo = new TutorialDemo { Kind = TutorialDemoKind.ModDetail }
                    }
                ]
            };

            overlay.Show(definition, 0);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Empty(visited);

            // 有目标的步骤仍应按 pageIndex 切页，无目标的例外规则不能影响其它步骤。
            overlay.Show(definition, 1);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Equal([1], visited);

            // 演示数据步骤的页面由场景自己切，这里不能再按残留页号切一次。
            overlay.Show(definition, 2);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Equal([1], visited);
        }
        finally
        {
            overlay.Hide();
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void GuideOverlay_TargetlessStep_CentersCardWithoutHighlightOrHint()
    {
        var target = new Border { Name = "TourTarget", Width = 120, Height = 40 };
        var surface = new Canvas { Width = 600, Height = 400 };
        Canvas.SetLeft(target, 50);
        Canvas.SetTop(target, 60);
        surface.Children.Add(target);
        var overlay = new TutorialGuideOverlay { Source = surface };
        var root = new Grid { Children = { surface, overlay } };
        var window = new Window { Width = 600, Height = 400, Content = root };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);

            overlay.Show(new TutorialDefinition
            {
                Steps =
                [
                    new TutorialStepDefinition
                    {
                        Title = "开场介绍",
                        Body = "这里没有具体目标。",
                        Target = new TutorialTarget { Kind = TutorialTargetKind.None }
                    }
                ]
            }, 0);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);

            Assert.False(overlay.FindControl<Border>("TargetFrame")!.IsVisible);
            // 无目标是配置正确的正常情况，不能提示“目标已消失”。
            Assert.False(overlay.FindControl<TextBlock>("UnavailableHint")!.IsVisible);
            Assert.True(overlay.FindControl<TextBlock>("CardTitle")!.IsVisible);

            var card = overlay.FindControl<Border>("Card")!;
            Assert.Equal((600 - card.Bounds.Width) / 2, card.Bounds.X, 1);
            Assert.Equal((400 - card.Bounds.Height) / 2, card.Bounds.Y, 1);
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

    /// <summary>
    /// 拾取期间的页号必须实时读取：用户先切页再点目标时，步骤要记在新页面上，
    /// 否则预览到这一步不会切页（页号停在进入拾取时的那一页）。
    /// </summary>
    [AvaloniaFact]
    public void Picker_UsesLivePageIndexWhenHostSwitchesPage()
    {
        var target = new Border
        {
            Name = "LiveTarget", Width = 120, Height = 40, Background = Brushes.DimGray,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top
        };
        var surface = new Grid { Width = 600, Height = 400, Children = { target } };
        var overlay = new TutorialPickerOverlay { Source = surface };
        var root = new Grid { Children = { surface, overlay } };
        var window = new Window { Width = 600, Height = 400, Content = root };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var currentPage = 0;
            overlay.PageIndexProvider = () => currentPage;
            TutorialPickResult? picked = null;
            overlay.Picked += (_, result) => picked = result;

            overlay.Begin(pageIndex: 0);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // 用户在拾取过程中切到了模组库（页 1），再点同一个控件。
            currentPage = 1;
            window.MouseMove(new Point(20, 20));
            window.MouseDown(new Point(20, 20), MouseButton.Left);
            window.MouseUp(new Point(20, 20), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.NotNull(picked);
            Assert.Equal(1, picked!.PageIndex);
        }
        finally
        {
            overlay.End();
            window.Content = null;
            window.Close();
        }
    }

    /// <summary>
    /// 点导航项的默认动作是“把这一项本身记成目标”——顶部导航是常见引导目标；
    /// 只有按住 Ctrl 才是“切页继续拾取”，用来去别的页面选元素。
    /// </summary>
    [AvaloniaFact]
    public void Picker_NavigationItemPicksByDefaultAndCtrlClickSwitchesPage()
    {
        var navItem = new Border
        {
            Name = "NavItem", Width = 90, Height = 40, Background = Brushes.DimGray,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top
        };
        var target = new Border
        {
            Name = "PageTarget", Width = 120, Height = 40, Background = Brushes.DimGray,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom
        };
        var surface = new Grid { Width = 600, Height = 400, Children = { navItem, target } };
        var overlay = new TutorialPickerOverlay { Source = surface };
        var root = new Grid { Children = { surface, overlay } };
        var window = new Window { Width = 600, Height = 400, Content = root };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var navigated = new List<string>();
            overlay.TryNavigate = control =>
            {
                if (control.Name != "NavItem") return false;
                navigated.Add("1");
                return true;
            };
            var picked = new List<TutorialPickResult>();
            overlay.Picked += (_, result) => picked.Add(result);

            overlay.Begin(pageIndex: 0);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // 普通点击：选中导航项本身，不切页、不结束。
            window.MouseMove(new Point(20, 20));
            window.MouseDown(new Point(20, 20), MouseButton.Left);
            window.MouseUp(new Point(20, 20), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.Empty(navigated);
            var result = Assert.Single(picked);
            Assert.Equal("name:NavItem", result.AnchorKey);
            Assert.Equal(0, result.PageIndex);

            // Ctrl+点击：切页并保持拾取，导航项不会被记成目标。
            overlay.Begin(pageIndex: 0);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            picked.Clear();

            window.MouseMove(new Point(20, 20));
            window.MouseDown(new Point(20, 20), MouseButton.Left, RawInputModifiers.Control);
            window.MouseUp(new Point(20, 20), MouseButton.Left, RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(["1"], navigated);
            Assert.Empty(picked);
            Assert.True(overlay.IsVisible, "Ctrl+点导航后应继续拾取，而不是结束");

            // 切页后仍能正常拾取目标，页号取当时的实时值。
            overlay.PageIndexProvider = () => 1;
            window.MouseMove(new Point(560, 380));
            window.MouseDown(new Point(560, 380), MouseButton.Left);
            window.MouseUp(new Point(560, 380), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.Single(picked);
            Assert.Equal(1, picked[0].PageIndex);
        }
        finally
        {
            overlay.End();
            window.Content = null;
            window.Close();
        }
    }

    /// <summary>重复拾取另一个页面的元素时，页号必须跟着更新，不能沿用第一次的值。</summary>
    [AvaloniaFact]
    public void StepItem_ApplyPick_ReplacesPageIndexWithLatestPage()
    {
        var step = TutorialStepItem.FromModel(new TutorialStepDefinition(), 0);
        step.ApplyPick(new TutorialPickResult(
            TutorialTargetKind.Anchor, "name:OldTarget", [], null, "旧目标", "Border", 1));
        Assert.Equal(1, step.PageIndex);

        step.ApplyPick(new TutorialPickResult(
            TutorialTargetKind.Anchor, "name:NewTarget", [], null, "新目标", "Border", 4));
        Assert.Equal(4, step.PageIndex);
    }

    /// <summary>
    /// 动作演示：添加动作默认跟随步骤目标，选拖动时要求补终点；
    /// 保存配置时动作与循环开关要一起带走，否则预览就没有动画。
    /// </summary>
    [AvaloniaFact]
    public void Maker_AddAction_RoundTripsIntoDefinition()
    {
        var maker = CreateMaker();
        maker.AddStepCommand.Execute(null);
        var step = maker.SelectedStep!;
        step.Title = "拖动排序";
        step.Body = "按住这一行往上拖。";
        step.ApplyPick(new TutorialPickResult(
            TutorialTargetKind.Anchor, "name:ModsList", ["name:ModsList"], null, "ModsList", "ItemsControl", 0));

        maker.NewActionKindSelection = maker.ActionKindOptions.First(option => option.Value == TutorialActionKind.Drag);
        maker.AddActionCommand.Execute(null);

        var action = Assert.Single(step.Actions);
        Assert.True(action.IsDrag);
        Assert.True(maker.HasActions);
        Assert.Equal("跟随步骤目标", action.SourceSummary);

        // 拖动只有起点：保存前的校验应明确提示补终点，而不是静默丢动作。
        var definition = maker.BuildDefinition();
        var issues = TutorialDefinitionJson.Validate(definition);
        Assert.Contains(issues.Issues, issue => issue.Code == TutorialValidationCode.IncompleteAction);

        action.ApplyDestinationPick(new TutorialPickResult(
            TutorialTargetKind.Anchor, "path:name:ModsList/ListBoxItem#0", [], null, "第一行", "ListBoxItem", 0));
        step.ActionLoop = true;

        var draft = maker.BuildDefinition();
        var drag = Assert.Single(draft.Steps[0].Actions);
        Assert.Equal(TutorialActionKind.Drag, drag.Kind);
        Assert.Null(drag.Target);
        Assert.Equal("path:name:ModsList/ListBoxItem#0", drag.ToTarget!.AnchorKey);
        Assert.True(draft.Steps[0].ActionLoop);

        // 复制步骤时要带上动作脚本，否则复制出来的是“同一段文案但没有动画”。
        maker.DuplicateStepCommand.Execute(null);
        var copy = maker.Steps[1];
        Assert.Single(copy.Actions);
        Assert.True(copy.ActionLoop);
        maker.Detach();
    }

    /// <summary>换动作类型时回到该类型的建议时长，避免把拖动的 1.4 秒带到单击上。</summary>
    [AvaloniaFact]
    public void ActionItem_KindChange_ResetsDurationToKindDefault()
    {
        var maker = CreateMaker();
        maker.AddStepCommand.Execute(null);
        maker.NewActionKindSelection = maker.ActionKindOptions.First(option => option.Value == TutorialActionKind.Drag);
        maker.AddActionCommand.Execute(null);

        var action = maker.SelectedStep!.Actions[0];
        action.DurationMs = 3000;
        action.KindSelection = maker.ActionKindOptions.First(option => option.Value == TutorialActionKind.Click);

        Assert.Equal(TutorialActionKind.Click, action.Kind);
        Assert.Equal(TutorialAction.DefaultDuration(TutorialActionKind.Click), action.DurationMs);
        maker.Detach();
    }

    /// <summary>只记录进出调用的演示场景，用来验证注册表的切换与撤除时机。</summary>
    private sealed class RecordingDemoScene : ITutorialDemoScene
    {
        public List<string> Log { get; } = [];

        public TutorialDemoKind Kind => TutorialDemoKind.ModDetail;

        public Task<bool> EnterAsync(JsonElement data)
        {
            Log.Add("enter:" + data.GetProperty("name").GetString());
            return Task.FromResult(true);
        }

        public void Exit() => Log.Add("exit");
    }

    /// <summary>虚拟模组入列场景的替身：记录注册表是否在缺数据时仍注入，以及收到的空对象。</summary>
    private sealed class DatalessRecordingScene : ITutorialDemoScene
    {
        public List<string> Log { get; } = [];

        public TutorialDemoKind Kind => TutorialDemoKind.ModListed;

        public Task<bool> EnterAsync(JsonElement data)
        {
            Log.Add("enter:" + data.GetRawText());
            return Task.FromResult(true);
        }

        public void Exit() => Log.Add("exit");
    }
}
