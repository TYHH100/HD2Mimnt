using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.PluginSDK;
using System.Collections.ObjectModel;

namespace HD2Mimnt.UI.ViewModels;

/// <summary>
/// ViewModel for plugin permission request dialog.
/// 同时用于安装时授权与插件管理页的权限编辑：权限模式（Sandbox / FullAccess）
/// 由开发者清单提供初始值，用户可在这里随时切换；细粒度权限逐项勾选。
/// </summary>
public partial class PluginPermissionDialogViewModel : ObservableObject
{
    [ObservableProperty]
    private string _pluginName = string.Empty;

    [ObservableProperty]
    private string _pluginVersion = string.Empty;

    [ObservableProperty]
    private string _pluginAuthor = string.Empty;

    [ObservableProperty]
    private string _pluginDescription = string.Empty;

    [ObservableProperty]
    private string _permissionMode = PluginPermissions.SandboxMode;

    [ObservableProperty]
    private string _permissionModeIcon = "Lock";

    [ObservableProperty]
    private ObservableCollection<PermissionItemViewModel> _requestedPermissions = new();

    [ObservableProperty]
    private ObservableCollection<CustomReadPathItemViewModel> _customReadPaths = new();

    [ObservableProperty]
    private string _newReadPathInput = string.Empty;

    /// <summary>仅管理模式下显示自定义只读位置编辑区。</summary>
    public bool ShowCustomReadPaths => IsManagementMode && !IsFullAccess;

    /// <summary>当前对话框中的自定义只读位置快照，保存时与数据库差量同步。</summary>
    public IReadOnlyList<PluginReadPath> SelectedCustomReadPaths => CustomReadPaths.Select(p => p.Model).ToList();

    [ObservableProperty]
    private bool _isFullAccess;

    [ObservableProperty]
    private bool _showWarning;

    [ObservableProperty]
    private string _warningMessage = string.Empty;

    [ObservableProperty]
    private bool _isManagementMode;

    private bool _suppressModeHandling;
    private bool _lastModeWasFullAccess;
    /// <summary>安装时清单是否声明了完全访问；只作为提示，默认仍按沙盒安装。</summary>
    private bool _requestedFullAccess;

    public PluginPermissionDialogResult Result { get; private set; } = PluginPermissionDialogResult.Deny;

    /// <summary>用户最终选择的权限模式（Sandbox / FullAccess）。</summary>
    public string SelectedPermissionMode =>
        IsFullAccess ? PluginPermissions.FullAccessMode : PluginPermissions.SandboxMode;

    /// <summary>权限模式的本地化展示值（用于徽标反查资源）。</summary>
    public string PermissionModeDisplay => IsFullAccess ? "Full Access" : "Sandbox";

    /// <summary>下拉框索引：0 = 沙盒，1 = 完全访问。供 ComboBox.SelectedIndex 双向绑定。</summary>
    public int PermissionModeIndex
    {
        get => IsFullAccess ? 1 : 0;
        set => PermissionMode = value == 1
            ? PluginPermissions.FullAccessMode
            : PluginPermissions.SandboxMode;
    }

    /// <summary>用户在对话框中勾选的权限集合，安装时按此结果授权。</summary>
    public IReadOnlyList<string> SelectedPermissions =>
        RequestedPermissions.Where(p => p.IsGranted).Select(p => p.Permission).ToList();

    /// <summary>用户在对话框中设置的子进程数上限；未勾选或未请求 subprocesses 时为 0。</summary>
    public int SelectedMaxChildProcesses =>
        RequestedPermissions.FirstOrDefault(p => p.HasProcessLimit) is { IsGranted: true } item
            ? Math.Clamp(item.MaxChildProcesses, 1, PluginPermissions.MaxAllowedChildProcesses)
            : 0;

    public PluginPermissionDialogViewModel()
    {
    }

