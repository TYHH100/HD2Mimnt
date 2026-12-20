using System.IO.Compression;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Infrastructure.Data;
using HD2Mimnt.Infrastructure.Deployment;
using HD2Mimnt.Infrastructure.Repositories;
using HD2Mimnt.Infrastructure.Archive;

namespace HD2Mimnt.Tests.Services;

public sealed class SameGuidImportUpdateTests : IDisposable
{
    private const string Patch = "0123456789abcdef.patch_0";
    private static readonly Guid ModGuid = new("1d9f8c4a-3b2e-4f60-9a7d-5c1e2b8f4a70");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hd2mimnt-same-guid-" + Guid.NewGuid().ToString("N"));
    private readonly HD2MimntDbContext _db;
    private readonly ModRepository _repository;
    private readonly SettingsService _settings;
    private readonly ModService _mods;
    private string Library => Path.Combine(_root, "library");

    public SameGuidImportUpdateTests()
    {
        Directory.CreateDirectory(_root);
        _db = new(Path.Combine(_root, "test.db"));
        _db.InitializeDatabaseAsync().GetAwaiter().GetResult();
        _repository = new(_db);
        _settings = new(Path.Combine(_root, "settings"));
        _mods = new(_repository, Library, new SharpCompressArchiveExtractor(), settingsService: _settings, tempDirectory: Path.Combine(_root, "temp"));
    }

    [Fact]
    public async Task SameGuidImport_UpdatesExistingModInsteadOfAddingCopy()
    {
        var first = await _mods.ImportModWithResultAsync(CreateArchive("1"));
        Assert.False(first.Updated);
        var original = (await _mods.GetModByIdAsync(first.Id))!;

        var second = await _mods.ImportModWithResultAsync(CreateArchive("2"));

        Assert.Equal(first.Id, second.Id);
        Assert.True(second.Updated);
        var updated = (await _mods.GetModByIdAsync(first.Id))!;
        // 本地模组版本由管理器递增维护，不再直接采用新包 manifest 版本。
        Assert.Equal("1.1.0", updated.Version);
        Assert.Equal("content-2", await File.ReadAllTextAsync(Path.Combine(updated.Path, Patch)));
        Assert.False(Directory.Exists(original.Path));
        Assert.Single(await _repository.GetAllAsync());
    }

    [Fact]
    public async Task SameGuidImport_IdenticalContent_IsNoOpInsteadOfDuplicateError()
    {
        var id = await _mods.ImportModAsync(CreateArchive("1"));
        var original = (await _mods.GetModByIdAsync(id))!;

        var second = await _mods.ImportModAsync(CreateArchive("1"));

        Assert.Equal(id, second);
        var unchanged = (await _mods.GetModByIdAsync(id))!;
        Assert.Equal(original.Path, unchanged.Path);
        Assert.Single(await _repository.GetAllAsync());
    }

    [Fact]
    public async Task SwitchOff_ImportsSameGuidAsIndependentMod()
    {
        await _settings.SetSettingAsync(SettingKeys.UpdateSameGuidOnImport, false);
        var first = await _mods.ImportModAsync(CreateArchive("1"));

        var second = await _mods.ImportModAsync(CreateArchive("2"));

        Assert.NotEqual(first, second);
        var mods = (await _repository.GetAllAsync()).ToList();
        Assert.Equal(2, mods.Count);
        Assert.Contains(mods, mod => mod.Id == first && mod.Version == "1");
        Assert.Contains(mods, mod => mod.Id == second && mod.Version == "2");
    }

    [Fact]
    public async Task SameGuidImport_KeepVersions_RetainsPreviousVersion()
    {
        await _settings.SetSettingAsync(SettingKeys.KeepModVersions, true);
        var id = await _mods.ImportModAsync(CreateArchive("1"));
        var original = (await _mods.GetModByIdAsync(id))!;

        await _mods.ImportModAsync(CreateArchive("2"));

        var saved = Assert.Single(await _mods.GetLocalVersionsAsync(id));
        Assert.Equal("1", saved.Content.Version);
        Assert.Equal(original.Path, saved.Content.Path);
        Assert.True(Directory.Exists(saved.Content.Path));
        Assert.Equal("1.1.0", (await _mods.GetModByIdAsync(id))!.Version);
    }

    [Fact]
    public async Task SameGuidImport_DeployedDependencyMod_WithLoadersUnlocked_ShouldReconcileDeployment()
    {
        var gameRoot = Path.Combine(_root, "game");
        Directory.CreateDirectory(Path.Combine(gameRoot, "data"));
        await _settings.SetSettingsAsync(new Dictionary<string, object>
        {
            [SettingKeys.GamePath] = gameRoot,
            [SettingKeys.ProfilesLockLoaders] = false
        });
        var profiles = new ProfileRepository(_db);
        var deployments = new DeploymentRepository(_db);
        var deploymentService = new DeploymentService(profiles, _repository, deployments,
            new IDeploymentMethod[] { new CopyDeploymentMethod() }, settingsService: _settings);
        var profileService = new ProfileService(profiles, _repository, _settings, deployments);
        var mods = new ModService(_repository, Library, new SharpCompressArchiveExtractor(),
            deploymentService: deploymentService, tempDirectory: Path.Combine(_root, "temp"),
            settingsService: _settings, profileService: profileService);

        var first = await mods.ImportModWithResultAsync(CreateArchive("1", requiresLoader: true));
        var profile = new Profile { Id = Guid.NewGuid(), Name = "Deployed" };
        await profiles.AddAsync(profile);
        await profileService.AddModToProfileAsync(profile.Id, first.Id);
        var deployed = await deploymentService.DeployProfileAsync(profile.Id, DeploymentMethod.Copy,
            DeploymentOrder.TopToBottom, gameRoot);
        Assert.Equal(DeploymentStatus.Completed, deployed.Status);
        Assert.Equal("content-1", await File.ReadAllTextAsync(Path.Combine(gameRoot, "data", Patch)));

        var second = await mods.ImportModWithResultAsync(CreateArchive("2", requiresLoader: true));

        Assert.True(second.Updated);
        Assert.False(second.DeploymentIsWarning);
        Assert.Contains("已自动增量部署：新增 0、更新 1、移动 0、删除 0 个文件。", second.DeploymentMessage);
        Assert.Equal("content-2", await File.ReadAllTextAsync(Path.Combine(gameRoot, "data", Patch)));
        Assert.Contains(await deployments.GetByModIdAsync(first.Id), record => record.ModVersion == "1.1.0");
    }

    private string CreateArchive(string version, bool requiresLoader = false)
    {
        var path = Path.Combine(_root, "same-guid-" + version + "-" + Guid.NewGuid().ToString("N") + ".zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open()))
            writer.Write("{\"Guid\":\"" + ModGuid + "\",\"Name\":\"Same mod\",\"Version\":\"" + version
                + "\",\"Author\":\"Author\"" + (requiresLoader ? ",\"requires\":{\"shared_loader_api\":1}" : "") + "}");
        using (var writer = new StreamWriter(zip.CreateEntry(Patch).Open())) writer.Write("content-" + version);
        return path;
    }

    public void Dispose() { _db.Dispose(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
