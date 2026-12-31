namespace HD2Mimnt.PluginSDK;

/// <summary>权限分组，仅用于界面归类展示。</summary>
public static class PluginPermissionGroups
{
    public const string Mods = "mods";
    public const string Deployment = "deployment";
    public const string Events = "events";
    public const string Storage = "storage";
    public const string General = "general";
}

/// <summary>单个权限的声明元数据（标识、分组、风险与默认授予策略）。</summary>
public sealed class PluginPermissionDefinition
{
    /// <summary>manifest 与数据库中使用的规范标识。</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>分组，取值见 <see cref="PluginPermissionGroups"/>。</summary>
    public string Group { get; init; } = PluginPermissionGroups.General;

    /// <summary>高风险权限：界面高亮警示，安装时需要用户确认。</summary>
    public bool IsHighRisk { get; init; }

    /// <summary>敏感权限：即使沙盒安装也不默认勾选，必须由用户主动授予。</summary>
    public bool RequiresExplicitGrant { get; init; }

    /// <summary>预留权限：契约已定义但宿主尚未提供对应 API。</summary>
    public bool IsReserved { get; init; }
}

/// <summary>
/// 插件权限目录（1.6.0 起细粒度划分）。
///
/// 模组数据按能力拆分为：
/// - <see cref="ModsRead"/>：模组库元数据（列表/详情/搜索/分类/标签）
/// - <see cref="ModFilesRead"/>：文件清单、读取文件内容、哈希与模组文件比较
/// - <see cref="ModResourcesRead"/>：补丁 TOC 资源清单与兼容性检查摘要
/// - <see cref="DeploymentRead"/>：配置档案、当前部署状态与部署计划预览
///
/// <see cref="ModsRead"/> 同时是“模组只读总权限”：manifest 请求它时由
/// <see cref="Expand"/> 展开为上述四项，安装后每项都可以在插件管理中单独开关。
/// </summary>
public static class PluginPermissions
{
    // 模组
    public const string ModsRead = "mods.read";
    public const string ModFilesRead = "mods.files.read";
    public const string ModResourcesRead = "mods.resources.read";
    public const string ModsWrite = "mods.write";

    // 部署与档案
    public const string DeploymentRead = "deployment.read";

    // 宿主事件
    public const string EventsReceive = "events.receive";

    // 存储与配置
    public const string StorageRead = "storage.read";
    public const string StorageWrite = "storage.write";
    public const string ConfigWrite = "config.write";

    // 其他
    public const string Network = "network";
    public const string Subprocesses = "subprocesses";
    public const string SteamAccess = "steam.access";
    public const string AiUse = "ai.use";
    public const string UiTheme = "ui.theme";

    /// <summary>沙盒模式：按权限列表逐项校验（默认）。</summary>
    public const string SandboxMode = "Sandbox";

    /// <summary>完全访问模式：绕过权限列表检查，仅对可信插件使用。</summary>
    public const string FullAccessMode = "FullAccess";

    /// <summary>授予 <see cref="Subprocesses"/> 但未单独配置上限时的默认子进程数。</summary>
    public const int DefaultMaxChildProcesses = 1;

    /// <summary>用户可为单个插件配置的子进程数上限（不含宿主自身）。</summary>
    public const int MaxAllowedChildProcesses = 32;

