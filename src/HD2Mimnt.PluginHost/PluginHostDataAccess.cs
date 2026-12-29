using HD2Mimnt.Core.IPC;
using HD2Mimnt.PluginSDK;

namespace HD2Mimnt.PluginHost;

/// <summary>
/// 宿主侧的只读数据能力实现：全部经 <see cref="PluginHostDataClient"/> 请求主程序代理取数。
/// 权限快照本地先判一次（快速失败），主程序侧还会再校验一次（防御深度）。
/// </summary>
internal static class PluginHostPermission
{
    public static void Ensure(Func<string, bool>? permissionCheck, string permission)
    {
        if (permissionCheck is { } check && !check(permission))
        {
            throw new UnauthorizedAccessException($"插件没有 '{permission}' 权限");
        }
    }
}

/// <summary>Implementation of IPluginModAccess (read-only, via IPC).</summary>
public sealed class PluginHostModAccess : IPluginModAccess
{
    private const string MetadataPermission = PluginPermissions.ModsRead;
    private const string FilesPermission = PluginPermissions.ModFilesRead;
    private const string ResourcesPermission = PluginPermissions.ModResourcesRead;
    private readonly PluginHostDataClient _client;
    private readonly Func<string, bool>? _permissionCheck;

    public PluginHostModAccess(PluginHostDataClient client, Func<string, bool>? permissionCheck = null)
    {
        _client = client;
        _permissionCheck = permissionCheck;
    }

    public Task<PluginModInfo?> GetModAsync(Guid modId, CancellationToken cancellationToken = default)
    {
        PluginHostPermission.Ensure(_permissionCheck, MetadataPermission);
        return _client.RequestAsync<PluginModInfo>(PluginDataCapabilities.Mods, PluginDataOperations.GetMod,
            new PluginDataIdPayload { Id = modId }, cancellationToken);
    }

    public Task<List<PluginModInfo>> GetAllModsAsync(CancellationToken cancellationToken = default)
    {
        PluginHostPermission.Ensure(_permissionCheck, MetadataPermission);
        return RequestListAsync<PluginModInfo>(PluginDataOperations.GetAllMods, null, cancellationToken);
    }

    public Task<List<PluginModInfo>> GetModsByCategoryAsync(string category, CancellationToken cancellationToken = default)
    {
        PluginHostPermission.Ensure(_permissionCheck, MetadataPermission);
        return RequestListAsync<PluginModInfo>(PluginDataOperations.GetModsByCategory,
            new PluginDataStringPayload { Value = category ?? string.Empty }, cancellationToken);
    }

    public Task<List<PluginModInfo>> GetModsByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        PluginHostPermission.Ensure(_permissionCheck, MetadataPermission);
        return RequestListAsync<PluginModInfo>(PluginDataOperations.GetModsByTag,
            new PluginDataStringPayload { Value = tag ?? string.Empty }, cancellationToken);
    }

    public async Task<PluginModSearchResult> SearchModsAsync(string? query, int skip = 0, int take = 50, CancellationToken cancellationToken = default)
    {
        PluginHostPermission.Ensure(_permissionCheck, MetadataPermission);
        var result = await _client.RequestAsync<PluginModSearchResult>(PluginDataCapabilities.Mods, PluginDataOperations.SearchMods,
            new PluginDataSearchPayload { Query = query, Skip = skip, Take = take }, cancellationToken).ConfigureAwait(false);
        return result ?? new PluginModSearchResult { Skip = skip, Take = take };
    }

    public Task<List<PluginModFileInfo>> GetModFilesAsync(Guid modId, CancellationToken cancellationToken = default)
    {
        PluginHostPermission.Ensure(_permissionCheck, FilesPermission);
        return RequestListAsync<PluginModFileInfo>(PluginDataOperations.GetModFiles,
            new PluginDataModIdPayload { ModId = modId }, cancellationToken);
    }

    public Task<List<PluginModResourceInfo>> GetModResourcesAsync(Guid modId, CancellationToken cancellationToken = default)
    {
        PluginHostPermission.Ensure(_permissionCheck, ResourcesPermission);
        return RequestListAsync<PluginModResourceInfo>(PluginDataOperations.GetModResources,
            new PluginDataModIdPayload { ModId = modId }, cancellationToken);
    }

    private async Task<List<T>> RequestListAsync<T>(string operation, object? payload, CancellationToken cancellationToken)
    {
        var result = await _client.RequestAsync<List<T>>(PluginDataCapabilities.Mods, operation, payload, cancellationToken)
            .ConfigureAwait(false);
        return result ?? new List<T>();
    }
}

/// <summary>Implementation of IPluginDeploymentAccess (read-only, via IPC).</summary>
public sealed class PluginHostDeploymentAccess : IPluginDeploymentAccess
{
    private const string Permission = PluginPermissions.DeploymentRead;
    private readonly PluginHostDataClient _client;
    private readonly Func<string, bool>? _permissionCheck;

