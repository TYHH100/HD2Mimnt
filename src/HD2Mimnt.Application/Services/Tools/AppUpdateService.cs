using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using HD2Mimnt.Core;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace HD2Mimnt.Application.Services;

/// <summary>应用自更新的发布仓库与安装包命名约定。</summary>
public static class AppUpdateConstants
{
    public const string Repository = "TYHH100/HD2Mimnt";
    // 发布产物按项目名输出：Windows 为 HD2Mimnt.UI.exe，Linux 无 .exe 后缀（AssemblyName 未改写）。
    public static string MainExecutableName => GetMainExecutableName(OperatingSystem.IsWindows());
    public static string GetMainExecutableName(bool isWindows) => isWindows ? "HD2Mimnt.UI.exe" : "HD2Mimnt.UI";
    // CI 并行产出依赖框架与自包含两个包；更新必须选与当前安装形态一致的包，否则覆盖后会丢失运行时或混入旧依赖。
    public static string AssetNameTemplate => GetAssetNameTemplate(OperatingSystem.IsWindows(), selfContained: false);
    public static string SelfContainedAssetNameTemplate => GetAssetNameTemplate(OperatingSystem.IsWindows(), selfContained: true);
    public static string CurrentRuntimeIdentifier => GetRuntimeIdentifier(OperatingSystem.IsWindows());
    public static string GetRuntimeIdentifier(bool isWindows) => isWindows ? "win-x64" : "linux-x64";
    /// <summary>
    /// 自动安装更新：Windows 用 PowerShell 脚本替换 zip 包，Linux 用 POSIX sh 脚本替换 tar.gz 包；
    /// 都由应用退出后的外部进程覆盖安装目录并重启。其它平台仅提供手动下载。
    /// </summary>
    public static bool SupportsAutoInstall => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();
    /// <summary>按平台与安装形态给出发布包命名模板；Windows 保持既有 zip 资产名，Linux 为 tar.gz。</summary>
    public static string GetAssetNameTemplate(bool isWindows, bool selfContained) => isWindows
        ? (selfContained ? "HD2Mimnt-{0}-win-x64-self-contained.zip" : "HD2Mimnt-{0}-win-x64.zip")
        : (selfContained ? "HD2Mimnt-{0}-linux-x64-self-contained.tar.gz" : "HD2Mimnt-{0}-linux-x64.tar.gz");
    // 自包含安装根目录必有 CoreLib；框架依赖发布把托管 dll 收进 lib/，根目录绝不会有它。
    public const string SelfContainedRuntimeMarker = "System.Private.CoreLib.dll";
    public const string ReleasePageUrl = "https://github.com/TYHH100/HD2Mimnt/releases/latest";
    public const string CodebergReleasePageUrl = "https://codeberg.org/TYHH10/HD2Mimnt/releases/latest";
}

