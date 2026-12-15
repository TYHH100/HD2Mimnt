using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.IO;
using HD2Mimnt.Core.Storage;
using Microsoft.Extensions.Logging;

namespace HD2Mimnt.Application.Services;

/// <summary>模组库中未被任何模组记录或本地版本索引引用的残留目录。</summary>
public sealed record OrphanModDirectory(string Path, string Name, DateTime LastWriteTimeUtc);

public sealed record OrphanModCleanupResult(int RemovedCount, int SkippedCount, int FailedCount,
    IReadOnlyList<string> Errors);

public partial class ModService
{
    /// <summary>
    /// 查找模组库直属的 GUID 命名目录中未被当前模组或本地版本引用的残留目录。
    /// 只读扫描，不删除任何文件；版本索引损坏时取消扫描，避免把无法确认归属的目录当成残留。
    /// </summary>
    public async Task<IReadOnlyList<OrphanModDirectory>> GetOrphanModDirectoriesAsync(
        CancellationToken cancellationToken = default)
    {
        await _mutationGate.WaitAsync(cancellationToken);
        try
        {
            var referenced = await CollectReferencedModPathsAsync(cancellationToken);
            return await Task.Run(() => ScanOrphanDirectories(referenced), cancellationToken);
        }
        finally { _mutationGate.Release(); }
    }

    /// <summary>
    /// 删除用户确认的残留目录。每个目录在删除前都会重新校验：必须是模组库直属的 GUID 目录、
    /// 不是符号链接/联接点，且未被当前模组或本地版本引用；无法确认的一律跳过。
    /// </summary>
    public async Task<OrphanModCleanupResult> CleanupOrphanModDirectoriesAsync(
        IReadOnlyCollection<string> directories, CancellationToken cancellationToken = default)
    {
        await _mutationGate.WaitAsync(cancellationToken);
        var removed = 0;
        var skipped = 0;
        var errors = new List<string>();
        try
        {
            var referenced = await CollectReferencedModPathsAsync(cancellationToken);
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_storageDirectory));
            foreach (var path in directories.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string fullPath;
                try { fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    skipped++;
                    continue;
                }

                var name = Path.GetFileName(fullPath);
                if (!Guid.TryParse(name, out _) || !PathGuard.IsInsideRoot(_storageDirectory, fullPath)
                    || !string.Equals(Path.GetDirectoryName(fullPath), root, StringComparison.OrdinalIgnoreCase))
                {
                    skipped++;
                    continue;
                }
                if (!Directory.Exists(fullPath))
                {
                    skipped++;
                    continue;
                }
                var info = new DirectoryInfo(fullPath);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || referenced.Contains(fullPath))
                {
                    skipped++;
                    continue;
                }

                try
                {
                    await Task.Run(() => Directory.Delete(fullPath, true));
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors.Add($"{name}: {ex.Message}");
                    _logger?.LogWarning(ex, "删除残留模组目录失败: {Path}", fullPath);
                }
            }
        }
        finally { _mutationGate.Release(); }
        return new OrphanModCleanupResult(removed, skipped, errors.Count, errors);
    }

    private async Task<HashSet<string>> CollectReferencedModPathsAsync(CancellationToken cancellationToken)
    {
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var store = new ModVersionStore(_storageDirectory);
        foreach (var mod in await _modRepository.GetAllAsync(cancellationToken))
        {
            AddReferencedPath(referenced, mod.Path);
            AddReferencedPath(referenced, mod.ThumbnailPath);
            IReadOnlyList<LocalModVersion> versions;
            try { versions = await store.ReadAsync(mod.Id, cancellationToken); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
                                           or System.Text.Json.JsonException)
            {
                throw new InvalidOperationException(
                    $"读取模组“{mod.Name}”的本地版本索引失败，已取消扫描以避免误删目录。", ex);
            }
            foreach (var version in versions)
            {
                AddReferencedPath(referenced, version.Content.Path);
                AddReferencedPath(referenced, version.Content.ThumbnailPath);
            }
        }
        return referenced;
    }

    private static void AddReferencedPath(HashSet<string> paths, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { paths.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
    }

    private IReadOnlyList<OrphanModDirectory> ScanOrphanDirectories(HashSet<string> referenced)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_storageDirectory));
        if (!Directory.Exists(root)) return Array.Empty<OrphanModDirectory>();
        var result = new List<OrphanModDirectory>();
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(directory);
            if (!Guid.TryParse(name, out _)) continue;
            try
            {
                var info = new DirectoryInfo(directory);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
                if (referenced.Contains(fullPath)) continue;
                result.Add(new OrphanModDirectory(fullPath, name, info.LastWriteTimeUtc));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(ex, "检查残留模组目录失败: {Path}", directory);
            }
        }
        return result
            .OrderByDescending(item => item.LastWriteTimeUtc)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
