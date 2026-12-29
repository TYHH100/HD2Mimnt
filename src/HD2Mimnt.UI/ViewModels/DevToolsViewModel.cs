using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.UI.Localization;
using HD2Mimnt.UI.Utilities;

namespace HD2Mimnt.UI.ViewModels;

/// <summary>
/// 开发工具 ViewModel
/// 用于测试和开发
/// </summary>
public partial class DevToolsViewModel : ObservableObject
{
    public AyakaModsAccountViewModel? AyakaAccount { get; init; }

    /// <summary>由主窗口提供：打开功能引导制作器，开发工具窗口只负责入口展示。</summary>
    public IRelayCommand? OpenTutorialMakerCommand { get; init; }

    public BrowseModsViewModel? BrowseMods { get; init; }

    /// <summary>由主窗口提供：开发工具动画测试触发通知横幅。</summary>
    public NotificationService? Notifications { get; init; }

    /// <summary>由主窗口提供：开发工具动画测试切换 Q 弹彩蛋。</summary>
    public Action? ToggleJelly { get; init; }

    /// <summary>由主窗口提供：开发工具动画测试在主窗口内容面播放一次切页上浮。</summary>
    public Action? PlayPageRise { get; init; }

    private readonly TestDataService _testDataService;
    private readonly ProfileService _profileService;
    private readonly NexusModsTestService _nexusModsTestService;
    private CancellationTokenSource? _operationCts;
    private int _toastPreviewCount;

    [ObservableProperty]
    private bool _isPopPreviewOpen;

    [ObservableProperty]
    private bool _isSlidePreviewOpen;

    [ObservableProperty]
    private int _modCount = 100;

    [ObservableProperty]
    private bool _isGenerating;

    [ObservableProperty]
    private bool _canCancel;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private int _progress;

    [ObservableProperty]
    private string _nexusStatusMessage = string.Empty;

    public string NexusOAuthRedirectUri => _nexusModsTestService.OAuthRedirectUri;

    public DevToolsViewModel(TestDataService testDataService, ProfileService profileService,
        NexusModsTestService nexusModsTestService)
    {
        _testDataService = testDataService;
        _profileService = profileService;
        _nexusModsTestService = nexusModsTestService;
        RefreshNexusStatus();
    }

    private void RefreshNexusStatus() => NexusStatusMessage = _nexusModsTestService.IsOAuthSignedIn
        ? $"已登录 N 网：{_nexusModsTestService.UserName}"
        : _nexusModsTestService.IsOAuthConfigured ? "尚未登录 N 网。"
        : "OAuth 应用申请中；发行配置固定使用内置 Client ID 与登记回调地址，登录入口位于“设置 → 账号”。";

    partial void OnIsGeneratingChanged(bool value) => CanCancel = value;

    [RelayCommand]
    private void Cancel() => _operationCts?.Cancel();

    [RelayCommand]
    private void ShowPopPreview()
    {
        IsSlidePreviewOpen = false;
        IsPopPreviewOpen = true;
    }

    [RelayCommand]
    private void ShowSlidePreview()
    {
        IsPopPreviewOpen = false;
        IsSlidePreviewOpen = true;
    }

    [RelayCommand]
    private void ClosePreviews()
    {
        IsPopPreviewOpen = false;
        IsSlidePreviewOpen = false;
    }

    [RelayCommand]
    private void PlayPageRisePreview() => PlayPageRise?.Invoke();

    [RelayCommand]
    private void ToggleJellyPreview() => ToggleJelly?.Invoke();

    [RelayCommand]
    private void PlayToastPreview()
    {
        if (Notifications == null) return;
        // 通知服务会在 5 秒内丢弃重复文案，追加序号保证连续点击都能看到横幅入场。
        var sequence = ++_toastPreviewCount;
        Notifications.ShowInfo(
            $"{UiLocalization.Current["UI.AnimationTestToastBody"]} #{sequence}",
            UiLocalization.Current["UI.AnimationTestToastTitle"]);
    }

    /// <summary>
    /// 生成测试模组
    /// </summary>
    [RelayCommand]
    private async Task GenerateTestModsAsync()
    {
        if (IsGenerating) return;

        IsGenerating = true;
        _operationCts = new CancellationTokenSource();
        StatusMessage = "正在生成测试数据...";
        Progress = 0;

        try
        {
            // 生成模组实体
            var mods = TestDataGenerator.GenerateMods(ModCount);

            var progress = new Progress<int>(completed =>
            {
                Progress = (int)((completed / (double)ModCount) * 100);
                StatusMessage = $"已生成 {completed}/{ModCount} 个模组...";
            });
            await Task.Run(
                () => _testDataService.ImportGeneratedModsAsync(mods, progress, _operationCts.Token),
                _operationCts.Token);

            StatusMessage = $"成功生成 {ModCount} 个测试模组";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "测试数据生成已取消";
        }
        catch (Exception ex)
        {
            StatusMessage = $"生成失败：{ex.Message}";
        }
        finally
        {
            _operationCts?.Dispose();
            _operationCts = null;
            IsGenerating = false;
        }
    }

    /// <summary>
    /// 生成启用状态测试数据
    /// </summary>
    [RelayCommand]
    private async Task GenerateEnabledStatesAsync()
    {
        if (IsGenerating) return;

        IsGenerating = true;
        _operationCts = new CancellationTokenSource();
        StatusMessage = "正在设置模组启用状态...";

        try
        {
            // 获取所有模组
            var allMods = await _testDataService.GetAllModsAsync(_operationCts.Token);
            var modList = allMods.ToList();

            if (modList.Count == 0)
            {
                StatusMessage = "没有模组可设置";
                return;
            }

            // 获取或创建默认配置文件
            var profiles = await _profileService.GetAllProfilesAsync(_operationCts.Token);
            var profile = profiles.FirstOrDefault();

            if (profile == null)
            {
                var profileId = await _profileService.CreateProfileAsync("默认配置", "测试用配置文件", _operationCts.Token);
                profile = await _profileService.GetProfileByIdAsync(profileId, _operationCts.Token);
                if (profile == null)
                {
                    StatusMessage = "无法创建配置文件";
                    return;
                }
            }

            var random = new Random();
            var enabledModIds = modList
                .Where(_ => random.Next(0, 100) < 30)
                .Select(mod => mod.Id)
                .ToArray();
            await _profileService.SetModsEnabledAsync(profile.Id, enabledModIds, true, _operationCts.Token);

            StatusMessage = $"已随机启用 {enabledModIds.Length}/{modList.Count} 个模组";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "启用状态生成已取消";
        }
        catch (Exception ex)
        {
            StatusMessage = $"设置失败：{ex.Message}";
        }
        finally
        {
            _operationCts?.Dispose();
            _operationCts = null;
            IsGenerating = false;
        }
    }

    /// <summary>
    /// 清除所有测试数据
    /// </summary>
    [RelayCommand]
    private async Task ClearTestDataAsync()
    {
        if (IsGenerating) return;

        IsGenerating = true;
        _operationCts = new CancellationTokenSource();
        StatusMessage = "正在清除测试数据...";

        try
        {
            var deleted = await _testDataService.ClearGeneratedModsAsync(cancellationToken: _operationCts.Token);

            StatusMessage = $"已清除 {deleted} 个测试模组";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "测试数据清理已取消";
        }
        catch (Exception ex)
        {
            StatusMessage = $"清除失败：{ex.Message}";
        }
        finally
        {
            _operationCts?.Dispose();
            _operationCts = null;
            IsGenerating = false;
        }
    }
}
