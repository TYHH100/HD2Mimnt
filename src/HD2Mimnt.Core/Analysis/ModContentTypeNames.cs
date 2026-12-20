using HD2Mimnt.Core.ModelPreview;

namespace HD2Mimnt.Core.Analysis;

/// <summary>#类型名 的中英文别名解析：复用资源类型 ID，不依赖界面本地化服务。</summary>
public static class ModContentTypeNames
{
    private static readonly Dictionary<string, ulong> Aliases = BuildAliases();

    /// <summary>按输入词元解析资源类型 ID；大小写、空白与分隔符不敏感。</summary>
    public static bool TryResolve(string token, out ulong typeId)
        => Aliases.TryGetValue(Normalize(token), out typeId);

    private static string Normalize(string value)
        => new string(value.Where(c => !char.IsWhiteSpace(c) && c is not ('_' or '-' or '/')).ToArray()).ToLowerInvariant();

    private static Dictionary<string, ulong> BuildAliases()
    {
        var map = new Dictionary<string, ulong>(StringComparer.Ordinal);
        void Add(ulong id, params string[] names)
        {
            foreach (var name in names) map[Normalize(name)] = id;
        }

        Add(PatchResourceTypeIds.Texture, "Texture", "Tex", "贴图", "纹理", "貼圖", "紋理");
        Add(PatchResourceTypeIds.Unit, "Unit", "Mesh", "模型", "单位", "單位");
        Add(PatchResourceTypeIds.Material, "Material", "材质", "材質");
        Add(PatchResourceTypeIds.Lua, "Lua", "Script", "Lua 脚本", "脚本", "腳本");
        Add(PatchResourceTypeIds.Bones, "Bones", "Bone", "骨骼");
        Add(PatchResourceTypeIds.Animation, "Animation", "Anim", "动画", "動畫");
        Add(PatchResourceTypeIds.StateMachine, "StateMachine", "State Machine", "状态机", "狀態機");
        Add(PatchResourceTypeIds.Particles, "Particles", "Particle", "粒子");
        Add(PatchResourceTypeIds.Prefab, "Prefab", "预制体", "預製體");
        Add(PatchResourceTypeIds.Level, "Level", "关卡", "關卡");
        Add(PatchResourceTypeIds.Physics, "Physics", "物理");
        Add(PatchResourceTypeIds.Cloth, "Cloth", "布料");
        Add(PatchResourceTypeIds.Font, "Font", "字体", "字體");
        Add(PatchResourceTypeIds.RuntimeFont, "RuntimeFont", "Runtime Font", "运行时字体", "執行期字型");
        Add(PatchResourceTypeIds.TextureAtlas, "TextureAtlas", "Texture Atlas", "纹理图集", "紋理圖集");
        Add(PatchResourceTypeIds.RenderConfig, "RenderConfig", "Render Config", "渲染配置");
        Add(PatchResourceTypeIds.ShaderLibrary, "ShaderLibrary", "Shader Library", "着色器库", "著色器庫");
        Add(PatchResourceTypeIds.ShaderLibraryGroup, "ShaderLibraryGroup", "Shader Library Group", "着色器库组", "著色器庫組");
        Add(PatchResourceTypeIds.ShadingEnvironment, "ShadingEnvironment", "Shading Environment", "着色环境", "著色環境");
        Add(PatchResourceTypeIds.ShadingEnvironmentMapping, "ShadingEnvironmentMapping", "Shading Environment Mapping", "着色环境映射", "著色環境對映");
        Add(PatchResourceTypeIds.WwiseBank, "WwiseBank", "Wwise Bank", "音频库", "音訊庫");
        Add(PatchResourceTypeIds.WwiseDep, "WwiseDep", "Wwise Dep", "音频依赖", "音訊相依");
        Add(PatchResourceTypeIds.WwiseStream, "WwiseStream", "Wwise Stream", "音频流", "音訊串流");
        Add(PatchResourceTypeIds.WwiseMetadata, "WwiseMetadata", "Wwise Metadata", "音频元数据", "音訊中繼資料");
        Add(PatchResourceTypeIds.WwiseProperties, "WwiseProperties", "Wwise Properties", "音频属性", "音訊屬性");
        Add(PatchResourceTypeIds.Entity, "Entity", "实体", "實體");
        Add(PatchResourceTypeIds.Bik, "Bik", "视频", "影片");
        Add(PatchResourceTypeIds.Bik2, "Bik2");
        Add(PatchResourceTypeIds.VectorField, "VectorField", "Vector Field", "向量场", "向量場");
        Add(PatchResourceTypeIds.Flow, "Flow", "流程");
        Add(PatchResourceTypeIds.Strings, "Strings", "字符串", "字串");
        Add(PatchResourceTypeIds.NetworkConfig, "NetworkConfig", "Network Config", "网络配置", "網路設定");
        Add(PatchResourceTypeIds.Config, "Config", "配置", "設定");
        Add(PatchResourceTypeIds.Package, "Package", "资源包", "資源包");
        Add(PatchResourceTypeIds.MouseCursor, "MouseCursor", "Mouse Cursor", "鼠标指针", "滑鼠游標");
        Add(PatchResourceTypeIds.Renderable, "Renderable", "可渲染对象", "可渲染物件");
        Add(PatchResourceTypeIds.RagdollProfile, "RagdollProfile", "Ragdoll Profile", "布娃娃配置");
        Add(PatchResourceTypeIds.GeometryGroup, "GeometryGroup", "Geometry Group", "CompositeUnit", "几何组", "幾何組");
        Add(PatchResourceTypeIds.IkSkeleton, "IkSkeleton", "IK Skeleton", "IK 骨架");
        Add(PatchResourceTypeIds.CameraShake, "CameraShake", "Camera Shake", "镜头震动", "鏡頭震動");
        Add(PatchResourceTypeIds.Unknown, "Unknown", "Xaml", "未知类型", "未知類型");
        return map;
    }
}
