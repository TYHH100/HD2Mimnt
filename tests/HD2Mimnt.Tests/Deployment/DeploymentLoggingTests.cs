using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Infrastructure.Archive;
using HD2Mimnt.Infrastructure.Data;
using HD2Mimnt.Infrastructure.Deployment;
using HD2Mimnt.Infrastructure.Repositories;
using Microsoft.Extensions.Logging;

namespace HD2Mimnt.Tests.Deployment;

/// <summary>部署与自动增量更新的日志必须能在应用日志里定位到计划、跳过原因和最终结果。</summary>
public sealed class DeploymentLoggingTests : IDisposable
{
    private const string PatchName = "0123456789abcdef.patch_7";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hd2mimnt-deploy-log-" + Guid.NewGuid().ToString("N"));
    private readonly HD2MimntDbContext _db;
    private readonly ProfileRepository _profiles;
    private readonly ModRepository _mods;
    private readonly DeploymentRepository _deployments;
    private readonly SettingsService _settings;
    private readonly RecordingLogger<DeploymentService> _deploymentLogger = new();
    private readonly DeploymentService _deploymentService;
    private readonly string _gameRoot;
    private readonly string _modRoot;

    public DeploymentLoggingTests()
    {
        Directory.CreateDirectory(_root);
        _gameRoot = Path.Combine(_root, "game");
        _modRoot = Path.Combine(_root, "mods");
        Directory.CreateDirectory(Path.Combine(_gameRoot, "data"));
        Directory.CreateDirectory(_modRoot);
        _db = new HD2MimntDbContext(Path.Combine(_root, "test.db"));
        _db.InitializeDatabaseAsync().GetAwaiter().GetResult();
        _profiles = new ProfileRepository(_db);
        _mods = new ModRepository(_db);
        _deployments = new DeploymentRepository(_db);
        _settings = new SettingsService(Path.Combine(_root, "settings"));
        _deploymentService = new DeploymentService(_profiles, _mods, _deployments,
            new IDeploymentMethod[] { new CopyDeploymentMethod() }, _deploymentLogger, _settings);
    }

    [Fact]
    public async Task DeployProfile_LogsPlanReconcileAndOutcome()
    {
        var mod = await AddModAsync("logging-mod");
        var profile = await AddProfileAsync(mod);

        var result = await _deploymentService.DeployProfileAsync(profile.Id, DeploymentMethod.Copy,
            DeploymentOrder.TopToBottom, _gameRoot);

        Assert.Equal(DeploymentStatus.Completed, result.Status);
        AssertLog("开始部署配置");
        AssertLog("部署计划已生成");
        AssertLog("对账比对完成");
        AssertLog("部署状态已登记");
        AssertLog("配置部署完成");
        AssertLog("新增=1");
    }

    [Fact]
    public async Task ReconcileAfterModUpdate_WhenNotDeployed_LogsSkipReason()
    {
        var mod = await AddModAsync("not-deployed");

        var result = await _deploymentService.ReconcileAfterModUpdateAsync(mod.Id, _gameRoot);

        Assert.Null(result);
        AssertLog("开始自动增量部署");
        AssertLog("跳过自动增量部署：当前安装没有该模组的部署记录");
    }

    [Fact]
    public async Task ReconcileAfterModUpdate_WhenModDisabled_LogsSkipReason()
    {
        var mod = await AddModAsync("disabled-mod");
        var profile = await AddProfileAsync(mod);
        await _deploymentService.DeployProfileAsync(profile.Id, DeploymentMethod.Copy,
            DeploymentOrder.TopToBottom, _gameRoot);
        await new ProfileService(_profiles, _mods).SetModEnabledAsync(profile.Id, mod.Id, false);

        var result = await _deploymentService.ReconcileAfterModUpdateAsync(mod.Id, _gameRoot);

        Assert.Null(result);
        AssertLog("跳过自动增量部署：模组在已部署配置中未启用或已移除");
    }

