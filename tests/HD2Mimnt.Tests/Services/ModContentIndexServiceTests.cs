using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Analysis;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.ModelPreview;
using HD2Mimnt.Infrastructure.Data;
using HD2Mimnt.Infrastructure.Repositories;
using Moq;
using static HD2Mimnt.Tests.Analysis.ModContentScannerTests;

namespace HD2Mimnt.Tests.Services;

public sealed class ModContentIndexServiceTests : IDisposable
{
    private const ulong Unit = 0xe0a48d0be9a7453f;
    private const ulong Texture = PatchResourceTypeIds.Texture;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"HD2MimntUnifiedIndex-{Guid.NewGuid():N}");
    private readonly HD2MimntDbContext _db;
    private readonly ModContentIndexRepository _indexRepository;
    private readonly SettingsService _settings;
    private readonly Mock<IModRepository> _modRepository = new();
    private readonly List<Mod> _mods = [];

    public ModContentIndexServiceTests()
    {
        Directory.CreateDirectory(_root);
        _db = new HD2MimntDbContext(Path.Combine(_root, "test.db"));
        _db.InitializeDatabaseAsync().Wait();
        _indexRepository = new ModContentIndexRepository(_db);
        _settings = new SettingsService(_root);
        _modRepository.Setup(repository => repository.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _mods.ToList());
        _modRepository.Setup(repository => repository.GetByIdsAsync(It.IsAny<IEnumerable<Guid>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Guid> ids, CancellationToken _) => _mods.Where(mod => ids.Contains(mod.Id)).ToList());
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private ModContentIndexService CreateService() => new(_modRepository.Object, _indexRepository);

    private async Task<Mod> AddModAsync(string name)
    {
        var mod = new Mod
        {
            Id = Guid.NewGuid(),
            Name = name,
            Path = Path.Combine(_root, "mods", name),
            BslRole = BslModRole.None,
            BslDetectionVersion = BslModDetector.DetectionVersion
        };
        Directory.CreateDirectory(mod.Path);
        _mods.Add(mod);
        using var connection = await _db.OpenConnectionAsync();
        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO Mods (Id, Name, Version, Path, ImportedAt, ModifiedAt) VALUES ($id, $name, '1.0.0', $path, $now, $now)";
        command.Parameters.AddWithValue("$id", mod.Id.ToString());
        command.Parameters.AddWithValue("$name", mod.Name);
        command.Parameters.AddWithValue("$path", mod.Path);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
        return mod;
    }

    [Fact]
    public async Task EnsureIndexedAsync_ReusesDatabaseAcrossInstances_ReadsPatchFromDatabase()
    {
        var mod = await AddModAsync("alpha");
        var relative = "aaaaaaaaaaaaaaaa.patch_0";
        var path = Path.Combine(mod.Path, relative);
        WritePatch(path, (0x1111222233334444UL, Texture), (0x5555666677778888UL, Unit));
        var expected = PatchResourceIndexReader.Read(path);

        Assert.Equal(1, await CreateService().EnsureIndexedAsync());
        // 新服务实例模拟重启：目录戳与补丁文件戳均命中数据库，不再解析 TOC。
        var restarted = CreateService();
        Assert.Equal(0, await restarted.EnsureIndexedAsync());
        var read = await restarted.ReadPatchResourcesAsync(mod.Id, relative, path);
        Assert.True(read.FromDatabase);
        Assert.Equal(expected.Count, read.Entries.Count);
        for (var index = 0; index < expected.Count; index++)
        {
            Assert.Equal(expected[index].ResourceId, read.Entries[index].ResourceId);
            Assert.Equal(expected[index].TypeId, read.Entries[index].TypeId);
            Assert.Equal(expected[index].DataSize, read.Entries[index].DataSize);
            Assert.Equal(expected[index].DataOffset, read.Entries[index].DataOffset);
            Assert.Equal(expected[index].UnitVersion, read.Entries[index].UnitVersion);
        }
        var row = Assert.Single(await _indexRepository.FindByResourceIdPrefixAsync("11112222"));
        Assert.Equal(48u, row.DataSize);
        Assert.Equal(expected[0].DataOffset, row.DataOffset);
    }

    [Fact]
    public async Task EnsureIndexedAsync_ChangedOrRemovedPatch_RescansOnlyAffectedFile()
    {
        var mod = await AddModAsync("beta");
        var unchanged = "aaaaaaaaaaaaaaaa.patch_0";
        var changed = "bbbbbbbbbbbbbbbb.patch_0";
        WritePatch(Path.Combine(mod.Path, unchanged), (0xaaaa000000000001UL, Texture));
        WritePatch(Path.Combine(mod.Path, changed), (0xaaaa000000000002UL, Texture));
        var first = CreateService();
        Assert.Equal(1, await first.EnsureIndexedAsync());

        var changedPath = Path.Combine(mod.Path, changed);
        var timestamp = File.GetLastWriteTimeUtc(changedPath);
        WritePatch(changedPath, (0xaaaa000000000002UL, Texture), (0xaaaa000000000003UL, Texture));
        File.SetLastWriteTimeUtc(changedPath, timestamp.AddSeconds(2));
        first.Invalidate(mod.Id);
        Assert.Equal(1, await first.EnsureIndexedAsync());
        Assert.Equal(2, (await first.ReadPatchResourcesAsync(mod.Id, changed, changedPath)).Entries.Count);

        File.Delete(changedPath);
        first.Invalidate(mod.Id);
        Assert.Equal(1, await first.EnsureIndexedAsync());
        var states = await _indexRepository.GetPatchFileStatesAsync();
        Assert.False(states.ContainsKey((mod.Id, changed)));
        Assert.True(states.ContainsKey((mod.Id, unchanged)));
        Assert.Single((await first.ReadPatchResourcesAsync(mod.Id, unchanged,
            Path.Combine(mod.Path, unchanged))).Entries);
    }

    [Fact]
    public async Task ConflictDetectionService_WithSharedIndex_ReadsFromDatabaseOnRestart()
    {
        var profiles = new Mock<IProfileRepository>();
        var profile = new Profile { Id = Guid.NewGuid(), Name = "测试配置" };
        var mod = await AddModAsync("gamma");
        profile.Mods.Add(new ProfileMod { ModId = mod.Id, Enabled = true, Order = 0 });
        profiles.Setup(repo => repo.GetByIdAsync(profile.Id, It.IsAny<CancellationToken>())).ReturnsAsync(profile);
        var relative = "cccccccccccccccc.patch_0";
        WritePatch(Path.Combine(mod.Path, relative), (0x9999000000000001UL, Texture));

        await _settings.SetSettingAsync(SettingKeys.ResourceRelationshipsEnabled, true);
        var first = new ConflictDetectionService(profiles.Object, _modRepository.Object,
            _settings, CreateService());
        var initial = await first.ScanProfileAsync(profile.Id);
        Assert.Equal(0, initial.CachedPatchCount);
        Assert.Equal(1, initial.ScannedPatchCount);

        var restarted = new ConflictDetectionService(profiles.Object, _modRepository.Object,
            _settings, CreateService());
        var cached = await restarted.ScanProfileAsync(profile.Id);
        Assert.Equal(1, cached.CachedPatchCount);
        Assert.Equal(1, cached.ScannedResourceCount);
    }

    [Fact]
    public async Task ConflictDetectionService_WithExperimentOff_DoesNotWritePersistentIndex()
    {
        var profiles = new Mock<IProfileRepository>();
        var profile = new Profile { Id = Guid.NewGuid(), Name = "测试配置" };
        var mod = await AddModAsync("delta");
        profile.Mods.Add(new ProfileMod { ModId = mod.Id, Enabled = true, Order = 0 });
        profiles.Setup(repo => repo.GetByIdAsync(profile.Id, It.IsAny<CancellationToken>())).ReturnsAsync(profile);
        WritePatch(Path.Combine(mod.Path, "dddddddddddddddd.patch_0"), (0x8888000000000001UL, Texture));

        Assert.False(_settings.IsResourceRelationshipsEnabled);
        var scanner = new ConflictDetectionService(profiles.Object, _modRepository.Object,
            _settings, CreateService());
        var result = await scanner.ScanProfileAsync(profile.Id);
        Assert.Equal(0, result.CachedPatchCount);
        Assert.Equal(1, result.ScannedPatchCount);
        Assert.Empty(await _indexRepository.GetPatchFileStatesAsync());
    }
}
