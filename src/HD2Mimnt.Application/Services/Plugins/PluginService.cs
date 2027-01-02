using HD2Mimnt.Core;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.IO;
using HD2Mimnt.Core.IPC;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// Service for managing plugin lifecycle and permissions
/// </summary>
public class PluginService : IPluginService
{
    private readonly IPluginRepository _pluginRepository;
    private readonly IPluginPermissionRepository _pluginPermissionRepository;
    private readonly IPluginExecutionRepository _pluginExecutionRepository;
    private readonly IPluginHostManager _pluginHostManager;
    private readonly IPluginGrantSession _grantSession;
    private readonly IPluginPermissionChecker _permissionChecker;
    private readonly IPluginAuditService? _auditService;
    private readonly PluginAuditContext _auditContext;
    private readonly string? _installedPluginsPath;
    private readonly IArchiveExtractor? _archiveExtractor;
    private readonly string? _tempDirectory;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _commandGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<PluginService>? _logger;

    public PluginService(
        IPluginRepository pluginRepository,
        IPluginPermissionRepository pluginPermissionRepository,
        IPluginExecutionRepository pluginExecutionRepository,
        IPluginHostManager pluginHostManager,
        IPluginGrantSession? grantSession = null,
        IPluginPermissionChecker? permissionChecker = null,
        string? installedPluginsPath = null,
        IPluginAuditService? auditService = null,
        PluginAuditContext? auditContext = null,
        IArchiveExtractor? archiveExtractor = null,
        string? tempDirectory = null,
        ILogger<PluginService>? logger = null)
    {
        _pluginRepository = pluginRepository;
        _pluginPermissionRepository = pluginPermissionRepository;
        _pluginExecutionRepository = pluginExecutionRepository;
        _pluginHostManager = pluginHostManager;
        _grantSession = grantSession ?? new PluginGrantSession();
        _installedPluginsPath = string.IsNullOrWhiteSpace(installedPluginsPath) ? null : Path.GetFullPath(installedPluginsPath);
        _archiveExtractor = archiveExtractor;
        _tempDirectory = string.IsNullOrWhiteSpace(tempDirectory) ? null : tempDirectory;
        // 权限判定与宿主启动快照共用同一实现；未注入时按现有依赖就地构造
        _permissionChecker = permissionChecker ?? new PluginPermissionChecker(pluginRepository, pluginPermissionRepository, _grantSession);
        _auditService = auditService;
        // 未注入审计上下文时使用独立实例，保证命令追踪标识仍可传给宿主管理器（若其共享同一实例则由 DI 注入）
        _auditContext = auditContext ?? new PluginAuditContext();
        _logger = logger;
    }

    /// <summary>压缩包安装临时目录前缀；进程被杀残留由启动清扫（CleanupStaleWorkspaces 同目录约定）处理。</summary>
    private const string ArchiveInstallTempPrefix = "hd2mimnt_plugin_install_";

    public async Task<PluginArchivePreparation> PrepareArchiveInstallAsync(string archivePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(archivePath))
        {
            throw new FileNotFoundException($"插件包不存在: {archivePath}", archivePath);
        }

        if (_archiveExtractor is null || string.IsNullOrWhiteSpace(_tempDirectory))
        {
            throw new InvalidOperationException("当前环境未配置压缩包解压能力，请解压插件包后选择 manifest.json 安装。");
        }

        if (!_archiveExtractor.IsArchiveFile(archivePath))
        {
            throw new InvalidOperationException(
                $"不支持的插件包格式: {Path.GetFileName(archivePath)}。请使用 zip/7z/rar 等压缩包，或解压后选择 manifest.json 安装。");
        }