    [Fact]
    public async Task ReconcileAfterModUpdate_WhenContentChanged_LogsPlanAndOutcome()
    {
        var mod = await AddModAsync("updated-mod");
        var profile = await AddProfileAsync(mod);
        await _deploymentService.DeployProfileAsync(profile.Id, DeploymentMethod.Copy,
            DeploymentOrder.TopToBottom, _gameRoot);
        await File.WriteAllTextAsync(Path.Combine(mod.Path, PatchName), "updated-content");

        var result = await _deploymentService.ReconcileAfterModUpdateAsync(mod.Id, _gameRoot);

        Assert.NotNull(result);
        Assert.Equal(DeploymentStatus.Completed, result!.Status);
        AssertLog("自动增量部署计划已生成");
        AssertLog("自动增量部署完成");
        AssertLog("更新=1");
        Assert.Contains("updated-content", await File.ReadAllTextAsync(
            Path.Combine(_gameRoot, "data", "0123456789abcdef.patch_0")));
    }

    [Fact]
    public async Task SameGuidImportUpdate_LogsCommitAndAutoIncrementalDeployment()
    {
        var modLogger = new RecordingLogger<ModService>();
        var deploymentLogger = new RecordingLogger<DeploymentService>();
        await _settings.SetSettingAsync(SettingKeys.GamePath, _gameRoot);
        var deploymentService = new DeploymentService(_profiles, _mods, _deployments,
            new IDeploymentMethod[] { new CopyDeploymentMethod() }, deploymentLogger, _settings);
        var profileService = new ProfileService(_profiles, _mods, _settings, _deployments);
        var library = Path.Combine(_root, "library");
        var mods = new ModService(_mods, library, new SharpCompressArchiveExtractor(),
            logger: modLogger, deploymentService: deploymentService,
            tempDirectory: Path.Combine(_root, "temp"), settingsService: _settings, profileService: profileService);

        var first = await mods.ImportModWithResultAsync(CreateArchive("1"));
        var profile = await AddProfileAsync((await _mods.GetByIdAsync(first.Id))!);
        var deployed = await deploymentService.DeployProfileAsync(profile.Id, DeploymentMethod.Copy,
            DeploymentOrder.TopToBottom, _gameRoot);
        Assert.Equal(DeploymentStatus.Completed, deployed.Status);

        var second = await mods.ImportModWithResultAsync(CreateArchive("2"));

        Assert.True(second.Updated);
        Assert.Contains(modLogger.Entries, entry => entry.Message.Contains("模组更新已提交"));
        Assert.Contains(modLogger.Entries, entry => entry.Message.Contains("模组更新后开始自动增量部署"));
        Assert.Contains(modLogger.Entries, entry => entry.Message.Contains("模组更新后的自动增量部署完成"));
        Assert.Contains(deploymentLogger.Entries, entry => entry.Message.Contains("自动增量部署完成"));
        Assert.Equal("content-2", await File.ReadAllTextAsync(
            Path.Combine(_gameRoot, "data", "0123456789abcdef.patch_0")));
    }

    private void AssertLog(string expected)
        => Assert.Contains(_deploymentLogger.Entries, entry => entry.Message.Contains(expected, StringComparison.Ordinal));

    private async Task<Mod> AddModAsync(string name)
    {
        var path = Path.Combine(_modRoot, name);
        Directory.CreateDirectory(path);
        await File.WriteAllTextAsync(Path.Combine(path, PatchName), "content-1");
        var mod = new Mod { Id = Guid.NewGuid(), Name = name, Version = "1.0.0", Path = path };
        await _mods.AddAsync(mod);
        return mod;
    }

    private async Task<Profile> AddProfileAsync(Mod mod)
    {
        var profile = new Profile { Id = Guid.NewGuid(), Name = "Logging profile" };
        await _profiles.AddAsync(profile);
        await new ProfileService(_profiles, _mods).AddModToProfileAsync(profile.Id, mod.Id);
        return profile;
    }

    private string CreateArchive(string version)
    {
        var path = Path.Combine(_root, "same-guid-" + version + "-" + Guid.NewGuid().ToString("N") + ".zip");
        using var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
        using (var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open()))
            writer.Write("{\"Guid\":\"1d9f8c4a-3b2e-4f60-9a7d-5c1e2b8f4a70\",\"Name\":\"Same mod\",\"Version\":\""
                + version + "\",\"Author\":\"Author\"}");
        using (var writer = new StreamWriter(zip.CreateEntry(PatchName).Open()))
            writer.Write("content-" + version);
        return path;
    }

    public void Dispose()
    {
        _db.Dispose();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}
