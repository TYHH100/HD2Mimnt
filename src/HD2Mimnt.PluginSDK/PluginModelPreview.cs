namespace HD2Mimnt.PluginSDK;

/// <summary>
/// 插件对模型预览的贡献声明（manifest 的 <c>modelPreview</c> 节点）。
///
/// 插件不进入 UI 进程：宿主在读取模型预览结果后，以命令方式把材质/贴图清单交给插件，
/// 由插件返回 GLSL 材质函数与每张材质的贴图绑定；宿主只负责把插件提供的源码拼入预览
/// 片元着色器并按绑定上传贴图。契约（载荷与响应字段、GLSL 入口签名）见
/// <c>docs/features/PLUGIN_DEVELOPMENT.md</c>「模型预览材质着色器扩展」。
/// </summary>
public class PluginModelPreviewContributions
{
    /// <summary>
    /// 提供预览材质着色器的命令名，必须同时在 manifest 的 <c>commands</c> 中声明。
    /// 留空表示该插件不参与模型预览材质渲染。同一时间只采用一个插件（按插件 Id 升序取第一个）。
    /// </summary>
    public string MaterialShaderCommand { get; set; } = string.Empty;
}