    public PluginHostDeploymentAccess(PluginHostDataClient client, Func<string, bool>? permissionCheck = null)
    {
        _client = client;
        _permissionCheck = permissionCheck;
    }

    public async Task<List<PluginProfileInfo>> GetProfilesAsync(CancellationToken cancellationToken = default)
    {
        PluginHostPermission.Ensure(_permissionCheck, Permission);
        var result = await _client.RequestAsync<List<PluginProfileInfo>>(PluginDataCapabilities.Deployment,
            PluginDataOperations.GetProfiles, null, cancellationToken).ConfigureAwait(false);
        return result ?? new List<PluginProfileInfo>();
    }

    public Task<PluginProfileInfo?> GetActiveProfileAsync(CancellationToken cancellationToken = default)
    {
        PluginHostPermission.Ensure(_permissionCheck, Permission);
        return _client.RequestAsync<PluginProfileInfo>(PluginDataCapabilities.Deployment,
            PluginDataOperations.GetActiveProfile, null, cancellationToken);
    }

    public async Task<List<PluginDeploymentRecordInfo>> GetCurrentDeploymentsAsync(CancellationToken cancellationToken = default)
    {
        PluginHostPermission.Ensure(_permissionCheck, Permission);
        var result = await _client.RequestAsync<List<PluginDeploymentRecordInfo>>(PluginDataCapabilities.Deployment,
            PluginDataOperations.GetCurrentDeployments, null, cancellationToken).ConfigureAwait(false);
        return result ?? new List<PluginDeploymentRecordInfo>();
    }

    public Task<PluginDeploymentPlanInfo?> GetDeploymentPlanAsync(Guid? profileId = null, CancellationToken cancellationToken = default)
    {
        PluginHostPermission.Ensure(_permissionCheck, Permission);
        return _client.RequestAsync<PluginDeploymentPlanInfo>(PluginDataCapabilities.Deployment,
            PluginDataOperations.GetDeploymentPlan, new PluginDataPlanPayload { ProfileId = profileId }, cancellationToken);
    }
}

/// <summary>Implementation of IPluginArchiveAccess (read-only, via IPC).</summary>
public sealed class PluginHostArchiveAccess : IPluginArchiveAccess
{
    private const string FilesPermission = PluginPermissions.ModFilesRead;
    private const string ResourcesPermission = PluginPermissions.ModResourcesRead;
    private readonly PluginHostDataClient _client;
    private readonly Func<string, bool>? _permissionCheck;

    public PluginHostArchiveAccess(PluginHostDataClient client, Func<string, bool>? permissionCheck = null)
    {
        _client = client;
        _permissionCheck = permissionCheck;
    }

    public Task<PluginModFileContent?> ReadFileAsync(Guid modId, string relativePath, int maxBytes = 262144, CancellationToken cancellationToken = default)
    {
        PluginHostPermission.Ensure(_permissionCheck, FilesPermission);
        return _client.RequestAsync<PluginModFileContent>(PluginDataCapabilities.Archive, PluginDataOperations.ReadFile,
            new PluginDataReadFilePayload { ModId = modId, RelativePath = relativePath ?? string.Empty, MaxBytes = maxBytes },
            cancellationToken);
    }

    public Task<PluginModHashInfo?> GetModHashAsync(Guid modId, CancellationToken cancellationToken = default)
    {
        PluginHostPermission.Ensure(_permissionCheck, FilesPermission);
        return _client.RequestAsync<PluginModHashInfo>(PluginDataCapabilities.Archive, PluginDataOperations.GetModHash,
            new PluginDataModIdPayload { ModId = modId }, cancellationToken);
    }

    public Task<PluginResourceTypeInfo?> GetResourceTypeAsync(ulong typeId, CancellationToken cancellationToken = default)
    {
        // 资源类型目录是静态常量表，不涉及宿主数据，不需要权限
        return _client.RequestAsync<PluginResourceTypeInfo>(PluginDataCapabilities.Archive,
            PluginDataOperations.GetResourceType, new PluginDataResourceTypePayload { TypeId = typeId }, cancellationToken);
    }

    public async Task<List<PluginModCompatibilityInfo>> GetCompatibilityResultsAsync(CancellationToken cancellationToken = default)
    {
        PluginHostPermission.Ensure(_permissionCheck, ResourcesPermission);
        var result = await _client.RequestAsync<List<PluginModCompatibilityInfo>>(PluginDataCapabilities.Archive,
            PluginDataOperations.GetCompatibilityResults, null, cancellationToken).ConfigureAwait(false);
        return result ?? new List<PluginModCompatibilityInfo>();
    }

    public Task<PluginModDiffInfo?> CompareModsAsync(Guid leftModId, Guid rightModId, CancellationToken cancellationToken = default)
    {
        PluginHostPermission.Ensure(_permissionCheck, FilesPermission);
        return _client.RequestAsync<PluginModDiffInfo>(PluginDataCapabilities.Archive, PluginDataOperations.CompareMods,
            new PluginDataComparePayload { LeftModId = leftModId, RightModId = rightModId }, cancellationToken);
    }
}
