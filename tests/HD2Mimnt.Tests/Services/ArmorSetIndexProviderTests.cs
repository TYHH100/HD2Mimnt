using System.Net;
using HD2Mimnt.Infrastructure.ModelPreview;

namespace HD2Mimnt.Tests.Services;

public sealed class ArmorSetIndexProviderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "HD2MimntArmorIndexTests", Guid.NewGuid().ToString("N"));
    private const ulong ArmorArchive = 0x1d6dc4216e7ce52d;

    private sealed class Handler : HttpMessageHandler
    {
        public int Calls;
        public bool Fail;
        public bool Malformed;
        public bool Cancel;
        public byte[] Payload = HD2Mimnt.Tests.ModelPreview.ArmorIndexFixture.Build((ArmorArchive, 0, [0x1111UL]));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (Cancel) throw new OperationCanceledException(token);
            var content = new ByteArrayContent(Malformed ? [1, 2, 3, 4] : Payload);
            return Task.FromResult(new HttpResponseMessage(Fail ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
            {
                Content = content
            });
        }
    }

    [Fact]
    public async Task GetAsync_DownloadsOnceAndReloadsFromDiskOffline()
    {
        var handler = new Handler();
        using var client = new HttpClient(handler);
        var provider = new ArmorSetIndexProvider(client, _root);

        var first = await provider.GetAsync();

        Assert.Equal(1, handler.Calls);
        Assert.Null(first.UpdateError);
        Assert.NotNull(first.UpdatedAtUtc);
        Assert.Equal([ArmorArchive], first.Index.Sets.Select(set => set.ArchiveHash));
        Assert.True(first.Index.TryGetArchives(0x1111UL, out var archives));
        Assert.Equal([ArmorArchive], archives);
        Assert.Same(first, await provider.GetAsync());
        Assert.Equal(1, handler.Calls);

        handler.Fail = true;
        var reloaded = await new ArmorSetIndexProvider(client, _root).GetAsync();
        Assert.Equal(0, handler.Calls - 1);
        Assert.Null(reloaded.UpdateError);
        Assert.Equal([ArmorArchive], reloaded.Index.Sets.Select(set => set.ArchiveHash));

        var fallback = await provider.GetAsync(true);
        Assert.NotNull(fallback.UpdateError);
        Assert.Equal([ArmorArchive], fallback.Index.Sets.Select(set => set.ArchiveHash));
        Assert.Equal(first.UpdatedAtUtc, fallback.UpdatedAtUtc);
        await provider.GetAsync();
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task GetAsync_ReusesOldCacheWithoutExpiry()
    {
        var handler = new Handler();
        using var client = new HttpClient(handler);
        await new ArmorSetIndexProvider(client, _root).GetAsync();
        var cachePath = Path.Combine(_root, "compatibility", "armor-sets.dl_bin");
        File.SetLastWriteTimeUtc(cachePath, DateTime.UtcNow.AddDays(-365));

        var reloaded = await new ArmorSetIndexProvider(client, _root).GetAsync();

        Assert.Null(reloaded.UpdateError);
        Assert.Equal([ArmorArchive], reloaded.Index.Sets.Select(set => set.ArchiveHash));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task GetCachedAsync_ReadsPersistedSnapshotWithoutDownloading()
    {
        var handler = new Handler();
        using var client = new HttpClient(handler);
        var provider = new ArmorSetIndexProvider(client, _root);

        Assert.Null(await provider.GetCachedAsync());
        Assert.Equal(0, handler.Calls);
        await provider.GetAsync();
        Assert.Equal(1, handler.Calls);

        var cached = await new ArmorSetIndexProvider(client, _root).GetCachedAsync();
        Assert.NotNull(cached);
        Assert.Equal([ArmorArchive], cached!.Index.Sets.Select(set => set.ArchiveHash));
        Assert.EndsWith("armor-sets.dl_bin", cached.CachePath);
        Assert.Null(cached.UpdateError);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task GetAsync_MalformedRefresh_PreservesPersistedSnapshot()
    {
        var handler = new Handler();
        using var client = new HttpClient(handler);
        var provider = new ArmorSetIndexProvider(client, _root);
        var first = await provider.GetAsync();
        handler.Malformed = true;

        var failed = await provider.GetAsync(true);

        Assert.NotNull(failed.UpdateError);
        Assert.Equal(first.UpdatedAtUtc, failed.UpdatedAtUtc);
        Assert.Equal([ArmorArchive], failed.Index.Sets.Select(set => set.ArchiveHash));
        var reloaded = await new ArmorSetIndexProvider(client, _root).GetAsync();
        Assert.Equal([ArmorArchive], reloaded.Index.Sets.Select(set => set.ArchiveHash));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task GetAsync_FirstOfflineAndPreCanceled_ReturnsErrorOrPropagatesCancellation()
    {
        var handler = new Handler { Fail = true };
        using var client = new HttpClient(handler);
        var provider = new ArmorSetIndexProvider(client, _root);

        var empty = await provider.GetAsync();

        Assert.NotNull(empty.UpdateError);
        Assert.Empty(empty.Index.Sets);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetAsync(true, canceled.Token));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task GetAsync_Timeout_ReturnsErrorWithoutThrowing()
    {
        var handler = new Handler { Cancel = true };
        using var client = new HttpClient(handler);
        var result = await new ArmorSetIndexProvider(client, _root).GetAsync();
        Assert.NotNull(result.UpdateError);
        Assert.Empty(result.Index.Sets);
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
