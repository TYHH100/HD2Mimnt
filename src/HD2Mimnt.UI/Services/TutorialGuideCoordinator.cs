using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using HD2Mimnt.Core.Tutorials;
using HD2Mimnt.UI.Controls;
using HD2Mimnt.UI.ViewModels;

namespace HD2Mimnt.UI.Services;

/// <summary>
/// 在主窗口上执行“拾取目标”和“预览引导”的宿主服务。
/// 制作器窗口只负责编辑，实际覆盖层由这里挂到主窗口，避免两个窗口互相持有引用。
/// </summary>
public sealed class TutorialGuideCoordinator(TutorialDemoSceneRegistry? demoScenes = null)
{
    private readonly TutorialDemoSceneRegistry? _demoScenes = demoScenes;
    private TutorialPickerOverlay? _picker;
    private TutorialGuideOverlay? _guide;
    private TaskCompletionSource<TutorialPickResult?>? _pickCompletion;

    /// <summary>当前是否处于拾取状态。</summary>
    public bool IsPicking => _picker?.IsVisible == true;

    /// <summary>已注册的演示场景，制作器据此决定「演示数据」下拉里能选哪些项。</summary>
    public IReadOnlyList<TutorialDemoKind> SupportedDemoKinds => _demoScenes?.AvailableKinds ?? [];

    /// <summary>预览结束（走完、关闭或 Esc）时触发。</summary>
    public event EventHandler? PreviewEnded;

    /// <summary>预览中拖动卡片后转发新位置，制作器据此写回当前步骤。</summary>
    public event EventHandler<TutorialCardMovedEventArgs>? CardMoved;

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
    /// <paramref name="demo"/> 是当前步骤的演示场景：先注入虚拟数据再进入拾取，
    /// 作者才能在虚拟模组/详情面板上点选或框选——否则拾取看到的是没有数据的真实界面，
    /// 框出来的区域在预览里自然对不上注入的虚拟内容。
    /// </summary>
    public async Task<TutorialPickResult?> PickAsync(TutorialDemo? demo = null)
    {
        if (_pickCompletion is { } running) return await running.Task;

        var window = FindMainWindow();
        if (window == null) return null;

        var picker = EnsureControls(window);
        if (picker == null) return null;

        StopPreview();
        var completion = new TaskCompletionSource<TutorialPickResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pickCompletion = completion;
        window.Activate();

        var scenes = _demoScenes;
        var demoActive = demo is { Kind: not TutorialDemoKind.None } && scenes != null;
        picker.ShowDemoHint = demoActive;
        if (demoActive)
        {
            await scenes!.SwitchToAsync(demo);
            if (_pickCompletion != completion) return await completion.Task;

            // 注入会改变列表条目与面板开合，先把这一帧布局跑完，
            // 否则框选算出的归一化坐标对应的是注入前的空界面。
            FlushLayout(window);
            await Dispatcher.UIThread.InvokeAsync(() => FlushLayout(window), DispatcherPriority.Loaded);
            if (_pickCompletion != completion) return await completion.Task;
        }

        picker.Begin(ReadPageIndex(window));
        return await completion.Task;
    }

    /// <summary>主动结束拾取（等同于 Esc）。拾取层还没显示时也要能取消挂起的任务。</summary>
    public void CancelPick()
    {
        if (_picker?.IsVisible == true)
        {
            _picker.CancelPick();
            return;
        }

        if (_pickCompletion is not { } pending) return;
        _pickCompletion = null;
        _demoScenes?.Exit();
        pending.TrySetResult(null);
    }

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

    public void StopPreview()
    {
        _guide?.Hide();
        // 虚拟数据只在预览期间存在：结束（含主动停止、窗口关闭、走完步骤）一律撤除。
        _demoScenes?.Exit();
    }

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

        // 页号要实时读：拾取期间切页（点导航）后，步骤应记在新页面而不是进入拾取时的页面。
        _picker.PageIndexProvider = () => ReadPageIndex(window);
        _picker.TryNavigate = control => TryNavigateFromPick(window, control);

        _picker.Picked -= OnPicked;
        _picker.Picked += OnPicked;
        _picker.Cancelled -= OnPickCancelled;
        _picker.Cancelled += OnPickCancelled;

        _guide.SessionEnded -= OnPreviewEnded;
        _guide.SessionEnded += OnPreviewEnded;
        _guide.CardMoved -= OnCardMoved;
        _guide.CardMoved += OnCardMoved;
        _guide.NavigateToPageAsync ??= NavigateToPageAsync;
        _guide.EnsureDemoAsync = step => _demoScenes?.SwitchToAsync(step.Demo) ?? Task.FromResult(true);

        return _picker;
    }

    private Task NavigateToPageAsync(int pageIndex)
    {
        var window = FindMainWindow();
        if (window?.DataContext is MainWindowViewModel viewModel)
            viewModel.NavigateToTutorialPage(pageIndex);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 拾取时点顶部导航：按导航项的 Tag 切页并保持拾取，返回 true 表示这次点击已被消费。
    /// 不这样做，导航项会被记录成目标控件，页号也停在进入拾取时的那一页。
    /// </summary>
    private static bool TryNavigateFromPick(MainWindow window, Control control)
    {
        var navItem = control as FANavigationViewItem
            ?? control.GetVisualAncestors().OfType<FANavigationViewItem>().FirstOrDefault();
        if (navItem?.Tag is not { } tag || !int.TryParse(tag.ToString(), out var pageIndex)) return false;
        if (window.DataContext is not MainWindowViewModel viewModel) return false;

        viewModel.NavigateToTutorialPage(pageIndex);
        return true;
    }

    private void OnPicked(object? sender, TutorialPickResult result)
    {
        var completion = _pickCompletion;
        _pickCompletion = null;
        // 拾取结束即撤除虚拟数据：作者拿到的是目标坐标，界面回到真实列表。
        _demoScenes?.Exit();
        completion?.TrySetResult(result);
    }

    private void OnPickCancelled(object? sender, EventArgs e)
    {
        var completion = _pickCompletion;
        _pickCompletion = null;
        _demoScenes?.Exit();
        completion?.TrySetResult(null);
    }

    /// <summary>把待处理的布局跑完：注入虚拟条目后立刻量坐标，必须基于注入后的版面。</summary>
    private static void FlushLayout(MainWindow window) => window.UpdateLayout();

    private void OnPreviewEnded(object? sender, EventArgs e)
    {
        _demoScenes?.Exit();
        PreviewEnded?.Invoke(this, EventArgs.Empty);
    }

    private void OnCardMoved(object? sender, TutorialCardMovedEventArgs e)
        => CardMoved?.Invoke(this, e);

    private static MainWindow? FindMainWindow()
        => (global::Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow as MainWindow;

    /// <summary>
    /// 主窗口当前页面编号（导航 Tag）。优先取视图模型的绑定源：
    /// 预览切页是直接赋值 <c>SelectedTabIndex</c>，TabControl 的 SelectedIndex 要等绑定回流才更新，
    /// 这里读它才能保证“切完页立刻拾取/定位”拿到的是新页号。
    /// </summary>
    private static int? ReadPageIndex(MainWindow window)
        => window.DataContext is MainWindowViewModel viewModel
            ? viewModel.SelectedTabIndex
            : window.FindControl<TabControl>("PageHost")?.SelectedIndex;
}
