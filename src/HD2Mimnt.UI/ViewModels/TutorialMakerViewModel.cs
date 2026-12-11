using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Tutorials;
using HD2Mimnt.UI.Controls;
using HD2Mimnt.UI.Localization;
using HD2Mimnt.UI.Services;

namespace HD2Mimnt.UI.ViewModels;

/// <summary>卡片方位下拉项；语言切换时整体重建。</summary>
public sealed record TutorialPlacementOption(TutorialCardPlacement Value, string Label);

/// <summary>演示场景下拉项；只列出已注册的场景，避免选了却没人实现。</summary>
public sealed record TutorialDemoKindOption(TutorialDemoKind Value, string Label);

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
    private TutorialStepItem? _observedStep;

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
        BuildDemoOptions();
        BuildActionOptions();
        UiLocalization.Current.PropertyChanged += OnLocalizationChanged;
        _coordinator.PreviewEnded += OnPreviewEnded;
        _coordinator.CardMoved += OnCardMoved;
    }

    public ObservableCollection<TutorialStepItem> Steps { get; } = [];

    public ObservableCollection<TutorialSummary> Library { get; } = [];

    public ObservableCollection<TutorialPlacementOption> PlacementOptions { get; } = [];

    public ObservableCollection<TutorialDemoKindOption> DemoKindOptions { get; } = [];

    /// <summary>动作类型下拉项；制作器在“添加动作”处让作者先选类型。</summary>
    public ObservableCollection<TutorialActionKindOption> ActionKindOptions { get; } = [];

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

    /// <summary>选中步骤勾选「无需目标区域」：开场介绍等步骤没有目标，拾取与高亮设置随之禁用。</summary>
    public bool IsTargetlessStep => SelectedStep?.NoTarget == true;

    /// <summary>选中步骤配了演示数据：显示 JSON 编辑区。</summary>
    public bool IsDemoSelected => SelectedStep?.HasDemo == true;

    /// <summary>选中步骤配了动作脚本：显示播放设置与动作列表。</summary>
    public bool HasActions => SelectedStep?.HasActions == true;

    /// <summary>新动作的默认类型；添加后回到「单击」，重复添加多个点击动作最省事。</summary>
    [ObservableProperty]
    private TutorialActionKindOption? _newActionKindSelection;

    /// <summary>当前场景不要求数据（虚拟模组入列）：JSON 可留空，留空时用内置示例模组。</summary>
    public bool IsDemoDataOptional => SelectedStep is { HasDemo: true } step
        && !TutorialDemoKinds.RequiresData(step.DemoKind);

    /// <summary>选中步骤为自由定位时，界面显示“预览中可直接拖动卡片”的提示。</summary>
    public bool IsFreePlacementSelected => SelectedStep?.CardPlacement == TutorialCardPlacement.Free;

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
        var copy = TutorialStepItem.FromModel(item.ToModel(), Steps.IndexOf(item) + 1, ActionKindOptions);
        copy.Id = Guid.NewGuid().ToString("N");
        copy.Title = item.Title;
        Steps.Insert(Steps.IndexOf(item) + 1, copy);
        RefreshIndices();
        SelectedStep = copy;
        IsDirty = true;
        NotifyStepCommands();
        StatusMessage = UiLocalization.Current["TutorialMaker.StepDuplicated"];
    }

    private bool CanPickTarget()
        => SelectedStep != null && SelectedStep.HasTarget && !IsBusy && !IsPicking;

    /// <summary>隐藏制作器并进入拾取；结果写回当前步骤。</summary>
    [RelayCommand(CanExecute = nameof(CanPickTarget))]
    private async Task PickTargetAsync()
    {
        if (SelectedStep is not { } step) return;
        IsPicking = true;
        StatusMessage = UiLocalization.Current["TutorialMaker.Picking"];
        try
        {
            // 先把该步骤的演示数据注入，否则拾取时看不到虚拟模组/详情面板，
            // 框出来的区域在预览里自然对不上注入后的界面。
            var result = await _coordinator.PickAsync(step.ToDemo());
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

    // ── 操作演示动作 ──

    private bool CanEditActions() => SelectedStep != null && !IsBusy && !IsPicking;

    /// <summary>给当前步骤追加一个动作；起点默认为空＝跟随步骤目标。</summary>
    [RelayCommand(CanExecute = nameof(CanEditActions))]
    private void AddAction()
    {
        if (SelectedStep is not { } step) return;
        var kind = NewActionKindSelection?.Value ?? TutorialActionKind.Click;
        step.Actions.Add(new TutorialActionItem(kind, ActionKindOptions));
        step.NotifyActionsChanged();
        IsDirty = true;
        OnPropertyChanged(nameof(HasActions));
        StatusMessage = UiLocalization.Current.Format(
            "TutorialMaker.ActionAdded", TutorialActionItem.KindLabelOf(kind));
    }

    [RelayCommand(CanExecute = nameof(CanEditActions))]
    private void RemoveAction(TutorialActionItem? action)
    {
        if (SelectedStep is not { } step || action == null) return;
        if (!step.Actions.Remove(action)) return;
        step.NotifyActionsChanged();
        IsDirty = true;
        OnPropertyChanged(nameof(HasActions));
        StatusMessage = UiLocalization.Current["TutorialMaker.ActionRemoved"];
    }

    [RelayCommand(CanExecute = nameof(CanEditActions))]
    private void MoveActionUp(TutorialActionItem? action) => MoveAction(action, -1);

    [RelayCommand(CanExecute = nameof(CanEditActions))]
    private void MoveActionDown(TutorialActionItem? action) => MoveAction(action, 1);

    private void MoveAction(TutorialActionItem? action, int offset)
    {
        if (SelectedStep is not { } step || action == null) return;
        var from = step.Actions.IndexOf(action);
        if (from < 0) return;
        var to = Math.Clamp(from + offset, 0, step.Actions.Count - 1);
        if (from == to) return;
        step.Actions.Move(from, to);
        IsDirty = true;
    }

    /// <summary>拾取动作起点；取消时保持原值。</summary>
    [RelayCommand(CanExecute = nameof(CanEditActions))]
    private async Task PickActionSourceAsync(TutorialActionItem? action)
    {
        if (SelectedStep is not { } step || action == null || IsPicking) return;
        IsPicking = true;
        StatusMessage = UiLocalization.Current["TutorialMaker.Picking"];
        try
        {
            var result = await _coordinator.PickAsync(step.ToDemo());
            if (result == null)
            {
                StatusMessage = UiLocalization.Current["TutorialMaker.PickCancelled"];
                return;
            }

            action.ApplySourcePick(result);
            IsDirty = true;
            StatusMessage = DescribeActionPick(step, result, action.SourceSummary);
        }
        finally
        {
            IsPicking = false;
        }
    }

    /// <summary>拾取拖动终点；只对拖动动作有意义。</summary>
    [RelayCommand(CanExecute = nameof(CanEditActions))]
    private async Task PickActionDestinationAsync(TutorialActionItem? action)
    {
        if (SelectedStep is not { } step || action == null || !action.IsDrag || IsPicking) return;
        IsPicking = true;
        StatusMessage = UiLocalization.Current["TutorialMaker.Picking"];
        try
        {
            var result = await _coordinator.PickAsync(step.ToDemo());
            if (result == null)
            {
                StatusMessage = UiLocalization.Current["TutorialMaker.PickCancelled"];
                return;
            }

            action.ApplyDestinationPick(result);
            IsDirty = true;
            StatusMessage = DescribeActionPick(step, result, action.DestinationSummary);
        }
        finally
        {
            IsPicking = false;
        }
    }

    /// <summary>
    /// 动作目标落在别页时提示出来：预览一次只停在一个页面，跨页的动作会被跳过，
    /// 否则作者只会看到“动画没播”，找不到原因。步骤还没记页号时顺手补上，预览才能切到这一页。
    /// </summary>
    private static string DescribeActionPick(TutorialStepItem step, TutorialPickResult result, string summary)
    {
        var localization = UiLocalization.Current;
        if (step.PageIndex is null && result.PageIndex is { } firstPage) step.PageIndex = firstPage;

        if (step.PageIndex is { } stepPage && result.PageIndex is { } pickedPage && pickedPage != stepPage)
            return localization.Format("TutorialMaker.ActionPickOtherPage", pickedPage, stepPage);

        return localization.Format("TutorialMaker.ActionPickApplied", summary);
    }

    /// <summary>清掉拖动终点，回到“演不出来”的状态便于重新拾取。</summary>
    [RelayCommand(CanExecute = nameof(CanEditActions))]
    private void ClearActionDestination(TutorialActionItem? action)
    {
        if (action == null) return;
        action.ClearDestination();
        IsDirty = true;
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
            Steps.Add(TutorialStepItem.FromModel(_draft.Steps[index], index, ActionKindOptions));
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
        AddActionCommand.NotifyCanExecuteChanged();
        RemoveActionCommand.NotifyCanExecuteChanged();
        MoveActionUpCommand.NotifyCanExecuteChanged();
        MoveActionDownCommand.NotifyCanExecuteChanged();
        PickActionSourceCommand.NotifyCanExecuteChanged();
        PickActionDestinationCommand.NotifyCanExecuteChanged();
        ClearActionDestinationCommand.NotifyCanExecuteChanged();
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
            TutorialValidationCode.MissingDemoData => localization["TutorialMaker.Issue.MissingDemoData"],
            TutorialValidationCode.InvalidDemoData => localization["TutorialMaker.Issue.InvalidDemoData"],
            TutorialValidationCode.IncompleteAction => localization["TutorialMaker.Issue.IncompleteAction"],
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
        PlacementOptions.Add(new(TutorialCardPlacement.Center, localization["TutorialMaker.Placement.Center"]));
        PlacementOptions.Add(new(TutorialCardPlacement.Top, localization["TutorialMaker.Placement.Top"]));
        PlacementOptions.Add(new(TutorialCardPlacement.Bottom, localization["TutorialMaker.Placement.Bottom"]));
        PlacementOptions.Add(new(TutorialCardPlacement.Left, localization["TutorialMaker.Placement.Left"]));
        PlacementOptions.Add(new(TutorialCardPlacement.Right, localization["TutorialMaker.Placement.Right"]));
        PlacementOptions.Add(new(TutorialCardPlacement.TopLeft, localization["TutorialMaker.Placement.TopLeft"]));
        PlacementOptions.Add(new(TutorialCardPlacement.TopRight, localization["TutorialMaker.Placement.TopRight"]));
        PlacementOptions.Add(new(TutorialCardPlacement.BottomLeft, localization["TutorialMaker.Placement.BottomLeft"]));
        PlacementOptions.Add(new(TutorialCardPlacement.BottomRight, localization["TutorialMaker.Placement.BottomRight"]));
        PlacementOptions.Add(new(TutorialCardPlacement.Free, localization["TutorialMaker.Placement.Free"]));
        PlacementSelection = PlacementOptions.FirstOrDefault(option => option.Value == (current ?? TutorialCardPlacement.Auto));
    }

    /// <summary>重建演示场景下拉：只有真正注册了实现的场景才可选。</summary>
    private void BuildDemoOptions()
    {
        var current = SelectedStep?.DemoKind ?? TutorialDemoKind.None;
        DemoKindOptions.Clear();
        DemoKindOptions.Add(new(TutorialDemoKind.None, UiLocalization.Current["TutorialMaker.Demo.None"]));
        foreach (var kind in _coordinator.SupportedDemoKinds)
        {
            if (kind == TutorialDemoKind.None) continue;
            DemoKindOptions.Add(new(kind, DemoLabel(kind)));
        }

        DemoKindSelection = DemoKindOptions.FirstOrDefault(option => option.Value == current)
            ?? DemoKindOptions.FirstOrDefault();
    }

    private static string DemoLabel(TutorialDemoKind kind) => kind switch
    {
        TutorialDemoKind.ModDetail => UiLocalization.Current["TutorialMaker.Demo.ModDetail"],
        TutorialDemoKind.ModelPreview => UiLocalization.Current["TutorialMaker.Demo.ModelPreview"],
        TutorialDemoKind.ModListed => UiLocalization.Current["TutorialMaker.Demo.ModListed"],
        _ => UiLocalization.Current["TutorialMaker.Demo.None"]
    };

    /// <summary>重建动作类型下拉：类型顺序固定为移动 → 点击 → 双击 → 拖拽 → 滚动 → 等待。</summary>
    private void BuildActionOptions()
    {
        var current = NewActionKindSelection?.Value ?? TutorialActionKind.Click;
        ActionKindOptions.Clear();
        foreach (var kind in Enum.GetValues<TutorialActionKind>())
            ActionKindOptions.Add(new TutorialActionKindOption(kind, TutorialActionItem.KindLabelOf(kind)));

        NewActionKindSelection = ActionKindOptions.FirstOrDefault(option => option.Value == current)
            ?? ActionKindOptions.FirstOrDefault();
        foreach (var step in Steps)
            foreach (var action in step.Actions)
                action.SyncKindOptions();
    }

    /// <summary>
    /// 写入一份导入的演示数据。当前步骤还没选场景时自动切到首个可用场景，
    /// 否则文本填进去却看不到内容，容易以为导入失败。
    /// </summary>
    public void ApplyImportedDemoJson(string json)
    {
        if (SelectedStep is not { } step) return;
        step.DemoJson = json.Trim();
        if (step.DemoKind == TutorialDemoKind.None)
        {
            var fallback = DemoKindOptions.FirstOrDefault(option => option.Value != TutorialDemoKind.None);
            if (fallback != null)
            {
                step.DemoKind = fallback.Value;
                DemoKindSelection = fallback;
            }
        }

        IsDirty = true;
        StatusMessage = step.IsDemoJsonValid
            ? UiLocalization.Current["TutorialMaker.DemoImported"]
            : UiLocalization.Current["TutorialMaker.DemoInvalidJson"];
    }

    /// <summary>清空当前步骤的演示数据，保留场景选择（换一份数据时不用重新选）。</summary>
    public void ClearDemoJson()
    {
        if (SelectedStep is not { } step) return;
        step.DemoJson = string.Empty;
        IsDirty = true;
        StatusMessage = UiLocalization.Current["TutorialMaker.DemoCleared"];
    }

    /// <summary>下拉框选中项；写回当前步骤，切换步骤时反向同步。</summary>
    [ObservableProperty]
    private TutorialPlacementOption? _placementSelection;

    /// <summary>演示场景选中项；写回当前步骤。</summary>
    [ObservableProperty]
    private TutorialDemoKindOption? _demoKindSelection;

    partial void OnDemoKindSelectionChanged(TutorialDemoKindOption? value)
    {
        if (value == null || SelectedStep == null) return;
        if (SelectedStep.DemoKind == value.Value) return;
        SelectedStep.DemoKind = value.Value;
        IsDirty = true;
    }

    partial void OnPlacementSelectionChanged(TutorialPlacementOption? value)
    {
        if (value == null || SelectedStep == null) return;
        if (SelectedStep.CardPlacement == value.Value) return;
        SelectedStep.CardPlacement = value.Value;
        IsDirty = true;
        OnPropertyChanged(nameof(IsFreePlacementSelected));
    }

    partial void OnSelectedStepChanged(TutorialStepItem? value)
    {
        if (_observedStep != null) _observedStep.PropertyChanged -= OnSelectedStepPropertyChanged;
        _observedStep = value;
        if (_observedStep != null) _observedStep.PropertyChanged += OnSelectedStepPropertyChanged;

        PlacementSelection = PlacementOptions.FirstOrDefault(
            option => option.Value == (value?.CardPlacement ?? TutorialCardPlacement.Auto));
        DemoKindSelection = DemoKindOptions.FirstOrDefault(
            option => option.Value == (value?.DemoKind ?? TutorialDemoKind.None));
        OnPropertyChanged(nameof(SelectedStepIndex));
        OnPropertyChanged(nameof(HasSelectedStep));
        OnPropertyChanged(nameof(IsTargetlessStep));
        OnPropertyChanged(nameof(IsDemoSelected));
        OnPropertyChanged(nameof(IsDemoDataOptional));
        OnPropertyChanged(nameof(IsFreePlacementSelected));
        OnPropertyChanged(nameof(HasActions));
    }

    /// <summary>
    /// 勾选「无需目标区域」会改变拾取命令的可用性；步骤对象自己改状态时命令不会自动重算，
    /// 这里跟踪选中步骤的属性变化补一次通知。
    /// </summary>
    private void OnSelectedStepPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TutorialStepItem.HasTarget))
        {
            PickTargetCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(IsTargetlessStep));
        }

        if (e.PropertyName == nameof(TutorialStepItem.HasDemo))
            OnPropertyChanged(nameof(IsDemoSelected));

        // 步骤里增删动作时集合本身不通知 VM，靠步骤对象转发一次状态变化。
        if (e.PropertyName == nameof(TutorialStepItem.HasActions))
            OnPropertyChanged(nameof(HasActions));

        // 切换场景会改变“数据是否必填”：入列场景可留空，切走后又变回必填。
        if (e.PropertyName is nameof(TutorialStepItem.DemoKind) or nameof(TutorialStepItem.HasDemo))
            OnPropertyChanged(nameof(IsDemoDataOptional));
    }

    partial void OnIsPickingChanged(bool value) => NotifyStepCommands();

    partial void OnIsBusyChanged(bool value) => NotifyStepCommands();

    public void Detach()
    {
        UiLocalization.Current.PropertyChanged -= OnLocalizationChanged;
        _coordinator.PreviewEnded -= OnPreviewEnded;
        _coordinator.CardMoved -= OnCardMoved;
        if (_observedStep != null) _observedStep.PropertyChanged -= OnSelectedStepPropertyChanged;
        _observedStep = null;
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
        BuildDemoOptions();
        BuildActionOptions();
        // 列表行与目标摘要含本地化占位文案，语言变化后整体刷新一次。
        foreach (var item in Steps) item.RefreshLocalizedText();
    }

    /// <summary>预览里拖动卡片后写回当前步骤：位置即自由定位，顺序与预览的一致。</summary>
    private void OnCardMoved(object? sender, TutorialCardMovedEventArgs e)
    {
        if (e.StepIndex < 0 || e.StepIndex >= Steps.Count) return;
        var item = Steps[e.StepIndex];
        item.CardPlacement = TutorialCardPlacement.Free;
        item.CardPositionX = e.X;
        item.CardPositionY = e.Y;
        IsDirty = true;
        if (ReferenceEquals(item, SelectedStep))
        {
            // 下拉框要跟着切到「自由」，否则回到制作器时显示的位置与配置不一致。
            PlacementSelection = PlacementOptions.FirstOrDefault(
                option => option.Value == TutorialCardPlacement.Free);
            OnPropertyChanged(nameof(IsFreePlacementSelected));
        }

        StatusMessage = UiLocalization.Current["TutorialMaker.CardMoved"];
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
