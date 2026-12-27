using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using HD2Mimnt.UI.Services;

namespace HD2Mimnt.UI.Controls;

public partial class ImagePreviewOverlay : UserControl
{
    private ImagePreviewService? _service;

    public ImagePreviewOverlay()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_service != null)
            {
                _service.PropertyChanged -= OnServicePropertyChanged;
            }

            _service = DataContext as ImagePreviewService;
            if (_service != null)
            {
                _service.PropertyChanged += OnServicePropertyChanged;
            }

            UpdateImageBounds();
        };
    }

    private void OnServicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ImagePreviewService.Image)) return;

        UpdateImageBounds();
        // 原图到位后再弹入浮现。要当场调用：PlayPop 会先把图片按在透明，等布局按新尺寸排好再放大落位；
        // 投递到后面再调用的话，新图会先原样显示一帧再重新弹出。
        if (_service?.Image != null) MotionEffects.PlayPop(PreviewImage);
    }

    /// <summary>
    /// 把图片尺寸上限限制为原始像素：大图等比缩小适配窗口，小图（如选项缩略图）不放大失真。
    /// </summary>
    private void UpdateImageBounds()
    {
        var bitmap = _service?.Image;
        var size = bitmap?.Size;
        PreviewImage.MaxWidth = size?.Width ?? double.PositiveInfinity;
        PreviewImage.MaxHeight = size?.Height ?? double.PositiveInfinity;
    }

    /// <summary>点击背景空白处关闭；点击图片本身不关闭（可继续查看）。</summary>
    private void Root_Tapped(object? sender, TappedEventArgs e)
    {
        if (ReferenceEquals(e.Source, PreviewImage)) return;
        _service?.Close();
    }

    /// <summary>点击加载提示本身不应关闭预览；仍可通过右上角按钮或 Esc 取消。</summary>
    private void LoadingPanel_Tapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
    }
}
