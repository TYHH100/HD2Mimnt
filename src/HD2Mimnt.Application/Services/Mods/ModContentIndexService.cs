using System.Collections.Concurrent;
using HD2Mimnt.Core.Analysis;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace HD2Mimnt.Application.Services;

/// <summary>一次补丁索引读取及其来源：FromDatabase=true 表示未解析磁盘 TOC。</summary>
public readonly record struct PatchIndexRead(IReadOnlyList<PatchResourceEntry> Entries, bool FromDatabase);

/// <summary>
/// 全库统一的补丁/文件内容索引服务：按目录内容戳与单补丁文件戳增量维护 SQLite 索引。
/// 冲突检测、资源引用分析与内容搜索共享同一份持久化 TOC 数据，跨进程启动不再重读补丁 TOC；
/// 目录戳校验每个进程只执行一次（或模组变更后重检），未变化的补丁零读盘。
/// </summary>
public sealed class ModContentIndexService
{
    private const int MaxWarningLength = 1000;

    private readonly IModRepository _modRepository;
    private readonly IModContentIndexRepository _indexRepository;
    private readonly ILogger<ModContentIndexService>? _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly HashSet<Guid> _dirtyModIds = new();
    private readonly ConcurrentDictionary<(Guid ModId, string RelativePath), ModContentPatchFileState> _patchStates = new();
    private bool _needsFullCheck = true;
    private bool _hasCompletedOnce;
    private volatile bool _patchStatesLoaded;

    public ModContentIndexService(
        IModRepository modRepository,
        IModContentIndexRepository indexRepository,
        ILogger<ModContentIndexService>? logger = null)
    {
        _modRepository = modRepository;
        _indexRepository = indexRepository;
        _logger = logger;
    }

    /// <summary>标记模组集合或全部模组需要重检内容戳；实际扫描留到下次 EnsureIndexedAsync。</summary>
    public void Invalidate(Guid? modId = null)
    {
        lock (_stateLock)
        {
            if (modId is { } id)
            {
                if (_hasCompletedOnce) _dirtyModIds.Add(id);
            }
            else
            {
                _needsFullCheck = true;
                _dirtyModIds.Clear();
                _patchStates.Clear();
                _patchStatesLoaded = false;
            }
        }
    }

