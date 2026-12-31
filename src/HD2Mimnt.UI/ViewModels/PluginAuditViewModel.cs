using System.Collections.ObjectModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.UI.Localization;

namespace HD2Mimnt.UI.ViewModels;

/// <summary>
/// 插件操作审计窗口的视图模型：按页加载审计记录并按需追加，避免海量记录一次性占满内存；
/// 按追踪标识把顶层操作与内部子调用组装成调用链，同时展示完整性校验结果。
/// </summary>
public partial class PluginAuditViewModel : ObservableObject
{
    /// <summary>单页条数；首屏与每次“加载更多”仅处理这一数量。</summary>
    public const int PageSize = 100;

    /// <summary>手动“清理旧记录”保留的最新条数。</summary>
    public const int ManualKeepLatest = 100;

    private readonly IPluginService _pluginService;
    private readonly List<PluginAuditEntry> _loadedEntries = new();
    private PluginAuditIntegrity? _integrity;

    [ObservableProperty]
    private string _pluginId = string.Empty;

    [ObservableProperty]
    private string _pluginName = string.Empty;

    [ObservableProperty]
    private ObservableCollection<PluginAuditTraceViewModel> _traces = new();

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _hasMore;

    [ObservableProperty]
    private bool _isConfirmingClear;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string _integrityText = string.Empty;

    [ObservableProperty]
    private bool _isIntegrityOk;

    [ObservableProperty]
    private bool _isIntegrityBroken;

    public int TotalEntries { get; private set; }
    public int TraceCount => Traces.Count;
    public int SensitiveCount { get; private set; }
    public int RedactedCount { get; private set; }
    public bool IsEmpty => TotalEntries == 0;
    public bool HasRecords => TotalEntries > 0;
    public bool HasIntegrityMessage => !string.IsNullOrWhiteSpace(IntegrityText);

    public string SummaryText => UiLocalization.Current.Format(
        "Plugin.Audit.Summary", TotalEntries, TraceCount, SensitiveCount, RedactedCount);

    public string ClearButtonText => IsConfirmingClear
        ? UiLocalization.Current["Plugin.Audit.ClearConfirm"]
        : UiLocalization.Current["Plugin.Audit.Clear"];

    partial void OnIsConfirmingClearChanged(bool value) => OnPropertyChanged(nameof(ClearButtonText));

    public PluginAuditViewModel(IPluginService pluginService)
    {
        _pluginService = pluginService;
    }

    /// <summary>使用调用方已经取到的首屏记录初始化，避免打开窗口时重复查询。</summary>
    public void Initialize(
        string pluginId,
        string pluginName,
        IEnumerable<PluginAuditEntry> entries,
        PluginAuditIntegrity? integrity)
    {
        PluginId = pluginId;
        PluginName = pluginName;
        StatusMessage = string.Empty;
        _loadedEntries.Clear();
        _loadedEntries.AddRange(entries);
        _integrity = integrity;
        Apply(_loadedEntries, integrity);
        UpdateHasMore();
    }

