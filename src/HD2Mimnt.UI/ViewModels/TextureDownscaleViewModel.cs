using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.ModelPreview;
using HD2Mimnt.Core.Textures;
using HD2Mimnt.UI.Services;
using TextureDownscaleService = HD2Mimnt.Application.Services.TextureDownscaleService;

namespace HD2Mimnt.UI.ViewModels;

/// <summary>
/// 纹理降采样浮层的 ViewModel：扫描模组中的 4K/8K 纹理、按分辨率桶选择目标尺寸、逐张改写。
/// 每张纹理独立提交，单张失败不影响其它纹理；改写由 Infrastructure 层保证备份与回滚。
/// </summary>
public partial class TextureDownscaleViewModel : ObservableObject
{
    private readonly TextureDownscaleService _service;
    private readonly TextureThumbnailService _thumbnails;
    private readonly ImagePreviewService _imagePreview;
    private readonly TextureBackupService _backups;
    private readonly IConfirmationService _confirmation;
    private CancellationTokenSource? _cancellation;
    private CancellationTokenSource? _thumbnailCancellation;
    private Guid _modId;

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private int _selectedTargetSize = TextureDownscaleService.DefaultTargetSize;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private string _progressText = string.Empty;
    [ObservableProperty] private int _progressIndex;
    [ObservableProperty] private int _progressTotal;
    [ObservableProperty] private TextureBackupInfo? _backupInfo;
    public string BackupSummaryText => BackupInfo is { } info
        ? $"{info.SizeText} · {info.BatchCount} 批备份。仅用于改写失败回滚，确认模组正常后可清理。"
        : string.Empty;

    public ObservableCollection<TextureDownscaleRow> Textures { get; } = [];
    // 1×1 用于纯色/截图类纹理；标签与数值分离，界面上不再写死“2K”。
    public IReadOnlyList<TextureTargetSizeOption> TargetSizes { get; } =
    [
        new(1, "1 × 1"),
        new(1024, "1K（1024 × 1024）"),
        new(2048, "2K（2048 × 2048）"),
        new(4096, "4K（4096 × 4096）")
    ];
    public bool CanEdit => !IsBusy;
    public int LargeTextureCount => Textures.Count;
    public long TotalSavedBytes => Textures.Sum(row => row.SavedBytes);
    public string TotalSavedText => TotalSavedBytes <= 0 ? string.Empty : $"已节省 {TotalSavedBytes / (1024.0 * 1024.0):F1} MB";

    public TextureDownscaleViewModel(TextureDownscaleService service, TextureThumbnailService thumbnails,
        ImagePreviewService imagePreview, TextureBackupService backups, IConfirmationService confirmation)
    {
        _service = service;
        _thumbnails = thumbnails;
        _imagePreview = imagePreview;
        _backups = backups;
        _confirmation = confirmation;
    }

    public async Task OpenAsync(Guid modId)
    {
        _modId = modId;
        IsOpen = true;
        StopThumbnails();
        foreach (var oldRow in Textures) oldRow.PropertyChanged -= OnTextureRowChanged;
        Textures.Clear();
        StatusMessage = "正在扫描纹理…";
        IsBusy = true;
        try
        {
            using var cancellation = new CancellationTokenSource();
            _cancellation = cancellation;
            var candidates = await _service.ScanAsync(modId, token: cancellation.Token);
            foreach (var candidate in candidates)
            {
                var row = new TextureDownscaleRow(candidate);
                row.RefreshEstimate(SelectedTargetSize);
                row.PropertyChanged += OnTextureRowChanged;
                Textures.Add(row);
            }
            Title = candidates.Count > 0 ? candidates[0].ModName : "纹理降采样";
            StatusMessage = Textures.Count == 0
                ? "该模组没有分辨率达到 2048 的纹理。"
                : $"找到 {Textures.Count} 张纹理，选择后执行降采样。";
            OnPropertyChanged(nameof(LargeTextureCount));
            if (Textures.Count > 0) _ = LoadThumbnailsAsync(modId);
            _ = RefreshBackupInfoAsync();
        }
        catch (OperationCanceledException) { StatusMessage = "已取消扫描。"; }
        catch (Exception ex) { StatusMessage = $"扫描失败：{ex.Message}"; }
        finally { _cancellation = null; IsBusy = false; RefreshCommands(); }
    }

