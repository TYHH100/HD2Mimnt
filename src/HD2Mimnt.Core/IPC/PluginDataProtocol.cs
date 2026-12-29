using System.Text.Encodings.Web;
using System.Text.Json;

namespace HD2Mimnt.Core.IPC;

/// <summary>插件数据请求的能力名（PluginDataRequest.Capability）。</summary>
public static class PluginDataCapabilities
{
    public const string Mods = "mods";
    public const string Deployment = "deployment";
    public const string Archive = "archive";
}

/// <summary>插件数据请求的操作名（PluginDataRequest.Operation）。</summary>
public static class PluginDataOperations
{
    // mods
    public const string GetMod = "get";
    public const string GetAllMods = "getAll";
    public const string GetModsByCategory = "getByCategory";
    public const string GetModsByTag = "getByTag";
    public const string SearchMods = "search";
    public const string GetModFiles = "getFiles";
    public const string GetModResources = "getResources";

    // deployment
    public const string GetProfiles = "getProfiles";
    public const string GetActiveProfile = "getActiveProfile";
    public const string GetCurrentDeployments = "getCurrentDeployments";
    public const string GetDeploymentPlan = "getPlan";

    // archive
    public const string ReadFile = "readFile";
    public const string GetModHash = "getHash";
    public const string GetResourceType = "getResourceType";
    public const string GetCompatibilityResults = "getCompatibilityResults";
    public const string CompareMods = "diff";
}

/// <summary>
/// 插件能力请求/事件负载的统一 JSON 选项：camelCase、大小写不敏感、宽松转义。
/// 宿主与主程序共用这一份，Lua 侧解析出的表键名也是 camelCase。
/// </summary>
public static class PluginDataJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}

/// <summary>按模组 Id 查询/读取的负载（序列化为 { id }）。</summary>
public sealed class PluginDataIdPayload
{
    public Guid Id { get; set; }
}

/// <summary>按模组 Id 查询的负载（序列化为 { modId }）。</summary>
public sealed class PluginDataModIdPayload
{
    public Guid ModId { get; set; }
}

/// <summary>单字符串参数负载（分类 / 标签）。</summary>
public sealed class PluginDataStringPayload
{
    public string Value { get; set; } = string.Empty;
}

/// <summary>模组搜索负载。</summary>
public sealed class PluginDataSearchPayload
{
    public string? Query { get; set; }
    public int Skip { get; set; }
    public int Take { get; set; } = 50;
}

/// <summary>部署计划预览负载；ProfileId 为空表示当前激活档案。</summary>
public sealed class PluginDataPlanPayload
{
    public Guid? ProfileId { get; set; }
}

/// <summary>读取模组内文件内容的负载。</summary>
public sealed class PluginDataReadFilePayload
{
    public Guid ModId { get; set; }
    public string RelativePath { get; set; } = string.Empty;
    public int MaxBytes { get; set; } = 262144;
}

/// <summary>资源类型查询负载。</summary>
public sealed class PluginDataResourceTypePayload
{
    public ulong TypeId { get; set; }
}

/// <summary>两个模组比较负载。</summary>
public sealed class PluginDataComparePayload
{
    public Guid LeftModId { get; set; }
    public Guid RightModId { get; set; }
}
