using System.Text.Json;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.IPC;
using HD2Mimnt.PluginSDK;
using Moq;
using Xunit;

namespace HD2Mimnt.Tests.Services;

/// <summary>
/// 插件只读数据代理：权限校验、DTO 映射（不泄露宿主路径）、搜索分页、文件/资源清单、
/// 归档读取的越界与截断保护、资源类型目录与部署只读查询。
/// </summary>
public class PluginDataBrokerTests : IDisposable
{
    private const string PluginId = "test.data.plugin";
    private readonly Mock<IPluginPermissionChecker> _checker = new();
    private readonly Mock<IModRepository> _modRepo = new();
    private readonly Mock<IProfileRepository> _profileRepo = new();
    private readonly Mock<IDeploymentRepository> _deploymentRepo = new();
    private readonly Mock<IModContentIndexRepository> _contentIndexRepo = new();
    private readonly Mock<ICompatibilityResultStore> _compatibilityStore = new();
    private readonly PluginDataBroker _broker;
    private readonly string _tempRoot;

    public PluginDataBrokerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "hd2mimnt-plugin-data-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);

        _broker = new PluginDataBroker(
            _checker.Object,
            _modRepo.Object,
            _profileRepo.Object,
            _deploymentRepo.Object,
            _contentIndexRepo.Object,
            compatibilityStore: _compatibilityStore.Object);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static JsonElement Parse(string? json)
    {
        Assert.False(string.IsNullOrWhiteSpace(json));
        using var document = JsonDocument.Parse(json!);
        return document.RootElement.Clone();
    }

