using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using HD2Mimnt.UI;
using HD2Mimnt.UI.Services;

[assembly: AvaloniaTestApplication(typeof(HD2Mimnt.UITests.TestAppBuilder))]
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

namespace HD2Mimnt.UITests;

// 整个测试程序集共用由 Headless 测试宿主拥有的 UI 线程和应用实例。
public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            // 测试程序集默认关闭界面动效：浮层入场会移动合成器视觉，命中测试随之偏移，
            // 按排版坐标点击刚打开的浮层会落空。需要动效的用例自行 UiMotion.Apply(true) 并在结束时恢复。
            .AfterSetup(_ => UiMotion.Apply(false));
}