    public void Close()
    {
        _cancellation?.Cancel();
        StopThumbnails();
        IsOpen = false;
    }

    /// <summary>浮层关闭或重新扫描时取消缩略图加载并释放已解码位图，避免原生内存累积。</summary>
    private void StopThumbnails()
    {
        var cancellation = _thumbnailCancellation;
        _thumbnailCancellation = null;
        cancellation?.Cancel();
        // 不在此处 Dispose：后台 finally 仍会访问该令牌，交由它统一释放。
        foreach (var row in Textures) row.ClearThumbnail();
    }

    /// <summary>
    /// 逐张解码 128×128 缩略图；解码在后台完成，仅在仍打开且未取消时把位图发布到 UI 线程。
    /// Worker 预览不可用时静默跳过，不影响扫描与降采样主流程。
    /// </summary>
    private async Task LoadThumbnailsAsync(Guid modId)
    {
        var cancellation = new CancellationTokenSource();
        _thumbnailCancellation = cancellation;
        try
        {
            foreach (var row in Textures.ToArray())
            {
                cancellation.Token.ThrowIfCancellationRequested();
                TexturePreviewData? preview;
                try
                {
                    preview = await _thumbnails.LoadAsync(modId, row.Texture, cancellation.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    continue; // 预览读取失败只影响缩略图，不打断选择。
                }
                if (preview is null) continue;
                cancellation.Token.ThrowIfCancellationRequested();
                var bitmap = await Task.Run(() => CreateThumbnail(preview), cancellation.Token)
                    .ConfigureAwait(false);
                if (bitmap is null) continue;
                var publish = () =>
                {
                    if (!IsOpen || cancellation.IsCancellationRequested) { bitmap.Dispose(); return; }
                    row.SetThumbnail(bitmap);
                };
                if (global::Avalonia.Application.Current is null || Dispatcher.UIThread.CheckAccess()) publish();
                else Dispatcher.UIThread.Post(publish);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_thumbnailCancellation, cancellation)) _thumbnailCancellation = null;
            cancellation.Dispose();
        }
    }

    private static Avalonia.Media.Imaging.Bitmap? CreateThumbnail(TexturePreviewData preview)
    {
        try
        {
            if (preview.BgraPixels is { } pixels && pixels.Length >= preview.Width * preview.Height * 4)
            {
                var bitmap = new WriteableBitmap(new PixelSize(preview.Width, preview.Height), new Vector(96, 96),
                    PixelFormat.Bgra8888, AlphaFormat.Unpremul);
                try
                {
                    using var buffer = bitmap.Lock();
                    var stride = checked(preview.Width * 4);
                    for (var y = 0; y < preview.Height; y++)
                        Marshal.Copy(pixels, y * stride, buffer.Address + y * buffer.RowBytes, stride);
                    return bitmap;
                }
                catch { bitmap.Dispose(); throw; }
            }
            if (preview.EncodedImageBytes is { } encoded)
            {
                using var stream = new MemoryStream(encoded);
                return Bitmap.DecodeToWidth(stream, 128);
            }
            return null;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or NotSupportedException
                                          or OverflowException or OutOfMemoryException)
        {
            return null;
        }
    }

