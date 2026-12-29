using System.Globalization;
using HD2Mimnt.Core.Analysis;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.ModelPreview;
using Microsoft.Extensions.Logging;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// 库内内容搜索：按目录内容戳增量维护 ModContentEntries（后台磁盘扫描），
/// 查询时按当前配置的部署顺序与选项合成“生效 / 被覆盖 / 未加入当前配置”。
/// 组合结果只在查询时计算，不写回数据库。
/// </summary>
public sealed class ModContentSearchService
{
    private readonly IModRepository _modRepository;
    private readonly IModContentIndexRepository _indexRepository;
    private readonly IProfileRepository _profileRepository;
    private readonly SettingsService? _settingsService;
    private readonly ILogger<ModContentSearchService>? _logger;
    private readonly ModContentIndexService? _indexService;
    private readonly SemaphoreSlim _indexGate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly HashSet<Guid> _dirtyModIds = new();
    private bool _needsFullCheck = true;
    private bool _hasCompletedOnce;

    public ModContentSearchService(
        IModRepository modRepository,
        IModContentIndexRepository indexRepository,
        IProfileRepository profileRepository,
        SettingsService? settingsService = null,
        ILogger<ModContentSearchService>? logger = null,
        ModContentIndexService? indexService = null)
    {
        _modRepository = modRepository;
        _indexRepository = indexRepository;
        _profileRepository = profileRepository;
        _settingsService = settingsService;
        _logger = logger;
        _indexService = indexService;
    }

    /// <summary>输入是否为内容搜索语法（# 前缀且词元非空）。UI 据此把搜索交给本服务。</summary>
    public static bool IsContentQuery(string? text) => ModContentQuery.TryParse(text, out _);

    /// <summary>标记模组集合或全部模组需要重检内容戳；实际扫描留到下次 EnsureIndexedAsync。</summary>
    public void Invalidate(Guid? modId = null)
    {
        if (_indexService is not null && _settingsService?.IsResourceRelationshipsEnabled == true)
        {
            _indexService.Invalidate(modId);
            return;
        }
        lock (_stateLock)
        {
            if (modId is { } id)
            {
                if (_hasCompletedOnce) _dirtyModIds.Add(id);
            }
            else
            {
                _needsFullCheck = true;
            }
        }
    }

    /// <summary>
    /// 按目录内容戳增量刷新内容索引。已索引且内容戳未变的模组不重读盘；
    /// 取消或失败时恢复待检标志，下次调用会重试未完成部分。
    /// </summary>
    public async Task<int> EnsureIndexedAsync(CancellationToken cancellationToken = default)
    {
        if (_indexService is not null && _settingsService?.IsResourceRelationshipsEnabled == true)
            return await _indexService.EnsureIndexedAsync(cancellationToken);
        await _indexGate.WaitAsync(cancellationToken);
        try
        {
            bool fullCheck;
            HashSet<Guid> dirty;
            lock (_stateLock)
            {
                if (_hasCompletedOnce && !_needsFullCheck && _dirtyModIds.Count == 0) return 0;
                fullCheck = _needsFullCheck;
                dirty = new HashSet<Guid>(_dirtyModIds);
                _needsFullCheck = false;
                _dirtyModIds.Clear();
            }
            try
            {
                var rebuilt = await Task.Run(() => RefreshCoreAsync(fullCheck, dirty, cancellationToken), cancellationToken);
                lock (_stateLock) _hasCompletedOnce = true;
                if (rebuilt > 0) _logger?.LogInformation("内容索引刷新完成：重扫 {RebuiltCount} 个模组", rebuilt);
                return rebuilt;
            }
            catch
            {
                lock (_stateLock)
                {
                    _needsFullCheck = true;
                    foreach (var id in dirty) _dirtyModIds.Add(id);
                }
                throw;
            }
        }
        finally
        {
            _indexGate.Release();
        }
    }

