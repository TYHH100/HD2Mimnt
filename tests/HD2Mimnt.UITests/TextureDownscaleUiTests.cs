using System.Buffers.Binary;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.ModelPreview;
using HD2Mimnt.Infrastructure.ModelConversion;
using HD2Mimnt.UI;
using HD2Mimnt.UI.Controls;
using HD2Mimnt.UI.Services;
using HD2Mimnt.UI.ViewModels;
using HD2Mimnt.UI.Views;
using Microsoft.Extensions.DependencyInjection;

namespace HD2Mimnt.UITests;

public sealed partial class FluentAvaloniaUiTests
{
    [AvaloniaFact]
    public async Task TextureDownscale_LibraryMenuScanAndDownscale()
    {
        await using var scope = await UiScope.CreateAsync(confirmation: new RecordingConfirmation());
        var root = Directory.CreateDirectory(Path.Combine(scope.Root, "texture-mod"));
        var (patchPath, textureId) = WriteLargeRgba8Patch(root, 4096);
        var mod = new Mod { Id = Guid.NewGuid(), Name = "HD2Mimnt Test 纹理降采样", Path = root.FullName };
        var repository = scope.Services.GetRequiredService<IModRepository>();
        await repository.AddAsync(mod);
        // 纹理降采样是实验功能，默认关闭；本次验证的是开启后的完整链路。
        await scope.Services.GetRequiredService<SettingsService>()
            .SetSettingAsync(SettingKeys.TextureDownscaleEnabled, true);

        var main = scope.Services.GetRequiredService<MainWindowViewModel>();
        var library = main.LibraryViewModel;
        await library.InitializeAsync();
        main.SelectedTabIndex = 1;
        var modRow = library.FilteredMods.Single(item => item.Id == mod.Id);
        var vm = Assert.IsType<TextureDownscaleViewModel>(main.TextureDownscale);
        Assert.Same(vm, library.TextureDownscale);

        var window = new MainWindow { DataContext = main, Width = 1100, Height = 780 };
        try
        {
            window.Show();
            RenderModelPreviewWindow(window);
            var libraryView = window.GetVisualDescendants().OfType<LibraryView>().Single();
            ClickModelPreviewMenu(window, libraryView, modRow, library.DownscaleTexturesCommand);
            await library.DownscaleTexturesCommand.ExecutionTask!;
            RenderModelPreviewWindow(window);

            var overlay = window.FindControl<TextureDownscaleOverlay>("TextureDownscaleOverlay")!;
            Assert.True(overlay.IsEffectivelyVisible);
            Assert.True(vm.IsOpen);
            var row = Assert.Single(vm.Textures);
            Assert.Equal(4096, row.Texture.Width);
            Assert.True(row.CanDownscale);

            // 目标尺寸提供易读标签，并包含 1×1 档位；每行带缩略图预览位。
            Assert.Equal(new[] { "1 × 1", "1K（1024 × 1024）", "2K（2048 × 2048）", "4K（4096 × 4096）" },
                vm.TargetSizes.Select(option => option.Label));
            Assert.Contains(vm.TargetSizes, option => option.Size == 1);
            Assert.Contains(overlay.GetVisualDescendants().OfType<Image>(),
                image => ReferenceEquals(image.DataContext, row));
            // 缩略图走本地补丁检查器，不启动模型预览 Worker；应能在合理时间内解码出位图。
            for (var attempt = 0; attempt < 200 && row.Thumbnail is null; attempt++)
            {
                await Task.Delay(10);
                RenderModelPreviewWindow(window);
            }
            Assert.NotNull(row.Thumbnail);

            // 点击缩略图应按需解码原图并打开图片预览覆盖层（ZIndex 已高于降采样浮层）。
            var imagePreview = scope.Services.GetRequiredService<ImagePreviewService>();
            var thumbButton = overlay.GetVisualDescendants().OfType<Button>()
                .First(item => ReferenceEquals(item.DataContext, row)
                               && item.GetVisualDescendants().OfType<Image>().Any());
            thumbButton.Command!.Execute(thumbButton.CommandParameter);
            for (var attempt = 0; attempt < 400 && !imagePreview.IsOpen; attempt++) await Task.Delay(10);
            Assert.True(imagePreview.IsOpen, "点击缩略图后应打开原图预览覆盖层。");
            Assert.NotNull(imagePreview.Image);
            imagePreview.Close();

            var button = overlay.GetVisualDescendants().OfType<Button>()
                .First(item => item.Content is string text && text == "执行降采样");
            Assert.False(button.IsEnabled);
            row.IsSelected = true;
            RenderModelPreviewWindow(window);
            Assert.True(button.IsEnabled, "勾选纹理后“执行降采样”按钮应立即变为可点击。");
            row.IsSelected = false;
            RenderModelPreviewWindow(window);
            Assert.False(button.IsEnabled, "取消勾选后按钮应重新禁用。");
            row.IsSelected = true;
            RenderModelPreviewWindow(window);
            Assert.True(button.IsEnabled);

            vm.SelectedTargetSize = 2048;
            Assert.True(vm.DownscaleCommand.CanExecute(null));
            button.Command!.Execute(button.CommandParameter);
            await vm.DownscaleCommand.ExecutionTask!;
            RenderModelPreviewWindow(window);

            Assert.Equal(100d, vm.ProgressValue);
            Assert.Equal(1, vm.ProgressTotal);

            Assert.True(row.IsDone);
            Assert.Contains("2048", row.ResultText);
            Assert.True(File.Exists(patchPath + ".gpu_resources"));
            var toc = File.ReadAllBytes(patchPath);
            var archiveRow = Assert.Single(IasArchive.ReadRows(toc)).Value;
            var dds = toc.AsSpan((int)archiveRow.TocOffset + 0xC0, 148);
            Assert.Equal(2048, BinaryPrimitives.ReadInt32LittleEndian(dds[16..]));
            var updated = await repository.GetByIdAsync(mod.Id);
            Assert.NotNull(updated);
            Assert.Equal(string.Empty, updated!.Hash);
            Assert.Equal(string.Empty, updated.ContentFingerprint);
            Assert.True(Directory.EnumerateFiles(Path.Combine(scope.Root, "TextureDownscaleBackups"), "*", SearchOption.AllDirectories).Any());

            vm.CloseOverlayCommand.Execute(null);
            RenderModelPreviewWindow(window);
            Assert.False(vm.IsOpen);
            Assert.False(overlay.IsEffectivelyVisible);
        }
        finally
        {
            window.DataContext = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task TextureDownscale_ExperimentalEntryHiddenUntilEnabled()
    {
        await using var scope = await UiScope.CreateAsync(confirmation: new RecordingConfirmation());
        var root = Directory.CreateDirectory(Path.Combine(scope.Root, "texture-mod-off"));
        WriteLargeRgba8Patch(root, 256);
        var mod = new Mod { Id = Guid.NewGuid(), Name = "HD2Mimnt Test 实验开关", Path = root.FullName };
        await scope.Services.GetRequiredService<IModRepository>().AddAsync(mod);

        var main = scope.Services.GetRequiredService<MainWindowViewModel>();
        var library = main.LibraryViewModel;
        await library.InitializeAsync();
        main.SelectedTabIndex = 1;
        var modRow = library.FilteredMods.Single(item => item.Id == mod.Id);
        var overlay = main.TextureDownscale!;

        var window = new MainWindow { DataContext = main, Width = 1100, Height = 780 };
        try
        {
            window.Show();
            RenderModelPreviewWindow(window);
            var libraryView = window.GetVisualDescendants().OfType<LibraryView>().Single();

            // 默认关闭：右键菜单不出现入口，命令也不应打开浮层。
            Assert.False(library.IsTextureDownscaleEnabled);
            var menu = OpenModMenu(window, libraryView, modRow);
            Assert.DoesNotContain(menu.Items.OfType<FAMenuFlyoutItem>(),
                item => ReferenceEquals(item.Command, library.DownscaleTexturesCommand));
            menu.Hide();
            RenderModelPreviewWindow(window);
            library.DownscaleTexturesCommand.Execute(modRow);
            await library.DownscaleTexturesCommand.ExecutionTask!;
            Assert.False(overlay.IsOpen);

            // 开启后入口出现。
            await scope.Services.GetRequiredService<SettingsService>()
                .SetSettingAsync(SettingKeys.TextureDownscaleEnabled, true);
            Assert.True(library.IsTextureDownscaleEnabled);
            var enabledMenu = OpenModMenu(window, libraryView, modRow);
            Assert.Contains(enabledMenu.Items.OfType<FAMenuFlyoutItem>(),
                item => ReferenceEquals(item.Command, library.DownscaleTexturesCommand));
            enabledMenu.Hide();
            RenderModelPreviewWindow(window);
        }
        finally
        {
            window.DataContext = null;
            window.Close();
        }
    }

    private static FAMenuFlyout OpenModMenu(Window window, LibraryView view, ModItemViewModel mod)
    {
        RenderModelPreviewWindow(window);
        var card = view.GetVisualDescendants().OfType<Border>()
            .Single(border => border.Classes.Contains("mod-card") && ReferenceEquals(border.DataContext, mod));
        var title = card.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == mod.Name);
        title.BringIntoView();
        RenderModelPreviewWindow(window);
        var point = title.TranslatePoint(new Point(12, title.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Right);
        window.MouseUp(point, MouseButton.Right);
        RenderModelPreviewWindow(window);
        var menu = Assert.IsType<FAMenuFlyout>(card.ContextFlyout);
        Assert.True(menu.IsOpen);
        return menu;
    }

    private static (string PatchPath, ulong TextureId) WriteLargeRgba8Patch(DirectoryInfo root, int size)
    {
        const ulong textureId = 0x1234;
        const int tocSize = 12 + 15 * 12 + 148; // 340B：12B 固定 + 180B 保留区 + 148B DDS（位于 0xC0）
        var toc = new byte[tocSize];
        var dds = toc.AsSpan(0xC0, 148);
        "DDS "u8.CopyTo(dds);
        BinaryPrimitives.WriteInt32LittleEndian(dds[4..], 124);
        BinaryPrimitives.WriteInt32LittleEndian(dds[12..], size);
        BinaryPrimitives.WriteInt32LittleEndian(dds[16..], size);
        BinaryPrimitives.WriteInt32LittleEndian(dds[28..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(dds[20..], size * 4);
        BinaryPrimitives.WriteInt32LittleEndian(dds[76..], 32);
        BinaryPrimitives.WriteUInt32LittleEndian(dds[84..], 0x30315844);
        BinaryPrimitives.WriteInt32LittleEndian(dds[128..], 28);
        BinaryPrimitives.WriteInt32LittleEndian(dds[132..], 3);
        BinaryPrimitives.WriteInt32LittleEndian(dds[140..], 1);

        var payload = new byte[size * size * 4];
        for (var index = 0; index < size * size; index++)
        {
            payload[index * 4] = (byte)(index % 251);
            payload[index * 4 + 1] = (byte)(index % 193);
            payload[index * 4 + 2] = (byte)(index % 157);
            payload[index * 4 + 3] = 255;
        }
        var buffers = IasArchive.Write(new Dictionary<(ulong, ulong), IasResource>
        {
            [(PatchResourceTypeIds.Texture, textureId)] = new IasResource(toc, payload, [])
        });
        var patchPath = Path.Combine(root.FullName, "body.patch_0");
        File.WriteAllBytes(patchPath, buffers.Toc);
        File.WriteAllBytes(patchPath + ".gpu_resources", buffers.Gpu);
        return (patchPath, textureId);
    }
}
