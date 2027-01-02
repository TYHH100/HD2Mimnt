using System.Security.Cryptography;
using System.Text.Json;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.PluginSDK;
using Moq;
using Xunit;

namespace HD2Mimnt.Tests.Services;

/// <summary>
/// 模型预览材质着色器贡献的发现：只接受已启用、非纯网页、命令已在 commands 中声明、
/// 清单未被改动且权限满足的插件，并按插件 Id 排序。
/// </summary>
public sealed class PluginModelPreviewContributionTests : IDisposable
{
    private readonly Mock<IPluginRepository> _pluginRepo = new();
    private readonly Mock<IPluginPermissionRepository> _permissionRepo = new();
    private readonly Mock<IPluginExecutionRepository> _executionRepo = new();
    private readonly Mock<IPluginHostManager> _hostManager = new();
    private readonly PluginService _service;
    private readonly string _directory;

    public PluginModelPreviewContributionTests()
    {
        _service = new PluginService(
            _pluginRepo.Object, _permissionRepo.Object, _executionRepo.Object, _hostManager.Object);
        _directory = Path.Combine(Path.GetTempPath(), "hd2mimnt-preview-contribution", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _permissionRepo.Setup(r => r.GetByPluginIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<HD2Mimnt.Core.Entities.PluginPermission>());
    }

    private static PluginManifest ShaderManifest(string id, string command = "material-shader", string? requiredPermission = null)
    {
        var manifest = new PluginManifest
        {
            Id = id,
            Name = "Shader " + id,
            Version = "1.0.0",
            Assembly = "Shader.dll",
            EntryType = "Shader.Plugin",
            Kind = PluginKinds.DotNet
        };
        manifest.Commands.Add(new PluginCommandDescriptor
        {
            Name = command,
            DisplayName = "Material shader",
            RequiredPermission = requiredPermission
        });
        // 清单字段首尾空白应被忽略，命令名按声明名匹配
        manifest.ModelPreview.MaterialShaderCommand = "  " + command + "  ";
        return manifest;
    }

    private async Task<(string Path, string Sha)> WriteManifestAsync(PluginManifest manifest)
    {
        var path = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(manifest, PluginManifestJson.Options));
        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))).ToLowerInvariant();
        return (path, hash);
    }

    private void SetupEnabled(params Plugin[] plugins) =>
        _pluginRepo.Setup(r => r.GetEnabledAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(plugins.ToList());

    [Fact]
    public async Task GetContributions_SortsByPluginIdAndMapsDeclaredCommand()
    {
        var (pathB, hashB) = await WriteManifestAsync(ShaderManifest("com.test.b"));
        var (pathA, hashA) = await WriteManifestAsync(ShaderManifest("com.test.a"));
        SetupEnabled(
            new Plugin { Id = "com.test.b", Name = "B", ManifestPath = pathB, ManifestSha256 = hashB, Enabled = true },
            new Plugin { Id = "com.test.a", Name = "A", ManifestPath = pathA, ManifestSha256 = hashA, Enabled = true });

        var contributions = await _service.GetModelPreviewContributionsAsync();

        Assert.Equal(["com.test.a", "com.test.b"], contributions.Select(c => c.PluginId));
        Assert.All(contributions, c => Assert.Equal("material-shader", c.Command));
    }

    [Fact]
    public async Task GetContributions_SkipsUndeclaredCommand()
    {
        var manifest = ShaderManifest("com.test.undeclared");
        manifest.Commands.Clear();
        var (path, hash) = await WriteManifestAsync(manifest);
        SetupEnabled(new Plugin { Id = manifest.Id, Name = "U", ManifestPath = path, ManifestSha256 = hash, Enabled = true });

        Assert.Empty(await _service.GetModelPreviewContributionsAsync());
    }

    [Fact]
    public async Task GetContributions_SkipsWebPlugin()
    {
        var manifest = ShaderManifest("com.test.web");
        manifest.Kind = PluginKinds.Web;
        var (path, hash) = await WriteManifestAsync(manifest);
        SetupEnabled(new Plugin { Id = manifest.Id, Name = "W", ManifestPath = path, ManifestSha256 = hash, Enabled = true });

        Assert.Empty(await _service.GetModelPreviewContributionsAsync());
    }

    [Fact]
    public async Task GetContributions_SkipsTamperedManifest()
    {
        var (path, _) = await WriteManifestAsync(ShaderManifest("com.test.tampered"));
        SetupEnabled(new Plugin
        {
            Id = "com.test.tampered",
            Name = "T",
            ManifestPath = path,
            ManifestSha256 = new string('0', 64),
            Enabled = true
        });

        Assert.Empty(await _service.GetModelPreviewContributionsAsync());
    }

    [Fact]
    public async Task GetContributions_RequiresDeclaredPermissionWhenPresent()
    {
        var manifest = ShaderManifest("com.test.perm", requiredPermission: "mod.read");
        var (path, hash) = await WriteManifestAsync(manifest);
        var plugin = new Plugin { Id = manifest.Id, Name = "P", ManifestPath = path, ManifestSha256 = hash, Enabled = true };
        SetupEnabled(plugin);
        _pluginRepo.Setup(r => r.GetByIdAsync(manifest.Id, It.IsAny<CancellationToken>())).ReturnsAsync(plugin);

        Assert.Empty(await _service.GetModelPreviewContributionsAsync());

        _permissionRepo.Setup(r => r.GetByPluginIdAsync(manifest.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<HD2Mimnt.Core.Entities.PluginPermission>
            {
                new() { Id = "1", PluginId = manifest.Id, Permission = "mod.read", Granted = true }
            });

        var contribution = Assert.Single(await _service.GetModelPreviewContributionsAsync());
        Assert.Equal("com.test.perm", contribution.PluginId);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响测试结论
        }
    }
}
