using CommunityToolkit.Mvvm.ComponentModel;

namespace HD2Mimnt.UI.ViewModels;

/// <summary>工具页左侧分类：<paramref name="Id"/> 用于入口自定义持久化，<paramref name="Name"/> 同时是列表显示文本与本地化源文本。</summary>
public sealed record ToolCategoryOption(string Id, string Name);

/// <summary>
/// 工具页左侧分类导航的状态（纯 UI 状态，内容仍由各子 ViewModel 提供）。
/// 分类可见性由「设置 → 入口自定义」与实验功能开关共同控制：隐藏项只从列表移除，不改变页面与命令。
/// </summary>
public partial class MoreViewModel : ObservableObject
{
    /// <summary>IAS 2.0 模型转换分类 ID；实验功能关闭时由宿主按此 ID 屏蔽。</summary>
    public const string Ias2CategoryId = "tools.ias2";

    /// <summary>全部工具分类，顺序即列表显示顺序；新增分类必须同时补稳定英文 Id，避免隐藏设置失效。</summary>
    public static IReadOnlyList<ToolCategoryOption> AllCategories { get; } = new[]
    {
        new ToolCategoryOption("tools.direct-download", "直链下载"),
        new ToolCategoryOption("tools.plugins", "插件"),
        new ToolCategoryOption("tools.mcp", "MCP 支持"),
        new ToolCategoryOption("tools.backup", "备份与恢复"),
        new ToolCategoryOption("tools.migration", "管理器迁移"),
        new ToolCategoryOption("tools.sound-fix", "音效修复"),
        new ToolCategoryOption("tools.mod-binary-search", "模组二分排查"),
        new ToolCategoryOption("tools.logs", "日志"),
        new ToolCategoryOption("tools.external-tools", "外部工具"),
        new ToolCategoryOption("tools.hd2cl", "HD2CL 角色库"),
        new ToolCategoryOption(Ias2CategoryId, "IAS 2.0 模型转换"),
        new ToolCategoryOption("tools.dev-tools", "开发工具")
    };

    private string[] _categories = AllCategories.Select(category => category.Name).ToArray();
    private HashSet<string> _hiddenEntries = new(StringComparer.Ordinal);
    private HashSet<string> _unavailableEntries = new(StringComparer.Ordinal);

    /// <summary>当前可见分类；入口自定义保存后整体替换并通知，ListBox 按新列表重绑。</summary>
    public string[] Categories => _categories;

    public bool HasVisibleCategories => _categories.Length > 0;

    [ObservableProperty]
    private string _selectedCategory = "插件";

    public bool IsPluginsVisible => SelectedCategory == "插件";
    public bool IsMcpVisible => SelectedCategory == "MCP 支持";
    public bool IsBackupVisible => SelectedCategory == "备份与恢复";
    public bool IsLogsVisible => SelectedCategory == "日志";
    public bool IsExternalToolsVisible => SelectedCategory == "外部工具";
    public bool IsHd2ClVisible => SelectedCategory == "HD2CL 角色库";
    public bool IsIas2Visible => SelectedCategory == "IAS 2.0 模型转换";
    public bool IsDevToolsVisible => SelectedCategory == "开发工具";
    public bool IsMigrationVisible => SelectedCategory == "管理器迁移";
    public bool IsDirectDownloadVisible => SelectedCategory == "直链下载";
    public bool IsSoundFixVisible => SelectedCategory == "音效修复";
    public bool IsModBinarySearchVisible => SelectedCategory == "模组二分排查";

    /// <summary>
    /// 按入口自定义的隐藏项过滤分类。当前分类被隐藏时退回第一个可见分类；
    /// 全部隐藏时保留空列表，由工具页显示恢复提示，导航入口本身不自动消失。
    /// </summary>
    public void ApplyHiddenEntries(IReadOnlyCollection<string> hiddenEntryIds)
    {
        _hiddenEntries = new HashSet<string>(hiddenEntryIds, StringComparer.Ordinal);
        RebuildCategories();
    }

    /// <summary>
    /// 屏蔽实验功能关闭时不该出现的分类；与入口自定义叠加，开关打开后恢复用户原先的选择。
    /// </summary>
    public void ApplyUnavailableEntries(IReadOnlyCollection<string> unavailableEntryIds)
    {
        _unavailableEntries = new HashSet<string>(unavailableEntryIds, StringComparer.Ordinal);
        RebuildCategories();
    }

    private void RebuildCategories()
    {
        var visible = AllCategories
            .Where(category => !_hiddenEntries.Contains(category.Id) && !_unavailableEntries.Contains(category.Id))
            .Select(category => category.Name).ToArray();
        if (visible.SequenceEqual(_categories)) return;

        var selected = SelectedCategory;
        _categories = visible;
        OnPropertyChanged(nameof(Categories));
        OnPropertyChanged(nameof(HasVisibleCategories));
        // 重绑 ItemsSource 会清空 ListBox 选中项；值没变时也补一次通知，让列表重新选中当前分类。
        var target = selected is not null && visible.Contains(selected)
            ? selected
            : visible.FirstOrDefault() ?? string.Empty;
        if (!string.Equals(SelectedCategory, target, StringComparison.Ordinal)) SelectedCategory = target;
        else OnPropertyChanged(nameof(SelectedCategory));
    }

    partial void OnSelectedCategoryChanged(string value)
    {
        OnPropertyChanged(nameof(IsPluginsVisible));
        OnPropertyChanged(nameof(IsMcpVisible));
        OnPropertyChanged(nameof(IsBackupVisible));
        OnPropertyChanged(nameof(IsLogsVisible));
        OnPropertyChanged(nameof(IsExternalToolsVisible));
        OnPropertyChanged(nameof(IsHd2ClVisible));
        OnPropertyChanged(nameof(IsIas2Visible));
        OnPropertyChanged(nameof(IsDevToolsVisible));
        OnPropertyChanged(nameof(IsMigrationVisible));
        OnPropertyChanged(nameof(IsDirectDownloadVisible));
        OnPropertyChanged(nameof(IsSoundFixVisible));
        OnPropertyChanged(nameof(IsModBinarySearchVisible));
    }
}
