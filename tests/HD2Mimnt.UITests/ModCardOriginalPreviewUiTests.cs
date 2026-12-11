using Avalonia;
using Avalonia.Headless.XUnit;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Interfaces;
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
