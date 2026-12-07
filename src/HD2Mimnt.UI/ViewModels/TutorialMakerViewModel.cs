using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Tutorials;
using HD2Mimnt.UI.Localization;
using HD2Mimnt.UI.Services;

namespace HD2Mimnt.UI.ViewModels;

/// <summary>卡片方位下拉项；语言切换时整体重建。</summary>
public sealed record TutorialPlacementOption(TutorialCardPlacement Value, string Label);

/// <summary>
/// 功能引导制作器：逐步拾取界面区域、填写文案、编排顺序，并保存/导出可复用的教程配置。
/// 制作器本身不改动业务数据，只产出配置；预览通过主窗口覆盖层完成。
/// </summary>
public partial class TutorialMakerViewModel : ObservableObject
{
    private readonly TutorialDefinitionService _service;
    private readonly TutorialGuideCoordinator _coordinator;
    private TutorialDefinition _draft;
    private int _lastLocalizationRevision;

    public TutorialMakerViewModel(TutorialDefinitionService service, TutorialGuideCoordinator coordinator)
    {
        _service = service;
        _coordinator = coordinator;
        _draft = TutorialDefinitionService.CreateDraft(UiLocalization.Current["TutorialMaker.DefaultTitle"]);
        TutorialId = _draft.Id;
        TutorialTitle = _draft.Title;
        TutorialDescription = _draft.Description;
        _lastLocalizationRevision = UiLocalization.Current.Revision;
        BuildPlacementOptions();
        UiLocalization.Current.PropertyChanged += OnLocalizationChanged;
        _coordinator.PreviewEnded += OnPreviewEnded;
    }

    public ObservableCollection<TutorialStepItem> Steps { get; } = [];

    public ObservableCollection<TutorialSummary> Library { get; } = [];

    public ObservableCollection<TutorialPlacementOption> PlacementOptions { get; } = [];

    [ObservableProperty]
    private string _tutorialId = string.Empty;

    [ObservableProperty]
    private string _tutorialTitle = string.Empty;

