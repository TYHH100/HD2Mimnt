using HD2Mimnt.Core.IPC;

namespace HD2Mimnt.Core.Interfaces;

/// <summary>
/// Plugin management service interface
/// </summary>
public interface IPluginService
{
    /// <summary>
    /// Install a plugin from manifest path
    /// </summary>
    Task<PluginOperationResult> InstallPluginAsync(string manifestPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// 按用户在权限对话框中的勾选安装插件。
    /// <paramref name="consent"/> 为 null 时沿用默认策略（沙箱模式自动授予非敏感权限）。
    /// </summary>
    Task<PluginOperationResult> InstallPluginAsync(
        string manifestPath,
        PluginInstallConsent? consent,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 解压插件压缩包到应用临时目录并定位 manifest.json，只做准备不安装。
    /// manifest 优先取压缩包根目录，其次恰好一个一层子目录；失败抛出异常并清理临时目录。
    /// 调用方必须在流程结束（安装成功、失败或用户取消）后调用
    /// <see cref="CleanupArchiveInstallAsync"/> 删除 <see cref="PluginArchivePreparation.ExtractDirectory"/>。
    /// </summary>
    Task<PluginArchivePreparation> PrepareArchiveInstallAsync(string archivePath, CancellationToken cancellationToken = default);

    /// <summary>删除 PrepareArchiveInstallAsync 产生的临时解压目录；幂等，清理失败不抛出。</summary>
    Task CleanupArchiveInstallAsync(string extractDirectory, CancellationToken cancellationToken = default);

    /// <summary>
    /// 启动插件宿主进程（启动前校验程序集哈希与安装记录一致）
    /// </summary>
    Task<PluginOperationResult> StartPluginAsync(string pluginId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Uninstall a plugin
    /// </summary>
    Task<PluginOperationResult> UninstallPluginAsync(string pluginId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Enable a plugin
    /// </summary>
    Task<PluginOperationResult> EnablePluginAsync(string pluginId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Disable a plugin
    /// </summary>
    Task<PluginOperationResult> DisablePluginAsync(string pluginId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get plugin by ID
    /// </summary>
    Task<Entities.Plugin?> GetPluginAsync(string pluginId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get all installed plugins
    /// </summary>
    Task<List<Entities.Plugin>> GetAllPluginsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Get enabled plugins
    /// </summary>
    Task<List<Entities.Plugin>> GetEnabledPluginsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Validate plugin manifest
    /// </summary>
    Task<PluginValidationResult> ValidateManifestAsync(string manifestPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Read the user-facing manifest metadata before installation.
    /// </summary>
    Task<PluginManifestPreview?> GetManifestPreviewAsync(string manifestPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Check if plugin has a specific permission
    /// </summary>
    Task<bool> CheckPermissionAsync(string pluginId, string permission, CancellationToken cancellationToken = default);

    /// <summary>
    /// Grant a permission to a plugin
    /// </summary>
    Task<PluginOperationResult> GrantPermissionAsync(string pluginId, string permission, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revoke a permission from a plugin
    /// </summary>
    Task<PluginOperationResult> RevokePermissionAsync(string pluginId, string permission, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get all permissions for a plugin
    /// </summary>
    Task<List<Entities.PluginPermission>> GetPluginPermissionsAsync(string pluginId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get commands declared by the plugin manifest. Available without starting the plugin process.
    /// </summary>
    Task<List<PluginCommandInfo>> GetPluginCommandsAsync(string pluginId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 汇总所有已启用插件在指定位置（如 <c>modContextMenu</c>）贡献的命令。
    /// 未授权的命令也会返回，由界面决定禁用还是隐藏。
    /// </summary>
    Task<List<PluginCommandContribution>> GetContributedCommandsAsync(
        string placement,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 汇总所有已启用插件的声明式界面贡献（页面 / 菜单 / 浮窗 / 主题），
    /// 并附带每个插件的权限授予状态，供界面判断入口是否可用。
    /// </summary>
    Task<List<PluginUiBundle>> GetUiContributionsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 汇总已启用插件声明的模型预览材质着色器贡献（manifest 的
    /// <c>modelPreview.materialShaderCommand</c>）。只返回清单通过安装锚点校验、
    /// 非纯网页形态、命令已在 <c>commands</c> 声明且所需权限已授予的插件；
    /// 结果按插件 Id 升序排列，调用方按需取第一个并执行其命令。
    /// </summary>
    Task<List<PluginModelPreviewContribution>> GetModelPreviewContributionsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Execute a plugin command
    /// </summary>
    Task<PluginOperationResult> ExecutePluginCommandAsync(string pluginId, string command, string? arguments = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// 修改已安装插件的权限模式（Sandbox / FullAccess）。模式由开发者清单声明为初始值，
    /// 用户可在插件管理中随时切换；切换会停止运行中的宿主，下次命令按新模式启动。
    /// </summary>
    Task<PluginOperationResult> SetPermissionModeAsync(string pluginId, string permissionMode, CancellationToken cancellationToken = default);

    /// <summary>
    /// 设置插件允许创建的额外子进程数（1 ~ <see cref="PluginSDK.PluginPermissions.MaxAllowedChildProcesses"/>，不含宿主自身）。
    /// 要求已授予 <see cref="PluginSDK.PluginPermissions.Subprocesses"/>；调整后会停止运行中的宿主，下次启动按新配额生效。
    /// </summary>
    Task<PluginOperationResult> SetMaxChildProcessesAsync(string pluginId, int maxChildProcesses, CancellationToken cancellationToken = default);

    /// <summary>读取用户在权限页为该插件手动添加的额外只读位置。</summary>
    Task<IReadOnlyList<HD2Mimnt.Core.Entities.PluginReadPath>> GetReadPathsAsync(string pluginId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 追加一个只读位置（文件或目录）；要求已授予 <see cref="PluginSDK.PluginPermissions.SteamAccess"/>，
    /// 且路径必须存在、为绝对路径、不落在系统目录或本应用数据目录内。修改后停止运行中的宿主。
    /// </summary>
    Task<PluginOperationResult> AddReadPathAsync(string pluginId, string path, CancellationToken cancellationToken = default);

    /// <summary>移除用户手动添加的只读位置；修改后停止运行中的宿主。</summary>
    Task<PluginOperationResult> RemoveReadPathAsync(string pluginId, string readPathId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 向单个插件投递宿主事件（导入/删除/部署/分析）。插件未启用、纯网页、未声明该事件时直接跳过并返回成功；
    /// 事件为通知型，失败或超时只记录日志与执行历史，不影响调用方主流程。
    /// </summary>
    Task<PluginOperationResult> ExecutePluginEventAsync(string pluginId, string eventName, string? payloadJson = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取插件的执行历史（按开始时间倒序分页）；<paramref name="limit"/> 小于等于 0 时从偏移量起返回剩余全部记录。
    /// </summary>
    Task<List<Entities.PluginExecutionHistory>> GetExecutionHistoryAsync(string pluginId, int limit = 100, int offset = 0, CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取插件的审计日志（按开始时间倒序分页），包含命令、事件、数据、AI、存储、配置、界面、主题、宿主与安全等全部操作；
    /// <paramref name="limit"/> 小于等于 0 时从偏移量起返回剩余全部记录。
    /// </summary>
    Task<List<Entities.PluginAuditEntry>> GetAuditEntriesAsync(string pluginId, int limit = 0, int offset = 0, CancellationToken cancellationToken = default);

    /// <summary>校验插件审计日志的哈希链与链头计数，检测是否被删除或篡改。</summary>
    Task<PluginAuditIntegrity> VerifyAuditIntegrityAsync(string pluginId, CancellationToken cancellationToken = default);

    /// <summary>手动清理插件审计记录；keepLatest &lt;= 0 时清空，否则保留最近 keepLatest 条。返回删除条数。</summary>
    Task<int> ClearAuditEntriesAsync(string pluginId, int keepLatest = 0, CancellationToken cancellationToken = default);

    /// <summary>手动清理插件执行历史；keepLatest &lt;= 0 时清空，否则保留最近 keepLatest 条。返回删除条数。</summary>
    Task<int> ClearExecutionHistoryAsync(string pluginId, int keepLatest = 0, CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取插件宿主当前的 OS 沙箱隔离状态（隔离方式、是否已隔离、降级原因）。
    /// 宿主未启动时返回未隔离并说明原因。
    /// </summary>
    PluginSandboxStatus GetSandboxStatus(string pluginId);

    /// <summary>
    /// 记录一次由主程序界面发起、不经过命令运行时的插件操作（如打开页面、应用主题）。
    /// </summary>
    Task RecordUiOperationAsync(
        string pluginId,
        string kind,
        string action,
        string? summary = null,
        string? detailJson = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Result of plugin manifest validation
/// </summary>
public class PluginValidationResult
{
    public bool IsValid { get; set; }
    public List<string> Errors { get; set; } = new();
    public List<string> Warnings { get; set; } = new();

    public static PluginValidationResult Valid()
    {
        return new PluginValidationResult { IsValid = true };
    }

    public static PluginValidationResult Invalid(params string[] errors)
    {
        return new PluginValidationResult
        {
            IsValid = false,
            Errors = errors.ToList()
        };
    }
}

/// <summary>
/// Command contributed by a plugin, as declared in its manifest.
/// </summary>
public sealed class PluginCommandInfo
{
    public string Name { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string? RequiredPermission { get; init; }

    /// <summary>命令出现的位置，取值见 PluginSDK 的 PluginCommandPlacements。</summary>
    public string Placement { get; init; } = "pluginPage";
}

/// <summary>
/// 跨插件汇总的一条命令贡献，附带来源插件与授权状态。
/// </summary>
public sealed class PluginCommandContribution
{
    public string PluginId { get; init; } = string.Empty;
    public string PluginName { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string? RequiredPermission { get; init; }

    /// <summary>所需权限是否已授予；未授权时界面应禁用或隐藏该入口。</summary>
    public bool IsPermissionGranted { get; init; } = true;
}

/// <summary>
/// 一条模型预览材质着色器贡献：已启用插件的 manifest 通过
/// <c>modelPreview.materialShaderCommand</c> 声明了提供预览材质着色器的命令。
/// </summary>
public sealed class PluginModelPreviewContribution
{
    public string PluginId { get; init; } = string.Empty;
    public string PluginName { get; init; } = string.Empty;

    /// <summary>提供预览材质着色器的命令名（已在插件 commands 中声明且权限满足）。</summary>
    public string Command { get; init; } = string.Empty;
}

/// <summary>
/// 安装时用户对权限的选择。
/// </summary>
public sealed class PluginInstallConsent
{
    /// <summary>true = 始终允许（写入数据库）；false = 仅本次允许（仅本进程有效）。</summary>
    public bool PersistGrants { get; init; } = true;

    /// <summary>用户在对话框中勾选的权限。</summary>
    public IReadOnlyCollection<string> GrantedPermissions { get; init; } = Array.Empty<string>();

    /// <summary>
    /// 用户显式选择的权限模式（Sandbox / FullAccess）；
    /// 为空时一律按 Sandbox 安装，manifest 声明的 FullAccess 不会直接生效。
    /// </summary>
    public string? PermissionMode { get; init; }

    /// <summary>用户在安装对话框中设置的子进程数上限（仅持久化授权时写入）。</summary>
    public int? MaxChildProcesses { get; init; }
}

/// <summary>
/// 压缩包安装准备结果：<see cref="ExtractDirectory"/> 是应用临时目录下的解压目录，
/// 由调用方在安装流程结束后经 <see cref="IPluginService.CleanupArchiveInstallAsync"/> 清理。
/// </summary>
public sealed class PluginArchivePreparation
{
    /// <summary>解压树中定位到的 manifest.json 绝对路径。</summary>
    public required string ManifestPath { get; init; }

    /// <summary>临时解压目录；安装流程结束后必须删除。</summary>
    public required string ExtractDirectory { get; init; }
}

public sealed class PluginManifestPreview
{
    public string Name { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string Author { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string PermissionMode { get; init; } = "Sandbox";
    public IReadOnlyList<string> RequestedPermissions { get; init; } = Array.Empty<string>();

    /// <summary>实现形态：dotnet 或 lua；用于安装对话框向用户交代“这个插件是脚本”。</summary>
    public string Kind { get; init; } = PluginSDK.PluginKinds.DotNet;
}

/// <summary>
/// 单个插件的界面贡献及其授权状态。
/// 界面只读这些声明，渲染完全由管理器负责。
/// </summary>
public sealed class PluginUiBundle
{
    public string PluginId { get; init; } = string.Empty;

    public string PluginName { get; init; } = string.Empty;

    public PluginSDK.PluginUiContributions Ui { get; init; } = new();

    /// <summary>插件包根目录；WebView2 页面只能从该目录内加载资源。</summary>
    public string ResourceRoot { get; init; } = string.Empty;

    /// <summary>当前已授予的权限集合（含本次会话授权）。</summary>
    public IReadOnlyCollection<string> GrantedPermissions { get; init; } = Array.Empty<string>();

    /// <summary>未声明权限视为无需授权；已授予则返回 true。</summary>
    public bool HasPermission(string? permission)
        => string.IsNullOrWhiteSpace(permission)
           || GrantedPermissions.Contains(permission, StringComparer.OrdinalIgnoreCase);

    /// <summary>安全解析 WebView2 页面入口；缺失、越界或非文件时返回 null。</summary>
    public string? ResolveWebEntryPath(PluginSDK.PluginPageContribution page)
    {
        if (!PluginSDK.PluginUiPageKinds.IsWebView2(page.Kind)
            || string.IsNullOrWhiteSpace(ResourceRoot)
            || string.IsNullOrWhiteSpace(page.Entry)
            || Path.IsPathRooted(page.Entry)
            || page.Entry.Contains(':'))
        {
            return null;
        }

        try
        {
            var path = IO.PathGuard.ResolveInsideRoot(
                ResourceRoot,
                Path.Combine(ResourceRoot, page.Entry),
                "WebView2 页面入口越出插件目录。");
            return File.Exists(path) ? path : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
