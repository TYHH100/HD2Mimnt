using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using TaskStatus = HD2Mimnt.Core.Entities.TaskStatus;

namespace HD2Mimnt.UI.Services;

/// <summary>
/// 配置变更后的防抖自动部署：连续改动只重置计时器，静置设置时长（默认 3 秒）后才启动一次部署任务。
/// 仅对当前激活的配置生效，且跳过游戏目录未就绪或已有部署/清理任务的情形；
/// 自动部署不弹出手动部署的确认框，结果通过通知与任务中心呈现。
/// </summary>
public sealed class AutoDeployService : IDisposable
{
    public static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromSeconds(SettingKeys.DefaultAutoDeployDelaySeconds);
    private const string NotificationTitle = "自动部署";

    private readonly SettingsService _settingsService;
    private readonly ProfileService _profileService;
    private readonly IAutoDeployTaskRunner _taskRunner;
    private readonly NotificationService _notificationService;
    private readonly GameDetectionService? _gameDetectionService;
    private readonly TimeSpan? _debounceDelayOverride;
    private readonly object _debounceGate = new();
    private readonly SemaphoreSlim _deploymentGate = new(1, 1);

    private CancellationTokenSource? _debounceCts;
    private long _generation;
    private bool _disposed;

    /// <summary>是否存在等待静置的部署计划（供测试与状态观察）。</summary>
    public bool HasPendingSchedule
    {
        get { lock (_debounceGate) return _debounceCts != null; }
    }

    public AutoDeployService(
        SettingsService settingsService,
        ProfileService profileService,
        IAutoDeployTaskRunner taskRunner,
        NotificationService notificationService,
        GameDetectionService? gameDetectionService = null,
        TimeSpan? debounceDelay = null)
    {
        _settingsService = settingsService;
        _profileService = profileService;
        _taskRunner = taskRunner;
        _notificationService = notificationService;
        _gameDetectionService = gameDetectionService;
        _debounceDelayOverride = debounceDelay;
    }

    private bool IsEnabled => _settingsService.GetSetting(SettingKeys.DeploymentAutoDeployAfterChange, false);

    /// <summary>按当前设置解析静置时长；每次改动都重新读取，改设置后无需重启。</summary>
    public TimeSpan ResolveDebounceDelay()
    {
        if (_debounceDelayOverride.HasValue) return _debounceDelayOverride.Value;
        var seconds = _settingsService.GetSetting(
            SettingKeys.DeploymentAutoDeployDelaySeconds, SettingKeys.DefaultAutoDeployDelaySeconds);
        return TimeSpan.FromSeconds(Math.Clamp(
            seconds, SettingKeys.MinAutoDeployDelaySeconds, SettingKeys.MaxAutoDeployDelaySeconds));
    }

    /// <summary>登记一次配置变更；每次调用都会重置静置计时器，取消之前尚未执行的计划。</summary>
    public void Schedule(Guid profileId, Func<Task>? onCompleted = null)
    {
        if (_disposed || !IsEnabled) return;
        CancellationToken token;
        long generation;
        lock (_debounceGate)
        {
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = new CancellationTokenSource();
            generation = ++_generation;
            token = _debounceCts.Token;
        }
        _ = RunAfterDebounceAsync(profileId, generation, token, onCompleted, ResolveDebounceDelay());
    }

