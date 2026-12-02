using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.ModelPreview;
using HD2Mimnt.Infrastructure.Textures;
using HD2Mimnt.UI.Services;
using TextureDownscaleService = HD2Mimnt.Application.Services.TextureDownscaleService;
using TextureDownscaleResult = HD2Mimnt.Infrastructure.Textures.TextureDownscaleResult;

namespace HD2Mimnt.UI.ViewModels;

/// <summary>
/// 纹理降采样浮层的 ViewModel：扫描模组中的 4K/8K 纹理、按分辨率桶选择目标尺寸、逐张改写。
/// 每张纹理独立提交，单张失败不影响其它纹理；改写由 Infrastructure 层保证备份与回滚。
/// </summary>
public partial class TextureDownscaleViewModel : ObservableObject
{
    private readonly TextureDownscaleService _service;
    private readonly IConfirmationService _confirmation;
    private CancellationTokenSource? _cancellation;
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

    public ObservableCollection<TextureDownscaleRow> Textures { get; } = [];
    public int[] TargetSizes { get; } = [1024, 2048, 4096];
    public bool CanEdit => !IsBusy;
    public int LargeTextureCount => Textures.Count;
    public long TotalSavedBytes => Textures.Sum(row => row.SavedBytes);
    public string TotalSavedText => TotalSavedBytes <= 0 ? string.Empty : $"已节省 {TotalSavedBytes / (1024.0 * 1024.0):F1} MB";

    public TextureDownscaleViewModel(TextureDownscaleService service, IConfirmationService confirmation)
    {
        _service = service;
        _confirmation = confirmation;
    }

    public async Task OpenAsync(Guid modId)
    {
        _modId = modId;
        IsOpen = true;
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
            Title = candidates.Count > 0 ? candidates[0].ModName : "纹理降采样到 2K";
            StatusMessage = Textures.Count == 0
                ? "该模组没有分辨率达到 2048 的纹理。"
                : $"找到 {Textures.Count} 张纹理，选择后执行降采样。";
            OnPropertyChanged(nameof(LargeTextureCount));
        }
        catch (OperationCanceledException) { StatusMessage = "已取消扫描。"; }
        catch (Exception ex) { StatusMessage = $"扫描失败：{ex.Message}"; }
        finally { _cancellation = null; IsBusy = false; RefreshCommands(); }
    }

    public void Close()
    {
        _cancellation?.Cancel();
        IsOpen = false;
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
                ? $"完成：{succeeded} 张纹理已降采样到 {SelectedTargetSize}×{SelectedTargetSize}。"
                : $"完成：{succeeded} 张成功，{failed} 张失败（见列表中的错误）。";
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
