using System.Text.Json;
using System.Text.Json.Nodes;
using HD2Mimnt.Core.Hd2IAS;
using HD2Mimnt.Core.IO;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.Migration;
using HD2Mimnt.Core.Services;
using HD2Mimnt.Core.Storage;
using HD2Mimnt.PluginSDK;
using Microsoft.Extensions.Logging;
using HD2Mimnt.Core.Analysis;

namespace HD2Mimnt.Application.Services;

public sealed record ModImportResult(Guid Id, bool Updated, string? DeploymentMessage = null, bool DeploymentIsWarning = false);

/// <summary>
/// Mod 管理服务
/// 协调 Mod 的导入、删除、搜索等操作
/// </summary>
public partial class ModService
{
    public sealed record MissingModCleanupResult(int RemovedCount, int SkippedCount, int FailedCount,
        IReadOnlyList<string> Errors);

    /// <summary>模组数据库记录已删除，但部分派生物或目录文件未能清理时发布。</summary>
    public sealed record ModCleanupWarning(Guid ModId, string ModName, string Path, string Message);

    private readonly IModRepository _modRepository;
    private readonly ModImportService _importService;
    private readonly ThumbnailService _thumbnailService;
    private readonly ILogger<ModService>? _logger;
    private readonly DeploymentService? _deploymentService;
    private readonly string _storageDirectory;
    private readonly ModMetadataStore _metadata;
    private readonly TagColorStore _tagColors;
    private readonly SettingsService? _settingsService;
    private readonly ProfileService? _profileService;
    private readonly IPluginEventDispatcher? _pluginEventDispatcher;
    private readonly SemaphoreSlim _hashGate = new(1, 1);
    private readonly SemaphoreSlim _mutationGate = new(1, 1);

    /// <summary>仅在查看缺失哈希的模组时补算，读取列表不扫描全部文件。</summary>
    public async Task<string> EnsureModHashAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _hashGate.WaitAsync(cancellationToken);
        try
        {
            var mod = await _modRepository.GetByIdAsync(id, cancellationToken)
                ?? throw new KeyNotFoundException("模组已不存在");
            if (!string.IsNullOrWhiteSpace(mod.Hash)) return mod.Hash;
            var (hash, fingerprint) = await Task.Run(
                () => ModHashService.CalculateWithFingerprintAsync(mod.Path, cancellationToken), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // 计算期间可能更新了其它模组信息，重新读取避免旧快照覆盖变更。
            mod = await _modRepository.GetByIdAsync(id, cancellationToken)
                ?? throw new KeyNotFoundException("模组已不存在");
            if (!string.IsNullOrWhiteSpace(mod.Hash)) return mod.Hash;
            mod.Hash = hash;
            mod.ContentFingerprint = fingerprint;
            await _modRepository.UpdateAsync(mod, cancellationToken);
            // 仅回填派生缓存，未改变模组内容；调用方直接更新详情，不能触发全库重载。
            return hash;
        }
        finally { _hashGate.Release(); }
    }

    public ModService(
        IModRepository modRepository,
        string storageDirectory,
        IArchiveExtractor archiveExtractor,
        ILogger<ModService>? logger = null,
        DeploymentService? deploymentService = null,
        string? tempDirectory = null,
        SettingsService? settingsService = null,
        ProfileService? profileService = null,
        IPluginEventDispatcher? pluginEventDispatcher = null)
    {
        _modRepository = modRepository;
        _settingsService = settingsService;
        _profileService = profileService;
        _pluginEventDispatcher = pluginEventDispatcher;
        _storageDirectory = storageDirectory;
        _metadata = new ModMetadataStore(storageDirectory, logger);
        _tagColors = new TagColorStore(storageDirectory, logger);
        _logger = logger;
        _deploymentService = deploymentService;

        // 初始化子服务
        var thumbnailsPath = Path.Combine(storageDirectory, "thumbnails");
        _importService = new ModImportService(_modRepository, storageDirectory, archiveExtractor, logger: logger,
            tempDirectory: tempDirectory, settingsService: settingsService);
        _importService.PreparedImportUpdateSink = UpdateFromPreparedImportAsync;
        _thumbnailService = new ThumbnailService(thumbnailsPath, logger);

    // 确保存储目录存在
    Directory.CreateDirectory(_storageDirectory);
    }

    /// <summary>模组库发生增删后触发，供 UI 层联动刷新各页面。</summary>
    public event EventHandler? ModsChanged;
    public event EventHandler? MetadataChanged;
    /// <summary>某个模组的未读提示被清除；库页与配置页的同一模组卡片需要同步隐藏。</summary>
    public event EventHandler<Guid>? NoticeDismissed;
    /// <summary>模组记录已删除但文件未完全清理；UI 应提示残留路径，避免静默留下孤儿目录。</summary>
    public event EventHandler<ModCleanupWarning>? FileCleanupFailed;

    private void RaiseModsChanged() => ModsChanged?.Invoke(this, EventArgs.Empty);

    #region Mod CRUD Operations

    public async Task<Mod> SetPlatformLinkAsync(Guid id, ModPlatformLink link,
        CancellationToken cancellationToken = default)
    {
        await _mutationGate.WaitAsync(cancellationToken);
        try
        {
            var mod = await _modRepository.GetByIdAsync(id, cancellationToken)
                ?? throw new KeyNotFoundException("模组已不存在，无法保存链接。");
            await LoadSourceAsync(mod, cancellationToken);
            var previous = mod.PlatformLink;
            if (previous?.PlatformId == link.PlatformId && previous.ModId == link.ModId && link.SupportsUpdates)
                link = link with { InstalledVersion = link.InstalledVersion ?? previous.InstalledVersion,
                    InstalledFileVersionId = previous.InstalledFileVersionId, InstalledWebsiteFileId = previous.InstalledWebsiteFileId,
                    AuthorUrl = link.AuthorUrl ?? previous.AuthorUrl };
            ModMetadataStore.Apply(mod, link);
            mod.LastUpdateCheck = null;
            mod.ModifiedAt = DateTime.UtcNow;
            await SaveLinkedModAsync(mod, cancellationToken);
            MetadataChanged?.Invoke(this, EventArgs.Empty);
            return mod;
        }
        finally { _mutationGate.Release(); }
    }

