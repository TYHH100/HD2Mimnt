using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.Storage;
using HD2Mimnt.Infrastructure.Storage;

namespace HD2Mimnt.Tests.Services;

public sealed class AppUpdateServiceTests : IDisposable
{
    private readonly string _root;
    private readonly string _stagingRoot;
    private readonly string _installDirectory;

    public AppUpdateServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "hd2mimnt-app-update-tests", Guid.NewGuid().ToString("N"));
        _stagingRoot = Path.Combine(_root, "staging");
        _installDirectory = Path.Combine(_root, "install");
        Directory.CreateDirectory(_installDirectory);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("V99.0.0", true)]
    [InlineData("V0.0.1", false)]
    [InlineData("V0.1.1-alpha", false)] // 同号预发布不高于当前正式版本
    public async Task CheckAsync_ComparesLatestTagWithAppVersion(string tag, bool expectedHasUpdate)
    {
        var release = CreateRelease(tag, CreateAsset(tag));
        var service = CreateService(release);

        var result = await service.CheckAsync();

        Assert.Equal(expectedHasUpdate, result.HasUpdate);
        Assert.Equal(tag.TrimStart('V'), result.Info!.Version);
    }

    [Fact]
    public async Task CheckAsync_MatchesInstallerAssetByName()
    {
        var asset = CreateAsset("V99.0.0");
        var release = CreateRelease("V99.0.0", asset, CreateAsset("V99.0.0", "HD2Mimnt-99.0.0-win-x64-symbols.zip"));
        var service = CreateService(release);

        var result = await service.CheckAsync();

        Assert.True(result.HasUpdate);
        Assert.Equal(asset.DownloadUrl, result.Info!.AssetUrl);
        Assert.Equal(asset.Name, result.Info!.AssetName);
    }

    [Fact]
    public async Task CheckAsync_FrameworkDependentInstall_SelectsFrameworkAsset()
    {
        var frameworkAsset = CreateAsset("V99.0.0");
        var selfContainedAsset = CreateAsset("V99.0.0", "HD2Mimnt-99.0.0-win-x64-self-contained.zip");
        var release = CreateRelease("V99.0.0", selfContainedAsset, frameworkAsset);
        // 安装目录无 CoreLib（默认测试目录即依赖框架布局）
        var service = CreateService(release);

        var result = await service.CheckAsync();

        Assert.True(result.HasUpdate);
        Assert.Equal(frameworkAsset.Name, result.Info!.AssetName);
        Assert.Equal(frameworkAsset.DownloadUrl, result.Info.AssetUrl);
    }

    [Fact]
    public async Task CheckAsync_SelfContainedInstall_SelectsSelfContainedAsset()
    {
        // 自包含安装根目录平铺 CoreLib
        await File.WriteAllTextAsync(Path.Combine(_installDirectory, AppUpdateConstants.SelfContainedRuntimeMarker), "");
        var frameworkAsset = CreateAsset("V99.0.0");
        var selfContainedAsset = CreateAsset("V99.0.0", "HD2Mimnt-99.0.0-win-x64-self-contained.zip");
        var release = CreateRelease("V99.0.0", frameworkAsset, selfContainedAsset);
        var service = CreateService(release);

        var result = await service.CheckAsync();

        Assert.True(result.HasUpdate);
        Assert.Equal(selfContainedAsset.Name, result.Info!.AssetName);
        Assert.Equal(selfContainedAsset.DownloadUrl, result.Info.AssetUrl);
    }

    [Fact]
    public async Task CheckAsync_SelfContainedInstall_OnlyFrameworkAsset_FallsBackToManualDownload()
    {
        // 自包含安装但发布只有依赖框架包：绝不误下不匹配的包（覆盖后会丢运行时），只提示手动下载
        await File.WriteAllTextAsync(Path.Combine(_installDirectory, AppUpdateConstants.SelfContainedRuntimeMarker), "");
        var release = CreateRelease("V99.0.0", CreateAsset("V99.0.0"));
        var service = CreateService(release);

        var result = await service.CheckAsync();

        Assert.True(result.HasUpdate);
        Assert.Null(result.Info!.AssetUrl);
        Assert.Null(result.Info.AssetName);
    }

    [Fact]
    public async Task CheckAsync_NoMatchingAsset_FallsBackToManualDownload()
    {
        var release = CreateRelease("V99.0.0", CreateAsset("V99.0.0", "unexpected-name.zip"));
        var service = CreateService(release);

        var result = await service.CheckAsync();

        Assert.True(result.HasUpdate);
        Assert.Null(result.Info!.AssetUrl);
        Assert.Null(result.Info!.AssetName);
    }

    [Fact]
    public async Task CheckAsync_MissingRelease_Throws()
    {
        var service = CreateService(release: null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CheckAsync());
    }

    [Fact]
    public async Task CheckAsync_FallsBackToSecondaryChannel_WhenPrimaryFails()
    {
        var service = CreateService(release: null,
            primary: new FakeReleaseClient(null, AppUpdateChannels.GitHub, new HttpRequestException("gh 不可用")),
            fallback: new FakeReleaseClient(CreateRelease("V99.0.0", CreateAsset("V99.0.0")),
                AppUpdateChannels.Codeberg));

        var result = await service.CheckAsync();

        Assert.True(result.HasUpdate);
        Assert.Equal("99.0.0", result.Info!.Version);
    }

    [Fact]
    public async Task CheckAsync_UsesConfiguredChannelFirst()
    {
        var settings = new SettingsService(_root);
        await settings.SetSettingAsync(SettingKeys.UpdatesChannel, AppUpdateChannels.Codeberg);
        var service = CreateService(release: null,
            primary: new FakeReleaseClient(CreateRelease("V1.0.0", CreateAsset("V1.0.0")),
                AppUpdateChannels.GitHub),
            fallback: new FakeReleaseClient(CreateRelease("V99.0.0", CreateAsset("V99.0.0")),
                AppUpdateChannels.Codeberg),
            settings: settings);

        var result = await service.CheckAsync();

        Assert.Equal("99.0.0", result.Info!.Version);
    }

    [Fact]
    public async Task CheckAsync_EmptyReleaseUrl_FallsBackToChannelReleasePage()
    {
        var release = new AppUpdateRelease("V99.0.0", "body", string.Empty, null, [CreateAsset("V99.0.0")]);
        var service = CreateService(release: null,
            fallback: new FakeReleaseClient(release, AppUpdateChannels.Codeberg));

        var result = await service.CheckAsync();

        Assert.Equal(AppUpdateConstants.CodebergReleasePageUrl, result.Info!.ReleaseUrl);
    }

    [Fact]
    public async Task CheckAsync_AllChannelsFail_ReportsEveryChannel()
    {
        var service = CreateService(release: null,
            primary: new FakeReleaseClient(null, AppUpdateChannels.GitHub, new HttpRequestException("gh")),
            fallback: new FakeReleaseClient(null, AppUpdateChannels.Codeberg, new HttpRequestException("cb")));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CheckAsync());

        Assert.Contains(AppUpdateChannels.GitHub, error.Message);
        Assert.Contains(AppUpdateChannels.Codeberg, error.Message);
    }

    [Fact]
    public async Task PrepareAsync_DownloadsExtractsAndWritesInstallerScript()
    {
        var pid = 4711;
        var service = CreateService(CreateRelease("V99.0.0", CreateAsset("V99.0.0")), pid: pid);
        // 残留的旧版本暂存目录应被清理。
        var stale = Path.Combine(_stagingRoot, "98.0.0");
        Directory.CreateDirectory(stale);
        await File.WriteAllTextAsync(Path.Combine(stale, "old.zip"), "stale");

        var staging = await service.PrepareAsync(CreateUpdate("99.0.0"));

        var stagedExe = Path.Combine(_stagingRoot, "99.0.0", "staged", "HD2Mimnt.UI.exe");
        Assert.True(File.Exists(stagedExe));
        Assert.Equal("payload", await File.ReadAllTextAsync(stagedExe));
        Assert.Equal(_installDirectory, staging.TargetDirectory);
        Assert.True(File.Exists(staging.InstallerScriptPath));
        Assert.False(Directory.Exists(stale)); // 旧暂存目录已清理

        var script = await File.ReadAllTextAsync(staging.InstallerScriptPath);
        Assert.Contains("4711", script);
        Assert.Contains(ScriptSingleQuoted(_installDirectory), script);
        Assert.Contains(ScriptSingleQuoted(staging.StagingDirectory), script);
        Assert.Contains("'HD2Mimnt.UI.exe'", script);
    }

    [Fact]
    public async Task PrepareAsync_MissingAsset_ThrowsAndLeavesNoStaging()
    {
        var service = CreateService(CreateRelease("V99.0.0"));
        var update = CreateUpdate("99.0.0") with { AssetUrl = null, AssetName = null };

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.PrepareAsync(update));
        Assert.False(Directory.Exists(_stagingRoot));
    }

    [Fact]
    public async Task PrepareAsync_ArchiveWithoutMainExecutable_ThrowsAndCleansUp()
    {
        var bytes = CreateZipBytes(("Readme.txt", "nothing to install"));
        var service = CreateService(CreateRelease("V99.0.0", CreateAsset("V99.0.0")),
            downloadBytes: bytes);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareAsync(CreateUpdate("99.0.0")));
        Assert.False(Directory.Exists(Path.Combine(_stagingRoot, "99.0.0"))); // 失败后不残留半成品
        _ = error;
    }

    [Fact]
    public async Task PrepareAsync_InstallDirectoryMissing_ThrowsBeforeDownload()
    {
        var service = CreateService(CreateRelease("V99.0.0", CreateAsset("V99.0.0")),
            installDirectory: Path.Combine(_root, "missing-install"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.PrepareAsync(CreateUpdate("99.0.0")));
        Assert.False(Directory.Exists(_stagingRoot)); // 未开始下载
    }

    [Fact]
    public async Task CheckAsync_ExposesAssetDigest()
    {
        var digest = "sha256:" + new string('6', 64);
        var release = CreateRelease("V99.0.0", CreateAsset("V99.0.0") with { Digest = digest });

        var result = await CreateService(release).CheckAsync();

        Assert.Equal(digest, result.Info!.AssetDigest);
    }

    [Fact]
    public async Task PrepareAsync_AssetDigest_PassedAsDownloadExpectedHash()
    {
        var digest = "sha256:" + new string('a', 64);
        var downloader = new FakeDownloadService((_, target) => File.WriteAllBytesAsync(target,
            CreateZipBytes(("HD2Mimnt.UI.exe", "payload"))));
        var service = CreateService(CreateRelease("V99.0.0", CreateAsset("V99.0.0")), downloader: downloader);

        await service.PrepareAsync(CreateUpdate("99.0.0") with { AssetDigest = digest });

        Assert.Equal(digest, downloader.LastOptions!.ExpectedHash);
        Assert.Equal(256 * 1024, downloader.LastOptions.MinimumSegmentSize);
    }

    [Fact]
    public async Task PrepareAsync_Should_Use_Configured_Download_Settings_And_Keep_Digest_Verification()
    {
        var digest = "sha256:" + new string('b', 64);
        var configured = new DownloadOptions
        {
            MaxParallelSegments = 12,
            MinimumSegmentSize = 64 * 1024,
            MaxRetries = 4,
            RetryDelay = TimeSpan.FromMilliseconds(900),
            EnableResume = false
        };
        var provider = new FakeDownloadOptionsProvider(configured);
        var downloader = new FakeDownloadService((_, target) => File.WriteAllBytesAsync(target,
            CreateZipBytes(("HD2Mimnt.UI.exe", "payload"))));
        var service = CreateService(CreateRelease("V99.0.0", CreateAsset("V99.0.0")),
            downloader: downloader, downloadOptionsProvider: provider);

        await service.PrepareAsync(CreateUpdate("99.0.0") with { AssetDigest = digest });

        Assert.Equal(1, provider.Calls);
        Assert.Equal(configured.MaxParallelSegments, downloader.LastOptions!.MaxParallelSegments);
        Assert.Equal(configured.MinimumSegmentSize, downloader.LastOptions.MinimumSegmentSize);
        Assert.Equal(configured.MaxRetries, downloader.LastOptions.MaxRetries);
        Assert.Equal(configured.RetryDelay, downloader.LastOptions.RetryDelay);
        Assert.Equal(configured.EnableResume, downloader.LastOptions.EnableResume);
        Assert.Equal(digest, downloader.LastOptions.ExpectedHash);
    }

    [Fact]
    public async Task PrepareAsync_UnrecognizedDigestShape_SkipsVerification()
    {
        var downloader = new FakeDownloadService((_, target) => File.WriteAllBytesAsync(target,
            CreateZipBytes(("HD2Mimnt.UI.exe", "payload"))));
        var service = CreateService(CreateRelease("V99.0.0", CreateAsset("V99.0.0")), downloader: downloader);

        await service.PrepareAsync(CreateUpdate("99.0.0") with { AssetDigest = "sha1:deadbeef" });

        Assert.Null(downloader.LastOptions!.ExpectedHash);
    }

    [Fact]
    public async Task PrepareAsync_NetworkFailure_KeepsStagingForResume()
    {
        var downloader = new FakeDownloadService((_, _) => throw new IOException("网络中断"));
        var service = CreateService(CreateRelease("V99.0.0", CreateAsset("V99.0.0")), downloader: downloader);

        await Assert.ThrowsAsync<IOException>(() => service.PrepareAsync(CreateUpdate("99.0.0")));
        // 网络失败保留版本暂存目录：HttpDownloadService 已把断点与 .part 落盘，下次续传
        Assert.True(Directory.Exists(Path.Combine(_stagingRoot, "99.0.0")));
    }

    [Fact]
    public void LaunchPendingInstaller_MissingScript_Throws()
    {
        var service = CreateService(CreateRelease("V99.0.0"));
        var staging = new AppUpdateStaging("99.0.0", _installDirectory,
            Path.Combine(_stagingRoot, "99.0.0", "staged"), Path.Combine(_stagingRoot, "99.0.0", "apply-update.ps1"));

        Assert.Throws<FileNotFoundException>(() => service.LaunchPendingInstaller(staging));
    }

    [Fact]
    public async Task CheckAsync_LinuxFrameworkInstall_SelectsLinuxTarGzAsset()
    {
        var linuxAsset = new AppUpdateReleaseAsset("HD2Mimnt-99.0.0-linux-x64.tar.gz",
            "https://example.test/download/HD2Mimnt-99.0.0-linux-x64.tar.gz");
        var selfContained = new AppUpdateReleaseAsset("HD2Mimnt-99.0.0-linux-x64-self-contained.tar.gz",
            "https://example.test/download/HD2Mimnt-99.0.0-linux-x64-self-contained.tar.gz");
        var release = CreateRelease("V99.0.0", selfContained, linuxAsset);
        var service = CreateService(release, isWindows: false);

        var result = await service.CheckAsync();

        Assert.True(result.HasUpdate);
        Assert.Equal(linuxAsset.Name, result.Info!.AssetName);
        Assert.Equal(linuxAsset.DownloadUrl, result.Info.AssetUrl);
    }

    [Fact]
    public async Task CheckAsync_LinuxSelfContainedInstall_SelectsSelfContainedTarGzAsset()
    {
        await File.WriteAllTextAsync(Path.Combine(_installDirectory, AppUpdateConstants.SelfContainedRuntimeMarker), "");
        var linuxAsset = new AppUpdateReleaseAsset("HD2Mimnt-99.0.0-linux-x64.tar.gz",
            "https://example.test/download/HD2Mimnt-99.0.0-linux-x64.tar.gz");
        var selfContained = new AppUpdateReleaseAsset("HD2Mimnt-99.0.0-linux-x64-self-contained.tar.gz",
            "https://example.test/download/HD2Mimnt-99.0.0-linux-x64-self-contained.tar.gz");
        var release = CreateRelease("V99.0.0", linuxAsset, selfContained);
        var service = CreateService(release, isWindows: false);

        var result = await service.CheckAsync();

        Assert.True(result.HasUpdate);
        Assert.Equal(selfContained.Name, result.Info!.AssetName);
    }

    [Fact]
    public async Task CheckAsync_LinuxInstall_IgnoresWindowsAssetNames()
    {
        var release = CreateRelease("V99.0.0", CreateAsset("V99.0.0"));
        var service = CreateService(release, isWindows: false);

        var result = await service.CheckAsync();

        Assert.True(result.HasUpdate);
        Assert.Null(result.Info!.AssetUrl);
    }

    [Fact]
    public async Task PrepareAsync_Linux_DownloadsExtractsTarGzAndWritesShellInstaller()
    {
        var pid = 4711;
        var bytes = CreateTarGzBytes(("HD2Mimnt.UI", "payload"), ("lib/extra.dll", "extra"));
        var service = CreateService(CreateRelease("V99.0.0", CreateAsset("V99.0.0", "HD2Mimnt-99.0.0-linux-x64.tar.gz")),
            downloadBytes: bytes, pid: pid, isWindows: false);

        var staging = await service.PrepareAsync(CreateUpdate("99.0.0", isWindows: false));

        var stagedExe = Path.Combine(_stagingRoot, "99.0.0", "staged", "HD2Mimnt.UI");
        Assert.True(File.Exists(stagedExe));
        Assert.Equal("payload", await File.ReadAllTextAsync(stagedExe));
        Assert.True(File.Exists(Path.Combine(_stagingRoot, "99.0.0", "staged", "lib", "extra.dll")));
        Assert.Equal(_installDirectory, staging.TargetDirectory);
        Assert.Equal("apply-update.sh", Path.GetFileName(staging.InstallerScriptPath));
        Assert.True(File.Exists(staging.InstallerScriptPath));

        var script = await File.ReadAllTextAsync(staging.InstallerScriptPath);
        Assert.StartsWith("#!/bin/sh", script);
        Assert.DoesNotContain("\r", script); // /bin/sh 不认 CRLF：Windows 检出源码时模板含 \r\n，必须归一化为 LF
        Assert.Contains("4711", script);
        Assert.Contains(ShellSingleQuoted(_installDirectory), script);
        Assert.Contains(ShellSingleQuoted(staging.StagingDirectory), script);
        Assert.Contains("'HD2Mimnt.UI'", script);
        Assert.DoesNotContain("powershell", script, StringComparison.OrdinalIgnoreCase);
        // 防御性守卫：空路径、根目录、非数字 PID 直接退出，删除只作用于暂存的 staged 目录
        Assert.Contains("if [ -z \"$target_dir\" ] || [ -z \"$source_dir\" ]", script);
        Assert.Contains("if [ \"$target_dir\" = \"/\" ] || [ \"$source_dir\" = \"/\" ]", script);
        Assert.Contains("rm -rf -- \"$source_dir\"", script);
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("1.0.0-alpha/../x")]
    [InlineData("")]
    public async Task PrepareAsync_UnsafeVersion_RejectsBeforeDownloadOrStaging(string version)
    {
        var downloadCalled = false;
        var downloader = new FakeDownloadService((_, target) =>
        {
            downloadCalled = true;
            return File.WriteAllBytesAsync(target, []);
        });
        var service = CreateService(CreateRelease("V99.0.0"), downloader: downloader);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.PrepareAsync(CreateUpdate(version)));

        Assert.Contains("版本号不合法", error.Message);
        Assert.False(downloadCalled);
        Assert.False(Directory.Exists(_stagingRoot));
        Assert.False(Directory.Exists(Path.Combine(_root, "escape")));
    }

    [Fact]
    public async Task PrepareAsync_Linux_ArchiveWithoutMainExecutable_ThrowsAndCleansUp()
    {
        var bytes = CreateTarGzBytes(("Readme.txt", "nothing to install"));
        var service = CreateService(CreateRelease("V99.0.0", CreateAsset("V99.0.0", "HD2Mimnt-99.0.0-linux-x64.tar.gz")),
            downloadBytes: bytes, isWindows: false);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareAsync(CreateUpdate("99.0.0", isWindows: false)));
        Assert.False(Directory.Exists(Path.Combine(_stagingRoot, "99.0.0"))); // 失败后不残留半成品
    }

    [Fact]
    public async Task PrepareAsync_Linux_TrailingSeparatorInInstallDirectory_IsTrimmedInScript()
    {
        // AppContext.BaseDirectory 末尾带分隔符：脚本里的 target_dir 必须去掉尾分隔符，
        // 否则 case "$target_dir"/* 变成双斜杠，匹配不到安装目录内的残留进程。
        var bytes = CreateTarGzBytes(("HD2Mimnt.UI", "payload"));
        var installWithSeparator = _installDirectory + Path.DirectorySeparatorChar;
        var service = CreateService(CreateRelease("V99.0.0", CreateAsset("V99.0.0", "HD2Mimnt-99.0.0-linux-x64.tar.gz")),
            downloadBytes: bytes, installDirectory: installWithSeparator, isWindows: false);

        var staging = await service.PrepareAsync(CreateUpdate("99.0.0", isWindows: false));

        Assert.Equal(_installDirectory, staging.TargetDirectory);
        var script = await File.ReadAllTextAsync(staging.InstallerScriptPath);
        Assert.Contains(ShellSingleQuoted(_installDirectory), script);
        Assert.DoesNotContain(ShellSingleQuoted(installWithSeparator), script);
    }

    [Fact]
    public async Task PrepareAsync_Linux_MissingAsset_ReportsLinuxRuntime()
    {
        var service = CreateService(CreateRelease("V99.0.0"), isWindows: false);
        var update = CreateUpdate("99.0.0", isWindows: false) with { AssetUrl = null, AssetName = null };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.PrepareAsync(update));
        Assert.Contains("linux-x64", error.Message);
    }

    [Fact]
    public async Task PrepareAsync_Linux_InstallerScript_PassesShellSyntaxCheck()
    {
        if (!File.Exists("/bin/sh")) return; // Windows 测试机没有 /bin/sh，跳过语法检查

        var bytes = CreateTarGzBytes(("HD2Mimnt.UI", "payload"));
        var service = CreateService(CreateRelease("V99.0.0", CreateAsset("V99.0.0", "HD2Mimnt-99.0.0-linux-x64.tar.gz")),
            downloadBytes: bytes, pid: 4711, isWindows: false);
        var staging = await service.PrepareAsync(CreateUpdate("99.0.0", isWindows: false));

        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            ArgumentList = { "-n", staging.InstallerScriptPath }
        });
        Assert.NotNull(process);
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, "apply-update.sh 语法检查失败：" + stderr);
    }

    [Fact]
    public async Task PrepareAsync_WithManifest_ValidatesStagedFilesAndScriptHandlesManifest()
    {
        var files = new (string Path, string Content)[] { ("HD2Mimnt.UI.exe", "payload"), ("lib/kept.dll", "kept") };
        var manifest = CreateManifestJson("99.0.0", isWindows: true, selfContained: false, files);
        var bytes = CreateZipBytes([.. files, ("app-manifest.json", manifest)]);
        var service = CreateService(CreateRelease("V99.0.0", CreateAsset("V99.0.0")),
            downloadBytes: bytes, pid: 4711);

        var staging = await service.PrepareAsync(CreateUpdate("99.0.0"));

        var script = await File.ReadAllTextAsync(staging.InstallerScriptPath);
        Assert.Contains("app-manifest.json", script);
        Assert.Contains(ScriptSingleQuoted(Path.Combine(_stagingRoot, "99.0.0", AppUpdateManifest.RemoveListFileName)), script);
        Assert.False(File.Exists(Path.Combine(_stagingRoot, "99.0.0", AppUpdateManifest.RemoveListFileName)));
    }

    [Fact]
    public async Task PrepareAsync_ManifestDoesNotMatchPackageFiles_ThrowsAndCleansUp()
    {
        var manifest = CreateManifestJson("99.0.0", true, false, ("HD2Mimnt.UI.exe", "payload"));
        var bytes = CreateZipBytes(("HD2Mimnt.UI.exe", "payload"), ("lib/extra.dll", "extra"),
            ("app-manifest.json", manifest));
        var service = CreateService(CreateRelease("V99.0.0", CreateAsset("V99.0.0")), downloadBytes: bytes);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareAsync(CreateUpdate("99.0.0")));

        Assert.Contains("未列入程序清单", error.Message);
        Assert.False(Directory.Exists(Path.Combine(_stagingRoot, "99.0.0")));
    }

    [Theory]
    [InlineData("../evil.dll")]
    [InlineData("/etc/passwd")]
    [InlineData("lib\\evil.dll")]
    public async Task PrepareAsync_ManifestWithUnsafePath_ThrowsAndCleansUp(string unsafePath)
    {
        var manifest = CreateManifestJson("99.0.0", true, false,
            ("HD2Mimnt.UI.exe", "payload"), (unsafePath, "evil"));
        var bytes = CreateZipBytes(("HD2Mimnt.UI.exe", "payload"), ("app-manifest.json", manifest));
        var service = CreateService(CreateRelease("V99.0.0", CreateAsset("V99.0.0")), downloadBytes: bytes);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareAsync(CreateUpdate("99.0.0")));

        Assert.Contains("程序清单无效", error.Message);
        Assert.False(Directory.Exists(Path.Combine(_stagingRoot, "99.0.0")));
    }

    [Fact]
    public async Task PrepareAsync_PackageFileOverlapsStorageRootInsideInstallDir_ThrowsAndCleansUp()
    {
        var storage = await CreateStorageAsync(Path.Combine(_root, "data"),
            Path.Combine(_installDirectory, "mods"), Path.Combine(_root, "cache"));
        var bytes = CreateZipBytes(("HD2Mimnt.UI.exe", "payload"), ("mods/evil.dll", "evil"));
        var service = CreateService(CreateRelease("V99.0.0", CreateAsset("V99.0.0")),
            downloadBytes: bytes, storageSettings: storage);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareAsync(CreateUpdate("99.0.0")));

        Assert.Contains("用户数据目录重叠", error.Message);
        Assert.False(Directory.Exists(Path.Combine(_stagingRoot, "99.0.0")));
    }

    [Fact]
    public async Task PrepareAsync_OldManifest_ComputesRemovalListOnlyForUnmodifiedUnprotectedFiles()
    {
        var oldFiles = new (string Path, string Content)[]
        {
            ("HD2Mimnt.UI.exe", "old-ui"),
            ("lib/kept.dll", "kept"),
            ("lib/obsolete.dll", "obsolete"),
            ("lib/modified.dll", "original"),
            ("mods/old-mod.dll", "mod")
        };
        foreach (var (path, content) in oldFiles)
        {
            var full = Path.Combine(_installDirectory, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content);
        }
        await File.WriteAllTextAsync(
            Path.Combine(_installDirectory, "lib", "modified.dll"), "user-changed");
        await WriteManifestFileAsync(_installDirectory, AppInfo.Version, isWindows: true, selfContained: false, oldFiles);

        var newFiles = new (string Path, string Content)[]
        {
            ("HD2Mimnt.UI.exe", "new-ui"),
            ("lib/kept.dll", "kept")
        };
        var manifest = CreateManifestJson("99.0.0", true, false, newFiles);
        var bytes = CreateZipBytes([.. newFiles, ("app-manifest.json", manifest)]);
        var storage = await CreateStorageAsync(Path.Combine(_root, "data"),
            Path.Combine(_installDirectory, "mods"), Path.Combine(_root, "cache"));
        var service = CreateService(CreateRelease("V99.0.0", CreateAsset("V99.0.0")),
            downloadBytes: bytes, storageSettings: storage);

        await service.PrepareAsync(CreateUpdate("99.0.0"));

        var removeList = Path.Combine(_stagingRoot, "99.0.0", AppUpdateManifest.RemoveListFileName);
        var lines = await File.ReadAllLinesAsync(removeList);
        Assert.Equal([$"{Sha256Hex("obsolete")}\tlib/obsolete.dll"], lines);
    }

    [Fact]
    public async Task PrepareAsync_OldManifestVersionMismatch_SkipsRemovalList()
    {
        var oldFiles = new (string Path, string Content)[]
        {
            ("HD2Mimnt.UI.exe", "old-ui"),
            ("lib/obsolete.dll", "obsolete")
        };
        foreach (var (path, content) in oldFiles)
        {
            var full = Path.Combine(_installDirectory, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content);
        }
        await WriteManifestFileAsync(_installDirectory, "0.0.1-old", isWindows: true, selfContained: false, oldFiles);

        var newFiles = new (string Path, string Content)[] { ("HD2Mimnt.UI.exe", "new-ui") };
        var manifest = CreateManifestJson("99.0.0", true, false, newFiles);
        var bytes = CreateZipBytes([.. newFiles, ("app-manifest.json", manifest)]);
        var service = CreateService(CreateRelease("V99.0.0", CreateAsset("V99.0.0")), downloadBytes: bytes);

        await service.PrepareAsync(CreateUpdate("99.0.0"));

        Assert.False(File.Exists(Path.Combine(_stagingRoot, "99.0.0", AppUpdateManifest.RemoveListFileName)));
    }

    [Fact]
    public async Task PrepareAsync_Linux_WithManifestAndOldObsoleteFile_WritesRemovalListAndManifestLogic()
    {
        var oldFiles = new (string Path, string Content)[]
        {
            ("HD2Mimnt.UI", "old"),
            ("lib/old.dll", "old-lib")
        };
        foreach (var (path, content) in oldFiles)
        {
            var full = Path.Combine(_installDirectory, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content);
        }
        await WriteManifestFileAsync(_installDirectory, AppInfo.Version, isWindows: false, selfContained: false, oldFiles);

        var newFiles = new (string Path, string Content)[] { ("HD2Mimnt.UI", "payload") };
        var manifest = CreateManifestJson("99.0.0", isWindows: false, selfContained: false, newFiles);
        var bytes = CreateTarGzBytes([.. newFiles, ("app-manifest.json", manifest)]);
        var service = CreateService(CreateRelease("V99.0.0", CreateAsset("V99.0.0", "HD2Mimnt-99.0.0-linux-x64.tar.gz")),
            downloadBytes: bytes, isWindows: false);

        var staging = await service.PrepareAsync(CreateUpdate("99.0.0", isWindows: false));

        var removeList = Path.Combine(_stagingRoot, "99.0.0", AppUpdateManifest.RemoveListFileName);
        var lines = await File.ReadAllLinesAsync(removeList);
        Assert.Equal([$"{Sha256Hex("old-lib")}\tlib/old.dll"], lines);
        var script = await File.ReadAllTextAsync(staging.InstallerScriptPath);
        Assert.Contains("manifest_name='app-manifest.json'", script);
        Assert.Contains("pending_manifest=\"$source_dir/../app-manifest.pending\"", script);
        Assert.Contains("sha256sum", script);
        Assert.Contains(ShellSingleQuoted(removeList), script);
    }

    private async Task<StorageSettingsService> CreateStorageAsync(string appData, string mods, string cache)
    {
        var bootstrap = Path.Combine(_root, "storage-bootstrap");
        var store = new StorageLocationStore(bootstrap);
        await store.SaveAsync(new StorageState(new StorageLocations(appData, mods, cache)));
        return new StorageSettingsService(store, new StorageMigration(store));
    }

    private static string Sha256Hex(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static string CreateManifestJson(string appVersion, bool isWindows, bool selfContained,
        params (string Path, string Content)[] files)
    {
        var entries = files
            .Select(file => new
            {
                path = file.Path,
                size = Encoding.UTF8.GetByteCount(file.Content),
                sha256 = Sha256Hex(file.Content)
            })
            .OrderBy(entry => entry.path, StringComparer.Ordinal)
            .ToArray();
        return JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            appVersion,
            runtimeIdentifier = isWindows ? "win-x64" : "linux-x64",
            selfContained,
            files = entries
        });
    }

    private static async Task WriteManifestFileAsync(string directory, string appVersion, bool isWindows,
        bool selfContained, params (string Path, string Content)[] files)
    {
        var json = CreateManifestJson(appVersion, isWindows, selfContained, files);
        await File.WriteAllTextAsync(Path.Combine(directory, AppUpdateManifest.FileName), json,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private AppUpdateService CreateService(AppUpdateRelease? release, byte[]? downloadBytes = null,
        int? pid = null, string? installDirectory = null, FakeDownloadService? downloader = null,
        FakeReleaseClient? primary = null, FakeReleaseClient? fallback = null, SettingsService? settings = null,
        IDownloadOptionsProvider? downloadOptionsProvider = null, bool isWindows = true,
        StorageSettingsService? storageSettings = null)
    {
        downloadBytes ??= CreateZipBytes(("HD2Mimnt.UI.exe", "payload"), ("Assets/extra.dll", "extra"));
        downloader ??= new FakeDownloadService((_, target) => File.WriteAllBytesAsync(target, downloadBytes));
        return new AppUpdateService(
            primary ?? new FakeReleaseClient(release),
            downloader,
            storageSettings: storageSettings,
            stagingRootOverride: _stagingRoot,
            currentProcessId: pid,
            installDirectoryOverride: installDirectory ?? _installDirectory,
            fallbackReleaseClient: fallback,
            settings: settings,
            downloadOptionsProvider: downloadOptionsProvider,
            isWindowsOverride: isWindows);
    }

    private static AppUpdateInfo CreateUpdate(string version, bool isWindows = true)
    {
        var assetName = isWindows
            ? $"HD2Mimnt-{version}-win-x64.zip"
            : $"HD2Mimnt-{version}-linux-x64.tar.gz";
        return new(
            version, "changelog", "https://example.test/releases/v" + version,
            $"https://example.test/download/{assetName}", assetName, null);
    }

    private static AppUpdateRelease CreateRelease(string tag, params AppUpdateReleaseAsset[] assets) => new(
        tag, "release body", $"https://example.test/releases/tag/{tag}", null, assets);

    private static AppUpdateReleaseAsset CreateAsset(string tag, string? name = null)
    {
        var version = tag.TrimStart('V');
        return new AppUpdateReleaseAsset(name ?? $"HD2Mimnt-{version}-win-x64.zip",
            $"https://example.test/download/{name ?? $"HD2Mimnt-{version}-win-x64.zip"}");
    }

    private static byte[] CreateZipBytes(params (string Name, string Content)[] entries)
    {
        using var archiveStream = new MemoryStream();
        using (var archive = new ZipArchive(archiveStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                writer.Write(content);
            }
        }
        return archiveStream.ToArray();
    }

    private static byte[] CreateTarGzBytes(params (string Name, string Content)[] entries)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        using (var writer = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
        {
            foreach (var (name, content) in entries)
            {
                var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
                if (name == "HD2Mimnt.UI") mode |= UnixFileMode.UserExecute;
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)),
                    Mode = mode
                });
            }
        }
        return output.ToArray();
    }

    private static string ScriptSingleQuoted(string value) => "'" + value.Replace("'", "''") + "'";

    private static string ShellSingleQuoted(string value) => "'" + value.Replace("'", "'\\''") + "'";

    private sealed class FakeReleaseClient(AppUpdateRelease? release, string channel = AppUpdateChannels.GitHub,
        Exception? failure = null) : IAppUpdateReleaseClient
    {
        public string Channel => channel;

        public Task<AppUpdateRelease?> GetLatestReleaseAsync(CancellationToken cancellationToken = default)
            => failure is null ? Task.FromResult(release) : Task.FromException<AppUpdateRelease?>(failure);
    }

    private sealed class FakeDownloadOptionsProvider(DownloadOptions options) : IDownloadOptionsProvider
    {
        public int Calls { get; private set; }

        public Task<DownloadOptions> GetOptionsAsync()
        {
            Calls++;
            return Task.FromResult(options);
        }
    }

    private sealed class FakeDownloadService(Func<Uri, string, Task> onDownload) : IHttpDownloadService
    {
        public DownloadOptions? LastOptions { get; private set; }

        public Task<Stream> DownloadAsync(Uri uri, DownloadOptions? options = null,
            IProgress<DownloadProgress>? progress = null, CancellationToken cancellationToken = default, string? resumeKey = null)
            => throw new NotSupportedException();

        public Task DownloadToFileAsync(Uri uri, string targetPath, DownloadOptions? options = null,
            IProgress<DownloadProgress>? progress = null, CancellationToken cancellationToken = default, string? resumeKey = null)
        {
            LastOptions = options;
            return onDownload(uri, targetPath);
        }
    }
}