    public void Initialize(string pluginName, string version, string author, string description,
        string permissionMode, IEnumerable<string> requestedPermissions)
    {
        PluginName = pluginName;
        PluginVersion = version;
        PluginAuthor = author;
        PluginDescription = description;
        IsManagementMode = false;

        // 安装时默认按沙盒：清单声明的完全访问只作为警示，必须由用户主动切换才生效
        _requestedFullAccess = PluginPermissions.NormalizeMode(permissionMode) == PluginPermissions.FullAccessMode;
        SetModeState(PluginPermissions.SandboxMode);

        RequestedPermissions.Clear();
        // mods.read 是模组只读总权限：安装对话框展开为元数据/文件/资源/部署四项，便于逐项勾选
        foreach (var permission in PluginPermissions.Expand(requestedPermissions))
        {
            // 安装时也允许逐项勾选：沙箱模式下默认勾选非敏感权限，
            // 敏感能力（AI 代理）始终默认不勾，必须用户主动选择。
            var editable = !IsFullAccess;
            var selected = editable && !IsSensitivePermission(permission);

            RequestedPermissions.Add(CreateItem(permission, selected, editable, PluginPermissions.DefaultMaxChildProcesses));
        }

        UpdateWarning();
    }

    public void InitializeManagement(PluginItemViewModel plugin, IEnumerable<PluginReadPath>? customReadPaths = null)
    {
        PluginName = plugin.Name;
        PluginVersion = plugin.Version;
        PluginAuthor = plugin.Author;
        PluginDescription = plugin.Description;
        IsManagementMode = true;
        _requestedFullAccess = false;

        var normalizedMode = PluginPermissions.NormalizeMode(plugin.PermissionMode) ?? PluginPermissions.SandboxMode;
        SetModeState(normalizedMode);

        RequestedPermissions.Clear();

        foreach (var permission in plugin.Permissions)
        {
            var limit = permission.Permission == PluginPermissions.Subprocesses && plugin.MaxChildProcesses > 0
                ? plugin.MaxChildProcesses
                : PluginPermissions.DefaultMaxChildProcesses;
            RequestedPermissions.Add(CreateItem(permission.Permission, permission.Granted, !IsFullAccess, limit));
        }

        // 已安装插件的清单可能早于这些权限引入；允许在权限页直接追加开启，无需重新安装
        if (!RequestedPermissions.Any(p => string.Equals(p.Permission, PluginPermissions.Subprocesses, StringComparison.OrdinalIgnoreCase)))
        {
            RequestedPermissions.Add(CreateItem(
                PluginPermissions.Subprocesses,
                isGranted: false,
                canEdit: !IsFullAccess,
                plugin.MaxChildProcesses > 0 ? plugin.MaxChildProcesses : PluginPermissions.DefaultMaxChildProcesses));
        }

        if (!RequestedPermissions.Any(p => string.Equals(p.Permission, PluginPermissions.SteamAccess, StringComparison.OrdinalIgnoreCase)))
        {
            RequestedPermissions.Add(CreateItem(
                PluginPermissions.SteamAccess,
                isGranted: false,
                canEdit: !IsFullAccess,
                PluginPermissions.DefaultMaxChildProcesses));
        }

        CustomReadPaths.Clear();
        if (customReadPaths is not null)
        {
            foreach (var readPath in customReadPaths) CustomReadPaths.Add(new CustomReadPathItemViewModel(readPath, RemoveCustomReadPath));
        }
        NewReadPathInput = string.Empty;
        OnPropertyChanged(nameof(ShowCustomReadPaths));

        UpdateWarning();
    }

    private void SetModeState(string mode)
    {
        _suppressModeHandling = true;
        PermissionMode = mode;
        _suppressModeHandling = false;

        IsFullAccess = string.Equals(mode, PluginPermissions.FullAccessMode, StringComparison.OrdinalIgnoreCase);
        PermissionModeIcon = IsFullAccess ? "Warning" : "Lock";
        _lastModeWasFullAccess = IsFullAccess;
    }

    private static PermissionItemViewModel CreateItem(string permission, bool isGranted, bool canEdit, int maxChildProcesses) => new()
    {
        Permission = permission,
        DisplayName = GetPermissionDisplayName(permission),
        Description = GetPermissionDescription(permission),
        Icon = GetPermissionIcon(permission),
        IsHighRisk = IsHighRiskPermission(permission),
        IsGranted = isGranted,
        CanEdit = canEdit,
        HasProcessLimit = string.Equals(permission, PluginPermissions.Subprocesses, StringComparison.OrdinalIgnoreCase),
        MaxChildProcesses = Math.Clamp(
            maxChildProcesses > 0 ? maxChildProcesses : PluginPermissions.DefaultMaxChildProcesses,
            1,
            PluginPermissions.MaxAllowedChildProcesses)
    };