    /// <summary>新内容在独立目录准备；数据库提交成功后才删除旧内容，保留原 ID 和配置关联。</summary>
    public Task<ModReplacementResult> ReplaceFromArchiveAsync(Guid id, string archivePath,
        ModPlatformLink expectedLink, PlatformModFile file, CancellationToken cancellationToken = default,
        IProgress<ModImportProgress>? progress = null, string? installedWebsiteFileId = null,
        IProgress<DeploymentProgress>? deploymentProgress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file.Version);
        return ReplaceArchiveCoreAsync(id, archivePath, expectedLink, file, cancellationToken, progress,
            installedWebsiteFileId, deploymentProgress: deploymentProgress);
    }

    public Task<ModReplacementResult> UpdateFromLocalArchiveAsync(Guid id, string archivePath,
        CancellationToken cancellationToken = default, IProgress<ModImportProgress>? progress = null,
        IProgress<DeploymentProgress>? deploymentProgress = null)
        => ReplaceArchiveCoreAsync(id, archivePath, null, null, cancellationToken, progress, null,
            deploymentProgress: deploymentProgress);

    private async Task<ModReplacementResult> ReplaceArchiveCoreAsync(Guid id, string archivePath,
        ModPlatformLink? expectedLink, PlatformModFile? file, CancellationToken cancellationToken,
        IProgress<ModImportProgress>? progress, string? installedWebsiteFileId, bool forceReplacement = false,
        IProgress<DeploymentProgress>? deploymentProgress = null, string? explicitVersion = null)
    {
        var prepared = await _importService.PrepareModAsync(archivePath, cancellationToken, progress);
        return await CommitPreparedReplacementAsync(id, prepared, expectedLink, file, cancellationToken, progress,
            installedWebsiteFileId, forceReplacement, deploymentProgress, explicitVersion: explicitVersion);
    }

    /// <summary>导入命中同 GUID 时提交更新：保留原 ID、配置引用、版本历史和部署对账。</summary>
    private async Task<ModReplacementResult> UpdateFromPreparedImportAsync(Guid id, Mod prepared, ModPlatformLink? sourceLink,
        IProgress<ModImportProgress>? progress, CancellationToken cancellationToken)
    {
        // 先归入目标 ID，缩略图直接写到当前模组的文件名上，避免留下本次临时编号的孤儿缩略图。
        prepared.Id = id;
        var replacement = await CommitPreparedReplacementAsync(id, prepared, null, null, cancellationToken, progress, null,
            forceReplacement: false, deploymentProgress: null, requirePatch: false);
        // 同 GUID 导入没有结果弹窗；失败原因同时写入日志并随 ModImportResult 返回给 UI 发通知。
        if (replacement.Deployment is { Status: not DeploymentStatus.Completed } deployment)
            _logger?.LogWarning("同 GUID 导入更新后的自动增量部署未完成: {ModId} {Status} {Error}",
                id, deployment.Status, deployment.ErrorMessage ?? replacement.CleanupWarning);
        if (sourceLink != null)
        {
            var linked = await SetPlatformLinkAsync(id, sourceLink, cancellationToken);
            var source = sourceLink.PlatformId switch
            {
                "nexusmods" => ModSource.NexusMods,
                "ayakamods" => ModSource.AyakaMods,
                _ => linked.Source
            };
            if (linked.Source != source)
            {
                linked.Source = source;
                await _modRepository.UpdateAsync(linked, CancellationToken.None);
            }
        }
        return replacement;
    }

    private async Task<ModReplacementResult> CommitPreparedReplacementAsync(Guid id, Mod prepared,
        ModPlatformLink? expectedLink, PlatformModFile? file, CancellationToken cancellationToken,
        IProgress<ModImportProgress>? progress, string? installedWebsiteFileId, bool forceReplacement,
        IProgress<DeploymentProgress>? deploymentProgress, bool requirePatch = true, string? explicitVersion = null)
    {
        var committed = false;
        string? newThumbnail = null;
        try
        {
            if (requirePatch && (expectedLink != null || prepared.WorkflowType != Hd2IrIntegrationService.Workflow)
                && !Directory.EnumerateFiles(prepared.Path, "*", SearchOption.AllDirectories).Any(path =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return PatchDeploymentPlanner.TryParseTarget(path, out _, out _, out var suffix) && suffix.Length == 0;
                }))
                throw new InvalidDataException("下载包中没有可用的游戏补丁，已保留原模组。");

            newThumbnail = await _thumbnailService.GenerateThumbnailAsync(prepared.Id, prepared.Path, cancellationToken, prepared.Manifest?.IconPath);
            await _mutationGate.WaitAsync(cancellationToken);
            try
            {
                var original = await _modRepository.GetByIdAsync(id, cancellationToken)
                    ?? throw new KeyNotFoundException("模组已删除，无法更新。");
                await LoadSourceAsync(original, cancellationToken);
                if (expectedLink != null && (original.PlatformId != expectedLink.PlatformId || original.PlatformModId != expectedLink.ModId))
                    throw new InvalidOperationException("模组链接已变更，请重新检查更新。");
                // 修复缺失的 HD2IAS data 时，数据库中的旧哈希不能证明库文件仍然存在。
                if (!forceReplacement && prepared.Hash == original.Hash && prepared.Version == original.Version && file == null)
                {
                    _logger?.LogInformation("模组内容与版本未变化，跳过更新提交: Mod={ModName} ({ModId})，Version={Version}",
                        original.Name, id, original.Version);
                    return new(original, false, null, null);
                }

                var history = new ModVersionStore(_storageDirectory);
                var previousVersions = await history.ReadAsync(id, cancellationToken);
                var keepPrevious = _settingsService?.GetSetting(SettingKeys.KeepModVersions, false) == true;
                var oldSnapshot = ModVersionStore.Clone(original);
                var oldPath = original.Path;
                var oldVersion = original.Version;
                var oldThumbnail = original.ThumbnailPath;
                var wasDeployed = _deploymentService != null &&
                    (await _deploymentService.GetModDeploymentHistoryAsync(id, cancellationToken)).Any();
                prepared.Id = id;
                var bslRole = await HD2Mimnt.Core.Analysis.BslModDetector.DetectAsync(prepared, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                original.Path = prepared.Path;
                // 新包声明了名称时同步标题（版本号常写在名称里）；手动改过名称的条目不覆盖。
                if (!string.IsNullOrWhiteSpace(prepared.Manifest?.Name)
                    && (string.IsNullOrWhiteSpace(original.Manifest?.Name)
                        || string.Equals(original.Name, original.Manifest.Name, StringComparison.Ordinal)))
                    original.Name = prepared.Manifest.Name;
                // 新包声明了描述时同步说明；手动改过描述的条目不覆盖。
                if (!string.IsNullOrWhiteSpace(prepared.Manifest?.Description)
                    && (string.IsNullOrWhiteSpace(original.Description)
                        || (original.Manifest != null
                            && string.Equals(original.Description, original.Manifest.Description, StringComparison.Ordinal))))
                    original.Description = prepared.Manifest.Description;
                // 本地模组的版本由管理器维护；平台下载更新仍使用网站文件版本；
                // HD2IAS 等 self-managed 流程显式传入包版本，不参与递增。
                original.Version = file?.Version ?? explicitVersion ?? (original.PlatformLink == null
                    ? ModVersionNumber.BumpMinor(original.Version)
                    : prepared.Version);
                original.Manifest = prepared.Manifest;
                original.WorkflowType = prepared.WorkflowType;
                original.LogicalMod = prepared.LogicalMod;
                original.Size = prepared.Size;
                original.Hash = prepared.Hash;
                original.ContentFingerprint = prepared.ContentFingerprint;
                original.Category = prepared.Category;
                original.ResourceTypeIds = prepared.ResourceTypeIds;
                original.ContainsScripts = prepared.ContainsScripts;
                original.BslRole = bslRole;
                original.BslDetectionVersion = HD2Mimnt.Core.Analysis.BslModDetector.DetectionVersion;
                original.ThumbnailPath = newThumbnail ?? prepared.ThumbnailPath;
                original.ModifiedAt = DateTime.UtcNow;
                original.Source = expectedLink?.PlatformId switch
                { "nexusmods" => ModSource.NexusMods, "ayakamods" => ModSource.AyakaMods, _ => original.Source };
                if ((original.PlatformLink ?? expectedLink) is { } sourceLink)
                    original.PlatformLink = sourceLink with
                {
                    InstalledFileVersionId = installedWebsiteFileId == null ? file?.Id : null,
                    InstalledWebsiteFileId = installedWebsiteFileId ?? file?.WebsiteFileId,
                    InstalledVersion = original.Version
                };
                original.Status = ModStatus.Ready;
                original.Notice = ModNoticeKind.Updated;
                progress?.Report(new(99, "保存更新", original.Name, true));
                // 提交阶段不接受半途取消；此处失败时旧目录仍然完整。
                cancellationToken.ThrowIfCancellationRequested();
                if (keepPrevious)
                    await history.WriteAsync(id, previousVersions.Append(new LocalModVersion(Guid.NewGuid(), DateTime.UtcNow, oldSnapshot)).ToList(), CancellationToken.None);
                try { await SaveLinkedModAsync(original, CancellationToken.None); }
                catch
                {
                    if (keepPrevious) await history.WriteAsync(id, previousVersions, CancellationToken.None);
                    throw;
                }
                committed = true;
                _logger?.LogInformation(
                    "模组更新已提交: Mod={ModName} ({ModId})，版本 {OldVersion} -> {NewVersion}，路径 {OldPath} -> {NewPath}，此前已部署={WasDeployed}，保留旧版本={KeepPrevious}",
                    original.Name, id, oldVersion, original.Version, oldPath, original.Path, wasDeployed, keepPrevious);

                string? cleanupWarning = null;
                try
                {
                    if (!keepPrevious && IsManagedModDirectory(oldPath) && Directory.Exists(oldPath)) Directory.Delete(oldPath, true);
                    if (!keepPrevious && newThumbnail != null && oldThumbnail != newThumbnail
                        && !previousVersions.Any(v => v.Content.ThumbnailPath == oldThumbnail))
                        await _thumbnailService.DeleteThumbnailFileAsync(oldThumbnail, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    cleanupWarning = "旧文件清理失败，请查看日志。";
                    _logger?.LogWarning(ex, "模组更新已提交，但旧副本未完全清理: {ModId}", id);
                }
                var (deployment, deploymentWarning) = await ReconcileDeploymentAfterUpdateAsync(
                    id, wasDeployed, deploymentProgress, cancellationToken);
                RaiseModsChanged();
                return new(original, wasDeployed, deployment, JoinWarnings(cleanupWarning, deploymentWarning));
            }
            finally { _mutationGate.Release(); }
        }
        catch (OperationCanceledException)
        {
            _logger?.LogInformation("模组更新已取消，保留原模组: ModId={ModId}", id);
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "模组更新提交失败，保留原模组: ModId={ModId}", id);
            throw;
        }
        finally
        {
            if (!committed)
            {
                if (Directory.Exists(prepared.Path)) Directory.Delete(prepared.Path, true);
                if (newThumbnail != null) await _thumbnailService.DeleteThumbnailFileAsync(newThumbnail, CancellationToken.None);
            }
        }
    }

    /// <summary>更新提交后自动对账已部署文件；失败只作为警告返回，不回滚已提交更新。</summary>
    private async Task<(DeploymentResult? Deployment, string? Warning)> ReconcileDeploymentAfterUpdateAsync(
        Guid id, bool wasDeployed, IProgress<DeploymentProgress>? deploymentProgress, CancellationToken token)
    {
        if (!wasDeployed || _deploymentService == null)
        {
            _logger?.LogInformation(
                "模组更新后未触发自动增量部署: ModId={ModId}，此前已部署={WasDeployed}，部署服务可用={HasDeploymentService}",
                id, wasDeployed, _deploymentService != null);
            return (null, null);
        }
        _logger?.LogInformation("模组更新后开始自动增量部署: ModId={ModId}", id);
        try
        {
            var deployment = await _deploymentService.ReconcileAfterModUpdateAsync(
                id, gamePath: null, deploymentProgress, token);
            if (deployment == null)
            {
                _logger?.LogInformation("模组更新后的自动增量部署已跳过: ModId={ModId}，当前安装未启用或未部署该模组", id);
            }
            else if (deployment.Status == DeploymentStatus.Completed)
            {
                _logger?.LogInformation(
                    "模组更新后的自动增量部署完成: ModId={ModId}，SessionId={SessionId}，新增={Added}，更新={Updated}，移动={Moved}，删除={Removed}，未变={Unchanged}，Message={Message}",
                    id, deployment.SessionId, deployment.AddedFiles, deployment.UpdatedFiles,
                    deployment.MovedFiles, deployment.RemovedFiles, deployment.UnchangedFiles, deployment.Message);
            }
            else
            {
                _logger?.LogWarning(
                    "模组更新后的自动增量部署未完成: ModId={ModId}，SessionId={SessionId}，Status={Status}，Error={Error}",
                    id, deployment.SessionId, deployment.Status, deployment.ErrorMessage ?? deployment.Message);
            }
            return (deployment, null);
        }
        catch (OperationCanceledException)
        {
            _logger?.LogWarning("模组更新后的自动增量部署已取消: ModId={ModId}", id);
            return (new DeploymentResult
            {
                SessionId = Guid.NewGuid(), Status = DeploymentStatus.Cancelled,
                StartTime = DateTime.UtcNow, EndTime = DateTime.UtcNow,
                ErrorMessage = "自动部署已取消，可稍后重试部署。"
            }, null);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "模组更新后的自动部署失败: {ModId}", id);
            return (new DeploymentResult
            {
                SessionId = Guid.NewGuid(), Status = DeploymentStatus.Failed,
                StartTime = DateTime.UtcNow, EndTime = DateTime.UtcNow,
                ErrorMessage = ex.Message
            }, null);
        }
    }

    private static string? JoinWarnings(string? first, string? second)
        => string.IsNullOrWhiteSpace(first) ? second
            : string.IsNullOrWhiteSpace(second) ? first
            : first + second;

    private bool IsManagedModDirectory(string path) => PathGuard.IsInsideRoot(_storageDirectory, path);

    public async Task<Mod> RecordUpdateCheckAsync(Guid id, ModPlatformLink expectedLink, string? latestVersion,
        CancellationToken cancellationToken = default)
    {
        await _mutationGate.WaitAsync(cancellationToken);
        try
        {
            var mod = await _modRepository.GetByIdAsync(id, cancellationToken)
                ?? throw new KeyNotFoundException("模组已删除。");
            await LoadSourceAsync(mod, cancellationToken);
            if (mod.PlatformId != expectedLink.PlatformId || mod.PlatformModId != expectedLink.ModId)
                throw new InvalidOperationException("模组链接已变更，请重新检查更新。");
            mod.LastUpdateCheck = DateTime.UtcNow;
            mod.PlatformVersion = latestVersion;
            mod.PlatformLink = (mod.PlatformLink ?? expectedLink) with { LatestVersion = latestVersion, RetrievedAt = mod.LastUpdateCheck };
            await SaveLinkedModAsync(mod, cancellationToken);
            MetadataChanged?.Invoke(this, EventArgs.Empty);
            return mod;
        }
        finally { _mutationGate.Release(); }
    }

    public async Task<Mod?> GetModByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var mod = await _modRepository.GetByIdAsync(id, cancellationToken);
        if (mod != null)
        {
            await BackfillMissingManifestAsync(mod, cancellationToken);
        }

        return mod;
    }

    public async Task<IEnumerable<Mod>> GetAllModsAsync(CancellationToken cancellationToken = default)
    {
        var mods = (await _modRepository.GetAllAsync(cancellationToken)).ToList();
        await BackfillMissingManifestsAsync(mods, cancellationToken);
        return mods;
    }

    public async Task<IEnumerable<Mod>> GetModsByIdsAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken = default)
    {
        var mods = (await _modRepository.GetByIdsAsync(ids, cancellationToken)).ToList();
        await BackfillMissingManifestsAsync(mods, cancellationToken);
        return mods;
    }

    /// <summary>
    /// 回填历史导入遗漏的 manifest：旧版本导入时没有把 manifest 写进库（Mod.Manifest 为 null），
    /// 但模组目录里的 manifest.json 还在。按导入相同的解析规则读取并回填一次，此后不再触发。
    /// 没有它，配置文件页的模组选项功能对这些模组不可见。
    /// </summary>
    private async Task BackfillMissingManifestsAsync(IReadOnlyList<Mod> mods, CancellationToken cancellationToken)
    {
        foreach (var mod in mods)
        {
            await BackfillMissingManifestAsync(mod, cancellationToken);
        }
    }

    private async Task BackfillMissingManifestAsync(Mod mod, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await LoadSourceAsync(mod, cancellationToken);
        if (mod.ResourceTypeIds == null)
        {
            await _importService.PopulateResourceTypesAsync(mod, cancellationToken);
            if (mod.ResourceTypeIds != null) await _modRepository.UpdateAsync(mod, cancellationToken);
        }

        if (string.IsNullOrEmpty(mod.Path) || !Directory.Exists(mod.Path))
        {
            return;
        }

        try
        {
            var changed = false;
            var writeGeneratedManifest = false;
            // 生成的分组/选项树只来自管理器自有 JSON；作者 manifest.json 保持原样。
            // HD2IAS 组件包与散装文件夹合集都靠该文件恢复生成选项，不能只按 WorkflowType 判断。
            var options = await Hd2IrIntegrationService.ReadOptionsAsync(mod, cancellationToken);
            if (mod.WorkflowType == Hd2IrIntegrationService.Workflow)
                mod.LogicalMod = await Hd2IrIntegrationService.ReadAsync(mod, cancellationToken);
            if (mod.Manifest == null)
            {
                if (options != null)
                {
                    mod.Manifest = new ModManifest
                    {
                        Name = mod.Name, Version = options.Version ?? mod.Version,
                        Description = options.Description ?? mod.Description, Author = options.Author ?? mod.Author,
                        ManifestVersion = ManifestVersion.V1, IconPath = options.IconPath,
                        Options = options.Options, OptionGroups = options.OptionGroups
                    };
                    changed = true;
                }
                else
                {
                    // 清单缺失时同样应用”子目录推断为互斥选项”的旧版语义。
                    mod.Manifest = await _importService.ReadManifestFromDirectoryAsync(mod.Path, cancellationToken)
                        ?? _importService.InferManifestFromDirectory(mod.Path, mod.Name);
                    changed = mod.Manifest != null;
                }
            }
            else if (options?.OptionGroups is { Count: > 0 } groups && mod.Manifest.OptionGroups is not { Count: > 0 })
            {
                // 旧版本导入的 HD2IAS 条目补上组件分组，使两级选项页可用；选项映射沿用生成结果。
                mod.Manifest.OptionGroups = groups;
                if (options.Options is { Count: > 0 }) mod.Manifest.Options = options.Options;
                changed = true;
            }
            else if (mod.Manifest is { } inferred
                && ModImportService.IsUntouchedInferredOptions(inferred)
                && (inferred.Guid == Guid.Empty || ManifestPackage.IsGeneratedManifest(mod.Path))
                && ModImportService.IsUntouchedInferredOptions(inferred, mod.Path))
            {
                // 旧导入把推断选项写成默认关闭，选项弹窗会全部未勾选；未编辑的推断清单恢复默认启用。
                foreach (var option in inferred.Options!) option.DefaultEnabled = true;
                changed = true;
                writeGeneratedManifest = ManifestPackage.IsGeneratedManifest(mod.Path);
            }

            // 旧版本导入只支持两级选项：第三层嵌套子选项入库时丢失，部署计划缺叶子 Include 映射会退回全目录模式。
            // 盘上合并清单（manifest.json + hd2mimnt.json）仍含嵌套时重新解析自愈，落库后不再触发。
            if (mod.Manifest is { } storedManifest
                && storedManifest.Options is { } storedOptions
                && storedOptions.Any(o => o.SubOptions is { Count: > 0 })
                && !HasNestedSubOptions(storedManifest))
            {
                var freshManifest = await _importService.ReadManifestFromDirectoryAsync(mod.Path, cancellationToken);
                if (freshManifest is { } && HasNestedSubOptions(freshManifest))
                {
                    mod.Manifest = freshManifest;
                    changed = true;
                }
            }

            // 旧库条目大多在导入时没有档案：管理器推断出的清单在库内补齐 manifest.json（合集/HD2IAS 有自己的选项文件，不写根清单）。
            if (options == null
                && mod.WorkflowType != Hd2IrIntegrationService.Workflow
                && mod.Manifest is { OptionGroups: not { Count: > 0 } } inferredManifest
                && ModImportService.IsManagerInferredManifest(inferredManifest, mod.Path)
                && !File.Exists(Path.Combine(mod.Path, "manifest.json")))
            {
                if (inferredManifest.Guid == Guid.Empty)
                {
                    inferredManifest.Guid = Guid.NewGuid();
                    changed = true;
                }
                writeGeneratedManifest = true;
            }

            // 早期 V1 推断的选项没有 Include：部署会退回只扫根目录的全量模式，选项子目录里的补丁被整体跳过。
            // 只补未编辑过的推断清单，作者或用户声明的映射保持原样；须在档案生成判断之后执行。
            if (mod.Manifest is { ManifestVersion: ManifestVersion.V1, Options: { Count: > 0 } inferredOptions }
                && inferredOptions.All(option => option.Include == null)
                && ModImportService.IsManagerInferredManifest(mod.Manifest, mod.Path))
            {
                foreach (var option in inferredOptions) option.Include = [option.Name];
                changed = true;
                if (ManifestPackage.IsGeneratedManifest(mod.Path)) writeGeneratedManifest = true;
            }

            if (!File.Exists(mod.ThumbnailPath)
                && ModImportService.ResolveManifestIconPath(mod.Path, mod.Manifest?.IconPath) is { } image)
            {
                mod.ThumbnailPath = image;
                changed = true;
            }
            if (changed)
            {
                await _modRepository.UpdateAsync(mod, cancellationToken);
                _logger?.LogInformation("已回填历史遗漏的清单或预览图: {ModName}", mod.Name);
            }
            if (writeGeneratedManifest) _importService.WriteGeneratedManifest(mod);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "回填 manifest 失败: {ModPath}", mod.Path);
        }
    }

    /// <summary>判断选项树是否含第三层嵌套子选项（当前已知最深 3 级：选项 → 子选项 → 叶子）。</summary>
    private static bool HasNestedSubOptions(ModManifest manifest)
        => manifest.Options?.Any(option => option.SubOptions?.Any(sub => sub.SubOptions is { Count: > 0 }) == true) == true;

    /// <summary>
    /// 手动刷新时重新读取普通模组目录内的清单，同步用户在管理器外编辑的 manifest.json。
    /// 仅在显式刷新时调用，普通加载不额外读取清单文件，避免整个模组库的磁盘与解析开销。
    /// </summary>
    public async Task<int> SyncManifestsFromDiskAsync(CancellationToken cancellationToken = default)
    {
        await _mutationGate.WaitAsync(cancellationToken);
        try
        {
            var synced = 0;
            foreach (var mod in await _modRepository.GetAllAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (mod.Manifest == null
                    || mod.WorkflowType == Hd2IrIntegrationService.Workflow
                    || File.Exists(Path.Combine(mod.Path, Hd2IrIntegrationService.OptionsFile))) continue;
                if (!await TrySyncManifestFromDiskAsync(mod, cancellationToken)) continue;
                await _modRepository.UpdateAsync(mod, cancellationToken);
                synced++;
            }
            if (synced > 0) RaiseModsChanged();
            return synced;
        }
        finally { _mutationGate.Release(); }
    }

    /// <summary>
    /// 普通模组的库内目录存在清单文件时，按导入相同规则重读并比较；
    /// 内容有变化则同步清单，并只更新仍与旧清单一致的基础字段，保留用户手动改过的名称/描述/作者/版本。
    /// </summary>
    private async Task<bool> TrySyncManifestFromDiskAsync(Mod mod, CancellationToken cancellationToken)
    {
        if (mod.Manifest == null || string.IsNullOrEmpty(mod.Path)
            || mod.WorkflowType == Hd2IrIntegrationService.Workflow
            || !File.Exists(Path.Combine(mod.Path, "manifest.json"))) return false;
        try
        {
            var fresh = await _importService.ReadManifestFromDirectoryAsync(mod.Path, cancellationToken);
            if (fresh == null || ManifestEquals(mod.Manifest, fresh)) return false;
            // 旧版“未编辑推断清单”由下方自愈分支统一修复，避免与自愈来回覆盖。
            if (ModImportService.IsUntouchedInferredOptions(fresh, mod.Path)
                && !ModImportService.IsUntouchedInferredOptions(mod.Manifest, mod.Path)) return false;
            ApplyManifestEdit(mod, mod.Manifest, fresh);
            _logger?.LogInformation("已同步模组目录中手动修改的清单: {ModName}", mod.Name);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "读取模组目录清单失败: {ModPath}", mod.Path);
            return false;
        }
    }

    private static bool ManifestEquals(ModManifest left, ModManifest right)
        => JsonNode.DeepEquals(NormalizeForComparison(JsonSerializer.SerializeToNode(left)),
            NormalizeForComparison(JsonSerializer.SerializeToNode(right)));

    /// <summary>清单序列化不写空集合，读回后 null 与空集合语义相同；比较时统一剔除空集合与空属性。</summary>
    private static JsonNode? NormalizeForComparison(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
            {
                var result = new JsonObject();
                foreach (var pair in obj)
                    if (NormalizeForComparison(pair.Value) is { } value) result[pair.Key] = value;
                return result.Count == 0 ? null : result;
            }
            case JsonArray array:
            {
                var result = new JsonArray();
                foreach (var item in array)
                    if (NormalizeForComparison(item) is { } value) result.Add(value);
                return result.Count == 0 ? null : result;
            }
            default:
                return node?.DeepClone();
        }
    }

    private static void ApplyManifestEdit(Mod mod, ModManifest oldManifest, ModManifest fresh)
    {
        if (!string.IsNullOrWhiteSpace(fresh.Name)
            && (string.IsNullOrWhiteSpace(oldManifest.Name) || string.Equals(mod.Name, oldManifest.Name, StringComparison.Ordinal)))
            mod.Name = fresh.Name;
        if (!string.IsNullOrWhiteSpace(fresh.Description)
            && (string.IsNullOrWhiteSpace(mod.Description) || string.Equals(mod.Description, oldManifest.Description, StringComparison.Ordinal)))
            mod.Description = fresh.Description;
        if (!string.IsNullOrWhiteSpace(fresh.Author)
            && (string.IsNullOrWhiteSpace(mod.Author) || string.Equals(mod.Author, oldManifest.Author, StringComparison.Ordinal)))
            mod.Author = fresh.Author;
        if (!string.IsNullOrWhiteSpace(fresh.Version)
            && (string.IsNullOrWhiteSpace(mod.Version) || string.Equals(mod.Version, oldManifest.Version, StringComparison.Ordinal)))
            mod.Version = fresh.Version;
        mod.Manifest = fresh;
    }

    public async Task<IReadOnlyList<Mod>> GetMissingModsAsync(CancellationToken cancellationToken = default)
    {
        var mods = (await _modRepository.GetAllAsync(cancellationToken)).ToList();
        return await Task.Run(() => mods.Where(mod => !Directory.Exists(mod.Path)).ToList(), cancellationToken);
    }

    public async Task<MissingModCleanupResult> CleanupMissingModsAsync(
        IReadOnlyCollection<Guid> modIds,
        CancellationToken cancellationToken = default)
    {
        await _mutationGate.WaitAsync(cancellationToken);
        var removed = 0;
        var skipped = 0;
        var errors = new List<string>();
        try
        {
            foreach (var id in modIds.Distinct())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var mod = await _modRepository.GetByIdAsync(id, cancellationToken);
                if (mod == null || Directory.Exists(mod.Path))
                {
                    skipped++;
                    continue;
                }

                try
                {
                    if (await DeleteModCoreAsync(id, cancellationToken, raiseChanged: false, deleteFiles: false))
                        removed++;
                    else
                        skipped++;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    errors.Add($"{mod.Name}: {ex.Message}");
                    _logger?.LogWarning(ex, "清理缺失模组记录失败: {ModName}", mod.Name);
                }
            }
        }
        finally
        {
            if (removed > 0) RaiseModsChanged();
            _mutationGate.Release();
        }

        return new MissingModCleanupResult(removed, skipped, errors.Count, errors);
    }

    public async Task<bool> DeleteModAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _mutationGate.WaitAsync(cancellationToken);
        try
        {
            // 删除前先取快照：删库后记录已不可读，事件负载仍需模组展示信息
            var mod = await _modRepository.GetByIdAsync(id, cancellationToken);
            var deleted = await DeleteModCoreAsync(id, cancellationToken);
            if (deleted && mod is not null && _pluginEventDispatcher is not null)
            {
                var payload = JsonSerializer.Serialize(PluginDataMapper.ToModInfo(mod), Core.IPC.PluginDataJson.Options);
                _pluginEventDispatcher.Publish(new PluginEvent(PluginEventNames.ModDeleted, payload));
            }

            return deleted;
        }
        finally { _mutationGate.Release(); }
    }

    private async Task<bool> DeleteModCoreAsync(Guid id, CancellationToken cancellationToken,
        bool raiseChanged = true, bool deleteFiles = true)
    {
        var mod = await _modRepository.GetByIdAsync(id, cancellationToken);
        if (mod == null)
        {
            return false;
        }

        // 先解除游戏中的部署；失败时保留模组和源文件供用户重试。
        // 部署清理含逐文件删除、编号改名与 IAS 配套重生成（外部进程）：UI 直接调用的删除
        // 全程在 UI 线程续体上执行，必须移到线程池，否则界面冻结数秒到数十秒。
        if (_deploymentService != null)
            await Task.Run(() => _deploymentService.DeleteModDeploymentRecordsAsync(id, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();

        // 记录引用该模组的配置：删库成功后再清理配置派生状态。
        // 删库失败时配置引用保持完整，用户可直接重试；不会出现“配置里已消失但模组与文件仍在”。
        var affectedProfileIds = _profileService != null
            ? (await _profileService.GetAllProfilesAsync(cancellationToken))
                .Where(profile => profile.Mods.Any(item => item.ModId == id))
                .Select(profile => profile.Id)
                .ToList()
            : [];

        // 数据库行是“模组存在”的唯一依据：先删库（外键级联清理 ProfileMods/DeploymentFiles），
        // 再清理配置派生状态与文件。任何后续清理失败都只会留下可恢复的孤儿文件或待规范化配置，
        // 不会出现“模组还在但源文件/版本已丢”。
        await _modRepository.DeleteAsync(id, cancellationToken);

        // 外键级联不会更新分隔符位置和成员数；重新规范化受影响配置并通知界面刷新。
        if (_profileService != null)
        {
            foreach (var profileId in affectedProfileIds)
            {
                try { await _profileService.PruneDeletedModReferencesAsync(profileId, CancellationToken.None); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger?.LogWarning(ex, "清理已删除模组的配置引用失败: {ProfileId}", profileId);
                }
            }
        }

        // 以下均为派生物或已确认要删除的用户文件；删库已提交，不再受取消影响，失败只记录日志。
        // 递归删除整棵模组目录与全部历史版本可达数秒到数十秒，保持在 UI 线程会冻结界面。
        var cleanupErrors = new List<string>();
        if (deleteFiles)
        {
            try
            {
                await Task.Run(async () =>
                {
                    if (await DeleteSavedVersionsBestEffortAsync(id) is { } versionsError)
                        cleanupErrors.Add(versionsError);
                    if (DeleteModDirectoryBestEffort(mod.Path) is { } directoryError)
                        cleanupErrors.Add(directoryError);
                    try { await _metadata.DeleteAsync(id); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger?.LogWarning(ex, "删除 Mod 元数据失败: {ModId}", id);
                        cleanupErrors.Add($"删除 Mod 元数据失败：{ex.Message}");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger?.LogWarning(ex, "删除 Mod 元数据失败: {ModId}", id);
                        cleanupErrors.Add($"删除 Mod 元数据失败：{ex.Message}");
                    }
                    try
                    {
                        await _thumbnailService.DeleteThumbnailAsync(id, CancellationToken.None);
                        await _thumbnailService.DeleteThumbnailFileAsync(mod.ThumbnailPath, CancellationToken.None);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger?.LogWarning(ex, "删除 Mod 缩略图失败: {ModId}", id);
                        cleanupErrors.Add($"删除 Mod 缩略图失败：{ex.Message}");
                    }
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 模组行已删除；文件清理失败只留下可恢复的孤儿文件，不向界面报“删除失败”。
                _logger?.LogWarning(ex, "清理已删除模组的文件失败: {ModId}", id);
                cleanupErrors.Add(ex.Message);
            }
        }

        if (cleanupErrors.Count > 0)
        {
            var cleanupMessage = string.Join("；", cleanupErrors);
            _logger?.LogWarning("模组已删除但文件未完全清理: {ModId} {Message}", id, cleanupMessage);
            FileCleanupFailed?.Invoke(this, new ModCleanupWarning(id, mod.Name, mod.Path, cleanupMessage));
        }

        _logger?.LogInformation("Mod 已删除: {ModId}", id);
        if (raiseChanged) RaiseModsChanged();
        return true;
    }

    private async Task<string?> DeleteSavedVersionsBestEffortAsync(Guid id)
    {
        try { return await DeleteSavedVersionsCoreAsync(id, CancellationToken.None); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "清理本地版本失败，保留文件供手动处理: {ModId}", id);
            return $"清理本地版本失败：{ex.Message}";
        }
    }

    private string? DeleteModDirectoryBestEffort(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return null;
        try
        {
            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            // 只允许删除模组库内的子目录：损坏的 Path 可能指向库根或任意目录，不能整树删除。
            if (!PathGuard.IsInsideRoot(_storageDirectory, fullPath))
            {
                _logger?.LogWarning("拒绝删除模组库之外的目录: {Path}", path);
                return $"拒绝删除模组库之外的目录：{path}";
            }
            Directory.Delete(fullPath, true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "删除 Mod 文件失败: {Path}", path);
            return $"删除模组目录失败：{path}（{ex.Message}）";
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            _logger?.LogWarning(ex, "删除 Mod 文件失败: {Path}", path);
            return $"删除模组目录失败：{path}（{ex.Message}）";
        }
    }

    #endregion

    #region Import Operations

    internal async Task<(Mod Mod, bool Reused)> ImportMigratedModAsync(ExternalMigrationMod external, string sourceIdentity,
        CancellationToken cancellationToken)
    {
        await _mutationGate.WaitAsync(cancellationToken);
        Mod? prepared = null;
        var saved = false;
        try
        {
            prepared = await _importService.PrepareModAsync(external.SourcePath, cancellationToken, migration: external);
            var id = MigrationIdentity.Create(sourceIdentity, "mod", external.SourceId.ToUpperInvariant(), prepared.Hash);
            var existing = await _modRepository.GetByIdAsync(id, cancellationToken);
            if (existing != null)
            {
                if (!Directory.Exists(existing.Path) || existing.Hash != prepared.Hash)
                    throw new InvalidDataException("已有迁移副本不完整，请先修复或删除该副本后重试。");
                return (existing, true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(_storageDirectory, id.ToString());
            if (!string.IsNullOrWhiteSpace(prepared.ThumbnailPath))
                prepared.ThumbnailPath = Path.Combine(path, Path.GetRelativePath(prepared.Path, prepared.ThumbnailPath));
            Directory.Move(prepared.Path, path);
            prepared.Path = path;
            prepared.Id = id;
            await _modRepository.AddAsync(prepared, cancellationToken);
            saved = true;
            RaiseModsChanged();
            return (prepared, false);
        }
        finally
        {
            try { if (!saved && prepared != null && Directory.Exists(prepared.Path)) Directory.Delete(prepared.Path, true); }
            finally { _mutationGate.Release(); }
        }
    }

    /// <summary>
    /// 从文件夹或 ZIP 导入 Mod
    /// </summary>
    public async Task<Guid> ImportModAsync(string sourcePath, CancellationToken cancellationToken = default,
        IProgress<ModImportProgress>? progress = null, ModPlatformLink? sourceLink = null,
        Func<Hd2IrImportPreview, CancellationToken, Task>? confirmHd2Ir = null)
        => (await ImportModWithResultAsync(sourcePath, cancellationToken, progress, sourceLink, confirmHd2Ir)).Id;

    public async Task<ModImportResult> ImportModWithResultAsync(string sourcePath, CancellationToken cancellationToken = default,
        IProgress<ModImportProgress>? progress = null, ModPlatformLink? sourceLink = null,
        Func<Hd2IrImportPreview, CancellationToken, Task>? confirmHd2Ir = null)
    {
        var imported = await _importService.ImportModCoreAsync(sourcePath, cancellationToken, progress, sourceLink, confirmHd2Ir);
        var modId = imported.Id;
        var updated = imported.Updated;

        // 已落库即视为导入成功；缩略图失败或此时取消不能把成功项统计为失败。
        progress?.Report(new(95, "生成缩略图", "准备模组预览", true));
        try
        {
            var mod = await _modRepository.GetByIdAsync(modId, CancellationToken.None);
            if (mod != null)
            {
                var thumbnailPath = await _thumbnailService.GenerateThumbnailAsync(modId, mod.Path, cancellationToken, mod.Manifest?.IconPath);
                if (thumbnailPath != null)
                {
                    mod.ThumbnailPath = thumbnailPath;
                    await _modRepository.UpdateAsync(mod, CancellationToken.None);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) { _logger?.LogWarning(ex, "模组已导入，但缩略图生成失败: {ModId}", modId); }

        // 更新已有模组不改变配置成员关系，不能按“新导入”自动加入当前配置文件。
        if (!updated) await AddImportedModsToActiveProfileAsync(new[] { modId });
        progress?.Report(new(100, "添加完成", Path.GetFileName(sourcePath)));
        RaiseModsChanged();
        // 同 GUID 更新且模组已部署时会自动增量部署；把结果带回调用方，UI 才能发出部署结果通知。
        var deploymentNotice = imported.Replacement == null ? null : AutoDeploymentOutcome.Describe(imported.Replacement);
        _logger?.LogInformation(
            "模组导入流程完成: ModId={ModId}，Updated={Updated}，自动增量部署={Deployment}",
            modId, updated, deploymentNotice?.Message ?? "<未触发>");

        // 插件事件为通知型：入队后立即返回，不阻塞导入主流程
        await PublishModEventAsync(modId, PluginEventNames.ModImported, CancellationToken.None);
        await PublishModEventAsync(modId, PluginEventNames.ModAnalyze, CancellationToken.None);
        return new ModImportResult(modId, updated, deploymentNotice?.Message, deploymentNotice?.IsWarning ?? false);
    }

    /// <summary>把模组事件负载交给插件事件分发器；未注册分发器或模组已不存在时静默跳过。</summary>
    private async Task PublishModEventAsync(Guid modId, string eventName, CancellationToken cancellationToken)
    {
        if (_pluginEventDispatcher is null)
        {
            return;
        }

        try
        {
            var mod = await _modRepository.GetByIdAsync(modId, cancellationToken);
            if (mod is null)
            {
                return;
            }

            var payload = JsonSerializer.Serialize(PluginDataMapper.ToModInfo(mod), Core.IPC.PluginDataJson.Options);
            _pluginEventDispatcher.Publish(new PluginEvent(eventName, payload));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "发布插件事件 {Event} 失败: ModId={ModId}", eventName, modId);
        }
    }

    /// <summary>
    /// 批量导入
    /// </summary>
    public async Task<IEnumerable<Guid>> ImportModsAsync(IEnumerable<string> sourcePaths, CancellationToken cancellationToken = default)
    {
        var importedIds = new List<Guid>();
        foreach (var path in sourcePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { importedIds.Add(await ImportModAsync(path, cancellationToken)); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogError(ex, "导入 Mod 失败: {Path}", path);
            }
        }
        if (importedIds.Any()) RaiseModsChanged();
        return importedIds;
    }

    private async Task AddImportedModsToActiveProfileAsync(IReadOnlyCollection<Guid> modIds)
    {
        if (modIds.Count == 0 || _profileService == null
            || _settingsService?.GetSetting(SettingKeys.ProfilesAutoAddImportedMods, false) != true) return;
        try
        {
            var profile = await _profileService.GetActiveProfileAsync();
            if (profile != null)
                await _profileService.SetModsEnabledAsync(profile.Id, modIds, true);
        }
        catch (Exception ex)
        {
            RaiseModsChanged();
            throw new InvalidOperationException("模组已保留在模组库，但自动加入当前配置文件失败：" + ex.Message, ex);
        }
    }

    #endregion

    #region Search and Filter

    private async Task LoadSourceAsync(Mod mod, CancellationToken token)
    {
        if (await _metadata.ReadAsync(mod.Id, token) is { } source) ModMetadataStore.Apply(mod, source);
    }

    private async Task SaveLinkedModAsync(Mod mod, CancellationToken token)
    {
        var previous = await _metadata.ReadDocumentAsync(mod.Id, token);
        await _metadata.WriteAsync(mod.Id, mod.PlatformLink, mod.UserTags, token);
        try { await _modRepository.UpdateAsync(mod, token); }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "保存模组链接失败，回滚元数据文件: ModId={ModId}", mod.Id);
            try { await _metadata.WriteAsync(mod.Id, previous?.Source, previous?.UserTags ?? Array.Empty<string>(), CancellationToken.None); }
            catch (Exception rollback)
            {
                _logger?.LogError(rollback, "回滚模组元数据文件失败: ModId={ModId}", mod.Id);
            }
            throw;
        }
    }

    public async Task<IEnumerable<Mod>> SearchModsAsync(string query, CancellationToken cancellationToken = default)
    {
        var allMods = await _modRepository.GetAllAsync(cancellationToken);
        return allMods.Where(m =>
            m.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            m.Description.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            m.Author.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            m.Tags.Any(t => t.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
            m.UserTags.Any(t => t.Contains(query, StringComparison.OrdinalIgnoreCase)));
    }

    public async Task<IEnumerable<Mod>> GetModsByCategoryAsync(ModCategory category, CancellationToken cancellationToken = default)
    {
        return await _modRepository.GetByCategoryAsync(category, cancellationToken);
    }

    public async Task<IEnumerable<Mod>> GetModsByStatusAsync(ModStatus status, CancellationToken cancellationToken = default)
    {
        return await _modRepository.GetByStatusAsync(status, cancellationToken);
    }

    public async Task<IEnumerable<Mod>> GetModsByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        var allMods = await _modRepository.GetAllAsync(cancellationToken);
        return allMods.Where(m => m.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)
            || m.UserTags.Contains(tag, StringComparer.OrdinalIgnoreCase));
    }

    #endregion

    /// <summary>用户查看模组卡片后清除新导入/已更新提示；只更新提示列，不触发全库刷新。</summary>
    public async Task DismissModNoticeAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _mutationGate.WaitAsync(cancellationToken);
        try { await _modRepository.SetNoticeAsync(id, ModNoticeKind.None, cancellationToken); }
        finally { _mutationGate.Release(); }
        NoticeDismissed?.Invoke(this, id);
    }

    #region Metadata Operations

    public async Task<Mod> UpdateModMetadataAsync(
        Guid id,
        string? name = null,
        string? description = null,
        string? author = null,
        string? version = null,
        ModCategory? category = null,
        CancellationToken cancellationToken = default)
    {
        await _mutationGate.WaitAsync(cancellationToken);
        try
        {
            var mod = await _modRepository.GetByIdAsync(id, cancellationToken);
            if (mod == null)
            {
                throw new InvalidOperationException($"Mod not found: {id}");
            }

            if (name != null) mod.Name = name;
            if (description != null) mod.Description = description;
            if (author != null) mod.Author = author;
            if (version != null) mod.Version = version;
            if (category.HasValue) mod.Category = category.Value;

            mod.ModifiedAt = DateTime.UtcNow;
            await _modRepository.UpdateAsync(mod, cancellationToken);
            RaiseModsChanged();
            return mod;
        }
        finally { _mutationGate.Release(); }
    }

    #endregion

    #region Tag Operations

    public async Task AddTagAsync(Guid modId, string tag, CancellationToken cancellationToken = default)
    {
        var mod = await _modRepository.GetByIdAsync(modId, cancellationToken);
        if (mod == null)
        {
            throw new InvalidOperationException($"Mod not found: {modId}");
        }

        if (!mod.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
        {
            mod.Tags.Add(tag);
            mod.ModifiedAt = DateTime.UtcNow;
            await _modRepository.UpdateAsync(mod, cancellationToken);
            RaiseModsChanged();
        }
    }

    public async Task RemoveTagAsync(Guid modId, string tag, CancellationToken cancellationToken = default)
    {
        var mod = await _modRepository.GetByIdAsync(modId, cancellationToken);
        if (mod == null)
        {
            throw new InvalidOperationException($"Mod not found: {modId}");
        }

        var tagToRemove = mod.Tags.FirstOrDefault(t => t.Equals(tag, StringComparison.OrdinalIgnoreCase));
        if (tagToRemove != null)
        {
            mod.Tags.Remove(tagToRemove);
            mod.ModifiedAt = DateTime.UtcNow;
            await _modRepository.UpdateAsync(mod, cancellationToken);
            RaiseModsChanged();
        }
    }

    public async Task<IEnumerable<string>> GetAllTagsAsync(CancellationToken cancellationToken = default)
    {
        var allMods = await _modRepository.GetAllAsync(cancellationToken);
        return allMods.SelectMany(m => m.Tags).Distinct().OrderBy(t => t);
    }

    /// <summary>用户自建标签写入库根档案（.hd2mimnt-metadata）并同步数据库镜像，不修改 manifest。</summary>
    public async Task<Mod> AddUserTagAsync(Guid modId, string tag, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeUserTag(tag);
        if (normalized.Equals(Hd2ClProductTag.Value, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("HD2CL 是系统标签，不能用作自定义标签。");
        await _mutationGate.WaitAsync(cancellationToken);
        try
        {
            var mod = await _modRepository.GetByIdAsync(modId, cancellationToken)
                ?? throw new InvalidOperationException($"Mod not found: {modId}");
            if (mod.UserTags.Contains(normalized, StringComparer.OrdinalIgnoreCase)) return mod;
            mod.UserTags.Add(normalized);
            mod.ModifiedAt = DateTime.UtcNow;
            await SaveUserTagsAsync(mod, cancellationToken);
            RaiseModsChanged();
            return mod;
        }
        finally { _mutationGate.Release(); }
    }

    public async Task<Mod> RemoveUserTagAsync(Guid modId, string tag, CancellationToken cancellationToken = default)
    {
        await _mutationGate.WaitAsync(cancellationToken);
        try
        {
            var mod = await _modRepository.GetByIdAsync(modId, cancellationToken)
                ?? throw new InvalidOperationException($"Mod not found: {modId}");
            var existing = mod.UserTags.FirstOrDefault(item =>
                item.Equals(tag.Trim().TrimStart('@'), StringComparison.OrdinalIgnoreCase));
            if (existing == null) return mod;
            mod.UserTags.Remove(existing);
            mod.ModifiedAt = DateTime.UtcNow;
            await SaveUserTagsAsync(mod, cancellationToken);
            RaiseModsChanged();
            return mod;
        }
        finally { _mutationGate.Release(); }
    }

    public async Task<IEnumerable<string>> GetAllUserTagsAsync(CancellationToken cancellationToken = default)
    {
        var allMods = await _modRepository.GetAllAsync(cancellationToken);
        return allMods.SelectMany(m => m.UserTags)
            .Where(tag => !string.IsNullOrWhiteSpace(tag))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>标签颜色按标签名全局共享，保存在库根档案 tag-colors.json。</summary>
    public Task<IReadOnlyDictionary<string, string>> GetTagColorsAsync(CancellationToken cancellationToken = default)
        => _tagColors.ReadAsync(cancellationToken);

    public async Task SetTagColorAsync(string tag, string? color, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeUserTag(tag);
        var colors = (await _tagColors.ReadAsync(cancellationToken))
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(color)) colors.Remove(normalized);
        else
        {
            if (!IsHexColor(color)) throw new ArgumentException("颜色格式无效。");
            colors[normalized] = color;
        }
        await _tagColors.WriteAsync(colors, cancellationToken);
        RaiseModsChanged();
    }

    private static bool IsHexColor(string value)
    {
        if (value.Length is not (7 or 9) || value[0] != '#') return false;
        for (var index = 1; index < value.Length; index++)
            if (!Uri.IsHexDigit(value[index])) return false;
        return true;
    }

    private static string NormalizeUserTag(string tag)
    {
        var normalized = tag.Trim().TrimStart('@').Trim();
        if (normalized.Length == 0) throw new ArgumentException("标签不能为空。");
        return normalized;
    }

    private async Task SaveUserTagsAsync(Mod mod, CancellationToken token)
    {
        var previous = await _metadata.ReadDocumentAsync(mod.Id, token);
        await _metadata.WriteAsync(mod.Id, mod.PlatformLink ?? previous?.Source, mod.UserTags, token);
        try { await _modRepository.UpdateAsync(mod, token); }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "保存模组自定义标签失败，回滚元数据文件: ModId={ModId}", mod.Id);
            try { await _metadata.WriteAsync(mod.Id, previous?.Source, previous?.UserTags ?? Array.Empty<string>(), CancellationToken.None); }
            catch (Exception rollback)
            {
                _logger?.LogError(rollback, "回滚模组元数据文件失败: ModId={ModId}", mod.Id);
            }
            throw;
        }
    }

    #endregion

    #region Thumbnail Operations

    public async Task<string?> GenerateThumbnailAsync(Guid modId, CancellationToken cancellationToken = default)
    {
        await _mutationGate.WaitAsync(cancellationToken);
        try
        {
            var mod = await _modRepository.GetByIdAsync(modId, cancellationToken);
            if (mod == null)
            {
                return null;
            }

            var thumbnailPath = await _thumbnailService.GenerateThumbnailAsync(modId, mod.Path, cancellationToken, mod.Manifest?.IconPath);
            if (thumbnailPath != null)
            {
                mod.ThumbnailPath = thumbnailPath;
                await _modRepository.UpdateAsync(mod, cancellationToken);
                RaiseModsChanged();
            }

            return thumbnailPath;
        }
        finally { _mutationGate.Release(); }
    }

    public async Task<string?> SetCustomThumbnailAsync(Guid modId, string imagePath, CancellationToken cancellationToken = default)
    {
        await _mutationGate.WaitAsync(cancellationToken);
        try
        {
            var mod = await _modRepository.GetByIdAsync(modId, cancellationToken);
            if (mod == null)
            {
                return null;
            }

            var thumbnailPath = await _thumbnailService.CreateThumbnailFromImageAsync(modId, imagePath, cancellationToken);
            if (thumbnailPath != null)
            {
                mod.ThumbnailPath = thumbnailPath;
                await _modRepository.UpdateAsync(mod, cancellationToken);
                RaiseModsChanged();
            }

            return thumbnailPath;
        }
        finally { _mutationGate.Release(); }
    }

    /// <summary>读取卡片所对应的原始图片，放大预览不读取生成的缩略图。</summary>
    public async Task<byte[]?> ReadOriginalPreviewAsync(Guid modId, CancellationToken cancellationToken = default)
    {
        var mod = await _modRepository.GetByIdAsync(modId, cancellationToken);
        if (mod == null) return null;
        return await Task.Run(async () =>
        {
            var path = ModImportService.ResolveCardPreviewPath(mod.Path, mod.Manifest?.IconPath);
            return path == null ? null : await File.ReadAllBytesAsync(path, cancellationToken);
        }, cancellationToken);
    }

    public string? GetThumbnailPath(Guid modId)
    {
        return _thumbnailService.GetThumbnailPath(modId);
    }

    #endregion

    #region Statistics

    public async Task<ModStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default)
    {
        var allMods = await _modRepository.GetAllAsync(cancellationToken);
        var modsList = allMods.ToList();

        return new ModStatistics
        {
            TotalCount = modsList.Count,
            ActiveCount = modsList.Count(m => m.Status == ModStatus.Installed),
            InactiveCount = modsList.Count(m => m.Status == ModStatus.Ready),
            ConflictCount = modsList.Count(m => m.Status == ModStatus.Conflict),
            TotalSize = modsList.Sum(m => m.Size),
            ScriptModCount = modsList.Count(m => m.ContainsScripts),
            TagCount = modsList.SelectMany(m => m.Tags).Distinct().Count(),
            CategoryCounts = modsList.GroupBy(m => m.Category)
                .ToDictionary(g => g.Key, g => g.Count())
        };
    }

    #endregion
}

public class ModStatistics
{
    public int TotalCount { get; set; }
    public int ActiveCount { get; set; }
    public int InactiveCount { get; set; }
    public int ConflictCount { get; set; }
    public long TotalSize { get; set; }
    public int ScriptModCount { get; set; }
    public int TagCount { get; set; }
    public Dictionary<ModCategory, int> CategoryCounts { get; set; } = new();
}
