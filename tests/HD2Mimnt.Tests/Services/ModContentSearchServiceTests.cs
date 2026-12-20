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

public sealed class ModContentSearchServiceTests : IDisposable
{
    private const ulong Resource = 0x567ae0c1deadbeef;
    private const ulong Texture = PatchResourceTypeIds.Texture;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"HD2MimntContentSearch-{Guid.NewGuid():N}");
    private readonly HD2MimntDbContext _db;
    private readonly ModContentIndexRepository _indexRepository;
    private readonly SettingsService _settings;
    private readonly Profile _profile = new() { Id = Guid.NewGuid(), Name = "测试配置" };
    private readonly List<Mod> _mods = new();
    private Profile? _activeProfile;
    private readonly Mock<IModRepository> _modRepository = new();
    private readonly Mock<IProfileRepository> _profileRepository = new();

    public ModContentSearchServiceTests()
    {
        Directory.CreateDirectory(_root);
        _db = new HD2MimntDbContext(Path.Combine(_root, "test.db"));
        _db.InitializeDatabaseAsync().Wait();
        _indexRepository = new ModContentIndexRepository(_db);
        _settings = new SettingsService(_root);
        _activeProfile = _profile;
        _modRepository.Setup(repository => repository.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _mods.ToList());
        _modRepository.Setup(repository => repository.GetByIdsAsync(It.IsAny<IEnumerable<Guid>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Guid> ids, CancellationToken _) => _mods.Where(mod => ids.Contains(mod.Id)).ToList());
        _profileRepository.Setup(repository => repository.GetByIdAsync(_profile.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _activeProfile);
        _profileRepository.Setup(repository => repository.GetActiveProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _activeProfile);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private ModContentSearchService CreateService()
        => new(_modRepository.Object, _indexRepository, _profileRepository.Object, _settings);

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
        command.CommandText = "INSERT INTO Mods (Id, Name, Version, Path, ImportedAt, ModifiedAt) VALUES ($id, $name, '1.0.0', $path, $now, $now)";
        command.Parameters.AddWithValue("$id", mod.Id.ToString());
        command.Parameters.AddWithValue("$name", mod.Name);
        command.Parameters.AddWithValue("$path", mod.Path);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
        return mod;
    }

    private async Task DeleteModRowAsync(Mod mod)
    {
        _mods.Remove(mod);
        using var connection = await _db.OpenConnectionAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Mods WHERE Id = $id";
        command.Parameters.AddWithValue("$id", mod.Id.ToString());
        await command.ExecuteNonQueryAsync();
    }

    private void AddToProfile(Mod mod, int order, bool enabled = true)
        => _profile.Mods.Add(new ProfileMod
        {
            ProfileId = _profile.Id,
            ModId = mod.Id,
            Order = order,
            Enabled = enabled
        });

    [Fact]
    public async Task EnsureIndexed_BuildsIncrementallyAndPrunesDeletedMods()
    {
        var mod = await AddModAsync("alpha");
        WritePatch(Path.Combine(mod.Path, "aaaaaaaaaaaaaaaa.patch_0"), (Resource, Texture));
        File.WriteAllText(Path.Combine(mod.Path, "readme.txt"), "hello");
        Directory.CreateDirectory(Path.Combine(mod.Path, "LuaExtracted"));
        File.WriteAllText(Path.Combine(mod.Path, "LuaExtracted", "derived.lua"), "return 1");
        var service = CreateService();

        Assert.Equal(1, await service.EnsureIndexedAsync());
        Assert.Equal(0, await service.EnsureIndexedAsync());

        var state = Assert.Single(await _indexRepository.GetAllStatesAsync()).Value;
        Assert.Equal(mod.Id, state.ModId);
        Assert.NotEmpty(state.Stamp);
        Assert.Null(state.Warning);
        var resource = Assert.Single(await _indexRepository.FindByResourceIdPrefixAsync("567ae0c1"));
        Assert.Equal(mod.Id, resource.ModId);
        Assert.Equal("aaaaaaaaaaaaaaaa.patch_0", resource.RelativePath);
        Assert.Equal(Texture.ToString("x16"), resource.TypeId);
        Assert.Equal("readme.txt", Assert.Single(await _indexRepository.FindByPathFragmentAsync(".txt")).RelativePath);
        Assert.Empty(await _indexRepository.FindByPathFragmentAsync("derived.lua"));

        // 内容变化后需要显式失效；目录内容戳变化才重扫。
        File.WriteAllText(Path.Combine(mod.Path, "readme.txt"), "changed content");
        service.Invalidate();
        Assert.Equal(1, await service.EnsureIndexedAsync());
        Assert.Equal(0, await service.EnsureIndexedAsync());

        // 模组删除后仓储读取时清理孤儿条目与状态。
        await DeleteModRowAsync(mod);
        service.Invalidate();
        Assert.Equal(0, await service.EnsureIndexedAsync());
        Assert.Empty(await _indexRepository.GetAllStatesAsync());
        Assert.Empty(await _indexRepository.FindByResourceIdPrefixAsync("567ae0c1"));
        Assert.Empty(await _indexRepository.FindByPathFragmentAsync("readme.txt"));
    }

    [Fact]
    public async Task EnsureIndexed_PersistsCorruptPatchWarningWithoutFailing()
    {
        var mod = await AddModAsync("broken");
        File.WriteAllText(Path.Combine(mod.Path, "bbbbbbbbbbbbbbbb.patch_0"), "broken");
        File.WriteAllText(Path.Combine(mod.Path, "notes.txt"), "hello");
        var service = CreateService();

        Assert.Equal(1, await service.EnsureIndexedAsync());

        var state = (await _indexRepository.GetAllStatesAsync())[mod.Id];
        Assert.NotNull(state.Warning);
        Assert.Contains("bbbbbbbbbbbbbbbb.patch_0", state.Warning);
        Assert.Equal("notes.txt", Assert.Single(await _indexRepository.FindByPathFragmentAsync("notes")).RelativePath);
    }

    [Fact]
    public async Task EnsureIndexed_CancelledCall_RetriesPendingWork()
    {
        var mod = await AddModAsync("cancel");
        File.WriteAllText(Path.Combine(mod.Path, "a.txt"), "x");
        var service = CreateService();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.EnsureIndexedAsync(cts.Token));
        Assert.Equal(1, await service.EnsureIndexedAsync());
    }

    [Fact]
    public async Task Search_ResourcePrefix_ComputesEffectiveOverriddenAndProfileStates()
    {
        var alpha = await AddModAsync("alpha");
        var beta = await AddModAsync("beta");
        WritePatch(Path.Combine(alpha.Path, "aaaaaaaaaaaaaaaa.patch_0"), (Resource, Texture));
        WritePatch(Path.Combine(beta.Path, "bbbbbbbbbbbbbbbb.patch_0"), (Resource, Texture));
        AddToProfile(alpha, 0);
        AddToProfile(beta, 1);
        var service = CreateService();

        var result = await service.SearchAsync("#567ae0c1", _profile.Id, ensureIndex: true);
        Assert.True(result.Recognized);
        Assert.Equal(2, result.Hits.Count);
        var alphaHit = result.Hits.Single(hit => hit.Mod.Id == alpha.Id);
        var betaHit = result.Hits.Single(hit => hit.Mod.Id == beta.Id);
        Assert.Equal(ModContentMatchState.Overridden, alphaHit.State);
        Assert.Equal(ModContentMatchState.Effective, betaHit.State);
        Assert.Equal(1, alphaHit.MatchedCount);
        Assert.Contains("Texture", alphaHit.Sample);
        Assert.Contains("567ae0c1deadbeef", alphaHit.Sample);

        // 反向部署后顺序互换。
        await _settings.SetSettingAsync(SettingKeys.DefaultDeploymentOrder, DeploymentOrder.BottomToTop.ToString());
        var reversed = await service.SearchAsync("#567ae0c1", _profile.Id);
        Assert.Equal(ModContentMatchState.Effective, reversed.Hits.Single(hit => hit.Mod.Id == alpha.Id).State);
        Assert.Equal(ModContentMatchState.Overridden, reversed.Hits.Single(hit => hit.Mod.Id == beta.Id).State);
        await _settings.SetSettingAsync(SettingKeys.DefaultDeploymentOrder, DeploymentOrder.TopToBottom.ToString());

        // 停用后不再参与覆盖组合。
        _profile.Mods.Single(item => item.ModId == beta.Id).Enabled = false;
        var disabled = await service.SearchAsync("#567ae0c1", _profile.Id);
        Assert.Equal(ModContentMatchState.Effective, disabled.Hits.Single(hit => hit.Mod.Id == alpha.Id).State);
        Assert.Equal(ModContentMatchState.Disabled, disabled.Hits.Single(hit => hit.Mod.Id == beta.Id).State);

        // 未加入当前配置。
        _profile.Mods.RemoveAll(item => item.ModId == alpha.Id);
        var outside = await service.SearchAsync("#567ae0c1", _profile.Id);
        Assert.Equal(ModContentMatchState.NotInProfile, outside.Hits.Single(hit => hit.Mod.Id == alpha.Id).State);
        Assert.Equal(ModContentMatchState.Disabled, outside.Hits.Single(hit => hit.Mod.Id == beta.Id).State);

        // 无当前配置不做组合判定。
        _activeProfile = null;
        var unknown = await service.SearchAsync("#567ae0c1", null);
        Assert.All(unknown.Hits, hit => Assert.Equal(ModContentMatchState.Unknown, hit.State));
    }

    [Fact]
    public async Task Search_TypeNameAndPathFragment_AreDispatchedSeparately()
    {
        var mod = await AddModAsync("armor");
        WritePatch(Path.Combine(mod.Path, "aaaaaaaaaaaaaaaa.patch_0"), (Resource, Texture));
        Directory.CreateDirectory(Path.Combine(mod.Path, "data", "armor"));
        File.WriteAllText(Path.Combine(mod.Path, "data", "armor", "helmet.lua"), "return {}");
        AddToProfile(mod, 0);
        var service = CreateService();

        var byType = await service.SearchAsync("#贴图", _profile.Id, ensureIndex: true);
        Assert.True(byType.Recognized);
        var typeHit = Assert.Single(byType.Hits);
        Assert.Equal(mod.Id, typeHit.Mod.Id);
        Assert.Equal(1, typeHit.MatchedCount);
        Assert.Equal(ModContentMatchState.Effective, typeHit.State);

        var byEnglishType = await service.SearchAsync("#texture", _profile.Id);
        Assert.Equal(mod.Id, Assert.Single(byEnglishType.Hits).Mod.Id);

        var missingType = await service.SearchAsync("#nonexistenttype", _profile.Id);
        Assert.True(missingType.Recognized);
        Assert.Empty(missingType.Hits);

        var byPath = await service.SearchAsync("#armor", _profile.Id);
        Assert.True(byPath.Recognized);
        Assert.Equal(mod.Id, Assert.Single(byPath.Hits).Mod.Id);
        Assert.Equal(ModContentMatchState.Effective, Assert.Single(byPath.Hits).State);

        var byExtension = await service.SearchAsync("#.lua", _profile.Id);
        Assert.Equal(mod.Id, Assert.Single(byExtension.Hits).Mod.Id);

        Assert.False((await service.SearchAsync("armor", _profile.Id)).Recognized);
        Assert.False((await service.SearchAsync("@更新", _profile.Id)).Recognized);
        Assert.False((await service.SearchAsync("#", _profile.Id)).Recognized);
    }

    [Fact]
    public async Task Search_TypeQuery_MatchesAllModsSharingResourceType()
    {
        var alpha = await AddModAsync("alpha");
        var beta = await AddModAsync("beta");
        WritePatch(Path.Combine(alpha.Path, "aaaaaaaaaaaaaaaa.patch_0"), (Resource, Texture));
        WritePatch(Path.Combine(beta.Path, "bbbbbbbbbbbbbbbb.patch_0"), (0x1111222233334444, Texture));
        AddToProfile(alpha, 0);
        var service = CreateService();

        var result = await service.SearchAsync("#texture", _profile.Id, ensureIndex: true);

        Assert.Equal(2, result.Hits.Count);
        Assert.Equal(ModContentMatchState.Effective, result.Hits.Single(hit => hit.Mod.Id == alpha.Id).State);
        Assert.Equal(ModContentMatchState.NotInProfile, result.Hits.Single(hit => hit.Mod.Id == beta.Id).State);
    }
}