    partial void OnPermissionModeChanged(string value)
    {
        if (_suppressModeHandling)
        {
            return;
        }

        var fullAccess = string.Equals(value, PluginPermissions.FullAccessMode, StringComparison.OrdinalIgnoreCase);
        var switchedFromFullAccess = _lastModeWasFullAccess && !fullAccess;
        IsFullAccess = fullAccess;
        PermissionModeIcon = fullAccess ? "Warning" : "Lock";
        _lastModeWasFullAccess = fullAccess;
        OnPropertyChanged(nameof(PermissionModeIndex));

        foreach (var item in RequestedPermissions)
        {
            item.CanEdit = !fullAccess;
            // 安装对话框从完全访问切回沙盒时，恢复非敏感权限的默认勾选，避免列表全空
            if (switchedFromFullAccess && !IsManagementMode && !IsSensitivePermission(item.Permission))
            {
                item.IsGranted = true;
            }
        }

        UpdateWarning();
    }

    partial void OnIsFullAccessChanged(bool value)
    {
        OnPropertyChanged(nameof(SelectedPermissionMode));
        OnPropertyChanged(nameof(PermissionModeDisplay));
        OnPropertyChanged(nameof(PermissionModeIndex));
        OnPropertyChanged(nameof(ShowCustomReadPaths));
    }

    private void UpdateWarning()
    {
        // 仅已授予的高风险权限触发警示，避免权限页常驻一条未启用的子进程警示
        var hasHighRisk = RequestedPermissions.Any(p => p.IsHighRisk && p.IsGranted);
        ShowWarning = IsFullAccess || hasHighRisk || (!IsManagementMode && _requestedFullAccess);
        if (IsFullAccess)
        {
            WarningMessage = IsManagementMode
                ? "完全访问模式绕过权限列表检查，只有可信插件才应保持此模式。"
                : "此插件请求完全访问模式，可不受限制地访问系统资源。仅允许可信来源的插件。";
        }
        else if (!IsManagementMode && _requestedFullAccess)
        {
            WarningMessage = "此插件请求完全访问模式，当前按沙盒安装。完全访问可不受限制地访问系统资源，仅允许可信来源的插件；确需时请手动切换。";
        }
        else if (hasHighRisk)
        {
            WarningMessage = "此插件请求潜在危险权限，请在允许前仔细检查。";
        }
        else
        {
            WarningMessage = IsManagementMode
                ? "修改权限后，插件下次访问资源时会按新的授权状态执行。"
                : string.Empty;
        }
    }

    [RelayCommand]
    private void AllowOnce(object? window)
    {
        Result = PluginPermissionDialogResult.AllowOnce;
        CloseWindow(window);
    }

    [RelayCommand]
    private void AllowAlways(object? window)
    {
        Result = PluginPermissionDialogResult.AllowAlways;
        CloseWindow(window);
    }

    [RelayCommand]
    private void Deny(object? window)
    {
        Result = PluginPermissionDialogResult.Deny;
        CloseWindow(window);
    }

    [RelayCommand]
    private void SavePermissions(object? window)
    {
        Result = PluginPermissionDialogResult.AllowAlways;
        CloseWindow(window);
    }

    [RelayCommand]
    private void CancelEdit(object? window)
    {
        Result = PluginPermissionDialogResult.Deny;
        CloseWindow(window);
    }