/// <summary>
/// 应用自更新编排：检查 GitHub Release（或 Codeberg 镜像）新版本，把安装包下载解包到暂存目录
/// 并生成平台安装脚本（Windows 为 PowerShell + zip，Linux 为 POSIX sh + tar.gz）；
/// 脚本在应用退出后覆盖安装目录并重启。安装目录不可写时提前失败。
/// </summary>
public sealed class AppUpdateService(
    IAppUpdateReleaseClient releaseClient,
    IHttpDownloadService downloader,
    StorageSettingsService? storageSettings = null,
    string? stagingRootOverride = null,
    int? currentProcessId = null,
    string? installDirectoryOverride = null,
    ILogger<AppUpdateService>? logger = null,
    IAppUpdateReleaseClient? fallbackReleaseClient = null,
    SettingsService? settings = null,
    IDownloadOptionsProvider? downloadOptionsProvider = null,
    bool? isWindowsOverride = null) : IAppUpdateService
{
    private static readonly string WindowsInstallerScriptFileName = "apply-update.ps1";
    private static readonly string LinuxInstallerScriptFileName = "apply-update.sh";
    private static readonly string WindowsInstallerArchiveFileName = "update.zip";
    private static readonly string LinuxInstallerArchiveFileName = "update.tar.gz";
    private static readonly string StagedDirectoryName = "staged";
    private static readonly string LinuxUpdateLogFileName = "apply-update.log";
    // Linux 发布包的五个入口与安装脚本；解包后补执行位，避免 tar 权限位在部分 umask/解包实现下丢失。
    private static readonly string[] LinuxExecutableNames =
        ["HD2Mimnt.UI", "HD2Mimnt.Cli", "HD2Mimnt.Agent", "HD2Mimnt.Worker", "HD2Mimnt.PluginHost", "install.sh", "uninstall.sh"];
    private static readonly Regex ScriptPlaceholderPattern = new("<([A-Z_]+)>", RegexOptions.Compiled);

    private readonly IAppUpdateReleaseClient _releaseClient = releaseClient;
    private readonly IAppUpdateReleaseClient? _fallbackReleaseClient = fallbackReleaseClient;
    private readonly IHttpDownloadService _downloader = downloader;
    private readonly StorageSettingsService? _storageSettings = storageSettings;
    private readonly string? _stagingRootOverride = stagingRootOverride;
    private readonly int? _currentProcessId = currentProcessId ?? Environment.ProcessId;
    private readonly string? _installDirectoryOverride = installDirectoryOverride;
    private readonly SettingsService? _settings = settings;
    private readonly IDownloadOptionsProvider? _downloadOptionsProvider = downloadOptionsProvider;
    // 可注入平台供测试在 Windows 上覆盖 Linux 分支；未注入时按当前运行平台二选一。
    private readonly bool _isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
    private readonly bool _isLinux = isWindowsOverride is null ? OperatingSystem.IsLinux() : !isWindowsOverride.Value;

    private bool SupportsAutoInstall => _isWindows || _isLinux;
    private string MainExecutableName => AppUpdateConstants.GetMainExecutableName(_isWindows);
    private string RuntimeIdentifier => AppUpdateConstants.GetRuntimeIdentifier(_isWindows);
    private string InstallerScriptFileName => _isWindows ? WindowsInstallerScriptFileName : LinuxInstallerScriptFileName;
    private string InstallerArchiveFileName => _isWindows ? WindowsInstallerArchiveFileName : LinuxInstallerArchiveFileName;

    public async Task<AppUpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        var (release, channel) = await GetLatestReleaseAsync(cancellationToken);
        var candidateVersion = AppUpdateVersion.TryParse(release.TagName, out var parsed)
            ? AppUpdateVersion.Format(parsed)
            : release.TagName.TrimStart('V', 'v');
        var currentVersion = AppInfo.Version;

        var asset = FindInstallerAsset(release, candidateVersion, IsSelfContainedInstall());
        var info = new AppUpdateInfo(candidateVersion, release.Body, string.IsNullOrEmpty(release.HtmlUrl)
            ? ReleasePageUrlFor(channel) : release.HtmlUrl, asset?.DownloadUrl, asset?.Name, release.PublishedAt,
            asset?.Digest);
        return new AppUpdateCheckResult(AppUpdateVersion.IsNewer(currentVersion, candidateVersion), currentVersion, info);
    }

    /// <summary>按设置把首选渠道排在前面，其余渠道作为网络失败时的回退。</summary>
    private IReadOnlyList<IAppUpdateReleaseClient> ResolveChannelOrder()
    {
        var preferred = AppUpdateChannels.Normalize(
            _settings?.GetSetting(SettingKeys.UpdatesChannel, AppUpdateChannels.GitHub));
        IReadOnlyList<IAppUpdateReleaseClient> clients = _fallbackReleaseClient is null
            ? [_releaseClient]
            : [_releaseClient, _fallbackReleaseClient];
        return clients.OrderBy(client =>
            string.Equals(client.Channel, preferred, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToArray();
    }

    private async Task<(AppUpdateRelease Release, string Channel)> GetLatestReleaseAsync(
        CancellationToken cancellationToken)
    {
        var clients = ResolveChannelOrder();
        Exception? failure = null;
        foreach (var client in clients)
        {
            try
            {
                if (await client.GetLatestReleaseAsync(cancellationToken) is { } release)
                {
                    return (release, client.Channel);
                }
                failure ??= new InvalidOperationException($"更新渠道 {client.Channel} 未返回可用的最新版本信息。");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                failure = error;
                logger?.LogWarning(error, "从 {Channel} 渠道检查更新失败，尝试下一个渠道。", client.Channel);
            }
        }

        throw new InvalidOperationException(
            $"更新渠道（{string.Join(" / ", clients.Select(client => client.Channel))}）均无法获取最新版本" +
            (failure is null ? "。" : $"：{failure.Message}"), failure);
    }

    private static string ReleasePageUrlFor(string channel) =>
        string.Equals(channel, AppUpdateChannels.Codeberg, StringComparison.OrdinalIgnoreCase)
            ? AppUpdateConstants.CodebergReleasePageUrl
            : AppUpdateConstants.ReleasePageUrl;

    public async Task<AppUpdateStaging> PrepareAsync(AppUpdateInfo update, IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!SupportsAutoInstall)
            throw new InvalidOperationException("当前平台不支持自动安装更新，请打开发布页手动下载新版本。");
        if (string.IsNullOrEmpty(update.AssetUrl))
            throw new InvalidOperationException($"该版本没有找到可自动安装的 {RuntimeIdentifier} 安装包，请手动下载。");
        // 版本号来自远端 release 标签，会被用作暂存子目录名并在失败时递归清理；拒绝路径分隔符、.. 等，
        // 防止异常标签把暂存/清理路径带出 AppUpdates 目录。
        if (!IsSafeVersionDirectoryName(update.Version))
            throw new InvalidOperationException("更新版本号不合法，已拒绝自动安装，请手动下载。");

        // AppContext.BaseDirectory 末尾带目录分隔符；不归一化会让脚本的安装目录以分隔符结尾，
        // Linux 的 `case "$exe" in "$target_dir"/*)` 变成双斜杠匹配不到安装目录内的进程，
        // Windows 的 `StartsWith($target + '\')` 同理匹配失败。
        var installDirectory = Path.TrimEndingDirectorySeparator(_installDirectoryOverride ?? AppContext.BaseDirectory);
        EnsureWritable(installDirectory);

        var stagingRoot = _stagingRootOverride
            ?? Path.Combine(_storageSettings?.Current.TempPath ?? Path.GetTempPath(), "AppUpdates");
        Directory.CreateDirectory(stagingRoot);
        CleanupStaleStaging(stagingRoot, update.Version);

        var versionDirectory = Path.Combine(stagingRoot, update.Version);
        Directory.CreateDirectory(versionDirectory);
        var archivePath = Path.Combine(versionDirectory, InstallerArchiveFileName);
        var stagedDirectory = Path.Combine(versionDirectory, StagedDirectoryName);

        try
        {
            // api.github.com（digest 来源）与安装包 CDN（objects.githubusercontent.com）分属不同主机：
            // 带上资产摘要后，下载引擎在落盘前做流式哈希校验，MITM/CDN 劫持伪造的安装包在此被拦截。
            var configuredOptions = _downloadOptionsProvider is null
                ? new DownloadOptions()
                : await _downloadOptionsProvider.GetOptionsAsync();
            var downloadOptions = new DownloadOptions(configuredOptions)
            {
                ExpectedHash = NormalizeDigest(update.AssetDigest)
            };
            if (downloadOptions.ExpectedHash is null)
            {
                logger?.LogInformation("更新包 {Version} 未提供可校验的资产摘要，跳过完整性校验。", update.Version);
            }

            await _downloader.DownloadToFileAsync(new Uri(update.AssetUrl), archivePath,
                downloadOptions, progress, cancellationToken, resumeKey: $"app-update-{update.Version}");
            cancellationToken.ThrowIfCancellationRequested();

            if (Directory.Exists(stagedDirectory)) Directory.Delete(stagedDirectory, recursive: true);
            ExtractArchive(archivePath, stagedDirectory);
            EnsureExecutables(stagedDirectory);
            if (!File.Exists(Path.Combine(stagedDirectory, MainExecutableName)))
            {
                throw new InvalidDataException("更新包中缺少主程序，已放弃安装。");
            }

            // 用户存储根（应用数据/模组库/缓存）若位于安装目录内（便携布局），更新包不得写入这些子树；
            // 否则包内同名文件会覆盖用户数据。
            var protectedRoots = GetProtectedStorageRoots(installDirectory);
            ValidateStagedFiles(stagedDirectory, installDirectory, protectedRoots);
            var newManifest = LoadStagedManifest(stagedDirectory);
            if (newManifest is not null)
            {
                if (!string.Equals(newManifest.AppVersion, update.Version, StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"更新包程序清单版本与更新版本不一致：{newManifest.AppVersion}");
                }
                ValidateManifestAgainstStaged(newManifest, stagedDirectory);
            }
            var removeListPath = Path.Combine(versionDirectory, AppUpdateManifest.RemoveListFileName);
            await WriteObsoleteFileListAsync(installDirectory, versionDirectory, newManifest, protectedRoots,
                cancellationToken);

            var scriptPath = _isWindows
                ? WriteInstallerScript(versionDirectory, installDirectory, stagedDirectory, removeListPath)
                : WriteLinuxInstallerScript(versionDirectory, installDirectory, stagedDirectory, removeListPath);
            return new AppUpdateStaging(update.Version, installDirectory, stagedDirectory, scriptPath);
        }
        catch (InvalidDataException)
        {
            // 哈希不匹配或包结构损坏：暂存内容不可信，整体清理后报错
            TryCleanup(versionDirectory);
            throw;
        }
        // 网络/IO/取消：HttpDownloadService 已把断点与 .part 落盘，保留 versionDirectory 供下次续传
    }

    private StringComparison PathComparison => _isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>找出位于安装目录内的存储根（便携布局），更新包写入与旧文件清理都必须避开这些子树。</summary>
    private IReadOnlyList<string> GetProtectedStorageRoots(string installDirectory)
    {
        if (_storageSettings is null) return [];
        var current = _storageSettings.Current;
        var roots = new List<string>();
        foreach (var path in new[] { current.AppDataPath, current.ModsPath, current.CachePath })
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            string full;
            try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (IsSameOrInside(installDirectory, full)) roots.Add(full);
        }
        return roots;
    }

    private bool IsSameOrInside(string root, string path)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (string.Equals(normalizedRoot, normalizedPath, PathComparison)) return true;
        return normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, PathComparison);
    }

    /// <summary>逐文件校验暂存包路径：必须落在安装目录内，且不得落入受保护的用户存储根。</summary>
    private void ValidateStagedFiles(string stagedDirectory, string installDirectory, IReadOnlyList<string> protectedRoots)
    {
        var installFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
        foreach (var file in Directory.EnumerateFiles(stagedDirectory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(stagedDirectory, file).Replace(Path.DirectorySeparatorChar, '/');
            if (!AppUpdateManifest.IsSafeRelativePath(relative))
            {
                throw new InvalidDataException($"更新包包含非法路径：{relative}");
            }
            var target = Path.GetFullPath(Path.Combine(installFull, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsSameOrInside(installFull, target) ||
                string.Equals(Path.TrimEndingDirectorySeparator(target), installFull, PathComparison))
            {
                throw new InvalidDataException($"更新包文件路径越出安装目录：{relative}");
            }
            if (protectedRoots.Any(root => IsSameOrInside(root, target)))
            {
                throw new InvalidDataException($"更新包文件与用户数据目录重叠，已放弃安装：{relative}");
            }
        }
    }

    /// <summary>读取暂存包内清单并校验与当前平台/安装形态一致；没有清单（旧发布包）时返回 null。</summary>
    private AppUpdateManifest? LoadStagedManifest(string stagedDirectory)
    {
        var manifestPath = Path.Combine(stagedDirectory, AppUpdateManifest.FileName);
        if (!File.Exists(manifestPath)) return null;
        if (!AppUpdateManifest.TryLoad(manifestPath, _isWindows, out var manifest, out var error))
        {
            throw new InvalidDataException($"更新包程序清单无效：{error}");
        }
        if (!string.Equals(manifest!.RuntimeIdentifier, RuntimeIdentifier, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"更新包程序清单 RID 与当前平台不匹配：{manifest.RuntimeIdentifier}");
        }
        if (manifest.SelfContained != IsSelfContainedInstall())
        {
            throw new InvalidDataException("更新包程序清单的安装形态与当前安装不一致。");
        }
        return manifest;
    }

    /// <summary>清单必须与暂存包内实际文件集合一致（排除清单自身），防止残缺清单导致误删仍属于新版本的文件。</summary>
    private void ValidateManifestAgainstStaged(AppUpdateManifest manifest, string stagedDirectory)
    {
        var comparer = _isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var expected = new HashSet<string>(comparer);
        foreach (var entry in manifest.Files)
        {
            var full = Path.Combine(stagedDirectory, entry.Path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full))
            {
                throw new InvalidDataException($"更新包缺少清单列出的文件：{entry.Path}");
            }
            if (new FileInfo(full).Length != entry.Size)
            {
                throw new InvalidDataException($"更新包文件大小与清单不一致：{entry.Path}");
            }
            expected.Add(entry.Path);
        }

        var actual = new HashSet<string>(comparer);
        foreach (var full in Directory.EnumerateFiles(stagedDirectory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(stagedDirectory, full).Replace(Path.DirectorySeparatorChar, '/');
            if (relative == AppUpdateManifest.FileName) continue;
            if (!actual.Add(relative) || !expected.Contains(relative))
            {
                throw new InvalidDataException($"更新包文件未列入程序清单：{relative}");
            }
        }
        if (expected.Count != actual.Count)
        {
            throw new InvalidDataException("更新包程序清单与包内文件集合不一致。");
        }
    }

    /// <summary>
    /// 对比已安装旧清单与新清单，把“旧版本有、新版本没有、未被用户修改且不在存储根内”的文件
    /// 写成待删除清单（sha256\t相对路径），由安装脚本复核哈希后逐个删除。
    /// </summary>
    private async Task WriteObsoleteFileListAsync(string installDirectory, string versionDirectory,
        AppUpdateManifest? newManifest, IReadOnlyList<string> protectedRoots, CancellationToken cancellationToken)
    {
        if (newManifest is null) return;
        var oldManifestPath = Path.Combine(installDirectory, AppUpdateManifest.FileName);
        if (!File.Exists(oldManifestPath)) return;
        if (!AppUpdateManifest.TryLoad(oldManifestPath, _isWindows, out var oldManifest, out var error))
        {
            logger?.LogWarning("忽略无效的已安装程序清单，跳过旧文件清理：{Error}", error);
            return;
        }
        // 上次更新若中途失败可能留下新清单 + 旧文件；清单版本与当前运行版本不一致时不做任何删除。
        if (!string.Equals(oldManifest!.AppVersion, AppInfo.Version, StringComparison.Ordinal))
        {
            logger?.LogInformation("已安装程序清单版本 {ManifestVersion} 与当前运行版本 {CurrentVersion} 不一致，跳过旧文件清理。",
                oldManifest.AppVersion, AppInfo.Version);
            return;
        }

        var comparer = _isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var newPaths = new HashSet<string>(newManifest.Files.Select(entry => entry.Path), comparer);
        var lines = new List<string>();
        foreach (var oldFile in oldManifest.Files)
        {
            if (newPaths.Contains(oldFile.Path)) continue;
            var target = Path.GetFullPath(Path.Combine(installDirectory,
                oldFile.Path.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsSameOrInside(installDirectory, target)) continue;
            if (protectedRoots.Any(root => IsSameOrInside(root, target))) continue;
            if (!File.Exists(target)) continue;
            try
            {
                if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0) continue;
                var actualHash = await ComputeSha256HexAsync(target, cancellationToken);
                if (!string.Equals(actualHash, oldFile.Sha256, StringComparison.OrdinalIgnoreCase)) continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            lines.Add($"{oldFile.Sha256}\t{oldFile.Path}");
        }
        if (lines.Count == 0) return;
        var removeListPath = Path.Combine(versionDirectory, AppUpdateManifest.RemoveListFileName);
        await File.WriteAllTextAsync(removeListPath, string.Join('\n', lines) + "\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);
        logger?.LogInformation("更新将清理 {Count} 个旧版本废弃程序文件。", lines.Count);
    }

    private static async Task<string> ComputeSha256HexAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>Windows 发布包为 zip；Linux 发布包为 tar.gz，需先用 GZipStream 解压再交给 TarFile 识别条目。</summary>
    private void ExtractArchive(string archivePath, string stagedDirectory)
    {
        if (_isWindows)
        {
            ZipFile.ExtractToDirectory(archivePath, stagedDirectory, overwriteFiles: true);
            return;
        }

        using var archiveStream = File.OpenRead(archivePath);
        using var gzipStream = new GZipStream(archiveStream, CompressionMode.Decompress);
        // TarFile 不会自动创建目标目录（ZipFile 会），暂存目录在首次更新时还不存在。
        Directory.CreateDirectory(stagedDirectory);
        TarFile.ExtractToDirectory(gzipStream, stagedDirectory, overwriteFiles: true);
    }

    /// <summary>Linux 解包后补入口执行位；仅在真实 Linux 运行期调用系统权限 API，测试机模拟 Linux 分支时跳过。</summary>
    private void EnsureExecutables(string stagedDirectory)
    {
        if (!_isLinux || !OperatingSystem.IsLinux()) return;
        foreach (var name in LinuxExecutableNames)
        {
            var path = Path.Combine(stagedDirectory, name);
            if (!File.Exists(path)) continue;
            var mode = File.GetUnixFileMode(path);
            File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }
    }

    /// <summary>暂存子目录名只允许 ASCII 字母数字与 . - _，且不得含 ".." 或以点结尾，避免路径穿越。</summary>
    private static bool IsSafeVersionDirectoryName(string? version)
    {
        if (string.IsNullOrEmpty(version) || version.Length > 128 || !char.IsAsciiLetterOrDigit(version[0]))
            return false;
        foreach (var c in version)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not '.' and not '-' and not '_') return false;
        }
        return !version.Contains("..", StringComparison.Ordinal) && !version.EndsWith('.');
    }

    /// <summary>仅接受下载引擎支持的摘要格式（与 DownloadOptions 校验正则一致）；缺失或异常格式返回 null 跳过校验。</summary>
    private static string? NormalizeDigest(string? digest)
    {
        if (string.IsNullOrEmpty(digest))
        {
            return null;
        }
        return System.Text.RegularExpressions.Regex.IsMatch(digest, "^(sha256:[0-9a-fA-F]{64}|md5:[0-9a-fA-F]{32})$")
            ? digest
            : null;
    }

    public void LaunchPendingInstaller(AppUpdateStaging staging)
    {
        if (!SupportsAutoInstall)
            throw new InvalidOperationException("当前平台不支持自动安装更新，请打开发布页手动下载新版本。");
        if (!File.Exists(staging.InstallerScriptPath))
            throw new FileNotFoundException("安装脚本不存在，请重新下载更新。", staging.InstallerScriptPath);
        logger?.LogInformation("启动应用更新安装脚本：{Script}", staging.InstallerScriptPath);
        if (_isWindows)
        {
            StartWindowsInstaller(staging.InstallerScriptPath);
            return;
        }
        StartLinuxInstaller(staging.InstallerScriptPath);
    }

    private static void StartWindowsInstaller(string scriptPath)
    {
        // 绝对路径解析系统 PowerShell，不依赖 PATH 查找
        var powershell = Path.Combine(
            Environment.SystemDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        Process.Start(new ProcessStartInfo
        {
            FileName = File.Exists(powershell) ? powershell : "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = true,
            CreateNoWindow = true
        });
    }

    /// <summary>
    /// Linux 用 /bin/sh 启动脚本并脱离当前会话：脚本要等本进程退出后再替换安装目录，
    /// 必须关闭继承的标准句柄（否则从终端启动时上游等不到 EOF），有 setsid 时放入新会话。
    /// 与 Cli 的 DetachedProcess 同口径，Application 不引用 Cli 故在此内联。
    /// </summary>
    private static void StartLinuxInstaller(string scriptPath)
    {
        var startInfo = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = "/"
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(
            "exec 0</dev/null 1>/dev/null 2>/dev/null\n" +
            "if command -v setsid >/dev/null 2>&1; then exec setsid -f -- \"$@\"; fi\n" +
            "exec \"$@\"");
        startInfo.ArgumentList.Add("sh");
        startInfo.ArgumentList.Add("/bin/sh");
        startInfo.ArgumentList.Add(scriptPath);
        using var process = Process.Start(startInfo);
    }

    /// <summary>
    /// 判断当前安装是依赖框架还是自包含：自包含发布把 System.Private.CoreLib.dll 平铺在安装根目录，
    /// 框架依赖发布由 MoveManagedAssembliesToLib 把托管 dll 收进 lib/，根目录不会有该文件。
    /// 用它而不是读取 runtimeconfig 的 includedFrameworks，避免与解析 JSON 的额外耦合；
    /// 安装目录可注入以便测试。
    /// </summary>
    private bool IsSelfContainedInstall()
    {
        var installDirectory = _installDirectoryOverride ?? AppContext.BaseDirectory;
        return File.Exists(Path.Combine(installDirectory, AppUpdateConstants.SelfContainedRuntimeMarker));
    }

    /// <summary>按当前安装形态匹配对应平台安装包；找不到返回 null（回退为仅提示手动下载）。</summary>
    private AppUpdateReleaseAsset? FindInstallerAsset(AppUpdateRelease release, string version,
        bool selfContained)
    {
        var template = selfContained
            ? AppUpdateConstants.GetAssetNameTemplate(_isWindows, selfContained: true)
            : AppUpdateConstants.GetAssetNameTemplate(_isWindows, selfContained: false);
        var expected = string.Format(template, version);
        return release.Assets.FirstOrDefault(asset =>
            string.Equals(asset.Name, expected, StringComparison.OrdinalIgnoreCase));
    }

    private static void EnsureWritable(string directory)
    {
        if (!Directory.Exists(directory))
            throw new InvalidOperationException("未找到应用安装目录，无法自动更新。");
        try
        {
            var probe = Path.Combine(directory, $".hd2mimnt-update-probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            throw new InvalidOperationException("应用安装目录不可写（可能需要管理员权限），请手动下载更新。", error);
        }
    }

    /// <summary>清理其它版本残留的暂存目录；当前版本目录由异常路径自行清理。</summary>
    private static void CleanupStaleStaging(string stagingRoot, string currentVersion)
    {
        foreach (var directory in Directory.EnumerateDirectories(stagingRoot))
        {
            if (string.Equals(Path.GetFileName(directory), currentVersion, StringComparison.OrdinalIgnoreCase)) continue;
            TryCleanup(directory);
        }
    }

    private static void TryCleanup(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// 单次扫描替换脚本占位符：顺序 Replace 会让先写入的路径若含 "&lt;SOURCE&gt;" 等字样时被后续替换再次改写，
    /// 单次正则替换的返回值不会被二次扫描，避免路径内容与占位符互相干扰。
    /// </summary>
    private static string RenderScript(string template, Func<string, string?> resolve) =>
        ScriptPlaceholderPattern.Replace(template, match => resolve(match.Groups[1].Value) ?? match.Value);

    private string WriteInstallerScript(string versionDirectory, string installDirectory, string stagedDirectory,
        string removeListPath)
    {
        var scriptPath = Path.Combine(versionDirectory, InstallerScriptFileName);
        // 脚本正文含 PowerShell 花括号，不能用 string.Format；用占位符替换。
        var script = RenderScript(ScriptTemplate, key => key switch
        {
            "WAITING_PID" => Quote(_currentProcessId.Value.ToString()),
            "TARGET" => Quote(installDirectory),
            "SOURCE" => Quote(stagedDirectory),
            "EXE_NAME" => Quote(MainExecutableName),
            "REMOVE_LIST" => Quote(removeListPath),
            _ => null
        });
        // PowerShell 5.1 对无 BOM 文件按 ANSI 解码；路径可能包含非 ASCII 字符，必须写 UTF-8 BOM。
        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return scriptPath;

        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
    }

    /// <summary>
    /// Linux 安装脚本：占位符与 Windows 一致（等待 PID、安装目录、暂存目录、主程序名），
    /// 额外带日志文件路径。脚本按 POSIX sh 编写，路径用单引号转义，执行位在 Linux 上补齐。
    /// </summary>
    private string WriteLinuxInstallerScript(string versionDirectory, string installDirectory, string stagedDirectory,
        string removeListPath)
    {
        var scriptPath = Path.Combine(versionDirectory, LinuxInstallerScriptFileName);
        var logPath = Path.Combine(versionDirectory, LinuxUpdateLogFileName);
        var script = RenderScript(LinuxScriptTemplate, key => key switch
        {
            "WAITING_PID" => Quote(_currentProcessId.Value.ToString()),
            "TARGET" => Quote(installDirectory),
            "SOURCE" => Quote(stagedDirectory),
            "EXE_NAME" => Quote(MainExecutableName),
            "LOG_FILE" => Quote(logPath),
            "REMOVE_LIST" => Quote(removeListPath),
            _ => null
        })
            // 源码在 Windows 检出时 raw string 含 CRLF，/bin/sh 会把 \r 当作参数一部分（set -u\r 直接报错），
            // 生成的 Linux 脚本必须统一为 LF，不能依赖构建机源码换行符。
            .Replace("\r\n", "\n");
        // 无 BOM 的 UTF-8：/bin/sh 直接按字节解析，BOM 会破坏首行 shebang 与变量名。
        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        return scriptPath;

        // POSIX sh 单引号内不能转义，单引号写成 '\'' 拼接。
        static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";
    }

    /// <summary>
    /// 安装脚本：等应用退出 → 停止残留子进程 → 暂存新清单 → 带重试覆盖安装目录 → 校验完整
    /// → 按待删清单复核哈希后删除旧版本废弃文件 → 换入新清单 → 重启应用 → 清理暂存目录与自身。
    /// 占位符依次为：等待退出的 PID、安装目录、暂存目录、主程序名、待删除清单。
    /// </summary>
    private const string ScriptTemplate = """
        $ErrorActionPreference = 'Stop'
        $waitingPid = <WAITING_PID>
        $target = <TARGET>
        $source = <SOURCE>
        $exeName = <EXE_NAME>
        $removeList = <REMOVE_LIST>
        $manifestName = 'app-manifest.json'
        $pendingManifest = Join-Path (Split-Path -Parent $source) 'app-manifest.pending'

        for ($i = 0; $i -lt 60; $i++) {
            $proc = Get-Process -Id $waitingPid -ErrorAction SilentlyContinue
            if ($null -eq $proc) { break }
            Start-Sleep -Seconds 1
        }

        # 残留的应用子进程（部署 Worker、CLI Agent 常驻服务、插件宿主）会锁定安装目录的 exe，
        # 让覆盖复制在中途失败，留下新旧混杂的目录（表现为运行期 Method not found）。
        # 先等 5 秒让任务自然收尾，仍在运行的本目录进程强制结束。
        $leftover = @()
        for ($i = 0; $i -lt 5; $i++) {
            $leftover = @(Get-Process | Where-Object { $_.Path -and $_.Id -ne $waitingPid -and $_.Path.StartsWith($target + '\', [StringComparison]::OrdinalIgnoreCase) })
            if ($leftover.Count -eq 0) { break }
            Start-Sleep -Seconds 1
        }
        foreach ($proc in $leftover) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
        Start-Sleep -Seconds 1

        # 先把新清单移出暂存目录：覆盖复制与完整性校验全部成功后才换入安装目录，
        # 避免中途失败留下“新清单 + 旧文件”的错配。
        $stagedManifest = Join-Path $source $manifestName
        if (Test-Path -LiteralPath $stagedManifest) {
            Move-Item -LiteralPath $stagedManifest -Destination $pendingManifest -Force
        }

        $copied = $false
        for ($attempt = 1; $attempt -le 5 -and -not $copied; $attempt++) {
            try {
                Copy-Item -Path (Join-Path $source '*') -Destination $target -Recurse -Force
                $copied = $true
            } catch {
                if ($attempt -ge 5) { throw }
                Start-Sleep -Seconds 2
            }
        }

        # 完整性校验：暂存包里的每个文件都必须落到安装目录，缺文件就中止重启；
        # 否则启动的是版本混杂的应用（部分 exe 旧、依赖 dll 新），只会在运行期报 Method not found。
        $sourceLen = $source.Length + 1
        $missing = @(Get-ChildItem $source -Recurse -File | Where-Object { -not (Test-Path -LiteralPath (Join-Path $target $_.FullName.Substring($sourceLen))) })
        if ($missing.Count -gt 0) {
            throw ('Update incomplete: {0} file(s) missing from install directory, first missing: {1}' -f $missing.Count, $missing[0].FullName)
        }

        # 按更新前预计算的清单精准删除旧版本废弃程序文件：逐条复核哈希，用户修改过的文件保留。
        if (Test-Path -LiteralPath $removeList) {
            foreach ($line in Get-Content -LiteralPath $removeList) {
                if ([string]::IsNullOrEmpty($line)) { continue }
                $parts = $line -split "`t", 2
                if ($parts.Length -ne 2) { continue }
                $expectedHash = $parts[0]
                $rel = $parts[1]
                if ([string]::IsNullOrEmpty($rel) -or $rel.StartsWith('/') -or $rel.Contains('..') -or $rel.Contains('\')) { continue }
                $full = [System.IO.Path]::GetFullPath((Join-Path $target ($rel -replace '/', '\')))
                if (-not $full.StartsWith($target + '\', [StringComparison]::OrdinalIgnoreCase)) { continue }
                if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { continue }
                $actualHash = (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash.ToLowerInvariant()
                if ($actualHash -ne $expectedHash) { continue }
                Remove-Item -LiteralPath $full -Force -ErrorAction SilentlyContinue
                $dir = Split-Path -Parent $full
                while ($dir -and $dir.Length -gt $target.Length -and $dir.StartsWith($target + '\', [StringComparison]::OrdinalIgnoreCase)) {
                    if (@(Get-ChildItem -LiteralPath $dir -Force).Count -gt 0) { break }
                    Remove-Item -LiteralPath $dir -Force -ErrorAction SilentlyContinue
                    $dir = Split-Path -Parent $dir
                }
            }
            Remove-Item -LiteralPath $removeList -Force -ErrorAction SilentlyContinue
        }
        if (Test-Path -LiteralPath $pendingManifest) {
            Move-Item -LiteralPath $pendingManifest -Destination (Join-Path $target $manifestName) -Force
        }

        Start-Process -FilePath (Join-Path $target $exeName) -WorkingDirectory $target
        Start-Sleep -Seconds 3
        Remove-Item -LiteralPath $source -Recurse -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
        """;

    /// <summary>
    /// Linux 安装脚本（POSIX sh）：等应用退出 → 清理安装目录内的残留子进程 → 带重试覆盖安装目录
    /// → 入口补执行位 → 校验完整 → 脱离会话重启应用 → 清理暂存目录与自身。
    /// 日志写到暂存版本目录的 apply-update.log，失败时保留现场供排查，下次更新前随旧暂存目录清理。
    /// </summary>
    private const string LinuxScriptTemplate = """
        #!/bin/sh
        # HD2Mimnt Linux 更新安装脚本：等应用退出 → 清理残留子进程 → 覆盖安装目录 → 校验完整 → 重启 → 清理。
        set -u

        waiting_pid=<WAITING_PID>
        target_dir=<TARGET>
        source_dir=<SOURCE>
        exe_name=<EXE_NAME>
        log_file=<LOG_FILE>
        remove_list=<REMOVE_LIST>

        # 脚本不接受外部参数，路径全部由应用写入并做 POSIX 单引号转义；这里再做一次防御性校验：
        # PID 必须为数字，路径为空、指向根目录或源/目标相同立即退出，避免后续 cp/rm 误作用于根目录或错误路径。
        case "$waiting_pid" in ''|*[!0-9]*) exit 1 ;; esac
        if [ -z "$target_dir" ] || [ -z "$source_dir" ] || [ -z "$exe_name" ] || [ -z "$log_file" ]; then exit 1; fi
        if [ "$target_dir" = "/" ] || [ "$source_dir" = "/" ] || [ "$target_dir" = "$source_dir" ]; then exit 1; fi
        if [ ! -d "$target_dir" ] || [ ! -d "$source_dir" ]; then exit 1; fi

        # 应用已退出，日志留在暂存版本目录供排查（下次更新前会随旧暂存目录清理）。
        exec </dev/null >>"$log_file" 2>&1

        log() {
          printf '%s %s\n' "$(date '+%Y-%m-%d %H:%M:%S')" "$*"
        }

        is_alive() {
          kill -0 "$1" 2>/dev/null || return 1
          # 主进程已退出但父进程尚未回收时会变成僵尸进程，kill -0 仍成功，按已退出处理。
          state="$(awk '{print $3}' "/proc/$1/stat" 2>/dev/null || true)"
          [ "$state" != "Z" ]
        }

        log "waiting for pid $waiting_pid to exit"
        i=0
        while [ "$i" -lt 60 ]; do
          if ! is_alive "$waiting_pid"; then break; fi
          sleep 1
          i=$((i + 1))
        done

        # 残留的应用子进程（部署 Worker、CLI Agent 常驻服务、插件宿主）仍占用安装目录内的文件，
        # 先等 5 秒让任务自然收尾，仍在运行且可执行文件位于安装目录内的进程强制结束。
        is_in_target() {
          exe="$(readlink "/proc/$1/exe" 2>/dev/null)" || return 1
          case "$exe" in
            "$target_dir"/*) return 0 ;;
            *) return 1 ;;
          esac
        }

        leftover=""
        i=0
        while [ "$i" -lt 5 ]; do
          leftover=""
          for proc_dir in /proc/[0-9]*; do
            pid="${proc_dir#/proc/}"
            if [ "$pid" = "$waiting_pid" ] || [ "$pid" = "$$" ]; then continue; fi
            if is_in_target "$pid"; then leftover="$leftover $pid"; fi
          done
          if [ -z "$leftover" ]; then break; fi
          sleep 1
          i=$((i + 1))
        done
        for pid in $leftover; do
          # 重新确认 exe 仍在安装目录内，缩小扫描到强杀之间 PID 复用导致误杀的窗口。
          if is_in_target "$pid"; then kill -9 "$pid" 2>/dev/null || true; fi
        done
        if [ -n "$leftover" ]; then sleep 1; fi

        # 先把新清单移出暂存目录：覆盖复制与完整性校验全部成功后才换入安装目录，
        # 避免中途失败留下“新清单 + 旧文件”的错配。
        manifest_name='app-manifest.json'
        pending_manifest=''
        if [ -f "$source_dir/$manifest_name" ]; then
          pending_manifest="$source_dir/../app-manifest.pending"
          if ! mv -f "$source_dir/$manifest_name" "$pending_manifest"; then
            log "update failed: cannot stage manifest"
            exit 1
          fi
        fi

        # 覆盖安装目录，最多重试 5 次
        copied=0
        attempt=1
        while [ "$attempt" -le 5 ]; do
          if cp -a "$source_dir"/. "$target_dir"/; then
            copied=1
            break
          fi
          log "copy attempt $attempt failed"
          attempt=$((attempt + 1))
          if [ "$attempt" -le 5 ]; then sleep 2; fi
        done
        if [ "$copied" -ne 1 ]; then
          log "update failed: cannot copy $source_dir to $target_dir"
          exit 1
        fi

        # 入口与安装脚本补执行位（部分 umask/解包实现会丢失执行位）。
        for name in HD2Mimnt.UI HD2Mimnt.Cli HD2Mimnt.Agent HD2Mimnt.Worker HD2Mimnt.PluginHost install.sh uninstall.sh; do
          if [ -f "$target_dir/$name" ]; then chmod +x "$target_dir/$name"; fi
        done

        # 完整性校验：暂存包里的每个文件都必须落到安装目录，缺文件就中止重启；
        # 否则启动的是版本混杂的应用（部分入口旧、依赖库新），只会在运行期报错。
        missing=0
        missing_first=""
        while IFS= read -r file; do
          rel="${file#"$source_dir"/}"
          if [ ! -e "$target_dir/$rel" ] && [ ! -L "$target_dir/$rel" ]; then
            missing=$((missing + 1))
            if [ -z "$missing_first" ]; then missing_first="$rel"; fi
          fi
        done <<EOF
        $(find "$source_dir" \( -type f -o -type l \))
        EOF
        if [ "$missing" -gt 0 ]; then
          log "update incomplete: $missing file(s) missing from install directory, first missing: $missing_first"
          exit 1
        fi

        # 按更新前预计算的清单精准删除旧版本废弃程序文件：逐条复核哈希，用户修改过的文件保留。
        if [ -f "$remove_list" ]; then
          tab="$(printf '\t')"
          while IFS="$tab" read -r expected_hash rel; do
            [ -n "$rel" ] || continue
            case "$rel" in
              /*|../*|*/../*|*/..|..|*\\*) log "skip unsafe remove path: $rel"; continue ;;
            esac
            target_file="$target_dir/$rel"
            if [ ! -f "$target_file" ] || [ -L "$target_file" ]; then continue; fi
            if ! command -v sha256sum >/dev/null 2>&1; then
              log "skip removing $rel: sha256sum unavailable"
              continue
            fi
            actual_hash="$(sha256sum "$target_file" 2>/dev/null | awk '{print $1}')"
            if [ "$actual_hash" != "$expected_hash" ]; then
              log "skip modified file: $rel"
              continue
            fi
            if rm -f -- "$target_file"; then
              case "$rel" in
                */*)
                  dir="${rel%/*}"
                  while [ -n "$dir" ] && [ "$dir" != "." ]; do
                    rmdir "$target_dir/$dir" 2>/dev/null || break
                    case "$dir" in
                      */*) dir="${dir%/*}" ;;
                      *) break ;;
                    esac
                  done
                  ;;
              esac
            fi
          done < "$remove_list"
          rm -f -- "$remove_list"
        fi

        if [ -n "$pending_manifest" ] && [ -f "$pending_manifest" ]; then
          if ! mv -f "$pending_manifest" "$target_dir/$manifest_name"; then
            log "update failed: cannot install manifest"
            exit 1
          fi
        fi

        # 重启应用：脱离当前会话并关闭标准句柄，避免脚本退出时带走新进程。
        if command -v setsid >/dev/null 2>&1; then
          ( cd "$target_dir" && setsid -f "$target_dir/$exe_name" </dev/null >/dev/null 2>&1 ) || \
            ( cd "$target_dir" && nohup "$target_dir/$exe_name" </dev/null >/dev/null 2>&1 & )
        else
          ( cd "$target_dir" && nohup "$target_dir/$exe_name" </dev/null >/dev/null 2>&1 & )
        fi
        log "update complete: restarted $exe_name"

        sleep 1
        rm -rf -- "$source_dir"
        rm -f -- "$0"
        """;
}
