using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.IPC;
using TaskStatus = HD2Mimnt.Core.Entities.TaskStatus;

namespace HD2Mimnt.UI.ViewModels;

public partial class ModImportViewModel(ModService modService, SettingsService? settingsService = null,
    TaskService? taskService = null, ArchivePasswordService? passwords = null) : ObservableObject
{
    public ArchivePasswordsViewModel Passwords { get; } = new(passwords);
    private TaskCompletionSource<string>? _passwordRequest;
    [ObservableProperty] private bool _hasPasswordRequest;
    [ObservableProperty] private string _passwordArchive = "";

    [RelayCommand]
    private void SubmitPassword()
    {
        if (!string.IsNullOrEmpty(Passwords.Password)) _passwordRequest?.TrySetResult(Passwords.Password);
    }

    private async Task<string> RequestPasswordAsync(string name, CancellationToken token)
    {
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _passwordRequest = completion;
            PasswordArchive = name;
            HasPasswordRequest = true;
            IsIndeterminate = false;
        });
        try { return await completion.Task.WaitAsync(token); }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                HasPasswordRequest = false;
                _passwordRequest = null;
            });
        }
    }

    private CancellationTokenSource? _cancellation;
    private int _fileGeneration;
    private TaskCompletionSource? _hd2IrConfirmation;

    [ObservableProperty] private Hd2IrImportPreview? _pendingHd2Ir;
    public bool HasPendingHd2Ir => PendingHd2Ir != null;
    partial void OnPendingHd2IrChanged(Hd2IrImportPreview? value) => OnPropertyChanged(nameof(HasPendingHd2Ir));

    [RelayCommand]
    private void ConfirmHd2Ir() => _hd2IrConfirmation?.TrySetResult();

    private async Task ConfirmHd2IrAsync(Hd2IrImportPreview preview, CancellationToken token)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _hd2IrConfirmation = completion;
            PendingHd2Ir = preview;
            Step = "确认 HD2IAS 组件组合";
            IsIndeterminate = false;
        });
        try { await completion.Task.WaitAsync(token); }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                PendingHd2Ir = null;
                _hd2IrConfirmation = null;
            });
        }
    }

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelect), nameof(CanClose), nameof(CanCancel))]
    [NotifyCanExecuteChangedFor(nameof(CloseCommand), nameof(CancelCommand))]
    private bool _isImporting;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    private bool _isCancelling;
    [ObservableProperty] private bool _hasResult;
    [ObservableProperty] private string _currentFile = string.Empty;
    [ObservableProperty] private string _step = "选择要添加的模组";
    [ObservableProperty] private string _detail = "支持批量选择压缩包，也可以添加模组文件夹。";
    [ObservableProperty] private double _fileProgress;
    [ObservableProperty] private double _overallProgress;
    [ObservableProperty] private bool _isIndeterminate;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText), nameof(RemainingCount))]
    private int _totalCount;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText), nameof(RemainingCount))]
    private int _processedCount;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResultText))]
    private int _successCount;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResultText))]
    private int _failedCount;

    public ObservableCollection<string> Errors { get; } = new();

    /// <summary>整批导入后（自动加入当前配置时）的可选分组；不指定则保持追加到末尾。</summary>
    public ObservableCollection<ProfileGroupChoiceViewModel> ImportGroupChoices { get; } = new();

    [ObservableProperty]
    private bool _isImportGroupSelectionVisible;

    [ObservableProperty]
    private ProfileGroupChoiceViewModel? _selectedImportGroup;

    public Guid ImportGroupProfileId { get; private set; }

    public void ShowImportGroupSelection(Guid profileId, IEnumerable<ProfileSeparator> separators)
    {
        ImportGroupProfileId = profileId;
        ImportGroupChoices.Clear();
        foreach (var separator in separators.OrderBy(item => item.Order))
            ImportGroupChoices.Add(new ProfileGroupChoiceViewModel(separator.Id, separator.Name));
        SelectedImportGroup = ImportGroupChoices.FirstOrDefault();
        IsImportGroupSelectionVisible = false;
    }

    public void DismissImportGroupSelection()
    {
        IsImportGroupSelectionVisible = false;
        ImportGroupChoices.Clear();
        SelectedImportGroup = null;
        ImportGroupProfileId = Guid.Empty;
    }

    private readonly List<Guid> _importedIds = [];
    private readonly List<Guid> _newImportedIds = [];
    private readonly List<ModImportResult> _deploymentResults = [];
    private string _lastWorkerFile = string.Empty;
    /// <summary>本批次成功落库的模组 ID；新批次开始时清空。</summary>
    public IReadOnlyList<Guid> ImportedIds => _importedIds;
    /// <summary>本批次真正新增、可参与自动归组的模组 ID；同 GUID 更新不改变原配置归属。</summary>
    public IReadOnlyList<Guid> NewImportedIds => _newImportedIds;
    /// <summary>本批次触发自动增量部署的结果（含成功与失败提示），供导入完成后逐条发通知。</summary>
    public IReadOnlyList<ModImportResult> DeploymentResults => _deploymentResults;
    public bool CanSelect => !IsImporting;
    public bool CanClose => !IsImporting;
    public bool CanCancel => IsImporting && !IsCancelling;
    public int RemainingCount => Math.Max(0, TotalCount - ProcessedCount);
    public string CountText => $"已处理 {ProcessedCount} / {TotalCount} · 剩余 {RemainingCount} 个";
    public string ResultText => $"成功 {SuccessCount} 个 · 失败 {FailedCount} 个";
    public Task Completion { get; private set; } = Task.CompletedTask;

    public void Open()
    {
        if (!IsOpen && !IsImporting) { Reset(); Passwords.Reload(); }
        IsOpen = true;
    }

    private void Reset()
    {
        HasResult = false;
        Errors.Clear();
        DismissImportGroupSelection();
        _importedIds.Clear();
        _newImportedIds.Clear();
        _deploymentResults.Clear();
        TotalCount = ProcessedCount = SuccessCount = FailedCount = 0;
        FileProgress = OverallProgress = 0;
        CurrentFile = string.Empty;
        Step = "选择要添加的模组";
        Detail = "支持批量选择压缩包，也可以添加模组文件夹。";
        IsIndeterminate = IsCancelling = false;
    }

    [RelayCommand(CanExecute = nameof(CanClose))]
    private void Close() => IsOpen = false;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        IsCancelling = true;
        Step = "正在取消";
        Detail = "正在停止当前操作并清理临时文件，已添加的模组会保留。";
        _cancellation?.Cancel();
    }

    public Task ImportAsync(IEnumerable<string> paths, CancellationToken cancellationToken = default, ModPlatformLink? sourceLink = null,
        Func<Task>? prepareGroupSelection = null)
    {
        if (IsImporting) return Task.CompletedTask;
        var sources = paths.Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (sources.Count == 0) return Task.CompletedTask;
        Reset();
        TotalCount = sources.Count;
        IsOpen = IsImporting = true;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Completion = RunAsync(sources, _cancellation.Token, sourceLink, prepareGroupSelection);
        return Completion;
    }

    private async Task RunAsync(IReadOnlyList<string> sources, CancellationToken token, ModPlatformLink? sourceLink,
        Func<Task>? prepareGroupSelection)
    {
        if (prepareGroupSelection != null)
        {
            try { await prepareGroupSelection(); }
            catch { /* 分组选择失败时保持原追加逻辑 */ }
        }
        var cancelled = false;
        try
        {
            if (taskService != null)
            {
                cancelled = await RunInWorkerAsync(sources, token, sourceLink);
                return;
            }

            // 无任务服务（测试宿主）时保持进程内导入。
            using var passwordScope = PasswordAwareArchiveExtractor.BeginRequest(RequestPasswordAsync);
            foreach (var source in sources)
            {
                token.ThrowIfCancellationRequested();
                CurrentFile = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                FileProgress = 0;
                Step = "准备添加";
                Detail = source;
                var generation = ++_fileGeneration;
                var progress = new ImportProgress(value =>
                {
                    void Apply()
                    {
                        // 旧文件或已结束批次的排队回调不能覆盖新状态。
                        if (!IsImporting || IsCancelling || generation != _fileGeneration) return;
                        Step = value.Step;
                        Detail = value.Detail;
                        IsIndeterminate = value.IsIndeterminate;
                        FileProgress = Math.Clamp(value.Percentage, 0, 100);
                        OverallProgress = (ProcessedCount * 100d + FileProgress) / TotalCount;
                    }
                    if (Dispatcher.UIThread.CheckAccess()) Apply();
                    // 后台阶段完成前交付 UI，避免小文件所有阶段排队到批次结束才被丢弃。
                    else Dispatcher.UIThread.Invoke(Apply);
                });
                try
                {
                    var result = await Task.Run(() => modService.ImportModWithResultAsync(source, token, progress, sourceLink, ConfirmHd2IrAsync), token);
                    _importedIds.Add(result.Id);
                    if (!result.Updated) _newImportedIds.Add(result.Id);
                    if (!string.IsNullOrWhiteSpace(result.DeploymentMessage)) _deploymentResults.Add(result);
                    SuccessCount++;
                    FileProgress = 100;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    FailedCount++;
                    Errors.Add($"{CurrentFile}：{ex.Message}");
                }
                ++_fileGeneration;
                IsIndeterminate = false;
                ProcessedCount++;
                OverallProgress = ProcessedCount * 100d / TotalCount;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { cancelled = true; }
        finally
        {
            ++_fileGeneration;
            IsIndeterminate = false;
            HasResult = true;
            Step = cancelled ? "添加已取消" : FailedCount > 0 ? "添加结束，部分模组失败" : "添加完成";
            Detail = cancelled ? $"还有 {RemainingCount} 个未完成；已添加的模组会保留。" : "可关闭浮窗查看模组库，或继续添加。";
            IsImporting = IsCancelling = false;
            IsImportGroupSelectionVisible = ImportGroupChoices.Count > 0 && _newImportedIds.Count > 0;
            _cancellation?.Dispose();
            _cancellation = null;
            if (!cancelled && !token.IsCancellationRequested && FailedCount == 0 && Errors.Count == 0
                && !IsImportGroupSelectionVisible
                && settingsService?.GetSetting(SettingKeys.ImportAutoClose, false) == true)
                IsOpen = false;
        }
    }

    /// <summary>
    /// 导入在 HD2Mimnt.Worker 里执行；密码与 HD2IR 确认经 IPC 回到本浮窗，
    /// 进度百分比为整批进度，按 CurrentItem 变化统计已完成文件数。
    /// </summary>
    private async Task<bool> RunInWorkerAsync(IReadOnlyList<string> sources, CancellationToken token,
        ModPlatformLink? sourceLink)
    {
        var arguments = new Dictionary<string, string> { ["Paths"] = JsonSerializer.Serialize(sources) };
        if (sourceLink != null) arguments["SourceLink"] = JsonSerializer.Serialize(sourceLink);

        // Worker 冷启动要加载运行时并初始化服务，先显示不确定进度，避免浮层停在 0% 像卡死。
        Step = "准备添加";
        Detail = "正在启动后台导入进程...";
        IsIndeterminate = true;
        FileProgress = OverallProgress = 0;
        _lastWorkerFile = string.Empty;
        var progress = new Progress<TaskProgress>(p =>
        {
            if (!IsImporting || IsCancelling) return;
            if (!string.IsNullOrWhiteSpace(p.CurrentItem) &&
                !string.Equals(p.CurrentItem, _lastWorkerFile, StringComparison.Ordinal))
            {
                _lastWorkerFile = p.CurrentItem;
                CurrentFile = p.CurrentItem;
            }
            // Worker 每导入完一个文件才报“导入完成”，按它统计已处理数量。
            if (p.Stage == "导入完成")
                ProcessedCount = Math.Min(TotalCount, ProcessedCount + 1);
            if (!string.IsNullOrWhiteSpace(p.Stage)) Step = p.Stage;
            if (!string.IsNullOrWhiteSpace(p.Message)) Detail = p.Message;
            IsIndeterminate = false;
            FileProgress = Math.Clamp(p.Progress, 0, 100);
            OverallProgress = FileProgress;
        });

        var outcome = await taskService!.RunProcessTaskAsync("导入模组", "Import", arguments, progress,
            HandleWorkerPromptAsync, token);
        var imported = ParseImportedResults(outcome.Data);
        _importedIds.AddRange(imported.Select(item => item.Id));
        _newImportedIds.AddRange(imported.Where(item => !item.Updated).Select(item => item.Id));
        _deploymentResults.AddRange(imported.Where(item => !string.IsNullOrWhiteSpace(item.DeploymentMessage)));
        SuccessCount = imported.Count;
        foreach (var error in outcome.Task?.Errors ?? []) Errors.Add(error);

        var status = outcome.Task?.Status;
        if (status is TaskStatus.Cancelled or TaskStatus.ForceTerminated) return true;

        if (status is TaskStatus.Completed or TaskStatus.PartiallyFailed)
        {
            ProcessedCount = TotalCount;
            FileProgress = OverallProgress = 100;
            FailedCount = Math.Max(0, TotalCount - SuccessCount);
        }
        else
        {
            FailedCount = Math.Max(1, outcome.Task?.Errors.Count ?? 1);
            ProcessedCount = Math.Min(TotalCount, SuccessCount + FailedCount);
        }
        return false;
    }

    private async Task<WorkerPromptResponse> HandleWorkerPromptAsync(WorkerPromptRequest request,
        CancellationToken cancellationToken)
    {
        var token = _cancellation?.Token ?? cancellationToken;
        try
        {
            if (request.Kind == "Hd2IrConfirm")
            {
                var preview = string.IsNullOrWhiteSpace(request.Payload)
                    ? null : JsonSerializer.Deserialize<Hd2IrImportPreview>(request.Payload);
                if (preview != null) await ConfirmHd2IrAsync(preview, token);
                return new WorkerPromptResponse { RequestId = request.RequestId, Accepted = true };
            }

            var password = await RequestPasswordAsync(request.Title ?? string.Empty, token);
            return new WorkerPromptResponse { RequestId = request.RequestId, Accepted = true, Value = password };
        }
        catch (OperationCanceledException)
        {
            return new WorkerPromptResponse { RequestId = request.RequestId, Accepted = false };
        }
    }

    private static IReadOnlyList<ModImportResult> ParseImportedResults(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return [];
        try { return JsonSerializer.Deserialize<List<ModImportResult>>(data) ?? []; }
        catch (JsonException) { return []; }
    }

    private sealed class ImportProgress(Action<ModImportProgress> report) : IProgress<ModImportProgress>
    {
        public void Report(ModImportProgress value) => report(value);
    }
}