    [ObservableProperty]
    private string _tutorialDescription = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedStep))]
    [NotifyCanExecuteChangedFor(nameof(RemoveStepCommand))]
    [NotifyCanExecuteChangedFor(nameof(MoveStepUpCommand))]
    [NotifyCanExecuteChangedFor(nameof(MoveStepDownCommand))]
    [NotifyCanExecuteChangedFor(nameof(DuplicateStepCommand))]
    [NotifyCanExecuteChangedFor(nameof(PickTargetCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearTargetCommand))]
    private TutorialStepItem? _selectedStep;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadSavedCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteSavedCommand))]
    private TutorialSummary? _selectedLibraryItem;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddStepCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartPreviewCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isPicking;

    [ObservableProperty]
    private bool _isPreviewing;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _isDirty;

    public bool HasSelectedStep => SelectedStep != null;

    public int SelectedStepIndex => SelectedStep == null ? 0 : Steps.IndexOf(SelectedStep);

    public string LibraryPath => _service.DirectoryPath;

    /// <summary>每次打开窗口时加载已保存列表。</summary>
    public async Task InitializeAsync()
    {
        await RefreshLibraryAsync();
        StatusMessage = UiLocalization.Current["TutorialMaker.Ready"];
    }

    [RelayCommand]
    private async Task RefreshLibraryAsync()
    {
        try
        {
            var items = await _service.ListAsync();
            var selectedId = SelectedLibraryItem?.Id;
            Library.Clear();
            foreach (var item in items) Library.Add(item);
            SelectedLibraryItem = Library.FirstOrDefault(item => item.Id == selectedId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = UiLocalization.Current.Format("TutorialMaker.LibraryReadFailed", ex.Message);
        }
    }

    [RelayCommand]
    private void NewTutorial()
    {
        _draft = TutorialDefinitionService.CreateDraft(UiLocalization.Current["TutorialMaker.DefaultTitle"]);
        TutorialId = _draft.Id;
        TutorialTitle = _draft.Title;
        TutorialDescription = _draft.Description;
        Steps.Clear();
        SelectedStep = null;
        IsDirty = false;
        StatusMessage = UiLocalization.Current["TutorialMaker.NewCreated"];
    }

    private bool CanAddStep() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanAddStep))]
    private void AddStep()
    {
        var item = TutorialStepItem.FromModel(new TutorialStepDefinition(), Steps.Count);
        var insertAt = SelectedStep == null ? Steps.Count : Steps.IndexOf(SelectedStep) + 1;
        Steps.Insert(insertAt, item);
        RefreshIndices();
        SelectedStep = item;
        IsDirty = true;
        NotifyStepCommands();
        StatusMessage = UiLocalization.Current["TutorialMaker.StepAdded"];
    }

    private bool CanRemoveStep() => SelectedStep != null && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRemoveStep))]
    private void RemoveStep()
    {
        if (SelectedStep is not { } item) return;
        var index = Steps.IndexOf(item);
        Steps.Remove(item);
        RefreshIndices();
        SelectedStep = Steps.Count == 0 ? null : Steps[Math.Clamp(index, 0, Steps.Count - 1)];
        IsDirty = true;
        NotifyStepCommands();
        StatusMessage = UiLocalization.Current["TutorialMaker.StepRemoved"];
    }

    private bool CanMoveStepUp() => SelectedStep != null && Steps.IndexOf(SelectedStep) > 0 && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanMoveStepUp))]
    private void MoveStepUp() => MoveSelected(-1);

    private bool CanMoveStepDown()
        => SelectedStep != null && Steps.IndexOf(SelectedStep) < Steps.Count - 1 && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanMoveStepDown))]
    private void MoveStepDown() => MoveSelected(1);

    private void MoveSelected(int offset)
    {
        if (SelectedStep is not { } item) return;
        var from = Steps.IndexOf(item);
        var to = Math.Clamp(from + offset, 0, Steps.Count - 1);
        if (from == to) return;
        Steps.Move(from, to);
        RefreshIndices();
        SelectedStep = item;
        IsDirty = true;
        NotifyStepCommands();
    }

    private bool CanDuplicateStep() => SelectedStep != null && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanDuplicateStep))]
    private void DuplicateStep()
    {
        if (SelectedStep is not { } item) return;
        var copy = TutorialStepItem.FromModel(item.ToModel(), Steps.IndexOf(item) + 1);
        copy.Id = Guid.NewGuid().ToString("N");
        copy.Title = item.Title;
        Steps.Insert(Steps.IndexOf(item) + 1, copy);
        RefreshIndices();
        SelectedStep = copy;
        IsDirty = true;
        NotifyStepCommands();
        StatusMessage = UiLocalization.Current["TutorialMaker.StepDuplicated"];
    }

    private bool CanPickTarget() => SelectedStep != null && !IsBusy && !IsPicking;

    /// <summary>隐藏制作器并进入拾取；结果写回当前步骤。</summary>
    [RelayCommand(CanExecute = nameof(CanPickTarget))]
    private async Task PickTargetAsync()
    {
        if (SelectedStep is not { } step) return;
        IsPicking = true;
        StatusMessage = UiLocalization.Current["TutorialMaker.Picking"];
        try
        {
            var result = await _coordinator.PickAsync();
            if (result == null)
            {
                StatusMessage = UiLocalization.Current["TutorialMaker.PickCancelled"];
                return;
            }

            step.ApplyPick(result);
            IsDirty = true;
            StatusMessage = UiLocalization.Current.Format("TutorialMaker.PickApplied", step.TargetSummary);
        }
        finally
        {
            IsPicking = false;
        }
    }

    private bool CanClearTarget() => SelectedStep != null && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanClearTarget))]
    private void ClearTarget()
    {
        if (SelectedStep is not { } step) return;
        step.ClearTarget();
        IsDirty = true;
        StatusMessage = UiLocalization.Current["TutorialMaker.TargetCleared"];
    }

    private bool CanStartPreview() => Steps.Count > 0 && !IsBusy && !IsPicking;

    [RelayCommand(CanExecute = nameof(CanStartPreview))]
    private void StartPreview()
    {
        if (Steps.Count == 0)
        {
            StatusMessage = UiLocalization.Current["TutorialMaker.NoSteps"];
            return;
        }

        var definition = BuildDefinition();
        var startIndex = SelectedStep == null ? 0 : Math.Max(0, Steps.IndexOf(SelectedStep));
        if (!_coordinator.StartPreview(definition, startIndex))
        {
            StatusMessage = UiLocalization.Current["TutorialMaker.PreviewUnavailable"];
            return;
        }

        IsPreviewing = true;
        StatusMessage = UiLocalization.Current["TutorialMaker.PreviewRunning"];
    }

    [RelayCommand]
    private void StopPreview()
    {
        _coordinator.StopPreview();
        IsPreviewing = false;
    }

    private bool CanSave() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        IsBusy = true;
        try
        {
            var definition = BuildDefinition();
            var result = await _service.SaveAsync(definition);
            if (!result.IsValid)
            {
                StatusMessage = DescribeIssues(result);
                return;
            }

            TutorialId = definition.Id;
            TutorialUpdatedText = definition.UpdatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            IsDirty = false;
            await RefreshLibraryAsync();
            StatusMessage = UiLocalization.Current.Format("TutorialMaker.SavedTo", definition.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            StatusMessage = UiLocalization.Current.Format("TutorialMaker.SaveFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
            NotifyStepCommands();
        }
    }

    [ObservableProperty]
    private string _tutorialUpdatedText = string.Empty;

    private bool CanLoadSaved() => SelectedLibraryItem != null && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanLoadSaved))]
    private async Task LoadSavedAsync()
    {
        if (SelectedLibraryItem is not { } summary) return;
        IsBusy = true;
        try
        {
            var definition = await _service.LoadAsync(summary.Id);
            ApplyDefinition(definition);
            StatusMessage = UiLocalization.Current.Format("TutorialMaker.Loaded", definition.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            StatusMessage = UiLocalization.Current.Format("TutorialMaker.LoadFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
            NotifyStepCommands();
        }
    }

    private bool CanDeleteSaved() => SelectedLibraryItem != null && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanDeleteSaved))]
    private async Task DeleteSavedAsync()
    {
        if (SelectedLibraryItem is not { } summary) return;
        IsBusy = true;
        try
        {
            await _service.DeleteAsync(summary.Id);
            StatusMessage = UiLocalization.Current.Format("TutorialMaker.Deleted", summary.Id);
            await RefreshLibraryAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = UiLocalization.Current.Format("TutorialMaker.DeleteFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
            NotifyStepCommands();
        }
    }

    /// <summary>供视图写入文件选择、读写失败等一次性提示。</summary>
    public void NotifyStatus(string message) => StatusMessage = message;

    /// <summary>导出当前草稿的 JSON 文本，由视图写入用户选择的位置。</summary>
    public string ExportJson() => _service.Export(BuildDefinition());

    /// <summary>导入 JSON 文本；失败时返回 null 并写入状态消息。</summary>
    public TutorialDefinition? ImportJson(string json)
    {
        try
        {
            var definition = _service.Import(json);
            ApplyDefinition(definition);
            IsDirty = true;
            StatusMessage = UiLocalization.Current.Format("TutorialMaker.Imported", definition.Steps.Count);
            return definition;
        }
        catch (InvalidDataException ex)
        {
            StatusMessage = UiLocalization.Current.Format("TutorialMaker.ImportFailed", ex.Message);
            return null;
        }
    }

    /// <summary>把当前编辑内容拼成一份完整配置，供预览、保存与导出共用。</summary>
    public TutorialDefinition BuildDefinition()
    {
        var definition = new TutorialDefinition
        {
            SchemaVersion = TutorialDefinition.CurrentSchemaVersion,
            Id = string.IsNullOrWhiteSpace(TutorialId) ? _draft.Id : TutorialId.Trim(),
            Title = TutorialTitle?.Trim() ?? string.Empty,
            Description = TutorialDescription?.Trim() ?? string.Empty,
            Author = _draft.Author,
            CreatedUtc = _draft.CreatedUtc,
            UpdatedUtc = _draft.UpdatedUtc,
            Steps = [.. Steps.Select(item => item.ToModel())]
        };
        return definition.Normalize();
    }

    private void ApplyDefinition(TutorialDefinition definition)
    {
        _draft = definition.Clone();
        TutorialId = _draft.Id;
        TutorialTitle = _draft.Title;
        TutorialDescription = _draft.Description;
        TutorialUpdatedText = _draft.UpdatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        Steps.Clear();
        for (var index = 0; index < _draft.Steps.Count; index++)
            Steps.Add(TutorialStepItem.FromModel(_draft.Steps[index], index));
        SelectedStep = Steps.FirstOrDefault();
        IsDirty = false;
        NotifyStepCommands();
    }

    private void RefreshIndices()
    {
        for (var index = 0; index < Steps.Count; index++) Steps[index].Index = index;
    }

    private void NotifyStepCommands()
    {
        AddStepCommand.NotifyCanExecuteChanged();
        RemoveStepCommand.NotifyCanExecuteChanged();
        MoveStepUpCommand.NotifyCanExecuteChanged();
        MoveStepDownCommand.NotifyCanExecuteChanged();
        DuplicateStepCommand.NotifyCanExecuteChanged();
        PickTargetCommand.NotifyCanExecuteChanged();
        ClearTargetCommand.NotifyCanExecuteChanged();
        StartPreviewCommand.NotifyCanExecuteChanged();
        SaveCommand.NotifyCanExecuteChanged();
        LoadSavedCommand.NotifyCanExecuteChanged();
        DeleteSavedCommand.NotifyCanExecuteChanged();
    }

    private static string DescribeIssues(TutorialValidationResult result)
    {
        var localization = UiLocalization.Current;
        var first = result.Issues[0];
        var reason = first.Code switch
        {
            TutorialValidationCode.EmptyTitle => localization["TutorialMaker.Issue.EmptyTitle"],
            TutorialValidationCode.EmptyBody => localization["TutorialMaker.Issue.EmptyBody"],
            TutorialValidationCode.MissingTarget => localization["TutorialMaker.Issue.MissingTarget"],
            TutorialValidationCode.InvalidRegion => localization["TutorialMaker.Issue.InvalidRegion"],
            TutorialValidationCode.DuplicateStepId => localization["TutorialMaker.Issue.DuplicateStepId"],
            _ => localization["TutorialMaker.Issue.Unknown"]
        };
        return localization.Format("TutorialMaker.ValidationFailed", result.Issues.Count, first.StepIndex + 1, reason);
    }

    private void BuildPlacementOptions()
    {
        var localization = UiLocalization.Current;
        var current = SelectedStep?.CardPlacement;
        PlacementOptions.Clear();
        PlacementOptions.Add(new(TutorialCardPlacement.Auto, localization["TutorialMaker.Placement.Auto"]));
        PlacementOptions.Add(new(TutorialCardPlacement.Top, localization["TutorialMaker.Placement.Top"]));
        PlacementOptions.Add(new(TutorialCardPlacement.Bottom, localization["TutorialMaker.Placement.Bottom"]));
        PlacementOptions.Add(new(TutorialCardPlacement.Left, localization["TutorialMaker.Placement.Left"]));
        PlacementOptions.Add(new(TutorialCardPlacement.Right, localization["TutorialMaker.Placement.Right"]));
        PlacementSelection = PlacementOptions.FirstOrDefault(option => option.Value == (current ?? TutorialCardPlacement.Auto));
    }

    /// <summary>下拉框选中项；写回当前步骤，切换步骤时反向同步。</summary>
    [ObservableProperty]
    private TutorialPlacementOption? _placementSelection;

    partial void OnPlacementSelectionChanged(TutorialPlacementOption? value)
    {
        if (value == null || SelectedStep == null) return;
        if (SelectedStep.CardPlacement == value.Value) return;
        SelectedStep.CardPlacement = value.Value;
        IsDirty = true;
    }

    partial void OnSelectedStepChanged(TutorialStepItem? value)
    {
        PlacementSelection = PlacementOptions.FirstOrDefault(
            option => option.Value == (value?.CardPlacement ?? TutorialCardPlacement.Auto));
        OnPropertyChanged(nameof(SelectedStepIndex));
        OnPropertyChanged(nameof(HasSelectedStep));
    }

    partial void OnIsPickingChanged(bool value) => NotifyStepCommands();

    partial void OnIsBusyChanged(bool value) => NotifyStepCommands();

    public void Detach()
    {
        UiLocalization.Current.PropertyChanged -= OnLocalizationChanged;
        _coordinator.PreviewEnded -= OnPreviewEnded;
        if (IsPreviewing) _coordinator.StopPreview();
        if (IsPicking) _coordinator.CancelPick();
    }

    private void OnLocalizationChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(UiLocalization.Revision)) return;
        var revision = UiLocalization.Current.Revision;
        if (revision == _lastLocalizationRevision) return;
        _lastLocalizationRevision = revision;
        BuildPlacementOptions();
        // 列表行与目标摘要含本地化占位文案，语言变化后整体刷新一次。
        foreach (var item in Steps) item.RefreshLocalizedText();
    }

    private void OnPreviewEnded(object? sender, EventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            IsPreviewing = false;
            StatusMessage = UiLocalization.Current["TutorialMaker.PreviewEnded"];
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            IsPreviewing = false;
            StatusMessage = UiLocalization.Current["TutorialMaker.PreviewEnded"];
        });
    }
}