    /// <summary>取消尚未执行的自动部署（应用退出、用户关闭开关时使用）。</summary>
    public void CancelPending()
    {
        lock (_debounceGate)
        {
            _generation++;
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelPending();
    }

    private bool IsCurrent(long generation)
    {
        lock (_debounceGate) return _generation == generation && !_disposed;
    }

    private void ClearSchedule(long generation)
    {
        lock (_debounceGate)
        {
            if (_generation != generation) return;
            _debounceCts?.Dispose();
            _debounceCts = null;
        }
    }

    private async Task RunAfterDebounceAsync(
        Guid profileId, long generation, CancellationToken token, Func<Task>? onCompleted, TimeSpan debounceDelay)
    {
        try
        {
            await Task.Delay(debounceDelay, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (token.IsCancellationRequested || !IsCurrent(generation) || !IsEnabled) return;
        try
        {
            await DeployAsync(profileId, token);
            if (onCompleted != null)
            {
                try { await onCompleted(); }
                catch { /* 部署状态刷新失败不影响部署结果。 */ }
            }
        }
        catch (OperationCanceledException)
        {
            // 退出或新的用户操作取消了本次自动部署。
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"自动部署失败: {ex.Message}", NotificationTitle);
        }
        finally
        {
            ClearSchedule(generation);
        }
    }

    private async Task DeployAsync(Guid profileId, CancellationToken token)
    {
        // 上一次自动部署仍在执行时等待它结束；期间的新改动会通过 token 取消本轮并重新计时。
        await _deploymentGate.WaitAsync(token);
        try
        {
            if (token.IsCancellationRequested || !IsEnabled || _disposed) return;
            var active = await _profileService.GetActiveProfileAsync(token);
            if (active == null || active.Id != profileId) return;

            var running = (await _taskRunner.GetRunningTasksAsync(token)).ToList();
            if (running.Any(task => task.Type is "Deployment" or "Cleanup" or "HellForgeSync")) return;

            var savedOrder = await _settingsService.GetSettingAsync(
                SettingKeys.DefaultDeploymentOrder, DeploymentOrder.TopToBottom.ToString());
            var order = savedOrder == DeploymentOrder.BottomToTop.ToString()
                ? DeploymentOrder.BottomToTop : DeploymentOrder.TopToBottom;

            string name;
            string type;
            Dictionary<string, string> arguments;
            if (_settingsService.GetGameInstallationMode() == GameInstallationMode.HellForge)
            {
                name = "自动同步到 HellForge";
                type = "HellForgeSync";
                arguments = new Dictionary<string, string>
                {
                    ["Mode"] = "Sync", ["ProfileId"] = profileId.ToString(), ["Order"] = order.ToString()
                };
            }
            else
            {
                var gamePath = _gameDetectionService?.CurrentGameInfo?.Path
                    ?? await _settingsService.GetSettingAsync(SettingKeys.GamePath, string.Empty);
                if (string.IsNullOrWhiteSpace(gamePath) || !Directory.Exists(gamePath))
                {
                    _notificationService.ShowWithNavigation(
                        NotificationLevel.Warning, "未检测到有效的游戏目录，自动部署已跳过",
                        "打开设置", NotificationNavigationTarget.Settings, "部署模组");
                    return;
                }
                var savedMethod = await _settingsService.GetSettingAsync(
                    SettingKeys.DefaultDeploymentMethod, DeploymentMethod.Copy.ToString());
                var method = Enum.TryParse<DeploymentMethod>(savedMethod, out var parsed) && Enum.IsDefined(parsed)
                    ? parsed : DeploymentMethod.Copy;
                name = "自动部署";
                type = "Deployment";
                arguments = new Dictionary<string, string>
                {
                    ["ProfileId"] = profileId.ToString(),
                    ["Method"] = method.ToString(),
                    ["Order"] = order.ToString(),
                    ["GamePath"] = gamePath
                };
            }

            var outcome = await _taskRunner.RunProcessTaskAsync(name, type, arguments, cancellationToken: token);
            ShowOutcome(outcome.Task);
        }
        finally
        {
            _deploymentGate.Release();
        }
    }

    private void ShowOutcome(ModTask? task)
    {
        switch (task?.Status)
        {
            case TaskStatus.Completed:
                _notificationService.ShowSuccess(
                    string.IsNullOrWhiteSpace(task.Result) ? "部署完成" : task.Result, NotificationTitle);
                break;
            case TaskStatus.PartiallyFailed:
                _notificationService.ShowWarning(task.Result ?? "部署未完全成功", NotificationTitle);
                break;
            case TaskStatus.Cancelled:
                _notificationService.ShowWarning("部署已取消", NotificationTitle);
                break;
            case TaskStatus.ForceTerminated:
                _notificationService.ShowWarning("部署已强制终止", NotificationTitle);
                break;
            default:
                _notificationService.ShowError(task?.Message ?? "部署失败", NotificationTitle);
                break;
        }
    }
}

/// <summary>自动部署执行通道；把 Worker 进程任务调度与防抖决策解耦，便于测试。</summary>
public interface IAutoDeployTaskRunner
{
    Task<IEnumerable<ModTask>> GetRunningTasksAsync(CancellationToken cancellationToken = default);

    Task<ProcessTaskOutcome> RunProcessTaskAsync(
        string name, string type, IReadOnlyDictionary<string, string>? arguments = null,
        CancellationToken cancellationToken = default);
}

public sealed class AutoDeployTaskRunner : IAutoDeployTaskRunner
{
    private readonly TaskService _taskService;

    public AutoDeployTaskRunner(TaskService taskService) => _taskService = taskService;

    public Task<IEnumerable<ModTask>> GetRunningTasksAsync(CancellationToken cancellationToken = default)
        => _taskService.GetRunningTasksAsync(cancellationToken);

    public Task<ProcessTaskOutcome> RunProcessTaskAsync(
        string name, string type, IReadOnlyDictionary<string, string>? arguments = null,
        CancellationToken cancellationToken = default)
        => _taskService.RunProcessTaskAsync(name, type, arguments, cancellationToken: cancellationToken);
}
