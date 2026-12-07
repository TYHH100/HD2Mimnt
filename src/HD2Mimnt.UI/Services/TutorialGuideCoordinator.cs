using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using HD2Mimnt.Core.Tutorials;
using HD2Mimnt.UI.Controls;
using HD2Mimnt.UI.ViewModels;

namespace HD2Mimnt.UI.Services;

/// <summary>
/// 在主窗口上执行“拾取目标”和“预览引导”的宿主服务。
/// 制作器窗口只负责编辑，实际覆盖层由这里挂到主窗口，避免两个窗口互相持有引用。
/// </summary>
public sealed class TutorialGuideCoordinator
{
    private TutorialPickerOverlay? _picker;
    private TutorialGuideOverlay? _guide;
    private TaskCompletionSource<TutorialPickResult?>? _pickCompletion;

    /// <summary>当前是否处于拾取状态。</summary>
    public bool IsPicking => _picker?.IsVisible == true;

    /// <summary>预览结束（走完、关闭或 Esc）时触发。</summary>
    public event EventHandler? PreviewEnded;

    /// <summary>主窗口当前页面编号（导航 Tag）；没有主窗口时返回 null。</summary>
    public int? CurrentPageIndex
    {
        get
        {
            var window = FindMainWindow();
            return window == null ? null : ReadPageIndex(window);
        }
    }

    /// <summary>
    /// 开始一次拾取并等待结果。用户按 Esc 或右键取消时结果为 null。
    /// </summary>
    public Task<TutorialPickResult?> PickAsync()
    {
        if (_pickCompletion != null) return _pickCompletion.Task;

        var window = FindMainWindow();
        if (window == null) return Task.FromResult<TutorialPickResult?>(null);

        var picker = EnsureControls(window);
        if (picker == null) return Task.FromResult<TutorialPickResult?>(null);

        StopPreview();
        var completion = new TaskCompletionSource<TutorialPickResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pickCompletion = completion;
        window.Activate();
        picker.Begin(ReadPageIndex(window));
        return completion.Task;
    }

    /// <summary>主动结束拾取（等同于 Esc）。</summary>
    public void CancelPick() => _picker?.CancelPick();

    /// <summary>开始预览指定配置；主窗口不在前台时静默失败。</summary>
    public bool StartPreview(TutorialDefinition definition, int startIndex)
    {
        var window = FindMainWindow();
        if (window == null || definition.Steps.Count == 0) return false;

        CancelPick();
        if (EnsureControls(window) == null) return false;

        window.Activate();
        _guide!.Show(definition, startIndex);
        return _guide.IsSessionActive;
    }

    public void StopPreview() => _guide?.Hide();

    /// <summary>确保主窗口上的两块覆盖层已就绪并接入内容区。</summary>
    private TutorialPickerOverlay? EnsureControls(MainWindow window)
    {
        var surface = window.FindControl<Grid>("ApplicationSurface");
        if (surface == null) return null;

        _picker = window.FindControl<TutorialPickerOverlay>("TutorialPickerOverlay");
        _guide = window.FindControl<TutorialGuideOverlay>("TutorialGuideOverlay");
        if (_picker == null || _guide == null) return null;

        if (_picker.Source != surface) _picker.Source = surface;
        if (_guide.Source != surface) _guide.Source = surface;

        _picker.Picked -= OnPicked;
        _picker.Picked += OnPicked;
        _picker.Cancelled -= OnPickCancelled;
        _picker.Cancelled += OnPickCancelled;

        _guide.SessionEnded -= OnPreviewEnded;
        _guide.SessionEnded += OnPreviewEnded;
        _guide.NavigateToPageAsync ??= NavigateToPageAsync;

        return _picker;
    }

    private Task NavigateToPageAsync(int pageIndex)
    {
        var window = FindMainWindow();
        if (window?.DataContext is MainWindowViewModel viewModel)
            viewModel.NavigateToTutorialPage(pageIndex);
        return Task.CompletedTask;
    }

    private void OnPicked(object? sender, TutorialPickResult result)
    {
        var completion = _pickCompletion;
        _pickCompletion = null;
        completion?.TrySetResult(result);
    }

    private void OnPickCancelled(object? sender, EventArgs e)
    {
        var completion = _pickCompletion;
        _pickCompletion = null;
        completion?.TrySetResult(null);
    }

    private void OnPreviewEnded(object? sender, EventArgs e)
        => PreviewEnded?.Invoke(this, EventArgs.Empty);

    private static MainWindow? FindMainWindow()
        => (global::Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow as MainWindow;

    private static int? ReadPageIndex(MainWindow window)
        => window.FindControl<TabControl>("PageHost")?.SelectedIndex;
}