    [RelayCommand(CanExecute = nameof(CanDownscale))]
    private async Task DownscaleAsync()
    {
        var rows = Textures.Where(row => row.IsSelected && row.CanDownscale).ToArray();
        if (rows.Length == 0) return;
        if (!await _confirmation.ConfirmAsync("纹理降采样",
                $"将 {rows.Length} 张纹理降采样到 {SelectedTargetSize}×{SelectedTargetSize}？\n"
                + "原文件会先备份，改写失败自动回滚。此操作不可在应用内撤销。"))
        {
            StatusMessage = "已取消。";
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        IsBusy = true;
        ProgressValue = 0;
        ProgressText = "正在准备…";
        ProgressIndex = 0;
        ProgressTotal = rows.Length;
        RefreshCommands();
        var succeeded = 0;
        var failed = 0;
        // Progress 在 UI 线程创建，回调会回到 UI 线程；重活全部放到线程池，界面保持响应。
        var progress = new Progress<TextureDownscaleProgress>(UpdateProgress);
        try
        {
            var batch = await Task.Run(() => _service.DownscaleAsync(_modId,
                rows.Select(row => row.Texture).ToArray(), SelectedTargetSize, progress, cancellation.Token),
                cancellation.Token);

            foreach (var result in batch.Succeeded)
            {
                rows.FirstOrDefault(row => row.Texture.TextureId == result.TextureId)?.Apply(result);
                succeeded++;
            }
            foreach (var failure in batch.Failed)
            {
                rows.FirstOrDefault(row => row.Texture.TextureId == failure.TextureId)?.Fail(failure.Error);
                failed++;
            }
            _service.InvalidateGpuUsage();
            StatusMessage = failed == 0
                ? $"完成：{succeeded} 张纹理已降采样到 {SelectedTargetSize}×{SelectedTargetSize}。原文件备份已保留，确认模组正常后可在下方清理。"
                : $"完成：{succeeded} 张成功，{failed} 张失败（见列表中的错误）。原文件备份已保留，确认模组正常后可在下方清理。";
        }
        catch (OperationCanceledException) { StatusMessage = $"已取消：{succeeded} 张已完成。"; }
        catch (Exception ex) { StatusMessage = $"降采样失败：{ex.Message}"; }
        finally
        {
            _cancellation = null;
            IsBusy = false;
            ProgressValue = 100;
            ProgressText = string.Empty;
            OnPropertyChanged(nameof(TotalSavedText));
            RefreshCommands();
            _ = RefreshBackupInfoAsync();
        }
    }

    /// <summary>刷新备份占用信息，供浮层显示“可清理”提示；查询失败不打断主流程。</summary>
    private async Task RefreshBackupInfoAsync()
    {
        try
        {
            BackupInfo = await _backups.GetInfoAsync();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            BackupInfo = null;
        }
    }

    /// <summary>缩略图点击：按需解码原图并交给应用内图片预览覆盖层；失败时状态栏提示。</summary>
    [RelayCommand]
    private async Task ViewOriginalAsync(TextureDownscaleRow? row)
    {
        if (row is null) return;
        try
        {
            await _imagePreview.ShowOriginalAsync(
                () => _thumbnails.LoadOriginalPngAsync(_modId, row.Texture),
                $"{row.SizeText} · {row.IdText}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            StatusMessage = $"原图预览失败：{error.Message}";
        }
    }

    /// <summary>清理纹理降采样备份：先二次确认，再删除，最后刷新占用信息。</summary>
    [RelayCommand]
    private async Task CleanBackupsAsync()
    {
        if (BackupInfo is not { Exists: true } info) return;
        if (!await _confirmation.ConfirmAsync("清理纹理降采样备份",
                $"将删除纹理降采样备份（约 {info.SizeText}，{info.BatchCount} 批）。\n"
                + "这些备份仅用于改写失败时回滚，删除后无法再恢复原文件。\n"
                + "请确认模组在游戏内正常后再清理。此操作不可撤销。"))
        {
            return;
        }
        try
        {
            await _backups.DeleteAsync();
            StatusMessage = "纹理降采样备份已清理。";
            await RefreshBackupInfoAsync();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"清理备份失败：{error.Message}";
        }
    }

    /// <summary>在文件管理器中打开备份目录，便于用户核对后再决定清理。</summary>
    [RelayCommand]
    private void OpenBackupFolder()
    {
        var path = BackupInfo?.DirectoryPath;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            StatusMessage = $"打开备份目录失败：{error.Message}";
        }
    }

    [RelayCommand]
    private void CloseOverlay() => Close();

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void Cancel() => _cancellation?.Cancel();

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var row in Textures) if (row.CanDownscale) row.IsSelected = true;
        RefreshCommands();
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (var row in Textures) row.IsSelected = false;
        RefreshCommands();
    }

    public bool CanDownscale => !IsBusy && Textures.Any(row => row.IsSelected && row.CanDownscale);

    private void UpdateProgress(TextureDownscaleProgress progress)
    {
        ProgressValue = progress.Percent;
        ProgressIndex = progress.Index;
        ProgressTotal = progress.Total;
        ProgressText = progress.TextureId == 0
            ? progress.Stage
            : $"[{progress.Index}/{progress.Total}] {progress.Stage} · {progress.TextureId:x16}";
        StatusMessage = ProgressText;
    }

    /// <summary>勾选状态或单张可压缩状态变化时，必须通知按钮刷新 CanExecute，否则界面会一直保留旧的禁用状态。</summary>
    private void OnTextureRowChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(TextureDownscaleRow.IsSelected) or nameof(TextureDownscaleRow.CanDownscale))
            RefreshCommands();
    }

    private void RefreshCommands()
    {
        DownscaleCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanDownscale));
    }

    partial void OnIsBusyChanged(bool value) => RefreshCommands();

    partial void OnBackupInfoChanged(TextureBackupInfo? value)
        => OnPropertyChanged(nameof(BackupSummaryText));

    partial void OnSelectedTargetSizeChanged(int value)
    {
        foreach (var row in Textures)
        {
            row.RefreshEstimate(value);
            if (!row.CanDownscale) row.IsSelected = false;
        }
        OnPropertyChanged(nameof(TotalSavedText));
        RefreshCommands();
    }
}

