using System.Text.Json;
using System.Collections.Concurrent;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Infrastructure.Downloads;
using Microsoft.Extensions.Logging;
using static HD2Mimnt.Infrastructure.Platforms.AyakaMods.AyakaModsMapper;

namespace HD2Mimnt.Infrastructure.Platforms.AyakaMods;

/// <summary>Read-only Ayaka tool integration. Provider identities and HTTP details stay in this module.</summary>
public sealed class AyakaModsPlatformAdapter : BasePlatformAdapter, IModBrowsePlatform,
    IModFileDownloadPlatform, IModDownloadAccessPlatform, IApiKeyPlatform, IPagedBrowsePlatform, IDisposable
{
    public const string Helldivers2GameId = "119";
    // 公开 API 无关键词参数：搜索在本机读取完整目录后筛选，缓存 15 分钟并单飞，避免重复整表扫描。
    private static readonly TimeSpan CatalogLifetime = TimeSpan.FromMinutes(15);
    private const int MaxCatalogPages = 500;
    private readonly AyakaModsApiClient _api;
    private readonly HttpClient _downloadClient;
    private readonly IHttpDownloadService _downloads;
    private readonly IDownloadOptionsProvider? _options;
    private readonly TimeProvider _time;
    // Cache only mapped public metadata: no version DTOs, raw storage URLs or credentials.
    private readonly ConcurrentDictionary<string, (DateTime Expires, int Revision, object Value)> _cache = new();
    private readonly SemaphoreSlim _catalogGate = new(1, 1);
    private CatalogSnapshot? _catalog;
    public override string Id => "ayakamods";
    public override string Name => "Ayaka Mods";
    public override PlatformCapabilities Capabilities => PlatformCapabilities.Metadata | PlatformCapabilities.Versions |
        PlatformCapabilities.Files | PlatformCapabilities.Download | PlatformCapabilities.Authentication;
    public bool IsAuthenticated => _api.IsAuthenticated;

    public AyakaModsPlatformAdapter(HttpClient apiClient, IDownloadOptionsProvider? options = null,
        string? resumeDirectory = null, string? tempDirectory = null, HttpMessageHandler? downloadTransport = null,
        ILogger<AyakaModsPlatformAdapter>? logger = null, TimeProvider? time = null) : base(apiClient)
    {
        _api = new(apiClient, logger);
        _options = options;
        _time = time ?? TimeProvider.System;
        _downloadClient = new(new DirectDownloadResponseGuard(new AyakaModsDownloadHandler(() => _api.ApiKey,
            downloadTransport ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }, logger)));
        _downloads = new HttpDownloadService(_downloadClient, options, resumeDirectory, tempDirectory);
    }

    public void SetApiKey(string value) { _api.SetApiKey(value); _catalog = null; _cache.Clear(); }
    public void ClearApiKey() { _api.ClearApiKey(); _catalog = null; _cache.Clear(); }

    private T? Cached<T>(string key, CancellationToken token) where T : class
    {
        token.ThrowIfCancellationRequested(); _api.EnsureAuthenticated();
        return _cache.TryGetValue(key, out var entry) && entry.Revision == _api.Revision && entry.Expires > DateTime.UtcNow
            ? entry.Value as T : null;
    }
    private T Remember<T>(string key, T value, int revision) where T : class
    {
        _api.EnsureRevision(revision);
        // Bound a browsing session's memory even if many pages are visited.
        if (_cache.Count >= 128) _cache.Clear();
        _cache[key] = (DateTime.UtcNow.AddMinutes(2), revision, value);
        return value;
    }

    private Task<string> GetGameIdAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _api.EnsureAuthenticated();
        return Task.FromResult(Helldivers2GameId);
    }

    public override async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        if (!IsAuthenticated) return false;
        try { _ = await _api.GetAsync($"mod-games/{Helldivers2GameId}/", cancellationToken); return true; }
        catch (HttpRequestException) { return false; }
    }

    public Task<bool> HasDirectDownloadAccessAsync(CancellationToken cancellationToken = default)
    { cancellationToken.ThrowIfCancellationRequested(); _api.EnsureAuthenticated(); return Task.FromResult(true); }

    public Task<PlatformSearchResult> BrowseAsync(ModBrowseFeed feed, CancellationToken cancellationToken = default)
        => BrowsePageAsync(feed, 1, cancellationToken);

    public async Task<PlatformSearchResult> BrowsePageAsync(ModBrowseFeed feed, int page, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        var cacheKey = $"list:{feed}:{page}";
        if (Cached<PlatformSearchResult>(cacheKey, token) is { } cached) return cached;
        var revision = _api.Revision;
        var game = await GetGameIdAsync(token);
        var order = feed switch { ModBrowseFeed.LatestAdded => "mod_date", ModBrowseFeed.LatestUpdated => "last_update", _ => "download_count" };
        var response = await _api.GetAsync($"mod-games/{game}/mods/?order={order}&direction=desc&page={page}", token);
        var mods = Array(response, "mods");
        if (mods.Any(mod => Text(mod, "game_id") != game)) throw new JsonException("A 网列表包含其它游戏，已拒绝显示。");
        var pagination = Property(response, "pagination");
        var current = checked((int)Number(pagination, "current_page"));
        var size = checked((int)Number(pagination, "per_page"));
        var total = checked((int)Number(pagination, "total"));
        if (current != page || size < 1 || total < 0) throw new JsonException("A 网分页信息无效。");
        return Remember(cacheKey, new PlatformSearchResult { Mods = mods.Select(Mod).ToList(), Page = current, PageSize = size, TotalCount = total,
            ScopeDescription = $"Ayaka Mods · Helldivers 2 · {total} · {current}" }, revision);
    }

    public override Task<PlatformSearchResult> SearchAsync(PlatformSearchQuery query, CancellationToken cancellationToken = default)
        => SearchBrowseAsync(query, cancellationToken: cancellationToken);

    /// <summary>公开 API 只提供分页列表：顺序读取完整目录后在本机按模组名或作者筛选，再按页返回。</summary>
    public async Task<PlatformSearchResult> SearchBrowseAsync(PlatformSearchQuery query, IProgress<PlatformSearchProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var terms = (query.Query ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (terms.Length == 0) throw new ArgumentException("请输入模组名或作者后搜索。");
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);
        var catalog = await GetCatalogAsync(cancellationToken, progress);
        cancellationToken.ThrowIfCancellationRequested();
        var matches = new List<(PlatformModInfo Mod, int Score)>();
        foreach (var mod in catalog.Mods)
        {
            var score = MatchScore(mod, terms);
            if (score > 0) matches.Add((mod, score));
        }
        matches.Sort(static (left, right) =>
        {
            var order = right.Score.CompareTo(left.Score);
            if (order == 0) order = right.Mod.DownloadCount.CompareTo(left.Mod.DownloadCount);
            if (order == 0) order = StringComparer.OrdinalIgnoreCase.Compare(left.Mod.Name, right.Mod.Name);
            return order != 0 ? order : StringComparer.Ordinal.Compare(left.Mod.Id, right.Mod.Id);
        });
        var skip = (long)(page - 1) * pageSize;
        var pageMods = skip >= matches.Count ? new List<PlatformModInfo>()
            : matches.Skip((int)skip).Take(pageSize).Select(item => item.Mod).ToList();
        return new PlatformSearchResult
        {
            Mods = pageMods, TotalCount = matches.Count, Page = page, PageSize = pageSize,
            ScopeDescription = $"Ayaka Mods · Helldivers 2 · {matches.Count}/{catalog.Mods.Count}"
        };
    }

    private CatalogSnapshot? CurrentCatalog()
    {
        var snapshot = _catalog;
        return snapshot != null && snapshot.Revision == _api.Revision && _time.GetUtcNow() < snapshot.ExpiresAt ? snapshot : null;
    }

    private async Task<CatalogSnapshot> GetCatalogAsync(CancellationToken token, IProgress<PlatformSearchProgress>? progress)
    {
        _api.EnsureAuthenticated();
        token.ThrowIfCancellationRequested();
        if (CurrentCatalog() is { } cached) return cached;
        await _catalogGate.WaitAsync(token);
        try
        {
            if (CurrentCatalog() is { } ready) return ready;
            var revision = _api.Revision;
            var game = await GetGameIdAsync(token);
            // 按发布时间升序翻页：新发布的模组追加在末尾，读取期间已读页保持稳定。
            var mods = new List<PlatformModInfo>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var page = 1; ; page++)
            {
                token.ThrowIfCancellationRequested();
                var response = await _api.GetAsync($"mod-games/{game}/mods/?order=mod_date&direction=asc&page={page}", token);
                var items = Array(response, "mods");
                if (items.Any(mod => Text(mod, "game_id") != game)) throw new JsonException("A 网列表包含其它游戏，已拒绝显示。");
                var pagination = Property(response, "pagination");
                var current = checked((int)Number(pagination, "current_page"));
                var size = checked((int)Number(pagination, "per_page"));
                var total = checked((int)Number(pagination, "total"));
                var last = checked((int)Number(pagination, "last_page"));
                if (size < 1 || total < 0 || last < 1 || last > MaxCatalogPages) throw new JsonException("A 网分页信息无效。");
                if (current != page)
                {
                    // 扫描期间目录缩短时服务器可能回退到末页：以已读取部分作为快照。
                    if (current < page) break;
                    throw new JsonException("A 网分页信息无效。");
                }
                foreach (var mod in items)
                {
                    var info = Mod(mod);
                    if (seen.Add(info.Id)) mods.Add(info);
                }
                progress?.Report(new(page, last));
                if (page >= last) break;
            }
            token.ThrowIfCancellationRequested();
            var snapshot = new CatalogSnapshot(revision, _time.GetUtcNow().Add(CatalogLifetime), mods);
            _api.EnsureRevision(revision);
            _catalog = snapshot;
            return snapshot;
        }
        finally { _catalogGate.Release(); }
    }

    /// <summary>每个关键词都须出现在模组名或作者中；命中名称优先于作者，名称前缀优先于包含。</summary>
    private static int MatchScore(PlatformModInfo mod, string[] terms)
    {
        var score = 0;
        foreach (var term in terms)
        {
            var inName = mod.Name.Contains(term, StringComparison.OrdinalIgnoreCase);
            var inAuthor = mod.Author.Contains(term, StringComparison.OrdinalIgnoreCase);
            if (!inName && !inAuthor) return 0;
            if (inName) score += 2 + (mod.Name.StartsWith(term, StringComparison.OrdinalIgnoreCase) ? 1 : 0);
            else score += 1;
        }
        return score;
    }

    private sealed record CatalogSnapshot(int Revision, DateTimeOffset ExpiresAt, IReadOnlyList<PlatformModInfo> Mods);

    public async Task<PlatformModInfo> GetBrowseDetailsAsync(string modId, CancellationToken cancellationToken = default)
    {
        var id = AyakaModsApiClient.Id(modId);
        if (Cached<PlatformModInfo>("mod:" + id, cancellationToken) is { } cached) return cached;
        var revision = _api.Revision;
        return Remember("mod:" + id, Mod(await GetModAsync(id, cancellationToken)), revision);
    }
    public override Task<PlatformModInfo> GetModInfoAsync(string modId, CancellationToken cancellationToken = default)
        => GetBrowseDetailsAsync(modId, cancellationToken);

    private async Task<JsonElement> GetModAsync(string modId, CancellationToken token)
    {
        var id = AyakaModsApiClient.Id(modId);
        var game = await GetGameIdAsync(token);
        var mod = Property(await _api.GetAsync($"mods/{id}/", token), "mod");
        if (Text(mod, "mod_id") != id || Text(mod, "game_id") != game)
            throw new JsonException("A 网返回的模组编号或游戏与请求不一致。");
        return mod;
    }

    private async Task<List<JsonElement>> VersionsAsync(string modId, CancellationToken token)
    {
        var id = AyakaModsApiClient.Id(modId);
        _ = await GetModAsync(id, token);
        var root = await _api.GetAsync($"mods/{id}/versions/", token);
        var versions = Array(root, "versions", "mod_versions");
        if (versions.Any(v => Property(v, "mod_id").ValueKind != JsonValueKind.Undefined && Text(v, "mod_id") != id))
            throw new JsonException("A 网版本列表包含其它模组。");
        return versions;
    }

    public override async Task<List<PlatformModFile>> GetFilesAsync(string modId, string? version = null, CancellationToken cancellationToken = default)
        => Files(await VersionsAsync(modId, cancellationToken), version);
    public override async Task<List<PlatformModVersion>> GetVersionsAsync(string modId, CancellationToken cancellationToken = default)
        => (await VersionsAsync(modId, cancellationToken)).OrderByDescending(v => Number(v, "release_date")).Select(v => new PlatformModVersion
        { Version = Text(v, "version_string"), ReleasedAt = Timestamp(v, "release_date") ?? default, ChangeLog = Text(v, "description") }).ToList();

    public override async Task<Stream> DownloadModAsync(string modId, IProgress<DownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var file = (await GetFilesAsync(modId, cancellationToken: cancellationToken)).FirstOrDefault()
            ?? throw new InvalidOperationException("A 网没有可直接下载的托管文件，请查看来源网页。");
        return await DownloadFileAsync(modId, file.Id, progress, cancellationToken);
    }

    public async Task<Stream> DownloadFileAsync(string modId, string fileVersionId, IProgress<DownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        // Refresh ownership and visibility rather than trusting a previously displayed URL or client-supplied ID.
        var files = await GetFilesAsync(modId, cancellationToken: cancellationToken);
        if (!files.Any(file => file.Id == fileVersionId)) throw new InvalidOperationException("所选 A 网文件已不可用，请重新检查。");
        var parts = fileVersionId.Split(':');
        if (parts.Length is not (2 or 3) || parts[0] != "ayaka-file") throw new InvalidOperationException("所选 A 网文件已不可用，请重新检查。");
        // 版本条目 ayaka-file:{versionId} 没有附件编号，直接请求版本下载；旧的三段式仍带 file= 参数。
        var path = parts.Length == 3 ? $"mod-versions/{parts[1]}/download?file={parts[2]}" : $"mod-versions/{parts[1]}/download";
        var uri = new Uri(AyakaModsApiClient.BaseUri, path);
        var configured = _options == null ? new DownloadOptions() : await _options.GetOptionsAsync();
        // Ayaka's fair-use guidance takes precedence over a user's global parallel segment setting.
        var options = new DownloadOptions { MaxParallelSegments = 1, MinimumSegmentSize = configured.MinimumSegmentSize,
            MaxRetries = configured.MaxRetries, RetryDelay = configured.RetryDelay,
            EnableResume = configured.EnableResume, OverwriteExisting = configured.OverwriteExisting };
        return await _downloads.DownloadAsync(uri, options, progress, cancellationToken, resumeKey: $"ayakamods:{modId}:{fileVersionId}");
    }

    public void Dispose() { _downloadClient.Dispose(); _api.Dispose(); _catalogGate.Dispose(); }
}
