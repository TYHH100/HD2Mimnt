using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.UI.Localization;

namespace HD2Mimnt.UI.ViewModels;

/// <summary>
/// 插件执行记录窗口的视图模型：一次性加载该插件的全部执行历史（命令与事件），
/// 支持手动刷新并给出总数、成功与失败统计。
/// </summary>
public partial class PluginExecutionHistoryViewModel : ObservableObject
{
    private readonly IPluginService _pluginService;

    [ObservableProperty]
    private string _pluginId = string.Empty;

    [ObservableProperty]
    private string _pluginName = string.Empty;

    [ObservableProperty]
    private ObservableCollection<PluginExecutionRecordViewModel> _records = new();

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public int TotalCount => Records.Count;
    public int SuccessCount => Records.Count(r => r.IsSuccess);
    public int FailedCount => Records.Count(r => r.IsFailed);
    public bool IsEmpty => Records.Count == 0;
    public bool HasRecords => Records.Count > 0;

    public string SummaryText =>
        UiLocalization.Current.Format("Plugin.Execution.Summary", TotalCount, SuccessCount, FailedCount);

    public PluginExecutionHistoryViewModel(IPluginService pluginService)
    {
        _pluginService = pluginService;
    }

    /// <summary>使用调用方已经取到的记录初始化，避免打开窗口时重复查询。</summary>
    public void Initialize(string pluginId, string pluginName, IEnumerable<PluginExecutionHistory> records)
    {
        PluginId = pluginId;
        PluginName = pluginName;
        Records = new ObservableCollection<PluginExecutionRecordViewModel>(
            records.Select(r => new PluginExecutionRecordViewModel(r)));
        StatusMessage = string.Empty;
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

        IsLoading = true;
        try
        {
            // limit = 0：返回该插件的全部执行记录
            var history = await _pluginService.GetExecutionHistoryAsync(PluginId, 0);
            Records = new ObservableCollection<PluginExecutionRecordViewModel>(
                history.Select(r => new PluginExecutionRecordViewModel(r)));
            StatusMessage = string.Empty;
        }
        catch (Exception ex)
        {
            StatusMessage = UiLocalization.Current.Format("Plugin.Execution.LoadFailed", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    partial void OnRecordsChanged(ObservableCollection<PluginExecutionRecordViewModel> value)
    {
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(SuccessCount));
        OnPropertyChanged(nameof(FailedCount));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasRecords));
        OnPropertyChanged(nameof(SummaryText));
    }
}

/// <summary>单条执行记录的展示模型：格式化时间、耗时与状态，并保留原始结果/错误文本。</summary>
public sealed class PluginExecutionRecordViewModel
{
    public string Command { get; }
    public string CommandDisplay { get; }
    public string Status { get; }
    public string StatusText { get; }
    public bool IsSuccess { get; }
    public bool IsFailed { get; }
    public string StartTimeText { get; }
    public string DurationText { get; }
    public string? Result { get; }
    public string? Error { get; }
    public bool HasResult { get; }
    public bool HasError { get; }

    public PluginExecutionRecordViewModel(PluginExecutionHistory history)
    {
        Command = history.Command;
        CommandDisplay = FormatCommand(history.Command);
        Status = history.Status;
        IsSuccess = string.Equals(history.Status, "Completed", StringComparison.OrdinalIgnoreCase);
        IsFailed = string.Equals(history.Status, "Failed", StringComparison.OrdinalIgnoreCase);
        StatusText = FormatStatus(history.Status);
        StartTimeText = ToDisplayTime(history.StartTime).ToString("yyyy-MM-dd HH:mm:ss");
        DurationText = FormatDuration(history.StartTime, history.EndTime);
        Result = string.IsNullOrWhiteSpace(history.Result) ? null : history.Result;
        Error = string.IsNullOrWhiteSpace(history.Error) ? null : history.Error;
        HasResult = Result is not null;
        HasError = Error is not null;
    }

    private static string FormatCommand(string command)
    {
        const string eventPrefix = "event:";
        return command.StartsWith(eventPrefix, StringComparison.OrdinalIgnoreCase)
            ? UiLocalization.Current.Format("Plugin.Execution.EventCommand", command[eventPrefix.Length..])
            : command;
    }

    private static string FormatStatus(string status)
    {
        if (string.Equals(status, "Completed", StringComparison.OrdinalIgnoreCase))
            return UiLocalization.Current["Plugin.Execution.StatusCompleted"];
        if (string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase))
            return UiLocalization.Current["Plugin.Execution.StatusFailed"];
        if (string.Equals(status, "Running", StringComparison.OrdinalIgnoreCase))
            return UiLocalization.Current["Plugin.Execution.StatusRunning"];
        if (string.Equals(status, "Pending", StringComparison.OrdinalIgnoreCase))
            return UiLocalization.Current["Plugin.Execution.StatusPending"];
        return status;
    }

    private static DateTime ToDisplayTime(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value;

    private static string FormatDuration(DateTime start, DateTime? end)
    {
        if (end is null) return "—";

        var duration = end.Value - start;
        if (duration < TimeSpan.Zero) duration = TimeSpan.Zero;

        return duration.TotalSeconds < 1
            ? UiLocalization.Current.Format("Plugin.Execution.DurationMs", (long)duration.TotalMilliseconds)
            : UiLocalization.Current.Format("Plugin.Execution.DurationSeconds", duration.TotalSeconds);
    }
}
