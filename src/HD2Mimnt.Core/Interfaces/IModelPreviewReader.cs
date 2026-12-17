using HD2Mimnt.Core.ModelPreview;

namespace HD2Mimnt.Core.Interfaces;

public interface IModelPreviewReader
{
    Task<ModelPreviewResult> PreviewModelAsync(
        DirectoryInfo modDirectory,
        IReadOnlyList<FileInfo> patchFiles,
        bool forceDecodeOversizedStreams = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 同普通预览，但在补丁不含 Unit 时允许按材质/贴图引用补入游戏原版 Unit 的网格，
    /// 让只替换贴图或材质的模组也能显示官方模型。
    /// </summary>
    Task<ModelPreviewResult> PreviewModelWithReferenceAsync(
        DirectoryInfo modDirectory,
        IReadOnlyList<FileInfo> patchFiles,
        string gameDirectory,
        bool forceDecodeOversizedStreams = false,
        CancellationToken cancellationToken = default)
        => PreviewModelAsync(modDirectory, patchFiles, forceDecodeOversizedStreams, cancellationToken);

    Task<TexturePreviewData?> PreviewTextureAsync(
        DirectoryInfo modDirectory,
        TextureInspectionItem texture,
        int maxPreviewPixels = 1048576,
        CancellationToken cancellationToken = default);
}
