namespace HD2Mimnt.Core.ModelPreview;

/// <summary>
/// 外部插件为模型预览提供的「材质着色器」扩展：一段 GLSL 源码 + 按材质指定的插件贴图绑定。
///
/// 数据流：Application 层在读取预览结果后向已启用且声明了
/// <c>modelPreview.materialShaderCommand</c> 的插件查询一次；插件返回本结构，宿主只做
/// 通用处理——把 GLSL 源码拼进预览片元着色器、按材质把贴图绑定到 <c>uPluginTex0..3</c>。
/// 宿主不包含任何具体着色器（例如材质工坊图集）的知识，具体实现由插件自带许可证分发。
/// 契约见 <c>docs/features/PLUGIN_DEVELOPMENT.md</c>「模型预览材质着色器扩展」。
/// </summary>
public sealed record ModelPreviewMaterialShaderExtension(
    string ProviderId,
    string Source,
    IReadOnlyDictionary<ulong, IReadOnlyList<ulong>> MaterialTextures)
{
    /// <summary>每个材质最多绑定的插件贴图数，对应着色器 uniform <c>uPluginTex0..3</c>（纹理单元 5..8）。</summary>
    public const int MaxTexturesPerMaterial = 4;

    public static ModelPreviewMaterialShaderExtension Empty { get; } = new(string.Empty, string.Empty,
        new Dictionary<ulong, IReadOnlyList<ulong>>());

    /// <summary>是否有可编译的插件着色器源码；无源码时材质绑定不生效。</summary>
    public bool HasShader => !string.IsNullOrWhiteSpace(Source);

    /// <summary>无源码或无材质绑定，按“无插件扩展”处理。</summary>
    public bool IsEmpty => !HasShader || MaterialTextures.Count == 0;

    /// <summary>该材质绑定的插件贴图 Id（按绑定顺序对应 uPluginTex0..）。</summary>
    public IReadOnlyList<ulong> GetTextures(ulong materialId) =>
        MaterialTextures.TryGetValue(materialId, out var textureIds) ? textureIds : [];
}
