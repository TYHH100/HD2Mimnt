using System.IO.Compression;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Infrastructure.Archive;
using HD2Mimnt.PluginSDK;
using Moq;
using Xunit;

namespace HD2Mimnt.Tests.Services;

/// <summary>
/// 插件压缩包安装准备（PrepareArchiveInstallAsync）与临时目录清理的行为测试。
/// 使用真实的 SharpCompressArchiveExtractor 解压，覆盖根目录 manifest、
/// 一层文件夹包裹、缺失/多个 manifest、不受支持格式与清理路径。
/// </summary>
public class PluginArchiveInstallTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly Mock<IPluginRepository> _mockPluginRepo;
    private readonly Mock<IPluginPermissionRepository> _mockPermissionRepo;
    private readonly Mock<IPluginExecutionRepository> _mockExecutionRepo;
    private readonly Mock<IPluginHostManager> _mockHostManager;
    private readonly PluginService _service;

    public PluginArchiveInstallTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"hd2mimnt_plugin_archive_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);

        _mockPluginRepo = new Mock<IPluginRepository>();
        _mockPermissionRepo = new Mock<IPluginPermissionRepository>();
        _mockExecutionRepo = new Mock<IPluginExecutionRepository>();
        _mockHostManager = new Mock<IPluginHostManager>();

        _service = new PluginService(
            _mockPluginRepo.Object,
            _mockPermissionRepo.Object,
            _mockExecutionRepo.Object,
            _mockHostManager.Object,
            installedPluginsPath: Path.Combine(_tempRoot, "InstalledPlugins"),
            archiveExtractor: new SharpCompressArchiveExtractor(),
            tempDirectory: _tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string CreatePluginZip(string zipPath, Action<string> buildContents)
    {
        var source = Path.Combine(_tempRoot, $"plugin_source_{Guid.NewGuid():N}");
        Directory.CreateDirectory(source);
        buildContents(source);
        ZipFile.CreateFromDirectory(source, zipPath);
        return zipPath;
    }

    private static PluginManifest CreateManifest(string id = "archive.plugin")
        => new()
        {
            Id = id,
            Name = "Archive Plugin",
            Version = "1.0.0",
            Assembly = "TestPlugin.dll",
            EntryType = "TestPlugin.Entry"
        };

    [Fact]
    public async Task PrepareArchiveInstallAsync_ManifestAtArchiveRoot_LocatesManifest()
    {
        var zipPath = Path.Combine(_tempRoot, "root-manifest.zip");
        CreatePluginZip(zipPath, source =>
        {
            File.WriteAllText(Path.Combine(source, "manifest.json"), "{}");
            File.WriteAllText(Path.Combine(source, "plugin.dll"), "dummy");
        });

        var preparation = await _service.PrepareArchiveInstallAsync(zipPath);

        Assert.Equal(Path.Combine(preparation.ExtractDirectory, "manifest.json"), preparation.ManifestPath);
        Assert.True(File.Exists(preparation.ManifestPath));
        await _service.CleanupArchiveInstallAsync(preparation.ExtractDirectory);
        Assert.False(Directory.Exists(preparation.ExtractDirectory));
    }

    [Fact]
    public async Task PrepareArchiveInstallAsync_SingleFolderWrapper_LocatesManifest()
    {
        var zipPath = Path.Combine(_tempRoot, "wrapped-plugin.zip");
        CreatePluginZip(zipPath, source =>
        {
            var pluginDirectory = Path.Combine(source, "MyPlugin");
            Directory.CreateDirectory(pluginDirectory);
            File.WriteAllText(Path.Combine(pluginDirectory, "manifest.json"), "{}");
        });

        var preparation = await _service.PrepareArchiveInstallAsync(zipPath);

        Assert.True(File.Exists(preparation.ManifestPath));
        Assert.Equal("manifest.json", Path.GetFileName(preparation.ManifestPath));
    }

    [Fact]
    public async Task PrepareArchiveInstallAsync_NoManifest_ThrowsAndCleansTempDirectory()
    {
        var zipPath = Path.Combine(_tempRoot, "no-manifest.zip");
        CreatePluginZip(zipPath, source =>
        {
            File.WriteAllText(Path.Combine(source, "readme.txt"), "not a plugin");
        });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.PrepareArchiveInstallAsync(zipPath));

        Assert.Contains("manifest.json", exception.Message);
        // 准备失败后不得留下残留临时目录
        Assert.Empty(Directory.EnumerateDirectories(_tempRoot, "hd2mimnt_plugin_install_*"));
    }

    [Fact]
    public async Task PrepareArchiveInstallAsync_MultipleManifests_Throws()
    {
        var zipPath = Path.Combine(_tempRoot, "two-plugins.zip");
        CreatePluginZip(zipPath, source =>
        {
            foreach (var name in new[] { "PluginA", "PluginB" })
            {
                var directory = Path.Combine(source, name);
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, "manifest.json"), "{}");
            }
        });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.PrepareArchiveInstallAsync(zipPath));

        Assert.Contains("多个 manifest.json", exception.Message);
        Assert.Empty(Directory.EnumerateDirectories(_tempRoot, "hd2mimnt_plugin_install_*"));
    }

    [Fact]
    public async Task PrepareArchiveInstallAsync_UnsupportedFileType_Throws()
    {
        var filePath = Path.Combine(_tempRoot, "not-archive.txt");
        await File.WriteAllTextAsync(filePath, "plain text");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.PrepareArchiveInstallAsync(filePath));
    }

    [Fact]
    public async Task PrepareArchiveInstallAsync_MissingFile_ThrowsFileNotFound()
    {
        var missing = Path.Combine(_tempRoot, "missing.zip");

        await Assert.ThrowsAsync<FileNotFoundException>(
            () => _service.PrepareArchiveInstallAsync(missing));
    }

    [Fact]
    public async Task CleanupArchiveInstallAsync_MissingDirectory_IsIdempotent()
    {
        var missing = Path.Combine(_tempRoot, "never-created");

        await _service.CleanupArchiveInstallAsync(missing);

        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public async Task InstallPluginAsync_FromArchivePreparation_CompletesInstallation()
    {
        var zipPath = Path.Combine(_tempRoot, "installable.zip");
        CreatePluginZip(zipPath, source =>
        {
            File.WriteAllText(Path.Combine(source, "manifest.json"),
                System.Text.Json.JsonSerializer.Serialize(CreateManifest()));
            File.WriteAllText(Path.Combine(source, "TestPlugin.dll"), "assembly-bytes");
        });

        var preparation = await _service.PrepareArchiveInstallAsync(zipPath);
        try
        {
            _mockPluginRepo.Setup(r => r.ExistsAsync("archive.plugin", default)).ReturnsAsync(false);
            _mockPluginRepo.Setup(r => r.AddAsync(It.IsAny<Plugin>(), default)).Returns(Task.CompletedTask);
            _mockPermissionRepo.Setup(r => r.AddAsync(It.IsAny<HD2Mimnt.Core.Entities.PluginPermission>(), default)).Returns(Task.CompletedTask);

            var result = await _service.InstallPluginAsync(preparation.ManifestPath);

            Assert.True(result.Success, result.Error ?? result.Message);
        }
        finally
        {
            await _service.CleanupArchiveInstallAsync(preparation.ExtractDirectory);
        }

        Assert.False(Directory.Exists(preparation.ExtractDirectory));
    }
}