    private async Task<int> RefreshCoreAsync(bool fullCheck, HashSet<Guid> dirty, CancellationToken cancellationToken)
    {
        var mods = (await _modRepository.GetAllAsync(cancellationToken).ConfigureAwait(false)).ToList();
        var states = await _indexRepository.GetAllStatesAsync(cancellationToken).ConfigureAwait(false);
        var rebuilt = 0;
        foreach (var mod in mods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!fullCheck && !dirty.Contains(mod.Id)) continue;
            var stamp = ModContentScanner.ComputeStamp(mod.Path, cancellationToken);
            if (states.TryGetValue(mod.Id, out var existing) && existing.Stamp == stamp) continue;
            var scan = ModContentScanner.Scan(mod.Path, cancellationToken);
            await _indexRepository.ReplaceModAsync(mod.Id, scan.Entries, new ModContentIndexState
            {
                ModId = mod.Id,
                Stamp = stamp,
                IndexedAtUtc = DateTime.UtcNow,
                Warning = scan.Warning
            }, cancellationToken).ConfigureAwait(false);
            rebuilt++;
        }
        return rebuilt;
    }

    /// <summary>
    /// 执行一次内容搜索。<paramref name="ensureIndex"/> 为 true 时先增量刷新索引（仅首次或模组变更后真正扫描）。
    /// 返回 Recognized=false 时调用方应走原有元数据搜索。
    /// </summary>
    public async Task<ModContentSearchResult> SearchAsync(string query, Guid? profileId,
        bool ensureIndex = false, CancellationToken cancellationToken = default)
    {
        if (!ModContentQuery.TryParse(query, out var parsed))
            return new() { Recognized = false };
        if (ensureIndex) await EnsureIndexedAsync(cancellationToken);

        var warnings = new List<string>();
        var isResourceQuery = parsed.Kind == ModContentQueryKind.ResourceIdPrefix;
        IReadOnlyList<ModContentEntry> rows;
        if (parsed.Kind == ModContentQueryKind.ResourceIdPrefix)
        {
            rows = await _indexRepository.FindByResourceIdPrefixAsync(parsed.Value, cancellationToken);
        }
        else if (ModContentTypeNames.TryResolve(parsed.Value, out var typeId))
        {
            isResourceQuery = true;
            rows = await _indexRepository.FindByTypeIdsAsync([typeId.ToString("x16")], cancellationToken);
        }
        else
        {
            rows = await _indexRepository.FindByPathFragmentAsync(parsed.Value, cancellationToken);
        }
        if (rows.Count == 0)
            return new() { Recognized = true, Warnings = warnings };

        var profile = profileId is { } id
            ? await _profileRepository.GetByIdAsync(id, cancellationToken)
            : await _profileRepository.GetActiveProfileAsync(cancellationToken);

        var modIds = new HashSet<Guid>(rows.Select(row => row.ModId));
        if (profile != null) modIds.UnionWith(profile.Mods.Select(item => item.ModId));
        var modsById = (await _modRepository.GetByIdsAsync(modIds, cancellationToken)).ToDictionary(mod => mod.Id);

        var profileMods = new Dictionary<Guid, ProfileMod>();
        if (profile != null)
            foreach (var item in profile.Mods) profileMods[item.ModId] = item;

        Dictionary<Guid, int>? orderByMod = null;
        Dictionary<Guid, HashSet<string>>? selectedByMod = null;
        Dictionary<(string TypeId, string ResourceId), int>? winnerOrder = null;
        if (profile != null)
        {
            var direction = _settingsService?.GetSetting(SettingKeys.DefaultDeploymentOrder,
                DeploymentOrder.TopToBottom.ToString()) == DeploymentOrder.BottomToTop.ToString()
                ? DeploymentOrder.BottomToTop : DeploymentOrder.TopToBottom;
            var sequence = BslProfilePolicy.DeploymentSequence(profile, modsById, direction,
                _settingsService?.IsLoaderOrderLocked() ?? false);
            orderByMod = new Dictionary<Guid, int>();
            selectedByMod = new Dictionary<Guid, HashSet<string>>();
            for (var index = 0; index < sequence.Count; index++)
            {
                var item = sequence[index];
                orderByMod[item.ModId] = index;
                selectedByMod[item.ModId] = ResolveSelectedFiles(modsById.GetValueOrDefault(item.ModId),
                    item.OptionsJson, warnings, cancellationToken);
            }
            if (isResourceQuery)
            {
                winnerOrder = new Dictionary<(string TypeId, string ResourceId), int>();
                foreach (var row in rows)
                {
                    if (row.Kind != ModContentKind.PatchResource || row.TypeId == null || row.ResourceId == null) continue;
                    if (!orderByMod.TryGetValue(row.ModId, out var order)) continue;
                    if (!selectedByMod.TryGetValue(row.ModId, out var selected) || !selected.Contains(row.RelativePath)) continue;
                    var key = (row.TypeId, row.ResourceId);
                    if (!winnerOrder.TryGetValue(key, out var current) || order > current) winnerOrder[key] = order;
                }
            }
        }

        var hits = new List<ModContentSearchHit>();
        foreach (var group in rows.GroupBy(row => row.ModId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!modsById.TryGetValue(group.Key, out var mod)) continue;
            var matchedRows = group.ToList();
            ModContentMatchState state;
            if (profile == null)
                state = ModContentMatchState.Unknown;
            else if (!profileMods.TryGetValue(group.Key, out var profileMod))
                state = ModContentMatchState.NotInProfile;
            else if (!profileMod.Enabled)
                state = ModContentMatchState.Disabled;
            else if (!isResourceQuery)
                state = ModContentMatchState.Effective;
            else
            {
                var effective = false;
                foreach (var row in matchedRows)
                {
                    if (row.Kind != ModContentKind.PatchResource || row.TypeId == null || row.ResourceId == null)
                    {
                        effective = true;
                        break;
                    }
                    if (orderByMod != null && selectedByMod != null && winnerOrder != null
                        && orderByMod.TryGetValue(group.Key, out var order)
                        && selectedByMod.TryGetValue(group.Key, out var selected)
                        && selected.Contains(row.RelativePath)
                        && winnerOrder.TryGetValue((row.TypeId, row.ResourceId), out var winner) && winner == order)
                    {
                        effective = true;
                        break;
                    }
                }
                state = effective ? ModContentMatchState.Effective : ModContentMatchState.Overridden;
            }
            hits.Add(new ModContentSearchHit
            {
                Mod = mod,
                MatchedCount = matchedRows.Count,
                Sample = Describe(matchedRows[0]),
                State = state
            });
        }
        hits.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Mod.Name, right.Mod.Name));
        return new() { Recognized = true, Hits = hits, Warnings = warnings };
    }

    private static HashSet<string> ResolveSelectedFiles(Mod? mod, string? optionsJson, List<string> warnings,
        CancellationToken cancellationToken)
    {
        var selected = new HashSet<string>(StringComparer.Ordinal);
        if (mod == null || string.IsNullOrWhiteSpace(mod.Path)) return selected;
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mod.Path));
            foreach (var file in PatchDeploymentPlanner.CollectSelectedFiles(mod, optionsJson, cancellationToken))
            {
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/').ToLowerInvariant();
                if (!relative.StartsWith("../", StringComparison.Ordinal)) selected.Add(relative);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                       or InvalidOperationException or ArgumentException)
        {
            warnings.Add($"{mod.Name}: {ex.Message}");
        }
        return selected;
    }

    private static string Describe(ModContentEntry row)
    {
        if (row.Kind == ModContentKind.PatchResource && row.ResourceId != null)
        {
            var typeName = ulong.TryParse(row.TypeId, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var typeId)
                ? PatchResourceTypeIds.GetDisplayName(typeId)
                : "Unknown";
            return $"{typeName} {row.ResourceId}";
        }
        return row.RelativePath;
    }
}
