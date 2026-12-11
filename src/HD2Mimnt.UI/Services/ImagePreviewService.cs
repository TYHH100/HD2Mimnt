using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace HD2Mimnt.UI.Services;

/// <summary>
/// 应用内图片预览覆盖层的共享状态（DI 单例）。各页面图片点击后调用 Show，
/// 主窗口顶层的 ImagePreviewOverlay 即显示原图；点击背景/关闭按钮/Esc 关闭。
/// 必须在 UI 线程调用。
/// </summary>
public partial class ImagePreviewService : ObservableObject
{
    private Bitmap? _ownedImage;
    private int _loadVersion;
    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private Bitmap? _image;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private bool _isLoading;

    /// <summary>直接显示已解码位图（如卡片缩略图放大）。</summary>
    public void Show(Bitmap? image, string? title, bool ownsImage = false)
    {
        if (image == null) return;

        _loadVersion++;
        IsLoading = false;
        _ownedImage?.Dispose();
        _ownedImage = ownsImage ? image : null;
        Image = image;
        Title = title ?? string.Empty;
        IsOpen = true;
    }

    /// <summary>
    /// 点击后才读取和完整解码原图。加载一开始就显示覆盖层与进度提示，用户在解码期间
    /// 能看到明确反馈；关闭或再次点击其它图片会使旧加载结果失效，只会显示最后一次请求。
    /// </summary>
    public async Task ShowOriginalAsync(Func<Task<byte[]?>> readImage, string? title)
    {
        // 递增版本使进行中的旧加载失效；立即显示覆盖层，避免用户以为没点上而反复点击。
        _loadVersion++;
        var version = _loadVersion;
        _ownedImage?.Dispose();
        _ownedImage = null;
        Image = null;
        Title = title ?? string.Empty;
        IsLoading = true;
        IsOpen = true;

        Bitmap? original = null;
        try
        {
            var bytes = await readImage();
            if (bytes is null)
            {
                if (version == _loadVersion)
                {
                    IsLoading = false;
                    Title = "原图不可用";
                }
                return;
            }
            if (version != _loadVersion) return;
            original = await Task.Run(() =>
            {
                using var stream = new MemoryStream(bytes);
                return new Bitmap(stream);
            });
            if (version != _loadVersion)
            {
                original.Dispose();
                original = null;
                return;
            }
            _ownedImage = original;
            Image = original;
            original = null;
            IsLoading = false;
        }
        catch (Exception error)
        {
            if (version == _loadVersion)
            {
                IsLoading = false;
                Title = $"原图加载失败：{error.Message}";
            }
            System.Diagnostics.Debug.WriteLine(error);
        }
        finally { original?.Dispose(); }
    }

    [RelayCommand]
    public void Close()
    {
        _loadVersion++;
        IsLoading = false;
        IsOpen = false;
        Image = null;
        Title = string.Empty;
        _ownedImage?.Dispose();
        _ownedImage = null;
    }
}