    /// <summary>把输入的绝对路径加入待保存的自定义只读位置列表；保存时由服务层校验与落库。</summary>
    [RelayCommand]
    private void AddCustomReadPath()
    {
        var path = NewReadPathInput.Trim();
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return;
        var full = Path.GetFullPath(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (CustomReadPaths.Any(p => string.Equals(p.Path, full, StringComparison.OrdinalIgnoreCase))) return;
        CustomReadPaths.Add(new CustomReadPathItemViewModel(new PluginReadPath
        {
            Path = full,
            IsDirectory = Directory.Exists(full)
        }, RemoveCustomReadPath));
        NewReadPathInput = string.Empty;
    }

    private void RemoveCustomReadPath(CustomReadPathItemViewModel item) => CustomReadPaths.Remove(item);

    private void CloseWindow(object? window)
    {
        if (window is Avalonia.Controls.Window w)
        {
            w.Close();
        }
    }

    private static string GetPermissionDisplayName(string permission)
    {
        return permission switch
        {
            "ReadModFiles" => "读取模组文件",
            "WriteModFiles" => "写入模组文件",
            "AccessNetwork" => "网络访问",
            "ExecuteProcesses" => "执行外部程序",
            "ReadDatabase" => "读取数据库",
            "WriteConfiguration" => "写入配置",
            "FileSystemAccess" => "文件系统访问",
            "RegistryAccess" => "注册表访问",
            PluginPermissions.ModsRead => "读取模组元数据",
            PluginPermissions.ModFilesRead => "读取模组文件",
            PluginPermissions.ModResourcesRead => "读取模组资源清单",
            PluginPermissions.ModsWrite => "修改模组（预留）",
            PluginPermissions.DeploymentRead => "读取部署与档案",
            PluginPermissions.EventsReceive => "接收宿主事件",
            PluginPermissions.StorageRead => "读取插件存储",
            PluginPermissions.StorageWrite => "写入插件存储",
            PluginPermissions.ConfigWrite => "写入配置",
            PluginPermissions.Network => "访问外部网络",
            PluginPermissions.Subprocesses => "启动子进程",
            PluginPermissions.SteamAccess => "访问 Steam 与游戏目录",
            PluginPermissions.AiUse or "UseAI" => "使用 AI（代理）",
            PluginPermissions.UiTheme => "更换界面主题",
            _ => permission
        };
    }

    private static string GetPermissionDescription(string permission)
    {
        return permission switch
        {
            "ReadModFiles" => "读取模组元数据和文件信息",
            "WriteModFiles" => "修改模组文件和元数据",
            "AccessNetwork" => "向外部服务发起网络请求",
            "ExecuteProcesses" => "运行外部程序和脚本",
            "ReadDatabase" => "查询模组库和配置文件数据",
            "WriteConfiguration" => "修改应用设置",
            "FileSystemAccess" => "读写插件目录之外的文件",
            "RegistryAccess" => "读取和修改 Windows 注册表",
            PluginPermissions.ModsRead => "读取模组列表、详情、分类、标签与搜索结果（不含文件内容）",
            PluginPermissions.ModFilesRead => "列出并读取模组内文件、计算哈希并比较两个模组的文件差异",
            PluginPermissions.ModResourcesRead => "读取补丁 TOC 资源清单与持久化的兼容性检查摘要",
            PluginPermissions.ModsWrite => "创建、修改或删除模组（宿主尚未提供该能力，当前为预留权限）",
            PluginPermissions.DeploymentRead => "查看配置档案、当前部署状态与部署计划预览（不写入游戏目录）",
            PluginPermissions.EventsReceive => "接收模组导入/删除、分析、部署前后等通知事件；事件不阻断主流程",
            PluginPermissions.StorageRead => "读取插件专用存储",
            PluginPermissions.StorageWrite => "写入插件专用存储",
            PluginPermissions.ConfigWrite => "修改插件配置",
            PluginPermissions.Network => "允许插件进程连接外部网络（OS 沙箱据此放行出站连接；沙箱不可用时无法限制联网）",
            PluginPermissions.Subprocesses => "允许插件创建额外子进程（例如随包采集器），可在下方限定最多数量；Windows 沙箱按该上限约束整个 Job 的活跃进程数",
            PluginPermissions.SteamAccess when !OperatingSystem.IsWindows() =>
                "当前平台不支持 Steam 采集权限：Linux 插件宿主无法加载 Windows 的 steam_api64.dll（游戏通过 Steam Play/Proton 运行也不改变宿主进程类型）；仍可在下方手动追加自定义只读位置",
            PluginPermissions.SteamAccess => "只只读放行 Steam 必需文件（steam.exe、steamclient64.dll 等）、steam_api64.dll 与《绝地潜兵 2》用户配置目录；可在下方手动追加自定义只读位置",
            PluginPermissions.AiUse or "UseAI" => "通过主程序代理调用 AI。插件只能提交提示词并获得文本结果，无法读取 API Key；若试图获取或外传密钥，插件会被立即终止并停用。",
            PluginPermissions.UiTheme => "用设计令牌覆盖配色、圆角与字号。插件不能写入样式代码，也不影响任何功能逻辑，可随时一键恢复默认主题。",
            _ => "自定义权限"
        };
    }

    private static string GetPermissionIcon(string permission)
    {
        return permission switch
        {
            "ReadModFiles" or PluginPermissions.ModsRead => "Logs",
            PluginPermissions.ModFilesRead => "Folder",
            PluginPermissions.ModResourcesRead => "Database",
            "WriteModFiles" or PluginPermissions.ModsWrite => "Edit",
            PluginPermissions.DeploymentRead => "Deploy",
            PluginPermissions.EventsReceive => "Bell",
            "AccessNetwork" or PluginPermissions.Network => "Globe",
            "ExecuteProcesses" or PluginPermissions.Subprocesses => "Code",
            PluginPermissions.SteamAccess => "Folder",
            "ReadDatabase" => "Database",
            "WriteConfiguration" or PluginPermissions.ConfigWrite => "Wrench",
            "FileSystemAccess" or PluginPermissions.StorageRead or PluginPermissions.StorageWrite => "Folder",
            "RegistryAccess" => "Settings",
            PluginPermissions.AiUse or "UseAI" => "Code",
            PluginPermissions.UiTheme => "Sliders",
            _ => "Lock"
        };
    }

    /// <summary>
    /// 敏感权限：即使沙箱安装也不默认勾选，必须用户主动选择。
    /// </summary>
    private static bool IsSensitivePermission(string permission)
        => PluginPermissions.RequiresExplicitGrant(permission) || permission is PluginPermissions.AiUse or "UseAI";

    private static bool IsHighRiskPermission(string permission)
    {
        if (PluginPermissions.IsHighRisk(permission))
        {
            return true;
        }

        return permission switch
        {
            "ExecuteProcesses" => true,
            "WriteModFiles" => true,
            "FileSystemAccess" => true,
            "RegistryAccess" => true,
            "mods.write" => true,
            "storage.write" => true,
            "ai.use" => true,
            "UseAI" => true,
            _ => false
        };
    }
}

/// <summary>
/// Individual permission item for display
/// </summary>
public partial class PermissionItemViewModel : ObservableObject
{
    [ObservableProperty]
    private string _permission = string.Empty;