    /// <summary>全部权限定义（含预留权限）。</summary>
    public static IReadOnlyList<PluginPermissionDefinition> All { get; } = new[]
    {
        new PluginPermissionDefinition { Id = ModsRead, Group = PluginPermissionGroups.Mods },
        new PluginPermissionDefinition { Id = ModFilesRead, Group = PluginPermissionGroups.Mods },
        new PluginPermissionDefinition { Id = ModResourcesRead, Group = PluginPermissionGroups.Mods },
        new PluginPermissionDefinition { Id = ModsWrite, Group = PluginPermissionGroups.Mods, IsHighRisk = true, IsReserved = true },
        new PluginPermissionDefinition { Id = DeploymentRead, Group = PluginPermissionGroups.Deployment },
        new PluginPermissionDefinition { Id = EventsReceive, Group = PluginPermissionGroups.Events },
        new PluginPermissionDefinition { Id = StorageRead, Group = PluginPermissionGroups.Storage },
        new PluginPermissionDefinition { Id = StorageWrite, Group = PluginPermissionGroups.Storage, IsHighRisk = true },
        new PluginPermissionDefinition { Id = ConfigWrite, Group = PluginPermissionGroups.Storage },
        new PluginPermissionDefinition { Id = AiUse, Group = PluginPermissionGroups.General, IsHighRisk = true, RequiresExplicitGrant = true },
        new PluginPermissionDefinition { Id = UiTheme, Group = PluginPermissionGroups.General },
        // OS 沙箱已据此决定是否放行出站网络：不是预留权限，且必须由用户显式授权
        new PluginPermissionDefinition { Id = Network, Group = PluginPermissionGroups.General, IsHighRisk = true, RequiresExplicitGrant = true },
        // Windows Job Object 据此放宽活跃进程数上限（1 + 用户配置的子进程数）
        new PluginPermissionDefinition { Id = Subprocesses, Group = PluginPermissionGroups.General, IsHighRisk = true, RequiresExplicitGrant = true },
        // AppContainer 据此授予 Steam 客户端与游戏目录的只读 ACL 及最小注册表读权限
        new PluginPermissionDefinition { Id = SteamAccess, Group = PluginPermissionGroups.General, IsHighRisk = true, RequiresExplicitGrant = true }
    };

    private static readonly Dictionary<string, PluginPermissionDefinition> ById = CreateIndex();

    /// <summary>“模组只读总权限”展开后的完整集合。</summary>
    public static IReadOnlyList<string> ModsReadBundle { get; } = new[]
    {
        ModsRead, ModFilesRead, ModResourcesRead, DeploymentRead
    };

    private static Dictionary<string, PluginPermissionDefinition> CreateIndex()
    {
        var index = new Dictionary<string, PluginPermissionDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in All)
        {
            index[definition.Id] = definition;
        }

        return index;
    }

    /// <summary>按规范标识查找权限定义；未知或空值返回 null。</summary>
    public static PluginPermissionDefinition? Find(string? permission)
    {
        if (string.IsNullOrWhiteSpace(permission))
        {
            return null;
        }

        return ById.TryGetValue(permission.Trim(), out var definition) ? definition : null;
    }

    public static bool IsKnown(string? permission) => Find(permission) is not null;

    public static bool IsHighRisk(string? permission) => Find(permission)?.IsHighRisk ?? false;

    public static bool RequiresExplicitGrant(string? permission) => Find(permission)?.RequiresExplicitGrant ?? false;

    /// <summary>
    /// 展开 manifest 请求的权限：<c>mods.read</c> 展开为元数据、文件、资源与部署四项只读权限；
    /// 其它权限归一化为规范写法后原样保留（未知名称不丢弃，界面会按自定义权限展示）。去重并保持顺序。
    /// </summary>
    public static IReadOnlyList<string> Expand(IEnumerable<string>? requested)
    {
        var result = new List<string>();
        if (requested is null)
        {
            return result;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in requested)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var id = raw.Trim();
            if (string.Equals(id, ModsRead, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var item in ModsReadBundle)
                {
                    Add(item);
                }

                continue;
            }

            Add(ById.TryGetValue(id, out var definition) ? definition.Id : id);
        }

        return result;

        void Add(string id)
        {
            if (seen.Add(id))
            {
                result.Add(id);
            }
        }
    }

    /// <summary>归一化权限模式（Sandbox / FullAccess）；无法识别时返回 null。</summary>
    public static string? NormalizeMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
        {
            return null;
        }

        var value = mode.Trim();
        if (string.Equals(value, SandboxMode, StringComparison.OrdinalIgnoreCase))
        {
            return SandboxMode;
        }

        if (string.Equals(value, FullAccessMode, StringComparison.OrdinalIgnoreCase))
        {
            return FullAccessMode;
        }

        return null;
    }
}
