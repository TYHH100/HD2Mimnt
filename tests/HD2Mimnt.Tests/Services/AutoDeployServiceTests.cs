using System.Diagnostics;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Infrastructure.Data;
using HD2Mimnt.Infrastructure.Repositories;
using HD2Mimnt.UI.Services;
using TaskStatus = HD2Mimnt.Core.Entities.TaskStatus;

namespace HD2Mimnt.Tests.Services;

public sealed class AutoDeployServiceTests : IDisposable
{
    private readonly string _directory;
    private readonly HD2MimntDbContext _db;
    private readonly SettingsService _settings;
    private readonly ProfileService _profileService;
    private readonly NotificationService _notifications;
    private readonly Guid _activeProfileId;

    private static readonly TimeSpan TestDebounce = TimeSpan.FromMilliseconds(120);

    public AutoDeployServiceTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"hd2mimnt-auto-deploy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        _db = new HD2MimntDbContext(Path.Combine(_directory, "hd2mimnt.db"));
        _db.InitializeDatabaseAsync().GetAwaiter().GetResult();
        _settings = new SettingsService(_directory);
        _profileService = new ProfileService(new ProfileRepository(_db), new ModRepository(_db), _settings);
        _notifications = new NotificationService();
        _activeProfileId = _profileService.CreateProfileAsync("Active").GetAwaiter().GetResult();
        _profileService.SetActiveProfileAsync(_activeProfileId).GetAwaiter().GetResult();
        _settings.SetSettingAsync(SettingKeys.GamePath, _directory).GetAwaiter().GetResult();
    }

    [Fact]
    public async Task Disabled_ShouldNotDeploy()
    {
        var runner = new FakeTaskRunner();
        using var service = Create(runner);

        service.Schedule(_activeProfileId);
        await Task.Delay(TestDebounce + TimeSpan.FromMilliseconds(200));

        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task ContinuousChanges_ShouldDeployOnlyOnceAfterQuietPeriod()
    {
        await EnableAsync();
        var runner = new FakeTaskRunner();
        using var service = Create(runner);
        var completed = 0;

        service.Schedule(_activeProfileId, () => { completed++; return Task.CompletedTask; });
        await Task.Delay(30);
        service.Schedule(_activeProfileId, () => { completed++; return Task.CompletedTask; });
        await Task.Delay(30);
        service.Schedule(_activeProfileId, () => { completed++; return Task.CompletedTask; });
        await Task.Delay(60);

        // 每次新操作都重置计时器，静置未满前不得部署。
        Assert.Empty(runner.Calls);
        await WaitUntilAsync(() => runner.Calls.Count == 1);
        await Task.Delay(TestDebounce + TimeSpan.FromMilliseconds(80));

        var call = Assert.Single(runner.Calls);
        Assert.Equal("Deployment", call.Type);
        Assert.Equal(_activeProfileId.ToString(), call.Arguments!["ProfileId"]);
        Assert.Equal(_directory, call.Arguments["GamePath"]);
        Assert.Equal(DeploymentMethod.Copy.ToString(), call.Arguments["Method"]);
        Assert.Equal(1, completed);
    }

    [Fact]
    public async Task TurnedOffDuringQuietPeriod_ShouldSkipDeployment()
    {
        await EnableAsync();
        var runner = new FakeTaskRunner();
        using var service = Create(runner);

        service.Schedule(_activeProfileId);
        await Task.Delay(30);
        await _settings.SetSettingAsync(SettingKeys.DeploymentAutoDeployAfterChange, false);
        await Task.Delay(TestDebounce + TimeSpan.FromMilliseconds(200));

        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task InactiveProfile_ShouldNotDeploy()
    {
        await EnableAsync();
        var runner = new FakeTaskRunner();
        using var service = Create(runner);
        var other = await _profileService.CreateProfileAsync("Inactive");

        service.Schedule(other);
        await Task.Delay(TestDebounce + TimeSpan.FromMilliseconds(200));

        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task CancelPending_ShouldPreventDeployment()
    {
        await EnableAsync();
        var runner = new FakeTaskRunner();
        using var service = Create(runner);

        service.Schedule(_activeProfileId);
        Assert.True(service.HasPendingSchedule);
        service.CancelPending();
        Assert.False(service.HasPendingSchedule);
        await Task.Delay(TestDebounce + TimeSpan.FromMilliseconds(200));

        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task RunningDeploymentTask_ShouldSkipAutoDeploy()
    {
        await EnableAsync();
        var runner = new FakeTaskRunner();
        runner.RunningTasks.Add(new ModTask { Type = "Deployment" });
        using var service = Create(runner);

        service.Schedule(_activeProfileId);
        await Task.Delay(TestDebounce + TimeSpan.FromMilliseconds(200));

        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task MissingGamePath_ShouldWarnAndSkip()
    {
        await EnableAsync();
        await _settings.SetSettingAsync(SettingKeys.GamePath, string.Empty);
        var runner = new FakeTaskRunner();
        using var service = Create(runner);

        service.Schedule(_activeProfileId);
        await WaitUntilAsync(() => _notifications.GetRecentNotifications().Any());
        await Task.Delay(TestDebounce + TimeSpan.FromMilliseconds(80));

        Assert.Empty(runner.Calls);
        Assert.Contains(_notifications.GetRecentNotifications(),
            n => n.Level == NotificationLevel.Warning && n.Message.Contains("未检测到有效的游戏目录"));
    }

    [Fact]
    public async Task HellForgeMode_ShouldUseHellForgeSync()
    {
        await EnableAsync();
        await _settings.SetSettingAsync(SettingKeys.GameMode, nameof(GameInstallationMode.HellForge));
        var runner = new FakeTaskRunner();
        using var service = Create(runner);

        service.Schedule(_activeProfileId);
        await WaitUntilAsync(() => runner.Calls.Count == 1);

        var call = Assert.Single(runner.Calls);
        Assert.Equal("HellForgeSync", call.Type);
        Assert.Equal("Sync", call.Arguments!["Mode"]);
        Assert.Equal(_activeProfileId.ToString(), call.Arguments["ProfileId"]);
    }

    [Fact]
    public async Task ConfiguredDelaySeconds_ShouldControlQuietPeriod()
    {
        await EnableAsync();
        await _settings.SetSettingAsync(SettingKeys.DeploymentAutoDeployDelaySeconds, 1);
        var runner = new FakeTaskRunner();
        using var service = new AutoDeployService(_settings, _profileService, runner, _notifications);

        Assert.Equal(TimeSpan.FromSeconds(1), service.ResolveDebounceDelay());
        service.Schedule(_activeProfileId);
        await Task.Delay(500);
        Assert.Empty(runner.Calls);
        await WaitUntilAsync(() => runner.Calls.Count == 1);
    }

    [Fact]
    public void DelaySeconds_ShouldBeClampedToAllowedRange()
    {
        using var service = new AutoDeployService(_settings, _profileService, new FakeTaskRunner(), _notifications);
        Assert.Equal(TimeSpan.FromSeconds(SettingKeys.DefaultAutoDeployDelaySeconds), service.ResolveDebounceDelay());

        _settings.SetSettingAsync(SettingKeys.DeploymentAutoDeployDelaySeconds, 0).GetAwaiter().GetResult();
        Assert.Equal(TimeSpan.FromSeconds(SettingKeys.MinAutoDeployDelaySeconds), service.ResolveDebounceDelay());

        _settings.SetSettingAsync(SettingKeys.DeploymentAutoDeployDelaySeconds, 999).GetAwaiter().GetResult();
        Assert.Equal(TimeSpan.FromSeconds(SettingKeys.MaxAutoDeployDelaySeconds), service.ResolveDebounceDelay());
    }

    private Task EnableAsync()
        => _settings.SetSettingAsync(SettingKeys.DeploymentAutoDeployAfterChange, true);

    private AutoDeployService Create(FakeTaskRunner runner, TimeSpan? debounce = null)
        => new(_settings, _profileService, runner, _notifications, debounceDelay: debounce ?? TestDebounce);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(10);
        Assert.True(condition(), "等待自动部署完成超时");
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { }
    }

    private sealed class FakeTaskRunner : IAutoDeployTaskRunner
    {
        public List<(string Name, string Type, IReadOnlyDictionary<string, string>? Arguments)> Calls { get; } = new();
        public List<ModTask> RunningTasks { get; } = new();

        public Task<IEnumerable<ModTask>> GetRunningTasksAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IEnumerable<ModTask>>(RunningTasks);

        public Task<ProcessTaskOutcome> RunProcessTaskAsync(
            string name, string type, IReadOnlyDictionary<string, string>? arguments = null,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((name, type, arguments));
            return Task.FromResult(new ProcessTaskOutcome(
                new ModTask { Status = TaskStatus.Completed, Result = "部署完成" }, null));
        }
    }
}