        var extractDirectory = Path.Combine(_tempDirectory, $"{ArchiveInstallTempPrefix}{Guid.NewGuid():N}");
        try
        {
            await _archiveExtractor.ExtractToDirectoryAsync(archivePath, extractDirectory, cancellationToken);
            var manifestPath = LocateArchiveManifest(extractDirectory);
            return new PluginArchivePreparation { ManifestPath = manifestPath, ExtractDirectory = extractDirectory };
        }
        catch
        {
            // 准备失败（解压出错、找不到或存在多个 manifest）立即清理临时目录；
            // 成功时由调用方在安装流程结束后清理
            await CleanupArchiveInstallAsync(extractDirectory, cancellationToken);
            throw;
        }
    }

    public Task CleanupArchiveInstallAsync(string extractDirectory, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(extractDirectory) || !Directory.Exists(extractDirectory))
        {
            return Task.CompletedTask;
        }

        try
        {
            Directory.Delete(extractDirectory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 临时目录清理失败不阻断安装流程；残留目录带固定前缀，启动清扫会兜底
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// 在解压树中定位 manifest.json：优先压缩包根目录，其次恰好一个包含 manifest.json 的一层子目录
    /// （兼容压缩包内套一层文件夹的打包习惯）。零个或多个命中均报错，多层包裹不支持，
    /// 避免把嵌套的示例集合误当成插件包。
    /// </summary>
    private static string LocateArchiveManifest(string extractDirectory)
    {
        var rootManifest = Path.Combine(extractDirectory, "manifest.json");
        if (File.Exists(rootManifest))
        {
            return rootManifest;
        }

        string? single = null;
        foreach (var directory in Directory.EnumerateDirectories(extractDirectory))
        {
            var candidate = Path.Combine(directory, "manifest.json");
            if (!File.Exists(candidate)) continue;
            if (single is not null)
            {
                throw new InvalidOperationException(
                    "压缩包中包含多个 manifest.json，无法确定插件入口。请解压后手动选择正确的 manifest.json 安装。");
            }

            single = candidate;
        }

        if (single is null)
        {
            throw new InvalidOperationException(
                "压缩包中未找到 manifest.json。请确认这是插件包：manifest.json 应位于压缩包根目录或其唯一一层子目录中。");
        }

        return single;
    }

    public Task<PluginOperationResult> InstallPluginAsync(string manifestPath, CancellationToken cancellationToken = default)
        => InstallPluginAsync(manifestPath, null, cancellationToken);

    public async Task<PluginOperationResult> InstallPluginAsync(
        string manifestPath,
        PluginInstallConsent? consent,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!File.Exists(manifestPath))
            {
                return PluginOperationResult.ErrorResult("Manifest file not found", manifestPath);
            }

            var validationResult = await ValidateManifestAsync(manifestPath, cancellationToken);
            if (!validationResult.IsValid)
            {
                return PluginOperationResult.ErrorResult(
                    string.Join(", ", validationResult.Errors),
                    "Manifest validation failed");
            }

            var manifestJson = await File.ReadAllTextAsync(manifestPath, cancellationToken);
            var manifest = PluginSDK.PluginManifestJson.Deserialize(manifestJson);
            if (manifest == null)
            {
                return PluginOperationResult.ErrorResult("Failed to parse manifest");
            }

            if (await _pluginRepository.ExistsAsync(manifest.Id, cancellationToken))
            {
                return PluginOperationResult.ErrorResult("Plugin already installed", manifest.Id);
            }

            var sourceManifestPath = Path.GetFullPath(manifestPath);
            var sourceDirectory = Path.GetDirectoryName(sourceManifestPath);
            if (string.IsNullOrEmpty(sourceDirectory))
            {
                return PluginOperationResult.ErrorResult("Invalid manifest path");
            }

            string? stagingDirectory = null;
            var installedDirectory = sourceDirectory;
            if (_installedPluginsPath is not null)
            {
                if (IsSameOrInside(sourceDirectory, _installedPluginsPath))
                {
                    return PluginOperationResult.ErrorResult("插件源目录不能包含已安装插件目录。", sourceDirectory);
                }

                installedDirectory = Path.Combine(_installedPluginsPath, manifest.Id);
                if (Directory.Exists(installedDirectory))
                {
                    // 数据库无此插件记录（上面已校验）：目录只可能是上次卸载中断留下的托管副本，
                    // 先清理残留（含仍在目录内运行的子进程）再安装，避免用户手工删除目录才能重装
                    try
                    {
                        await DeletePluginDirectoryAsync(installedDirectory, cancellationToken);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        return PluginOperationResult.ErrorResult(
                            $"插件安装目录已存在且无法清理，请关闭占用该目录的进程后重试：{ex.Message}",
                            installedDirectory);
                    }
                }
                if (File.Exists(installedDirectory))
                {
                    return PluginOperationResult.ErrorResult("插件安装目录已存在，请先卸载旧插件。", installedDirectory);
                }

                Directory.CreateDirectory(_installedPluginsPath);
                stagingDirectory = Path.Combine(_installedPluginsPath, $".installing-{manifest.Id}-{Guid.NewGuid():N}");
                try
                {
                    await CopyPluginDirectoryAsync(sourceDirectory, stagingDirectory, cancellationToken);
                    Directory.Move(stagingDirectory, installedDirectory);
                    stagingDirectory = null;
                }
                catch
                {
                    if (Directory.Exists(stagingDirectory)) Directory.Delete(stagingDirectory, recursive: true);
                    throw;
                }
            }

            manifestPath = Path.Combine(installedDirectory, Path.GetFileName(sourceManifestPath));

            // 入口始终从隔离副本解析，避免数据库继续引用安装源目录。
            string entryPath;
            if (manifest.IsWebPlugin)
            {
                entryPath = manifestPath;
            }
            else
            {
                try
                {
                    entryPath = PluginPackageLayout.ResolveEntryPath(installedDirectory,
                        manifest.EntryFile ?? string.Empty,
                        "插件清单 EntryFile 越出插件目录，已拒绝安装。");
                }
                catch (InvalidDataException ex)
                {
                    if (_installedPluginsPath is not null) Directory.Delete(installedDirectory, recursive: true);
                    return PluginOperationResult.ErrorResult(ex.Message, installedDirectory);
                }
                if (!File.Exists(entryPath))
                {
                    if (_installedPluginsPath is not null) Directory.Delete(installedDirectory, recursive: true);
                    return PluginOperationResult.ErrorResult(
                        manifest.IsScriptPlugin ? "Plugin script not found" : "Plugin assembly not found",
                        entryPath);
                }
            }

            var recordAdded = false;
            try
            {
                // 权限模式只由用户的显式选择决定：安装对话框（consent.PermissionMode）或 CLI 的 --full-access。
                // 未经确认的安装（consent 为空）一律按 Sandbox 落库，清单声明的 FullAccess 不直接生效。
                var effectiveMode = PluginSDK.PluginPermissions.NormalizeMode(consent?.PermissionMode)
                                    ?? PluginSDK.PluginPermissions.SandboxMode;
                var requestedPermissions = PluginSDK.PluginPermissions.Expand(manifest.RequestedPermissions);

                var plugin = new Plugin
                {
                    Id = manifest.Id,
                    Name = manifest.Name,
                    Version = manifest.Version,
                    Author = manifest.Author,
                    Description = manifest.Description,
                    ManifestPath = manifestPath,
                    // 对脚本型插件，这里记录脚本路径；对纯网页插件记录 manifest 路径。
                    AssemblyPath = entryPath,
                    // 完整性锚点：安装时固定入口文件、清单与混合 DLL 内容，启动前比对防替换。
                    // 命令权限门控运行时重读清单（RequiredPermission），清单不在锚点内则门控可被摘除。
                    AssemblySha256 = manifest.IsWebPlugin ? null : await ComputeFileSha256Async(entryPath, cancellationToken),
                    ManifestSha256 = await ComputeFileSha256Async(manifestPath, cancellationToken),
                    HybridAssemblySha256 = await ComputeHybridAssemblySha256Async(manifest, installedDirectory, cancellationToken),
                    InstalledAt = DateTime.UtcNow,
                    Enabled = true,
                    PermissionMode = effectiveMode,
                    MaxChildProcesses = consent is { PersistGrants: true, MaxChildProcesses: > 0 }
                        ? Math.Clamp(consent.MaxChildProcesses.Value, 1, PluginSDK.PluginPermissions.MaxAllowedChildProcesses)
                        : 0
                };

                await _pluginRepository.AddAsync(plugin, cancellationToken);
                recordAdded = true;

                var selected = consent?.GrantedPermissions is { } granted
                    ? new HashSet<string>(granted, StringComparer.OrdinalIgnoreCase)
                    : null;

                foreach (var permission in requestedPermissions)
                {
                    var shouldGrant = selected is not null
                        // 用户在对话框中的勾选即最终结果：勾了才授予
                        ? selected.Contains(permission)
                    // 未走对话框（CLI/测试）时沿用默认策略：
                    // 非敏感权限随沙盒安装授予；敏感能力（AI 代理、外联等）必须由用户显式授权
                        : string.Equals(effectiveMode, PluginSDK.PluginPermissions.SandboxMode, StringComparison.OrdinalIgnoreCase)
                          && !IsSensitivePermission(permission);

                    var persisted = shouldGrant && (consent?.PersistGrants ?? true);

                    var pluginPermission = new PluginPermission
                    {
                        Id = Guid.NewGuid().ToString(),
                        PluginId = manifest.Id,
                        Permission = permission,
                        Granted = persisted,
                        GrantedAt = persisted ? DateTime.UtcNow : null
                    };

                    await _pluginPermissionRepository.AddAsync(pluginPermission, cancellationToken);
                }

                if (consent is { PersistGrants: false })
                {
                    // “仅本次允许”：勾选的权限只留在内存，进程重启后自动失效
                    _grantSession.Grant(manifest.Id, (IEnumerable<string>?)selected ?? Array.Empty<string>());
                }

                return PluginOperationResult.SuccessResult("Plugin installed successfully", plugin);
            }
            catch
            {
                if (recordAdded)
                {
                    await _pluginPermissionRepository.DeleteByPluginIdAsync(manifest.Id, CancellationToken.None);
                    await _pluginRepository.DeleteAsync(manifest.Id, CancellationToken.None);
                }
                if (_installedPluginsPath is not null)
                {
                    Directory.Delete(installedDirectory, recursive: true);
                }
                throw;
            }
            finally
            {
                if (stagingDirectory is not null && Directory.Exists(stagingDirectory))
                {
                    Directory.Delete(stagingDirectory, recursive: true);
                }
            }
        }
        catch (Exception ex)
        {
            return PluginOperationResult.ErrorResult(ex.Message, "Installation failed");
        }
    }

    private static bool IsSameOrInside(string root, string path)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return fullPath.Equals(fullRoot, StringComparison.OrdinalIgnoreCase)
            || PathGuard.IsInsideRoot(fullRoot, fullPath);
    }

    private static async Task CopyPluginDirectoryAsync(string source, string destination, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(destination);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = 0,
            IgnoreInaccessible = false
        };

        foreach (var sourcePath in Directory.EnumerateFileSystemEntries(source, "*", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = Path.GetRelativePath(source, sourcePath);
            var destinationPath = PathGuard.ResolveInsideRoot(destination, Path.Combine(destination, relativePath));
            var attributes = File.GetAttributes(sourcePath);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException($"插件包含链接或重解析点，已拒绝安装：{relativePath}");
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                Directory.CreateDirectory(destinationPath);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            await using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            await using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await input.CopyToAsync(output, cancellationToken);
        }
    }

    /// <summary>
    /// 启动插件宿主进程。启动前校验程序集 SHA-256 与安装记录一致，
    /// 不一致即拒绝（防止安装后被替换的程序集在完整权限下运行）；
    /// 旧数据无哈希时现场补录（首次信任当前文件）。
    /// </summary>
    public async Task<PluginOperationResult> StartPluginAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        var plugin = await _pluginRepository.GetByIdAsync(pluginId, cancellationToken);
        if (plugin == null)
        {
            return PluginOperationResult.ErrorResult("Plugin not found", pluginId);
        }
        var manifest = await ReadManifestAsync(plugin.ManifestPath, cancellationToken);
        var isWebPlugin = manifest?.IsWebPlugin == true;
        if (!isWebPlugin)
        {
            if (!File.Exists(plugin.AssemblyPath))
            {
                return PluginOperationResult.ErrorResult("插件入口文件不存在", plugin.AssemblyPath);
            }

            var currentSha = await ComputeFileSha256Async(plugin.AssemblyPath, cancellationToken);
            if (plugin.AssemblySha256 is { } recorded)
            {
                if (!string.Equals(recorded, currentSha, StringComparison.OrdinalIgnoreCase))
                {
                    return PluginOperationResult.ErrorResult(
                        "插件入口文件与安装时不一致，已拒绝启动；请重新安装或更新插件。", pluginId);
                }
            }
            else
            {
                plugin.AssemblySha256 = currentSha;
                await _pluginRepository.UpdateAsync(plugin, cancellationToken);
            }
        }

        // 清单锚点：权限门控（RequiredPermission）、命令声明、脚本/DLL 路径全部来自清单内容，
        // 清单被改即拒绝启动（旧数据无哈希时首查信任并补录）
        if (!File.Exists(plugin.ManifestPath))
        {
            return PluginOperationResult.ErrorResult("插件清单文件不存在", plugin.ManifestPath);
        }
        var currentManifestSha = await ComputeFileSha256Async(plugin.ManifestPath, cancellationToken);
        if (plugin.ManifestSha256 is { } manifestRecorded)
        {
            if (!string.Equals(manifestRecorded, currentManifestSha, StringComparison.OrdinalIgnoreCase))
            {
                return PluginOperationResult.ErrorResult(
                    "插件清单与安装时不一致，已拒绝启动；请重新安装或更新插件。", pluginId);
            }
        }
        else
        {
            plugin.ManifestSha256 = currentManifestSha;
            await _pluginRepository.UpdateAsync(plugin, cancellationToken);
        }

        if (isWebPlugin)
        {
            return PluginOperationResult.SuccessResult("纯网页插件已启用，无需启动宿主进程。");
        }

        // 混合插件 DLL 锚点：路径取自已被锚定的清单，哈希与安装时不符即拒绝
        if (!await VerifyHybridAssemblyAsync(plugin, cancellationToken))
        {
            return PluginOperationResult.ErrorResult(
                "混合插件命令库与安装时不一致，已拒绝启动；请重新安装或更新插件。", pluginId);
        }

        return await _pluginHostManager.StartPluginAsync(plugin.Id, plugin.AssemblyPath, plugin.ManifestPath, cancellationToken);
    }

    /// <summary>
    /// 混合插件（kind=lua 且填 assembly）的命令库 DLL 锚点校验。
    /// 非混合插件恒通过；清单解析失败按不一致处理（清单锚点先行，此为防御深度）。
    /// </summary>
    private async Task<bool> VerifyHybridAssemblyAsync(Plugin plugin, CancellationToken cancellationToken)
    {
        string? currentSha;
        try
        {
            currentSha = await ReadHybridAssemblySha256Async(plugin, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        {
            return false;
        }

        if (currentSha is null) return true; // 非混合插件
        if (plugin.HybridAssemblySha256 is { } recorded)
        {
            return string.Equals(recorded, currentSha, StringComparison.OrdinalIgnoreCase);
        }

        // 旧数据无哈希：首查信任并补录
        plugin.HybridAssemblySha256 = currentSha;
        await _pluginRepository.UpdateAsync(plugin, cancellationToken);
        return true;
    }

    /// <summary>按清单 Assembly 字段解析命令库 DLL 并计算哈希；非混合插件返回 null。</summary>
    private async Task<string?> ReadHybridAssemblySha256Async(Plugin plugin, CancellationToken cancellationToken)
    {
        var manifestJson = await File.ReadAllTextAsync(plugin.ManifestPath, cancellationToken);
        var manifest = PluginSDK.PluginManifestJson.Deserialize(manifestJson);
        if (manifest?.IsHybrid != true || string.IsNullOrWhiteSpace(manifest.Assembly)) return null;

        var manifestDirectory = Path.GetDirectoryName(Path.GetFullPath(plugin.ManifestPath))!;
        var assemblyPath = PluginPackageLayout.ResolveEntryPath(manifestDirectory, manifest.Assembly,
            "插件清单 Assembly 越出插件目录，已拒绝启动。");
        if (!File.Exists(assemblyPath)) return null;
        return await ComputeFileSha256Async(assemblyPath, cancellationToken);
    }

    /// <summary>安装时计算混合插件命令库 DLL 的锚点哈希；非混合或 DLL 缺失返回 null。</summary>
    private static async Task<string?> ComputeHybridAssemblySha256Async(
        PluginSDK.PluginManifest manifest, string manifestDirectory, CancellationToken cancellationToken)
    {
        if (!manifest.IsHybrid || string.IsNullOrWhiteSpace(manifest.Assembly)) return null;
        var assemblyPath = PluginPackageLayout.ResolveEntryPath(manifestDirectory, manifest.Assembly,
            "插件清单 Assembly 越出插件目录，已拒绝安装。");
        if (!File.Exists(assemblyPath)) return null;
        return await ComputeFileSha256Async(assemblyPath, cancellationToken);
    }

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream, cancellationToken))
            .ToLowerInvariant();
    }

    public async Task<PluginOperationResult> UninstallPluginAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        try
        {
            var plugin = await _pluginRepository.GetByIdAsync(pluginId, cancellationToken);
            if (plugin == null)
            {
                return PluginOperationResult.ErrorResult("Plugin not found", pluginId);
            }

            await _pluginHostManager.StopPluginAsync(pluginId, cancellationToken);

            // 先删安装目录、后删数据库记录：目录被残留进程占用而删不掉时保留记录并返回失败，
            // 用户可以重试卸载；反过来先删记录会留下无主的安装目录，导致无法重新安装
            if (_installedPluginsPath is not null && PluginSDK.PluginId.IsValid(pluginId))
            {
                var installedDirectory = Path.Combine(_installedPluginsPath, pluginId);
                var managedManifest = Path.Combine(installedDirectory, Path.GetFileName(plugin.ManifestPath));
                if (IsSameOrInside(installedDirectory, plugin.ManifestPath)
                    && plugin.ManifestPath.Equals(managedManifest, StringComparison.OrdinalIgnoreCase)
                    && Directory.Exists(installedDirectory))
                {
                    try
                    {
                        await DeletePluginDirectoryAsync(installedDirectory, cancellationToken);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        return PluginOperationResult.ErrorResult(
                            $"插件安装目录被占用，无法删除：{ex.Message}。请关闭占用该目录的进程后重试卸载。",
                            "Uninstallation failed");
                    }
                }
            }

            await _pluginPermissionRepository.DeleteByPluginIdAsync(pluginId, cancellationToken);

            await _pluginRepository.DeleteAsync(pluginId, cancellationToken);

            await RecordSimpleAuditAsync(pluginId, PluginAuditKinds.Host, "plugin.uninstall",
                $"卸载插件 {plugin.Name}", new Dictionary<string, object?> { ["success"] = true },
                PluginAuditStatuses.Success);

            _grantSession.Forget(pluginId);

            return PluginOperationResult.SuccessResult("Plugin uninstalled successfully");
        }
        catch (Exception ex)
        {
            return PluginOperationResult.ErrorResult(ex.Message, "Uninstallation failed");
        }
    }

    private const int PluginDirectoryDeleteAttempts = 5;

    /// <summary>
    /// 删除插件安装目录。残留子进程退出与文件句柄释放需要短暂时间，失败时清理仍在目录内运行的进程并退避重试；
    /// 全部失败则抛出，由调用方决定保留安装记录或报告安装目录无法清理。
    /// </summary>
    private static async Task DeletePluginDirectoryAsync(string directory, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= PluginDirectoryDeleteAttempts) throw;
                // 前两次先给宿主/子进程退出的时间，仍失败再定向清理映像路径位于该目录内的残留进程
                if (attempt == 2) KillProcessesInDirectory(directory);
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), cancellationToken);
            }
        }
    }

    /// <summary>
    /// 终止映像路径位于插件安装目录内的残留进程（插件派生的额外进程）；只处理能读到映像路径且确实属于该目录的进程。
    /// </summary>
    private static void KillProcessesInDirectory(string directory)
    {
        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        }
        catch
        {
            return;
        }

        var currentPid = Environment.ProcessId;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id == currentPid) continue;
                try
                {
                    var imagePath = process.MainModule?.FileName;
                    if (string.IsNullOrEmpty(imagePath)) continue;
                    if (!PathGuard.IsInsideRoot(root, imagePath)) continue;
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // 进程已退出、无权限或系统进程：跳过
                }
            }
        }
    }

    public async Task<PluginOperationResult> EnablePluginAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        try
        {
            var plugin = await _pluginRepository.GetByIdAsync(pluginId, cancellationToken);
            if (plugin == null)
            {
                return PluginOperationResult.ErrorResult("Plugin not found", pluginId);
            }

            if (plugin.Enabled)
            {
                return PluginOperationResult.SuccessResult("Plugin already enabled");
            }

            plugin.Enabled = true;
            await _pluginRepository.UpdateAsync(plugin, cancellationToken);

            await RecordSimpleAuditAsync(pluginId, PluginAuditKinds.Host, "plugin.enable",
                $"启用插件 {plugin.Name}", new Dictionary<string, object?> { ["success"] = true },
                PluginAuditStatuses.Success);

            return PluginOperationResult.SuccessResult("Plugin enabled successfully");
        }
        catch (Exception ex)
        {
            return PluginOperationResult.ErrorResult(ex.Message, "Enable failed");
        }
    }

    public async Task<PluginOperationResult> DisablePluginAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        try
        {
            var plugin = await _pluginRepository.GetByIdAsync(pluginId, cancellationToken);
            if (plugin == null)
            {
                return PluginOperationResult.ErrorResult("Plugin not found", pluginId);
            }

            if (!plugin.Enabled)
            {
                return PluginOperationResult.SuccessResult("Plugin already disabled");
            }

            await _pluginHostManager.StopPluginAsync(pluginId, cancellationToken);

            plugin.Enabled = false;
            await _pluginRepository.UpdateAsync(plugin, cancellationToken);

            await RecordSimpleAuditAsync(pluginId, PluginAuditKinds.Host, "plugin.disable",
                $"停用插件 {plugin.Name}", new Dictionary<string, object?> { ["success"] = true },
                PluginAuditStatuses.Success);

            // 停用后本次会话的临时授权一并失效，重新启用需要重新授权
            _grantSession.Forget(pluginId);

            return PluginOperationResult.SuccessResult("Plugin disabled successfully");
        }
        catch (Exception ex)
        {
            return PluginOperationResult.ErrorResult(ex.Message, "Disable failed");
        }
    }

    public async Task<Plugin?> GetPluginAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        return await _pluginRepository.GetByIdAsync(pluginId, cancellationToken);
    }

    public async Task<List<Plugin>> GetAllPluginsAsync(CancellationToken cancellationToken = default)
    {
        return await _pluginRepository.GetAllAsync(cancellationToken);
    }

    public async Task<List<Plugin>> GetEnabledPluginsAsync(CancellationToken cancellationToken = default)
    {
        return await _pluginRepository.GetEnabledAsync(cancellationToken);
    }

    public async Task<PluginValidationResult> ValidateManifestAsync(string manifestPath, CancellationToken cancellationToken = default)
    {
        var result = new PluginValidationResult();

        try
        {
            if (!File.Exists(manifestPath))
            {
                result.Errors.Add("Manifest file not found");
                return result;
            }

            var manifestJson = await File.ReadAllTextAsync(manifestPath, cancellationToken);
            var manifest = PluginSDK.PluginManifestJson.Deserialize(manifestJson);

            if (manifest == null)
            {
                result.Errors.Add("Failed to parse manifest JSON");
                return result;
            }

            if (string.IsNullOrWhiteSpace(manifest.Id))
            {
                result.Errors.Add("Plugin Id is required");
            }
            else if (!PluginSDK.PluginId.IsValid(manifest.Id))
            {
                // Id 会拼进宿主数据目录路径，字符集不安全（含路径分隔符/遍历序列）直接拒绝安装
                result.Errors.Add($"Invalid plugin Id (allowed: ASCII letters, digits, '.', '_', '-'): {manifest.Id}");
            }

            if (string.IsNullOrWhiteSpace(manifest.Name))
            {
                result.Errors.Add("Plugin Name is required");
            }

            if (string.IsNullOrWhiteSpace(manifest.Version))
            {
                result.Errors.Add("Plugin Version is required");
            }
            else if (!IsValidVersion(manifest.Version))
            {
                result.Errors.Add($"Invalid version format: {manifest.Version}");
            }

            var isScript = manifest.IsScriptPlugin;

            if (manifest.IsWebPlugin)
            {
                if (manifest.Commands.Count > 0)
                {
                    result.Errors.Add("纯网页插件不能声明 commands；需要命令运行时请使用 lua 或 dotnet。");
                }
                if (!manifest.Ui.Pages.Any(page => PluginSDK.PluginUiPageKinds.IsWebView2(page.Kind)))
                {
                    result.Errors.Add("纯网页插件至少需要一个 kind 为 webView2 的页面。");
                }
            }
            else if (isScript)
            {
                if (string.IsNullOrWhiteSpace(manifest.Script))
                {
                    result.Errors.Add("Lua 插件必须声明 Script（入口脚本文件名，如 main.lua）");
                }
                else if (!manifest.Script.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
                {
                    result.Errors.Add($"Lua 插件入口脚本必须是 .lua 文件：{manifest.Script}");
                }

                // 混合插件：DLL 可选，声明了就必须存在
                if (!string.IsNullOrWhiteSpace(manifest.Assembly)
                    && !File.Exists(PluginPackageLayout.ResolveEntryPath(
                        Path.GetDirectoryName(manifestPath) ?? ".", manifest.Assembly)))
                {
                    result.Errors.Add($"混合插件声明的程序集不存在：{manifest.Assembly}");
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(manifest.Assembly))
                {
                    result.Errors.Add("Plugin Assembly is required");
                }

                if (string.IsNullOrWhiteSpace(manifest.EntryType))
                {
                    result.Errors.Add("Plugin EntryType is required");
                }
            }

            // 契约版本不兼容时直接拒绝安装：避免宿主加载到无法工作的插件后静默失败
            if (!PluginSDK.PluginSdkInfo.IsCompatible(manifest.ApiVersion))
            {
                result.Errors.Add(
                    $"插件要求 SDK 版本 {manifest.ApiVersion}，当前宿主为 {PluginSDK.PluginSdkInfo.Version}（仅兼容主版本 {PluginSDK.PluginSdkInfo.MajorVersion}）");
            }

            if (manifest.PermissionMode == PluginSDK.PluginPermissionMode.FullAccess)
            {
                result.Warnings.Add("Plugin requests Full Access mode - requires user approval");
            }

            if (manifest.RequestedPermissions.Count > 0)
            {
                result.Warnings.Add($"Plugin requests {manifest.RequestedPermissions.Count} permissions");
            }

            foreach (var eventName in manifest.Events)
            {
                if (!PluginSDK.PluginEventNames.IsKnown(eventName))
                {
                    result.Errors.Add(
                        $"未知事件名：{eventName}（支持：{string.Join("、", PluginSDK.PluginEventNames.All)}）");
                }
            }

            foreach (var permission in manifest.RequestedPermissions)
            {
                if (!PluginSDK.PluginPermissions.IsKnown(permission))
                {
                    result.Warnings.Add($"未知权限标识：{permission}（不会自动授予，界面按自定义权限显示）");
                }
            }

            ValidateUiContributions(manifest.Ui, Path.GetDirectoryName(manifestPath) ?? ".", result);

            var manifestDirectory = Path.GetDirectoryName(manifestPath);
            if (!string.IsNullOrEmpty(manifestDirectory) && !string.IsNullOrWhiteSpace(manifest.EntryFile))
            {
                var entryPath = PluginPackageLayout.ResolveEntryPath(manifestDirectory, manifest.EntryFile);
                if (!File.Exists(entryPath))
                {
                    result.Errors.Add(manifest.IsScriptPlugin
                        ? $"插件入口脚本不存在：{manifest.EntryFile}"
                        : $"Plugin assembly not found: {manifest.EntryFile}");
                }
            }

            result.IsValid = result.Errors.Count == 0;
            return result;
        }
        catch (Exception ex)
        {
            result.Errors.Add($"Validation error: {ex.Message}");
            return result;
        }
    }

    public async Task<PluginManifestPreview?> GetManifestPreviewAsync(string manifestPath, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!File.Exists(manifestPath)) return null;
            await using var stream = File.OpenRead(manifestPath);
            var manifest = await JsonSerializer.DeserializeAsync<PluginSDK.PluginManifest>(
                stream,
                PluginSDK.PluginManifestJson.Options,
                cancellationToken);
            if (manifest == null) return null;
            return new PluginManifestPreview
            {
                Name = manifest.Name,
                Version = manifest.Version,
                Author = manifest.Author,
                Description = manifest.Description,
                PermissionMode = manifest.PermissionMode.ToString(),
                RequestedPermissions = manifest.RequestedPermissions.ToArray(),
                Kind = PluginSDK.PluginKinds.Normalize(manifest.Kind)
            };
        }
        catch
        {
            return null;
        }
    }

    public Task<bool> CheckPermissionAsync(string pluginId, string permission, CancellationToken cancellationToken = default)
        => _permissionChecker.CheckAsync(pluginId, permission, cancellationToken);

    public async Task<PluginOperationResult> SetPermissionModeAsync(string pluginId, string permissionMode, CancellationToken cancellationToken = default)
    {
        try
        {
            var normalized = PluginSDK.PluginPermissions.NormalizeMode(permissionMode);
            if (normalized is null)
            {
                await RecordSimpleAuditAsync(
                    pluginId,
                    PluginAuditKinds.Security,
                    "permission.mode",
                    $"权限模式切换失败：无效的模式 {permissionMode}",
                    new Dictionary<string, object?> { ["requestedMode"] = permissionMode, ["success"] = false },
                    PluginAuditStatuses.Failed,
                    sensitive: true);
                return PluginOperationResult.ErrorResult(
                    $"无效的权限模式：{permissionMode}（支持 {PluginSDK.PluginPermissions.SandboxMode} / {PluginSDK.PluginPermissions.FullAccessMode}）",
                    pluginId);
            }

            var plugin = await _pluginRepository.GetByIdAsync(pluginId, cancellationToken);
            if (plugin == null)
            {
                return PluginOperationResult.ErrorResult("Plugin not found", pluginId);
            }

            if (string.Equals(plugin.PermissionMode, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return PluginOperationResult.SuccessResult("Permission mode unchanged");
            }

            var previousMode = plugin.PermissionMode;
            plugin.PermissionMode = normalized;
            await _pluginRepository.UpdateAsync(plugin, cancellationToken);

            // 宿主启动时下发权限快照：模式切换后停宿主，下次命令按新模式重启
            await _pluginHostManager.StopPluginAsync(pluginId, cancellationToken);

            await RecordSimpleAuditAsync(
                pluginId,
                PluginAuditKinds.Security,
                "permission.mode",
                $"权限模式切换：{previousMode} → {normalized}",
                new Dictionary<string, object?>
                {
                    ["previousMode"] = previousMode,
                    ["newMode"] = normalized,
                    ["success"] = true
                },
                PluginAuditStatuses.Success,
                sensitive: true);

            return PluginOperationResult.SuccessResult($"Permission mode set to {normalized}");
        }
        catch (Exception ex)
        {
            await RecordSimpleAuditAsync(
                pluginId,
                PluginAuditKinds.Security,
                "permission.mode",
                $"权限模式切换失败：{ex.Message}",
                new Dictionary<string, object?> { ["requestedMode"] = permissionMode, ["error"] = ex.Message, ["success"] = false },
                PluginAuditStatuses.Failed,
                sensitive: true);
            return PluginOperationResult.ErrorResult(ex.Message, "Set permission mode failed");
        }
    }

    public async Task<PluginOperationResult> SetMaxChildProcessesAsync(
        string pluginId,
        int maxChildProcesses,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (maxChildProcesses < 1 || maxChildProcesses > PluginSDK.PluginPermissions.MaxAllowedChildProcesses)
            {
                return PluginOperationResult.ErrorResult(
                    $"子进程数量上限须在 1 ~ {PluginSDK.PluginPermissions.MaxAllowedChildProcesses} 之间", pluginId);
            }

            var plugin = await _pluginRepository.GetByIdAsync(pluginId, cancellationToken);
            if (plugin == null)
            {
                return PluginOperationResult.ErrorResult("Plugin not found", pluginId);
            }

            if (!await CheckPermissionAsync(pluginId, PluginSDK.PluginPermissions.Subprocesses, cancellationToken))
            {
                await RecordSimpleAuditAsync(
                    pluginId,
                    PluginAuditKinds.Security,
                    "permission.child_process_limit",
                    $"子进程配额调整失败：未授予 {PluginSDK.PluginPermissions.Subprocesses} 权限",
                    new Dictionary<string, object?> { ["requestedLimit"] = maxChildProcesses, ["success"] = false },
                    PluginAuditStatuses.Failed,
                    sensitive: true);
                return PluginOperationResult.ErrorResult(
                    $"调整子进程上限前需先授予 {PluginSDK.PluginPermissions.Subprocesses} 权限", pluginId);
            }

            var previousLimit = plugin.MaxChildProcesses;
            if (previousLimit == maxChildProcesses)
            {
                return PluginOperationResult.SuccessResult("Child process limit unchanged");
            }

            plugin.MaxChildProcesses = maxChildProcesses;
            await _pluginRepository.UpdateAsync(plugin, cancellationToken);
            await _pluginHostManager.StopPluginAsync(pluginId, cancellationToken);

            await RecordSimpleAuditAsync(
                pluginId,
                PluginAuditKinds.Security,
                "permission.child_process_limit",
                $"子进程配额调整：{previousLimit} → {maxChildProcesses}",
                new Dictionary<string, object?>
                {
                    ["previousLimit"] = previousLimit,
                    ["newLimit"] = maxChildProcesses,
                    ["success"] = true
                },
                PluginAuditStatuses.Success,
                sensitive: true);

            return PluginOperationResult.SuccessResult($"Child process limit set to {maxChildProcesses}");
        }
        catch (Exception ex)
        {
            await RecordSimpleAuditAsync(
                pluginId,
                PluginAuditKinds.Security,
                "permission.child_process_limit",
                $"子进程配额调整失败：{ex.Message}",
                new Dictionary<string, object?> { ["requestedLimit"] = maxChildProcesses, ["error"] = ex.Message, ["success"] = false },
                PluginAuditStatuses.Failed,
                sensitive: true);
            return PluginOperationResult.ErrorResult(ex.Message, "Set child process limit failed");
        }
    }

    public async Task<IReadOnlyList<PluginReadPath>> GetReadPathsAsync(string pluginId, CancellationToken cancellationToken = default)
        => await _pluginRepository.GetReadPathsAsync(pluginId, cancellationToken);

    public async Task<PluginOperationResult> AddReadPathAsync(string pluginId, string path, CancellationToken cancellationToken = default)
    {
        try
        {
            var plugin = await _pluginRepository.GetByIdAsync(pluginId, cancellationToken);
            if (plugin is null) return PluginOperationResult.ErrorResult("Plugin not found", pluginId);

            if (!await CheckPermissionAsync(pluginId, PluginSDK.PluginPermissions.SteamAccess, cancellationToken))
            {
                return PluginOperationResult.ErrorResult(
                    $"添加只读位置前需先授予 {PluginSDK.PluginPermissions.SteamAccess} 权限", pluginId);
            }

            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                return PluginOperationResult.ErrorResult("请填写有效的绝对路径", pluginId);

            var full = Path.GetFullPath(path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var isDirectory = Directory.Exists(full);
            if (!isDirectory && !File.Exists(full))
                return PluginOperationResult.ErrorResult("路径不存在", pluginId);

            var appDataPath = Environment.GetEnvironmentVariable("HD2MIMNT_RUNTIME_DATA_PATH")
                              ?? RuntimeDataPaths.GetDefaultApplicationDataPath();
            if (!IsSafeCustomReadPath(full, appDataPath, AppDomain.CurrentDomain.BaseDirectory))
                return PluginOperationResult.ErrorResult("该位置不允许加入插件只读白名单（系统目录或应用数据目录）", pluginId);

            var existing = await _pluginRepository.GetReadPathsAsync(pluginId, cancellationToken);
            if (existing.Any(p => string.Equals(p.Path, full, StringComparison.OrdinalIgnoreCase)))
                return PluginOperationResult.SuccessResult("Read path already exists");

            await _pluginRepository.AddReadPathAsync(new PluginReadPath
            {
                PluginId = pluginId,
                Path = full,
                IsDirectory = isDirectory
            }, cancellationToken);

            await _pluginHostManager.StopPluginAsync(pluginId, cancellationToken);

            await RecordSimpleAuditAsync(
                pluginId,
                PluginAuditKinds.Security,
                "permission.read_path_add",
                $"追加插件 {plugin.Name} 只读位置：{full}",
                new Dictionary<string, object?> { ["path"] = full, ["isDirectory"] = isDirectory, ["success"] = true },
                PluginAuditStatuses.Success,
                sensitive: true);

            return PluginOperationResult.SuccessResult("Read path added");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return PluginOperationResult.ErrorResult($"路径无效：{ex.Message}", pluginId);
        }
        catch (Exception ex)
        {
            return PluginOperationResult.ErrorResult(ex.Message, "Add read path failed");
        }
    }

    public async Task<PluginOperationResult> RemoveReadPathAsync(string pluginId, string readPathId, CancellationToken cancellationToken = default)
    {
        try
        {
            var existing = await _pluginRepository.GetReadPathsAsync(pluginId, cancellationToken);
            var target = existing.FirstOrDefault(p => string.Equals(p.Id, readPathId, StringComparison.Ordinal));
            if (target is null) return PluginOperationResult.SuccessResult("Read path not found");

            await _pluginRepository.DeleteReadPathAsync(target.Id, cancellationToken);
            await _pluginHostManager.StopPluginAsync(pluginId, cancellationToken);

            await RecordSimpleAuditAsync(
                pluginId,
                PluginAuditKinds.Security,
                "permission.read_path_remove",
                $"移除插件只读位置：{target.Path}",
                new Dictionary<string, object?> { ["path"] = target.Path, ["success"] = true },
                PluginAuditStatuses.Success,
                sensitive: true);

            return PluginOperationResult.SuccessResult("Read path removed");
        }
        catch (Exception ex)
        {
            return PluginOperationResult.ErrorResult(ex.Message, "Remove read path failed");
        }
    }

    /// <summary>阻止把系统目录、应用安装目录或应用数据目录（含数据库与凭据）加入插件只读白名单。</summary>
    internal bool IsSafeCustomReadPath(string fullPath, string? appDataPath, string? appBaseDirectory)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(root)) return false;
        var trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(trimmed, root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return false;

        var forbidden = new List<string>();
        var systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
        if (!string.IsNullOrWhiteSpace(systemRoot)) forbidden.Add(systemRoot);
        if (OperatingSystem.IsWindows())
        {
            forbidden.Add(@"C:\Program Files");
            forbidden.Add(@"C:\Program Files (x86)");
            forbidden.Add(@"C:\ProgramData");
        }
        if (!string.IsNullOrWhiteSpace(appDataPath)) forbidden.Add(appDataPath);
        if (!string.IsNullOrWhiteSpace(appBaseDirectory)) forbidden.Add(appBaseDirectory);
        if (!string.IsNullOrWhiteSpace(_installedPluginsPath)) forbidden.Add(_installedPluginsPath);

        return forbidden.All(dir => !IsUnderDirectory(fullPath, dir));
    }

    private static bool IsUnderDirectory(string path, string parent)
    {
        try
        {
            var relative = Path.GetRelativePath(parent, path);
            return relative != ".."
                   && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                   && !Path.IsPathRooted(relative);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public async Task<PluginOperationResult> GrantPermissionAsync(string pluginId, string permission, CancellationToken cancellationToken = default)
    {
        try
        {
            var plugin = await _pluginRepository.GetByIdAsync(pluginId, cancellationToken);
            if (plugin == null)
            {
                return PluginOperationResult.ErrorResult("Plugin not found", pluginId);
            }

            // 子进程权限授予时补上默认配额（上限仍可在权限页调节）
            if (string.Equals(permission, PluginSDK.PluginPermissions.Subprocesses, StringComparison.OrdinalIgnoreCase)
                && plugin.MaxChildProcesses <= 0)
            {
                plugin.MaxChildProcesses = PluginSDK.PluginPermissions.DefaultMaxChildProcesses;
                await _pluginRepository.UpdateAsync(plugin, cancellationToken);
            }

            var permissions = await _pluginPermissionRepository.GetByPluginIdAsync(pluginId, cancellationToken);
            var existingPermission = permissions.FirstOrDefault(p => p.Permission == permission);

            if (existingPermission != null)
            {
                if (existingPermission.Granted)
                {
                    return PluginOperationResult.SuccessResult("Permission already granted");
                }

                existingPermission.Granted = true;
                existingPermission.GrantedAt = DateTime.UtcNow;
                await _pluginPermissionRepository.UpdateAsync(existingPermission, cancellationToken);
            }
            else
            {
                var newPermission = new PluginPermission
                {
                    Id = Guid.NewGuid().ToString(),
                    PluginId = pluginId,
                    Permission = permission,
                    Granted = true,
                    GrantedAt = DateTime.UtcNow
                };

                await _pluginPermissionRepository.AddAsync(newPermission, cancellationToken);
            }

            // 权限快照在宿主启动时下发：授予后停宿主，下次命令以新快照重启
            await _pluginHostManager.StopPluginAsync(pluginId, cancellationToken);

            await RecordSimpleAuditAsync(pluginId, PluginAuditKinds.Security, "permission.grant",
                $"授予插件 {plugin.Name} 权限 {permission}",
                new Dictionary<string, object?> { ["permission"] = permission, ["success"] = true },
                PluginAuditStatuses.Success, sensitive: true);

            return PluginOperationResult.SuccessResult("Permission granted successfully");
        }
        catch (Exception ex)
        {
            return PluginOperationResult.ErrorResult(ex.Message, "Grant permission failed");
        }
    }

    public async Task<PluginOperationResult> RevokePermissionAsync(string pluginId, string permission, CancellationToken cancellationToken = default)
    {
        try
        {
            var plugin = await _pluginRepository.GetByIdAsync(pluginId, cancellationToken);
            if (plugin == null)
            {
                return PluginOperationResult.ErrorResult("Plugin not found", pluginId);
            }

            var permissions = await _pluginPermissionRepository.GetByPluginIdAsync(pluginId, cancellationToken);
            var existingPermission = permissions.FirstOrDefault(p => p.Permission == permission);

            if (existingPermission == null)
            {
                return PluginOperationResult.SuccessResult("Permission not found");
            }

            if (!existingPermission.Granted)
            {
                return PluginOperationResult.SuccessResult("Permission already revoked");
            }

            existingPermission.Granted = false;
            existingPermission.GrantedAt = null;
            await _pluginPermissionRepository.UpdateAsync(existingPermission, cancellationToken);

            // 撤销子进程权限时同步清零配额，避免再次授权时沿用旧上限
            if (string.Equals(permission, PluginSDK.PluginPermissions.Subprocesses, StringComparison.OrdinalIgnoreCase)
                && plugin.MaxChildProcesses > 0)
            {
                plugin.MaxChildProcesses = 0;
                await _pluginRepository.UpdateAsync(plugin, cancellationToken);
            }

            // 长驻宿主持有启动时的权限快照：撤销后停宿主，下次命令以新快照重启
            await _pluginHostManager.StopPluginAsync(pluginId, cancellationToken);

            await RecordSimpleAuditAsync(pluginId, PluginAuditKinds.Security, "permission.revoke",
                $"撤销插件 {plugin.Name} 权限 {permission}",
                new Dictionary<string, object?> { ["permission"] = permission, ["success"] = true },
                PluginAuditStatuses.Success, sensitive: true);

            return PluginOperationResult.SuccessResult("Permission revoked successfully");
        }
        catch (Exception ex)
        {
            return PluginOperationResult.ErrorResult(ex.Message, "Revoke permission failed");
        }
    }

    public async Task<List<PluginPermission>> GetPluginPermissionsAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        return await _pluginPermissionRepository.GetByPluginIdAsync(pluginId, cancellationToken);
    }

    public async Task<List<PluginCommandInfo>> GetPluginCommandsAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        var plugin = await _pluginRepository.GetByIdAsync(pluginId, cancellationToken);
        return await ReadDeclaredCommandsAsync(plugin?.ManifestPath, cancellationToken);
    }

    /// <summary>
    /// 读取 manifest 中声明的命令；文件缺失或格式异常时按“无命令”处理，
    /// 不让单个损坏的清单阻断插件列表展示。
    /// </summary>
    private static async Task<List<PluginCommandInfo>> ReadDeclaredCommandsAsync(
        string? manifestPath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
        {
            return new List<PluginCommandInfo>();
        }

        try
        {
            await using var stream = File.OpenRead(manifestPath);
            var manifest = await JsonSerializer.DeserializeAsync<PluginSDK.PluginManifest>(
                stream,
                PluginSDK.PluginManifestJson.Options,
                cancellationToken);

            return manifest?.Commands
                .Where(c => !string.IsNullOrWhiteSpace(c.Name))
                .Select(c => new PluginCommandInfo
                {
                    Name = c.Name,
                    DisplayName = string.IsNullOrWhiteSpace(c.DisplayName) ? c.Name : c.DisplayName,
                    Description = c.Description,
                    RequiredPermission = c.RequiredPermission,
                    Placement = PluginSDK.PluginCommandPlacements.Normalize(c.Placement)
                })
                .ToList() ?? new List<PluginCommandInfo>();
        }
        catch
        {
            return new List<PluginCommandInfo>();
        }
    }

    public async Task<List<PluginCommandContribution>> GetContributedCommandsAsync(
        string placement,
        CancellationToken cancellationToken = default)
    {
        var target = PluginSDK.PluginCommandPlacements.Normalize(placement);
        var contributions = new List<PluginCommandContribution>();

        var plugins = await _pluginRepository.GetEnabledAsync(cancellationToken);
        foreach (var plugin in plugins)
        {
            var commands = await ReadDeclaredCommandsAsync(plugin.ManifestPath, cancellationToken);
            foreach (var command in commands.Where(c => string.Equals(c.Placement, target, StringComparison.Ordinal)))
            {
                var granted = string.IsNullOrWhiteSpace(command.RequiredPermission)
                    || await CheckPermissionAsync(plugin.Id, command.RequiredPermission, cancellationToken);

                contributions.Add(new PluginCommandContribution
                {
                    PluginId = plugin.Id,
                    PluginName = plugin.Name,
                    Name = command.Name,
                    DisplayName = string.IsNullOrWhiteSpace(command.DisplayName) ? command.Name : command.DisplayName,
                    Description = command.Description,
                    RequiredPermission = command.RequiredPermission,
                    IsPermissionGranted = granted
                });
            }
        }

        return contributions;
    }

    public async Task<List<PluginUiBundle>> GetUiContributionsAsync(CancellationToken cancellationToken = default)
    {
        var bundles = new List<PluginUiBundle>();

        foreach (var plugin in await _pluginRepository.GetEnabledAsync(cancellationToken))
        {
            var manifest = await ReadManifestAsync(plugin.ManifestPath, cancellationToken);
            var ui = manifest?.Ui;
            if (manifest is null || ui is null)
            {
                continue;
            }

            // 界面贡献（含 web 插件的 WebView2 入口）全部来自清单内容，而纯网页插件从不启动宿主、
            // 不会经过启动时的锚点校验：清单与安装时不一致就跳过该插件的界面贡献，直到重新安装
            if (!await IsManifestAnchoredAsync(plugin, cancellationToken))
            {
                continue;
            }

            if (ui.Pages.Count == 0 && ui.Dialogs.Count == 0 && ui.Menus.Count == 0 && ui.Themes.Count == 0)
            {
                continue;
            }

            var granted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.Equals(plugin.PermissionMode, PluginSDK.PluginPermissions.FullAccessMode, StringComparison.OrdinalIgnoreCase))
            {
                // 完全访问模式下所有已知权限都视为已授予（含展开后的细粒度权限），
                // 避免声明式界面的 requiredPermission 门控把 FullAccess 插件的入口禁用。
                foreach (var definition in PluginSDK.PluginPermissions.All)
                {
                    granted.Add(definition.Id);
                }

                foreach (var permission in PluginSDK.PluginPermissions.Expand(manifest.RequestedPermissions))
                {
                    granted.Add(permission);
                }
            }
            else
            {
                foreach (var permission in await _pluginPermissionRepository.GetByPluginIdAsync(plugin.Id, cancellationToken))
                {
                    if (permission.Granted) granted.Add(permission.Permission);
                }
            }

            // 会话级授权（“仅本次允许”）不在数据库里，需要单独合并
            foreach (var permission in manifest.RequestedPermissions)
            {
                if (_grantSession.IsGranted(plugin.Id, permission)) granted.Add(permission);
            }

            bundles.Add(new PluginUiBundle
            {
                PluginId = plugin.Id,
                PluginName = plugin.Name,
                Ui = ui,
                ResourceRoot = Path.GetDirectoryName(plugin.ManifestPath) ?? string.Empty,
                GrantedPermissions = granted
            });
        }

        return bundles;
    }

    public async Task<List<PluginModelPreviewContribution>> GetModelPreviewContributionsAsync(
        CancellationToken cancellationToken = default)
    {
        var contributions = new List<PluginModelPreviewContribution>();
        foreach (var plugin in await _pluginRepository.GetEnabledAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var manifest = await ReadManifestAsync(plugin.ManifestPath, cancellationToken);
            var command = manifest?.ModelPreview?.MaterialShaderCommand?.Trim();
            // 纯网页插件没有命令运行时；材质着色器命令必须同时在 commands 里声明，
            // 否则 ExecutePluginCommandAsync 会拒绝执行，提前过滤可避免每次预览都白跑一趟。
            if (manifest is null || string.IsNullOrEmpty(command) || manifest.IsWebPlugin)
            {
                continue;
            }

            var declared = manifest.Commands.FirstOrDefault(c =>
                string.Equals(c.Name, command, StringComparison.OrdinalIgnoreCase));
            if (declared is null)
            {
                _logger?.LogWarning(
                    "插件 {PluginId} 声明了模型预览材质着色器命令 '{Command}'，但 commands 中未找到对应声明，已忽略",
                    plugin.Id, command);
                continue;
            }

            // 与声明式界面贡献一致：清单内容被改动（与安装锚点不一致）时不再采信
            if (!await IsManifestAnchoredAsync(plugin, cancellationToken))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(declared.RequiredPermission) &&
                !await CheckPermissionAsync(plugin.Id, declared.RequiredPermission, cancellationToken))
            {
                continue;
            }

            contributions.Add(new PluginModelPreviewContribution
            {
                PluginId = plugin.Id,
                PluginName = plugin.Name,
                Command = declared.Name
            });
        }

        // 顺序固定，保证多个插件同时声明时由调用方取到的第一个可复现
        return contributions.OrderBy(static item => item.PluginId, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// 校验声明式界面贡献：id 唯一、菜单必须能落到命令或浮窗、引用的浮窗必须存在。
    /// 这些错误会让插件装上却点不动，因此在安装阶段就拒绝。
    /// </summary>
    private static void ValidateUiContributions(
        PluginSDK.PluginUiContributions ui,
        string manifestDirectory,
        PluginValidationResult result)
    {
        var pageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var page in ui.Pages)
        {
            if (string.IsNullOrWhiteSpace(page.Id))
            {
                result.Errors.Add("ui.pages[].id 不能为空");
                continue;
            }

            if (!pageIds.Add(page.Id))
            {
                result.Errors.Add($"页面 id 重复：{page.Id}");
            }

            if (string.IsNullOrWhiteSpace(page.Title))
            {
                result.Warnings.Add($"页面 {page.Id} 缺少标题，将显示插件名称");
            }

            if (PluginSDK.PluginUiPageKinds.IsWebView2(page.Kind))
            {
                if (string.IsNullOrWhiteSpace(page.Entry))
                {
                    result.Errors.Add($"WebView2 页面 {page.Id} 必须声明 entry（相对插件目录的 HTML 文件）");
                }
                else if (Path.IsPathRooted(page.Entry) || page.Entry.Contains(':'))
                {
                    result.Errors.Add($"WebView2 页面入口必须是插件目录内的相对路径：{page.Entry}");
                }
                else if (!page.Entry.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                         && !page.Entry.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
                {
                    result.Errors.Add($"WebView2 页面入口必须是 .html 或 .htm 文件：{page.Entry}");
                }
                else
                {
                    try
                    {
                        var entryPath = PathGuard.ResolveInsideRoot(
                            manifestDirectory,
                            Path.Combine(manifestDirectory, page.Entry),
                            "WebView2 页面入口越出插件目录。");
                        if (!File.Exists(entryPath))
                        {
                            result.Errors.Add($"WebView2 页面入口不存在：{page.Entry}");
                        }
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException)
                    {
                        result.Errors.Add(ex.Message);
                    }
                }
            }
            else if (!string.Equals(page.Kind, PluginSDK.PluginUiPageKinds.Declarative, StringComparison.OrdinalIgnoreCase))
            {
                result.Errors.Add($"页面 {page.Id} 的 kind 不受支持：{page.Kind}");
            }
            else if (page.Blocks.Count == 0)
            {
                result.Warnings.Add($"页面 {page.Id} 没有任何区块");
            }
        }

        var dialogIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dialog in ui.Dialogs)
        {
            if (string.IsNullOrWhiteSpace(dialog.Id))
            {
                result.Errors.Add("ui.dialogs[].id 不能为空");
                continue;
            }

            if (!dialogIds.Add(dialog.Id))
            {
                result.Errors.Add($"浮窗 id 重复：{dialog.Id}");
            }

            if (dialog.Blocks.Count == 0)
            {
                result.Warnings.Add($"浮窗 {dialog.Id} 没有任何区块");
            }
        }

        var menuIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var menu in ui.Menus)
        {
            if (string.IsNullOrWhiteSpace(menu.Id))
            {
                result.Errors.Add("ui.menus[].id 不能为空");
            }
            else if (!menuIds.Add(menu.Id))
            {
                result.Errors.Add($"菜单项 id 重复：{menu.Id}");
            }

            if (string.IsNullOrWhiteSpace(menu.Command) && string.IsNullOrWhiteSpace(menu.Dialog))
            {
                result.Errors.Add($"菜单项 {menu.Id} 需要 command 或 dialog 之一");
            }

            if (!string.IsNullOrWhiteSpace(menu.Dialog) && !dialogIds.Contains(menu.Dialog))
            {
                result.Errors.Add($"菜单项 {menu.Id} 引用了不存在的浮窗：{menu.Dialog}");
            }
        }

        foreach (var theme in ui.Themes)
        {
            if (string.IsNullOrWhiteSpace(theme.Id) || string.IsNullOrWhiteSpace(theme.Name))
            {
                result.Errors.Add("ui.themes[] 需要 id 与 name");
            }

            if (theme.Tokens.Count == 0)
            {
                result.Warnings.Add($"主题 {theme.Id} 没有任何令牌");
            }
        }

        var total = ui.Pages.Count + ui.Dialogs.Count + ui.Menus.Count + ui.Themes.Count;
        if (total > 0)
        {
            result.Warnings.Add($"插件声明了 {total} 项界面贡献（页面/浮窗/菜单/主题）");
        }
    }

    /// <summary>清单与安装时记录的哈希是否一致；没有记录（旧数据）或文件缺失时不在本处判定，返回 true。</summary>
    private async Task<bool> IsManifestAnchoredAsync(Plugin plugin, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(plugin.ManifestSha256) || !File.Exists(plugin.ManifestPath))
        {
            return true;
        }

        try
        {
            var current = await ComputeFileSha256Async(plugin.ManifestPath, cancellationToken);
            return string.Equals(plugin.ManifestSha256, current, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>读取 manifest；文件缺失或损坏时返回 null，不影响其它插件展示。</summary>
    private static async Task<PluginSDK.PluginManifest?> ReadManifestAsync(
        string? manifestPath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(manifestPath);
            return await JsonSerializer.DeserializeAsync<PluginSDK.PluginManifest>(
                stream,
                PluginSDK.PluginManifestJson.Options,
                cancellationToken);
        }
        catch
        {
            return null;
        }
    }

    public async Task<PluginOperationResult> ExecutePluginCommandAsync(string pluginId, string command, string? arguments = null, CancellationToken cancellationToken = default)
    {
        var gate = _commandGates.GetOrAdd(pluginId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await ExecutePluginCommandCoreAsync(pluginId, command, arguments, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    // 宿主每个插件进程只接受一个当前命令；在服务层串行化，避免网页或其它入口并发调用互相取消。
    private async Task<PluginOperationResult> ExecutePluginCommandCoreAsync(string pluginId, string command, string? arguments, CancellationToken cancellationToken)
    {
        var startedAt = DateTime.UtcNow;
        var traceId = Guid.NewGuid().ToString("N");
        // 界面（声明式按钮 / WebView2 window.hd2.invoke）发起的命令在参数里带 ui.actionId，据此区分来源
        var uiActionId = TryGetUiActionId(arguments);
        try
        {
            var plugin = await _pluginRepository.GetByIdAsync(pluginId, cancellationToken);
            if (plugin == null)
            {
                await RecordCommandAuditAsync(pluginId, traceId, command, arguments, uiActionId, PluginAuditStatuses.Failed, "Plugin not found", startedAt);
                return PluginOperationResult.ErrorResult("Plugin not found", pluginId);
            }

            if (!plugin.Enabled)
            {
                await RecordCommandAuditAsync(pluginId, traceId, command, arguments, uiActionId, PluginAuditStatuses.Denied, "Plugin is disabled", startedAt);
                return PluginOperationResult.ErrorResult("Plugin is disabled", pluginId);
            }

            var manifest = await ReadManifestAsync(plugin.ManifestPath, cancellationToken);
            if (manifest?.IsWebPlugin == true)
            {
                const string message = "纯网页插件没有命令运行时；需要执行命令请改用 lua 或 dotnet。";
                await RecordCommandAuditAsync(pluginId, traceId, command, arguments, uiActionId, PluginAuditStatuses.Denied, message, startedAt);
                return PluginOperationResult.ErrorResult(message);
            }

            var declared = await ReadDeclaredCommandsAsync(plugin.ManifestPath, cancellationToken);
            var descriptor = declared.FirstOrDefault(
                c => string.Equals(c.Name, command, StringComparison.OrdinalIgnoreCase));

            if (descriptor == null)
            {
                var message = $"插件未声明命令 '{command}'";
                await RecordCommandAuditAsync(pluginId, traceId, command, arguments, uiActionId, PluginAuditStatuses.Denied, message, startedAt);
                return PluginOperationResult.ErrorResult(message, pluginId);
            }

            // 受控入口的最小权限落地：命令声明的权限未授予时不启动宿主
            if (!string.IsNullOrWhiteSpace(descriptor.RequiredPermission) &&
                !await CheckPermissionAsync(pluginId, descriptor.RequiredPermission, cancellationToken))
            {
                var message = $"缺少权限 '{descriptor.RequiredPermission}'，已拒绝执行命令 '{command}'";
                await RecordCommandAuditAsync(pluginId, traceId, command, arguments, uiActionId, PluginAuditStatuses.Denied, message, startedAt);
                return PluginOperationResult.ErrorResult(message, pluginId);
            }

            var history = new PluginExecutionHistory
            {
                Id = Guid.NewGuid().ToString(),
                PluginId = pluginId,
                Command = command,
                StartTime = DateTime.UtcNow,
                Status = "Running"
            };

            await _pluginExecutionRepository.AddAsync(history, cancellationToken);

            // 本次命令及其内部 AI / 数据 / 存储 / 配置等子调用共享同一追踪标识
            using var auditScope = _auditContext.BeginTrace(pluginId, traceId);

            // 命令执行前按需拉起宿主；启动失败要落历史，避免留下永久 Running 记录
            var alreadyRunning = _pluginHostManager.GetRunningPlugins()
                ?.Any(p => string.Equals(p.PluginId, pluginId, StringComparison.Ordinal)) == true;

            if (!alreadyRunning)
            {
                var startResult = await StartPluginAsync(pluginId, cancellationToken);
                if (!startResult.Success)
                {
                    history.EndTime = DateTime.UtcNow;
                    history.Status = "Failed";
                    history.Error = startResult.Error ?? startResult.Message;
                    await _pluginExecutionRepository.UpdateAsync(history, cancellationToken);
                    await RecordCommandAuditAsync(pluginId, traceId, command, arguments, uiActionId, PluginAuditStatuses.Failed, startResult.Error ?? startResult.Message, startedAt);
                    return startResult;
                }
            }

            var result = await _pluginHostManager.ExecutePluginCommandAsync(pluginId, command, arguments, cancellationToken);

            history.EndTime = DateTime.UtcNow;
            history.Status = result.Success ? "Completed" : "Failed";
            history.Result = result.Message;
            history.Error = result.Error;

            await _pluginExecutionRepository.UpdateAsync(history, cancellationToken);

            await RecordCommandAuditAsync(
                pluginId,
                traceId,
                command,
                arguments,
                uiActionId,
                result.Success ? PluginAuditStatuses.Success : PluginAuditStatuses.Failed,
                result.Success ? null : (result.Error ?? result.Message),
                startedAt);

            return result;
        }
        catch (Exception ex)
        {
            await RecordCommandAuditAsync(pluginId, traceId, command, arguments, uiActionId, PluginAuditStatuses.Failed, ex.Message, startedAt);
            return PluginOperationResult.ErrorResult(ex.Message, "Execution failed");
        }
    }

    public async Task<List<PluginExecutionHistory>> GetExecutionHistoryAsync(string pluginId, int limit = 100, int offset = 0, CancellationToken cancellationToken = default)
    {
        return await _pluginExecutionRepository.GetByPluginIdAsync(pluginId, limit, offset, cancellationToken);
    }

    public PluginSandboxStatus GetSandboxStatus(string pluginId)
        => _pluginHostManager.GetSandboxStatus(pluginId);

    public Task<List<PluginAuditEntry>> GetAuditEntriesAsync(string pluginId, int limit = 0, int offset = 0, CancellationToken cancellationToken = default)
        => _auditService is null
            ? Task.FromResult(new List<PluginAuditEntry>())
            : _auditService.GetEntriesAsync(pluginId, limit, offset, cancellationToken);

    public Task<PluginAuditIntegrity> VerifyAuditIntegrityAsync(string pluginId, CancellationToken cancellationToken = default)
        => _auditService is null
            ? Task.FromResult(PluginAuditIntegrity.Ok(0))
            : _auditService.VerifyIntegrityAsync(pluginId, cancellationToken);

    public Task<int> ClearAuditEntriesAsync(string pluginId, int keepLatest = 0, CancellationToken cancellationToken = default)
        => _auditService is null
            ? Task.FromResult(0)
            : _auditService.TrimAsync(pluginId, keepLatest, cancellationToken);

    public Task<int> ClearExecutionHistoryAsync(string pluginId, int keepLatest = 0, CancellationToken cancellationToken = default)
        => _pluginExecutionRepository.TrimAsync(pluginId, keepLatest, cancellationToken);

    public Task RecordUiOperationAsync(
        string pluginId,
        string kind,
        string action,
        string? summary = null,
        string? detailJson = null,
        CancellationToken cancellationToken = default)
    {
        if (_auditService is null || string.IsNullOrWhiteSpace(pluginId))
        {
            return Task.CompletedTask;
        }

        var traceId = Guid.NewGuid().ToString("N");
        return _auditService.RecordAsync(new PluginAuditEntry
        {
            Id = traceId,
            TraceId = traceId,
            PluginId = pluginId,
            Kind = string.IsNullOrWhiteSpace(kind) ? PluginAuditKinds.Ui : kind,
            Action = action,
            Summary = string.IsNullOrWhiteSpace(summary) ? action : summary,
            DetailJson = detailJson,
            Status = PluginAuditStatuses.Success,
            StartedAt = DateTime.UtcNow
        }, cancellationToken);
    }

    private static readonly JsonSerializerOptions AuditJsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>从命令参数中提取界面动作标识（声明式按钮 / WebView2 window.hd2.invoke 统一携带 ui.actionId）。</summary>
    private static string? TryGetUiActionId(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("ui", out var ui)
                && ui.ValueKind == JsonValueKind.Object
                && ui.TryGetProperty("actionId", out var actionId)
                && actionId.ValueKind == JsonValueKind.String)
            {
                return actionId.GetString();
            }
        }
        catch (JsonException)
        {
            // 非法 JSON 参数由宿主侧处理，这里只是尽力提取来源信息
        }

        return null;
    }

    private static string TruncateForAudit(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value ?? string.Empty;
        }

        return value[..maxLength] + "…";
    }

    private static string SerializeAuditDetail(object detail)
        => JsonSerializer.Serialize(detail, AuditJsonOptions);

    private async Task RecordCommandAuditAsync(
        string pluginId,
        string traceId,
        string command,
        string? arguments,
        string? uiActionId,
        string status,
        string? error,
        DateTime startedAt)
    {
        if (_auditService is null)
        {
            return;
        }

        var isUi = uiActionId is not null;
        var kind = isUi ? PluginAuditKinds.Ui : PluginAuditKinds.Command;
        var summary = status switch
        {
            PluginAuditStatuses.Success => isUi ? $"界面操作 {uiActionId} 调用命令 {command}" : $"执行命令 {command}",
            PluginAuditStatuses.Denied => $"拒绝{(isUi ? $"界面操作 {uiActionId} 调用" : "执行")}命令 {command}：{error}",
            _ => $"{(isUi ? $"界面操作 {uiActionId} 调用" : "执行")}命令 {command} 失败：{error}"
        };

        await _auditService.RecordAsync(new PluginAuditEntry
        {
            Id = traceId,
            TraceId = traceId,
            PluginId = pluginId,
            Kind = kind,
            Action = command,
            Summary = summary,
            DetailJson = SerializeAuditDetail(new Dictionary<string, object?>
            {
                ["command"] = command,
                ["origin"] = isUi ? "ui" : "api",
                ["uiActionId"] = uiActionId,
                ["argumentsPreview"] = TruncateForAudit(arguments, 800),
                ["status"] = status,
                ["error"] = error
            }),
            Status = status,
            StartedAt = startedAt,
            DurationMs = Math.Max(0, (long)(DateTime.UtcNow - startedAt).TotalMilliseconds)
        });
    }

    private async Task RecordEventAuditAsync(
        string pluginId,
        string traceId,
        string eventName,
        string? payloadJson,
        string status,
        string? error,
        DateTime startedAt)
    {
        if (_auditService is null)
        {
            return;
        }

        var summary = status switch
        {
            PluginAuditStatuses.Success => $"接收事件 {eventName}",
            PluginAuditStatuses.Denied => $"拒绝事件 {eventName}：{error}",
            _ => $"事件 {eventName} 处理失败：{error}"
        };

        await _auditService.RecordAsync(new PluginAuditEntry
        {
            Id = traceId,
            TraceId = traceId,
            PluginId = pluginId,
            Kind = PluginAuditKinds.Event,
            Action = eventName,
            Summary = summary,
            DetailJson = SerializeAuditDetail(new Dictionary<string, object?>
            {
                ["eventName"] = eventName,
                ["payloadPreview"] = TruncateForAudit(payloadJson, 600),
                ["status"] = status,
                ["error"] = error
            }),
            Status = status,
            StartedAt = startedAt,
            DurationMs = Math.Max(0, (long)(DateTime.UtcNow - startedAt).TotalMilliseconds)
        });
    }

    private async Task RecordSimpleAuditAsync(
        string pluginId,
        string kind,
        string action,
        string summary,
        object detail,
        string status,
        bool sensitive = false)
    {
        if (_auditService is null || string.IsNullOrWhiteSpace(pluginId))
        {
            return;
        }

        var traceId = Guid.NewGuid().ToString("N");
        await _auditService.RecordAsync(new PluginAuditEntry
        {
            Id = traceId,
            TraceId = traceId,
            PluginId = pluginId,
            Kind = kind,
            Action = action,
            Summary = summary,
            DetailJson = SerializeAuditDetail(detail),
            Status = status,
            IsSensitive = sensitive,
            StartedAt = DateTime.UtcNow
        });
    }

    /// <summary>单次事件处理的等待上限；超时由宿主管理器回收进程并返回明确错误。</summary>
    private static readonly TimeSpan EventDispatchTimeout = TimeSpan.FromSeconds(5);

    public async Task<PluginOperationResult> ExecutePluginEventAsync(
        string pluginId,
        string eventName,
        string? payloadJson = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = PluginSDK.PluginEventNames.Normalize(eventName);
        if (normalized is null)
        {
            return PluginOperationResult.ErrorResult($"未知事件：{eventName}", pluginId);
        }

        // 与命令共用同一把插件级串行门：宿主进程同一时刻只处理一条消息。
        // 事件不阻塞主流程：拿不到门说明插件正忙，直接跳过本次事件。
        var gate = _commandGates.GetOrAdd(pluginId, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken))
        {
            return PluginOperationResult.ErrorResult("插件正忙，事件已跳过", pluginId);
        }

        var startedAt = DateTime.UtcNow;
        var traceId = Guid.NewGuid().ToString("N");
        try
        {
            var plugin = await _pluginRepository.GetByIdAsync(pluginId, cancellationToken);
            if (plugin == null)
            {
                return PluginOperationResult.ErrorResult("Plugin not found", pluginId);
            }

            if (!plugin.Enabled)
            {
                return PluginOperationResult.SuccessResult("插件已停用，跳过事件");
            }

            var manifest = await ReadManifestAsync(plugin.ManifestPath, cancellationToken);
            if (manifest is null || manifest.IsWebPlugin)
            {
                return PluginOperationResult.SuccessResult("插件没有命令运行时，跳过事件");
            }

            if (!manifest.Events.Any(e =>
                    string.Equals(PluginSDK.PluginEventNames.Normalize(e), normalized, StringComparison.Ordinal)))
            {
                return PluginOperationResult.SuccessResult("插件未声明该事件，跳过");
            }

            if (!await CheckPermissionAsync(pluginId, PluginSDK.PluginPermissions.EventsReceive, cancellationToken))
            {
                var message = $"缺少权限 '{PluginSDK.PluginPermissions.EventsReceive}'，已跳过事件 '{normalized}'";
                await RecordEventAuditAsync(pluginId, traceId, normalized, payloadJson, PluginAuditStatuses.Denied, message, startedAt);
                return PluginOperationResult.ErrorResult(message, pluginId);
            }

            var history = new PluginExecutionHistory
            {
                Id = Guid.NewGuid().ToString(),
                PluginId = pluginId,
                Command = $"event:{normalized}",
                StartTime = DateTime.UtcNow,
                Status = "Running"
            };
            await _pluginExecutionRepository.AddAsync(history, cancellationToken);

            using var auditScope = _auditContext.BeginTrace(pluginId, traceId);

            var alreadyRunning = _pluginHostManager.GetRunningPlugins()
                ?.Any(p => string.Equals(p.PluginId, pluginId, StringComparison.Ordinal)) == true;

            if (!alreadyRunning)
            {
                var startResult = await StartPluginAsync(pluginId, cancellationToken);
                if (!startResult.Success)
                {
                    history.EndTime = DateTime.UtcNow;
                    history.Status = "Failed";
                    history.Error = startResult.Error ?? startResult.Message;
                    await _pluginExecutionRepository.UpdateAsync(history, cancellationToken);
                    await RecordEventAuditAsync(pluginId, traceId, normalized, payloadJson, PluginAuditStatuses.Failed, startResult.Error ?? startResult.Message, startedAt);
                    return startResult;
                }
            }

            var result = await _pluginHostManager.ExecutePluginEventAsync(
                pluginId, normalized, payloadJson, EventDispatchTimeout, cancellationToken);

            history.EndTime = DateTime.UtcNow;
            history.Status = result.Success ? "Completed" : "Failed";
            history.Result = result.Message;
            history.Error = result.Error;
            await _pluginExecutionRepository.UpdateAsync(history, cancellationToken);

            await RecordEventAuditAsync(
                pluginId,
                traceId,
                normalized,
                payloadJson,
                result.Success ? PluginAuditStatuses.Success : PluginAuditStatuses.Failed,
                result.Success ? null : (result.Error ?? result.Message),
                startedAt);

            return result;
        }
        catch (OperationCanceledException)
        {
            await RecordEventAuditAsync(pluginId, traceId, normalized, payloadJson, PluginAuditStatuses.Failed, "事件分发已取消", startedAt);
            return PluginOperationResult.ErrorResult("事件分发已取消", pluginId);
        }
        catch (Exception ex)
        {
            await RecordEventAuditAsync(pluginId, traceId, normalized, payloadJson, PluginAuditStatuses.Failed, ex.Message, startedAt);
            return PluginOperationResult.ErrorResult(ex.Message, "Event dispatch failed");
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 敏感权限：即使 Sandbox 安装也不自动授予，必须在权限对话框中显式勾选。
    /// ai.use 走主程序代理，插件本身拿不到密钥，但仍需用户知情授权。
    /// </summary>
    private static bool IsSensitivePermission(string permission)
        => PluginSDK.PluginPermissions.RequiresExplicitGrant(permission)
           || string.Equals(permission, PluginAiBroker.AiPermission, StringComparison.OrdinalIgnoreCase)
           || string.Equals(permission, nameof(PluginSDK.PluginPermission.UseAI), StringComparison.OrdinalIgnoreCase);

    private static bool IsValidVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return false;
        }

        var parts = version.Split('.');
        if (parts.Length < 2 || parts.Length > 4)
        {
            return false;
        }

        return parts.All(part => int.TryParse(part, out _));
    }
}
