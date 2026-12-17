using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.ModelPreview;

namespace HD2Mimnt.Infrastructure.ModelPreview;

/// <summary>
/// Downloads the filediver customization armor set index on explicit refresh and caches
/// it on disk. The index is never embedded in the application: once saved it is reused
/// indefinitely, and a failed refresh keeps the previous snapshot.
/// </summary>
public sealed class ArmorSetIndexProvider(HttpClient client, string cacheRoot) : IArmorSetIndexProvider
{
    public const string Source = "https://github.com/xypwn/filediver/blob/master/datalibrary/generated_customization_armor_sets.dl_bin";
    public const string RawUrl = "https://raw.githubusercontent.com/xypwn/filediver/master/datalibrary/generated_customization_armor_sets.dl_bin";
    private const int MaxDocumentBytes = 8 * 1024 * 1024;
    private readonly string _cachePath = Path.Combine(cacheRoot, "compatibility", "armor-sets.dl_bin");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ArmorSetIndexSnapshot? _snapshot;
    private bool _loaded;

    public async Task<ArmorSetIndexSnapshot> GetAsync(bool refresh = false, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadCachedIfNeededAsync(cancellationToken).ConfigureAwait(false);
            // 索引变化不频繁，已保存的缓存长期复用；只有显式 refresh 才联网。
            if (!refresh && _snapshot is not null)
                return _snapshot;

            string? temporary = null;
            try
            {
                var data = await DownloadAsync(cancellationToken).ConfigureAwait(false);
                if (!ArmorSetIndexParser.TryParse(data, out var index, out var error))
                    throw new InvalidDataException(error ?? "在线护甲套装索引格式无效。");
                var snapshot = new ArmorSetIndexSnapshot
                {
                    Index = index!,
                    CachePath = _cachePath,
                    UpdatedAtUtc = DateTime.UtcNow,
                    Source = Source
                };
                Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
                temporary = _cachePath + $".{Guid.NewGuid():N}.tmp";
                await File.WriteAllBytesAsync(temporary, data, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporary, _cachePath, true);
                _snapshot = snapshot;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException
                || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                _snapshot = new ArmorSetIndexSnapshot
                {
                    Index = _snapshot?.Index ?? ArmorSetIndex.Empty,
                    CachePath = _cachePath,
                    UpdatedAtUtc = _snapshot?.UpdatedAtUtc,
                    Source = Source,
                    UpdateError = ex.Message
                };
            }
            finally { if (temporary is not null && File.Exists(temporary)) File.Delete(temporary); }
            return _snapshot!;
        }
        finally { _gate.Release(); }
    }

    public async Task<ArmorSetIndexSnapshot?> GetCachedAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadCachedIfNeededAsync(cancellationToken).ConfigureAwait(false);
            return _snapshot;
        }
        finally { _gate.Release(); }
    }

    private async Task LoadCachedIfNeededAsync(CancellationToken cancellationToken)
    {
        if (_loaded) return;
        if (File.Exists(_cachePath))
        {
            try
            {
                var info = new FileInfo(_cachePath);
                if (info.Length > 0 && info.Length <= MaxDocumentBytes)
                {
                    var cached = await File.ReadAllBytesAsync(_cachePath, cancellationToken).ConfigureAwait(false);
                    if (ArmorSetIndexParser.TryParse(cached, out var index, out _))
                        _snapshot = new ArmorSetIndexSnapshot
                        {
                            Index = index!,
                            CachePath = _cachePath,
                            UpdatedAtUtc = info.LastWriteTimeUtc,
                            Source = Source
                        };
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }
        _loaded = true;
    }

    private async Task<byte[]> DownloadAsync(CancellationToken token)
    {
        using var response = await client.GetAsync(RawUrl, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxDocumentBytes)
            throw new InvalidDataException("在线护甲套装索引过大。");
        await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int count;
        while ((count = await source.ReadAsync(chunk, token).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + count > MaxDocumentBytes)
                throw new InvalidDataException("在线护甲套装索引过大。");
            buffer.Write(chunk, 0, count);
        }
        if (buffer.Length == 0)
            throw new InvalidDataException("在线护甲套装索引为空。");
        return buffer.ToArray();
    }
}
