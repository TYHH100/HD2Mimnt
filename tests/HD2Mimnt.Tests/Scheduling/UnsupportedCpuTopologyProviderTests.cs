using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Infrastructure.Scheduling;

namespace HD2Mimnt.Tests.Scheduling;

public sealed class UnsupportedCpuTopologyProviderTests
{
    [Fact]
    public void GetTopology_ReportsPlatformUnsupportedWithoutNativeCalls()
    {
        var topology = new UnsupportedCpuTopologyProvider().GetTopology();

        Assert.False(topology.Supported);
        Assert.Equal(UnsupportedCpuTopologyProvider.PlatformReason, topology.Reason);
        Assert.Empty(topology.AllSets);
        Assert.Empty(topology.UsableSets);
        Assert.Empty(topology.PerformanceCores);
        Assert.Null(topology.StrictAffinityMask);
    }

    [Fact]
    public async Task Refresh_WhenPlatformUnsupported_ReportsUnsupportedAndSkipsController()
    {
        var settings = await CreateSettingsAsync();
        var controller = new SpyController();
        var locator = new SpyLocator();
        using var service = new GameCpuSchedulingService(
            settings, new UnsupportedCpuTopologyProvider(), controller, locator);

        await service.RefreshAsync();

        Assert.Equal(CpuSchedulingStatus.Unsupported, service.Status);
        Assert.Equal(UnsupportedCpuTopologyProvider.PlatformReason, service.StatusDetail);
        Assert.False(service.Topology?.Supported ?? true);
        Assert.Equal(0, controller.Calls);
        Assert.Equal(0, locator.Calls);
    }

    [Fact]
    public async Task ApplyToCurrentGame_WhenPlatformUnsupported_ReturnsUnsupportedFailure()
    {
        var settings = await CreateSettingsAsync();
        var controller = new SpyController();
        using var service = new GameCpuSchedulingService(
            settings, new UnsupportedCpuTopologyProvider(), controller, new SpyLocator());

        var result = await service.ApplyToCurrentGameAsync(CpuSchedulingMode.PerformanceCoresOnly);

        Assert.False(result.Success);
        Assert.Equal(CpuSchedulingFailureKind.Unsupported, result.Failure);
        Assert.Equal(UnsupportedCpuTopologyProvider.PlatformReason, result.Message);
        Assert.Equal(0, controller.Calls);
    }

    [Fact]
    public async Task RestoreCurrentGame_WhenNothingApplied_SucceedsWithoutNativeCalls()
    {
        var settings = await CreateSettingsAsync();
        var controller = new SpyController();
        using var service = new GameCpuSchedulingService(
            settings, new UnsupportedCpuTopologyProvider(), controller, new SpyLocator());

        var result = await service.RestoreCurrentGameAsync();

        Assert.True(result.Success);
        Assert.Equal(0, controller.Calls);
    }

    private static async Task<SettingsService> CreateSettingsAsync()
    {
        var settings = new SettingsService(new FakeSettingsRepository(), "unused-test");
        await settings.SetSettingsAsync(new Dictionary<string, object>
        {
            [SettingKeys.GamePath] = Path.GetTempPath(),
            [SettingKeys.CpuSchedulingEnabled] = true,
            [SettingKeys.CpuSchedulingMode] = nameof(CpuSchedulingMode.PreferPerformanceCores)
        });
        return settings;
    }

    private sealed class SpyController : IProcessSchedulingController
    {
        public int Calls { get; private set; }

        public CpuSchedulingOperationResult Apply(int processId, CpuTopology topology, CpuSchedulingMode mode)
        {
            Calls++;
            return CpuSchedulingOperationResult.Ok();
        }

        public CpuSchedulingVerification Verify(int processId, CpuSchedulingMode mode)
        {
            Calls++;
            return new CpuSchedulingVerification(true, true);
        }

        public CpuSchedulingOperationResult Restore(int processId, bool force = false)
        {
            Calls++;
            return CpuSchedulingOperationResult.Ok();
        }

        public void Forget(int processId) => Calls++;
    }

    private sealed class SpyLocator : IGameProcessLocator
    {
        public int Calls { get; private set; }

        public GameProcessInfo? FindGameProcess(string gameDirectory)
        {
            Calls++;
            return new GameProcessInfo(4242, Path.Combine(gameDirectory, "bin", "helldivers2.exe"), 100);
        }
    }

    private sealed class FakeSettingsRepository : ISettingsRepository
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public Dictionary<string, string> ReadAll() => new(_values, StringComparer.Ordinal);
        public bool IsLegacyMigrationComplete() => true;
        public void ImportLegacy(IReadOnlyDictionary<string, string> values) { }

        public Task ApplyAsync(IReadOnlyDictionary<string, string> values, IReadOnlyCollection<string> removedKeys)
        {
            foreach (var (key, value) in values)
                _values[key] = value;
            foreach (var key in removedKeys)
                _values.Remove(key);
            return Task.CompletedTask;
        }

        public Task ResetAsync(string? category) => Task.CompletedTask;
        public Task ResetCategoriesAsync(IReadOnlyCollection<string> categories) => Task.CompletedTask;
    }
}