    /// <summary>
    /// 按目录内容戳增量刷新统一索引。数据库命中且目录戳未变的模组完全跳过；
    /// 目录戳变化时只重读新增或修改过的补丁主文件，其余补丁复用已存 TOC 条目。
    /// 取消或失败时恢复待检标志，下次调用会重试未完成部分。
    /// </summary>
    public async Task<int> EnsureIndexedAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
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
                var rebuilt = await Task.Run(
                    () => RefreshCoreAsync(fullCheck, dirty, cancellationToken), cancellationToken);
                lock (_stateLock) _hasCompletedOnce = true;
                if (rebuilt > 0) _logger?.LogInformation("统一内容索引刷新完成：更新 {RebuiltCount} 个模组", rebuilt);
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
            _gate.Release();
        }
    }

    private async Task<int> RefreshCoreAsync(bool fullCheck, HashSet<Guid> dirty, CancellationToken cancellationToken)
    {
        // GetAllStatesAsync 同时清理已删除模组的孤儿行，保证后续缓存不残留旧路径。
        var states = await _indexRepository.GetAllStatesAsync(cancellationToken).ConfigureAwait(false);
        var patchFileStates = await _indexRepository.GetPatchFileStatesAsync(cancellationToken).ConfigureAwait(false);
        _patchStates.Clear();
        foreach (var pair in patchFileStates) _patchStates[pair.Key] = pair.Value;
        _patchStatesLoaded = true;
        var mods = await _modRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var rebuilt = 0;
        foreach (var mod in mods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!fullCheck && !dirty.Contains(mod.Id)) continue;
            var stamp = ModContentScanner.ComputeStamp(mod.Path, cancellationToken);
            if (states.TryGetValue(mod.Id, out var existing) && existing.Stamp == stamp) continue;
            await RefreshModAsync(mod, stamp, cancellationToken).ConfigureAwait(false);
            rebuilt++;
        }
        return rebuilt;
    }

    private async Task RefreshModAsync(Mod mod, string stamp, CancellationToken cancellationToken)
    {
        var validPatches = new HashSet<string>(StringComparer.Ordinal);
        var fileEntries = new List<ModContentEntry>();
        var warnings = new List<string>();
        if (stamp.Length > 0)
        {
            foreach (var path in ModContentScanner.EnumerateContentFiles(mod.Path, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                var relative = Path.GetRelativePath(mod.Path, path).Replace('\\', '/').ToLowerInvariant();
                if (!ModContentScanner.IsPatchMainFile(name))
                {
                    fileEntries.Add(new ModContentEntry { Kind = ModContentKind.File, RelativePath = relative });
                    continue;
                }
                validPatches.Add(relative);
                var state = GetFileState(mod.Id, relative, path);
                if (state == null) continue;
                var key = (mod.Id, relative);
                if (_patchStates.TryGetValue(key, out var cached) && cached == state) continue;
                try
                {
                    var resources = PatchResourceIndexReader.Read(path, cancellationToken);
                    if (GetFileState(mod.Id, relative, path) != state)
                        throw new IOException("补丁在检查时发生变更，请重新检查");
                    await _indexRepository.UpsertPatchAsync(mod.Id, relative, state, resources, cancellationToken)
                        .ConfigureAwait(false);
                    _patchStates[key] = state;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    warnings.Add($"{relative}: {ex.Message}");
                }
            }
        }

        foreach (var key in _patchStates.Keys
                     .Where(key => key.ModId == mod.Id && !validPatches.Contains(key.RelativePath)).ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _indexRepository.DeletePatchAsync(mod.Id, key.RelativePath, cancellationToken).ConfigureAwait(false);
            _patchStates.TryRemove(key, out _);
        }

        var warning = string.Join("; ", warnings);
        if (warning.Length > MaxWarningLength) warning = warning[..MaxWarningLength];
        await _indexRepository.ReplaceFilesAndStateAsync(mod.Id, fileEntries, new ModContentIndexState
        {
            ModId = mod.Id,
            Stamp = stamp,
            IndexedAtUtc = DateTime.UtcNow,
            Warning = warning.Length == 0 ? null : warning
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 读取单个补丁主文件的完整 TOC 条目：文件戳与数据库一致时直接复用，不再解析磁盘；
    /// 未命中时读取补丁并写回统一索引，供后续启动和其它分析复用。
    /// </summary>
    public async Task<PatchIndexRead> ReadPatchResourcesAsync(
        Guid modId, string relativePath, string fullPath, CancellationToken cancellationToken = default)
    {
        if (!_patchStatesLoaded) await EnsurePatchStatesLoadedAsync(cancellationToken).ConfigureAwait(false);
        relativePath = relativePath.Replace('\\', '/').ToLowerInvariant();
        var state = GetFileState(modId, relativePath, fullPath)
            ?? throw new FileNotFoundException("补丁文件不存在", fullPath);
        var key = (modId, relativePath);
        if (_patchStates.TryGetValue(key, out var cached) && cached == state)
        {
            var stored = await _indexRepository.GetPatchResourcesAsync(modId, relativePath, cancellationToken)
                .ConfigureAwait(false);
            if (stored != null) return new(stored, true);
        }
        var resources = PatchResourceIndexReader.Read(fullPath, cancellationToken);
        if (GetFileState(modId, relativePath, fullPath) != state)
            throw new IOException("补丁在检查时发生变更，请重新检查");
        await _indexRepository.UpsertPatchAsync(modId, relativePath, state, resources, cancellationToken)
            .ConfigureAwait(false);
        _patchStates[key] = state;
        return new(resources, false);
    }

    private async Task EnsurePatchStatesLoadedAsync(CancellationToken cancellationToken)
    {
        if (_patchStatesLoaded) return;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_patchStatesLoaded) return;
            var states = await _indexRepository.GetPatchFileStatesAsync(cancellationToken).ConfigureAwait(false);
            _patchStates.Clear();
            foreach (var pair in states) _patchStates[pair.Key] = pair.Value;
            _patchStatesLoaded = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static ModContentPatchFileState? GetFileState(Guid modId, string relativePath, string fullPath)
    {
        var info = new FileInfo(fullPath);
        if (!info.Exists) return null;
        return new ModContentPatchFileState(modId, relativePath, info.Length,
            info.LastWriteTimeUtc, info.CreationTimeUtc);
    }
}
