using System.Security.Cryptography;
using System.Text;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// 浏览页预览图片的字节缓存：内存 LRU + 磁盘持久缓存 + 同 URL 单飞下载。
/// 缓存的是网站返回的原始字节，列表缩略图与全尺寸封面预览共用同一份结果；
/// 已下载过的图片在下次打开浏览页或重启应用后直接命中本地缓存，不再重复走网络。
/// </summary>
public sealed class ModPreviewImageCache
{
    public const int MaxImageBytes = 4 * 1024 * 1024;

    private static readonly TimeSpan DiskEntryLifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan DiskRenewInterval = TimeSpan.FromDays(1);
    private const int MemoryCapacity = 48;
    private const long MemoryByteBudget = 32L * 1024 * 1024;
    private const int FetchStripes = 64;
    private const long DiskByteBudget = 256L * 1024 * 1024;
    private const int DiskEntryBudget = 2000;
    private const long PruneIntervalMs = 10 * 60 * 1000;

    private readonly HttpClient? _http;
    private readonly string? _directory;
    private readonly SemaphoreSlim[] _stripes;
    private readonly object _memoryLock = new();
    private readonly Dictionary<string, LinkedListNode<MemoryEntry>> _memory = new(StringComparer.Ordinal);
    private readonly LinkedList<MemoryEntry> _memoryOrder = new();
    private long _memoryBytes;
    private long _lastPruneTicks;

    public ModPreviewImageCache(HttpClient? http, string? directory)
    {
        _http = http;
        _directory = string.IsNullOrWhiteSpace(directory) ? null : Path.GetFullPath(directory);
        _stripes = Enumerable.Range(0, FetchStripes).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    }

    /// <summary>
    /// 获取预览图片原始字节。命中内存或磁盘缓存时不发起网络请求；
    /// 同一 URL 的并发请求会等待首个下载完成并复用结果；取消会中断当前请求且不写入缓存。
    /// </summary>
    public async Task<byte[]?> GetAsync(string url, CancellationToken token = default)
    {
        if (_http == null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https")
            return null;
        token.ThrowIfCancellationRequested();
        var key = uri.AbsoluteUri;
        if (TryGetMemory(key, out var cached)) return cached;

        var gate = _stripes[(uint)StringComparer.Ordinal.GetHashCode(key) % _stripes.Length];
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (TryGetMemory(key, out cached)) return cached;

            var disk = await TryReadDiskAsync(key, token).ConfigureAwait(false);
            if (disk != null)
            {
                AddMemory(key, disk);
                return disk;
            }

            var bytes = await DownloadAsync(uri, token).ConfigureAwait(false);
            if (bytes == null) return null;

            AddMemory(key, bytes);
            await SaveDiskAsync(key, bytes).ConfigureAwait(false);
            return bytes;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<byte[]?> DownloadAsync(Uri uri, CancellationToken token)
    {
        using var response = await _http!.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaxImageBytes) return null;
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var data = new MemoryStream();
        var buffer = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (data.Length + read > MaxImageBytes) return null;
            data.Write(buffer, 0, read);
        }
        // 空响应体不是有效图片，不缓存也不当作成功结果。
        return data.Length == 0 ? null : data.ToArray();
    }

    private bool TryGetMemory(string key, out byte[] bytes)
    {
        lock (_memoryLock)
        {
            if (_memory.TryGetValue(key, out var node))
            {
                _memoryOrder.Remove(node);
                _memoryOrder.AddFirst(node);
                bytes = node.Value.Bytes;
                return true;
            }
        }
        bytes = Array.Empty<byte>();
        return false;
    }

    private void AddMemory(string key, byte[] bytes)
    {
        lock (_memoryLock)
        {
            if (_memory.TryGetValue(key, out var existing))
            {
                _memoryOrder.Remove(existing);
                _memory.Remove(key);
                _memoryBytes -= existing.Value.Bytes.Length;
            }
            var node = new LinkedListNode<MemoryEntry>(new MemoryEntry(key, bytes));
            _memoryOrder.AddFirst(node);
            _memory[key] = node;
            _memoryBytes += bytes.Length;
            while (_memory.Count > MemoryCapacity || (_memoryBytes > MemoryByteBudget && _memory.Count > 1))
            {
                var last = _memoryOrder.Last;
                if (last == null) break;
                _memoryOrder.RemoveLast();
                _memory.Remove(last.Value.Key);
                _memoryBytes -= last.Value.Bytes.Length;
            }
        }
    }

    private async Task<byte[]?> TryReadDiskAsync(string key, CancellationToken token)
    {
        if (_directory == null) return null;
        var path = GetDiskPath(key);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            if (info.Length <= 0 || info.Length > MaxImageBytes)
            {
                TryDelete(path);
                return null;
            }
            var age = DateTime.UtcNow - info.LastWriteTimeUtc;
            if (age > DiskEntryLifetime)
            {
                TryDelete(path);
                return null;
            }
            var bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
            if (bytes.Length == 0 || bytes.Length > MaxImageBytes)
            {
                TryDelete(path);
                return null;
            }
            if (age > DiskRenewInterval)
            {
                try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
                catch (Exception ex) when (IsIoFailure(ex)) { }
            }
            return bytes;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsIoFailure(ex))
        {
            return null;
        }
    }

    private async Task SaveDiskAsync(string key, byte[] bytes)
    {
        if (_directory == null) return;
        var path = GetDiskPath(key);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(_directory);
            await File.WriteAllBytesAsync(temp, bytes).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
            ScheduleDiskPrune();
        }
        catch (Exception ex) when (IsIoFailure(ex))
        {
            TryDelete(temp);
        }
    }

    private void ScheduleDiskPrune()
    {
        if (_directory == null) return;
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastPruneTicks);
        if (now - last < PruneIntervalMs) return;
        if (Interlocked.CompareExchange(ref _lastPruneTicks, now, last) != last) return;
        _ = Task.Run(() =>
        {
            try { PruneDisk(); }
            catch (Exception ex) when (IsIoFailure(ex)) { }
        });
    }

    private void PruneDisk()
    {
        if (_directory == null || !Directory.Exists(_directory)) return;
        var now = DateTime.UtcNow;
        var entries = new List<(string Path, long Length, DateTime Stamp)>();
        foreach (var path in Directory.EnumerateFiles(_directory, "*.img"))
        {
            try
            {
                var info = new FileInfo(path);
                if (now - info.LastWriteTimeUtc > DiskEntryLifetime)
                {
                    TryDelete(path);
                    continue;
                }
                entries.Add((path, info.Length, info.LastWriteTimeUtc));
            }
            catch (Exception ex) when (IsIoFailure(ex)) { }
        }
        var total = entries.Sum(entry => entry.Length);
        if (entries.Count <= DiskEntryBudget && total <= DiskByteBudget) return;
        var remaining = entries.Count;
        foreach (var entry in entries.OrderBy(entry => entry.Stamp))
        {
            if (remaining <= DiskEntryBudget / 2 && total <= DiskByteBudget / 2) break;
            TryDelete(entry.Path);
            total -= entry.Length;
            remaining--;
        }
    }

    private string GetDiskPath(string key)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(_directory!, hash + ".img");
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (IsIoFailure(ex)) { }
    }

    private static bool IsIoFailure(Exception ex)
        => ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private sealed record MemoryEntry(string Key, byte[] Bytes);
}
