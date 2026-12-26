using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Core.IO;
using HD2Mimnt.Core.Storage;
using Microsoft.Extensions.Logging;

namespace HD2Mimnt.Application.Services;

/// <summary>所选版本相对当前版本的文件变化类型。</summary>
public enum LocalVersionChangeKind { Added, Modified, Removed }

/// <summary>单文件变化；大小分别是当前版本与所选版本中的字节数，不存在的一侧为 0。</summary>
public sealed record LocalVersionFileChange(string Path, LocalVersionChangeKind Kind, long CurrentSize, long VersionSize);

/// <summary>以当前版本为基准，切换到所选版本后的文件变化。</summary>
public sealed record LocalVersionDiff(IReadOnlyList<LocalVersionFileChange> Changes)
{
    public int AddedCount => Changes.Count(change => change.Kind == LocalVersionChangeKind.Added);
    public int ModifiedCount => Changes.Count(change => change.Kind == LocalVersionChangeKind.Modified);
    public int RemovedCount => Changes.Count(change => change.Kind == LocalVersionChangeKind.Removed);
}

/// <summary>
/// 单个文件在两个版本中的内容。文本按 UTF-8 严格解码；任一侧不是文本时只提供字节差异摘要，
/// 超过大小上限的文件不读取内容（<see cref="TooLarge"/>）。
/// </summary>
public sealed record LocalVersionFileContent(
    string Path, bool IsText, bool TooLarge, string? CurrentText, string? SelectedText,
    long CurrentSize, long SelectedSize, long FirstDifferenceOffset, long DifferingByteCount);

public partial class ModService
{
    public async Task<IReadOnlyList<LocalModVersion>> GetLocalVersionsAsync(Guid id, CancellationToken token = default)
    {
        await _mutationGate.WaitAsync(token);
        try { return await new ModVersionStore(_storageDirectory).ReadAsync(id, token); }
        finally { _mutationGate.Release(); }
    }

    /// <summary>只读对比，不改动任何版本；以当前版本为基准列出切换到所选版本后的新增、修改与删除。</summary>
    public async Task<LocalVersionDiff> CompareLocalVersionAsync(Guid id, Guid versionId, CancellationToken token = default)
    {
        var mod = await _modRepository.GetByIdAsync(id, token) ?? throw new KeyNotFoundException("模组已删除。");
        var versions = await new ModVersionStore(_storageDirectory).ReadAsync(id, token);
        var selected = versions.SingleOrDefault(v => v.Id == versionId) ?? throw new KeyNotFoundException("本地版本已不存在。");
        if (!Directory.Exists(mod.Path)) throw new DirectoryNotFoundException("当前版本文件已缺失。");
        if (!Directory.Exists(selected.Content.Path)) throw new DirectoryNotFoundException("所选版本文件已缺失。");
        return await Task.Run(() => DiffVersionDirectories(mod.Path, selected.Content.Path, token), token);
    }

    /// <summary>读取单个文件在两个版本中的内容，供对比窗口展示；只读，不加载其它文件。</summary>
    public async Task<LocalVersionFileContent> ReadLocalVersionFileAsync(Guid id, Guid versionId, string relativePath,
        CancellationToken token = default)
    {
        const long maxContentBytes = 4 * 1024 * 1024;
        var mod = await _modRepository.GetByIdAsync(id, token) ?? throw new KeyNotFoundException("模组已删除。");
        var versions = await new ModVersionStore(_storageDirectory).ReadAsync(id, token);
        var selected = versions.SingleOrDefault(v => v.Id == versionId) ?? throw new KeyNotFoundException("本地版本已不存在。");
        if (!Directory.Exists(mod.Path)) throw new DirectoryNotFoundException("当前版本文件已缺失。");
        if (!Directory.Exists(selected.Content.Path)) throw new DirectoryNotFoundException("所选版本文件已缺失。");

        var relative = relativePath.Replace('/', Path.DirectorySeparatorChar);
        var currentPath = HD2Mimnt.Core.IO.PathGuard.ResolveInsideRoot(mod.Path,
            Path.Combine(mod.Path, relative), "对比文件不在当前版本目录中。");
        var selectedPath = HD2Mimnt.Core.IO.PathGuard.ResolveInsideRoot(selected.Content.Path,
            Path.Combine(selected.Content.Path, relative), "对比文件不在所选版本目录中。");
        var (currentBytes, currentTooLarge) = await ReadCappedAsync(currentPath, maxContentBytes, token);
        var (selectedBytes, selectedTooLarge) = await ReadCappedAsync(selectedPath, maxContentBytes, token);
        var (offset, differing) = CompareBytes(currentBytes, selectedBytes);
        var result = new LocalVersionFileContent(relativePath, false, currentTooLarge || selectedTooLarge,
            null, null, currentBytes?.LongLength ?? 0, selectedBytes?.LongLength ?? 0, offset, differing);
        if (result.TooLarge) return result;

        var currentIsText = TryDecodeText(currentBytes, out var currentText);
        var selectedIsText = TryDecodeText(selectedBytes, out var selectedText);
        return result with
        {
            IsText = currentIsText && selectedIsText,
            CurrentText = currentIsText ? currentText : null,
            SelectedText = selectedIsText ? selectedText : null
        };
    }

