using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Rendering.Composition;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HD2Mimnt.Application.Services;
using HD2Mimnt.UI.Services;
using HD2Mimnt.UI.ViewModels;
using HD2Mimnt.UI.Views;
using Microsoft.Extensions.DependencyInjection;

namespace HD2Mimnt.UITests;

public sealed partial class FluentAvaloniaUiTests
{
    [AvaloniaFact]
    public async Task InterfaceAnimationsSetting_ShouldToggleMotionStylesAndSkipJelly()
    {
        var motionBefore = UiMotion.IsEnabled;
        await using var scope = await UiScope.CreateAsync();
        var main = scope.Services.GetRequiredService<MainWindowViewModel>();
        await main.SettingsViewModel.LoadAsync();

        var host = new Grid();
        host.Classes.Add("motion");
        var probe = new Border { Height = 40 };
        probe.Classes.Add("mod-card");
        host.Children.Add(probe);

        var jellyRoot = new Grid();
        jellyRoot.Children.Add(new Border { Width = 40, Height = 20 });

        var window = new Window
        {
            Width = 400,
            Height = 300,
            Content = new StackPanel { Children = { host, jellyRoot } }
        };
        var animator = new PageJellyAnimator(jellyRoot);
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.NotNull(probe.Transitions);
            Assert.True(probe.Transitions!.Count >= 1);

            main.SettingsViewModel.EnableAnimations = false;
            await main.ApplyAppearanceAsync();
            host.Classes.Set("motion", false);
            Dispatcher.UIThread.RunJobs();

            Assert.False(UiMotion.IsEnabled);
            Assert.True(probe.Transitions is null || probe.Transitions.Count == 0);
            animator.Start();
            Assert.False(animator.IsActive);

            main.SettingsViewModel.EnableAnimations = true;
            await main.ApplyAppearanceAsync();
            host.Classes.Set("motion", true);
            Dispatcher.UIThread.RunJobs();

            Assert.True(UiMotion.IsEnabled);
            Assert.NotNull(probe.Transitions);
            Assert.True(probe.Transitions!.Count >= 1);
            animator.Start();
            Assert.True(animator.IsActive);
        }
        finally
        {
            animator.Stop();
            main.SettingsViewModel.EnableAnimations = true;
            UiMotion.Apply(motionBefore);
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task SurfaceEntrance_Pop_ShouldStartTransparentAndSettleAtRestState()
    {
        var motionBefore = UiMotion.IsEnabled;
        UiMotion.Apply(true);
        var surface = new Border
        {
            Width = 240, Height = 160, Background = Brushes.Orange,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        MotionEffects.SetSurface(surface, SurfaceMotion.Pop);
        var scrim = new Border { Background = Brushes.DimGray, IsVisible = false, Child = surface };
        MotionEffects.SetEntrance(scrim, true);
        var host = new Grid { Children = { scrim } };
        host.Classes.Add("motion");
        var window = new Window { Width = 400, Height = 300, Content = host };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var visual = ElementComposition.GetElementVisual(surface)!;

            // 先关闭动效直显一次，取得落位后的基准画面与基准状态。
            UiMotion.Apply(false);
            scrim.IsVisible = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            // 区域要在浮层可见并排版之后再量：此前表面尺寸为 0。
            var region = CaptureRegion(window, surface);
            var instant = ReadPixels(window, region, ticks: 1);
            var restOffset = visual.Offset;
            var restScale = visual.Scale;
            var restCenter = visual.CenterPoint;

            scrim.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            // 未显示时的画面：显示后的第一帧必须与它一致。
            var hidden = ReadPixels(window, region, ticks: 1);
            UiMotion.Apply(true);
            scrim.IsVisible = true;
            // 只跑渲染及以上的调度作业。真机上可见性变化排的渲染提交先于 Loaded 优先级的入场动画，
            // 这一帧如果已经是落位画面，浮层就会先闪一下再淡入。
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
            var first = ReadLastFrame(window, region);
            Assert.True(CountDifferent(first, hidden) < 200,
                $"显示后的第一帧不应直接是落位画面：{CountDifferent(first, hidden)}");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            // Pop 以表面自身的中心为缩放基准：中心点被改写即说明入场已经排上。
            Assert.Equal(new Vector3D(120, 80, 0), visual.CenterPoint);
            // 无头合成器按真实时间走，截图前的这一次渲染就是动画的 t=0 帧。
            var opening = ReadPixels(window, region, ticks: 1);

            await Task.Delay(700);
            Dispatcher.UIThread.RunJobs();
            var settled = ReadPixels(window, region);
            Assert.True(CountDifferent(opening, settled) > 10_000,
                $"入场首帧应明显不同于落位帧：{CountDifferent(opening, settled)}");
            // 落位后不留残留：画面与关闭动效时一致，中心点、位移与缩放都回到基准值。
            Assert.True(CountDifferent(settled, instant) < 200,
                $"落位后的画面应与关闭动效时一致：{CountDifferent(settled, instant)}");
            Assert.Equal(restOffset, visual.Offset);
            Assert.Equal(restScale, visual.Scale);
            Assert.Equal(restCenter, visual.CenterPoint);
        }
        finally
        {
            UiMotion.Apply(motionBefore);
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task SurfaceEntrance_SlideFromRight_ShouldStartOffscreenAndSettle()
    {
        var motionBefore = UiMotion.IsEnabled;
        UiMotion.Apply(true);
        var drawer = new Border
        {
            Width = 120, Height = 200, Background = Brushes.Orange,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center
        };
        MotionEffects.SetSurface(drawer, SurfaceMotion.SlideFromRight);
        var scrim = new Border { Background = Brushes.DimGray, IsVisible = false, Child = drawer };
        MotionEffects.SetEntrance(scrim, true);
        var host = new Grid { Children = { scrim } };
        host.Classes.Add("motion");
        var window = new Window { Width = 400, Height = 300, Content = host };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var visual = ElementComposition.GetElementVisual(drawer)!;

            // 先关闭动效直显一次，取得落位后的基准画面与基准状态。
            UiMotion.Apply(false);
            scrim.IsVisible = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            // 区域要在浮层可见并排版之后再量：此前抽屉尺寸为 0。
            var region = CaptureRegion(window, drawer);
            var instant = ReadPixels(window, region, ticks: 1);
            var restOffset = visual.Offset;
            var restScale = visual.Scale;
            var restCenter = visual.CenterPoint;

            scrim.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            // 未显示时的画面：显示后的第一帧必须与它一致。
            var hidden = ReadPixels(window, region, ticks: 1);
            UiMotion.Apply(true);
            scrim.IsVisible = true;
            // 只跑渲染及以上的调度作业并推一拍渲染。真机上可见性变化排的渲染提交先于 Loaded 优先级的入场动画，
            // 这一帧如果已经是落位画面，浮层就会先闪一下再淡入。
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
            var first = ReadLastFrame(window, region);
            Assert.True(CountDifferent(first, hidden) < 200,
                $"显示后的第一帧不应直接是落位画面：{CountDifferent(first, hidden)}");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            // 抽屉从自身宽度处滑入：首帧整块还在窗口右边缘之外，区域内只剩遮罩。
            var opening = ReadPixels(window, region, ticks: 1);
            await Task.Delay(700);
            Dispatcher.UIThread.RunJobs();
            var settled = ReadPixels(window, region);
            Assert.True(CountDifferent(opening, settled) > 10_000,
                $"抽屉首帧应尚未滑入：{CountDifferent(opening, settled)}");
            // 滑入不做缩放，落位后不留残留。
            Assert.True(CountDifferent(settled, instant) < 200,
                $"抽屉落位后的画面应与关闭动效时一致：{CountDifferent(settled, instant)}");
            Assert.Equal(restOffset, visual.Offset);
            Assert.Equal(restScale, visual.Scale);
            Assert.Equal(restCenter, visual.CenterPoint);
        }
        finally
        {
            UiMotion.Apply(motionBefore);
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SurfaceEntrance_InterruptedBeforePlay_ShouldNotStayTransparent()
    {
        var motionBefore = UiMotion.IsEnabled;
        var surface = new Border { Width = 240, Height = 160, Background = Brushes.Orange };
        MotionEffects.SetSurface(surface, SurfaceMotion.Pop);
        var scrim = new Border
        {
            Background = Brushes.DimGray, IsVisible = false, Child = surface, Padding = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        MotionEffects.SetEntrance(scrim, true);
        var host = new Grid { Children = { scrim } };
        host.Classes.Add("motion");
        var window = new Window { Width = 400, Height = 300, Content = host };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // 关闭动效直显一次，取得落位后的基准画面。
            UiMotion.Apply(false);
            scrim.IsVisible = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var region = CaptureRegion(window, scrim);
            var instant = ReadPixels(window, region, ticks: 1);

            // 显示后没等入场排上就又隐藏：按住动画要撤掉，之后直显时不能是透明的。
            scrim.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            UiMotion.Apply(true);
            scrim.IsVisible = true;
            scrim.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            UiMotion.Apply(false);
            scrim.IsVisible = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var afterHide = ReadPixels(window, region, ticks: 1);
            Assert.True(CountDifferent(afterHide, instant) < 200,
                $"隐藏应撤掉按住动画：{CountDifferent(afterHide, instant)}");

            // 显示后动效被关闭：排上的入场发现动效已关，同样要把透明度还回去。
            scrim.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            UiMotion.Apply(true);
            scrim.IsVisible = true;
            UiMotion.Apply(false);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var afterDisable = ReadPixels(window, region, ticks: 1);
            Assert.True(CountDifferent(afterDisable, instant) < 200,
                $"关闭动效应还回透明度：{CountDifferent(afterDisable, instant)}");
        }
        finally
        {
            UiMotion.Apply(motionBefore);
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task StaggeredSurface_ShouldStayInvisibleUntilItsTurn()
    {
        var motionBefore = UiMotion.IsEnabled;
        UiMotion.Apply(true);
        // 四个表面依次错后 40/80/120/120 毫秒入场。
        var surfaces = Enumerable.Range(0, 4)
            .Select(_ => new Border { Width = 60, Height = 60, Background = Brushes.Orange }).ToArray();
        foreach (var item in surfaces) MotionEffects.SetSurface(item, SurfaceMotion.Pop);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var item in surfaces) row.Children.Add(item);
        var scrim = new Border
        {
            Background = Brushes.DimGray, IsVisible = false, Padding = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = row
        };
        MotionEffects.SetEntrance(scrim, true);
        var host = new Grid { Children = { scrim } };
        host.Classes.Add("motion");
        var window = new Window { Width = 400, Height = 300, Content = host };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var last = surfaces[^1];

            scrim.IsVisible = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            // 区域要在浮层显示并排版之后再量：此前表面尺寸为 0。
            var region = CaptureRegion(window, last);
            // 遮罩已经显形一半时第四个表面还没轮到：延迟期间它必须停在首帧的透明，
            // 否则会先跟着遮罩露出来，轮到它时再跳回透明重新弹出。
            await Task.Delay(30);
            var midway = CenterSpread(ReadPixels(window, region, ticks: 1), region);
            Assert.True(midway <= 2, $"还没轮到的表面不应先露出来：中心像素通道差 {midway}");
            await Task.Delay(700);
            var settled = CenterSpread(ReadPixels(window, region), region);
            Assert.True(settled > 60, $"轮到后应照常落位：中心像素通道差 {settled}");
        }
        finally
        {
            UiMotion.Apply(motionBefore);
            window.Content = null;
            window.Close();
        }
    }

    /// <summary>区域中心像素三个颜色通道的极差：纯灰（遮罩）接近 0，叠上橙色后明显变大。</summary>
    private static int CenterSpread(byte[] pixels, PixelRect rect)
    {
        var offset = ((rect.Height / 2) * rect.Width + rect.Width / 2) * 4;
        var channels = new[] { pixels[offset], pixels[offset + 1], pixels[offset + 2] };
        return channels.Max() - channels.Min();
    }

    [AvaloniaFact]
    public void ButtonPress_ShouldScaleDownOnlyWhilePressedAndOnlyWithMotion()
    {
        var button = new Button
        {
            Width = 120, Height = 32,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        var host = new Grid { Children = { button } };
        host.Classes.Add("motion");
        var window = new Window { Width = 300, Height = 200, Content = host };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;

            // 旋转带过渡时直接读 RenderTransform 可能是动画中间帧，这里一律读不含动画的目标值。
            Assert.True(Assert.IsType<TransformOperations>(PressTarget(button)).IsIdentity);
            window.MouseDown(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var pressed = Assert.Single(Assert.IsType<TransformOperations>(PressTarget(button)).Operations);
            Assert.Equal(TransformOperation.OperationType.Scale, pressed.Type);
            Assert.Equal(0.97, pressed.Data.Scale.X, 6);
            Assert.Equal(0.97, pressed.Data.Scale.Y, 6);

            window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(Assert.IsType<TransformOperations>(PressTarget(button)).IsIdentity);

            // 关闭动效后按下不再变形。
            host.Classes.Set("motion", false);
            Dispatcher.UIThread.RunJobs();
            window.MouseDown(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.False(button.GetBaseValue<ITransform?>(Visual.RenderTransformProperty).HasValue);
            window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
        finally
        {
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ExpandChevron_Checked_ShouldPointDownNotLeft()
    {
        // 展开箭头的旋转只能应用一次：模板 Border 若再绑定同一个 RenderTransform 会叠成 180°，箭头朝左。
        var app = Avalonia.Application.Current!;
        Assert.True(app.TryGetResource("ExpandChevronToggleTheme", app.ActualThemeVariant, out var themeResource));
        var theme = (ControlTheme)themeResource!;
        var collapsed = new Viewbox { Width = 96, Height = 96, Child = new ToggleButton { Theme = theme } };
        var expanded = new Viewbox { Width = 96, Height = 96, Child = new ToggleButton { Theme = theme, IsChecked = true } };
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 16, Margin = new Thickness(16), Children = { collapsed, expanded }
        };
        var window = new Window { Width = 260, Height = 140, Content = panel };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            // 右向与左向 chevron 都是“高大于宽”，只有朝下才是“宽大于高”。
            var collapsedRegion = CaptureRegion(window, collapsed);
            var expandedRegion = CaptureRegion(window, expanded);
            var collapsedBounds = BrightBounds(ReadPixels(window, collapsedRegion), collapsedRegion);
            var expandedBounds = BrightBounds(ReadPixels(window, expandedRegion), expandedRegion);
            Assert.True(collapsedBounds.Height > collapsedBounds.Width, $"收起态应朝右：{collapsedBounds}");
            Assert.True(expandedBounds.Width > expandedBounds.Height, $"展开态应朝下：{expandedBounds}");
        }
        finally
        {
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ExpandChevron_ShouldGainRotationTransitionOnlyWithMotionAndKeepOtherTransitions()
    {
        var app = Avalonia.Application.Current!;
        Assert.True(app.TryGetResource("ExpandChevronToggleTheme", app.ActualThemeVariant, out var themeResource));
        var chevron = new ToggleButton { Theme = (ControlTheme)themeResource! };
        chevron.Classes.Add("expand-chevron");
        var plain = new ToggleButton { Content = "普通开关" };
        var host = new Grid { Children = { chevron, plain } };
        var window = new Window { Width = 200, Height = 120, Content = host };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Empty(chevron.Transitions ?? new Transitions());

            host.Classes.Add("motion");
            Dispatcher.UIThread.RunJobs();

            // 展开/收起箭头靠 TransformOperationsTransition 旋转；FluentAvalonia 的普通 ToggleButton 模板用 RotateTransform，
            // 变换过渡会把它当成恒等变换，所以只给带 expand-chevron 类的箭头加。
            Assert.Contains(chevron.Transitions!, transition => transition is TransformOperationsTransition);
            Assert.Equal(3, chevron.Transitions!.Count(transition => transition is BrushTransition or DoubleTransition));
            Assert.DoesNotContain(plain.Transitions!, transition => transition is TransformOperationsTransition);
            Assert.Equal(3, plain.Transitions!.Count);
        }
        finally
        {
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void LoopMotion_StylesShouldFollowMotionClass()
    {
        var chip = new Border { Classes = { "notice-chip", "blinking" }, Width = 60, Height = 20 };
        var outline = new Border { Classes = { "notice-outline" }, Width = 60, Height = 40 };
        var host = new Grid { Children = { chip, outline } };
        var window = new Window { Width = 200, Height = 120, Content = host };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Equal(LoopMotion.None, MotionEffects.GetLoop(chip));
            Assert.Equal(LoopMotion.None, MotionEffects.GetLoop(outline));

            host.Classes.Add("motion");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(LoopMotion.Blink, MotionEffects.GetLoop(chip));
            Assert.Equal(LoopMotion.Breathe, MotionEffects.GetLoop(outline));

            host.Classes.Set("motion", false);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(LoopMotion.None, MotionEffects.GetLoop(chip));
            Assert.Equal(LoopMotion.None, MotionEffects.GetLoop(outline));
        }
        finally
        {
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task LoopMotion_ShouldAnimateOnCompositorAndRestoreWhenStopped()
    {
        var motionBefore = UiMotion.IsEnabled;
        UiMotion.Apply(true);
        var chip = new Border
        {
            Width = 80, Height = 24, Background = Brushes.Orange,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        chip.Classes.Add("notice-chip");
        chip.Classes.Add("blinking");
        var host = new Grid { Children = { chip } };
        var window = new Window { Width = 240, Height = 160, Content = host };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var region = CaptureRegion(window, chip);
            var baseline = ReadPixels(window, region, ticks: 1);
            var baselineSpread = CenterSpread(baseline, region);

            host.Classes.Add("motion");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            // 首帧接近循环峰值（基值 1），橙色通道差与关闭动效时接近。
            var opening = ReadPixels(window, region, ticks: 1);
            var openingSpread = CenterSpread(opening, region);
            Assert.True(openingSpread > 200,
                $"循环首帧应接近基值透明度：通道差 {openingSpread}（基准 {baselineSpread}）");
            // 半周期后透明度落到 30%，叠加底色后通道差明显变小。
            await Task.Delay(500);
            var midway = ReadPixels(window, region, ticks: 1);
            var midwaySpread = CenterSpread(midway, region);
            Assert.True(baselineSpread - midwaySpread > 80,
                $"循环动画应在合成器上推进透明度：通道差 {midwaySpread}（基准 {baselineSpread}）");

            // 关闭动效：撤掉循环并复位到基值，之后不再变化。
            host.Classes.Set("motion", false);
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(100);
            var settled = ReadPixels(window, region);
            Assert.True(CountDifferent(settled, baseline) < 200,
                $"停止循环后应复位到基值：{CountDifferent(settled, baseline)}");
            await Task.Delay(250);
            var settledAgain = ReadPixels(window, region, ticks: 1);
            Assert.True(CountDifferent(settled, settledAgain) < 50,
                $"停止循环后不应残留动画：{CountDifferent(settled, settledAgain)}");

            // 隐藏后再显示：循环动画重新挂上。
            host.Classes.Set("motion", true);
            Dispatcher.UIThread.RunJobs();
            chip.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(100);
            chip.IsVisible = true;
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(500);
            var restartedSpread = CenterSpread(ReadPixels(window, region, ticks: 1), region);
            Assert.True(baselineSpread - restartedSpread > 80,
                $"重新显示后应恢复循环：通道差 {restartedSpread}（基准 {baselineSpread}）");
        }
        finally
        {
            UiMotion.Apply(motionBefore);
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task SurfaceEntrance_Toast_ShouldSlideInFromRightAndSettle()
    {
        var motionBefore = UiMotion.IsEnabled;
        UiMotion.Apply(true);
        var toast = new Border
        {
            Width = 200, Height = 80, Background = Brushes.Orange, IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 40, 0)
        };
        MotionEffects.SetSurface(toast, SurfaceMotion.Toast);
        var host = new Grid { Children = { toast } };
        host.Classes.Add("motion");
        var window = new Window { Width = 400, Height = 300, Content = host };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var visual = ElementComposition.GetElementVisual(toast)!;

            // 先关闭动效直显一次，取得落位后的基准画面与基准状态。
            UiMotion.Apply(false);
            toast.IsVisible = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var region = CaptureRegion(window, toast);
            var instant = ReadPixels(window, region, ticks: 1);
            var restOffset = visual.Offset;

            toast.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            UiMotion.Apply(true);
            toast.IsVisible = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var opening = ReadPixels(window, region, ticks: 1);
            await Task.Delay(700);
            Dispatcher.UIThread.RunJobs();
            var settled = ReadPixels(window, region);
            Assert.True(CountDifferent(opening, settled) > 2000,
                $"横幅首帧应仍在右侧偏移处：{CountDifferent(opening, settled)}");
            Assert.True(CountDifferent(settled, instant) < 200,
                $"横幅落位后的画面应与关闭动效时一致：{CountDifferent(settled, instant)}");
            Assert.Equal(restOffset, visual.Offset);
        }
        finally
        {
            UiMotion.Apply(motionBefore);
            window.Content = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task DevTools_AnimationTests_ShouldBeCollapsedByDefaultAndTriggerAllPreviews()
    {
        var motionBefore = UiMotion.IsEnabled;
        await using var scope = await UiScope.CreateAsync(enableMotion: true);
        var notifications = scope.Services.GetRequiredService<NotificationService>();
        var jellyToggles = 0;
        var pageRises = 0;
        var vm = new DevToolsViewModel(
            scope.Services.GetRequiredService<TestDataService>(),
            scope.Services.GetRequiredService<ProfileService>(),
            scope.Services.GetRequiredService<NexusModsTestService>())
        {
            Notifications = notifications,
            ToggleJelly = () => jellyToggles++,
            PlayPageRise = () => pageRises++
        };
        var window = new DevToolsWindow { DataContext = vm, Width = 600, Height = 720 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // 动画测试区默认折叠，预览浮层初始隐藏。
            var expander = window.FindControl<Expander>("AnimationTestsExpander")!;
            var popOverlay = window.FindControl<Grid>("PopPreviewOverlay")!;
            var slideOverlay = window.FindControl<Grid>("SlidePreviewOverlay")!;
            Assert.False(expander.IsExpanded);
            Assert.False(popOverlay.IsVisible);
            Assert.False(slideOverlay.IsVisible);

            expander.IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(window.FindControl<Grid>("MotionRoot")!.Classes.Contains("motion"));
            // 常驻演示：循环动效挂在同一套样式上，展开后随动效开关启用。
            var chip = window.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(border => border.Classes.Contains("notice-chip") && border.Classes.Contains("blinking"));
            var outline = window.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(border => border.Classes.Contains("notice-outline"));
            Assert.NotNull(chip);
            Assert.NotNull(outline);
            Assert.Equal(LoopMotion.Blink, MotionEffects.GetLoop(chip!));
            Assert.Equal(LoopMotion.Breathe, MotionEffects.GetLoop(outline!));

            vm.ShowPopPreviewCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(popOverlay.IsVisible);
            Assert.False(slideOverlay.IsVisible);

            vm.ShowSlidePreviewCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(slideOverlay.IsVisible);
            Assert.False(popOverlay.IsVisible);

            vm.ClosePreviewsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(popOverlay.IsVisible);
            Assert.False(slideOverlay.IsVisible);

            var before = notifications.GetRecentNotifications(50).Count();
            vm.PlayToastPreviewCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(notifications.GetRecentNotifications(50).Count() > before);
            vm.ToggleJellyPreviewCommand.Execute(null);
            vm.PlayPageRisePreviewCommand.Execute(null);
            Assert.Equal(1, jellyToggles);
            Assert.Equal(1, pageRises);
        }
        finally
        {
            UiMotion.Apply(motionBefore);
            window.Content = null;
            window.Close();
        }
    }

    private static ITransform PressTarget(Button button) =>
        button.GetBaseValue<ITransform?>(Visual.RenderTransformProperty).Value;

    /// <summary>亮色像素的外接框尺寸；深色窗口上只有字形是亮的。</summary>
    private static (int Width, int Height) BrightBounds(byte[] pixels, PixelRect rect)
    {
        var minX = int.MaxValue;
        var minY = int.MaxValue;
        var maxX = -1;
        var maxY = -1;
        for (var y = 0; y < rect.Height; y++)
        {
            for (var x = 0; x < rect.Width; x++)
            {
                var offset = (y * rect.Width + x) * 4;
                if ((pixels[offset] + pixels[offset + 1] + pixels[offset + 2]) / 3 <= 128) continue;
                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
            }
        }
        Assert.True(maxX >= 0 && maxY >= 0, "区域里应有可见字形");
        return (maxX - minX + 1, maxY - minY + 1);
    }
}
