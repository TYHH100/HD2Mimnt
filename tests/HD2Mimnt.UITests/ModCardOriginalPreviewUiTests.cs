using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.UI;
using HD2Mimnt.UI.Controls;
using HD2Mimnt.UI.Services;
using HD2Mimnt.UI.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace HD2Mimnt.UITests;

public sealed partial class FluentAvaloniaUiTests
{
    [AvaloniaFact]
    public async Task ModCardPreview_LibraryAndProfile_ShouldDecodeOriginalInsteadOfThumbnail()
    {
        await using var scope = await UiScope.CreateAsync();
        var source = Path.Combine(scope.Root, "original-preview-source");
        Directory.CreateDirectory(source);
        using (var image = new System.Drawing.Bitmap(1024, 768))
        {
            using var graphics = System.Drawing.Graphics.FromImage(image);
            graphics.Clear(System.Drawing.Color.Red);
            image.Save(Path.Combine(source, "cover.png"), System.Drawing.Imaging.ImageFormat.Png);
        }
        await File.WriteAllTextAsync(Path.Combine(source, "body.patch"), "content");
        var mods = scope.Services.GetRequiredService<ModService>();
        var id = await mods.ImportModAsync(source);
        var mod = (await scope.Services.GetRequiredService<IModRepository>().GetByIdAsync(id))!;
        using (var thumbnail = new System.Drawing.Bitmap(mod.ThumbnailPath))
            Assert.Equal(256, thumbnail.Width);

        var preview = scope.Services.GetRequiredService<ImagePreviewService>();
        try
        {
            await scope.Services.GetRequiredService<LibraryViewModel>().ShowModImagePreviewAsync(id, "Library");
            Assert.True(preview.IsOpen);
            Assert.Equal(new PixelSize(1024, 768), preview.Image!.PixelSize);
            preview.Close();
            Assert.Null(preview.Image);
            await scope.Services.GetRequiredService<ProfileViewModel>().ShowModImagePreviewAsync(id, "Profile");
            Assert.True(preview.IsOpen);
            Assert.Equal(new PixelSize(1024, 768), preview.Image!.PixelSize);

            var read = new TaskCompletionSource<byte[]?>();
            var pending = preview.ShowOriginalAsync(() => read.Task, "Closed");
            preview.Close();
            read.SetResult(await File.ReadAllBytesAsync(Path.Combine(source, "cover.png")));
            await pending;
            Assert.False(preview.IsOpen);
            Assert.Null(preview.Image);
        }
        finally { preview.Close(); }
    }