    private static async Task<(byte[]? Bytes, bool TooLarge)> ReadCappedAsync(string path, long limit, CancellationToken token)
    {
        if (!File.Exists(path)) return (null, false);
        if (new FileInfo(path).Length > limit) return (null, true);
        return (await File.ReadAllBytesAsync(path, token), false);
    }

    private static readonly System.Text.Encoding StrictUtf8 = new System.Text.UTF8Encoding(false, true);
    private static readonly Lazy<System.Text.Encoding> StrictGb18030 = new(() =>
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        return System.Text.Encoding.GetEncoding(54936,
            System.Text.EncoderFallback.ExceptionFallback, System.Text.DecoderFallback.ExceptionFallback);
    });

    /// <summary>
    /// 优先按 BOM 识别 UTF-16/UTF-32；无 BOM 时依次尝试严格 UTF-8 与严格 GB18030（兼容 GBK 文本）。
    /// 字节或解码结果含 NUL、或所有候选编码均解码失败时按二进制处理。
    /// </summary>
    private static bool TryDecodeText(byte[]? bytes, out string? text)
    {
        text = null;
        if (bytes == null) return true;
        if (bytes.Length == 0) { text = ""; return true; }

        // UTF-32 LE 的 BOM（FF FE 00 00）以 UTF-16 LE 的 BOM 开头，必须先判断 UTF-32。
        System.Text.Encoding? bomEncoding = null;
        if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
            bomEncoding = new System.Text.UTF32Encoding(true, true, true);
        else if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
            bomEncoding = new System.Text.UTF32Encoding(false, true, true);
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            bomEncoding = new System.Text.UnicodeEncoding(false, true, true);
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            bomEncoding = new System.Text.UnicodeEncoding(true, true, true);

        if (bomEncoding != null)
        {
            try
            {
                var decoded = bomEncoding.GetString(bytes);
                if (decoded.Length > 0 && decoded[0] == '\uFEFF') decoded = decoded[1..];
                if (decoded.IndexOf('\0') >= 0) return false;
                text = decoded;
                return true;
            }
            catch (System.Text.DecoderFallbackException) { return false; }
        }

        if (bytes.AsSpan().IndexOf((byte)0) >= 0) return false;
        try
        {
            var utf8 = StrictUtf8.GetString(bytes);
            if (utf8.Length > 0 && utf8[0] == '\uFEFF') utf8 = utf8[1..];
            text = utf8;
            return true;
        }
        catch (System.Text.DecoderFallbackException) { }

        try
        {
            var ansi = StrictGb18030.Value.GetString(bytes);
            if (ansi.IndexOf('\0') >= 0) return false;
            text = ansi;
            return true;
        }
        catch (System.Text.DecoderFallbackException) { return false; }
    }

    private static (long FirstDifferenceOffset, long DifferingByteCount) CompareBytes(byte[]? left, byte[]? right)
    {
        var first = left ?? Array.Empty<byte>();
        var second = right ?? Array.Empty<byte>();
        var common = Math.Min(first.Length, second.Length);
        long firstDifference = -1, differing = Math.Abs(first.Length - second.Length);
        for (var index = 0; index < common; index++)
        {
            if (first[index] == second[index]) continue;
            if (firstDifference < 0) firstDifference = index;
            differing++;
        }
        if (firstDifference < 0 && differing > 0) firstDifference = common;
        return (firstDifference, differing);
    }

    private static LocalVersionDiff DiffVersionDirectories(string currentRoot, string versionRoot, CancellationToken token)
    {
        var current = IndexVersionFiles(currentRoot, token);
        var selected = IndexVersionFiles(versionRoot, token);
        var changes = new List<LocalVersionFileChange>();
        foreach (var (path, file) in selected)
        {
            token.ThrowIfCancellationRequested();
            if (!current.TryGetValue(path, out var existing))
                changes.Add(new(path, LocalVersionChangeKind.Added, 0, file.Size));
            else if (existing.Size != file.Size || !FilesMatch(existing.FullPath, file.FullPath, token))
                changes.Add(new(path, LocalVersionChangeKind.Modified, existing.Size, file.Size));
        }
        foreach (var (path, file) in current)
        {
            token.ThrowIfCancellationRequested();
            if (!selected.ContainsKey(path)) changes.Add(new(path, LocalVersionChangeKind.Removed, file.Size, 0));
        }
        return new(changes
            .OrderBy(change => change.Kind)
            .ThenBy(change => change.Path, StringComparer.OrdinalIgnoreCase)
            .ToList());
    }

    private static Dictionary<string, (string FullPath, long Size)> IndexVersionFiles(string root, CancellationToken token)
    {
        var files = new Dictionary<string, (string FullPath, long Size)>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            files[relative] = (file, new FileInfo(file).Length);
        }
        return files;
    }

    /// <summary>逐块比对；大小相同但内容不同的文件也算修改。</summary>
    private static bool FilesMatch(string left, string right, CancellationToken token)
    {
        const int bufferSize = 81920;
        using var first = new FileStream(left, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, FileOptions.SequentialScan);
        using var second = new FileStream(right, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, FileOptions.SequentialScan);
        var firstBuffer = new byte[bufferSize];
        var secondBuffer = new byte[bufferSize];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var readFirst = first.Read(firstBuffer, 0, bufferSize);
            var readSecond = second.Read(secondBuffer, 0, bufferSize);
            if (readFirst != readSecond) return false;
            if (readFirst == 0) return true;
            if (!firstBuffer.AsSpan(0, readFirst).SequenceEqual(secondBuffer.AsSpan(0, readSecond))) return false;
        }
    }

    public async Task<ModReplacementResult> SwitchLocalVersionAsync(Guid id, Guid versionId,
        CancellationToken token = default, IProgress<DeploymentProgress>? deploymentProgress = null)
    {
        await _mutationGate.WaitAsync(token);
        try
        {
            var mod = await _modRepository.GetByIdAsync(id, token) ?? throw new KeyNotFoundException("模组已删除。");
            await LoadSourceAsync(mod, token);
            var store = new ModVersionStore(_storageDirectory);
            var previous = await store.ReadAsync(id, token);
            var selected = previous.SingleOrDefault(v => v.Id == versionId) ?? throw new KeyNotFoundException("本地版本已不存在。");
            if (!Directory.Exists(selected.Content.Path)) throw new DirectoryNotFoundException("本地版本文件已缺失。");
            var (hash, fingerprint) = await ModHashService.CalculateWithFingerprintAsync(selected.Content.Path, token);
            if (!string.IsNullOrWhiteSpace(selected.Content.Hash) && hash != selected.Content.Hash)
                throw new InvalidDataException("本地版本文件已变更，无法切换。");
            var next = previous.Where(v => v.Id != versionId).Append(new LocalModVersion(Guid.NewGuid(), DateTime.UtcNow,
                ModVersionStore.Clone(mod))).ToList();
            var wasDeployed = _deploymentService != null && (await _deploymentService.GetModDeploymentHistoryAsync(id, token)).Any();
            token.ThrowIfCancellationRequested();
            var oldVersion = mod.Version;
            var oldPath = mod.Path;
            var content = selected.Content;
            mod.Path = content.Path;
            mod.Version = content.Version;
            mod.Manifest = content.Manifest;
            mod.LogicalMod = content.LogicalMod;
            mod.WorkflowType = content.WorkflowType;
            mod.Hash = hash;
            mod.ContentFingerprint = string.IsNullOrWhiteSpace(content.ContentFingerprint) ? fingerprint : content.ContentFingerprint;
            mod.Size = content.Size;
            mod.Category = content.Category;
            mod.ResourceTypeIds = content.ResourceTypeIds;
            mod.ContainsScripts = content.ContainsScripts;
            mod.BslRole = content.BslRole;
            mod.BslDetectionVersion = content.BslDetectionVersion;
            mod.ThumbnailPath = content.ThumbnailPath;
            mod.Status = ModStatus.Ready;
            // 切换不改变内容本身的日期；沿用该版本安装时间，再次切走时版本列表仍显示原始日期。
            mod.ModifiedAt = content.ModifiedAt == default ? DateTime.UtcNow : content.ModifiedAt;
            if (mod.PlatformLink is { } source)
            {
                var sameSource = content.PlatformLink?.PlatformId == source.PlatformId && content.PlatformLink.ModId == source.ModId;
                mod.PlatformLink = source with
                {
                    InstalledVersion = content.Version,
                    InstalledFileVersionId = sameSource ? content.PlatformLink!.InstalledFileVersionId : null,
                    InstalledWebsiteFileId = sameSource ? content.PlatformLink!.InstalledWebsiteFileId : null
                };
            }
            await store.WriteAsync(id, next, CancellationToken.None);
            try { await SaveLinkedModAsync(mod, CancellationToken.None); }
            catch
            {
                try { await store.WriteAsync(id, previous, CancellationToken.None); }
                catch (Exception rollback)
                {
                    _logger?.LogError(rollback, "切换本地版本失败后回滚版本列表失败: ModId={ModId}，VersionId={VersionId}", id, versionId);
                }
                throw;
            }
            _logger?.LogInformation(
                "已切换本地版本: Mod={ModName} ({ModId})，版本 {OldVersion} -> {NewVersion}，路径 {OldPath} -> {NewPath}，此前已部署={WasDeployed}",
                mod.Name, id, oldVersion, mod.Version, oldPath, mod.Path, wasDeployed);
            var (deployment, deploymentWarning) = await ReconcileDeploymentAfterUpdateAsync(
                id, wasDeployed, deploymentProgress, token);
            RaiseModsChanged();
            return new(mod, wasDeployed, deployment, deploymentWarning);
        }
        catch (OperationCanceledException)
        {
            _logger?.LogInformation("切换本地版本已取消，保留原版本: ModId={ModId}，VersionId={VersionId}", id, versionId);
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "切换本地版本失败，保留原版本: ModId={ModId}，VersionId={VersionId}", id, versionId);
            throw;
        }
        finally { _mutationGate.Release(); }
    }

    public async Task DeleteLocalVersionAsync(Guid id, Guid versionId, CancellationToken token = default)
    {
        await _mutationGate.WaitAsync(token);
        try
        {
            var mod = await _modRepository.GetByIdAsync(id, token) ?? throw new KeyNotFoundException("模组已删除。");
            var store = new ModVersionStore(_storageDirectory);
            var versions = await store.ReadAsync(id, token);
            var version = versions.SingleOrDefault(v => v.Id == versionId) ?? throw new KeyNotFoundException("本地版本已不存在。");
            if (version.Content.Path == mod.Path) throw new InvalidOperationException("不能删除当前版本。");
            if (Directory.Exists(version.Content.Path)) Directory.Delete(version.Content.Path, true);
            versions.Remove(version);
            if (version.Content.ThumbnailPath != mod.ThumbnailPath && !versions.Any(v => v.Content.ThumbnailPath == version.Content.ThumbnailPath))
                await _thumbnailService.DeleteThumbnailFileAsync(version.Content.ThumbnailPath, CancellationToken.None);
            await store.WriteAsync(id, versions, CancellationToken.None);
            _logger?.LogInformation("已删除本地版本: ModId={ModId}，VersionId={VersionId}，Version={Version}",
                id, versionId, version.Content.Version);
        }
        finally { _mutationGate.Release(); }
    }

    private async Task<string?> DeleteSavedVersionsCoreAsync(Guid id, CancellationToken token)
    {
        var store = new ModVersionStore(_storageDirectory);
        var errors = new List<string>();
        foreach (var version in await store.ReadAsync(id, token))
        {
            token.ThrowIfCancellationRequested();
            string versionPath;
            try { versionPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(version.Content.Path)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                errors.Add($"本地版本路径无效：{version.Content.Path}（{ex.Message}）");
                continue;
            }
            if (!PathGuard.IsInsideRoot(_storageDirectory, versionPath))
            {
                // 版本索引损坏时路径可能逃逸库目录，绝不递归删除库外内容。
                _logger?.LogWarning("拒绝删除模组库之外的本地版本: {Path}", versionPath);
                errors.Add($"拒绝删除模组库之外的本地版本：{versionPath}");
                continue;
            }
            if (Directory.Exists(versionPath))
            {
                try { Directory.Delete(versionPath, true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger?.LogWarning(ex, "删除本地版本失败: {Path}", versionPath);
                    errors.Add($"删除本地版本失败：{versionPath}（{ex.Message}）");
                }
            }
            try { await _thumbnailService.DeleteThumbnailFileAsync(version.Content.ThumbnailPath, CancellationToken.None); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(ex, "删除本地版本缩略图失败: {Path}", version.Content.ThumbnailPath);
                errors.Add($"删除本地版本缩略图失败：{version.Content.ThumbnailPath}（{ex.Message}）");
            }
        }
        await store.WriteAsync(id, Array.Empty<LocalModVersion>(), CancellationToken.None);
        return errors.Count > 0 ? string.Join("；", errors) : null;
    }
}
