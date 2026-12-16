using System.Net;
using HD2Mimnt.Application.Services;

namespace HD2Mimnt.Tests.Services;

public sealed class BrowsePreviewImageCacheTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"HD2Mimnt-PreviewCache-{Guid.NewGuid():N}");
    private static readonly byte[] Payload = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4];

    [Fact]
    public async Task GetAsync_ShouldReuseDiskCacheAcrossInstances()
    {
        using var handler = new PreviewHandler { Payload = Payload };
        using var client = new HttpClient(handler);
        var first = new ModPreviewImageCache(client, _directory);

        var downloaded = await first.GetAsync("https://images.test/a.png");
        var repeated = await first.GetAsync("https://images.test/a.png");

        Assert.Equal(Payload, downloaded);
        Assert.Equal(Payload, repeated);
        Assert.Equal(1, handler.Requests);
        var cachedFile = Assert.Single(Directory.GetFiles(_directory, "*.img"));
        Assert.True(new FileInfo(cachedFile).Length > 0);

        // 新实例（模拟重启应用）不再走网络，直接读磁盘缓存。
        var second = new ModPreviewImageCache(client, _directory);
        var fromDisk = await second.GetAsync("https://images.test/a.png");
        Assert.Equal(Payload, fromDisk);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task GetAsync_ShouldDeduplicateConcurrentRequestsForSameUrl()
    {
        using var handler = new PreviewHandler
        {
            Payload = Payload,
            Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        using var client = new HttpClient(handler);
        var cache = new ModPreviewImageCache(client, _directory);

        var requests = Enumerable.Range(0, 6)
            .Select(_ => cache.GetAsync("https://images.test/shared.png"))
            .ToArray();
        for (var attempt = 0; attempt < 100 && handler.Requests == 0; attempt++) await Task.Delay(10);
        Assert.Equal(1, handler.Requests);
        handler.Gate.TrySetResult();
        var results = await Task.WhenAll(requests);

        Assert.All(results, result => Assert.Equal(Payload, result));
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task GetAsync_ShouldNotCacheFailedOrOversizedResponses()
    {
        using var handler = new PreviewHandler { Payload = Payload, Status = HttpStatusCode.InternalServerError };
        using var client = new HttpClient(handler);
        var cache = new ModPreviewImageCache(client, _directory);

        await Assert.ThrowsAsync<HttpRequestException>(() => cache.GetAsync("https://images.test/fail.png"));
        Assert.Equal(1, handler.Requests);
        handler.Status = HttpStatusCode.OK;
        Assert.Equal(Payload, await cache.GetAsync("https://images.test/fail.png"));
        Assert.Equal(2, handler.Requests);

        handler.Payload = new byte[ModPreviewImageCache.MaxImageBytes + 1];
        Assert.Null(await cache.GetAsync("https://images.test/large.png"));
        Assert.Equal(3, handler.Requests);
        Assert.Null(await cache.GetAsync("https://images.test/large.png"));
        Assert.Equal(4, handler.Requests);
    }

    [Fact]
    public async Task GetAsync_ShouldRefreshExpiredDiskEntry()
    {
        using var handler = new PreviewHandler { Payload = Payload };
        using var client = new HttpClient(handler);
        var first = new ModPreviewImageCache(client, _directory);
        Assert.Equal(Payload, await first.GetAsync("https://images.test/old.png"));
        var cachedFile = Assert.Single(Directory.GetFiles(_directory, "*.img"));
        File.SetLastWriteTimeUtc(cachedFile, DateTime.UtcNow - TimeSpan.FromDays(31));

        var second = new ModPreviewImageCache(client, _directory);
        Assert.Equal(Payload, await second.GetAsync("https://images.test/old.png"));
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task GetAsync_ShouldPropagateCancellationAndRetryNextTime()
    {
        using var handler = new PreviewHandler
        {
            Payload = Payload,
            Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        using var client = new HttpClient(handler);
        var cache = new ModPreviewImageCache(client, _directory);
        using var cts = new CancellationTokenSource();

        var pending = cache.GetAsync("https://images.test/cancel.png", cts.Token);
        for (var attempt = 0; attempt < 100 && handler.Requests == 0; attempt++) await Task.Delay(10);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        handler.Gate = null;
        Assert.Equal(Payload, await cache.GetAsync("https://images.test/cancel.png"));
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task GetAsync_ShouldRejectNonHttpsWithoutNetworkRequest()
    {
        using var handler = new PreviewHandler { Payload = Payload };
        using var client = new HttpClient(handler);
        var cache = new ModPreviewImageCache(client, _directory);

        Assert.Null(await cache.GetAsync("http://images.test/insecure.png"));
        Assert.Equal(0, handler.Requests);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        }
        catch
        {
            // 忽略清理失败
        }
    }

    private sealed class PreviewHandler : HttpMessageHandler
    {
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);
        public byte[] Payload { get; set; } = Array.Empty<byte>();
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public TaskCompletionSource? Gate { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            if (Gate is { } gate) await gate.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(Status) { Content = new ByteArrayContent(Payload) };
        }
    }
}
