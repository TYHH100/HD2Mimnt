using HD2Mimnt.Core.AudioPreview;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interop;
using HD2Mimnt.Core.ModelConversion;
using HD2Mimnt.Core.ModelPreview;
using HD2Mimnt.Core.Textures;

namespace HD2Mimnt.Core.Interfaces;

/// <summary>
/// 压缩包密码的本地加密存储（当前实现为 Windows DPAPI，按当前用户加密）。
/// 密码库只保存密文，明文仅在读写设置库的瞬间存在。
/// </summary>
public interface IArchivePasswordProtector
{
    /// <summary>把明文密码加密成可持久化的密文。</summary>
    string Protect(string value);

    /// <summary>把密文还原为明文密码。</summary>
    string Unprotect(string value);
}

/// <summary>
/// 支持显式密码的压缩包提取器：<see cref="IArchiveExtractor"/> 的扩展。
/// 密码错误或缺失时抛出 <see cref="Archive.ArchivePasswordRequiredException"/>。
/// </summary>
public interface IPasswordArchiveExtractor : IArchiveExtractor
{
    /// <summary>用给定密码解压；<paramref name="password"/> 为 null 表示先按无密码尝试。</summary>
    Task ExtractWithPasswordAsync(
        string archivePath,
        string destinationDirectory,
        string? password,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 游戏原版音频基线解析器：按游戏目录与 patch 包基名加载并缓存原版音频包，
/// 供音频预览判断条目是否与原版一致。基线持有文件句柄，关闭预览时须清空。
/// </summary>
public interface IGameAudioBaselineProvider
{
    /// <summary>构造传给音频读取器的基线解析器；游戏目录未配置时返回 null。</summary>
    Func<string, IGameAudioBaseline?>? CreateResolver(string? gameDirectory);

    /// <summary>释放全部缓存的基线（含文件句柄与哈希缓存）。</summary>
    void Clear();
}

/// <summary>离线互操作快照发布器：把当前库、档案与部署状态写成可供外部工具读取的快照。</summary>
public interface IOfflineInteropPublisher
{
    /// <summary>快照根目录。</summary>
    string RootPath { get; }

    /// <summary>快照索引文件路径。</summary>
    string IndexPath { get; }

    /// <summary>原子发布一份快照。</summary>
    Task PublishAsync(OfflineRuntimeV1 snapshot, CancellationToken cancellationToken = default);
}

/// <summary>补丁容器内 Lua 资源提取器：只读导出，不执行脚本、不修改补丁。</summary>
public interface ILuaExtractor
{
    /// <summary>把补丁容器内的 Lua 资源提取到派生审查目录，返回提取统计。</summary>
    Analysis.LuaExtractionSummary Extract(string modDirectory, string outputDirectory,
        CancellationToken cancellationToken = default);
}

/// <summary>归档写入器：按管理器约定的压缩级别与格式生成 7z/zip 包。</summary>
public interface IArchiveWriter
{
    /// <summary>按文件清单打包，并额外写入管理器清单（manifest.json、hd2mimnt.json）。</summary>
    Task CreateAsync(string archivePath, string source, string? sourceList, string metadataDirectory,
        ModArchiveCompression compression, CancellationToken token, string? password = null, string format = "7z");

    /// <summary>把目录内容原样打包（压缩包根层直接是目录内容）。</summary>
    Task CreateFromDirectoryAsync(string archivePath, string directory,
        ModArchiveCompression compression, CancellationToken token, string format = "7z");
}

/// <summary>HD2CL（角色库）成品构建：扫描模组、编译私有模型、打包归档。</summary>
public interface IHd2ClArtifactBuilder
{
    Task<Hd2ClArtifactResult> BuildAsync(Hd2ClArtifactRequest request,
        IProgress<Hd2ClBuildProgress>? progress, CancellationToken token);

    /// <summary>列出可作为转换输入的组件目录（相对模组根）。</summary>
    IEnumerable<string> ComponentFolders(string root);

    bool IsCompanionFile(string name);

    bool IsPatchFile(string name);
}

/// <summary>合集模组的版本拆分：按资源编号把组件归入各版本。</summary>
public interface IHd2ClVariantPlanner
{
    IReadOnlyList<Hd2ClVariantPlan> Plan(string modPath);

    /// <summary>
    /// 按互斥外观选项再拆分：同一装备归档出现在多个子目录时，这些目录是「二选一」的分支，
    /// 每个分支各成一个版本。默认与 <see cref="Plan"/> 相同，供不支持选项的调用方沿用。
    /// </summary>
    IReadOnlyList<Hd2ClVariantPlan> PlanExclusive(string modPath) => Plan(modPath);
}

/// <summary>补丁资源预览检查：只读扫描模组目录内的补丁与纹理清单，不修改任何文件。</summary>
public interface IPatchResourceInspector
{
    /// <summary>扫描目录内的全部补丁资源；错误以结果的 Error 字段返回，不抛异常。</summary>
    Task<PatchResourceInspectionResult> InspectAsync(DirectoryInfo modDirectory,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 从补丁中解码单张纹理的小尺寸预览，供不需要模型预览会话的界面（如纹理降采样列表）使用。
    /// 无法解码时返回 null，不抛异常。
    /// </summary>
    Task<TexturePreviewData?> PreviewTextureAsync(DirectoryInfo modDirectory, TextureInspectionItem texture,
        int maxPreviewPixels = 1048576, CancellationToken cancellationToken = default);
}

/// <summary>
/// 纹理降采样：按 DXGI 格式规则改写补丁内纹理。实现负责备份、整包写回与原子替换，
/// 调用方只需给出目标分辨率。
/// </summary>
public interface ITextureDownscaler
{
    /// <summary>该格式能否降采样；扫描列表与写入前校验共用同一规则。</summary>
    bool IsFormatSupported(PreviewTextureFormat format, int dxgiFormat);

    /// <summary>降采样单张纹理并写回补丁。</summary>
    Task<TextureDownscaleResult> DownscaleAsync(string patchPath, TextureInspectionItem texture,
        string backupRoot, int targetSize = 2048, CancellationToken token = default);

    /// <summary>同一补丁的多张纹理共用一次整包写回与备份。</summary>
    Task<TextureDownscaleBatchResult> DownscaleBatchAsync(string patchPath,
        IReadOnlyList<TextureInspectionItem> textures, string backupRoot, int targetSize = 2048,
        IProgress<TextureDownscaleProgress>? progress = null, CancellationToken token = default);
}

/// <summary>
/// 音效修复事务：先备份、再整包写回，失败可回滚。调用方（模组服务）只关心
/// 是否有改动、体积变化与提交/回滚结果，不接触具体文件格式。
/// </summary>
public interface ISoundFixTransaction : IDisposable
{
    /// <summary>备份目录路径；无改动时可能为 null。</summary>
    string? BackupPath { get; }

    /// <summary>是否有待提交的改动。</summary>
    bool HasChanges { get; }

    /// <summary>提交后模组体积的净变化字节数。</summary>
    long SizeDelta { get; }

    /// <summary>把改动写入磁盘。</summary>
    Task ApplyAsync(CancellationToken token);

    /// <summary>确认提交，释放备份。</summary>
    void Complete();

    /// <summary>回滚到事务开始前的状态。</summary>
    Task RollbackAsync();
}

/// <summary>音效修复检查器：比对模组音库与官方音库，并准备可提交的修复事务。</summary>
public interface ISoundFixInspector
{
    /// <summary>检查单个模组，返回可修复的音库清单与错误。</summary>
    Task<Entities.SoundFixModReport> InspectAsync(Entities.Mod mod, string gameDirectory,
        CancellationToken token = default);

    /// <summary>按检查结果准备修复事务；结果与当前状态不一致时抛异常。</summary>
    Task<ISoundFixTransaction> PrepareAsync(Entities.Mod mod, string gameDirectory,
        Entities.SoundFixModReport expected, string backupRoot, CancellationToken token = default);
}

/// <summary>音效修复备份：查询与恢复历史备份。</summary>
public interface ISoundFixBackupStore
{
    /// <summary>该模组是否存在可用备份。</summary>
    bool HasBackup(Guid modId, string backupRoot);

    /// <summary>准备恢复事务。</summary>
    Task<ISoundFixTransaction> PrepareRestoreAsync(Guid modId, string modPath, string backupRoot,
        CancellationToken token);
}