    [Fact]
    public async Task Handle_WithoutPermission_ReturnsPermissionError()
    {
        _checker.Setup(c => c.CheckAsync(PluginId, "mods.read", It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var outcome = await _broker.HandleAsync(PluginDataCapabilities.Mods, PluginDataOperations.GetAllMods, null, PluginId);

        Assert.False(outcome.Success);
        Assert.Contains("mods.read", outcome.Error);
        _modRepo.Verify(r => r.GetAllAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetMod_WithPermission_ReturnsDtoWithoutHostPath()
    {
        _checker.Setup(c => c.CheckAsync(PluginId, "mods.read", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var modId = Guid.NewGuid();
        _modRepo.Setup(r => r.GetByIdAsync(modId, It.IsAny<CancellationToken>())).ReturnsAsync(new Mod
        {
            Id = modId,
            Name = "示例模组",
            Version = "1.2.3",
            Author = "作者",
            Category = ModCategory.Armor,
            Tags = new List<string> { "tag1" },
            UserTags = new List<string> { "tag1", "自建" },
            Path = @"C:\secret\mods\location",
            Size = 2048,
            ImportedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)
        });

        var outcome = await _broker.HandleAsync(PluginDataCapabilities.Mods, PluginDataOperations.GetMod,
            JsonSerializer.Serialize(new PluginDataIdPayload { Id = modId }, PluginDataJson.Options), PluginId);

        Assert.True(outcome.Success, outcome.Error);
        var root = Parse(outcome.ResultJson);
        Assert.Equal(modId.ToString(), root.GetProperty("id").GetString());
        Assert.Equal("示例模组", root.GetProperty("name").GetString());
        Assert.Equal(string.Empty, root.GetProperty("sourcePath").GetString());
        Assert.Equal(2, root.GetProperty("tags").GetArrayLength());
    }

    [Fact]
    public async Task SearchMods_FiltersAndPaginates()
    {
        _checker.Setup(c => c.CheckAsync(PluginId, "mods.read", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _modRepo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<Mod>
        {
            new() { Id = Guid.NewGuid(), Name = "Armor Pack", Description = "body armor" },
            new() { Id = Guid.NewGuid(), Name = "Weapon Pack", Description = "guns" },
            new() { Id = Guid.NewGuid(), Name = "Armor Lite", Description = "light" }
        });

        var outcome = await _broker.HandleAsync(PluginDataCapabilities.Mods, PluginDataOperations.SearchMods,
            JsonSerializer.Serialize(new PluginDataSearchPayload { Query = "armor", Skip = 0, Take = 1 }, PluginDataJson.Options),
            PluginId);

        Assert.True(outcome.Success, outcome.Error);
        var root = Parse(outcome.ResultJson);
        Assert.Equal(2, root.GetProperty("total").GetInt32());
        Assert.Equal(0, root.GetProperty("skip").GetInt32());
        Assert.Equal(1, root.GetProperty("take").GetInt32());
        var items = root.GetProperty("items");
        Assert.Equal(1, items.GetArrayLength());
        Assert.Equal("Armor Lite", items[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task GetModFiles_ListsRelativePathsOnly()
    {
        _checker.Setup(c => c.CheckAsync(PluginId, "mods.files.read", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var modDir = Path.Combine(_tempRoot, "mod");
        Directory.CreateDirectory(Path.Combine(modDir, "sub"));
        await File.WriteAllTextAsync(Path.Combine(modDir, "a.txt"), "hello");
        await File.WriteAllTextAsync(Path.Combine(modDir, "sub", "b.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "outside.txt"), "secret");

        var modId = Guid.NewGuid();
        _modRepo.Setup(r => r.GetByIdAsync(modId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Mod { Id = modId, Name = "Files", Path = modDir });

        var outcome = await _broker.HandleAsync(PluginDataCapabilities.Mods, PluginDataOperations.GetModFiles,
            JsonSerializer.Serialize(new PluginDataModIdPayload { ModId = modId }, PluginDataJson.Options), PluginId);

        Assert.True(outcome.Success, outcome.Error);
        var root = Parse(outcome.ResultJson);
        Assert.Equal(2, root.GetArrayLength());
        var paths = root.EnumerateArray().Select(e => e.GetProperty("relativePath").GetString()).ToList();
        Assert.Equal(new[] { "a.txt", "sub/b.json" }, paths);
        Assert.DoesNotContain(paths, path => path!.Contains("secret", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetModResources_MapsTypeCatalogFromContentIndex()
    {
        _checker.Setup(c => c.CheckAsync(PluginId, "mods.resources.read", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var modId = Guid.NewGuid();
        _modRepo.Setup(r => r.GetByIdAsync(modId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Mod { Id = modId, Name = "Resources" });
        _contentIndexRepo.Setup(r => r.GetByModAsync(modId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ModContentEntry>
            {
                new()
                {
                    ModId = modId, Kind = ModContentKind.PatchResource,
                    TypeId = "cd4238c6a0c69e32", ResourceId = "0000000000000001",
                    RelativePath = "data.patch_0", DataSize = 10, StreamSize = 2, GpuSize = 3, DataOffset = 4
                },
                new() { ModId = modId, Kind = ModContentKind.File, RelativePath = "readme.txt" }
            });

        var outcome = await _broker.HandleAsync(PluginDataCapabilities.Mods, PluginDataOperations.GetModResources,
            JsonSerializer.Serialize(new PluginDataModIdPayload { ModId = modId }, PluginDataJson.Options), PluginId);

        Assert.True(outcome.Success, outcome.Error);
        var root = Parse(outcome.ResultJson);
        Assert.Equal(1, root.GetArrayLength());
        Assert.Equal("cd4238c6a0c69e32", root[0].GetProperty("typeId").GetString());
        Assert.Equal("texture", root[0].GetProperty("typeName").GetString());
        Assert.Equal("纹理", root[0].GetProperty("displayName").GetString());
        Assert.Equal(10u, root[0].GetProperty("dataSize").GetUInt32());
    }

    [Fact]
    public async Task ReadFile_RejectsTraversalAndTruncates()
    {
        _checker.Setup(c => c.CheckAsync(PluginId, "mods.files.read", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var modDir = Path.Combine(_tempRoot, "mod");
        Directory.CreateDirectory(modDir);
        await File.WriteAllTextAsync(Path.Combine(modDir, "a.txt"), "hello world");
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "secret.txt"), "top secret");
        var modId = Guid.NewGuid();
        _modRepo.Setup(r => r.GetByIdAsync(modId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Mod { Id = modId, Name = "Read", Path = modDir });

        var traversal = await _broker.HandleAsync(PluginDataCapabilities.Archive, PluginDataOperations.ReadFile,
            JsonSerializer.Serialize(new PluginDataReadFilePayload { ModId = modId, RelativePath = "../secret.txt" }, PluginDataJson.Options),
            PluginId);
        Assert.True(traversal.Success, traversal.Error);
        Assert.Equal("null", traversal.ResultJson);

        var truncated = await _broker.HandleAsync(PluginDataCapabilities.Archive, PluginDataOperations.ReadFile,
            JsonSerializer.Serialize(new PluginDataReadFilePayload { ModId = modId, RelativePath = "a.txt", MaxBytes = 4 }, PluginDataJson.Options),
            PluginId);
        Assert.True(truncated.Success, truncated.Error);
        var root = Parse(truncated.ResultJson);
        Assert.True(root.GetProperty("isTruncated").GetBoolean());
        Assert.False(root.GetProperty("isBinary").GetBoolean());
        Assert.Equal(4, root.GetProperty("returnedBytes").GetInt32());
        Assert.Equal("hell", root.GetProperty("text").GetString());
        Assert.Equal(11, root.GetProperty("size").GetInt64());
    }

    [Fact]
    public async Task ReadFile_BinaryContentReturnsBase64()
    {
        _checker.Setup(c => c.CheckAsync(PluginId, "mods.files.read", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var modDir = Path.Combine(_tempRoot, "mod");
        Directory.CreateDirectory(modDir);
        await File.WriteAllBytesAsync(Path.Combine(modDir, "bin.dat"), new byte[] { 0, 1, 2, 3 });
        var modId = Guid.NewGuid();
        _modRepo.Setup(r => r.GetByIdAsync(modId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Mod { Id = modId, Name = "Binary", Path = modDir });

        var outcome = await _broker.HandleAsync(PluginDataCapabilities.Archive, PluginDataOperations.ReadFile,
            JsonSerializer.Serialize(new PluginDataReadFilePayload { ModId = modId, RelativePath = "bin.dat" }, PluginDataJson.Options),
            PluginId);

        Assert.True(outcome.Success, outcome.Error);
        var root = Parse(outcome.ResultJson);
        Assert.True(root.GetProperty("isBinary").GetBoolean());
        Assert.Equal(Convert.ToBase64String(new byte[] { 0, 1, 2, 3 }), root.GetProperty("base64").GetString());
    }

    [Fact]
    public async Task GetResourceType_DoesNotRequireReadPermission()
    {
        _checker.Setup(c => c.CheckAsync(PluginId, "mods.read", It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var outcome = await _broker.HandleAsync(PluginDataCapabilities.Archive, PluginDataOperations.GetResourceType,
            JsonSerializer.Serialize(new PluginDataResourceTypePayload { TypeId = 0xcd4238c6a0c69e32UL }, PluginDataJson.Options),
            PluginId);

        Assert.True(outcome.Success, outcome.Error);
        var root = Parse(outcome.ResultJson);
        Assert.Equal("texture", root.GetProperty("name").GetString());
        Assert.Equal("纹理", root.GetProperty("displayName").GetString());
        _checker.Verify(c => c.CheckAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CompareMods_ReportsAddedRemovedAndChangedByPathAndSize()
    {
        _checker.Setup(c => c.CheckAsync(PluginId, "mods.files.read", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var leftDir = Path.Combine(_tempRoot, "left");
        var rightDir = Path.Combine(_tempRoot, "right");
        Directory.CreateDirectory(leftDir);
        Directory.CreateDirectory(rightDir);
        await File.WriteAllTextAsync(Path.Combine(leftDir, "same.txt"), "1234");
        await File.WriteAllTextAsync(Path.Combine(leftDir, "changed.txt"), "aa");
        await File.WriteAllTextAsync(Path.Combine(leftDir, "removed.txt"), "x");
        await File.WriteAllTextAsync(Path.Combine(rightDir, "same.txt"), "1234");
        await File.WriteAllTextAsync(Path.Combine(rightDir, "changed.txt"), "aaaa");
        await File.WriteAllTextAsync(Path.Combine(rightDir, "added.txt"), "y");

        var leftId = Guid.NewGuid();
        var rightId = Guid.NewGuid();
        _modRepo.Setup(r => r.GetByIdAsync(leftId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Mod { Id = leftId, Name = "Left", Path = leftDir });
        _modRepo.Setup(r => r.GetByIdAsync(rightId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Mod { Id = rightId, Name = "Right", Path = rightDir });

        var outcome = await _broker.HandleAsync(PluginDataCapabilities.Archive, PluginDataOperations.CompareMods,
            JsonSerializer.Serialize(new PluginDataComparePayload { LeftModId = leftId, RightModId = rightId }, PluginDataJson.Options),
            PluginId);

        Assert.True(outcome.Success, outcome.Error);
        var root = Parse(outcome.ResultJson);
        Assert.Equal("added.txt", Assert.Single(root.GetProperty("addedPaths").EnumerateArray()).GetString());
        Assert.Equal("removed.txt", Assert.Single(root.GetProperty("removedPaths").EnumerateArray()).GetString());
        Assert.Equal("changed.txt", Assert.Single(root.GetProperty("changedPaths").EnumerateArray()).GetString());
        Assert.Equal(1, root.GetProperty("unchangedCount").GetInt32());
    }

    [Fact]
    public async Task GetProfiles_MapsEnabledMemberCount()
    {
        _checker.Setup(c => c.CheckAsync(PluginId, "deployment.read", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var profileId = Guid.NewGuid();
        _profileRepo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<Profile>
        {
            new()
            {
                Id = profileId, Name = "默认", Description = "desc", IsActive = true,
                CreatedAt = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc),
                Mods = new List<ProfileMod>
                {
                    new() { ModId = Guid.NewGuid(), Enabled = true },
                    new() { ModId = Guid.NewGuid(), Enabled = false }
                }
            }
        });

        var outcome = await _broker.HandleAsync(PluginDataCapabilities.Deployment, PluginDataOperations.GetProfiles, null, PluginId);

        Assert.True(outcome.Success, outcome.Error);
        var root = Parse(outcome.ResultJson);
        Assert.Equal(1, root.GetArrayLength());
        Assert.Equal("默认", root[0].GetProperty("name").GetString());
        Assert.True(root[0].GetProperty("isActive").GetBoolean());
        Assert.Equal(1, root[0].GetProperty("modCount").GetInt32());
    }

    [Fact]
    public async Task GetDeploymentPlan_WithoutGamePath_ReturnsError()
    {
        _checker.Setup(c => c.CheckAsync(PluginId, "deployment.read", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _profileRepo.Setup(r => r.GetActiveProfileAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Profile
        {
            Id = Guid.NewGuid(), Name = "默认", IsActive = true
        });

        var outcome = await _broker.HandleAsync(PluginDataCapabilities.Deployment, PluginDataOperations.GetDeploymentPlan, null, PluginId);

        Assert.False(outcome.Success);
        Assert.Contains("游戏安装目录", outcome.Error);
    }

    [Fact]
    public async Task UnknownRequest_IsRejectedWithoutTouchingRepositories()
    {
        var outcome = await _broker.HandleAsync("unknown", "op", null, PluginId);

        Assert.False(outcome.Success);
        Assert.Contains("未知能力请求", outcome.Error);
        _checker.VerifyNoOtherCalls();
    }
}
