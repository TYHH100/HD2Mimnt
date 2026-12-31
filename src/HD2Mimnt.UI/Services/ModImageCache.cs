using System.Collections.Concurrent;
using System.Security.Cryptography;
using Avalonia.Media.Imaging;

namespace HD2Mimnt.UI.Services;

/// <summary>
/// 进程级缩略图解码缓存，分成两组互不混用的弱引用缓存：
/// <list type="bullet">
/// <item>共享缓存（<see cref="DecodeAsync"/>）：库页与配置页列表卡片共用，任何调用方都不得
/// <see cref="IDisposable.Dispose"/> 其中的位图，原生资源只随 GC 回收。</item>
/// <item>自持缓存（<see cref="DecodeSharedAsync"/>）：选项弹窗按「路径/内容哈希 + 解码宽度」复用，
/// 位图归弹窗所有，关闭时由弹窗移除并释放。</item>
/// </list>
/// 两组缓存必须隔离：若弹窗复用了卡片正在显示的同一 Bitmap 实例，弹窗关闭释放位图后，
/// 虚拟化列表下一次布局会在 Image.MeasureOverride 抛 ObjectDisposedException，并连带打断
/// VirtualizingStackPanel 的测量状态。
/// </summary>
internal static class ModImageCache
{
    private static readonly ConcurrentDictionary<string, WeakReference<Bitmap>> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>弹窗自持位图的路径缓存：位图归弹窗所有、关闭时释放。</summary>
    private static readonly ConcurrentDictionary<string, WeakReference<Bitmap>> OwnedCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>同一路径的内容哈希缓存（键含长度和修改时间），避免每次打开来源相同的图片都重读整份文件。</summary>
    private static readonly ConcurrentDictionary<string, string> ContentHashCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 弹窗自持位图按「内容哈希 + 解码宽度」复用：内容相同的副本（例如 HD2IAS 组件目录里
    /// 复制的同一张预览图）只解码一次并共享同一 Bitmap，不按路径反复解码同一张图。
    /// </summary>
    private static readonly ConcurrentDictionary<string, WeakReference<Bitmap>> OwnedContentCache =
        new(StringComparer.Ordinal);

    private static string CreateKey(string path, int decodeWidth)
    {
        long stamp;
        try { stamp = File.GetLastWriteTimeUtc(path).Ticks; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { stamp = 0; }
        return $"{decodeWidth}|{stamp}|{path}";
    }

    private static string CreateContentKey(string hash, int decodeWidth) => $"{decodeWidth}|{hash}";

    private static bool TryGetTarget(
        ConcurrentDictionary<string, WeakReference<Bitmap>> cache, string key, out Bitmap? bitmap)
    {
        if (cache.TryGetValue(key, out var reference)
            && reference.TryGetTarget(out var target) && target != null)
        {
            bitmap = target;
            return true;
        }
        bitmap = null;
        return false;
    }

    public static Bitmap? TryGet(string path, int decodeWidth = 256)
        => TryGetTarget(Cache, CreateKey(path, decodeWidth), out var bitmap) ? bitmap : null;

    /// <summary>只做解码、不写任何缓存；取消检查与缓存发布由调用方按所属缓存决定。</summary>
    private static Task<Bitmap?> DecodeFileAsync(string path, int decodeWidth, CancellationToken token)
        => Task.Run(() =>
        {
            try
            {
                using var stream = File.OpenRead(path);
                return decodeWidth > 0 ? Bitmap.DecodeToWidth(stream, decodeWidth) : new Bitmap(stream);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // 文件暂不可读或正在生成时允许后续重试，不能永久缓存失败。
                return (Bitmap?)null;
            }
        }, token);

    /// <summary>在后台线程解码并缓存到共享缓存；同一路径已有存活位图时直接复用。位图不归任何页面所有，不得 Dispose。</summary>
    public static async Task<Bitmap?> DecodeAsync(string path, int decodeWidth = 256, CancellationToken token = default)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (TryGet(path, decodeWidth) is { } cached) return cached;
        var bitmap = await DecodeFileAsync(path, decodeWidth, token);
        if (token.IsCancellationRequested)
        {
            // 取消后不再发布到缓存，也要释放已经解码出来的原生位图。
            bitmap?.Dispose();
            token.ThrowIfCancellationRequested();
        }
        if (bitmap != null) Cache[CreateKey(path, decodeWidth)] = new WeakReference<Bitmap>(bitmap);
        return bitmap;
    }

    /// <summary>
    /// 按路径或内容哈希复用解码结果给选项弹窗：只读写弹窗自持缓存，不与列表卡片的共享缓存混用。
    /// 先查路径缓存，再查相同内容（不同路径）的缓存，最后才真正解码；返回的位图由弹窗统一释放。
    /// </summary>
    public static async Task<Bitmap?> DecodeSharedAsync(string path, int decodeWidth = 256, CancellationToken token = default)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (TryGetTarget(OwnedCache, CreateKey(path, decodeWidth), out var cached) && cached != null) return cached;

        var hash = await GetContentHashAsync(path, token);
        if (hash != null
            && TryGetTarget(OwnedContentCache, CreateContentKey(hash, decodeWidth), out var shared)
            && shared != null)
        {
            // 命中的可能是另一条路径的相同内容：补上路径缓存，之后不再计算哈希。
            OwnedCache[CreateKey(path, decodeWidth)] = new WeakReference<Bitmap>(shared);
            return shared;
        }

        var bitmap = await DecodeFileAsync(path, decodeWidth, token);
        if (token.IsCancellationRequested)
        {
            bitmap?.Dispose();
            token.ThrowIfCancellationRequested();
        }
        if (bitmap != null)
        {
            OwnedCache[CreateKey(path, decodeWidth)] = new WeakReference<Bitmap>(bitmap);
            if (hash != null)
                OwnedContentCache[CreateContentKey(hash, decodeWidth)] = new WeakReference<Bitmap>(bitmap);
        }
        return bitmap;
    }

    /// <summary>
    /// 释放共享位图前先移出弹窗自持缓存，避免后续相同路径/内容命中已 Dispose 的旧对象。
    /// 只会清理自持缓存，共享缩略图缓存的生命周期不归弹窗管理。
    /// </summary>
    public static void Forget(Bitmap image)
    {
        foreach (var pair in OwnedCache)
            if (pair.Value.TryGetTarget(out var cached) && ReferenceEquals(cached, image))
                OwnedCache.TryRemove(pair.Key, out _);
        foreach (var pair in OwnedContentCache)
            if (pair.Value.TryGetTarget(out var cached) && ReferenceEquals(cached, image))
                OwnedContentCache.TryRemove(pair.Key, out _);
    }

    /// <summary>
    /// 读取文件内容哈希（同一路径的哈希会缓存到长度/修改时间变化为止）。
    /// 文件不可读时返回 null，让调用方回退到按路径处理。
    /// </summary>
    internal static async Task<string?> GetContentHashAsync(string path, CancellationToken token = default)
    {
        long length;
        long stamp;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            length = info.Length;
            stamp = info.LastWriteTimeUtc.Ticks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        var key = $"{length}|{stamp}|{path}";
        if (ContentHashCache.TryGetValue(key, out var cached)) return cached;

        string hash;
        try
        {
            hash = await Task.Run(() =>
            {
                using var stream = File.OpenRead(path);
                return Convert.ToHexString(SHA256.HashData(stream));
            }, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        ContentHashCache[key] = hash;
        return hash;
    }
}