    public async Task LoadAsync(string pluginId, string pluginName)
    {
        PluginId = pluginId;
        PluginName = pluginName;
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (string.IsNullOrWhiteSpace(PluginId)) return;

        IsConfirmingClear = false;
        IsLoading = true;
        try
        {
            var entries = await _pluginService.GetAuditEntriesAsync(PluginId, PageSize, 0);

            PluginAuditIntegrity? integrity = null;
            try
            {
                integrity = await _pluginService.VerifyAuditIntegrityAsync(PluginId);
            }
            catch
            {
                // 完整性校验失败不阻断记录展示，由列表数据自行说明
            }

            _loadedEntries.Clear();
            _loadedEntries.AddRange(entries);
            _integrity = integrity;
            Apply(_loadedEntries, integrity);
            UpdateHasMore();
            StatusMessage = string.Empty;
        }
        catch (Exception ex)
        {
            StatusMessage = UiLocalization.Current.Format("Plugin.Audit.LoadFailed", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (!HasMore || IsLoading || string.IsNullOrWhiteSpace(PluginId)) return;

        IsLoading = true;
        try
        {
            var next = await _pluginService.GetAuditEntriesAsync(PluginId, PageSize, _loadedEntries.Count);
            if (next.Count > 0)
            {
                _loadedEntries.AddRange(next);
                Apply(_loadedEntries, _integrity);
            }

            UpdateHasMore();
            StatusMessage = string.Empty;
        }
        catch (Exception ex)
        {
            StatusMessage = UiLocalization.Current.Format("Plugin.Audit.LoadFailed", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private async Task TrimOldAsync()
    {
        if (IsLoading || string.IsNullOrWhiteSpace(PluginId)) return;

        IsLoading = true;
        try
        {
            var removed = await _pluginService.ClearAuditEntriesAsync(PluginId, ManualKeepLatest);
            await RefreshAsync();
            StatusMessage = removed > 0
                ? UiLocalization.Current.Format("Plugin.Audit.Cleaned", removed)
                : UiLocalization.Current["Plugin.Audit.NothingToClean"];
        }
        catch (Exception ex)
        {
            StatusMessage = UiLocalization.Current.Format("Plugin.Audit.LoadFailed", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private async Task ClearAsync()
    {
        if (IsLoading || string.IsNullOrWhiteSpace(PluginId)) return;

        if (!IsConfirmingClear)
        {
            IsConfirmingClear = true;
            return;
        }

        IsConfirmingClear = false;
        IsLoading = true;
        try
        {
            var removed = await _pluginService.ClearAuditEntriesAsync(PluginId, 0);
            await RefreshAsync();
            StatusMessage = removed > 0
                ? UiLocalization.Current.Format("Plugin.Audit.Cleaned", removed)
                : UiLocalization.Current["Plugin.Audit.NothingToClean"];
        }
        catch (Exception ex)
        {
            StatusMessage = UiLocalization.Current.Format("Plugin.Audit.LoadFailed", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void UpdateHasMore()
    {
        // 完整性校验通过时以链头总数精确判断；校验不可用时保守地按满页判断
        HasMore = _integrity is { Valid: true }
            ? _loadedEntries.Count < _integrity.EntryCount
            : _loadedEntries.Count >= PageSize;
    }

    private void Apply(IEnumerable<PluginAuditEntry>? entries, PluginAuditIntegrity? integrity)
    {
        var list = entries?.ToList() ?? new List<PluginAuditEntry>();

        var groups = list.GroupBy(
            e => string.IsNullOrWhiteSpace(e.TraceId) ? e.Id : e.TraceId,
            StringComparer.Ordinal);

        var traces = new List<PluginAuditTraceViewModel>();
        foreach (var group in groups)
        {
            var items = group.ToList();
            var rootEntry = items.FirstOrDefault(e => string.Equals(e.Id, group.Key, StringComparison.Ordinal))
                            ?? items.FirstOrDefault(e => string.IsNullOrWhiteSpace(e.ParentId))
                            ?? items.OrderBy(e => e.StartedAt).First();

            var children = items
                .Where(e => !ReferenceEquals(e, rootEntry))
                .OrderBy(e => e.StartedAt)
                .Select(e => new PluginAuditEntryViewModel(e, isChild: true))
                .ToList();

            traces.Add(new PluginAuditTraceViewModel(new PluginAuditEntryViewModel(rootEntry, isChild: false), children));
        }

        Traces = new ObservableCollection<PluginAuditTraceViewModel>(
            traces.OrderByDescending(t => t.Root.StartedAt));

        TotalEntries = list.Count;
        SensitiveCount = list.Count(e => e.IsSensitive);
        RedactedCount = list.Count(e => e.IsRedacted);
        ApplyIntegrity(integrity);
        NotifySummaryChanged();
    }

    private void ApplyIntegrity(PluginAuditIntegrity? integrity)
    {
        if (integrity is null)
        {
            IntegrityText = string.Empty;
            IsIntegrityOk = false;
            IsIntegrityBroken = false;
        }
        else if (integrity.Valid)
        {
            IntegrityText = UiLocalization.Current.Format("Plugin.Audit.IntegrityOk", integrity.EntryCount);
            IsIntegrityOk = true;
            IsIntegrityBroken = false;
        }
        else
        {
            var reason = string.IsNullOrWhiteSpace(integrity.Message)
                ? (integrity.BrokenIndex is { } index ? $"#{index}" : string.Empty)
                : integrity.Message;
            IntegrityText = UiLocalization.Current.Format("Plugin.Audit.IntegrityBroken", reason);
            IsIntegrityOk = false;
            IsIntegrityBroken = true;
        }

        OnPropertyChanged(nameof(HasIntegrityMessage));
    }

    private void NotifySummaryChanged()
    {
        OnPropertyChanged(nameof(TotalEntries));
        OnPropertyChanged(nameof(TraceCount));
        OnPropertyChanged(nameof(SensitiveCount));
        OnPropertyChanged(nameof(RedactedCount));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasRecords));
        OnPropertyChanged(nameof(SummaryText));
    }
}

/// <summary>一次顶层操作及其全部子调用组成的调用链。</summary>
public sealed class PluginAuditTraceViewModel : ObservableObject
{
    public PluginAuditTraceViewModel(PluginAuditEntryViewModel root, IEnumerable<PluginAuditEntryViewModel> children)
    {
        Root = root;
        Children = new ObservableCollection<PluginAuditEntryViewModel>(children);
    }

    public PluginAuditEntryViewModel Root { get; }

    public ObservableCollection<PluginAuditEntryViewModel> Children { get; }

    public bool HasChildren => Children.Count > 0;

    public bool HasNoChildren => !HasChildren;

    public string ChildCountText => UiLocalization.Current.Format("Plugin.Audit.Children", Children.Count);
}

/// <summary>单条审计记录的展示模型：格式化类别、状态、时间、耗时与详情 JSON。</summary>
public sealed partial class PluginAuditEntryViewModel : ObservableObject
{
    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    [ObservableProperty]
    private bool _isDetailExpanded;

    private string? _detailText;
    private bool _detailFormatted;

    public PluginAuditEntryViewModel(PluginAuditEntry entry, bool isChild)
    {
        Entry = entry;
        IsChild = isChild;
        KindText = FormatKind(entry.Kind);
        StatusText = FormatStatus(entry.Status);
        IsSuccess = string.Equals(entry.Status, PluginAuditStatuses.Success, StringComparison.OrdinalIgnoreCase);
        IsFailed = string.Equals(entry.Status, PluginAuditStatuses.Failed, StringComparison.OrdinalIgnoreCase);
        IsDenied = string.Equals(entry.Status, PluginAuditStatuses.Denied, StringComparison.OrdinalIgnoreCase);
        IsBlocked = string.Equals(entry.Status, PluginAuditStatuses.Blocked, StringComparison.OrdinalIgnoreCase);
        IsBadStatus = !IsSuccess;
        StartTimeText = ToDisplayTime(entry.StartedAt).ToString("yyyy-MM-dd HH:mm:ss.fff");
        DurationText = FormatDuration(entry.DurationMs);
    }

    /// <summary>仅当用户展开详情时才格式化 JSON，避免大量记录一次性加载时产生密集解析开销。</summary>
    partial void OnIsDetailExpandedChanged(bool value)
    {
        if (!value || _detailFormatted) return;

        _detailText = FormatDetail(Entry.DetailJson);
        _detailFormatted = true;
        OnPropertyChanged(nameof(DetailText));
    }

    public PluginAuditEntry Entry { get; }

    public bool IsChild { get; }

    public string Kind => Entry.Kind;

    public string KindText { get; }

    public string Action => Entry.Action;

    public string Summary => Entry.Summary;

    public string StatusText { get; }

    public bool IsSuccess { get; }

    public bool IsFailed { get; }

    public bool IsDenied { get; }

    public bool IsBlocked { get; }

    /// <summary>非成功状态（失败/拒绝/拦截）用于高亮徽标。</summary>
    public bool IsBadStatus { get; }

    public bool IsSensitive => Entry.IsSensitive;

    public bool IsRedacted => Entry.IsRedacted;

    public DateTime StartedAt => Entry.StartedAt;

    public string StartTimeText { get; }

    public string DurationText { get; }

    public string? DetailText => _detailText;

    public bool HasDetail => !string.IsNullOrWhiteSpace(Entry.DetailJson);

    private static string FormatKind(string kind) => kind.ToLowerInvariant() switch
    {
        PluginAuditKinds.Host => UiLocalization.Current["Plugin.Audit.KindHost"],
        PluginAuditKinds.Command => UiLocalization.Current["Plugin.Audit.KindCommand"],
        PluginAuditKinds.Event => UiLocalization.Current["Plugin.Audit.KindEvent"],
        PluginAuditKinds.Data => UiLocalization.Current["Plugin.Audit.KindData"],
        PluginAuditKinds.Ai => UiLocalization.Current["Plugin.Audit.KindAi"],
        PluginAuditKinds.Storage => UiLocalization.Current["Plugin.Audit.KindStorage"],
        PluginAuditKinds.Config => UiLocalization.Current["Plugin.Audit.KindConfig"],
        PluginAuditKinds.Ui => UiLocalization.Current["Plugin.Audit.KindUi"],
        PluginAuditKinds.Theme => UiLocalization.Current["Plugin.Audit.KindTheme"],
        PluginAuditKinds.Security => UiLocalization.Current["Plugin.Audit.KindSecurity"],
        _ => kind
    };

    private static string FormatStatus(string status)
    {
        if (string.Equals(status, PluginAuditStatuses.Success, StringComparison.OrdinalIgnoreCase))
            return UiLocalization.Current["Plugin.Audit.StatusSuccess"];
        if (string.Equals(status, PluginAuditStatuses.Failed, StringComparison.OrdinalIgnoreCase))
            return UiLocalization.Current["Plugin.Audit.StatusFailed"];
        if (string.Equals(status, PluginAuditStatuses.Denied, StringComparison.OrdinalIgnoreCase))
            return UiLocalization.Current["Plugin.Audit.StatusDenied"];
        if (string.Equals(status, PluginAuditStatuses.Blocked, StringComparison.OrdinalIgnoreCase))
            return UiLocalization.Current["Plugin.Audit.StatusBlocked"];
        return status;
    }

    private static DateTime ToDisplayTime(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value;

    private static string FormatDuration(long durationMs)
    {
        if (durationMs < 0) durationMs = 0;

        return durationMs < 1000
            ? UiLocalization.Current.Format("Plugin.Execution.DurationMs", durationMs)
            : UiLocalization.Current.Format("Plugin.Execution.DurationSeconds", durationMs / 1000.0);
    }

    private static string? FormatDetail(string? detailJson)
    {
        if (string.IsNullOrWhiteSpace(detailJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(detailJson);
            return JsonSerializer.Serialize(document.RootElement, PrettyJsonOptions);
        }
        catch (JsonException)
        {
            return detailJson;
        }
    }
}
