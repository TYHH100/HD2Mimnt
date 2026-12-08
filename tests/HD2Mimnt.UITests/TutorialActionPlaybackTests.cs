using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using HD2Mimnt.Core.Tutorials;
using HD2Mimnt.UI.Controls;

namespace HD2Mimnt.UITests;

/// <summary>
/// 动作演示时间轴：预览时指针应该沿着动作脚本移动，点击出波纹、拖动出轨迹。
/// 这里手动推进时间，不依赖定时器，避免慢机器上按真实时间断言。
/// </summary>
public sealed class TutorialActionPlaybackTests
{
    private static readonly Rect Viewport = new(0, 0, 1000, 800);
    private static readonly Rect Source = new(100, 100, 100, 40);      // 中心 (150, 120)
    private static readonly Rect Destination = new(600, 300, 100, 40); // 中心 (650, 320)

    private static TutorialActionPlayback Create(bool loop = false, params TutorialAction[] actions)
    {
        var playback = new TutorialActionPlayback();
        playback.Load(actions, _ => Source, _ => Destination, Viewport, loop);
        return playback;
    }

    private static void Advance(TutorialActionPlayback playback, double milliseconds)
        => playback.Advance(TimeSpan.FromMilliseconds(milliseconds));

    [Fact]
    public void Move_AnimatesCursorToTargetCenter()
    {
        var playback = Create(actions: [new TutorialAction { Kind = TutorialActionKind.Move, DurationMs = 600 }]);

        // 起点在窗口下方中央：指针要先出现，再飞到目标。
        Assert.True(playback.CursorVisible);
        Assert.Equal(Viewport.Width / 2, playback.Cursor.X, 1);
        Assert.True(playback.Cursor.Y > Viewport.Height * 0.8);

        Advance(playback, 300);
        var midway = playback.Cursor;
        Assert.True(midway.X is > 200 and < 480, $"半程应在起终点之间，实际 {midway.X}");
        Assert.True(midway.Y > 120 && midway.Y < 688);

        Advance(playback, 320);
        Assert.Equal(150, playback.Cursor.X, 1);
        Assert.Equal(120, playback.Cursor.Y, 1);
    }

    [Fact]
    public void Click_ShowsRippleAndPressThenClears()
    {
        var playback = Create(actions: [new TutorialAction { Kind = TutorialActionKind.Click, DurationMs = 640 }]);

        Advance(playback, 100);
        Assert.Null(playback.Click);

        Advance(playback, 200);
        Assert.NotNull(playback.Click);
        Assert.Equal(150, playback.Click!.Value.At.X, 1);
        Assert.InRange(playback.Click!.Value.Progress, 0, 1);

        Advance(playback, 300);
        Assert.Null(playback.Click);
        Assert.False(playback.IsPressed);
        Assert.Equal(150, playback.Cursor.X, 1);
    }

    [Fact]
    public void DoubleClick_ProducesTwoPulses()
    {
        var playback = Create(actions: [new TutorialAction { Kind = TutorialActionKind.DoubleClick, DurationMs = 900 }]);

        var pulses = new List<double>();
        for (var step = 0; step < 45; step++)
        {
            Advance(playback, 20);
            if (playback.Click is { } click) pulses.Add(click.Progress);
        }

        Assert.NotEmpty(pulses);
        // 两段波纹之间进度会回落，出现两个上升序列。
        var rises = pulses.Zip(pulses.Skip(1)).Count(pair => pair.Second < pair.First);
        Assert.True(rises >= 1, "双击应产生两次波纹（进度回落一次）");
    }

    [Fact]
    public void Drag_TrailsFromSourceTotDestination()
    {
        var playback = Create(actions: [new TutorialAction { Kind = TutorialActionKind.Drag, DurationMs = 1400 }]);

        Advance(playback, 300); // 0.21：刚按下
        Assert.True(playback.IsPressed);
        Assert.NotNull(playback.Drag);
        Assert.Equal(150, playback.Drag!.Value.From.X, 1);

        Advance(playback, 400); // 0.5：拖动中段
        Assert.NotNull(playback.Drag);
        var drag = playback.Drag!.Value;
        Assert.True(drag.To.X > 150 && drag.To.X < 650, $"半程应在起点与终点之间，实际 {drag.To.X}");
        Assert.InRange(drag.Progress, 0.1, 0.9);

        Advance(playback, 800);
        Assert.Equal(650, playback.Cursor.X, 1);
        Assert.Equal(320, playback.Cursor.Y, 1);
        Assert.False(playback.IsPressed);
    }