    [ObservableProperty]
    private string _displayName = string.Empty;

    [ObservableProperty]
    private string _description = string.Empty;

    [ObservableProperty]
    private string _icon = string.Empty;

    [ObservableProperty]
    private bool _isHighRisk;

    [ObservableProperty]
    private bool _isGranted;

    [ObservableProperty]
    private bool _canEdit;

    /// <summary>该权限是否带有可调的子进程数量上限。</summary>
    [ObservableProperty]
    private bool _hasProcessLimit;

    [ObservableProperty]
    private int _maxChildProcesses = PluginPermissions.DefaultMaxChildProcesses;

    public int MinChildProcesses => 1;
    public int MaxAllowedChildProcesses => PluginPermissions.MaxAllowedChildProcesses;
    /// <summary>完全访问模式无沙箱配额，不显示数量调节。</summary>
    public bool ShowProcessLimit => HasProcessLimit && CanEdit;

    partial void OnHasProcessLimitChanged(bool value) => OnPropertyChanged(nameof(ShowProcessLimit));
    partial void OnCanEditChanged(bool value) => OnPropertyChanged(nameof(ShowProcessLimit));

    partial void OnMaxChildProcessesChanged(int value)
    {
        var clamped = Math.Clamp(value, MinChildProcesses, MaxAllowedChildProcesses);
        if (clamped != value) MaxChildProcesses = clamped;
    }
}

/// <summary>权限对话框中的自定义只读位置条目。</summary>
public sealed class CustomReadPathItemViewModel
{
    public CustomReadPathItemViewModel(PluginReadPath model, Action<CustomReadPathItemViewModel> remove)
    {
        Model = model;
        RemoveCommand = new RelayCommand(() => remove(this));
    }

    public PluginReadPath Model { get; }
    public string Path => Model.Path;
    public IRelayCommand RemoveCommand { get; }
}

/// <summary>
/// Result of plugin permission dialog
/// </summary>
public enum PluginPermissionDialogResult
{
    Deny,
    AllowOnce,
    AllowAlways
}
