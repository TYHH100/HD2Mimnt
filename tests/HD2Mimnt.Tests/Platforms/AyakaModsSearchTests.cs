using System.Globalization;
using System.Text.Json;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Infrastructure.Platforms.AyakaMods;

namespace HD2Mimnt.Tests.Platforms;

/// <summary>A 网公开 API 无关键词参数：搜索读取完整目录后在本机筛选，测试用模拟目录页验证。</summary>
public sealed partial class AyakaModsPlatformTests
{
    [Fact]
    public async Task Search_ShouldIndexCatalogPagesSequentiallyAndFilterByTitleOrAuthor()
    {
        using var handler = new Handler(request => Json(QueryPage(request) == 1
            ? CatalogPage(1, 2, 2, 4, (1, "WeakPoint Lock-On v2", "potatoman", 10), (2, "Armor Pack", "Builder", 50))
            : CatalogPage(2, 2, 2, 4, (3, "Weakpoint Radar", "chfb", 30), (4, "Helmet", "potatoman", 5))));
        using var client = new HttpClient(handler);
        using var platform = new AyakaModsPlatformAdapter(client);
        platform.SetApiKey("test-key");
        var progress = new List<PlatformSearchProgress>();
        var result = await platform.SearchBrowseAsync(new() { Query = "weakpoint", Page = 1, PageSize = 20 },
            new SyncProgress<PlatformSearchProgress>(progress.Add));
        Assert.Equal(2, result.TotalCount);
        Assert.Equal(new[] { "3", "1" }, result.Mods.Select(mod => mod.Id));
        Assert.Equal(1, result.Page);
        Assert.Equal(20, result.PageSize);
        Assert.False(result.HasNextPage);
        Assert.Equal(new[] { (1, 2), (2, 2) }, progress.Select(item => (item.CurrentPage, item.TotalPages)));
        Assert.Equal(new[]
        {
            "https://ayakamods.com/api/mod-games/119/mods/?order=mod_date&direction=asc&page=1",
            "https://ayakamods.com/api/mod-games/119/mods/?order=mod_date&direction=asc&page=2"
        }, handler.Requests.Select(request => request.Url));
        Assert.All(handler.Requests, request => Assert.Equal("test-key", request.Key));
        Assert.False(client.DefaultRequestHeaders.Contains("XF-Api-Key"));

        // 索引已缓存：作者、大小写与多词（名称 + 作者）筛选都不再请求服务器。
        var byAuthor = await platform.SearchBrowseAsync(new() { Query = "  POTATOMAN  " });
        Assert.Equal(new[] { "1", "4" }, byAuthor.Mods.Select(mod => mod.Id));
        Assert.Equal(2, byAuthor.TotalCount);
        Assert.Equal("1", Assert.Single((await platform.SearchBrowseAsync(new() { Query = "weakpoint potatoman" })).Mods).Id);
        Assert.Empty((await platform.SearchBrowseAsync(new() { Query = "no-such-mod" })).Mods);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Search_ShouldPageLocallyAndClampOutOfRangePages()
    {
        using var handler = new Handler(_ => Json(CatalogPage(1, 3, 1, 3,
            (10, "Armor A", "x", 5), (11, "Armor B", "y", 50), (12, "Armor C", "z", 20))));
        using var client = new HttpClient(handler);
        using var platform = new AyakaModsPlatformAdapter(client);
        platform.SetApiKey("test-key");
        var first = await platform.SearchBrowseAsync(new() { Query = "armor", Page = 0, PageSize = 2 });
        Assert.Equal(1, first.Page);
        Assert.Equal(3, first.TotalCount);
        Assert.Equal(new[] { "11", "12" }, first.Mods.Select(mod => mod.Id));
        Assert.True(first.HasNextPage);
        var second = await platform.SearchBrowseAsync(new() { Query = "armor", Page = 2, PageSize = 2 });
        Assert.Equal(new[] { "10" }, second.Mods.Select(mod => mod.Id));
        Assert.False(second.HasNextPage);
        var beyond = await platform.SearchBrowseAsync(new() { Query = "armor", Page = 5, PageSize = 2 });
        Assert.Empty(beyond.Mods);
        Assert.Equal(3, beyond.TotalCount);
        Assert.Equal(5, beyond.Page);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Search_ShouldRejectEmptyQueryWithoutRequests()
    {
        using var handler = new Handler(_ => Json(CatalogPage(1, 1, 1, 1, (1, "Armor", "Builder", 1))));
        using var client = new HttpClient(handler);
        using var platform = new AyakaModsPlatformAdapter(client);
        platform.SetApiKey("test-key");
        await Assert.ThrowsAsync<ArgumentException>(() => platform.SearchAsync(new() { Query = "   " }));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("""{"mods":[{"mod_id":1,"game_id":119,"title":"Armor"}],"pagination":{"current_page":1,"per_page":2,"total":1}}""")]
    [InlineData("""{"mods":[],"pagination":{"current_page":1,"per_page":2,"last_page":0,"total":0}}""")]
    [InlineData("""{"mods":[],"pagination":{"current_page":1,"per_page":2,"last_page":501,"total":0}}""")]
    [InlineData("""{"mods":[],"pagination":{"current_page":2,"per_page":2,"last_page":2,"total":2}}""")]
    [InlineData("""{"mods":[{"mod_id":1,"game_id":1,"title":"Other game"}],"pagination":{"current_page":1,"per_page":2,"last_page":1,"total":1}}""")]
    public async Task Search_ShouldRejectForeignGamesAndInvalidCatalogPagingWithoutCaching(string body)
    {
        using var handler = new Handler(_ => Json(body));
        using var client = new HttpClient(handler);
        using var platform = new AyakaModsPlatformAdapter(client);
        platform.SetApiKey("test-key");
        await Assert.ThrowsAsync<JsonException>(() => platform.SearchBrowseAsync(new() { Query = "armor" }));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Search_ShouldNotCachePartialCatalogAfterCancellation()
    {
        var failPage2 = true;
        var cts = new CancellationTokenSource();
        using var handler = new Handler(request =>
        {
            if (QueryPage(request) == 2 && failPage2)
            {
                failPage2 = false;
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }
            return Json(QueryPage(request) == 1
                ? CatalogPage(1, 2, 2, 4, (1, "Armor One", "Builder", 10), (2, "Helmet", "Builder", 5))
                : CatalogPage(2, 2, 2, 4, (3, "Armor Two", "Builder", 30), (4, "Cape", "Other", 1)));
        });
        using var client = new HttpClient(handler);
        using var platform = new AyakaModsPlatformAdapter(client);
        platform.SetApiKey("test-key");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => platform.SearchBrowseAsync(new() { Query = "armor" }, cancellationToken: cts.Token));
        Assert.Equal(2, handler.Requests.Count);

        // 取消不会缓存半成品索引：下一次搜索从第 1 页重新读取完整目录。
        var result = await platform.SearchBrowseAsync(new() { Query = "armor" });
        Assert.Equal(new[] { "3", "1" }, result.Mods.Select(mod => mod.Id));
        Assert.Equal(2, result.TotalCount);
        Assert.Equal(4, handler.Requests.Count);
    }

    [Fact]
    public async Task Search_ShouldDeduplicateModsAcrossCatalogPages()
    {
        using var handler = new Handler(request => Json(QueryPage(request) == 1
            ? CatalogPage(1, 2, 2, 4, (7, "Armor One", "Builder", 10), (8, "Helmet", "Builder", 5))
            : CatalogPage(2, 2, 2, 4, (7, "Armor One", "Builder", 10), (9, "Armor Two", "Other", 20))));
        using var client = new HttpClient(handler);
        using var platform = new AyakaModsPlatformAdapter(client);
        platform.SetApiKey("test-key");
        var result = await platform.SearchBrowseAsync(new() { Query = "armor" });
        Assert.Equal(2, result.TotalCount);
        Assert.Equal(new[] { "9", "7" }, result.Mods.Select(mod => mod.Id));
    }

    [Fact]
    public async Task Search_ShouldReuseCatalogWithinLifetimeAndRebuildAfterExpiryOrKeyChange()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        using var handler = new Handler(request => Json(QueryPage(request) == 1
            ? CatalogPage(1, 2, 2, 4, (1, "Armor One", "Builder", 10), (2, "Helmet", "Builder", 5))
            : CatalogPage(2, 2, 2, 4, (3, "Armor Two", "Builder", 30), (4, "Cape", "Other", 1))));
        using var client = new HttpClient(handler);
        using var platform = new AyakaModsPlatformAdapter(client, time: time);
        platform.SetApiKey("first-key");
        await platform.SearchBrowseAsync(new() { Query = "armor" });
        Assert.Equal(2, handler.Requests.Count);

        time.Now = time.Now.AddMinutes(14);
        await platform.SearchBrowseAsync(new() { Query = "armor" });
        Assert.Equal(2, handler.Requests.Count);

        time.Now = time.Now.AddMinutes(2);
        await platform.SearchBrowseAsync(new() { Query = "armor" });
        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal("first-key", handler.Requests[2].Key);

        platform.SetApiKey("second-key");
        await platform.SearchBrowseAsync(new() { Query = "armor" });
        Assert.Equal(6, handler.Requests.Count);
        Assert.All(handler.Requests.Skip(4), request => Assert.Equal("second-key", request.Key));
    }

    [Fact]
    public async Task Search_ShouldCoalesceConcurrentCatalogScans()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        using var handler = new AsyncHandler(async (request, token) =>
        {
            Interlocked.Increment(ref requests);
            if (QueryPage(request) == 1)
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
                return Json(CatalogPage(1, 2, 2, 4, (1, "Armor One", "Builder", 10), (2, "Helmet", "Builder", 5)));
            }
            return Json(CatalogPage(2, 2, 2, 4, (3, "Armor Two", "Builder", 30), (4, "Cape", "Other", 1)));
        });
        using var client = new HttpClient(handler);
        using var platform = new AyakaModsPlatformAdapter(client);
        platform.SetApiKey("test-key");
        var first = platform.SearchBrowseAsync(new() { Query = "armor" });
        await started.Task;
        var second = platform.SearchBrowseAsync(new() { Query = "armor" });
        release.SetResult();
        var results = await Task.WhenAll(first, second);
        Assert.All(results, result => Assert.Equal(new[] { "3", "1" }, result.Mods.Select(mod => mod.Id)));
        Assert.Equal(2, requests);
    }

    private static int QueryPage(HttpRequestMessage request) => int.Parse(
        request.RequestUri!.Query.TrimStart('?').Split('&').Select(pair => pair.Split('=', 2))
            .First(pair => pair[0] == "page")[1], CultureInfo.InvariantCulture);

    private static string CatalogPage(int current, int perPage, int last, int total,
        params (int Id, string Title, string Author, int Downloads)[] mods)
    {
        var items = string.Join(",", mods.Select(mod =>
            $$"""{"mod_id":{{mod.Id}},"game_id":119,"title":{{JsonSerializer.Serialize(mod.Title)}},"username":{{JsonSerializer.Serialize(mod.Author)}},"download_count":{{mod.Downloads}}}"""));
        return $$"""{"mods":[{{items}}],"pagination":{"current_page":{{current}},"per_page":{{perPage}},"last_page":{{last}},"total":{{total}} } }""";
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var message = await response(request, cancellationToken);
            if (request.Headers.TryGetValues("XF-Api-Key", out var keys) && keys.Single() != "test-key")
                throw new InvalidOperationException("Unexpected API key.");
            return message;
        }
    }
}
