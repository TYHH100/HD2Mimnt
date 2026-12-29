namespace HD2Mimnt.PluginSDK;

/// <summary>
/// 只读部署与档案能力。1.6.0 新增，需要 manifest 声明 "mods.read" 权限。
/// 所有方法都通过主程序代理取数，插件进程不直接读取数据库或游戏目录。
/// </summary>
public interface IPluginDeploymentAccess
{
    /// <summary>列出全部配置档案（不包含成员明细）。</summary>
    Task<List<PluginProfileInfo>> GetProfilesAsync(CancellationToken cancellationToken = default);

    /// <summary>获取当前激活的配置档案；没有激活档案时返回 null。</summary>
    Task<PluginProfileInfo?> GetActiveProfileAsync(CancellationToken cancellationToken = default);

    /// <summary>获取当前游戏安装的部署状态（每个已部署模组一条记录）。</summary>
    Task<List<PluginDeploymentRecordInfo>> GetCurrentDeploymentsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 生成指定档案（缺省为当前激活档案）的部署计划预览，不写入任何文件。
    /// 未配置游戏目录或没有可部署内容时返回 null。
    /// </summary>
    Task<PluginDeploymentPlanInfo?> GetDeploymentPlanAsync(Guid? profileId = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// 归档与资源解析只读能力。1.6.0 新增，需要 manifest 声明 "mods.read" 权限。
/// 文件读取受路径约束与大小上限保护。
/// </summary>
public interface IPluginArchiveAccess
{
    /// <summary>
    /// 读取模组目录内单个文件的内容。仅允许模组根目录内的相对路径；
    /// 超过 <paramref name="maxBytes"/> 时截断并标记 <see cref="PluginModFileContent.IsTruncated"/>。
    /// 文件不存在或路径越界返回 null。
    /// </summary>
    Task<PluginModFileContent?> ReadFileAsync(Guid modId, string relativePath, int maxBytes = 262144, CancellationToken cancellationToken = default);

    /// <summary>获取模组的哈希与内容指纹（未计算过时由主程序补算，不回写数据库）。</summary>
    Task<PluginModHashInfo?> GetModHashAsync(Guid modId, CancellationToken cancellationToken = default);

    /// <summary>按 Type ID 查询资源类型目录；未知类型返回 null。</summary>
    Task<PluginResourceTypeInfo?> GetResourceTypeAsync(ulong typeId, CancellationToken cancellationToken = default);

    /// <summary>读取持久化的兼容性检查摘要；未检查过的模组不在结果中。</summary>
    Task<List<PluginModCompatibilityInfo>> GetCompatibilityResultsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 按相对路径与文件大小比较两个模组的文件差异（不读取文件内容）。
    /// 任一模组不存在时返回 null。
    /// </summary>
    Task<PluginModDiffInfo?> CompareModsAsync(Guid leftModId, Guid rightModId, CancellationToken cancellationToken = default);
}

/// <summary>
/// 插件可声明的事件名。manifest 的 <c>events</c> 字段与 Lua 钩子共用这一份定义：
/// mod.imported → on_mod_imported，mod.deleted → on_mod_deleted，mod.analyze → on_analyze，
/// deployment.pre → on_pre_deploy，deployment.post → on_post_deploy。
/// 事件为通知型：失败或超时只记日志，不阻断导入、删除与部署主流程。
/// </summary>
public static class PluginEventNames
{
    /// <summary>模组导入或更新完成。</summary>
    public const string ModImported = "mod.imported";
    /// <summary>模组从库中删除。</summary>
    public const string ModDeleted = "mod.deleted";
    /// <summary>模组导入后的分析回调（对应 IAnalysisPlugin.AnalyzeModAsync）。</summary>
    public const string ModAnalyze = "mod.analyze";
    /// <summary>部署开始前。</summary>
    public const string DeploymentPre = "deployment.pre";
    /// <summary>部署结束后。</summary>
    public const string DeploymentPost = "deployment.post";

    public static IReadOnlyList<string> All { get; } = new[]
    {
        ModImported, ModDeleted, ModAnalyze, DeploymentPre, DeploymentPost
    };

    /// <summary>把作者写法归一化为标准事件名；无法识别时返回 null。</summary>
    public static string? Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var key = name.Trim().ToLowerInvariant();
        return key switch
        {
            "mod.imported" or "modimported" or "mod_imported" or "on_mod_imported" => ModImported,
            "mod.deleted" or "moddeleted" or "mod_deleted" or "on_mod_deleted" => ModDeleted,
            "mod.analyze" or "modanalyze" or "mod_analyzed" or "on_analyze" => ModAnalyze,
            "deployment.pre" or "deploymentpre" or "pre_deploy" or "on_pre_deploy" => DeploymentPre,
            "deployment.post" or "deploymentpost" or "post_deploy" or "on_post_deploy" => DeploymentPost,
            _ => null
        };
    }

    public static bool IsKnown(string? name) => Normalize(name) is not null;

    /// <summary>Lua 侧钩子函数名；未知事件返回 null。</summary>
    public static string? ToLuaHook(string? name) => Normalize(name) switch
    {
        ModImported => "on_mod_imported",
        ModDeleted => "on_mod_deleted",
        ModAnalyze => "on_analyze",
        DeploymentPre => "on_pre_deploy",
        DeploymentPost => "on_post_deploy",
        _ => null
    };
}

/// <summary>宿主未提供部署能力时的占位实现，返回空结果而不是抛异常。</summary>
public sealed class UnavailablePluginDeploymentAccess : IPluginDeploymentAccess
{
    public static readonly UnavailablePluginDeploymentAccess Instance = new();