public sealed class ModContentIndexRepositoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"HD2MimntContentRepo-{Guid.NewGuid():N}");
    private readonly HD2MimntDbContext _db;
    private readonly ModContentIndexRepository _repository;

    public ModContentIndexRepositoryTests()
    {
        Directory.CreateDirectory(_root);
        _db = new HD2MimntDbContext(Path.Combine(_root, "test.db"));
        _db.InitializeDatabaseAsync().Wait();
        _repository = new ModContentIndexRepository(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Replace_QueriesByResourceTypeAndPath_AndRemovesStaleRows()
    {
        var modId = Guid.NewGuid();
        using (var connection = await _db.OpenConnectionAsync())
        {
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO Mods (Id, Name, Version, Path, ImportedAt, ModifiedAt) VALUES ($id, 'm', '1', 'p', '2026-01-01', '2026-01-01')";
            command.Parameters.AddWithValue("$id", modId.ToString());
            await command.ExecuteNonQueryAsync();
        }
        var entries = new List<ModContentEntry>
        {
            new() { ModId = modId, Kind = ModContentKind.PatchResource, TypeId = "cd4238c6a0c69e32",
                ResourceId = "567ae0c1deadbeef", RelativePath = "aaaaaaaaaaaaaaaa.patch_0" },
            new() { ModId = modId, Kind = ModContentKind.File, RelativePath = "data/armor/helmet.lua" }
        };
        await _repository.ReplaceModAsync(modId, entries, new ModContentIndexState
        {
            ModId = modId, Stamp = "stamp-1", IndexedAtUtc = DateTime.UtcNow
        });

        Assert.Equal("stamp-1", (await _repository.GetAllStatesAsync())[modId].Stamp);
        Assert.Equal("567ae0c1deadbeef",
            Assert.Single(await _repository.FindByResourceIdPrefixAsync("567a")).ResourceId);
        Assert.Equal("cd4238c6a0c69e32",
            Assert.Single(await _repository.FindByTypeIdsAsync(["cd4238c6a0c69e32"])).TypeId);
        Assert.Empty(await _repository.FindByTypeIdsAsync(["eac0b497876adedf"]));
        Assert.Equal("data/armor/helmet.lua",
            Assert.Single(await _repository.FindByPathFragmentAsync("armor")).RelativePath);

        // 同模组重建时旧行必须先删除。
        await _repository.ReplaceModAsync(modId, [entries[1]], new ModContentIndexState
        {
            ModId = modId, Stamp = "stamp-2", IndexedAtUtc = DateTime.UtcNow, Warning = "warn"
        });
        Assert.Empty(await _repository.FindByResourceIdPrefixAsync("567a"));
        var state = (await _repository.GetAllStatesAsync())[modId];
        Assert.Equal("stamp-2", state.Stamp);
        Assert.Equal("warn", state.Warning);

        // 删除模组后读取清理孤儿行。
        using (var connection = await _db.OpenConnectionAsync())
        {
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM Mods WHERE Id = $id";
            command.Parameters.AddWithValue("$id", modId.ToString());
            await command.ExecuteNonQueryAsync();
        }
        Assert.Empty(await _repository.GetAllStatesAsync());
        Assert.Empty(await _repository.FindByPathFragmentAsync("armor"));
    }
}
