using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.IO;
using HD2Mimnt.Core.ModelPreview;
using HD2Mimnt.Infrastructure.ModelConversion;
using BCnEncoder.Decoder;
using BCnEncoder.Shared;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace HD2Mimnt.Infrastructure.ModelPreview;

/// <summary>
/// Reads patch TOC and Unit GPU stream metadata for the resource viewer. All reads are
/// bounded and random-access; companion GPU files are never loaded as a whole.
/// </summary>
public sealed class PatchResourceInspectionService : IModelPreviewReader, IDisposable
{
    private const int PatchHeaderMagic = unchecked((int)0xF0000011);
    private const ulong UnitTypeId = PatchResourceTypeIds.Unit;
    private const ulong TextureTypeId = PatchResourceTypeIds.Texture;
    private const ulong MaterialTypeId = PatchResourceTypeIds.Material;
    private const uint OriginalUnitVersion = 1;
    private const uint LegacyVerifiedUnitVersion = 10800437;
    private const uint CurrentVerifiedUnitVersion = 10800438;
    private const int HeaderSize = 72;
    private const int TypeEntrySize = 32;
    private const int FileEntrySize = 80;
    private const int StreamInfoSize = 0x1B0;
    private const int TextureHeaderOffset = 0xC0;
    private const int TextureHeaderSize = 148;
    private const long MaxExplicitSourcePreviewPixels = 67_108_864; // 8K x 8K BGRA = 256 MiB
    private const uint MaxEncodedImageBytes = 64 * 1024 * 1024;
    // A single high-detail character section can legitimately exceed the earlier
    // per-stream limit. The ModelPreviewResult global budgets below still bound the
    // complete preview, while these limits avoid discarding a face/body section before
    // that global admission control is reached.
    private const uint MaxPreviewVerticesPerStream = 500_000;
    private const uint MaxPreviewIndicesPerStream = 1_500_000;
    private const long MaxPreviewVertexBytes = 64 * 1024 * 1024;
    // Raised limits for the explicit "force decode oversized streams" opt-in. The global
    // ModelPreviewResult budgets still bound the whole preview, so these only stop a
    // single legitimate high-detail stream from being discarded before admission control.
    private const uint MaxForcedPreviewVerticesPerStream = 4_000_000;
    private const uint MaxForcedPreviewIndicesPerStream = 12_000_000;
    private const long MaxForcedPreviewVertexBytes = 256 * 1024 * 1024;
    private const long MaxReferenceScanBytes = 32 * 1024 * 1024;
    private static readonly int MaxPatchReadParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
    private const string ReferencePatchName = "game-reference.patch_0";
    private readonly IGameUnitReferenceReader? _gameReferences;
    // 当前预览场景使用中的参考补丁目录：模型加载返回后 UI 仍会按贴图 ID 请求解码
    // 官方贴图，因此在该场景被下一次加载替换或服务释放前保持临时目录可读。
    private DirectoryInfo? _activeReferenceRoot;

    public PatchResourceInspectionService()
    {
    }

    public PatchResourceInspectionService(IGameUnitReferenceReader? gameReferences)
    {
        _gameReferences = gameReferences;
    }

    public void Dispose()
    {
        var root = Interlocked.Exchange(ref _activeReferenceRoot, null);
        DeleteReferenceDirectory(root);
    }

    private void ReplaceActiveReferenceRoot(DirectoryInfo? next)
    {
        var previous = Interlocked.Exchange(ref _activeReferenceRoot, next);
        if (!ReferenceEquals(previous, next)) DeleteReferenceDirectory(previous);
    }

    private static void DeleteReferenceDirectory(DirectoryInfo? directory)
    {
        if (directory is null) return;
        try { directory.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public Task<PatchResourceInspectionResult> InspectAsync(
        DirectoryInfo modDirectory,
        CancellationToken cancellationToken = default)
        => Task.Run(
            () => InspectCoreAsync(modDirectory, GetAllPatchFiles(modDirectory), includeGpuStreams: true, cancellationToken),
            cancellationToken);

    /// <summary>
    /// Inspects an explicit patch set. Model preview passes the same selected files that
    /// deployment uses, so an unselected accessory or material variant cannot leak into
    /// the render merely because it lives below the mod directory.
    /// </summary>
    public async Task<PatchResourceInspectionResult> InspectAsync(
        DirectoryInfo modDirectory,
        IReadOnlyList<FileInfo> patchFiles,
        CancellationToken cancellationToken = default)
        => await Task.Run(
            () => InspectCoreAsync(modDirectory, patchFiles, includeGpuStreams: true, cancellationToken),
            cancellationToken);

    private static async Task<PatchResourceInspectionResult> InspectCoreAsync(
        DirectoryInfo modDirectory,
        IReadOnlyList<FileInfo> patchFiles,
        bool includeGpuStreams,
        CancellationToken cancellationToken,
        DirectoryInfo? referenceRoot = null)
    {
        ArgumentNullException.ThrowIfNull(modDirectory);
        ArgumentNullException.ThrowIfNull(patchFiles);
        var result = new PatchResourceInspectionResult();
        if (!RefreshDirectoryExists(modDirectory))
        {
            result.Error = "Mod directory no longer exists.";
            return result;
        }

        result.PatchFileCount = patchFiles.Count;

        var patchResults = new PatchResourceInspectionResult[patchFiles.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, patchFiles.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = MaxPatchReadParallelism,
                CancellationToken = cancellationToken
            },
            async (patchOrder, token) =>
            {
                var patchResult = new PatchResourceInspectionResult();
                var patchFile = patchFiles[patchOrder];
                try
                {
                    await InspectPatchAsync(
                        modDirectory,
                        patchFile,
                        GetPatchDisplayName(modDirectory, patchFile, referenceRoot),
                        patchOrder,
                        patchResult,
                        cancellationToken: token,
                        includeGpuStreams: includeGpuStreams,
                        referenceRoot: referenceRoot);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    patchResult.Error = ex.Message;
                }

                patchResults[patchOrder] = patchResult;
            });

        foreach (var patchResult in patchResults)
        {
            cancellationToken.ThrowIfCancellationRequested();
            result.TocEntries.AddRange(patchResult.TocEntries);
            result.GpuStreams.AddRange(patchResult.GpuStreams);
            result.Textures.AddRange(patchResult.Textures);
            result.Error ??= patchResult.Error;
        }

        return result;
    }

    // Kept for the existing metadata-only regression seam; production callers use the
    // cancellation-aware public overloads above.
    private static Task<PatchResourceInspectionResult> InspectAsync(
        DirectoryInfo modDirectory,
        IReadOnlyList<FileInfo> patchFiles,
        bool includeGpuStreams) =>
        InspectCoreAsync(modDirectory, patchFiles, includeGpuStreams, CancellationToken.None);

    public Task<ModelPreviewResult> PreviewModelAsync(
        DirectoryInfo modDirectory,
        CancellationToken cancellationToken = default)
        => Task.Run(
            () => PreviewModelCoreAsync(modDirectory, GetAllPatchFiles(modDirectory), forceDecodeOversizedStreams: false, cancellationToken),
            cancellationToken);

    /// <summary>
    /// Builds a preview from the current deployment selection rather than recursively
    /// merging every patch that happens to be stored in the mod directory.
    /// </summary>
    public Task<ModelPreviewResult> PreviewModelAsync(
        DirectoryInfo modDirectory,
        IReadOnlyList<FileInfo> patchFiles,
        bool forceDecodeOversizedStreams = false,
        CancellationToken cancellationToken = default)
        => Task.Run(
            () => PreviewModelCoreAsync(modDirectory, patchFiles, forceDecodeOversizedStreams, cancellationToken),
            cancellationToken);

    public Task<ModelPreviewResult> PreviewModelWithReferenceAsync(
        DirectoryInfo modDirectory,
        IReadOnlyList<FileInfo> patchFiles,
        string gameDirectory,
        bool forceDecodeOversizedStreams = false,
        CancellationToken cancellationToken = default)
        => Task.Run(
            () => PreviewModelCoreAsync(modDirectory, patchFiles, forceDecodeOversizedStreams, cancellationToken, gameDirectory),
            cancellationToken);

    private async Task<ModelPreviewResult> PreviewModelCoreAsync(
        DirectoryInfo modDirectory,
        IReadOnlyList<FileInfo> patchFiles,
        bool forceDecodeOversizedStreams,
        CancellationToken cancellationToken,
        string? gameDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(modDirectory);
        ArgumentNullException.ThrowIfNull(patchFiles);
        if (!RefreshDirectoryExists(modDirectory))
            return new ModelPreviewResult { ForceDecodeOversizedStreams = forceDecodeOversizedStreams, Error = "Mod directory no longer exists." };

        // The first pass only supplies TOC, texture metadata, and material resources. GPU
        // stream samples are not needed to resolve materials and would otherwise be read a
        // second time while the actual preview meshes are built.
        var inspection = await InspectCoreAsync(modDirectory, patchFiles, includeGpuStreams: false, cancellationToken);
        DirectoryInfo? referenceDirectory = null;
        IReadOnlyList<FileInfo> effectivePatches = patchFiles;
        var referenceOwnedByThisLoad = false;
        try
        {
            // 只替换贴图/材质的模组补丁里没有 Unit：按材质（或经官方材质引用的贴图）
            // 找回游戏原版 Unit，作为最低优先级的合成补丁参与后续同一套解析。
            if (!inspection.TocEntries.Any(static entry => entry.TypeId == UnitTypeId) &&
                !string.IsNullOrWhiteSpace(gameDirectory) && _gameReferences is not null)
            {
                var referencePatch = await TryCreateReferencePatchAsync(gameDirectory!, inspection, cancellationToken);
                if (referencePatch is not null)
                {
                    referenceDirectory = referencePatch.Directory!;
                    referenceOwnedByThisLoad = true;
                    effectivePatches = [referencePatch, .. patchFiles];
                    var combined = await InspectCoreAsync(modDirectory, effectivePatches, includeGpuStreams: false,
                        cancellationToken, referenceDirectory);
                    combined.PatchFileCount = patchFiles.Count;
                    inspection = combined;
                }
            }
            var previewResult = await BuildPreviewCoreAsync(modDirectory, patchFiles, effectivePatches, inspection,
                referenceDirectory, forceDecodeOversizedStreams, cancellationToken);
            ReplaceActiveReferenceRoot(referenceDirectory);
            referenceOwnedByThisLoad = false;
            return previewResult;
        }
        finally
        {
            if (referenceOwnedByThisLoad) DeleteReferenceDirectory(referenceDirectory);
        }
    }

    private async Task<ModelPreviewResult> BuildPreviewCoreAsync(
        DirectoryInfo modDirectory,
        IReadOnlyList<FileInfo> modPatchFiles,
        IReadOnlyList<FileInfo> effectivePatches,
        PatchResourceInspectionResult inspection,
        DirectoryInfo? referenceDirectory,
        bool forceDecodeOversizedStreams,
        CancellationToken cancellationToken)
    {
        var catalog = await ModelPreviewPartCatalog.ReadAsync(modDirectory, inspection.TocEntries, cancellationToken);
        // 部件备选也参与预览；保留完整分支，避免后部选项在合并预算处被静默丢弃。
        var result = new ModelPreviewResult { ForceDecodeOversizedStreams = forceDecodeOversizedStreams || catalog.Parts.Count > 0 };
        result.Parts.AddRange(catalog.Parts);
        result.CatalogUnitIds.UnionWith(catalog.CatalogUnitIds);
        var effectiveUnitPatchOrders = new Dictionary<ulong, int>();
        foreach (var entry in inspection.TocEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.TypeId != UnitTypeId)
                continue;
            if (!effectiveUnitPatchOrders.TryGetValue(entry.FileId, out var currentOrder) || entry.PatchOrder > currentOrder)
                effectiveUnitPatchOrders[entry.FileId] = entry.PatchOrder;
        }

        result.Textures.AddRange(ModelPreviewTextureIndex.Create(inspection.Textures).Values);
        result.PatchFileCount = modPatchFiles.Count;
        result.Error = inspection.Error;
        IReadOnlyDictionary<(string PatchPath, ulong UnitId), ModelPreviewMaterialLayout> unitMaterialLayouts;
        try
        {
            unitMaterialLayouts = await BuildUnitMaterialLayoutsAsync(modDirectory, inspection, effectiveUnitPatchOrders,
                cancellationToken, referenceDirectory);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result.Error ??= ex.Message;
            unitMaterialLayouts = new Dictionary<(string PatchPath, ulong UnitId), ModelPreviewMaterialLayout>();
        }

        // Alpha 承载材质参数的贴图必须跳过"假 alpha 回填不透明"：Nar 的 A 是粗糙度，
        // BaseColorMetalMap 的 A 是金属度（全 0 表示无金属，一旦被回填就变成全金属）。
        // 标记挂在资源条目上，解码路径无需再判断角色。
        var materialDataTextureIds = unitMaterialLayouts.Values
            .SelectMany(static layout => layout.SectionsByStream.Values)
            .SelectMany(static sections => sections)
            .Select(static section => section.MaterialTextures)
            .OfType<ModelPreviewMaterialTextureSet>()
            .SelectMany(static textures =>
            {
                // 玻璃布局的 A 是显式不透明度，同样不能被"假 alpha 回填"当成噪声抹掉。
                var ids = textures.Get(ModelPreviewTextureRole.NormalOcclusionRoughness)
                    .Concat(textures.Get(ModelPreviewTextureRole.NormalRoughnessOpacity))
                    .ToList();
                if (textures.ColorAlphaIsMetallic && textures.ColorTextureId is { } metalColorId)
                    ids.Add(metalColorId);
                return ids;
            })
            .ToHashSet();
        if (materialDataTextureIds.Count > 0)
        {
            foreach (var texture in result.Textures)
                texture.AlphaIsMaterialParameter = materialDataTextureIds.Contains(texture.TextureId);
        }

        var pureBlackBaseColorTextureIds = await FindPureBlackBaseColorTextureIdsAsync(
            modDirectory,
            result.Textures,
            unitMaterialLayouts.Values,
            cancellationToken,
            referenceDirectory);

        var patchResults = new ModelPreviewResult[effectivePatches.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, effectivePatches.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = MaxPatchReadParallelism,
                CancellationToken = cancellationToken
            },
            async (patchOrder, token) =>
            {
                var patchResult = new ModelPreviewResult { ForceDecodeOversizedStreams = result.ForceDecodeOversizedStreams };
                var patchFile = effectivePatches[patchOrder];
                try
                {
                    await InspectPatchAsync(
                        modDirectory,
                        patchFile,
                        GetPatchDisplayName(modDirectory, patchFile, referenceDirectory),
                        patchOrder,
                        new PatchResourceInspectionResult(),
                        patchResult,
                        unitMaterialLayouts,
                        cancellationToken: token,
                        includeGpuStreams: true,
                        forceDecodeOversizedStreams: result.ForceDecodeOversizedStreams,
                        effectiveUnitPatchOrders: effectiveUnitPatchOrders,
                        referenceRoot: referenceDirectory);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    patchResult.Error = ex.Message;
                }

                patchResults[patchOrder] = patchResult;
            });

        // 动画家族资源按补丁链覆盖语义合并：同一 (FileId, TypeId) 由多个选中补丁修改时，
        // 靠后的补丁是生效版本，模组“修改动作”的解析必须用覆盖后的资源。
        foreach (var patchResult in patchResults)
        {
            foreach (var (key, data) in patchResult.PatchAnimationResources)
            {
                if (!result.TryAddAnimationResource(key.FileId, key.TypeId, data))
                    result.SkippedAnimationResources++;
            }
        }

        for (var patchOrder = 0; patchOrder < patchResults.Length; patchOrder++)
        {
            var patchResult = patchResults[patchOrder];
            cancellationToken.ThrowIfCancellationRequested();
            result.SkippedStreams += patchResult.SkippedStreams;
            result.Error ??= patchResult.Error;
            var preferredMeshes = ModelPreviewMaterialVariantSelector.SelectPreferredVariants(
                patchResult.Meshes,
                textureId => result.Textures.FirstOrDefault(texture => texture.TextureId == textureId) is { } texture
                    ? (long)texture.Width * texture.Height
                    : 0);
            foreach (var mesh in ModelPreviewMaterialVariantSelector.FilterPureBlackPlaceholders(
                         preferredMeshes,
                         pureBlackBaseColorTextureIds))
            {
                if (!result.TryAddMesh(mesh))
                    result.SkippedStreams++;
            }
        }