/// <summary>目标尺寸下拉项：显示名与尺寸值分离，便于加入 1×1 且不写死“2K”。</summary>
public sealed record TextureTargetSizeOption(int Size, string Label);

public sealed partial class TextureDownscaleRow : ObservableObject
{
    private string _error = string.Empty;
    private TextureDownscaleResult? _result;
    private int _targetSize = 2048;

    public TextureDownscaleRow(TextureDownscaleCandidate candidate)
    {
        Texture = candidate.Texture;
        Supported = candidate.Supported;
        Reason = candidate.Reason;
    }

    public TextureInspectionItem Texture { get; }
    public bool Supported { get; }
    public string Reason { get; }
    public bool CanDownscale => Supported && Math.Max(Texture.Width, Texture.Height) > _targetSize && _result is null;
    public string IdText => Texture.TextureIdText;
    public string SizeText => Texture.SizeText;
    public string FormatText => Texture.FormatText;
    public string PatchText => Texture.PatchFile;
    public string MipText => $"{Texture.MipCount} mip";
    public string ErrorText => _error;
    public bool HasError => _error.Length > 0;
    public bool IsDone => _result is not null;
    public long SavedBytes => _result is null ? 0 : Math.Max(0, _result.PayloadBytesBefore - _result.PayloadBytesAfter);
    public string ResultText => _result is null
        ? (Supported ? string.Empty : Reason)
        : $"{_result.WidthBefore}×{_result.HeightBefore} → {_result.WidthAfter}×{_result.HeightAfter} · "
          + $"{_result.PayloadBytesBefore / (1024.0 * 1024.0):F1} → {_result.PayloadBytesAfter / (1024.0 * 1024.0):F1} MB";

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private Avalonia.Media.Imaging.Bitmap? _thumbnail;

    /// <summary>由浮层统一在 UI 线程调用；替换旧图或清理时释放原生位图。</summary>
    public void SetThumbnail(Avalonia.Media.Imaging.Bitmap bitmap)
    {
        var old = Thumbnail;
        Thumbnail = bitmap;
        old?.Dispose();
    }

    public void ClearThumbnail()
    {
        var old = Thumbnail;
        Thumbnail = null;
        old?.Dispose();
    }

    public void RefreshEstimate(int targetSize)
    {
        _targetSize = targetSize;
        OnPropertyChanged(nameof(ResultText));
        OnPropertyChanged(nameof(CanDownscale));
    }

    public void Apply(TextureDownscaleResult result)
    {
        _result = result;
        _error = string.Empty;
        IsSelected = false;
        OnPropertyChanged(nameof(ResultText));
        OnPropertyChanged(nameof(SavedBytes));
        OnPropertyChanged(nameof(IsDone));
        OnPropertyChanged(nameof(CanDownscale));
        OnPropertyChanged(nameof(HasError));
    }

    public void Fail(string error)
    {
        _error = error;
        IsSelected = false;
        OnPropertyChanged(nameof(ErrorText));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(CanDownscale));
    }
}