    public Task<List<PluginProfileInfo>> GetProfilesAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new List<PluginProfileInfo>());

    public Task<PluginProfileInfo?> GetActiveProfileAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<PluginProfileInfo?>(null);

    public Task<List<PluginDeploymentRecordInfo>> GetCurrentDeploymentsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new List<PluginDeploymentRecordInfo>());

    public Task<PluginDeploymentPlanInfo?> GetDeploymentPlanAsync(Guid? profileId = null, CancellationToken cancellationToken = default)
        => Task.FromResult<PluginDeploymentPlanInfo?>(null);
}

/// <summary>宿主未提供归档能力时的占位实现，返回空结果而不是抛异常。</summary>
public sealed class UnavailablePluginArchiveAccess : IPluginArchiveAccess
{
    public static readonly UnavailablePluginArchiveAccess Instance = new();

    public Task<PluginModFileContent?> ReadFileAsync(Guid modId, string relativePath, int maxBytes = 262144, CancellationToken cancellationToken = default)
        => Task.FromResult<PluginModFileContent?>(null);

    public Task<PluginModHashInfo?> GetModHashAsync(Guid modId, CancellationToken cancellationToken = default)
        => Task.FromResult<PluginModHashInfo?>(null);

    public Task<PluginResourceTypeInfo?> GetResourceTypeAsync(ulong typeId, CancellationToken cancellationToken = default)
        => Task.FromResult<PluginResourceTypeInfo?>(null);

    public Task<List<PluginModCompatibilityInfo>> GetCompatibilityResultsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new List<PluginModCompatibilityInfo>());

    public Task<PluginModDiffInfo?> CompareModsAsync(Guid leftModId, Guid rightModId, CancellationToken cancellationToken = default)
        => Task.FromResult<PluginModDiffInfo?>(null);
}

/// <summary>宿主未提供模组访问能力时的占位实现，返回空结果而不是抛异常。</summary>
public sealed class UnavailablePluginModAccess : IPluginModAccess
{
    public static readonly UnavailablePluginModAccess Instance = new();

    public Task<PluginModInfo?> GetModAsync(Guid modId, CancellationToken cancellationToken = default)
        => Task.FromResult<PluginModInfo?>(null);

    public Task<List<PluginModInfo>> GetAllModsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new List<PluginModInfo>());

    public Task<List<PluginModInfo>> GetModsByCategoryAsync(string category, CancellationToken cancellationToken = default)
        => Task.FromResult(new List<PluginModInfo>());

    public Task<List<PluginModInfo>> GetModsByTagAsync(string tag, CancellationToken cancellationToken = default)
        => Task.FromResult(new List<PluginModInfo>());

    public Task<PluginModSearchResult> SearchModsAsync(string? query, int skip = 0, int take = 50, CancellationToken cancellationToken = default)
        => Task.FromResult(new PluginModSearchResult { Skip = skip, Take = take });

    public Task<List<PluginModFileInfo>> GetModFilesAsync(Guid modId, CancellationToken cancellationToken = default)
        => Task.FromResult(new List<PluginModFileInfo>());

    public Task<List<PluginModResourceInfo>> GetModResourcesAsync(Guid modId, CancellationToken cancellationToken = default)
        => Task.FromResult(new List<PluginModResourceInfo>());
}