        return result;
    }

    /// <summary>
    /// 按补丁内材质引用（纯贴图模组则按官方材质引用的贴图）查找原版 Unit，并写出只含
    /// Unit 主数据与 GPU 载荷的临时参考补丁。Mod 补丁排在后面，材质/贴图仍按原优先级覆盖。
    /// </summary>
    private async Task<FileInfo?> TryCreateReferencePatchAsync(string gameDirectory,
        PatchResourceInspectionResult inspection, CancellationToken cancellationToken)
    {
        if (_gameReferences is null || !Directory.Exists(Path.Combine(gameDirectory, "data")))
            return null;
        var materialIds = inspection.TocEntries
            .Where(static entry => entry.TypeId == MaterialTypeId)
            .Select(static entry => entry.FileId).Distinct().ToArray();
        var textureIds = inspection.TocEntries
            .Where(static entry => entry.TypeId == TextureTypeId)
            .Select(static entry => entry.FileId).Distinct().ToArray();
        if (materialIds.Length == 0 && textureIds.Length == 0)
            return null;

        IReadOnlyList<HD2Mimnt.Core.Entities.GameModelReference> models;
        try
        {
            models = await _gameReferences.ReadModelReferencesAsync(gameDirectory, materialIds, textureIds, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            System.Diagnostics.Trace.TraceWarning("Game reference model lookup failed: {0}", ex.Message);
            return null;
        }
        if (models.Count == 0)
            return null;

        var referenceParent = Path.Combine(Path.GetTempPath(), "HD2Mimnt.ReferencePreview");
        CleanupStaleReferenceDirectories(referenceParent);
        var directoryPath = Path.Combine(referenceParent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directoryPath);
        try
        {
            var entries = new Dictionary<(ulong Type, ulong Id), IasResource>();
            foreach (var model in models)
            {
                if (model.UnitData.Length == 0) continue;
                entries[(UnitTypeId, model.UnitId)] = new IasResource(model.UnitData, model.GpuData, [], [0, 0, 16, 64]);
                foreach (var dependency in model.Dependencies)
                {
                    if (dependency.Main.Length == 0) continue;
                    entries[(dependency.Type, dependency.Id)] = new IasResource(
                        dependency.Main, dependency.Gpu, dependency.Stream, [0, 0, 16, 64]);
                }
            }
            if (entries.Count == 0)
            {
                Directory.Delete(directoryPath);
                return null;
            }
            var patchPath = Path.Combine(directoryPath, ReferencePatchName);
            using (var toc = new FileStream(patchPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            using (var gpu = new FileStream(patchPath + ".gpu_resources", FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            using (var stream = new FileStream(patchPath + ".stream", FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            {
                IasArchive.WriteTo(entries, toc, gpu, stream, cancellationToken);
            }
            return new FileInfo(patchPath);
        }
        catch
        {
            try { Directory.Delete(directoryPath, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>清理上次异常终止遗留的参考预览目录；当前活跃目录由实例持有并在替换/释放时删除。</summary>
    private static void CleanupStaleReferenceDirectories(string parent)
    {
        try
        {
            if (!Directory.Exists(parent)) return;
            var threshold = DateTime.UtcNow.AddDays(-1);
            foreach (var directory in Directory.EnumerateDirectories(parent))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(directory) < threshold)
                        Directory.Delete(directory, recursive: true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string GetPatchDisplayName(DirectoryInfo modDirectory, FileInfo patchFile, DirectoryInfo? referenceRoot) =>
        referenceRoot is not null && PathGuard.IsInsideRoot(referenceRoot.FullName, patchFile.FullName)
            ? patchFile.Name
            : Path.GetRelativePath(modDirectory.FullName, patchFile.FullName);

    public async Task<TexturePreviewData?> PreviewTextureAsync(
        DirectoryInfo modDirectory,
        TextureInspectionItem texture,
        int maxPreviewPixels = 1048576,
        CancellationToken cancellationToken = default)
    {
        var referenceRoot = Volatile.Read(ref _activeReferenceRoot);
        return await Task.Run(
            () => PreviewTextureCoreAsync(modDirectory, texture, maxPreviewPixels, cancellationToken, referenceRoot),
            cancellationToken);
    }

    private static async Task<TexturePreviewData?> PreviewTextureCoreAsync(
        DirectoryInfo modDirectory,
        TextureInspectionItem texture,
        int maxPreviewPixels,
        CancellationToken cancellationToken,
        DirectoryInfo? referenceRoot = null)
    {
        ArgumentNullException.ThrowIfNull(modDirectory);
        maxPreviewPixels = Math.Clamp(maxPreviewPixels, 256, (int)MaxExplicitSourcePreviewPixels);
        var candidatePath = Path.IsPathFullyQualified(texture.PatchPath)
            ? texture.PatchPath
            : Path.Combine(modDirectory.FullName, texture.PatchPath);
        var patchPath = referenceRoot is not null && PathGuard.IsInsideRoot(referenceRoot.FullName, candidatePath)
            ? candidatePath
            : PathGuard.ResolveInsideRoot(modDirectory.FullName, candidatePath);
        if (!File.Exists(patchPath))
            return null;

        var payloadPath = texture.PayloadSource.Equals("stream", StringComparison.OrdinalIgnoreCase)
            ? patchPath + ".stream"
            : patchPath + ".gpu_resources";
        if (!File.Exists(payloadPath))
            return null;

        await using var payloadStream = OpenRead(modDirectory, new FileInfo(payloadPath), referenceRoot);
        var payloadOffset = texture.PayloadSource.Equals("stream", StringComparison.OrdinalIgnoreCase)
            ? texture.StreamOffset
            : texture.GpuOffset;
        var payloadSize = texture.PayloadSource.Equals("stream", StringComparison.OrdinalIgnoreCase)
            ? texture.StreamSize
            : texture.GpuSize;
        if (!IsRangeInBounds(payloadOffset, payloadSize, payloadStream.Length) ||
            texture.Width <= 0 || texture.Height <= 0)
            return null;

        if (texture.PayloadKind == "PNG")
        {
            if (payloadSize < 24 || payloadSize > MaxEncodedImageBytes ||
                (long)texture.Width * texture.Height > maxPreviewPixels)
                return null;
            var signature = new byte[24];
            if (!await ReadAtAsync(payloadStream, (long)payloadOffset, signature, cancellationToken) ||
                !signature.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }) ||
                !signature.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
                BinaryPrimitives.ReadInt32BigEndian(signature.AsSpan(16, 4)) != texture.Width ||
                BinaryPrimitives.ReadInt32BigEndian(signature.AsSpan(20, 4)) != texture.Height)
                return null;
            var png = new byte[(int)payloadSize];
            return await ReadAtAsync(payloadStream, (long)payloadOffset, png, cancellationToken)
                ? new TexturePreviewData { Width = texture.Width, Height = texture.Height, EncodedImageBytes = png, Description = "PNG" }
                : null;
        }

        await using var patchStream = OpenRead(modDirectory, new FileInfo(patchPath), referenceRoot);
        var header = new byte[TextureHeaderSize];
        if (!await ReadAtAsync(patchStream, (long)texture.MainOffset + TextureHeaderOffset, header, cancellationToken) ||
            !header.AsSpan(0, 4).SequenceEqual("DDS "u8))
            return null;

        var format = DxgiTextureFormats.FromDxgiFormat(texture.DxgiFormat);
        if (format is PreviewTextureFormat.Unknown or PreviewTextureFormat.Bc6h)
            return null;

        var previewWidth = texture.Width;
        var previewHeight = texture.Height;
        ulong mipOffset = 0;
        var mipLevel = 0;
        while ((long)previewWidth * previewHeight > maxPreviewPixels && mipLevel + 1 < texture.MipCount)
        {
            var previousMipSize = GetTopMipByteCount(format, previewWidth, previewHeight);
            if (previousMipSize <= 0)
                return null;
            mipOffset += (ulong)previousMipSize;
            previewWidth = Math.Max(1, previewWidth / 2);
            previewHeight = Math.Max(1, previewHeight / 2);
            mipLevel++;
        }

        var previewByteCount = GetTopMipByteCount(format, previewWidth, previewHeight);
        byte[] payload;
        string previewDescription;
        if ((long)previewWidth * previewHeight <= maxPreviewPixels && previewByteCount > 0 &&
            mipOffset <= payloadSize && (ulong)previewByteCount <= (ulong)payloadSize - mipOffset &&
            previewByteCount <= int.MaxValue && payloadOffset <= (ulong)long.MaxValue - mipOffset)
        {
            payload = new byte[(int)previewByteCount];
            if (!await ReadAtAsync(payloadStream, (long)(payloadOffset + mipOffset), payload, cancellationToken))
                return null;
            previewDescription = $"DXGI {texture.DxgiFormat}, mip {mipLevel}";
        }
        else
        {
            var sampled = await ReadSampledTopMipAsync(
                payloadStream, payloadOffset, payloadSize, format, texture.Width, texture.Height, maxPreviewPixels, cancellationToken);
            if (sampled is null)
                return null;

            (payload, previewWidth, previewHeight, var sampleFactor) = sampled.Value;
            previewDescription = $"DXGI {texture.DxgiFormat}, sampled 1/{sampleFactor}";
        }

        // The payload starts at the selected mip level, so its dimensions must match
        // the chosen mip rather than the source texture's top-level dimensions.
        cancellationToken.ThrowIfCancellationRequested();
        if (DecodePayload(payload, previewWidth, previewHeight, format) is not { } bgra)
            return null;
        // 数据贴图的 Alpha 是粗糙度等材质参数，回填会把它抹成 1.0。
        if (!texture.AlphaIsMaterialParameter)
            NormalizeDecodedAlpha(bgra);

        return new TexturePreviewData
        {
            Width = previewWidth,
            Height = previewHeight,
            BgraPixels = bgra,
            Description = previewDescription
        };
    }

    private static async Task<(byte[] Payload, int Width, int Height, int Factor)?> ReadSampledTopMipAsync(
        FileStream stream,
        ulong payloadOffset,
        uint payloadSize,
        PreviewTextureFormat format,
        int width,
        int height,
        int maxPreviewPixels,
        CancellationToken cancellationToken)
    {
        var topMipByteCount = GetTopMipByteCount(format, width, height);
        if (topMipByteCount <= 0 || (ulong)topMipByteCount > payloadSize)
            return null;

        var factor = 1;
        var sampledWidth = width;
        var sampledHeight = height;
        while ((long)sampledWidth * sampledHeight > maxPreviewPixels)
        {
            if (factor > int.MaxValue / 2)
                return null;
            factor *= 2;
            sampledWidth = Math.Max(1, (int)(((long)width + factor - 1) / factor));
            sampledHeight = Math.Max(1, (int)(((long)height + factor - 1) / factor));
        }

        var bytesPerPixel = DxgiTextureFormats.GetBlockByteCount(format);
        if (!DxgiTextureFormats.IsBlockCompressed(format))
        {
            if (bytesPerPixel <= 0)
                return null;
            var sampled = new byte[checked(sampledWidth * sampledHeight * bytesPerPixel)];
            var sourceRow = new byte[checked(width * bytesPerPixel)];
            for (var targetY = 0; targetY < sampledHeight; targetY++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sourceY = MapSampleCoordinate(targetY, sampledHeight, height);
                var sourceRowOffset = (long)sourceY * sourceRow.Length;
                if (payloadOffset > (ulong)long.MaxValue - (ulong)sourceRowOffset ||
                    !await ReadAtAsync(stream, (long)payloadOffset + sourceRowOffset, sourceRow, cancellationToken))
                    return null;

                var targetRowOffset = targetY * sampledWidth * bytesPerPixel;
                for (var targetX = 0; targetX < sampledWidth; targetX++)
                {
                    var sourceX = MapSampleCoordinate(targetX, sampledWidth, width);
                    sourceRow.AsSpan(sourceX * bytesPerPixel, bytesPerPixel)
                        .CopyTo(sampled.AsSpan(targetRowOffset + targetX * bytesPerPixel, bytesPerPixel));
                }
            }
            return (sampled, sampledWidth, sampledHeight, factor);
        }

        var blockSize = bytesPerPixel;
        if (blockSize == 0)
            return null;

        var sourceBlockWidth = Math.Max(1, (width + 3) / 4);
        var sourceBlockHeight = Math.Max(1, (height + 3) / 4);
        var sampledBlockWidth = Math.Max(1, (sampledWidth + 3) / 4);
        var sampledBlockHeight = Math.Max(1, (sampledHeight + 3) / 4);
        var sampledBlocks = new byte[checked(sampledBlockWidth * sampledBlockHeight * blockSize)];
        var sourceBlockRow = new byte[checked(sourceBlockWidth * blockSize)];
        for (var targetBlockY = 0; targetBlockY < sampledBlockHeight; targetBlockY++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourceBlockY = MapSampleCoordinate(targetBlockY, sampledBlockHeight, sourceBlockHeight);
            var sourceRowOffset = (long)sourceBlockY * sourceBlockRow.Length;
            if (payloadOffset > (ulong)long.MaxValue - (ulong)sourceRowOffset ||
                !await ReadAtAsync(stream, (long)payloadOffset + sourceRowOffset, sourceBlockRow, cancellationToken))
                return null;

            var targetRowOffset = targetBlockY * sampledBlockWidth * blockSize;
            for (var targetBlockX = 0; targetBlockX < sampledBlockWidth; targetBlockX++)
            {
                var sourceBlockX = MapSampleCoordinate(targetBlockX, sampledBlockWidth, sourceBlockWidth);
                sourceBlockRow.AsSpan(sourceBlockX * blockSize, blockSize)
                    .CopyTo(sampledBlocks.AsSpan(targetRowOffset + targetBlockX * blockSize, blockSize));
            }
        }
        return (sampledBlocks, sampledWidth, sampledHeight, factor);
    }

    private static int MapSampleCoordinate(int targetCoordinate, int targetSize, int sourceSize) =>
        Math.Min(sourceSize - 1, (int)(((2L * targetCoordinate + 1) * sourceSize) / (2L * targetSize)));

    private static long GetTopMipByteCount(PreviewTextureFormat format, int width, int height)
    {
        var blockBytes = DxgiTextureFormats.GetBlockByteCount(format);
        if (blockBytes == 0)
            return 0;
        if (!DxgiTextureFormats.IsBlockCompressed(format))
            return (long)width * height * blockBytes;
        var blockWidth = Math.Max(1, (width + 3) / 4);
        var blockHeight = Math.Max(1, (height + 3) / 4);
        return (long)blockWidth * blockHeight * blockBytes;
    }

    /// <summary>按 DDS 头声明尺寸与 mip 数累加完整 mip 链字节数（与顶层 mip 计算同口径）。</summary>
    private static long ComputeMipChainByteCount(PreviewTextureFormat format, int width, int height, int mipCount)
    {
        long total = 0;
        var currentWidth = width;
        var currentHeight = height;
        for (var level = 0; level < Math.Clamp(mipCount, 1, 32); level++)
        {
            var size = GetTopMipByteCount(format, currentWidth, currentHeight);
            if (size <= 0 || total > long.MaxValue - size)
                return 0;
            total += size;
            currentWidth = Math.Max(1, currentWidth / 2);
            currentHeight = Math.Max(1, currentHeight / 2);
        }
        return total;
    }

    /// <summary>
    /// 把选中 mip 的负载解码为 BGRA 像素：BCn 家族走 BCn 解码器，未压缩与单/双通道
    /// 格式走 <see cref="DxgiTextureFormats.TryDecodeRawToBgra"/> 的手工像素转换。
    /// </summary>
    private static byte[]? DecodePayload(byte[] payload, int width, int height, PreviewTextureFormat format)
    {
        if (!DxgiTextureFormats.IsBlockCompressed(format))
        {
            var bgra = new byte[checked(width * height * 4)];
            return DxgiTextureFormats.TryDecodeRawToBgra(payload, width, height, format, bgra) ? bgra : null;
        }

        var compression = format switch
        {
            PreviewTextureFormat.Bc1 => CompressionFormat.Bc1WithAlpha,
            PreviewTextureFormat.Bc2 => CompressionFormat.Bc2,
            PreviewTextureFormat.Bc3 => CompressionFormat.Bc3,
            PreviewTextureFormat.Bc4 => CompressionFormat.Bc4,
            PreviewTextureFormat.Bc5 => CompressionFormat.Bc5,
            PreviewTextureFormat.Bc7 => CompressionFormat.Bc7,
            _ => CompressionFormat.Unknown
        };
        if (compression == CompressionFormat.Unknown)
            return null;
        var pixels = new BcDecoder().DecodeRaw(payload, width, height, compression);
        var output = new byte[pixels.Length * 4];
        for (var i = 0; i < pixels.Length; i++)
        {
            if (format == PreviewTextureFormat.Bc4)
            {
                // BC4 只有 R 通道：按灰度显示，避免单通道数据渲染成纯红色。
                output[i * 4] = pixels[i].r;
                output[i * 4 + 1] = pixels[i].r;
                output[i * 4 + 2] = pixels[i].r;
            }
            else
            {
                output[i * 4] = pixels[i].b;
                output[i * 4 + 1] = pixels[i].g;
                output[i * 4 + 2] = pixels[i].r;
            }
            output[i * 4 + 3] = pixels[i].a;
        }
        return output;
    }

    /// <summary>
    /// 部分导出工具（常见于 VRChat 模型转 HD2 的模组）把纯 RGB 内容编码为 BC7，
    /// alpha 通道整体接近全 0。游戏材质不采样 alpha 所以正常渲染；预览若把它当
    /// 透明度使用，不透明趟与混合趟都会把像素剔除，网格只剩 alpha 压缩噪声的碎
    /// 片（实测"本体"皮肤贴图 94% 像素 alpha=0）。判定规则：几乎整张透明（alpha
    /// ≥128 的像素不足 1%）即视为"无有效 alpha"，整张回填为不透明。真正的镂空/
    /// 半透明贴图总有成片的不透明或半透明区域，不会被误伤。
    /// </summary>
    private const float MinOpaquePixelFraction = 0.01f;

    internal static void NormalizeDecodedAlpha(byte[] bgra)
    {
        var opaqueThreshold = (int)(bgra.Length / 4 * MinOpaquePixelFraction);
        var opaquePixels = 0;
        for (var i = 3; i < bgra.Length; i += 4)
        {
            if (bgra[i] < 128)
                continue;
            opaquePixels++;
            if (opaquePixels >= opaqueThreshold)
                return;
        }

        for (var i = 3; i < bgra.Length; i += 4)
            bgra[i] = byte.MaxValue;
    }

    private static async Task InspectPatchAsync(
        DirectoryInfo modDirectory,
        FileInfo patchFile,
        string displayName,
        int patchOrder,
        PatchResourceInspectionResult result,
        ModelPreviewResult? modelPreview = null,
        IReadOnlyDictionary<(string PatchPath, ulong UnitId), ModelPreviewMaterialLayout>? unitMaterialLayouts = null,
        CancellationToken cancellationToken = default,
        bool includeGpuStreams = true,
        bool forceDecodeOversizedStreams = false,
        IReadOnlyDictionary<ulong, int>? effectiveUnitPatchOrders = null,
        DirectoryInfo? referenceRoot = null)
    {
        await using var patchStream = OpenRead(modDirectory, patchFile, referenceRoot);
        if (patchStream.Length < HeaderSize)
            throw new InvalidDataException($"{displayName}: truncated patch header.");

        var header = new byte[HeaderSize];
        if (!await ReadAtAsync(patchStream, 0, header, cancellationToken) || MemoryMarshal.Read<int>(header) != PatchHeaderMagic)
            throw new InvalidDataException($"{displayName}: invalid patch header.");

        var numTypes = MemoryMarshal.Read<int>(header.AsSpan(4, 4));
        var numFiles = MemoryMarshal.Read<int>(header.AsSpan(8, 4));
        if (numTypes < 0 || numFiles < 0 || numTypes > 1000 || numFiles > 100000)
            throw new InvalidDataException($"{displayName}: invalid resource count.");

        var fileEntriesOffset = HeaderSize + (long)numTypes * TypeEntrySize;
        if (fileEntriesOffset + (long)numFiles * FileEntrySize > patchStream.Length)
            throw new InvalidDataException($"{displayName}: truncated resource index.");

        var gpuPath = patchFile.FullName + ".gpu_resources";
        await using FileStream? gpuStream = File.Exists(gpuPath) ? OpenRead(modDirectory, new FileInfo(gpuPath), referenceRoot) : null;
        var streamPath = patchFile.FullName + ".stream";
        await using FileStream? streamResource = File.Exists(streamPath) ? OpenRead(modDirectory, new FileInfo(streamPath), referenceRoot) : null;
        var entryBuffer = new byte[FileEntrySize];
        for (var index = 0; index < numFiles; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await ReadAtAsync(patchStream, fileEntriesOffset + (long)index * FileEntrySize, entryBuffer, cancellationToken))
                return;

            var fileId = MemoryMarshal.Read<ulong>(entryBuffer.AsSpan(0, 8));
            var typeId = MemoryMarshal.Read<ulong>(entryBuffer.AsSpan(8, 8));
            var mainOffset = MemoryMarshal.Read<ulong>(entryBuffer.AsSpan(16, 8));
            var streamOffset = MemoryMarshal.Read<ulong>(entryBuffer.AsSpan(24, 8));
            var gpuOffset = MemoryMarshal.Read<ulong>(entryBuffer.AsSpan(32, 8));
            var mainSize = MemoryMarshal.Read<uint>(entryBuffer.AsSpan(56, 4));
            var streamSize = MemoryMarshal.Read<uint>(entryBuffer.AsSpan(60, 4));
            var gpuSize = MemoryMarshal.Read<uint>(entryBuffer.AsSpan(64, 4));

            if (modelPreview is null)
            {
                result.TocEntries.Add(new PatchTocInspectionItem
                {
                    PatchFile = displayName,
                    PatchPath = patchFile.FullName,
                    PatchOrder = patchOrder,
                    EntryIndex = index + 1,
                    FileId = fileId,
                    TypeId = typeId,
                    MainOffset = mainOffset,
                    MainSize = mainSize,
                    GpuOffset = gpuOffset,
                    GpuSize = gpuSize,
                    StreamOffset = streamOffset,
                    StreamSize = streamSize
                });
            }

            if (modelPreview is not null &&
                (typeId == PatchResourceTypeIds.Bones ||
                 typeId == PatchResourceTypeIds.StateMachine ||
                 typeId == PatchResourceTypeIds.Animation))
            {
                await CaptureAnimationResourceAsync(
                    patchStream, modelPreview, fileId, typeId, mainOffset, mainSize, cancellationToken);
            }
            else if (typeId == UnitTypeId && IsRangeInBounds(mainOffset, mainSize, patchStream.Length))
            {
                // 后续补丁的空壳 Unit 也覆盖旧网格；在读取 GPU 数据前跳过旧版本。
                if (modelPreview is not null && effectiveUnitPatchOrders is not null &&
                    (!effectiveUnitPatchOrders.TryGetValue(fileId, out var effectiveOrder) || effectiveOrder != patchOrder))
                    continue;

                if (modelPreview is not null || includeGpuStreams)
                {
                    await ReadUnitGpuStreamsAsync(
                        patchStream, gpuStream, displayName, index + 1, fileId, mainOffset, mainSize, gpuOffset, gpuSize,
                        result.GpuStreams, modelPreview,
                        unitMaterialLayouts is not null && unitMaterialLayouts.TryGetValue((patchFile.FullName, fileId), out var materialLayout)
                            ? materialLayout
                            : null,
                        cancellationToken,
                        forceDecodeOversizedStreams);
                }
            }
            else if (modelPreview is null)
            {
                TextureInspectionItem? texture = null;
                if (typeId == TextureTypeId && IsRangeInBounds(mainOffset, mainSize, patchStream.Length))
                {
                    texture = await ReadTextureMetadataAsync(
                        patchStream, displayName, patchFile.FullName, patchOrder, index + 1, fileId,
                        mainOffset, mainSize, gpuOffset, gpuSize, streamOffset, streamSize,
                        gpuStream?.Length ?? 0, streamResource?.Length ?? 0, cancellationToken);
                }
                if (texture is not null)
                {
                    result.Textures.Add(texture);
                }
                else
                {
                    var pngTexture = await TryReadEmbeddedPngAsync(
                        gpuStream, streamResource, displayName, patchFile.FullName, patchOrder, index + 1, fileId,
                        mainOffset, mainSize, gpuOffset, gpuSize, streamOffset, streamSize, cancellationToken);
                    if (pngTexture is not null)
                        result.Textures.Add(pngTexture);
                }
            }
        }
    }

    /// <summary>
    /// Captures one mod-bundled Bones/StateMachine/Animation payload for the model
    /// preview. Weapon mods ship these resources for added or modified actions; they are
    /// small metadata payloads (kilobytes to a few megabytes), still bounded per resource
    /// and in total by <see cref="ModelPreviewResult.TryAddAnimationResource"/>.
    /// </summary>
    private static async Task CaptureAnimationResourceAsync(
        FileStream patchStream,
        ModelPreviewResult modelPreview,
        ulong fileId,
        ulong typeId,
        ulong mainOffset,
        uint mainSize,
        CancellationToken cancellationToken)
    {
        if (mainSize == 0 || !IsRangeInBounds(mainOffset, mainSize, patchStream.Length))
            return;

        var data = new byte[mainSize];
        if (!await ReadAtAsync(patchStream, (long)mainOffset, data, cancellationToken))
            return;

        if (!modelPreview.TryAddAnimationResource(fileId, typeId, data))
            modelPreview.SkippedAnimationResources++;
    }

    private static async Task<TextureInspectionItem?> ReadTextureMetadataAsync(
        FileStream patchStream, string displayName, string patchPath, int patchOrder, int tocEntryIndex, ulong textureId,
        ulong mainOffset, uint mainSize, ulong gpuOffset, uint gpuSize, ulong streamOffset, uint streamSize,
        long gpuFileLength, long streamFileLength, CancellationToken cancellationToken)
    {
        if (mainSize < TextureHeaderOffset + TextureHeaderSize)
            return null;

        var ddsHeader = new byte[TextureHeaderSize];
        if (!await ReadAtAsync(patchStream, (long)mainOffset + TextureHeaderOffset, ddsHeader, cancellationToken) ||
            !ddsHeader.AsSpan(0, 4).SequenceEqual("DDS "u8))
            return null;

        var height = MemoryMarshal.Read<int>(ddsHeader.AsSpan(12, 4));
        var width = MemoryMarshal.Read<int>(ddsHeader.AsSpan(16, 4));
        var mipCount = MemoryMarshal.Read<int>(ddsHeader.AsSpan(28, 4));
        var dxgiFormat = MemoryMarshal.Read<int>(ddsHeader.AsSpan(128, 4));
        if (width <= 0 || height <= 0)
            return null;

        var format = DxgiTextureFormats.FromDxgiFormat(dxgiFormat);
        var topMipBytes = format == PreviewTextureFormat.Unknown ? 0 : GetTopMipByteCount(format, width, height);
        var fullChainBytes = format == PreviewTextureFormat.Unknown
            ? 0 : ComputeMipChainByteCount(format, width, height, Math.Max(mipCount, 1));
        // 常规补丁行在 +60 写 streamSize；部分导出器生成的补丁把该字段写成与 DDS 尺寸/格式
        // 相关的固定值而非真实长度（实测同一尺寸/格式的贴图字段完全相同且远超 .stream 长度），
        // 真实载荷长度需由 DDS 头计算。优先信任落在 .stream 范围内且够读完顶层 mip 的显式
        // streamSize，否则按 gpuSize 是否足以容纳顶层/完整 mip 链选择 gpu_resources 或按 DDS
        // 尺寸计算出的 stream 切片，避免整张贴图被误判为缺失而显示成白膜。
        var streamSizeValid = streamSize > 0 && streamOffset < (ulong)streamFileLength &&
            streamSize <= (ulong)(streamFileLength - (long)streamOffset);
        var gpuRangeValid = gpuSize > 0 && gpuOffset < (ulong)gpuFileLength &&
            gpuSize <= (ulong)(gpuFileLength - (long)gpuOffset);
        var gpuHasCompleteTopMip = gpuRangeValid && (topMipBytes <= 0 || gpuSize >= (ulong)topMipBytes);
        string payloadSource;
        var effectiveStreamSize = streamSize;
        if (streamSizeValid)
        {
            payloadSource = "stream";
        }
        else if (gpuHasCompleteTopMip)
        {
            payloadSource = "gpu_resources";
        }
        else if (fullChainBytes > 0 && streamOffset < (ulong)streamFileLength)
        {
            payloadSource = "stream";
            var available = streamFileLength - (long)streamOffset;
            effectiveStreamSize = (uint)Math.Min(
                Math.Min(fullChainBytes, available), uint.MaxValue);
        }
        else if (gpuRangeValid)
        {
            payloadSource = "gpu_resources";
        }
        else
        {
            payloadSource = streamSize > 0 ? "stream" : "gpu_resources";
        }
        return new TextureInspectionItem
        {
            PatchFile = displayName,
            PatchPath = patchPath,
            PatchOrder = patchOrder,
            TocEntryIndex = tocEntryIndex,
            TextureId = textureId,
            MainOffset = mainOffset,
            MainSize = mainSize,
            GpuOffset = gpuOffset,
            GpuSize = gpuSize,
            StreamOffset = streamOffset,
            StreamSize = payloadSource == "stream" ? effectiveStreamSize : 0,
            Width = width,
            Height = height,
            MipCount = Math.Max(mipCount, 1),
            DxgiFormat = dxgiFormat,
            PayloadKind = "DDS",
            PayloadSource = payloadSource
        };
    }

    private static async Task<TextureInspectionItem?> TryReadEmbeddedPngAsync(
        FileStream? gpuStream, FileStream? streamResource, string displayName, string patchPath, int patchOrder, int tocEntryIndex, ulong textureId,
        ulong mainOffset, uint mainSize, ulong gpuOffset, uint gpuSize, ulong streamOffset, uint streamSize,
        CancellationToken cancellationToken)
    {
        var streamLength = streamResource?.Length ?? 0;
        var useStream = streamSize > 0 && streamResource is not null &&
            streamOffset < (ulong)streamLength && streamSize <= (ulong)(streamLength - (long)streamOffset);
        var payloadStream = useStream ? streamResource : gpuStream;
        var payloadOffset = useStream ? streamOffset : gpuOffset;
        var payloadSize = useStream ? streamSize : gpuSize;
        if (payloadStream is null || payloadSize < 24 || !IsRangeInBounds(payloadOffset, payloadSize, payloadStream.Length))
            return null;

        var signature = new byte[24];
        if (!await ReadAtAsync(payloadStream, (long)payloadOffset, signature, cancellationToken) ||
            !signature.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }) ||
            !signature.AsSpan(12, 4).SequenceEqual("IHDR"u8))
            return null;

        var width = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(signature.AsSpan(16, 4));
        var height = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(signature.AsSpan(20, 4));
        return width > 0 && height > 0
            ? new TextureInspectionItem
            {
                PatchFile = displayName,
                PatchPath = patchPath,
                PatchOrder = patchOrder,
                TocEntryIndex = tocEntryIndex,
                TextureId = textureId,
                MainOffset = mainOffset,
                MainSize = mainSize,
                GpuOffset = gpuOffset,
                GpuSize = gpuSize,
                StreamOffset = streamOffset,
                StreamSize = streamSize,
                Width = width,
                Height = height,
                MipCount = 1,
                DxgiFormat = -1,
                PayloadKind = "PNG",
                PayloadSource = streamSize > 0 ? "stream" : "gpu_resources"
            }
            : null;
    }

    /// <summary>
    /// Resolves materials in two stages: material resources reference texture resources,
    /// then each Unit's MeshInfo table assigns a material slot to each index range. This
    /// is deliberately based on the Unit structure instead of treating all 64-bit values
    /// in a Unit as a texture list.
    /// </summary>
    private static async Task<IReadOnlyDictionary<(string PatchPath, ulong UnitId), ModelPreviewMaterialLayout>>
        BuildUnitMaterialLayoutsAsync(
            DirectoryInfo modDirectory,
            PatchResourceInspectionResult inspection,
            IReadOnlyDictionary<ulong, int> effectiveUnitPatchOrders,
            CancellationToken cancellationToken,
            DirectoryInfo? referenceRoot = null)
    {
        var textureIds = inspection.Textures
            .Select(static texture => texture.TextureId)
            .ToHashSet();
        var materialTextures = new Dictionary<ulong, ModelPreviewMaterialTextures>();
        var resourceEntries = inspection.TocEntries
            .Where(entry => entry.TypeId == MaterialTypeId)
            .OrderBy(static entry => entry.PatchOrder)
            .ToArray();
        foreach (var entry in resourceEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var data = await ReadMainResourceAsync(modDirectory, entry, cancellationToken, referenceRoot);
            if (data is null)
                continue;

            var referencedTextures = TryReadMaterialTextures(data, textureIds);
            if (referencedTextures is not null)
                materialTextures[entry.FileId] = referencedTextures;
        }

        var materialIds = materialTextures.Keys.ToHashSet();
        var unitMaterialLayouts = new Dictionary<(string PatchPath, ulong UnitId), ModelPreviewMaterialLayout>();
        foreach (var entry in inspection.TocEntries.Where(entry => entry.TypeId == UnitTypeId &&
                     effectiveUnitPatchOrders.TryGetValue(entry.FileId, out var effectiveOrder) && effectiveOrder == entry.PatchOrder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var data = await ReadMainResourceAsync(modDirectory, entry, cancellationToken, referenceRoot);
            if (data is null)
                continue;

            // 同一 Unit 主资源只做一次 ID 扫描（上限 32MB 逐字节），两处 fallback 集合共用结果
            var matchedMaterialIds = ScanResourceIds(data, materialIds);

            var fallbackTextures = new HashSet<ulong>();
            foreach (var materialId in matchedMaterialIds)
            {
                foreach (var textureId in materialTextures[materialId].TextureIds)
                    fallbackTextures.Add(textureId);
            }

            var fallbackColorTextureIds = matchedMaterialIds
                .Select(materialId => materialTextures[materialId].ColorTextureId)
                .Where(static textureId => textureId.HasValue)
                .Select(static textureId => textureId!.Value)
                .Distinct()
                .Take(2)
                .ToArray();

            var customizationInfo = TryReadUnitCustomizationInfo(data);
            var sectionsByStream = TryReadUnitMaterialSections(data, materialTextures);
            var rig = TryReadUnitRig(data);
            if (sectionsByStream.Count > 0 || fallbackTextures.Count > 0 ||
                customizationInfo.BodyShape != ModelPreviewBodyShape.Unknown || rig is not null)
            {
                unitMaterialLayouts[(entry.PatchPath, entry.FileId)] = new ModelPreviewMaterialLayout(
                    sectionsByStream,
                    fallbackTextures.ToArray(),
                    fallbackColorTextureIds.Length == 1 ? fallbackColorTextureIds[0] : null,
                    customizationInfo.BodyShape,
                    customizationInfo.Slot,
                    rig);
            }
        }

        return unitMaterialLayouts;
    }

    /// <summary>
    /// CustomizationInfo is optional Unit metadata. The first string is the body type
    /// used by Helldivers 2 customization resources (Any, Slim, or Stocky). Keep this
    /// parser conservative: malformed or unknown values must remain visible instead of
    /// making a mesh disappear from the preview.
    /// </summary>
    internal static ModelPreviewBodyShape TryReadUnitBodyShape(byte[] data) =>
        TryReadUnitCustomizationInfo(data).BodyShape;

    internal static ModelPreviewCustomizationInfo TryReadUnitCustomizationInfo(byte[] data)
    {
        const int customizationInfoOffset = 0x4C;
        const int firstStringOffset = 24;
        const int maximumStringSize = 1024;

        if (data.Length < customizationInfoOffset + sizeof(uint))
            return new(ModelPreviewBodyShape.Unknown, ModelPreviewCustomizationSlot.Unknown);

        var customizationOffset = ReadUInt32(data, customizationInfoOffset);
        var maximumCustomizationOffset = data.Length - firstStringOffset - sizeof(uint);
        if (customizationOffset == 0 || customizationOffset > int.MaxValue || maximumCustomizationOffset < 0 ||
            customizationOffset > (uint)maximumCustomizationOffset)
            return new(ModelPreviewBodyShape.Unknown, ModelPreviewCustomizationSlot.Unknown);

        var cursor = checked((int)customizationOffset + firstStringOffset);
        if (!IsRangeInBounds(cursor, sizeof(uint), data.Length))
            return new(ModelPreviewBodyShape.Unknown, ModelPreviewCustomizationSlot.Unknown);

        var stringLength = ReadUInt32(data, cursor);
        cursor += sizeof(uint);
        if (stringLength > maximumStringSize || !IsRangeInBounds(cursor, stringLength, data.Length))
            return new(ModelPreviewBodyShape.Unknown, ModelPreviewCustomizationSlot.Unknown);

        var bodyType = Encoding.UTF8.GetString(data, cursor, (int)stringLength).TrimEnd('\0');
        var bodyShape = ModelPreviewBodyShapeParser.Parse(bodyType);
        var slot = TryReadCustomizationSlot(data, cursor + (int)stringLength);
        return new(bodyShape, slot);
    }

    private static ModelPreviewCustomizationSlot TryReadCustomizationSlot(byte[] data, int startOffset)
    {
        const string slotPrefix = "HelldiverCustomizationSlot_";
        const int maximumScanSize = 4096;
        if (startOffset < 0 || startOffset >= data.Length)
            return ModelPreviewCustomizationSlot.Unknown;

        var scanSize = Math.Min(maximumScanSize, data.Length - startOffset);
        var text = Encoding.UTF8.GetString(data, startOffset, scanSize);
        var prefixIndex = text.IndexOf(slotPrefix, StringComparison.OrdinalIgnoreCase);
        if (prefixIndex < 0)
            return ModelPreviewCustomizationSlot.Unknown;

        var endIndex = text.IndexOf('\0', prefixIndex);
        var slotText = endIndex >= 0
            ? text[prefixIndex..endIndex]
            : text[prefixIndex..];
        return ModelPreviewBodyShapeParser.ParseSlot(slotText);
    }

    /// <summary>
    /// Reads the Unit material and MeshInfo tables. Offsets are validated against the
    /// resource buffer at every stage because a number of mods contain partial Units.
    /// </summary>
    internal static IReadOnlyDictionary<int, IReadOnlyList<ModelPreviewMaterialSection>> TryReadUnitMaterialSections(
        byte[] data,
        IReadOnlyDictionary<ulong, ModelPreviewMaterialTextures> materialTextures)
    {
        const int unitMeshInfoOffset = 0x64;
        const int unitMaterialsOffset = 0x70;
        const int meshInfoSize = 128;
        const int meshInfoTransformIndexOffset = 48;
        const int meshInfoLodIndexOffset = 56;
        const int meshInfoStreamIndexOffset = 60;
        const int meshInfoMaterialCountOffset = 104;
        const int meshInfoMaterialOffset = 108;
        const int meshInfoSectionCountOffset = 120;
        const int meshInfoSectionsOffset = 124;
        const int meshSectionSize = 24;
        const int meshSectionMaterialIndexOffset = 0;
        const int meshSectionVertexOffset = 4;
        const int meshSectionVertexCountOffset = 8;
        const int meshSectionIndexOffset = 12;
        const int meshSectionIndexCountOffset = 16;

        if (data.Length < unitMaterialsOffset + sizeof(uint))
            return new Dictionary<int, IReadOnlyList<ModelPreviewMaterialSection>>();

        var meshInfoOffset = ReadInt32(data, unitMeshInfoOffset);
        var materialsOffset = ReadInt32(data, unitMaterialsOffset);
        if (!IsRangeInBounds(meshInfoOffset, sizeof(uint), data.Length) ||
            !IsRangeInBounds(materialsOffset, sizeof(uint), data.Length))
            return new Dictionary<int, IReadOnlyList<ModelPreviewMaterialSection>>();

        var materialCount = ReadInt32(data, materialsOffset);
        if (materialCount < 0 || materialCount > 4096 ||
            !IsRangeInBounds(materialsOffset + sizeof(uint), materialCount * sizeof(uint), data.Length) ||
            !IsRangeInBounds(materialsOffset + sizeof(uint) + materialCount * sizeof(uint), materialCount * sizeof(ulong), data.Length))
            return new Dictionary<int, IReadOnlyList<ModelPreviewMaterialSection>>();

        var materialBySlot = new Dictionary<uint, ulong>();
        for (var index = 0; index < materialCount; index++)
        {
            var slot = ReadUInt32(data, materialsOffset + sizeof(uint) + index * sizeof(uint));
            var materialId = ReadUInt64(data, materialsOffset + sizeof(uint) + materialCount * sizeof(uint) + index * sizeof(ulong));
            materialBySlot.TryAdd(slot, materialId);
        }

        var meshCount = ReadInt32(data, meshInfoOffset);
        var offsetsStart = meshInfoOffset + sizeof(uint);
        if (meshCount < 0 || meshCount > 4096 ||
            !IsRangeInBounds(offsetsStart, meshCount * sizeof(uint) * 2L, data.Length))
            return new Dictionary<int, IReadOnlyList<ModelPreviewMaterialSection>>();

        var transforms = TryReadUnitTransforms(data);
        // 原版 Unit 用 LOD 分组（hash thin("lod")）标注可见网格的各档细节；只保留每组最高
        // 细节档，既避免同网格多档重叠，也排除阴影/碰撞体等非可见分组与未入组网格。
        // 无可见 LOD 分组（含模组导入的 Unit）时保留全部网格。
        var preferredLodMeshIndices = TryReadPreferredLodMeshIndices(data, meshCount);

        var sectionsByStream = new Dictionary<int, List<ModelPreviewMaterialSection>>();
        for (var meshIndex = 0; meshIndex < meshCount; meshIndex++)
        {
            if (preferredLodMeshIndices is not null && !preferredLodMeshIndices.Contains(meshIndex))
                continue;
            var relativeOffset = ReadInt32(data, offsetsStart + meshIndex * sizeof(uint));
            var meshOffset = meshInfoOffset + relativeOffset;
            if (relativeOffset < 0 || !IsRangeInBounds(meshOffset, meshInfoSize, data.Length))
                continue;

            var streamIndex = ReadInt32(data, meshOffset + meshInfoStreamIndexOffset);
            // 偏移 56 是 SkeletonMapIdx（骨骼调色板索引），不是 LOD 索引；仅用于蒙皮 palette。
            var lodIndex = ReadInt32(data, meshOffset + meshInfoLodIndexOffset);
            var transformIndex = ReadInt32(data, meshOffset + meshInfoTransformIndexOffset);
            var meshMaterialCount = ReadInt32(data, meshOffset + meshInfoMaterialCountOffset);
            var meshMaterialRelativeOffset = ReadInt32(data, meshOffset + meshInfoMaterialOffset);
            var sectionCount = ReadInt32(data, meshOffset + meshInfoSectionCountOffset);
            var sectionsRelativeOffset = ReadInt32(data, meshOffset + meshInfoSectionsOffset);
            var meshMaterialOffset = (long)meshOffset + meshMaterialRelativeOffset;
            var sectionsOffset = (long)meshOffset + sectionsRelativeOffset;
            if (streamIndex < 0 || meshMaterialCount < 0 || meshMaterialCount > 4096 || sectionCount < 0 || sectionCount > 4096 ||
                meshMaterialRelativeOffset < 0 || sectionsRelativeOffset < 0 ||
                !IsRangeInBounds(meshMaterialOffset, meshMaterialCount * sizeof(uint), data.Length) ||
                !IsRangeInBounds(sectionsOffset, sectionCount * meshSectionSize, data.Length))
                continue;

            if (!sectionsByStream.ContainsKey(streamIndex))
                sectionsByStream.Add(streamIndex, []);

            var transform = transformIndex >= 0 && transformIndex < transforms.Count
                ? transforms[transformIndex]
                : ModelPreviewTransform.Identity;
            var rawSections = new List<(int SectionIndex, int MaterialIndex, uint Slot, uint VertexOffset, uint VertexCount, uint IndexOffset, uint IndexCount)>();
            for (var sectionIndex = 0; sectionIndex < sectionCount; sectionIndex++)
            {
                var sectionOffset = checked((int)(sectionsOffset + sectionIndex * meshSectionSize));
                var materialIndex = ReadInt32(data, sectionOffset + meshSectionMaterialIndexOffset);
                if (materialIndex < 0 || materialIndex >= meshMaterialCount)
                    continue;

                var slot = ReadUInt32(data, checked((int)(meshMaterialOffset + materialIndex * sizeof(uint))));
                rawSections.Add((
                    sectionIndex,
                    materialIndex,
                    slot,
                    ReadUInt32(data, sectionOffset + meshSectionVertexOffset),
                    ReadUInt32(data, sectionOffset + meshSectionVertexCountOffset),
                    ReadUInt32(data, sectionOffset + meshSectionIndexOffset),
                    ReadUInt32(data, sectionOffset + meshSectionIndexCountOffset)));
            }

            if (rawSections.Count == 0)
                continue;

            // HD2SDK identifies a culling body when every section falls back to
            // StingrayDefaultMaterial. A slot present in the Unit material table is an
            // explicit material even when that material resource is supplied by the base
            // game rather than this mod's selected patches.
            var isCullingBody = rawSections.All(section => !materialBySlot.ContainsKey(section.Slot));
            foreach (var rawSection in rawSections)
            {
                IReadOnlyList<ulong> textureIds = [];
                ulong? colorTextureId = null;
                ModelPreviewMaterialTextureSet? materialTextureSet = null;
                ulong? materialIdForSection = null;
                var renderClass = ModelPreviewMaterialRenderClass.Opaque;
                if (materialBySlot.TryGetValue(rawSection.Slot, out var materialId) &&
                    materialTextures.TryGetValue(materialId, out var resolvedTextures))
                {
                    textureIds = resolvedTextures.TextureIds;
                    colorTextureId = resolvedTextures.ColorTextureId;
                    materialTextureSet = resolvedTextures.ToTextureSet();
                    materialIdForSection = materialId;
                    renderClass = ModelPreviewMaterialClassifier.Classify(resolvedTextures.ParentMaterialId, materialTextureSet);
                }

                var sections = sectionsByStream[streamIndex];

                sections.Add(new ModelPreviewMaterialSection(
                    meshIndex,
                    rawSection.SectionIndex,
                    rawSection.VertexOffset,
                    rawSection.VertexCount,
                    rawSection.IndexOffset,
                    rawSection.IndexCount,
                    textureIds,
                    colorTextureId,
                    isCullingBody,
                    transform,
                    materialTextureSet,
                    materialIdForSection,
                    lodIndex,
                    rawSection.MaterialIndex,
                    transformIndex,
                    renderClass));
            }
        }

        return sectionsByStream.ToDictionary(
            static pair => pair.Key,
            static pair => (IReadOnlyList<ModelPreviewMaterialSection>)pair.Value);
    }

    /// <summary>
    /// 读取原版 Unit 的 LOD 分组：只接受 hash 为 murmur64("lod")（高 32 位）的可见分组，
    /// 每组取距离区间最高细节档（Max 最大，其次 Min 最大）的网格索引并集；阴影等分组与
    /// 未入组网格（碰撞体、包围盒）都不在返回集合内。找不到可见分组时返回 null。
    /// </summary>
    private static HashSet<int>? TryReadPreferredLodMeshIndices(byte[] data, int meshCount)
    {
        const int lodGroupListOffset = 0x30;
        const uint lodGroupHash = 0x0C5BC110;
        if (data.Length < lodGroupListOffset + sizeof(int)) return null;
        var listOffset = ReadInt32(data, lodGroupListOffset);
        if (!IsRangeInBounds(listOffset, sizeof(int), data.Length)) return null;
        var groupCount = ReadInt32(data, listOffset);
        if (groupCount <= 0 || groupCount > 1024 ||
            !IsRangeInBounds((long)listOffset + sizeof(int), (long)groupCount * sizeof(int), data.Length))
            return null;

        HashSet<int>? preferred = null;
        for (var groupIndex = 0; groupIndex < groupCount; groupIndex++)
        {
            var groupOffset = ReadInt32(data, listOffset + sizeof(int) + groupIndex * sizeof(int));
            if (groupOffset < 0) continue;
            var group = (long)listOffset + groupOffset;
            if (!IsRangeInBounds(group, 20, data.Length)) continue;
            // LODGroup.Header = {Unk00 u32, UnkHash ThinHash u32, Unk01 u32}，随后 footerCount、entryCount。
            if (ReadUInt32(data, checked((int)group) + 4) != lodGroupHash) continue;
            var footerCount = ReadInt32(data, checked((int)group) + 12);
            var entryCount = ReadInt32(data, checked((int)group) + 16);
            if (footerCount < 0 || footerCount > 1024 || entryCount <= 0 || entryCount > 4096) continue;
            var entryOffsetsStart = group + 20;
            var footerOffsetsStart = entryOffsetsStart + (long)entryCount * sizeof(int);
            if (!IsRangeInBounds(footerOffsetsStart, (long)footerCount * sizeof(int), data.Length)) continue;

            var bestMax = float.NegativeInfinity;
            var bestMin = float.NegativeInfinity;
            List<int>? bestMeshes = null;
            for (var entryIndex = 0; entryIndex < entryCount; entryIndex++)
            {
                var relativeOffset = ReadInt32(data,
                    checked((int)(entryOffsetsStart + entryIndex * sizeof(int))));
                if (relativeOffset < 0) continue;
                var entry = group + relativeOffset;
                if (!IsRangeInBounds(entry, 12, data.Length)) continue;
                var max = BitConverter.ToSingle(data, checked((int)entry));
                var min = BitConverter.ToSingle(data, checked((int)entry) + 4);
                var indexCount = ReadInt32(data, checked((int)entry) + 8);
                if (indexCount <= 0 || indexCount > 16_384 ||
                    !IsRangeInBounds(entry + 12, (long)indexCount * sizeof(int), data.Length))
                    continue;
                if (!float.IsFinite(max) || !float.IsFinite(min)) continue;
                if (bestMeshes is not null && (max < bestMax || (max == bestMax && min <= bestMin))) continue;

                var meshes = new List<int>(indexCount);
                for (var index = 0; index < indexCount; index++)
                {
                    var meshIndex = ReadInt32(data,
                        checked((int)(entry + 12 + index * sizeof(int))));
                    if ((uint)meshIndex < (uint)meshCount) meshes.Add(meshIndex);
                }
                if (meshes.Count == 0) continue;
                bestMax = max;
                bestMin = min;
                bestMeshes = meshes;
            }
            if (bestMeshes is null) continue;
            preferred ??= [];
            foreach (var meshIndex in bestMeshes) preferred.Add(meshIndex);
        }
        return preferred;
    }

    /// <summary>
    /// Material texture entries are stored as a parallel semantic-hash table followed
    /// by resource IDs. Keeping that pairing lets the preview choose the actual albedo
    /// input instead of guessing between same-sized normal, mask and color textures.
    /// </summary>
    internal static ModelPreviewMaterialTextures? TryReadMaterialTextures(
        byte[] data,
        IReadOnlySet<ulong>? availableTextureIds)
    {
        const int textureCountOffset = 0x40;
        const int textureTableOffset = 0x88;
        const uint baseColorMetalMapSemantic = 0x848BA63B;
        if (data.Length < textureTableOffset || (availableTextureIds is not null && availableTextureIds.Count == 0))
            return null;

        var textureCount = ReadInt32(data, textureCountOffset);
        if (textureCount <= 0 || textureCount > 4096)
            return null;

        // 父材质 ID 位于 0x18（布局依据见 CompatibilityResourceTransforms），标识材质
        // 所属着色器族，是预览器无法执行着色器程序时近似其效果的最强分类信号。
        var parentMaterialId = ReadUInt64(data, 0x18);

        var semanticBytes = (long)textureCount * sizeof(uint);
        var textureIdsOffset = (long)textureTableOffset + semanticBytes;
        if (!IsRangeInBounds(textureTableOffset, semanticBytes, data.Length) ||
            !IsRangeInBounds(textureIdsOffset, (long)textureCount * sizeof(ulong), data.Length))
            return null;

        var textureIds = new List<ulong>();
        var texturesByRole = new Dictionary<ModelPreviewTextureRole, List<ulong>>();
        var inputs = new List<ModelPreviewMaterialInput>();
        ulong? colorTextureId = null;
        var colorAlphaIsMetallic = false;
        for (var index = 0; index < textureCount; index++)
        {
            var semanticId = ReadUInt32(data, textureTableOffset + index * sizeof(uint));
            var textureId = ReadUInt64(data, checked((int)(textureIdsOffset + index * sizeof(ulong))));
            if (availableTextureIds is not null && !availableTextureIds.Contains(textureId))
                continue;

            textureIds.Add(textureId);
            var role = GetTextureRole(semanticId);
            inputs.Add(new ModelPreviewMaterialInput(semanticId, textureId, role));
            if (!texturesByRole.TryGetValue(role, out var roleIds))
                texturesByRole[role] = roleIds = [];
            roleIds.Add(textureId);
            // Iridescence 输入也是颜色贴图：它必须占据 ColorTextureId，保证既有消费者
            // （自动贴图选择、首选贴图解析）仍然把流光材质解析到正确的颜色输入。
            if (colorTextureId is null &&
                (role == ModelPreviewTextureRole.BaseColor || role == ModelPreviewTextureRole.Iridescence))
            {
                colorTextureId = textureId;
                // BaseColorMetalMap（见 GetTextureRole 同名项）= RGB 颜色 + A 金属度。
                colorAlphaIsMetallic = semanticId == baseColorMetalMapSemantic;
            }
        }

        // Mra 必须是专用的数据图（R 金属度、G 粗糙度、B 遮蔽）。同一张贴图若还被其他语义
        // 引用（例如同时作为法线或自定义语义输入），它就不是合法的 Mra 布局，按 Mra 采样
        // 只会得到错误的金属度与粗糙度（实测整模发银灰）。共用贴图的 Mra 绑定一律剔除，
        // 退回默认无金属/默认粗糙度；专用 Mra 不受影响。
        if (texturesByRole.TryGetValue(ModelPreviewTextureRole.MetallicRoughnessOcclusion, out var mraIds))
        {
            var sharedMraIds = mraIds
                .Where(mraId => inputs.Any(input =>
                    input.TextureId == mraId &&
                    input.Role != ModelPreviewTextureRole.MetallicRoughnessOcclusion))
                .ToHashSet();
            if (sharedMraIds.Count > 0)
            {
                var remainingMra = mraIds.Where(id => !sharedMraIds.Contains(id)).ToList();
                if (remainingMra.Count > 0)
                    texturesByRole[ModelPreviewTextureRole.MetallicRoughnessOcclusion] = remainingMra;
                else
                    texturesByRole.Remove(ModelPreviewTextureRole.MetallicRoughnessOcclusion);
                for (var index = 0; index < inputs.Count; index++)
                {
                    if (inputs[index].Role == ModelPreviewTextureRole.MetallicRoughnessOcclusion &&
                        sharedMraIds.Contains(inputs[index].TextureId))
                        inputs[index] = inputs[index] with { Role = ModelPreviewTextureRole.Unknown };
                }
            }
        }

        return textureIds.Count > 0
            ? new ModelPreviewMaterialTextures(
                textureIds,
                colorTextureId,
                texturesByRole.ToDictionary(
                    static pair => pair.Key,
                    static pair => (IReadOnlyList<ulong>)pair.Value),
                inputs,
                parentMaterialId,
                colorAlphaIsMetallic)
            : null;
    }

    private static ModelPreviewTextureRole GetTextureRole(uint semanticId) => semanticId switch
    {
        0xE67AC0C7 or // AlbedoEmissive (the common HD2 character material input)
        0xAC652E43 or // Albedo
        0xFAEE8CB2 or // AlbedoTex
        0x604318CD or // BaseColor
        0x608D8147 or // BaseColorEmissiveMap
        0x848BA63B or // BaseColorMetalMap
        0x3AA8B87E or // DiffuseMap
        // 名称取自 HD2SDK hashlists/texturetypes.txt。阵列贴图解码时取首层，
        // 作为该材质的可见颜色近似（AQ flowing / CE armorlut 等模板没有单张 Albedo）。
        0x1DB1694E or // AlbedoArray（AQ flowing）
        0xA17B45A8 or // CompositeArray（CE armorlut / AQ cutout_scope）
        0x0F5FF78D or // CustomizationCamoTilerArray（CE armorlut）
        0xBDC07044 => ModelPreviewTextureRole.BaseColor, // ReticleTexture（AQ reticle）
        // Common semantic hashes from the Stingray material tables. Unknown semantic
        // values stay Unknown so forward-compatible materials are still visible through
        // the first readable input rather than being misclassified as normal maps.
        0x7668E94B or 0xF5C97D31 or 0x2B33D35F or 0x5A3BC7C0 or
        0xCAED6CD6 or // Normal
        0x495C3189 or // NormalArray（AQ flowing）
        0x080B4D6F or // Normals（AQ reticle）
        0xDF3EE984 or // DetailNormal1
        0xE719DA57 or // DetailNormalLeather
        0x04FB61AD or // DetailNormalPorcelain
        0x736A0029 => ModelPreviewTextureRole.Normal, // WoundNormal
        // Nar（护甲/角色的主数据贴图，游戏本体 216 个材质里 137 个引用）与
        // NormalXyAoRoughMap 共用同一布局：R、G 是切线空间法线 xy，B 是 AO，A 是粗糙度。
        // 顺序依据 SDK 语义名词序即通道序，且实测分布一致（RG 均值 127 居中、B 高均值
        // 大变化=AO、A 低方差=粗糙度）。它的 A 绝不能当透明度用。
        0x4C567810 or // Nar
        0x1D57DCF3 => ModelPreviewTextureRole.NormalOcclusionRoughness, // NormalXyAoRoughMap
        // Mra：R 金属度、G 粗糙度、B 环境光遮蔽，与 Nar 的 B/A 分工一致但通道序不同，
        // 且与 glTF 的 ORM 约定相反；本体 5 个材质使用，多为旧版 Albedo+Normal+Mra 模板。
        // 0x85C8629F（ColorVariationMra）等变体仍按 Mask 处理，等实测后再单独拆。
        0x756F6FA6 => ModelPreviewTextureRole.MetallicRoughnessOcclusion, // Mra
        // NormalXyRoughnessOpacity（AQ 玻璃）：R、G 法线 xy、B 粗糙度、A 不透明度。
        // 实测 512² 样本与此一致：R/G 均值 127.5 低方差（法线居中）、B 均值 250.5 近乎恒定
        // （粗糙度）、A 从 0 到 255 全范围（印刷/镂空的不透明度）。玻璃材质常常只绑这一张
        // 贴图，所以它的 A 也是预览唯一可用的透明度来源。
        0xDAB4D0EE => ModelPreviewTextureRole.NormalRoughnessOpacity, // NormalXyRoughnessOpacity
        0xE97A4617 or 0x85C8629F or 0x204EB619 or 0xE6E80465 or 0xE58FF005 or
        0xCBDE381B or // OpacityClipMap
        0xC2048121 or // Mask（AQ flowing）
        0x7CA0D044 or // ClearcoatRoughnessAoSpec
        0x479FB1EF or // SclarFieldOpacity
        0xE7BD9019 or // SubsurfaceOpacity
        0xF8E31D7B or // WoundData
        0xA59F5E11 or // WoundDerivative
        0xD2F99D38 or // WeatheringSpecial
        0x6834AA9B or // WeatheringDirt
        0xA72CB013 or // BloodTiler
        0x30E2D136 or // BloodSplatterTiler
        0x37831285 or // BugSplatterTiler
        0x81D4C49D or // PatternLut
        0x7E662968 or // MaterialLut
        0x05A27DD5 or // PatternMasksArray
        0xB281E5F2 or // IdMasksArray
        0x89BBCEC2 or // LensCutoutTexture（CE scope / AQ cutout_scope）
        0x1C8C3930 or // LensOcclusionTexture（AQ reticle）
        0x55C87149 or // NoiseMap02（AQ translucent_flowing）
        0xFBEF0214 => ModelPreviewTextureRole.Mask, // NoiseMap01（AQ translucent_flowing）
        0x12A0F5C0 or 0x4DC19F08 or 0x3E6E30E7 or
        0xCA6F2CF1 or // EmissiveFStop10IntensityMap
        0x1C121028 => ModelPreviewTextureRole.Emissive, // LensEmissiveTexture（AQ reticle）
        // AlbedoIridescence（流光/油光材质的颜色输入）。RGB 仍是颜色贴图，因此继续参与
        // BaseColor 回退链并写入 ColorTextureId；单独的 Iridescence 角色让预览给这些
        // 材质叠加流光高光层（实测其 Alpha 承载流光强度：未开启流光的同款贴图 Alpha≈0，
        // 开启后为 255，见"油光材质"选项实测）。
        0xFF2C91CC => ModelPreviewTextureRole.Iridescence,
        // 未登记的自定义球面高光语义：实测 0x53747939、0x52ACFB58 的贴图是球面 MatCap
        // （中心高光、边缘衰减，部分带色调/星点），既不是颜色贴图也不是线性数据贴图，
        // 只用于按视图空间法线采样高光，不能进入颜色槽。
        0x53747939 or 0x52ACFB58 => ModelPreviewTextureRole.MatCap,
        // 保留 Unknown 的输入：EmissiveColor / IlluminateData 疑似调色或照明 LUT，
        // 直接当作自发光贴图叠加会让整块表面发亮；BaseData / DecalSheet / TextureMap02
        // 无法确认可见颜色作用（DecalSheet 若映射为颜色，会在 AQ cutout_scope 中抢先于
        // CompositeArray 被选中）；0x001FF6D4 在 SDK 两张哈希表中都没有名称。
        // 0x90B84A53 在角色材质里与 Nar 成对出现（本体 137 次），实测 R=G=B 统计完全相同，
        // 是灰度蒙版：一旦被当作颜色回退，表面会整体发灰，因此必须留在 Unknown。
        _ => ModelPreviewTextureRole.Unknown
    };

    private static IReadOnlyList<ModelPreviewTransform> TryReadUnitTransforms(byte[] data)
    {
        const int unitTransformInfoOffset = 0x34;
        const int transformInfoHeaderSize = 16;
        const int localTransformSize = 64;
        const int matrixSize = 64;

        if (data.Length < unitTransformInfoOffset + sizeof(uint))
            return [];

        var transformInfoOffset = ReadInt32(data, unitTransformInfoOffset);
        if (!IsRangeInBounds(transformInfoOffset, transformInfoHeaderSize, data.Length))
            return [];

        var transformCount = ReadInt32(data, transformInfoOffset);
        if (transformCount < 0 || transformCount > 65_536)
            return [];

        var matricesOffset = (long)transformInfoOffset + transformInfoHeaderSize + (long)transformCount * localTransformSize;
        if (!IsRangeInBounds(matricesOffset, (long)transformCount * matrixSize, data.Length))
            return [];

        var transforms = new ModelPreviewTransform[transformCount];
        for (var index = 0; index < transformCount; index++)
        {
            var offset = checked((int)(matricesOffset + index * matrixSize));
            var values = new float[16];
            var valid = true;
            for (var component = 0; component < values.Length; component++)
            {
                values[component] = BitConverter.ToSingle(data, offset + component * sizeof(float));
                valid &= float.IsFinite(values[component]);
            }

            transforms[index] = valid
                ? new ModelPreviewTransform(
                    values[0], values[4], values[8], values[12],
                    values[1], values[5], values[9], values[13],
                    values[2], values[6], values[10], values[14])
                : ModelPreviewTransform.Identity;
        }

        return transforms;
    }

    /// <summary>读取 Unit 资源的变换层级（骨骼名哈希 + 父索引 + 绑定矩阵）。
    /// 动画重定向需要游戏本体骨架作为源参考系，故开放为 internal 供
    /// GameUnitReferenceReader 复用；调用方须自行校验返回值非 null。</summary>
    internal static ModelPreviewUnitRig? TryReadUnitRig(byte[] data)
    {
        const int bonesReferenceOffset = 0x08;
        const int stateMachineReferenceOffset = 0x20;
        const int transformInfoPointerOffset = 0x34;
        const int boneInfoPointerOffset = 0x58;
        const int transformInfoHeaderSize = 16;
        const int localTransformSize = 64;
        const int matrixSize = 64;
        const int transformEntrySize = 4;

        if (data.Length < 0x68)
            return null;

        var transformInfoOffset = ReadInt32(data, transformInfoPointerOffset);
        if (!IsRangeInBounds(transformInfoOffset, transformInfoHeaderSize, data.Length))
            return null;

        var transformCount = ReadInt32(data, transformInfoOffset);
        if (transformCount <= 0 || transformCount > 4096)
            return null;

        var matricesOffset = (long)transformInfoOffset + transformInfoHeaderSize + (long)transformCount * localTransformSize;
        var entriesOffset = matricesOffset + (long)transformCount * matrixSize;
        var hashesOffset = entriesOffset + (long)transformCount * transformEntrySize;
        if (!IsRangeInBounds(matricesOffset, (long)transformCount * matrixSize, data.Length) ||
            !IsRangeInBounds(entriesOffset, (long)transformCount * transformEntrySize, data.Length) ||
            !IsRangeInBounds(hashesOffset, (long)transformCount * sizeof(uint), data.Length))
        {
            return null;
        }

        var bones = new ModelPreviewSkeletonBone[transformCount];
        for (var index = 0; index < transformCount; index++)
        {
            var matrixOffset = checked((int)(matricesOffset + index * matrixSize));
            var matrix = new Matrix4x4(
                BitConverter.ToSingle(data, matrixOffset),
                BitConverter.ToSingle(data, matrixOffset + 4),
                BitConverter.ToSingle(data, matrixOffset + 8),
                BitConverter.ToSingle(data, matrixOffset + 12),
                BitConverter.ToSingle(data, matrixOffset + 16),
                BitConverter.ToSingle(data, matrixOffset + 20),
                BitConverter.ToSingle(data, matrixOffset + 24),
                BitConverter.ToSingle(data, matrixOffset + 28),
                BitConverter.ToSingle(data, matrixOffset + 32),
                BitConverter.ToSingle(data, matrixOffset + 36),
                BitConverter.ToSingle(data, matrixOffset + 40),
                BitConverter.ToSingle(data, matrixOffset + 44),
                BitConverter.ToSingle(data, matrixOffset + 48),
                BitConverter.ToSingle(data, matrixOffset + 52),
                BitConverter.ToSingle(data, matrixOffset + 56),
                BitConverter.ToSingle(data, matrixOffset + 60));
            if (!IsFinite(matrix))
                return null;

            var entryOffset = checked((int)(entriesOffset + index * transformEntrySize));
            var parent = MemoryMarshal.Read<ushort>(data.AsSpan(entryOffset + sizeof(ushort), sizeof(ushort)));
            var parentIndex = parent < transformCount && parent != index ? parent : -1;
            var nameHash = ReadUInt32(data, checked((int)(hashesOffset + index * sizeof(uint))));
            bones[index] = new ModelPreviewSkeletonBone(parentIndex, nameHash, matrix);
        }

        var palettes = TryReadUnitBonePalettes(data, transformCount, boneInfoPointerOffset);
        // palettes 为空不再丢弃整个骨架：骨骼层级对动画重定向（源参考系）和刚性
        // 挂接件（MeshInfo transformIndex → 挂接骨骼）仍然有效，只是逐顶点蒙皮
        // 的调色板索引解析不可用。

        return new ModelPreviewUnitRig
        {
            Skeleton = new ModelPreviewSkeleton
            {
                BonesId = ReadUInt64(data, bonesReferenceOffset),
                StateMachineId = ReadUInt64(data, stateMachineReferenceOffset),
                Bones = bones
            },
            Palettes = palettes
        };
    }

    private static IReadOnlyList<ModelPreviewBonePalette> TryReadUnitBonePalettes(
        byte[] data,
        int transformCount,
        int boneInfoPointerOffset)
    {
        var boneInfoOffset = ReadInt32(data, boneInfoPointerOffset);
        if (!IsRangeInBounds(boneInfoOffset, sizeof(uint), data.Length))
            return [];

        var paletteCount = ReadInt32(data, boneInfoOffset);
        var paletteOffsetsStart = (long)boneInfoOffset + sizeof(uint);
        if (paletteCount <= 0 || paletteCount > 256 ||
            !IsRangeInBounds(paletteOffsetsStart, (long)paletteCount * sizeof(uint), data.Length))
        {
            return [];
        }

        var palettes = new ModelPreviewBonePalette[paletteCount];
        for (var paletteIndex = 0; paletteIndex < paletteCount; paletteIndex++)
        {
            var relativeOffset = ReadUInt32(data, checked((int)(paletteOffsetsStart + paletteIndex * sizeof(uint))));
            var paletteOffset = (long)boneInfoOffset + relativeOffset;
            if (!IsRangeInBounds(paletteOffset, 16, data.Length))
                return [];

            var boneCount = ReadInt32(data, checked((int)paletteOffset));
            var realIndicesRelativeOffset = ReadUInt32(data, checked((int)paletteOffset + 8));
            var remapsRelativeOffset = ReadUInt32(data, checked((int)paletteOffset + 12));
            if (boneCount <= 0 || boneCount > transformCount)
                return [];

            var realIndicesOffset = paletteOffset + realIndicesRelativeOffset;
            if (!IsRangeInBounds(realIndicesOffset, (long)boneCount * sizeof(uint), data.Length))
                return [];

            var transformIndices = new int[boneCount];
            for (var index = 0; index < boneCount; index++)
            {
                var transformIndex = ReadUInt32(data, checked((int)(realIndicesOffset + index * sizeof(uint))));
                transformIndices[index] = transformIndex < transformCount ? (int)transformIndex : -1;
            }

            var remapsOffset = paletteOffset + remapsRelativeOffset;
            if (!IsRangeInBounds(remapsOffset, sizeof(uint), data.Length))
                return [];

            var remapCount = ReadInt32(data, checked((int)remapsOffset));
            var remapHeadersOffset = remapsOffset + sizeof(uint);
            if (remapCount <= 0 || remapCount > 4096 ||
                !IsRangeInBounds(remapHeadersOffset, (long)remapCount * 8, data.Length))
            {
                return [];
            }

            var remaps = new IReadOnlyList<int>[remapCount];
            for (var remapIndex = 0; remapIndex < remapCount; remapIndex++)
            {
                var headerOffset = checked((int)(remapHeadersOffset + remapIndex * 8));
                var relativeRemapOffset = ReadUInt32(data, headerOffset);
                var remapBoneCount = ReadInt32(data, headerOffset + sizeof(uint));
                var remapOffset = remapsOffset + relativeRemapOffset;
                if (remapBoneCount < 0 || remapBoneCount > 4096 ||
                    !IsRangeInBounds(remapOffset, (long)remapBoneCount * sizeof(uint), data.Length))
                {
                    return [];
                }

                var remap = new int[remapBoneCount];
                for (var index = 0; index < remap.Length; index++)
                {
                    var realIndex = ReadUInt32(data, checked((int)(remapOffset + index * sizeof(uint))));
                    remap[index] = realIndex < boneCount ? (int)realIndex : -1;
                }
                remaps[remapIndex] = remap;
            }

            palettes[paletteIndex] = new ModelPreviewBonePalette
            {
                TransformIndices = transformIndices,
                Remaps = remaps
            };
        }

        return palettes;
    }

    private static bool IsFinite(Matrix4x4 value) =>
        float.IsFinite(value.M11) && float.IsFinite(value.M12) && float.IsFinite(value.M13) && float.IsFinite(value.M14) &&
        float.IsFinite(value.M21) && float.IsFinite(value.M22) && float.IsFinite(value.M23) && float.IsFinite(value.M24) &&
        float.IsFinite(value.M31) && float.IsFinite(value.M32) && float.IsFinite(value.M33) && float.IsFinite(value.M34) &&
        float.IsFinite(value.M41) && float.IsFinite(value.M42) && float.IsFinite(value.M43) && float.IsFinite(value.M44);

    private static async Task<byte[]?> ReadMainResourceAsync(
        DirectoryInfo modDirectory,
        PatchTocInspectionItem entry,
        CancellationToken cancellationToken,
        DirectoryInfo? referenceRoot = null)
    {
        if (entry.MainSize == 0 || entry.MainSize > MaxReferenceScanBytes)
            return null;

        if (!File.Exists(entry.PatchPath))
            return null;

        await using var stream = OpenRead(modDirectory, new FileInfo(entry.PatchPath), referenceRoot);
        if (!IsRangeInBounds(entry.MainOffset, entry.MainSize, stream.Length))
            return null;

        var data = new byte[(int)entry.MainSize];
        return await ReadAtAsync(stream, (long)entry.MainOffset, data, cancellationToken) ? data : null;
    }

    private static async Task<IReadOnlySet<ulong>> FindPureBlackBaseColorTextureIdsAsync(
        DirectoryInfo modDirectory,
        IReadOnlyList<TextureInspectionItem> textures,
        IEnumerable<ModelPreviewMaterialLayout> materialLayouts,
        CancellationToken cancellationToken,
        DirectoryInfo? referenceRoot = null)
    {
        var referencedColorTextureIds = materialLayouts
            .SelectMany(static layout => layout.SectionsByStream.Values)
            .SelectMany(static sections => sections)
            .Select(static section => section.ColorTextureId)
            .Where(static textureId => textureId.HasValue)
            .Select(static textureId => textureId!.Value)
            .ToHashSet();
        if (referencedColorTextureIds.Count == 0)
            return new HashSet<ulong>();

        var candidates = textures
            .Where(texture => referencedColorTextureIds.Contains(texture.TextureId) &&
                texture.PayloadKind == "DDS" &&
                DxgiTextureFormats.FromDxgiFormat(texture.DxgiFormat) is not
                    (PreviewTextureFormat.Unknown or PreviewTextureFormat.Bc6h))
            .GroupBy(static texture => texture.TextureId)
            .Select(static group => group.First())
            .ToArray();
        var pureBlackIds = new System.Collections.Concurrent.ConcurrentDictionary<ulong, byte>();
        await Parallel.ForEachAsync(
            candidates,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 2,
                CancellationToken = cancellationToken
            },
            async (texture, token) =>
            {
                if (await IsPureBlackPlaceholderAsync(modDirectory, texture, token, referenceRoot))
                    pureBlackIds.TryAdd(texture.TextureId, 0);
            });
        return pureBlackIds.Keys.ToHashSet();
    }

    private static async Task<bool> IsPureBlackPlaceholderAsync(
        DirectoryInfo modDirectory,
        TextureInspectionItem texture,
        CancellationToken cancellationToken,
        DirectoryInfo? referenceRoot = null)
    {
        // 直接解码低分辨率 mip 做像素判定，不按压缩块字节模式预筛：导出工具重编码的
        // 纯黑占位图块间存在量化微差（实测夏安原皮模组的 BC7 黑块仅"近似相同"且
        // alpha 254），块一致性检查会漏判。解码确认同时保证真实人脸/身体贴图永远不会
        // 仅凭压缩头部被剔除。
        var preview = await PreviewTextureCoreAsync(modDirectory, texture, 65_536, cancellationToken, referenceRoot);
        return preview?.BgraPixels is { } pixels && ModelPreviewMaterialVariantSelector.IsOpaqueBgraPureBlack(pixels);
    }

    private static IReadOnlyList<ulong> ScanResourceIds(byte[] data, IReadOnlySet<ulong> ids)
    {
        if (data.Length < sizeof(ulong) || ids.Count == 0)
            return [];

        // 16 位低位前筛表：绝大多数偏移不可能是候选 ID（首个 16 位就对不上），
        // 只有前筛命中才读完整 8 字节并查哈希集合。扫描仍逐字节步进，
        // 未对齐引用不会被跳过，语义与直接全量扫描一致。
        var prefilter = new bool[65536];
        foreach (var id in ids)
            prefilter[(ushort)id] = true;

        var matches = new HashSet<ulong>();
        var span = data;
        for (var offset = 0; offset <= span.Length - sizeof(ulong); offset++)
        {
            if (!prefilter[span[offset] | (span[offset + 1] << 8)])
                continue;
            var value = BinaryPrimitives.ReadUInt64LittleEndian(span.AsSpan(offset, sizeof(ulong)));
            if (ids.Contains(value))
                matches.Add(value);
        }

        return matches.ToArray();
    }

    private static async Task ReadUnitGpuStreamsAsync(
        Stream patchStream, Stream? gpuStream, string patchFile, int tocEntryIndex, ulong unitId,
        ulong mainOffset, uint mainSize, ulong gpuOffset, uint gpuSize, List<GpuStreamInspectionItem> output,
        ModelPreviewResult? modelPreview = null,
        ModelPreviewMaterialLayout? materialLayout = null,
        CancellationToken cancellationToken = default,
        bool forceDecodeOversizedStreams = false)
    {
        if (mainSize < 0x68)
            return;

        var unitHeader = new byte[0x68];
        if (!await ReadAtAsync(patchStream, (long)mainOffset, unitHeader, cancellationToken))
            return;

        var version = MemoryMarshal.Read<uint>(unitHeader.AsSpan(0x2C, 4));
        if (version is not (OriginalUnitVersion or LegacyVerifiedUnitVersion or CurrentVerifiedUnitVersion))
            return;

        var usesLegacyVertexFormats = version != CurrentVerifiedUnitVersion;

        var listOffset = MemoryMarshal.Read<int>(unitHeader.AsSpan(0x5C, 4));
        if (listOffset <= 0 || (long)listOffset + 4 > mainSize)
            return;

        var countBuffer = new byte[4];
        if (!await ReadAtAsync(patchStream, (long)mainOffset + listOffset, countBuffer, cancellationToken))
            return;

        var count = MemoryMarshal.Read<int>(countBuffer);
        if (count < 0 || count > 100 || (long)listOffset + 8L + count * 8L > mainSize)
            return;

        var offsets = new byte[count * 4];
        if (offsets.Length > 0 && !await ReadAtAsync(patchStream, (long)mainOffset + listOffset + 4, offsets, cancellationToken))
            return;

        var streamInfo = new byte[StreamInfoSize];
        for (var streamIndex = 0; streamIndex < count; streamIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativeOffset = MemoryMarshal.Read<int>(offsets.AsSpan(streamIndex * 4, 4));
            var streamStart = (long)listOffset + relativeOffset;
            if (relativeOffset < 0 || streamStart < 0 || streamStart + StreamInfoSize > mainSize ||
                !await ReadAtAsync(patchStream, (long)mainOffset + streamStart, streamInfo, cancellationToken))
                continue;

            var componentCount = MemoryMarshal.Read<ulong>(streamInfo.AsSpan(0x148, 8));
            if (componentCount > 16)
                continue;

            var components = new List<(uint Type, uint Format, int Offset)>();
            var componentText = modelPreview is null ? new StringBuilder() : null;
            var componentOffset = 0;
            var canSample = true;
            for (var componentIndex = 0; componentIndex < (int)componentCount; componentIndex++)
            {
                var baseOffset = 0x08 + componentIndex * 20;
                var type = MemoryMarshal.Read<uint>(streamInfo.AsSpan(baseOffset, 4));
                var format = MemoryMarshal.Read<uint>(streamInfo.AsSpan(baseOffset + 4, 4));
                if (componentText is not null)
                {
                    if (componentText.Length > 0)
                        componentText.Append(" | ");
                    componentText.Append(GetComponentName(type)).Append('[').Append(componentIndex).Append("]: ").Append(GetFormatName(format));
                }
                if (!TryGetFormatSize(format, usesLegacyVertexFormats, out var size))
                {
                    // Some base-game streams keep an optional semantic (most commonly
                    // BoneWeight) with format 0 and no bytes in the interleaved vertex.
                    // It must not make otherwise decodable position data disappear.
                    if (format != 0)
                        canSample = false;
                    continue;
                }
                components.Add((type, format, componentOffset));
                componentOffset += size;
            }

            var vertexCount = MemoryMarshal.Read<uint>(streamInfo.AsSpan(0x160, 4));
            var vertexStride = MemoryMarshal.Read<uint>(streamInfo.AsSpan(0x164, 4));
            var indexCount = MemoryMarshal.Read<uint>(streamInfo.AsSpan(0x188, 4));
            var indexType = MemoryMarshal.Read<uint>(streamInfo.AsSpan(0x18C, 4));
            var vertexOffset = MemoryMarshal.Read<uint>(streamInfo.AsSpan(0x1A0, 4));
            var vertexSize = MemoryMarshal.Read<uint>(streamInfo.AsSpan(0x1A4, 4));
            var indexOffset = MemoryMarshal.Read<uint>(streamInfo.AsSpan(0x1A8, 4));
            var indexSize = MemoryMarshal.Read<uint>(streamInfo.AsSpan(0x1AC, 4));

            if (modelPreview is null)
            {
                var vertexSample = await ReadVertexSampleAsync(
                    gpuStream, gpuOffset, gpuSize, vertexOffset, vertexCount, vertexStride, components, canSample, cancellationToken);
                output.Add(new GpuStreamInspectionItem
                {
                    PatchFile = patchFile,
                    TocEntryIndex = tocEntryIndex,
                    UnitId = unitId,
                    UnitVersion = version,
                    StreamIndex = streamIndex,
                    VertexCount = vertexCount,
                    VertexStride = vertexStride,
                    IndexCount = indexCount,
                    IndexFormat = indexType switch { 0 => "uint16", 1 => "uint32", _ => $"unknown ({indexType})" },
                    Components = componentText!.Length == 0 ? "-" : componentText.ToString(),
                    VertexBuffer = $"0x{vertexOffset:X} + {vertexSize:N0}",
                    IndexBuffer = $"0x{indexOffset:X} + {indexSize:N0}",
                    VertexSample = vertexSample
                });
            }

            if (modelPreview is not null && vertexCount > 0 && indexCount > 0)
            {
                IReadOnlyList<ModelPreviewMaterialSection> configuredSections = [];
                var hasConfiguredSections = false;
                if (materialLayout is not null &&
                    materialLayout.SectionsByStream.TryGetValue(streamIndex, out var sectionsForStream) &&
                    sectionsForStream is not null)
                {
                    configuredSections = sectionsForStream;
                    hasConfiguredSections = true;
                }
                else if (materialLayout is not null && materialLayout.SectionsByStream.Count > 0)
                {
                    // 该 Unit 已按可见 LOD 配置好材质分段；未出现的流（阴影、碰撞等）不再走
                    // 整流通用解码，否则会把被 LOD 筛掉的网格重新带入预览。
                    continue;
                }
                if (hasConfiguredSections && configuredSections.Count == 0)
                    continue;

                if (modelPreview.IsAtCapacity)
                {
                    modelPreview.SkippedStreams++;
                    continue;
                }

                var sections = hasConfiguredSections
                    ? configuredSections
                    : [];
                if (sections.Count > 0)
                {
                    var addedSection = false;
                    foreach (var section in sections)
                    {
                        var sectionMesh = await ReadModelSectionMeshAsync(
                            gpuStream, gpuOffset, gpuSize, patchFile, unitId, streamIndex,
                            vertexCount, vertexStride, indexCount, indexType, vertexOffset, vertexSize,
                            indexOffset, indexSize, components, canSample,
                            materialLayout?.BodyShape ?? ModelPreviewBodyShape.Unknown,
                            materialLayout?.CustomizationSlot ?? ModelPreviewCustomizationSlot.Unknown,
                            materialLayout?.FallbackTextureIds ?? [], materialLayout?.FallbackColorTextureId,
                            materialLayout?.Rig, section, cancellationToken, forceDecodeOversizedStreams);
                        if (sectionMesh is null)
                            continue;

                        addedSection = true;
                        if (!modelPreview.TryAddMesh(sectionMesh))
                            modelPreview.SkippedStreams++;
                    }

                    if (!addedSection)
                        modelPreview.SkippedStreams++;
                    continue;
                }

                var mesh = await ReadModelMeshAsync(
                    gpuStream, gpuOffset, gpuSize, patchFile, unitId, streamIndex,
                    vertexCount, vertexStride, indexCount, indexType, vertexOffset, vertexSize,
                    indexOffset, indexSize, components, canSample,
                    materialLayout?.BodyShape ?? ModelPreviewBodyShape.Unknown,
                    materialLayout?.CustomizationSlot ?? ModelPreviewCustomizationSlot.Unknown,
                    materialLayout?.FallbackTextureIds ?? [], materialLayout?.FallbackColorTextureId, cancellationToken,
                    forceDecodeOversizedStreams);
                if (mesh is null)
                {
                    modelPreview.SkippedStreams++;
                    continue;
                }

                if (!modelPreview.TryAddMesh(mesh))
                    modelPreview.SkippedStreams++;
            }
        }
    }

    /// <summary>
    /// Decodes one MeshInfo section without materializing the complete backing stream.
    /// Large character assets commonly pack several LOD windows into one GPU stream;
    /// the SDK seeks directly to each Section's vertex and index windows.
    /// </summary>
    private static async Task<ModelPreviewMesh?> ReadModelSectionMeshAsync(
        Stream? gpuStream,
        ulong gpuBaseOffset,
        uint gpuSize,
        string patchFile,
        ulong unitId,
        int streamIndex,
        uint streamVertexCount,
        uint vertexStride,
        uint streamIndexCount,
        uint indexType,
        uint vertexOffset,
        uint vertexSize,
        uint indexOffset,
        uint indexSize,
        IReadOnlyList<(uint Type, uint Format, int Offset)> components,
        bool canDecode,
        ModelPreviewBodyShape bodyShape,
        ModelPreviewCustomizationSlot customizationSlot,
        IReadOnlyList<ulong> fallbackTextureIds,
        ulong? fallbackColorTextureId,
        ModelPreviewUnitRig? rig,
        ModelPreviewMaterialSection section,
        CancellationToken cancellationToken,
        bool forceDecodeOversizedStreams = false)
    {
        var maxPreviewIndicesPerStream = forceDecodeOversizedStreams ? MaxForcedPreviewIndicesPerStream : MaxPreviewIndicesPerStream;
        var maxPreviewVerticesPerStream = forceDecodeOversizedStreams ? MaxForcedPreviewVerticesPerStream : MaxPreviewVerticesPerStream;
        var maxPreviewVertexBytes = forceDecodeOversizedStreams ? MaxForcedPreviewVertexBytes : MaxPreviewVertexBytes;
        if (!canDecode || gpuStream is null || vertexStride == 0 || vertexStride > 4096 || indexType is not (0 or 1) ||
            section.VertexOffset > streamVertexCount || section.VertexCount == 0 ||
            section.VertexCount > streamVertexCount - section.VertexOffset ||
            section.IndexOffset > streamIndexCount || section.IndexCount < 3 ||
            section.IndexCount > streamIndexCount - section.IndexOffset)
            return null;

        var position = components.FirstOrDefault(static component => component.Type == 0 && component.Format == 2);
        if (position.Format != 2)
            return null;

        var uv = components.FirstOrDefault(static component => component.Type == 4 && component.Format is 1 or 3 or 29 or 33);
        var boneIndex = components.FirstOrDefault(static component => component.Type == 6 && component.Format is 24 or 28);
        var boneWeight = components.FirstOrDefault(static component => component.Type == 7 && component.Format is 0 or 4 or 31 or 35);
        var palette = rig is not null && section.LodIndex >= 0 && section.LodIndex < rig.Palettes.Count
            ? rig.Palettes[section.LodIndex]
            : null;
        var canDecodeSkinning = palette is not null && boneIndex.Type == 6 && boneWeight.Type == 7;
        // 顶点流没有 BoneIndex/BoneWeight 组件的网格是刚性挂接件（弹挂、尾巴、徽章、
        // 袜子等）。MeshInfo 的 transformIndex 与骨骼层级共用同一张变换表，因此把整块
        // 网格蒙皮到挂接骨骼（权重 1）即可让它在动画中跟随骨骼运动；静态预览时蒙皮矩
        // 阵为恒等，渲染结果与旧的纯静态路径完全一致。
        var attachBoneIndex = -1;
        if (rig is not null &&
            section.TransformIndex >= 0 && section.TransformIndex < rig.Skeleton.Bones.Count)
        {
            attachBoneIndex = section.TransformIndex;
        }
        var indexElementSize = indexType == 0 ? 2u : 4u;
        var triangleIndexCount = section.IndexCount - section.IndexCount % 3;
        if (triangleIndexCount > maxPreviewIndicesPerStream)
            return null;

        var indexByteOffset = (long)section.IndexOffset * indexElementSize;
        var indexByteCount = (long)triangleIndexCount * indexElementSize;
        if (indexByteCount <= 0 || indexByteCount > int.MaxValue ||
            indexByteOffset > indexSize || indexByteCount > indexSize - indexByteOffset ||
            indexOffset > (ulong)long.MaxValue - (ulong)indexByteOffset ||
            !IsRangeInBounds(indexOffset + (ulong)indexByteOffset, (uint)indexByteCount, gpuSize) ||
            gpuBaseOffset > (ulong)long.MaxValue - indexOffset - (ulong)indexByteOffset)
            return null;

        var indexBytes = new byte[(int)indexByteCount];
        if (!await ReadAtAsync(gpuStream, (long)(gpuBaseOffset + indexOffset + (ulong)indexByteOffset), indexBytes, cancellationToken))
            return null;

        var rawIndices = new uint[triangleIndexCount];
        var minimumIndex = uint.MaxValue;
        var maximumIndex = 0u;
        for (var index = 0; index < rawIndices.Length; index++)
        {
            if ((index & 0x3FFF) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            var byteOffset = index * (int)indexElementSize;
            var value = indexType == 0
                ? MemoryMarshal.Read<ushort>(indexBytes.AsSpan(byteOffset, 2))
                : MemoryMarshal.Read<uint>(indexBytes.AsSpan(byteOffset, 4));
            rawIndices[index] = value;
            minimumIndex = Math.Min(minimumIndex, value);
            maximumIndex = Math.Max(maximumIndex, value);
        }

        // The common encoding is section-local, as documented by HD2SDK. Some older
        // exports retain stream-relative values, so recognize that unambiguously and
        // rebase only that window instead of discarding otherwise valid geometry.
        var indicesAreStreamRelative = minimumIndex >= section.VertexOffset &&
                                       maximumIndex - section.VertexOffset < section.VertexCount;
        var requiredVertexCount = indicesAreStreamRelative
            ? maximumIndex - section.VertexOffset + 1
            : maximumIndex + 1;
        if (requiredVertexCount == 0 || requiredVertexCount > maxPreviewVerticesPerStream ||
            requiredVertexCount > streamVertexCount - section.VertexOffset)
            return null;

        var vertexByteOffset = (long)section.VertexOffset * vertexStride;
        var vertexByteCount = (long)requiredVertexCount * vertexStride;
        if (vertexByteCount <= 0 || vertexByteCount > maxPreviewVertexBytes || vertexByteCount > int.MaxValue ||
            vertexByteOffset > vertexSize || vertexByteCount > vertexSize - vertexByteOffset ||
            vertexOffset > (ulong)long.MaxValue - (ulong)vertexByteOffset ||
            !IsRangeInBounds(vertexOffset + (ulong)vertexByteOffset, (uint)vertexByteCount, gpuSize) ||
            gpuBaseOffset > (ulong)long.MaxValue - vertexOffset - (ulong)vertexByteOffset)
            return null;

        var vertexBytes = new byte[(int)vertexByteCount];
        if (!await ReadAtAsync(gpuStream, (long)(gpuBaseOffset + vertexOffset + (ulong)vertexByteOffset), vertexBytes, cancellationToken))
            return null;

        var positions = new float[checked((int)requiredVertexCount * 3)];
        var textureCoordinates = uv.Format is 1 or 3 or 29 or 33
            ? new float[checked((int)requiredVertexCount * 2)]
            : null;
        var transformIndices = canDecodeSkinning || attachBoneIndex >= 0
            ? new int[checked((int)requiredVertexCount * ModelPreviewSkinningData.InfluencesPerVertex)]
            : null;
        var weights = canDecodeSkinning || attachBoneIndex >= 0
            ? new float[checked((int)requiredVertexCount * ModelPreviewSkinningData.InfluencesPerVertex)]
            : null;
        if (transformIndices is not null)
            Array.Fill(transformIndices, -1);
        var skinnedVertexCount = 0;
        var decodedWeights = canDecodeSkinning
            ? new float[ModelPreviewSkinningData.InfluencesPerVertex]
            : null;
        for (var vertexIndex = 0; vertexIndex < requiredVertexCount; vertexIndex++)
        {
            if ((vertexIndex & 0x3FFF) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            var sourceOffset = checked((int)vertexIndex * (int)vertexStride + position.Offset);
            var targetOffset = (int)vertexIndex * 3;
            var transformed = section.Transform.TransformPoint(
                BitConverter.ToSingle(vertexBytes, sourceOffset),
                BitConverter.ToSingle(vertexBytes, sourceOffset + 4),
                BitConverter.ToSingle(vertexBytes, sourceOffset + 8));
            if (!float.IsFinite(transformed.X) || !float.IsFinite(transformed.Y) || !float.IsFinite(transformed.Z))
                return null;
            positions[targetOffset] = transformed.X;
            positions[targetOffset + 1] = transformed.Y;
            positions[targetOffset + 2] = transformed.Z;

            if (textureCoordinates is not null)
            {
                var uvSourceOffset = checked((int)vertexIndex * (int)vertexStride + uv.Offset);
                var uvTargetOffset = (int)vertexIndex * 2;
                if (uv.Format is 1 or 3)
                {
                    textureCoordinates[uvTargetOffset] = BitConverter.ToSingle(vertexBytes, uvSourceOffset);
                    textureCoordinates[uvTargetOffset + 1] = BitConverter.ToSingle(vertexBytes, uvSourceOffset + 4);
                }
                else
                {
                    textureCoordinates[uvTargetOffset] = (float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(vertexBytes, uvSourceOffset));
                    textureCoordinates[uvTargetOffset + 1] = (float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(vertexBytes, uvSourceOffset + 2));
                }

                if (!float.IsFinite(textureCoordinates[uvTargetOffset]) || !float.IsFinite(textureCoordinates[uvTargetOffset + 1]))
                    textureCoordinates = null;
            }

            // canDecodeSkinning 而不是 palette 非空作为分支条件：顶点流缺 BoneIndex/
            // BoneWeight 组件时 palette 可能仍然非空，此时读到的"权重"只是位置字节，
            // 索引会被调色板全部拒绝，蒙皮静默丢弃。
            if (transformIndices is not null && weights is not null && canDecodeSkinning && palette is not null)
            {
                var vertexSourceOffset = checked((int)vertexIndex * (int)vertexStride);
                var influenceOffset = checked((int)vertexIndex * ModelPreviewSkinningData.InfluencesPerVertex);
                if (decodedWeights is null ||
                    !TryDecodeBoneWeights(vertexBytes, vertexSourceOffset + boneWeight.Offset, boneWeight.Format, decodedWeights))
                    continue;

                var weightTotal = 0f;
                for (var influence = 0; influence < ModelPreviewSkinningData.InfluencesPerVertex; influence++)
                {
                    var rawBoneIndex = vertexBytes[vertexSourceOffset + boneIndex.Offset + influence];
                    var weight = decodedWeights[influence];
                    if (weight <= 0 || !palette.TryResolve(section.MaterialIndex, rawBoneIndex, out var transformIndex))
                        continue;

                    transformIndices[influenceOffset + influence] = transformIndex;
                    weights[influenceOffset + influence] = weight;
                    weightTotal += weight;
                }

                if (weightTotal <= 0.00001f)
                    continue;

                for (var influence = 0; influence < ModelPreviewSkinningData.InfluencesPerVertex; influence++)
                    weights[influenceOffset + influence] /= weightTotal;
                skinnedVertexCount++;
            }
        }

        // 挂接兜底：顶点流没有蒙皮数据的刚性挂接件（弹挂、尾巴、徽章等），以及声明了
        // 骨骼组件但调色板全部拒绝的退化 sprite（导出工具补的空权重），整块网格跟随
        // MeshInfo 的挂接骨骼。静态预览时蒙皮矩阵为恒等，渲染结果与纯静态路径一致。
        if (skinnedVertexCount == 0 && attachBoneIndex >= 0 &&
            transformIndices is not null && weights is not null)
        {
            for (var vertexIndex = 0; vertexIndex < requiredVertexCount; vertexIndex++)
            {
                var influenceOffset = checked((int)vertexIndex * ModelPreviewSkinningData.InfluencesPerVertex);
                transformIndices[influenceOffset] = attachBoneIndex;
                weights[influenceOffset] = 1f;
            }
            skinnedVertexCount = (int)requiredVertexCount;
        }

        var triangleIndices = new int[rawIndices.Length];
        for (var index = 0; index < rawIndices.Length; index++)
        {
            var localIndex = indicesAreStreamRelative
                ? rawIndices[index] - section.VertexOffset
                : rawIndices[index];
            if (localIndex >= requiredVertexCount)
                return null;
            triangleIndices[index] = (int)localIndex;
        }

        // Section index windows often reference a sparse subset of a large shared
        // vertex range. Keep only referenced vertices before the global preview budget
        // is applied; otherwise a few accessory triangles can consume hundreds of
        // thousands of unused vertices and hide later character details.
        var compactGeometry = CompactReferencedSectionGeometry(
            positions,
            textureCoordinates,
            skinnedVertexCount > 0 ? transformIndices : null,
            skinnedVertexCount > 0 ? weights : null,
            triangleIndices);

        return new ModelPreviewMesh
        {
            PatchFile = patchFile,
            UnitId = unitId,
            StreamIndex = streamIndex,
            MeshInfoIndex = section.MeshInfoIndex,
            SourceVertexOffset = section.VertexOffset,
            SourceVertexCount = requiredVertexCount,
            SourceIndexOffset = section.IndexOffset,
            SourceIndexCount = triangleIndexCount,
            BodyShape = bodyShape,
            CustomizationSlot = customizationSlot,
            Positions = compactGeometry.Positions,
            Normals = BuildSmoothedNormals(compactGeometry.Positions, compactGeometry.TriangleIndices),
            TextureCoordinates = compactGeometry.TextureCoordinates,
            Skinning = compactGeometry.TransformIndices is not null && compactGeometry.Weights is not null && rig is not null
                ? new ModelPreviewSkinningData
                {
                    Skeleton = rig.Skeleton,
                    TransformIndices = compactGeometry.TransformIndices,
                    Weights = compactGeometry.Weights
                }
                : null,
            TriangleIndices = compactGeometry.TriangleIndices,
            TextureIds = section.TextureIds.Count > 0 ? section.TextureIds : fallbackTextureIds,
            ColorTextureId = section.ColorTextureId ?? fallbackColorTextureId,
            MaterialId = section.MaterialId,
            MaterialTextures = section.MaterialTextures ?? (fallbackTextureIds.Count == 0
                ? ModelPreviewMaterialTextureSet.Empty
                : new ModelPreviewMaterialTextureSet(
                    new Dictionary<ModelPreviewTextureRole, IReadOnlyList<ulong>>
                    {
                        [ModelPreviewTextureRole.Unknown] = fallbackTextureIds
                    },
                    fallbackTextureIds,
                    fallbackColorTextureId)),
            IsCullingBody = section.IsCullingBody,
            RenderClass = section.RenderClass
        };
    }

    private static CompactSectionGeometry CompactReferencedSectionGeometry(
        float[] positions,
        float[]? textureCoordinates,
        int[]? transformIndices,
        float[]? weights,
        int[] triangleIndices)
    {
        var sourceVertexCount = positions.Length / 3;
        var remap = new int[sourceVertexCount];
        Array.Fill(remap, -1);
        var compactPositions = new List<float>(Math.Min(positions.Length, triangleIndices.Length * 3));
        var compactCoordinates = textureCoordinates is { Length: > 0 }
            ? new List<float>(Math.Min(textureCoordinates.Length, triangleIndices.Length * 2))
            : null;
        var compactTransformIndices = transformIndices is { Length: > 0 }
            ? new List<int>(Math.Min(transformIndices.Length, triangleIndices.Length * ModelPreviewSkinningData.InfluencesPerVertex))
            : null;
        var compactWeights = weights is { Length: > 0 }
            ? new List<float>(Math.Min(weights.Length, triangleIndices.Length * ModelPreviewSkinningData.InfluencesPerVertex))
            : null;
        var compactIndices = new int[triangleIndices.Length];
        for (var index = 0; index < triangleIndices.Length; index++)
        {
            var sourceVertex = triangleIndices[index];
            if (sourceVertex < 0 || sourceVertex >= sourceVertexCount)
                throw new InvalidDataException("Section index is outside its decoded vertex range.");

            var targetVertex = remap[sourceVertex];
            if (targetVertex < 0)
            {
                targetVertex = compactPositions.Count / 3;
                remap[sourceVertex] = targetVertex;
                var positionOffset = sourceVertex * 3;
                compactPositions.Add(positions[positionOffset]);
                compactPositions.Add(positions[positionOffset + 1]);
                compactPositions.Add(positions[positionOffset + 2]);
                if (compactCoordinates is not null && textureCoordinates is { } sourceCoordinates)
                {
                    var coordinateOffset = sourceVertex * 2;
                    compactCoordinates.Add(sourceCoordinates[coordinateOffset]);
                    compactCoordinates.Add(sourceCoordinates[coordinateOffset + 1]);
                }
                if (compactTransformIndices is not null && compactWeights is not null &&
                    transformIndices is { } sourceTransformIndices && weights is { } sourceWeights)
                {
                    var influenceOffset = sourceVertex * ModelPreviewSkinningData.InfluencesPerVertex;
                    for (var influence = 0; influence < ModelPreviewSkinningData.InfluencesPerVertex; influence++)
                    {
                        compactTransformIndices.Add(sourceTransformIndices[influenceOffset + influence]);
                        compactWeights.Add(sourceWeights[influenceOffset + influence]);
                    }
                }
            }

            compactIndices[index] = targetVertex;
        }

        return new CompactSectionGeometry(
            compactPositions.ToArray(),
            compactCoordinates?.ToArray(),
            compactTransformIndices?.ToArray(),
            compactWeights?.ToArray(),
            compactIndices);
    }

    private static bool TryDecodeBoneWeights(
        byte[] vertexBytes,
        int offset,
        uint format,
        float[] weights)
    {
        Array.Clear(weights);
        switch (format)
        {
            case 0:
                var scalar = BitConverter.ToSingle(vertexBytes, offset);
                if (!float.IsFinite(scalar))
                    return false;
                weights[0] = Math.Clamp(scalar, 0f, 1f);
                return true;
            case 4:
                for (var index = 0; index < weights.Length; index++)
                    weights[index] = vertexBytes[offset + index] / 255f;
                return true;
            case 31:
            case 35:
                for (var index = 0; index < weights.Length; index++)
                {
                    var value = (float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(vertexBytes, offset + index * sizeof(ushort)));
                    if (!float.IsFinite(value))
                        return false;
                    weights[index] = Math.Clamp(value, 0f, 1f);
                }
                return true;
            default:
                return false;
        }
    }

    private static async Task<ModelPreviewMesh?> ReadModelMeshAsync(
        Stream? gpuStream,
        ulong gpuBaseOffset,
        uint gpuSize,
        string patchFile,
        ulong unitId,
        int streamIndex,
        uint vertexCount,
        uint vertexStride,
        uint indexCount,
        uint indexType,
        uint vertexOffset,
        uint vertexSize,
        uint indexOffset,
        uint indexSize,
        IReadOnlyList<(uint Type, uint Format, int Offset)> components,
        bool canDecode,
        ModelPreviewBodyShape bodyShape,
        ModelPreviewCustomizationSlot customizationSlot,
        IReadOnlyList<ulong> textureIds,
        ulong? colorTextureId,
        CancellationToken cancellationToken,
        bool forceDecodeOversizedStreams = false)
    {
        var maxPreviewVerticesPerStream = forceDecodeOversizedStreams ? MaxForcedPreviewVerticesPerStream : MaxPreviewVerticesPerStream;
        var maxPreviewIndicesPerStream = forceDecodeOversizedStreams ? MaxForcedPreviewIndicesPerStream : MaxPreviewIndicesPerStream;
        var maxPreviewVertexBytes = forceDecodeOversizedStreams ? MaxForcedPreviewVertexBytes : MaxPreviewVertexBytes;
        if (!canDecode || gpuStream is null ||
            vertexCount > maxPreviewVerticesPerStream || indexCount > maxPreviewIndicesPerStream ||
            vertexStride == 0 || vertexStride > 4096 ||
            indexType is not (0 or 1))
            return null;

        var position = components.FirstOrDefault(static component => component.Type == 0 && component.Format == 2);
        if (position.Format != 2)
            return null;

        var uv = components.FirstOrDefault(static component => component.Type == 4 && component.Format is 1 or 3 or 29 or 33);

        var indexElementSize = indexType == 0 ? 2u : 4u;
        var vertexByteCount = (long)vertexCount * vertexStride;
        var indexByteCount = (long)indexCount * indexElementSize;
        if (vertexByteCount <= 0 || vertexByteCount > maxPreviewVertexBytes ||
            indexByteCount <= 0 || indexByteCount > int.MaxValue ||
            vertexByteCount > vertexSize || indexByteCount != indexSize ||
            !IsRangeInBounds(vertexOffset, (uint)vertexByteCount, gpuSize) ||
            !IsRangeInBounds(indexOffset, (uint)indexByteCount, gpuSize) ||
            gpuBaseOffset > (ulong)long.MaxValue - vertexOffset ||
            gpuBaseOffset > (ulong)long.MaxValue - indexOffset)
            return null;

        var vertexBytes = new byte[(int)vertexByteCount];
        var indexBytes = new byte[(int)indexByteCount];
        if (!await ReadAtAsync(gpuStream, (long)(gpuBaseOffset + vertexOffset), vertexBytes, cancellationToken) ||
            !await ReadAtAsync(gpuStream, (long)(gpuBaseOffset + indexOffset), indexBytes, cancellationToken))
            return null;

        var positions = new float[checked((int)vertexCount * 3)];
        var textureCoordinates = uv.Format is 1 or 3 or 29 or 33
            ? new float[checked((int)vertexCount * 2)]
            : null;
        for (var vertexIndex = 0; vertexIndex < vertexCount; vertexIndex++)
        {
            if ((vertexIndex & 0x3FFF) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            var sourceOffset = checked((int)vertexIndex * (int)vertexStride + position.Offset);
            var targetOffset = vertexIndex * 3;
            var x = BitConverter.ToSingle(vertexBytes, sourceOffset);
            var y = BitConverter.ToSingle(vertexBytes, sourceOffset + 4);
            var z = BitConverter.ToSingle(vertexBytes, sourceOffset + 8);
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                return null;
            positions[targetOffset] = x;
            positions[targetOffset + 1] = y;
            positions[targetOffset + 2] = z;

            if (textureCoordinates is not null)
            {
                var uvSourceOffset = checked((int)vertexIndex * (int)vertexStride + uv.Offset);
                var uvTargetOffset = vertexIndex * 2;
                if (uv.Format is 1 or 3)
                {
                    textureCoordinates[uvTargetOffset] = BitConverter.ToSingle(vertexBytes, uvSourceOffset);
                    textureCoordinates[uvTargetOffset + 1] = BitConverter.ToSingle(vertexBytes, uvSourceOffset + 4);
                }
                else
                {
                    textureCoordinates[uvTargetOffset] = (float)BitConverter.UInt16BitsToHalf(
                        BitConverter.ToUInt16(vertexBytes, uvSourceOffset));
                    textureCoordinates[uvTargetOffset + 1] = (float)BitConverter.UInt16BitsToHalf(
                        BitConverter.ToUInt16(vertexBytes, uvSourceOffset + 2));
                }

                if (!float.IsFinite(textureCoordinates[uvTargetOffset]) ||
                    !float.IsFinite(textureCoordinates[uvTargetOffset + 1]))
                    textureCoordinates = null;
            }
        }

        var triangleIndexCount = (int)(indexCount / 3) * 3;
        var triangleIndices = new int[triangleIndexCount];
        for (var index = 0; index < triangleIndexCount; index++)
        {
            if ((index & 0x3FFF) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            var sourceOffset = index * (int)indexElementSize;
            var value = indexType == 0
                ? MemoryMarshal.Read<ushort>(indexBytes.AsSpan(sourceOffset, 2))
                : MemoryMarshal.Read<uint>(indexBytes.AsSpan(sourceOffset, 4));
            if (value >= vertexCount)
                return null;
            triangleIndices[index] = (int)value;
        }

        return triangleIndices.Length >= 3
            ? new ModelPreviewMesh
            {
                PatchFile = patchFile,
                UnitId = unitId,
                StreamIndex = streamIndex,
                BodyShape = bodyShape,
                CustomizationSlot = customizationSlot,
                Positions = positions,
                Normals = BuildSmoothedNormals(positions, triangleIndices),
                TextureCoordinates = textureCoordinates,
                TriangleIndices = triangleIndices,
                TextureIds = textureIds,
                ColorTextureId = colorTextureId,
                MaterialTextures = textureIds.Count == 0
                    ? ModelPreviewMaterialTextureSet.Empty
                    : new ModelPreviewMaterialTextureSet(
                        new Dictionary<ModelPreviewTextureRole, IReadOnlyList<ulong>>
                        {
                            [ModelPreviewTextureRole.Unknown] = textureIds
                        },
                        textureIds,
                        colorTextureId)
            }
            : null;
    }

    /// <summary>
    /// Keeps only one MeshInfo section and remaps its vertices. WPF otherwise includes
    /// unused vertices in the bounds calculation, which makes a small garment section
    /// inherit the camera bounds of the complete source stream.
    /// </summary>
    internal static ModelPreviewMesh? CreateSectionMesh(ModelPreviewMesh source, ModelPreviewMaterialSection section)
    {
        if (section.VertexOffset > int.MaxValue || section.VertexCount > int.MaxValue ||
            section.IndexOffset > int.MaxValue || section.IndexCount > int.MaxValue)
            return null;

        var vertexStart = (int)section.VertexOffset;
        var vertexCount = (int)section.VertexCount;
        var start = (int)section.IndexOffset;
        var count = (int)section.IndexCount;
        count -= count % 3;
        if (vertexStart < 0 || vertexCount <= 0 || vertexStart > source.VertexCount || vertexCount > source.VertexCount - vertexStart ||
            start < 0 || start > source.TriangleIndices.Length || count < 3 || count > source.TriangleIndices.Length - start)
            return null;

        var remap = new Dictionary<int, int>();
        var positions = new List<float>();
        var coordinates = source.TextureCoordinates is { Length: > 0 } ? new List<float>() : null;
        var indices = new int[count];
        for (var index = 0; index < count; index++)
        {
            var localVertex = source.TriangleIndices[start + index];
            if (localVertex < 0 || localVertex >= vertexCount)
                return null;

            var sourceVertex = vertexStart + localVertex;
            if (!remap.TryGetValue(sourceVertex, out var targetVertex))
            {
                targetVertex = remap.Count;
                remap.Add(sourceVertex, targetVertex);
                var positionOffset = sourceVertex * 3;
                var transformed = section.Transform.TransformPoint(
                    source.Positions[positionOffset],
                    source.Positions[positionOffset + 1],
                    source.Positions[positionOffset + 2]);
                if (!float.IsFinite(transformed.X) || !float.IsFinite(transformed.Y) || !float.IsFinite(transformed.Z))
                    return null;
                positions.Add(transformed.X);
                positions.Add(transformed.Y);
                positions.Add(transformed.Z);
                if (coordinates is not null && source.TextureCoordinates is { } sourceCoordinates)
                {
                    var coordinateOffset = sourceVertex * 2;
                    coordinates.Add(sourceCoordinates[coordinateOffset]);
                    coordinates.Add(sourceCoordinates[coordinateOffset + 1]);
                }
            }

            indices[index] = targetVertex;
        }

        var compactPositions = positions.ToArray();
        return new ModelPreviewMesh
        {
            PatchFile = source.PatchFile,
            UnitId = source.UnitId,
            StreamIndex = source.StreamIndex,
            MeshInfoIndex = section.MeshInfoIndex,
            SourceVertexOffset = section.VertexOffset,
            SourceVertexCount = section.VertexCount,
            SourceIndexOffset = section.IndexOffset,
            SourceIndexCount = section.IndexCount,
            BodyShape = source.BodyShape,
            CustomizationSlot = source.CustomizationSlot,
            Positions = compactPositions,
            Normals = BuildSmoothedNormals(compactPositions, indices),
            TextureCoordinates = coordinates?.ToArray(),
            TriangleIndices = indices,
            TextureIds = section.TextureIds.Count > 0 ? section.TextureIds : source.TextureIds,
            ColorTextureId = section.ColorTextureId ?? source.ColorTextureId,
            MaterialId = section.MaterialId,
            MaterialTextures = section.MaterialTextures ?? source.MaterialTextures,
            IsCullingBody = section.IsCullingBody,
            // 合成的单 section 视图若未携带材质信息，保留源 mesh 的分类而非降级为 Opaque。
            RenderClass = section.RenderClass != ModelPreviewMaterialRenderClass.Opaque
                ? section.RenderClass
                : source.RenderClass
        };
    }

    internal static float[] BuildSmoothedNormals(float[] positions, int[] triangleIndices)
    {
        var normals = new float[positions.Length];
        for (var index = 0; index + 2 < triangleIndices.Length; index += 3)
        {
            var first = triangleIndices[index] * 3;
            var second = triangleIndices[index + 1] * 3;
            var third = triangleIndices[index + 2] * 3;
            var abX = positions[second] - positions[first];
            var abY = positions[second + 1] - positions[first + 1];
            var abZ = positions[second + 2] - positions[first + 2];
            var acX = positions[third] - positions[first];
            var acY = positions[third + 1] - positions[first + 1];
            var acZ = positions[third + 2] - positions[first + 2];
            var normalX = abY * acZ - abZ * acY;
            var normalY = abZ * acX - abX * acZ;
            var normalZ = abX * acY - abY * acX;
            if (!float.IsFinite(normalX) || !float.IsFinite(normalY) || !float.IsFinite(normalZ))
                continue;

            AddNormal(normals, first, normalX, normalY, normalZ);
            AddNormal(normals, second, normalX, normalY, normalZ);
            AddNormal(normals, third, normalX, normalY, normalZ);
        }

        for (var index = 0; index < normals.Length; index += 3)
        {
            var x = normals[index];
            var y = normals[index + 1];
            var z = normals[index + 2];
            var length = MathF.Sqrt(x * x + y * y + z * z);
            if (length > 0 && float.IsFinite(length))
            {
                normals[index] = x / length;
                normals[index + 1] = y / length;
                normals[index + 2] = z / length;
            }
            else
            {
                normals[index + 1] = 1;
            }
        }

        return normals;
    }

    private static void AddNormal(float[] normals, int offset, float x, float y, float z)
    {
        normals[offset] += x;
        normals[offset + 1] += y;
        normals[offset + 2] += z;
    }

    private static async Task<string> ReadVertexSampleAsync(
        Stream? gpuStream, ulong gpuBaseOffset, uint gpuSize, uint vertexOffset, uint vertexCount, uint vertexStride,
        IReadOnlyList<(uint Type, uint Format, int Offset)> components, bool canSample,
        CancellationToken cancellationToken)
    {
        var position = components.FirstOrDefault(static component => component.Type == 0 && component.Format == 2);
        if (!canSample || gpuStream is null || vertexCount == 0 || vertexStride is 0 or > 4096 || position.Format != 2 ||
            (ulong)vertexOffset + vertexStride > gpuSize || gpuBaseOffset > (ulong)long.MaxValue - vertexOffset)
            return "Not sampled";

        var vertex = new byte[(int)vertexStride];
        if (!await ReadAtAsync(gpuStream, (long)gpuBaseOffset + vertexOffset, vertex, cancellationToken))
            return "Unavailable";

        var x = BitConverter.ToSingle(vertex, position.Offset);
        var y = BitConverter.ToSingle(vertex, position.Offset + 4);
        var z = BitConverter.ToSingle(vertex, position.Offset + 8);
        return float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z)
            ? $"Position ({x:F3}, {y:F3}, {z:F3})"
            : "Position is non-finite";
    }

    private static string GetComponentName(uint type) => type switch
    {
        0 => "Position", 1 => "Normal", 2 => "Tangent", 3 => "Bitangent", 4 => "UV",
        5 => "Color", 6 => "BoneIndex", 7 => "BoneWeight", _ => $"Type 0x{type:X}"
    };

    private static string GetFormatName(uint format) => format switch
    {
        0 => "float", 1 => "float2", 2 => "float3", 3 => "float4", 4 => "RGBA8", 20 => "uint32x4 (legacy)",
        24 => "uint8x4 (legacy)", 26 => "oct-normal (legacy)", 28 => "uint8x4", 29 => "half2 (legacy)",
        30 => "oct-normal", 31 => "half4 (legacy)", 33 => "half2", 35 => "half4", _ => $"Format 0x{format:X}"
    };

    private static bool TryGetFormatSize(uint format, bool usesLegacyVertexFormats, out int size)
    {
        size = usesLegacyVertexFormats
            ? format switch { 0 => 4, 1 => 8, 2 => 12, 3 => 16, 4 or 24 or 25 or 26 or 29 => 4, 20 => 16, 31 => 8, _ => 0 }
            // 当前版本沿用上游 VertexFormat 枚举：21–30 多为 32 位整数/规范压缩分量，
            // 29 是 R10G10B10A2（4 字节），32–35 是半精度浮点。官方载具的骨骼权重/索引流
            // 使用 29/28，缺尺寸会把整条 Geometry 判为不可解码，导致只剩 LOD 0 的一小部分。
            : format switch
            {
                0 => 4, 1 => 8, 2 => 12, 3 => 16, 4 => 4,
                21 => 4, 22 => 8, 23 => 12, 24 => 16,
                25 => 1, 26 => 2, 27 => 3, 28 => 4, 29 => 4, 30 => 4,
                32 => 2, 33 => 4, 34 => 6, 35 => 8,
                _ => 0
            };
        return size != 0;
    }

    private static bool IsRangeInBounds(ulong offset, uint size, long length) =>
        length >= 0 && offset <= (ulong)length && size <= (ulong)length - offset;

    private static bool IsRangeInBounds(long offset, long size, int length) =>
        offset >= 0 && size >= 0 && offset <= length && size <= length - offset;

    private static int ReadInt32(byte[] data, int offset) =>
        MemoryMarshal.Read<int>(data.AsSpan(offset, sizeof(int)));

    private static uint ReadUInt32(byte[] data, int offset) =>
        MemoryMarshal.Read<uint>(data.AsSpan(offset, sizeof(uint)));

    private static ulong ReadUInt64(byte[] data, int offset) =>
        MemoryMarshal.Read<ulong>(data.AsSpan(offset, sizeof(ulong)));

    private static FileInfo[] GetAllPatchFiles(DirectoryInfo modDirectory) =>
        modDirectory.GetFiles("*", SearchOption.AllDirectories)
            .Where(static file => file.Name.Contains(".patch_", StringComparison.OrdinalIgnoreCase) &&
                                  !file.Name.EndsWith(".gpu_resources", StringComparison.OrdinalIgnoreCase) &&
                                  !file.Name.EndsWith(".stream", StringComparison.OrdinalIgnoreCase) &&
                                  !file.Name.Contains(".hd2mm-", StringComparison.OrdinalIgnoreCase))
            .ToArray();

    /// <summary>
    /// A Mod directory can be created during the current process after the same
    /// DirectoryInfo instance has already cached a negative Exists result. Always refresh
    /// before previewing so newly imported mods do not require an application restart.
    /// </summary>
    internal static bool RefreshDirectoryExists(DirectoryInfo directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        directory.Refresh();
        return directory.Exists;
    }

    private static FileStream OpenRead(DirectoryInfo modDirectory, FileInfo file, DirectoryInfo? referenceRoot = null)
    {
        var path = PathGuard.IsInsideRoot(modDirectory.FullName, file.FullName) ||
                   (referenceRoot is not null && PathGuard.IsInsideRoot(referenceRoot.FullName, file.FullName))
            ? Path.GetFullPath(file.FullName)
            : PathGuard.ResolveInsideRoot(modDirectory.FullName, file.FullName);
        return new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
    }

    private sealed record CompactSectionGeometry(
        float[] Positions,
        float[]? TextureCoordinates,
        int[]? TransformIndices,
        float[]? Weights,
        int[] TriangleIndices);

    private static async Task<bool> ReadAtAsync(
        Stream stream,
        long offset,
        byte[] buffer,
        CancellationToken cancellationToken = default)
    {
        if (offset < 0 || offset + buffer.Length > stream.Length)
            return false;
        stream.Seek(offset, SeekOrigin.Begin);
        var read = 0;
        while (read < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken);
            if (count == 0)
                return false;
            read += count;
        }
        return true;
    }
}
