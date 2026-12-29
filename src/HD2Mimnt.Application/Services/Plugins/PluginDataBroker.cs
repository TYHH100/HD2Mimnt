using System.Globalization;
using System.Text;
using System.Text.Json;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Core.IPC;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.Resources;
using HD2Mimnt.PluginSDK;
using Microsoft.Extensions.Logging;
using PluginPermissions = HD2Mimnt.PluginSDK.PluginPermissions;

namespace HD2Mimnt.Application.Services;

/// <summary>一次插件数据请求的处理结果。</summary>
public sealed record PluginDataOutcome(bool Success, string? ResultJson, string? Error)
{
    public static PluginDataOutcome Ok(string? resultJson) => new(true, resultJson, null);

    public static PluginDataOutcome Fail(string error) => new(false, null, error);
}

/// <summary>
/// 插件只读数据能力的代理入口：插件宿主进程发来 <see cref="PluginDataRequest"/>，
/// 由主程序完成权限校验、取数、DTO 映射与序列化后回包；插件进程不接触数据库与宿主路径。
/// </summary>
public interface IPluginDataBroker
{
    Task<PluginDataOutcome> HandleAsync(
        string capability,
        string operation,
        string? payloadJson,
        string pluginId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 只读能力代理：模组（列表/搜索/文件/资源）、部署与档案（档案/当前部署/计划预览）、
/// 归档与资源解析（读文件/哈希/资源类型/兼容性摘要/模组比较）。
/// 全部依赖只读仓储与静态分析服务，不依赖会反向依赖插件宿主的业务服务，避免 DI 循环。
/// </summary>
public sealed class PluginDataBroker : IPluginDataBroker
{
    private const int MaxTake = 200;
    private const int MaxReadBytes = 1_048_576;
    private const int MaxListedFiles = 5000;

    private readonly IPluginPermissionChecker _permissionChecker;
    private readonly IModRepository _modRepository;
    private readonly IProfileRepository _profileRepository;
    private readonly IDeploymentRepository _deploymentRepository;
    private readonly IModContentIndexRepository? _contentIndexRepository;
    private readonly ModContentIndexService? _contentIndexService;
    private readonly ICompatibilityResultStore? _compatibilityStore;
    private readonly SettingsService? _settingsService;
    private readonly ILogger<PluginDataBroker>? _logger;

    public PluginDataBroker(
        IPluginPermissionChecker permissionChecker,
        IModRepository modRepository,
        IProfileRepository profileRepository,
        IDeploymentRepository deploymentRepository,
        IModContentIndexRepository? contentIndexRepository = null,
        ModContentIndexService? contentIndexService = null,
        ICompatibilityResultStore? compatibilityStore = null,
        SettingsService? settingsService = null,
        ILogger<PluginDataBroker>? logger = null)
    {
        _permissionChecker = permissionChecker;
        _modRepository = modRepository;
        _profileRepository = profileRepository;
        _deploymentRepository = deploymentRepository;
        _contentIndexRepository = contentIndexRepository;
        _contentIndexService = contentIndexService;
        _compatibilityStore = compatibilityStore;
        _settingsService = settingsService;
        _logger = logger;
    }

    public async Task<PluginDataOutcome> HandleAsync(
        string capability,
        string operation,
        string? payloadJson,
        string pluginId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!IsKnownRequest(capability, operation))
            {
                return PluginDataOutcome.Fail($"未知能力请求：{capability}/{operation}");
            }

            var requiredPermission = RequiredPermission(capability, operation);
            if (requiredPermission is not null
                && !await _permissionChecker.CheckAsync(pluginId, requiredPermission, cancellationToken).ConfigureAwait(false))
            {
                return PluginDataOutcome.Fail($"缺少权限 '{requiredPermission}'，请在插件权限中授权");
            }

            return capability switch
            {
                PluginDataCapabilities.Mods => await HandleModsAsync(operation, payloadJson, cancellationToken).ConfigureAwait(false),
                PluginDataCapabilities.Deployment => await HandleDeploymentAsync(operation, payloadJson, cancellationToken).ConfigureAwait(false),
                PluginDataCapabilities.Archive => await HandleArchiveAsync(operation, payloadJson, cancellationToken).ConfigureAwait(false),
                _ => PluginDataOutcome.Fail($"未知能力：{capability}")
            };
        }
        catch (OperationCanceledException)
        {
            return PluginDataOutcome.Fail("数据请求已取消");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "插件 {PluginId} 数据请求失败：{Capability}/{Operation}", pluginId, capability, operation);
            return PluginDataOutcome.Fail(ex.Message);
        }
    }

    private static bool IsKnownRequest(string capability, string operation) => (capability, operation) switch
    {
        (PluginDataCapabilities.Mods, PluginDataOperations.GetMod) => true,
        (PluginDataCapabilities.Mods, PluginDataOperations.GetAllMods) => true,
        (PluginDataCapabilities.Mods, PluginDataOperations.GetModsByCategory) => true,
        (PluginDataCapabilities.Mods, PluginDataOperations.GetModsByTag) => true,
        (PluginDataCapabilities.Mods, PluginDataOperations.SearchMods) => true,
        (PluginDataCapabilities.Mods, PluginDataOperations.GetModFiles) => true,
        (PluginDataCapabilities.Mods, PluginDataOperations.GetModResources) => true,
        (PluginDataCapabilities.Deployment, PluginDataOperations.GetProfiles) => true,
        (PluginDataCapabilities.Deployment, PluginDataOperations.GetActiveProfile) => true,
        (PluginDataCapabilities.Deployment, PluginDataOperations.GetCurrentDeployments) => true,
        (PluginDataCapabilities.Deployment, PluginDataOperations.GetDeploymentPlan) => true,
        (PluginDataCapabilities.Archive, PluginDataOperations.ReadFile) => true,
        (PluginDataCapabilities.Archive, PluginDataOperations.GetModHash) => true,
        (PluginDataCapabilities.Archive, PluginDataOperations.GetResourceType) => true,
        (PluginDataCapabilities.Archive, PluginDataOperations.GetCompatibilityResults) => true,
        (PluginDataCapabilities.Archive, PluginDataOperations.CompareMods) => true,
        _ => false
    };

    /// <summary>
    /// 按能力细分权限：模组元数据 / 模组文件 / 资源清单 / 部署与档案各自独立；
    /// 资源类型目录是静态常量表，不涉及宿主数据，返回 null 表示无需权限。
    /// </summary>
    private static string? RequiredPermission(string capability, string operation) => (capability, operation) switch
    {
        (PluginDataCapabilities.Mods, PluginDataOperations.GetMod) => PluginPermissions.ModsRead,
        (PluginDataCapabilities.Mods, PluginDataOperations.GetAllMods) => PluginPermissions.ModsRead,
        (PluginDataCapabilities.Mods, PluginDataOperations.GetModsByCategory) => PluginPermissions.ModsRead,
        (PluginDataCapabilities.Mods, PluginDataOperations.GetModsByTag) => PluginPermissions.ModsRead,
        (PluginDataCapabilities.Mods, PluginDataOperations.SearchMods) => PluginPermissions.ModsRead,
        (PluginDataCapabilities.Mods, PluginDataOperations.GetModFiles) => PluginPermissions.ModFilesRead,
        (PluginDataCapabilities.Mods, PluginDataOperations.GetModResources) => PluginPermissions.ModResourcesRead,
        (PluginDataCapabilities.Deployment, PluginDataOperations.GetProfiles) => PluginPermissions.DeploymentRead,
        (PluginDataCapabilities.Deployment, PluginDataOperations.GetActiveProfile) => PluginPermissions.DeploymentRead,
        (PluginDataCapabilities.Deployment, PluginDataOperations.GetCurrentDeployments) => PluginPermissions.DeploymentRead,
        (PluginDataCapabilities.Deployment, PluginDataOperations.GetDeploymentPlan) => PluginPermissions.DeploymentRead,
        (PluginDataCapabilities.Archive, PluginDataOperations.ReadFile) => PluginPermissions.ModFilesRead,
        (PluginDataCapabilities.Archive, PluginDataOperations.GetModHash) => PluginPermissions.ModFilesRead,
        (PluginDataCapabilities.Archive, PluginDataOperations.CompareMods) => PluginPermissions.ModFilesRead,
        (PluginDataCapabilities.Archive, PluginDataOperations.GetCompatibilityResults) => PluginPermissions.ModResourcesRead,
        (PluginDataCapabilities.Archive, PluginDataOperations.GetResourceType) => null,
        _ => null
    };

    #region Mods

    private async Task<PluginDataOutcome> HandleModsAsync(string operation, string? payloadJson, CancellationToken cancellationToken)
    {
        switch (operation)
        {
            case PluginDataOperations.GetMod:
            {
                var payload = Deserialize<PluginDataIdPayload>(payloadJson);
                var mod = payload is null ? null : await _modRepository.GetByIdAsync(payload.Id, cancellationToken).ConfigureAwait(false);
                return Ok(mod is null ? null : PluginDataMapper.ToModInfo(mod));
            }
            case PluginDataOperations.GetAllMods:
            {
                var mods = await _modRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
                return Ok(mods.Select(PluginDataMapper.ToModInfo).ToList());
            }
            case PluginDataOperations.GetModsByCategory:
            {
                var payload = Deserialize<PluginDataStringPayload>(payloadJson);
                if (payload is null || !Enum.TryParse<ModCategory>(payload.Value, true, out var category))
                {
                    return Ok(new List<PluginModInfo>());
                }

                var mods = await _modRepository.GetByCategoryAsync(category, cancellationToken).ConfigureAwait(false);
                return Ok(mods.Select(PluginDataMapper.ToModInfo).ToList());
            }
            case PluginDataOperations.GetModsByTag:
            {
                var payload = Deserialize<PluginDataStringPayload>(payloadJson);
                if (payload is null || string.IsNullOrWhiteSpace(payload.Value))
                {
                    return Ok(new List<PluginModInfo>());
                }

                var mods = await _modRepository.GetByTagAsync(payload.Value, cancellationToken).ConfigureAwait(false);
                return Ok(mods.Select(PluginDataMapper.ToModInfo).ToList());
            }
            case PluginDataOperations.SearchMods:
            {
                var payload = Deserialize<PluginDataSearchPayload>(payloadJson) ?? new PluginDataSearchPayload();
                var skip = Math.Max(0, payload.Skip);
                var take = Math.Clamp(payload.Take <= 0 ? 50 : payload.Take, 1, MaxTake);
                var query = payload.Query?.Trim() ?? string.Empty;

                var mods = (await _modRepository.GetAllAsync(cancellationToken).ConfigureAwait(false)).ToList();
                var filtered = query.Length == 0
                    ? mods
                    : mods.Where(mod => MatchesQuery(mod, query)).ToList();

                var result = new PluginModSearchResult
                {
                    Total = filtered.Count,
                    Skip = skip,
                    Take = take,
                    Items = filtered
                        .OrderBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase)
                        .Skip(skip)
                        .Take(take)
                        .Select(PluginDataMapper.ToModInfo)
                        .ToList()
                };
                return Ok(result);
            }
            case PluginDataOperations.GetModFiles:
            {
                var payload = Deserialize<PluginDataModIdPayload>(payloadJson);
                var mod = payload is null ? null : await _modRepository.GetByIdAsync(payload.ModId, cancellationToken).ConfigureAwait(false);
                return Ok(mod is null ? new List<PluginModFileInfo>() : ListFiles(mod));
            }
            case PluginDataOperations.GetModResources:
            {
                var payload = Deserialize<PluginDataModIdPayload>(payloadJson);
                var mod = payload is null ? null : await _modRepository.GetByIdAsync(payload.ModId, cancellationToken).ConfigureAwait(false);
                if (mod is null)
                {
                    return Ok(new List<PluginModResourceInfo>());
                }

                return Ok(await ListResourcesAsync(mod.Id, cancellationToken).ConfigureAwait(false));
            }
            default:
                return PluginDataOutcome.Fail($"未知模组操作：{operation}");
        }
    }

    private static bool MatchesQuery(Mod mod, string query)
        => mod.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
           || (mod.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
           || (mod.Author?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
           || (mod.Tags?.Any(tag => tag.Contains(query, StringComparison.OrdinalIgnoreCase)) ?? false)
           || (mod.UserTags?.Any(tag => tag.Contains(query, StringComparison.OrdinalIgnoreCase)) ?? false);

    private static List<PluginModFileInfo> ListFiles(Mod mod)
    {
        var files = new List<PluginModFileInfo>();
        if (string.IsNullOrWhiteSpace(mod.Path) || !Directory.Exists(mod.Path))
        {
            return files;
        }

        foreach (var file in EnumerateFiles(mod.Path))
        {
            var info = new FileInfo(file);
            files.Add(new PluginModFileInfo
            {
                RelativePath = ToRelativePath(mod.Path, file),
                Size = info.Length,
                Extension = info.Extension,
                LastModified = info.LastWriteTimeUtc
            });

            if (files.Count >= MaxListedFiles)
            {
                break;
            }
        }

        files.Sort((left, right) => string.Compare(left.RelativePath, right.RelativePath, StringComparison.OrdinalIgnoreCase));
        return files;
    }

    private async Task<List<PluginModResourceInfo>> ListResourcesAsync(Guid modId, CancellationToken cancellationToken)
    {
        var resources = new List<PluginModResourceInfo>();
        if (_contentIndexRepository is null)
        {
            return resources;
        }

        if (_contentIndexService is not null)
        {
            await _contentIndexService.EnsureIndexedAsync(cancellationToken).ConfigureAwait(false);
        }

        var entries = await _contentIndexRepository.GetByModAsync(modId, cancellationToken).ConfigureAwait(false);
        foreach (var entry in entries)
        {
            if (entry.Kind != ModContentKind.PatchResource || string.IsNullOrEmpty(entry.TypeId))
            {
                continue;
            }

            var definition = ResolveType(entry.TypeId);
            resources.Add(new PluginModResourceInfo
            {
                RelativePath = entry.RelativePath,
                TypeId = entry.TypeId,
                ResourceId = entry.ResourceId ?? string.Empty,
                TypeName = definition?.Name ?? string.Empty,
                DisplayName = definition?.DisplayName ?? string.Empty,
                DataSize = entry.DataSize,
                StreamSize = entry.StreamSize,
                GpuSize = entry.GpuSize,
                DataOffset = entry.DataOffset
            });
        }

        return resources;
    }

    private static ResourceTypeDefinition? ResolveType(string? typeIdHex)
    {
        if (string.IsNullOrWhiteSpace(typeIdHex)
            || !ulong.TryParse(typeIdHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var typeId))
        {
            return null;
        }

        return ResourceTypeCatalog.All.FirstOrDefault(type => type.Id == typeId);
    }

    #endregion

    #region Deployment

    private async Task<PluginDataOutcome> HandleDeploymentAsync(string operation, string? payloadJson, CancellationToken cancellationToken)
    {
        switch (operation)
        {
            case PluginDataOperations.GetProfiles:
            {
                var profiles = await _profileRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
                return Ok(profiles.Select(PluginDataMapper.ToProfileInfo).ToList());
            }
            case PluginDataOperations.GetActiveProfile:
            {
                var profile = await _profileRepository.GetActiveProfileAsync(cancellationToken).ConfigureAwait(false);
                return Ok(profile is null ? null : PluginDataMapper.ToProfileInfo(profile));
            }
            case PluginDataOperations.GetCurrentDeployments:
            {
                var gamePath = _settingsService?.GetEffectiveGamePath();
                if (string.IsNullOrWhiteSpace(gamePath))
                {
                    return Ok(new List<PluginDeploymentRecordInfo>());
                }

                var records = await _deploymentRepository.GetCurrentDeploymentsAsync(gamePath, cancellationToken).ConfigureAwait(false);
                var modIds = records.Select(record => record.ModId).Distinct().ToList();
                var modsById = (await _modRepository.GetByIdsAsync(modIds, cancellationToken).ConfigureAwait(false))
                    .ToDictionary(mod => mod.Id);

                var result = records.Select(record => new PluginDeploymentRecordInfo
                {
                    ModId = record.ModId,
                    ModName = modsById.TryGetValue(record.ModId, out var mod) ? mod.Name : string.Empty,
                    Status = record.Status,
                    DeploymentMethod = record.DeploymentMethod,
                    ModVersion = record.ModVersion,
                    Workflow = record.Workflow,
                    FileCount = record.Files.Count,
                    AppliedAt = record.AppliedAt
                }).ToList();
                return Ok(result);
            }
            case PluginDataOperations.GetDeploymentPlan:
                return await BuildDeploymentPlanAsync(payloadJson, cancellationToken).ConfigureAwait(false);
            default:
                return PluginDataOutcome.Fail($"未知部署操作：{operation}");
        }
    }

    /// <summary>
    /// 只生成部署计划，不写任何文件。默认方法/顺序/游戏目录取自用户设置，
    /// 与手动部署使用同一套 DeploymentPlanBuilder，保证预览与实际部署一致。
    /// </summary>
    private async Task<PluginDataOutcome> BuildDeploymentPlanAsync(string? payloadJson, CancellationToken cancellationToken)
    {
        var payload = Deserialize<PluginDataPlanPayload>(payloadJson);
        var profile = payload?.ProfileId is { } profileId
            ? await _profileRepository.GetByIdAsync(profileId, cancellationToken).ConfigureAwait(false)
            : await _profileRepository.GetActiveProfileAsync(cancellationToken).ConfigureAwait(false);
        if (profile is null)
        {
            return Ok(null);
        }

        var gamePath = _settingsService?.GetEffectiveGamePath();
        if (string.IsNullOrWhiteSpace(gamePath) || !Directory.Exists(gamePath))
        {
            return PluginDataOutcome.Fail("未配置有效的游戏安装目录，无法生成部署计划");
        }

        var method = DeploymentPlanBuilder.ParseMethod(_settingsService?.GetSetting(
            SettingKeys.DefaultDeploymentMethod, nameof(DeploymentMethod.Copy))) ?? DeploymentMethod.Copy;
        var order = DeploymentPlanBuilder.ParseOrder(_settingsService?.GetSetting(
            SettingKeys.DefaultDeploymentOrder, DeploymentOrder.TopToBottom.ToString())) ?? DeploymentOrder.TopToBottom;
        var lockLoaders = _settingsService?.IsLoaderOrderLocked() ?? false;

        var enabledIds = profile.Mods.Where(item => item.Enabled).Select(item => item.ModId).ToList();
        var modsById = (await _modRepository.GetByIdsAsync(enabledIds, cancellationToken).ConfigureAwait(false))
            .ToDictionary(mod => mod.Id);
        foreach (var mod in modsById.Values)
        {
            await BslProfilePolicy.EnsureDetectedAsync(mod, _modRepository, cancellationToken).ConfigureAwait(false);
        }

        var tracked = await _deploymentRepository.GetCurrentDeploymentsAsync(gamePath, cancellationToken).ConfigureAwait(false);
        var trackedTargets = tracked.SelectMany(record => record.Files)
            .Select(file => DeploymentPlanBuilder.NormalizePath(file.TargetPath))
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var plan = await new DeploymentPlanBuilder().BuildProfilePlanAsync(profile, modsById, method, order, gamePath,
            lockLoaders, trackedTargets, cancellationToken).ConfigureAwait(false);

        var info = new PluginDeploymentPlanInfo
        {
            ProfileId = profile.Id,
            ProfileName = profile.Name,
            Method = plan.Method.ToString(),
            Order = plan.Order.ToString(),
            ModCount = plan.Mods.Count,
            FileCount = plan.Files.Count,
            SkippedModNames = plan.SkippedModNames.ToList()
        };

        foreach (var plannedMod in plan.Mods)
        {
            var modInfo = new PluginDeploymentPlanMod
            {
                ModId = plannedMod.Mod.Id,
                ModName = plannedMod.Mod.Name,
                Version = plannedMod.Mod.Version,
                FileCount = plan.Files.Count(file => file.ModId == plannedMod.Mod.Id)
            };

            foreach (var file in plan.Files.Where(file => file.ModId == plannedMod.Mod.Id))
            {
                var targetRelative = Path.GetRelativePath(plan.GamePath, file.TargetPath).Replace('\\', '/');
                modInfo.Files.Add(new PluginDeploymentPlanFile
                {
                    SourceRelativePath = file.SourceRelativePath.Replace('\\', '/'),
                    TargetRelativePath = targetRelative,
                    Method = file.Method.ToString()
                });
            }

            info.Mods.Add(modInfo);
        }

        return Ok(info);
    }

    #endregion

    #region Archive

    private async Task<PluginDataOutcome> HandleArchiveAsync(string operation, string? payloadJson, CancellationToken cancellationToken)
    {
        switch (operation)
        {
            case PluginDataOperations.ReadFile:
                return await ReadModFileAsync(payloadJson, cancellationToken).ConfigureAwait(false);
            case PluginDataOperations.GetModHash:
            {
                var payload = Deserialize<PluginDataModIdPayload>(payloadJson);
                var mod = payload is null ? null : await _modRepository.GetByIdAsync(payload.ModId, cancellationToken).ConfigureAwait(false);
                if (mod is null)
                {
                    return Ok(null);
                }

                var hash = mod.Hash;
                var fingerprint = mod.ContentFingerprint;
                if ((string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(fingerprint))
                    && !string.IsNullOrWhiteSpace(mod.Path) && Directory.Exists(mod.Path))
                {
                    var calculated = await ModHashService.CalculateWithFingerprintAsync(mod.Path, cancellationToken).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(hash)) hash = calculated.Hash;
                    if (string.IsNullOrWhiteSpace(fingerprint)) fingerprint = calculated.Fingerprint;
                }

                return Ok(new PluginModHashInfo { ModId = mod.Id, Hash = hash, ContentFingerprint = fingerprint });
            }
            case PluginDataOperations.GetResourceType:
            {
                var payload = Deserialize<PluginDataResourceTypePayload>(payloadJson);
                var definition = payload is null ? null : ResourceTypeCatalog.All.FirstOrDefault(type => type.Id == payload.TypeId);
                return Ok(definition is null ? null : new PluginResourceTypeInfo
                {
                    Id = definition.Id,
                    HexId = definition.HexId,
                    Name = definition.Name,
                    DisplayName = definition.DisplayName
                });
            }
            case PluginDataOperations.GetCompatibilityResults:
            {
                if (_compatibilityStore is null)
                {
                    return Ok(new List<PluginModCompatibilityInfo>());
                }

                var stored = await _compatibilityStore.GetAllAsync(cancellationToken).ConfigureAwait(false);
                return Ok(stored.Select(item => new PluginModCompatibilityInfo
                {
                    ModId = item.ModId,
                    Status = item.Status.ToString(),
                    Reason = item.Reason.ToString(),
                    UnitCount = item.UnitCount,
                    ComparedUnitCount = item.ComparedUnitCount,
                    HasBlockingIssues = item.HasBlockingIssues,
                    ReferenceSource = item.ReferenceSource,
                    Issues = item.Issues.ToList(),
                    CheckedAtUtc = item.CheckedAtUtc
                }).ToList());
            }
            case PluginDataOperations.CompareMods:
            {
                var payload = Deserialize<PluginDataComparePayload>(payloadJson);
                if (payload is null)
                {
                    return Ok(null);
                }

                var left = await _modRepository.GetByIdAsync(payload.LeftModId, cancellationToken).ConfigureAwait(false);
                var right = await _modRepository.GetByIdAsync(payload.RightModId, cancellationToken).ConfigureAwait(false);
                if (left is null || right is null)
                {
                    return Ok(null);
                }

                var leftFiles = IndexFilesBySize(left);
                var rightFiles = IndexFilesBySize(right);
                var diff = new PluginModDiffInfo { LeftModId = left.Id, RightModId = right.Id };

                foreach (var pair in rightFiles)
                {
                    if (!leftFiles.TryGetValue(pair.Key, out var leftSize))
                    {
                        diff.AddedPaths.Add(pair.Key);
                    }
                    else if (leftSize != pair.Value)
                    {
                        diff.ChangedPaths.Add(pair.Key);
                    }
                    else
                    {
                        diff.UnchangedCount++;
                    }
                }

                foreach (var path in leftFiles.Keys)
                {
                    if (!rightFiles.ContainsKey(path))
                    {
                        diff.RemovedPaths.Add(path);
                    }
                }

                diff.AddedPaths.Sort(StringComparer.OrdinalIgnoreCase);
                diff.RemovedPaths.Sort(StringComparer.OrdinalIgnoreCase);
                diff.ChangedPaths.Sort(StringComparer.OrdinalIgnoreCase);
                return Ok(diff);
            }
            default:
                return PluginDataOutcome.Fail($"未知归档操作：{operation}");
        }
    }

    private async Task<PluginDataOutcome> ReadModFileAsync(string? payloadJson, CancellationToken cancellationToken)
    {
        var payload = Deserialize<PluginDataReadFilePayload>(payloadJson);
        if (payload is null || string.IsNullOrWhiteSpace(payload.RelativePath))
        {
            return Ok(null);
        }

        var mod = await _modRepository.GetByIdAsync(payload.ModId, cancellationToken).ConfigureAwait(false);
        if (mod is null || string.IsNullOrWhiteSpace(mod.Path) || !Directory.Exists(mod.Path))
        {
            return Ok(null);
        }

        var fullPath = ResolveInsideRoot(mod.Path, payload.RelativePath);
        if (fullPath is null || !File.Exists(fullPath))
        {
            return Ok(null);
        }

        // 拒绝通过符号链接/联接点读取模组目录之外的文件：逐级检查模组根目录到目标之间的每一段。
        // 只看叶子文件会漏掉“中间目录是联接点、文件本身是普通文件”的情况
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mod.Path));
            var current = root;
            foreach (var segment in Path.GetRelativePath(root, fullPath)
                         .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    return Ok(null);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Ok(null);
        }

        var maxBytes = Math.Clamp(payload.MaxBytes <= 0 ? 262144 : payload.MaxBytes, 1, MaxReadBytes);
        var info = new FileInfo(fullPath);
        var length = info.Length;
        var toRead = (int)Math.Min(length, maxBytes);

        var buffer = new byte[toRead];
        await using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
        {
            var read = 0;
            while (read < toRead)
            {
                var chunk = await stream.ReadAsync(buffer.AsMemory(read, toRead - read), cancellationToken).ConfigureAwait(false);
                if (chunk == 0)
                {
                    break;
                }

                read += chunk;
            }

            if (read < toRead)
            {
                Array.Resize(ref buffer, read);
            }
        }

        var content = new PluginModFileContent
        {
            RelativePath = payload.RelativePath.Replace('\\', '/'),
            Size = length,
            ReturnedBytes = buffer.Length,
            IsTruncated = length > buffer.Length
        };

        if (TryDecodeUtf8Text(buffer, out var text))
        {
            content.Text = text;
        }
        else
        {
            content.IsBinary = true;
            content.Base64 = Convert.ToBase64String(buffer);
        }

        return Ok(content);
    }

    private static string? ResolveInsideRoot(string root, string relativePath)
    {
        try
        {
            if (Path.IsPathRooted(relativePath))
            {
                return null;
            }

            var fullRoot = Path.GetFullPath(root);
            var fullPath = Path.GetFullPath(Path.Combine(fullRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            var relative = Path.GetRelativePath(fullRoot, fullPath);
            if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            {
                return null;
            }

            return fullPath;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool TryDecodeUtf8Text(byte[] bytes, out string text)
    {
        text = string.Empty;
        if (bytes.Length == 0)
        {
            return true;
        }

        if (Array.IndexOf(bytes, (byte)0) >= 0)
        {
            return false;
        }

        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static Dictionary<string, long> IndexFilesBySize(Mod mod)
    {
        var index = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(mod.Path) || !Directory.Exists(mod.Path))
        {
            return index;
        }

        foreach (var file in EnumerateFiles(mod.Path))
        {
            var info = new FileInfo(file);
            index[ToRelativePath(mod.Path, file)] = info.Length;
            if (index.Count >= MaxListedFiles)
            {
                break;
            }
        }

        return index;
    }

    /// <summary>递归枚举模组目录内普通文件，跳过重解析点，避免符号链接环与越界读取。</summary>
    private static IEnumerable<string> EnumerateFiles(string root)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        try
        {
            return Directory.EnumerateFiles(root, "*", options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }

    private static string ToRelativePath(string root, string file)
        => Path.GetRelativePath(root, file).Replace('\\', '/');

    #endregion

    private static T? Deserialize<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, PluginDataJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static PluginDataOutcome Ok(object? value)
        => PluginDataOutcome.Ok(value is null ? "null" : JsonSerializer.Serialize(value, PluginDataJson.Options));
}