    [AvaloniaFact]
    public async Task ShowOriginalAsync_LoadingFeedbackAndStaleResults_ShouldKeepOnlyLatestRequest()
    {
        await using var scope = await UiScope.CreateAsync();
        var preview = scope.Services.GetRequiredService<ImagePreviewService>();
        try
        {
            var firstRead = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondRead = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);

            var first = preview.ShowOriginalAsync(() => firstRead.Task, "first");
            Assert.True(preview.IsOpen);
            Assert.True(preview.IsLoading);
            Assert.Null(preview.Image);
            Assert.Equal("first", preview.Title);

            var second = preview.ShowOriginalAsync(() => secondRead.Task, "second");
            firstRead.SetResult(CreatePngBytes(32, 16));
            await first;

            // 旧请求先完成也不能覆盖最后点击的图片，加载提示应保持到最后一次请求结束。
            Assert.True(preview.IsOpen);
            Assert.True(preview.IsLoading);
            Assert.Null(preview.Image);
            Assert.Equal("second", preview.Title);

            secondRead.SetResult(CreatePngBytes(64, 32));
            await second;

            Assert.True(preview.IsOpen);
            Assert.False(preview.IsLoading);
            Assert.Equal(new PixelSize(64, 32), preview.Image!.PixelSize);
            Assert.Equal("second", preview.Title);
        }
        finally { preview.Close(); }
    }

    [AvaloniaFact]
    public async Task ShowOriginalAsync_WithoutBytes_ShouldClearLoadingState()
    {
        await using var scope = await UiScope.CreateAsync();
        var preview = scope.Services.GetRequiredService<ImagePreviewService>();
        try
        {
            await preview.ShowOriginalAsync(() => Task.FromResult<byte[]?>(null), "empty");

            Assert.True(preview.IsOpen);
            Assert.False(preview.IsLoading);
            Assert.Null(preview.Image);
            Assert.Equal("原图不可用", preview.Title);
        }
        finally { preview.Close(); }
    }

    [AvaloniaFact]
    public async Task OverlayCloseButtons_ShouldStayBelowTitleBarAndReceiveClicks()
    {
        await using var scope = await UiScope.CreateAsync();
        var main = scope.Services.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow { DataContext = main, Width = 1280, Height = 800 };
        try
        {
            window.Show();

            foreach (var (width, height) in new[] { (1280, 800), (960, 600) })
            {
                window.Width = width;
                window.Height = height;

                var imagePreview = main.ImagePreview;
                await imagePreview.ShowOriginalAsync(() => Task.FromResult<byte[]?>(CreatePngBytes(64, 32)), "Layout check");
                Assert.True(imagePreview.IsOpen);
                RenderOverlayWindow(window);
                var imageOverlay = window.GetVisualDescendants().OfType<ImagePreviewOverlay>().Single();
                var imageClose = imageOverlay.FindControl<Button>("CloseImagePreviewButton")!;
                AssertCloseButtonClearsTitleBar(window, imageClose, "ImagePreviewOverlay");
                ClickOverlayButton(window, imageClose);
                Assert.False(imagePreview.IsOpen, "点击原图预览关闭按钮应关闭预览而不是被窗口关闭按钮拦截。");

                var stagedOverlays = new (Control Overlay, string ButtonName)[]
                {
                    (window.FindControl<ModelPreviewOverlay>("ModelPreviewOverlay")!, "CloseModelPreviewButton"),
                    (window.FindControl<AudioPreviewOverlay>("AudioPreviewOverlay")!, "CloseAudioPreviewButton"),
                    (window.FindControl<TextureDownscaleOverlay>("TextureDownscaleOverlay")!, "CloseTextureDownscaleButton"),
                    (window.FindControl<ModCompatibilityOverlay>("CompatibilityOverlay")!, "CloseCompatibilityButton")
                };
                foreach (var (overlay, buttonName) in stagedOverlays)
                {
                    overlay.IsVisible = true;
                    RenderOverlayWindow(window);
                    var closeButton = overlay.FindControl<Button>(buttonName)!;
                    AssertCloseButtonClearsTitleBar(window, closeButton, overlay.GetType().Name);
                    AssertSameHitTarget(window, closeButton);
                    overlay.IsVisible = false;
                }

                main.OpenTaskCenterCommand.Execute(null);
                RenderOverlayWindow(window);
                var taskClose = window.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.IsEffectivelyVisible && ReferenceEquals(button.Command, main.CloseTaskCenterCommand));
                AssertCloseButtonClearsTitleBar(window, taskClose, "TaskCenterOverlay");
                AssertSameHitTarget(window, taskClose);
                main.CloseTaskCenterCommand.Execute(null);
            }
        }
        finally
        {
            main.ImagePreview.Close();
            main.CloseTaskCenterCommand.Execute(null);
            window.Close();
        }
    }

    private static void AssertCloseButtonClearsTitleBar(Window window, Button button, string label)
    {
        Assert.True(button.IsEffectivelyVisible, $"{label} 关闭按钮不可见。");
        var topLeft = button.TranslatePoint(new Point(0, 0), window)!.Value;
        var bottomRight = button.TranslatePoint(new Point(button.Bounds.Width, button.Bounds.Height), window)!.Value;
        // 主窗口标题栏高 40，右上角窗口按钮占满 y=0..40 及右侧约 180px 宽；关闭按钮整体须在 y>=44 以下。
        Assert.True(topLeft.Y >= 44,
            $"{label} 关闭按钮顶边 y={topLeft.Y:0.#} 过近或重叠窗口标题栏按钮（底部 {bottomRight.Y:0.#}）。");
        Assert.True(topLeft.X >= 0 && bottomRight.X <= window.Bounds.Width && bottomRight.Y <= window.Bounds.Height,
            $"{label} 关闭按钮超出窗口边界：({topLeft.X:0.#},{topLeft.Y:0.#})-({bottomRight.X:0.#},{bottomRight.Y:0.#})/{window.Bounds.Width}x{window.Bounds.Height}。");
    }

    private static void AssertSameHitTarget(Window window, Button button)
    {
        RenderOverlayWindow(window);
        var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        var hitButton = (window.InputHitTest(center) as Control)?.FindAncestorOfType<Button>(includeSelf: true);
        Assert.Same(button, hitButton);
    }

    private static void ClickOverlayButton(Window window, Button button)
    {
        RenderOverlayWindow(window);
        var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseMove(center);
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        RenderOverlayWindow(window);
    }

    private static void RenderOverlayWindow(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        using var frame = window.CaptureRenderedFrame();
    }

    private static byte[] CreatePngBytes(int width, int height)
    {
        using var bitmap = new System.Drawing.Bitmap(width, height);
        using var graphics = System.Drawing.Graphics.FromImage(bitmap);
        graphics.Clear(System.Drawing.Color.CornflowerBlue);
        using var stream = new MemoryStream();
        bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
        return stream.ToArray();
    }
}
