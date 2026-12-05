using System.Text.Json.Nodes;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Hd2IAS;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.ModelConversion;
using HD2Mimnt.Core.ModelPreview;
using HD2Mimnt.Core.Textures;
using HD2Mimnt.Infrastructure.Analysis;
using HD2Mimnt.Infrastructure.Archive;
using HD2Mimnt.Infrastructure.Hd2IAS.Companion;
using HD2Mimnt.Infrastructure.ModelConversion;
using HD2Mimnt.Infrastructure.ModelPreview;
using HD2Mimnt.Infrastructure.SoundFix;
using HD2Mimnt.Infrastructure.Textures;

namespace HD2Mimnt.Infrastructure.Ports;

/// <summary>
/// 把静态工具类接到 Core 端口上的薄适配器。适配器不含业务逻辑，只做转发，
/// 使 Application 只依赖 <see cref="HD2Mimnt.Core.Interfaces"/> 中的端口而无需引用 Infrastructure。
/// </summary>
public sealed class DpapiArchivePasswordProtector : IArchivePasswordProtector
{
    public string Protect(string value) => ArchivePasswordProtection.Protect(value);

    public string Unprotect(string value) => ArchivePasswordProtection.Unprotect(value);
}

/// <summary><see cref="LuaExtractor"/> 的端口适配器。</summary>
public sealed class LuaExtractorAdapter : ILuaExtractor
{
    public Core.Analysis.LuaExtractionSummary Extract(string modDirectory, string outputDirectory,
        CancellationToken cancellationToken = default)
        => LuaExtractor.Extract(modDirectory, outputDirectory, cancellationToken);
}

/// <summary><see cref="SevenZipArchiveWriter"/> 的端口适配器。</summary>
public sealed class SevenZipArchiveWriterAdapter : IArchiveWriter
{
    public Task CreateAsync(string archivePath, string source, string? sourceList, string metadataDirectory,
        ModArchiveCompression compression, CancellationToken token, string? password = null, string format = "7z")
        => SevenZipArchiveWriter.CreateAsync(archivePath, source, sourceList, metadataDirectory, compression, token,
            password, format);

    public Task CreateFromDirectoryAsync(string archivePath, string directory,
        ModArchiveCompression compression, CancellationToken token, string format = "7z")
        => SevenZipArchiveWriter.CreateFromDirectoryAsync(archivePath, directory, compression, token, format);
}

/// <summary><see cref="Hd2ClArtifactBuilder"/> 的端口适配器。</summary>
public sealed class Hd2ClArtifactBuilderAdapter : IHd2ClArtifactBuilder
{
    public Task<Hd2ClArtifactResult> BuildAsync(Hd2ClArtifactRequest request,
        IProgress<Hd2ClBuildProgress>? progress, CancellationToken token)
        => Hd2ClArtifactBuilder.BuildAsync(request, progress, token);

    public IEnumerable<string> ComponentFolders(string root) => Hd2ClArtifactBuilder.ComponentFolders(root);

    public bool IsCompanionFile(string name) => Hd2ClArtifactBuilder.IsCompanionFile(name);

    public bool IsPatchFile(string name) => Hd2ClArtifactBuilder.IsPatchFile(name);
}

/// <summary><see cref="Hd2ClVariantPlanner"/> 的端口适配器。</summary>
public sealed class Hd2ClVariantPlannerAdapter : IHd2ClVariantPlanner
{
    public IReadOnlyList<Hd2ClVariantPlan> Plan(string modPath) => Hd2ClVariantPlanner.Plan(modPath);
}

/// <summary><see cref="PatchResourceInspectionService"/> 的端口适配器。</summary>
public sealed class PatchResourceInspectorAdapter : IPatchResourceInspector
{
    private readonly PatchResourceInspectionService _service = new();

    public Task<PatchResourceInspectionResult> InspectAsync(DirectoryInfo modDirectory,
        CancellationToken cancellationToken = default)
        => _service.InspectAsync(modDirectory, cancellationToken);
}

/// <summary><see cref="TextureDownscaleService"/> 的端口适配器。</summary>
public sealed class TextureDownscalerAdapter : ITextureDownscaler
{
    private readonly TextureDownscaleService _service = new();

    public bool IsFormatSupported(PreviewTextureFormat format, int dxgiFormat)
        => TextureDownscaleService.IsFormatSupported(format, dxgiFormat);

    public Task<TextureDownscaleResult> DownscaleAsync(string patchPath, TextureInspectionItem texture,
        string backupRoot, int targetSize = 2048, CancellationToken token = default)
        => _service.DownscaleAsync(patchPath, texture, backupRoot, targetSize, token);

    public Task<TextureDownscaleBatchResult> DownscaleBatchAsync(string patchPath,
        IReadOnlyList<TextureInspectionItem> textures, string backupRoot, int targetSize = 2048,
        IProgress<TextureDownscaleProgress>? progress = null, CancellationToken token = default)
        => _service.DownscaleBatchAsync(patchPath, textures, backupRoot, targetSize, progress, token);
}

/// <summary><see cref="SoundFixTransaction"/> 静态备份入口的端口适配器。</summary>
public sealed class SoundFixBackupStoreAdapter : ISoundFixBackupStore
{
    public bool HasBackup(Guid modId, string backupRoot) => SoundFixTransaction.HasBackup(modId, backupRoot);

    public async Task<ISoundFixTransaction> PrepareRestoreAsync(Guid modId, string modPath, string backupRoot,
        CancellationToken token)
        => await SoundFixTransaction.PrepareRestoreAsync(modId, modPath, backupRoot, token);
}

/// <summary>HD2IAS armor 配套上游工具链（解包、Python 生成、事务落盘）的端口适配器。</summary>
public sealed class IasCompanionToolchainAdapter : IIasCompanionToolchain
{
    public IasGeneratorTools PrepareTools(string externalRoot, string cacheRoot)
    {
        var assetsDir = IasGeneratorAssets.EnsureExtracted(
            Path.Combine(externalRoot, IasGeneratorAssets.ArmorAssetsZip), cacheRoot);
        var generatorDir = IasGeneratorAssets.EnsureExtracted(
            Path.Combine(externalRoot, IasGeneratorAssets.GeneratorZip), cacheRoot);
        var (pythonExe, _) = IasGeneratorAssets.ReadGeneratorManifest(generatorDir);
        return new IasGeneratorTools(generatorDir, pythonExe, assetsDir,
            IasGeneratorAssets.ReadAssetsRequest(assetsDir));
    }

    public async Task RunGeneratorAsync(IasGeneratorTools tools, JsonObject request, string requestPath,
        IProgress<string>? progress, CancellationToken token)
        => await IasGeneratorRunner.RunAsync(tools.GeneratorDir, tools.PythonExe, request, requestPath, progress, token);

    public async Task<IasCompanionApplied> ApplyAsync(string gamePath, string runtimeRoot, string backupRoot,
        string packageDir, IReadOnlySet<string> retainedTargets, IReadOnlyList<string> obsoleteFiles,
        IProgress<string>? progress, CancellationToken token)
    {
        var (written, deleted, preserved, transactionPath) = await IasCompanionApplier.ApplyAsync(
            gamePath, runtimeRoot, backupRoot, packageDir, retainedTargets, obsoleteFiles, progress, token);
        return new IasCompanionApplied(written, deleted, preserved, transactionPath);
    }

    public JsonObject? FindArmorComponent(JsonObject receipt) => IasCompanionApplier.FindArmorComponent(receipt);
}