    [Fact]
    public void Scroll_ShowsWheelHintOverTarget()
    {
        var playback = Create(actions: [new TutorialAction { Kind = TutorialActionKind.Scroll, DurationMs = 1000 }]);

        Advance(playback, 600);
        Assert.NotNull(playback.Scroll);
        Assert.Equal(150, playback.Scroll!.Value.At.X, 1);
        Assert.InRange(playback.Scroll!.Value.Progress, 0, 1);
    }

    [Fact]
    public void Wait_KeepsCursorAtPreviousPosition()
    {
        var playback = Create(actions:
        [
            new TutorialAction { Kind = TutorialActionKind.Move, DurationMs = 400 },
            new TutorialAction { Kind = TutorialActionKind.Wait, DurationMs = 500 }
        ]);

        Advance(playback, 450);
        var afterMove = playback.Cursor;
        Advance(playback, 300);
        Assert.Equal(afterMove.X, playback.Cursor.X, 1);
        Assert.Equal(afterMove.Y, playback.Cursor.Y, 1);
    }

    [Fact]
    public void Loop_RestartsTimeline()
    {
        var playback = Create(loop: true,
            actions: [new TutorialAction { Kind = TutorialActionKind.Click, DurationMs = 600 }]);

        Assert.Equal(600, playback.TotalMs, 1);
        Advance(playback, 650);
        Assert.False(playback.IsFinished, "循环模式下不应结束");
        Assert.True(playback.CursorVisible);

        // 第二圈刚开始：指针又回到窗口下方起点附近，而不是停在目标上。
        Assert.True(playback.Cursor.Y > 200);
    }

    [Fact]
    public void NonLooping_FinishesAfterTotalAndStopsEffects()
    {
        var playback = Create(actions: [new TutorialAction { Kind = TutorialActionKind.Click, DurationMs = 600 }]);

        Advance(playback, 700);
        Assert.True(playback.IsFinished);
        Assert.Null(playback.Click);
        Assert.False(playback.IsPressed);
    }

    [Fact]
    public void UnresolvableAction_IsSkippedWithoutOccupyingTime()
    {
        var playback = new TutorialActionPlayback();
        playback.Load(
            [
                new TutorialAction { Kind = TutorialActionKind.Move, DurationMs = 800 },
                new TutorialAction { Kind = TutorialActionKind.Click, DurationMs = 600 }
            ],
            // 第一个动作定位不到：控件被虚拟化滚出视野。
            action => action.Kind == TutorialActionKind.Move ? null : Source,
            _ => Destination,
            Viewport,
            loop: false);

        Assert.True(playback.HasActions);
        Assert.Equal(600, playback.TotalMs, 1);
    }

    [Fact]
    public void EmptyScript_StaysHidden()
    {
        var playback = Create();

        Assert.False(playback.HasActions);
        Assert.False(playback.CursorVisible);
    }

    /// <summary>
    /// 覆盖层接线：步骤带动作脚本时，动画层与指针应该出现，且指针落在窗口内。
    /// 具体轨迹由上面的时间轴用例覆盖，这里只确认“脚本真的接上了 UI”。
    /// </summary>
    [AvaloniaFact]
    public void GuideOverlay_ClickAction_ShowsAnimatedPointer()
    {
        var target = new Border { Name = "TourTarget", Width = 120, Height = 40 };
        var surface = new Canvas { Width = 600, Height = 400 };
        Canvas.SetLeft(target, 200);
        Canvas.SetTop(target, 120);
        surface.Children.Add(target);
        var overlay = new TutorialGuideOverlay { Source = surface };
        var root = new Grid { Children = { surface, overlay } };
        var window = new Window { Width = 600, Height = 400, Content = root };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            overlay.Show(new TutorialDefinition
            {
                Title = "动作演示",
                Steps =
                [
                    new TutorialStepDefinition
                    {
                        Title = "点一下导入",
                        Body = "看指针怎么点。",
                        Target = new TutorialTarget { AnchorKey = "name:TourTarget" },
                        Actions = [new TutorialAction { Kind = TutorialActionKind.Click, DurationMs = 2000 }]
                    }
                ]
            }, 0);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var layer = overlay.FindControl<Canvas>("ActionLayer");
            var pointer = overlay.FindControl<Avalonia.Controls.Shapes.Path>("Pointer");
            Assert.NotNull(layer);
            Assert.NotNull(pointer);
            Assert.True(layer!.IsVisible, "有动作脚本时应显示动画层");
            Assert.True(pointer!.IsVisible, "动画开始时指针应可见");
            Assert.InRange(Canvas.GetLeft(pointer), -10, 600);
            Assert.InRange(Canvas.GetTop(pointer), -10, 400);

            // 卡片上要有重播入口：讲完一遍还能再看，不必翻页回来。
            var replay = overlay.FindControl<Button>("ReplayButton");
            Assert.NotNull(replay);
            Assert.True(replay!.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }
}
