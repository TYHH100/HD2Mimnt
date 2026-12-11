using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HD2Mimnt.Application.Search;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Application.Services.AI;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Core.Hd2IAS;
using Avalonia.Threading;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using Avalonia.Media.Imaging;
using Avalonia.Media;
using HD2Mimnt.UI.Services;

namespace HD2Mimnt.UI.ViewModels;

public partial class ProfileViewModel : ObservableObject
{
    private readonly ProfileService _profileService;
    private readonly ModService _modService;
    private readonly NotificationService _notificationService;
    private readonly IConfirmationService _confirmationService;
    private readonly SettingsService _settingsService;
    private readonly OptionTranslationService? _optionTranslation;
    private readonly ImagePreviewService? _imagePreview;
    private readonly IHd2ClConversionService? _hd2Cl;
    private readonly IHd2ClVariantPrompt? _hd2ClVariantPrompt;
    private readonly IIas2ConversionService? _ias2;
    private readonly IIas2VariantPrompt? _ias2VariantPrompt;
    private bool _hd2ClBusy;
    private bool _ias2Busy;

    // 拖放落点在视图层走 fire-and-forget：写入可能仍在飞行时用户就点了关闭。
    // 关闭流程据此等一个有限窗口，否则本次排序会随进程退出被 SQLite 回滚。
    private readonly object _layoutWriteGate = new();
    private Task _pendingLayoutWrites = Task.CompletedTask;

    /// <summary>登记一次视图层直接发起的布局写入（排序/分组），供关闭前等待。</summary>
    public void TrackLayoutWrite(Task write)
    {
        lock (_layoutWriteGate) _pendingLayoutWrites = Task.WhenAll(_pendingLayoutWrites, ObserveAsync(write));
    }

    /// <summary>等待在飞的布局写入；超时即放行，宁可丢弃本次排序也不让退出卡在磁盘队列上。</summary>
    public async Task WaitForLayoutWritesAsync(TimeSpan timeout)
    {
        Task pending;
        lock (_layoutWriteGate) pending = _pendingLayoutWrites;
        if (pending.IsCompleted) return;
        try { await pending.WaitAsync(timeout); }
        catch (TimeoutException) { }
    }

    private static async Task ObserveAsync(Task task)
    {
        // 失败已在写入方法内部提示过用户；关闭等待不应因历史失败再抛一次。
        try { await task; }
        catch (Exception) { }
    }

    /// <summary>选中项里是否包含可转换的 HD2IAS 模组；批量转换按钮据此显示。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(BatchConvertToHd2ClCommand))]
    private bool _hasHd2IrSelection;

    /// <summary>选中项里是否包含还能转成 IAS 2.0 的源模组；已转换成品不再计入。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(BatchConvertToIas2Command))]
    private bool _hasIas2Selection;

    /// <summary>IAS 2.0 转换属实验功能，默认关闭；右键菜单、批量按钮与命令都以此为准。</summary>
    public bool IsIas2ConversionEnabled =>
        _settingsService.GetSetting(SettingKeys.Ias2ConversionEnabled, false);

    public Func<Task>? ActiveProfileChanged { get; set; }
    public event EventHandler<ProfileModViewModel>? ConflictModLocationRequested;

    [ObservableProperty]
    private bool _isConflictPickerOpen;

    [ObservableProperty]
    private ObservableCollection<ProfileModViewModel> _conflictNavigationChoices = new();

    [RelayCommand]
    private async Task OpenConflictNavigationAsync(ProfileModViewModel? source)
    {
        if (source == null || !ProfileMods.Contains(source) || !source.HasConflict) return;
        var ids = source.ConflictTargets.Select(target => target.ModId).ToHashSet();
        ConflictNavigationChoices = new(ProfileMods.Where(mod => ids.Contains(mod.ModId)));
        if (ConflictNavigationChoices.Count == 1)
            await LocateConflictModAsync(ConflictNavigationChoices[0]);
        else IsConflictPickerOpen = ConflictNavigationChoices.Count > 1;
    }

    [RelayCommand]
    private void CloseConflictPicker()
    {
        IsConflictPickerOpen = false;
        ConflictNavigationChoices = new();
    }

    [RelayCommand]
    private async Task LocateConflictModAsync(ProfileModViewModel? target)
    {
        if (target == null || !ConflictNavigationChoices.Contains(target) || !ProfileMods.Contains(target)
            || SelectedProfile is not { } profile) return;
        CloseConflictPicker();
        ModSearchText = string.Empty;
        var group = target.IsLuaGroupMember ? _luaSeparator
            : ProfileSeparators.FirstOrDefault(separator => GetSeparatorMembers(separator).Contains(target));
        if (group?.IsCollapsed == true) await ToggleSeparatorAsync(group);
        if (SelectedProfile != profile || !ProfileMods.Contains(target) || !VisibleProfileMods.Contains(target)) return;
        ClearModSelection();
        if (target.CanSelect) FocusMod(target);
        target.IsConflictLocation = true;
        ConflictModLocationRequested?.Invoke(this, target);
    }

    /// <summary>按模组 ID 回填当前扫描，不持久化临时分析结果。</summary>
    public void ApplyConflictResults(IEnumerable<ConflictGroupViewModel> groups)
        => ApplyConflictIndex(ConflictCardIndex.Create(groups));

    public void ApplyConflictIndex(ConflictCardIndex index)
    {
        CloseConflictPicker();
        foreach (var mod in ProfileMods)
            mod.ApplyConflictStatus(mod.Enabled && index.Contains(mod.ModId), index);
    }

    [ObservableProperty]
    private ObservableCollection<ProfileItemViewModel> _profiles = new();

    /// <summary>顶部搜索框：按名称/版本过滤当前 Profile 的模组卡片。</summary>
    [ObservableProperty]
    private string _modSearchText = string.Empty;

    private IReadOnlyList<string>? _tagPool;
    private int _tagSuggestionTokenStart;

    [ObservableProperty]
    private bool _isTagSuggestionOpen;

    [ObservableProperty]
    private IReadOnlyList<string> _tagSuggestions = [];

    [ObservableProperty]
    private string _newProfileName = string.Empty;

    [ObservableProperty]
    private string _renameProfileName = string.Empty;

    [ObservableProperty]
    private bool _isRenameProfileDialogOpen;

    private ProfileItemViewModel? _profileToRename;

    [ObservableProperty]
    private ProfileItemViewModel? _selectedProfile;

    /// <summary>当前激活的 Profile（页头下拉选择器，选择即切换激活）。</summary>
    [ObservableProperty]
    private ProfileItemViewModel? _activeProfileSelection;

    private bool _suppressActiveProfileSelection;

    /// <summary>本页自身发起的 ProfileService 变更不需要经 ProfilesChanged 事件重载（本地状态已同步）。</summary>
    private bool _suppressProfilesChangedRefresh;
    public bool IsApplyingLocalChange => _suppressProfilesChangedRefresh;

    private readonly ModSelection<ProfileModViewModel> _modSelection;
    private readonly HashSet<ProfileModViewModel> _selectionTrackedMods = new();

    [ObservableProperty]
    private ProfileModViewModel? _focusedMod;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedMods))]
    private int _selectedModCount;

    public bool HasSelectedMods => SelectedModCount > 0;

    [ObservableProperty]
    private bool _isBatchModOperationRunning;

    private bool CanRunSelectedModAction() => HasSelectedProfile && HasSelectedMods
        && !IsProfileModsLoading && !IsBatchModOperationRunning;

    partial void OnIsBatchModOperationRunningChanged(bool value) => UpdateModSelectionState();

    partial void OnProfileModsChanged(ObservableCollection<ProfileModViewModel>? oldValue,
        ObservableCollection<ProfileModViewModel> newValue)
    {
        if (oldValue != null) oldValue.CollectionChanged -= OnProfileModsCollectionChanged;
        newValue.CollectionChanged += OnProfileModsCollectionChanged;
        RefreshModSelectionSubscriptions();
    }

    private void OnProfileModsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => RefreshModSelectionSubscriptions();

    private void RefreshModSelectionSubscriptions()
    {
        foreach (var mod in _selectionTrackedMods.Except(ProfileMods).ToArray())
        {
            mod.PropertyChanged -= OnModSelectionChanged;
            _selectionTrackedMods.Remove(mod);
        }
        foreach (var mod in ProfileMods.Except(_selectionTrackedMods))
        {
            mod.PropertyChanged += OnModSelectionChanged;
            _selectionTrackedMods.Add(mod);
        }
        _modSelection.RemoveMissingAnchor(ProfileMods);
        if (FocusedMod != null && !ProfileMods.Contains(FocusedMod)) FocusedMod = null;
        UpdateModSelectionState();
    }

    private void OnModSelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProfileModViewModel.IsSelected)) UpdateModSelectionState();
    }

    private void UpdateModSelectionState()
    {
        SelectedModCount = ProfileMods.Count(mod => mod.CanSelect && mod.IsSelected);
        HasHd2IrSelection = ProfileMods.Any(mod => mod.CanSelect && mod.IsSelected && mod.SourceInfo?.IsHd2Ir == true);
        HasIas2Selection = IsIas2ConversionEnabled && ProfileMods.Any(mod => mod.CanSelect && mod.IsSelected
            && mod.SourceInfo is { IsHd2Ir: true, IsHd2Cl: false, IsIas2: false });
        BatchEnableModsCommand.NotifyCanExecuteChanged();
        BatchDisableModsCommand.NotifyCanExecuteChanged();
        RemoveSelectedModsCommand.NotifyCanExecuteChanged();
        BatchDeleteSelectedModsCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void ClearModSelection()
    {
        _modSelection.Clear();
        foreach (var mod in ProfileMods) mod.IsConflictLocation = false;
    }

    [RelayCommand]
    private void ToggleSelectAllMods() => _modSelection.ToggleAll();

    [RelayCommand]
    private void InvertModSelection() => _modSelection.Invert();

    [RelayCommand(CanExecute = nameof(CanRunSelectedModAction))]
    private Task BatchEnableModsAsync() => SetSelectedModsEnabledAsync(true);

    [RelayCommand(CanExecute = nameof(CanRunSelectedModAction))]
    private Task BatchDisableModsAsync() => SetSelectedModsEnabledAsync(false);

    private async Task SetSelectedModsEnabledAsync(bool enabled)
    {
        if (!CanRunSelectedModAction() || SelectedProfile is not { } profile) return;
        var selected = ProfileMods.Where(mod => mod.CanSelect && mod.IsSelected).ToArray();
        IsBatchModOperationRunning = true;
        try
        {
            await SuppressLocalChangeAsync(() => _profileService.SetModsEnabledAsync(profile.Id,
                selected.Select(mod => mod.ModId).ToArray(), enabled));
            var loaderStates = enabled && selected.Any(mod => mod.IsBslLoader)
                ? (await _profileService.GetProfileByIdAsync(profile.Id))?.Mods.ToDictionary(mod => mod.ModId, mod => mod.Enabled)
                : null;
            if (ReferenceEquals(SelectedProfile, profile))
            {
                foreach (var mod in selected) mod.Enabled = enabled;
                if (loaderStates != null)
                    foreach (var mod in ProfileMods)
                        if (loaderStates.TryGetValue(mod.ModId, out var savedEnabled)) mod.Enabled = savedEnabled;
            }
        }
        catch (Exception ex) { _notificationService.ShowError($"批量更新模组状态失败: {ex.Message}", "配置文件"); }
        finally { IsBatchModOperationRunning = false; }
    }

    [RelayCommand(CanExecute = nameof(CanRunSelectedModAction))]
    private async Task RemoveSelectedModsAsync()
    {
        if (!CanRunSelectedModAction() || SelectedProfile is not { } profile) return;
        var selected = ProfileMods.Where(mod => mod.CanSelect && mod.IsSelected).ToArray();
        IsBatchModOperationRunning = true;
        try
        {
            await SuppressLocalChangeAsync(() => _profileService.RemoveModsFromProfileAsync(profile.Id,
                selected.Select(mod => mod.ModId).ToArray()));
            profile.ModCount = Math.Max(0, profile.ModCount - selected.Length);
            if (ReferenceEquals(SelectedProfile, profile))
            {
                AdjustSeparatorPositionsAfterRemoval(selected);
                foreach (var mod in selected) ProfileMods.Remove(mod);
                RenumberProfileMods();
                ApplyModFilter();
                UpdateProfileModsEmptyFlag();
            }
        }
        catch (Exception ex) { _notificationService.ShowError($"批量移除模组失败: {ex.Message}", "配置文件"); }
        finally { IsBatchModOperationRunning = false; }
    }

    [RelayCommand(CanExecute = nameof(CanRunSelectedModAction))]
    private async Task BatchDeleteSelectedModsAsync()
    {
        if (!CanRunSelectedModAction() || SelectedProfile is not { } profile) return;
        var selected = ProfileMods.Where(mod => mod.CanSelect && mod.IsSelected).ToArray();
        if (selected.Length == 0) return;
        if (!await _confirmationService.ConfirmAsync("删除模组",
                $"确定删除选中的 {selected.Length} 个模组吗？此操作会删除模组文件。")) return;

        IsBatchModOperationRunning = true;
        try
        {
            await SuppressLocalChangeAsync(async () =>
            {
                foreach (var mod in selected) await _modService.DeleteModAsync(mod.ModId);
            });
            CloseDetailPanel();
            if (ReferenceEquals(SelectedProfile, profile))
            {
                AdjustSeparatorPositionsAfterRemoval(selected);
                foreach (var mod in selected) ProfileMods.Remove(mod);
                profile.ModCount = Math.Max(0, profile.ModCount - selected.Length);
                RenumberProfileMods();
                ApplyModFilter();
                UpdateProfileModsEmptyFlag();
            }
            if (ModDeleted != null) await ModDeleted();
            _notificationService.ShowSuccess($"已删除 {selected.Length} 个模组", "删除模组");
        }
        catch (Exception ex) { _notificationService.ShowError($"批量删除模组失败: {ex.Message}", "删除模组"); }
        finally { IsBatchModOperationRunning = false; }
    }

    public void SetModSelectionAnchor(ProfileModViewModel mod)
    {
        _modSelection.SetAnchor(mod);
    }

    public void FocusMod(ProfileModViewModel mod)
    {
        if (_modSelection.Focus(mod)) FocusedMod = mod;
    }

    public void ToggleModSelected(ProfileModViewModel mod)
    {
        if (_modSelection.Toggle(mod)) FocusedMod = mod;
    }

    /// <summary>点击配置页模组卡片后清除提示；库页的同一模组通过 NoticeDismissed 同步。</summary>
    public async Task DismissModNoticeAsync(ProfileModViewModel mod)
    {
        if (mod.SourceInfo is not { HasNotice: true } info) return;
        info.DismissNotice();
        await _modService.DismissModNoticeAsync(info.Id);
    }

    /// <summary>提示清除方式：Hover 时鼠标移入卡片即清除，默认单击清除。</summary>
    public bool DismissNoticeOnHover => _settingsService.GetSetting(SettingKeys.ModNoticeDismiss, "Click") == "Hover";

    public void SelectAllVisibleMods() => _modSelection.SelectAll(FocusedMod);

    public void SelectModRange(ProfileModViewModel mod, bool additive = false)
    {
        if (_modSelection.SelectRange(mod, additive)) FocusedMod = mod;
    }

    private static void ApplyModSelection(IEnumerable<ProfileModViewModel> added, IEnumerable<ProfileModViewModel> removed)
    {
        foreach (var mod in removed) mod.IsSelected = false;
        foreach (var mod in added) mod.IsSelected = true;
    }

    [ObservableProperty]
    private ObservableCollection<ProfileModViewModel> _profileMods = new();

    /// <summary>搜索过滤后的模组卡片列表，与 ProfileMods 共享同一组实例。</summary>
    [ObservableProperty]
    private ObservableCollection<ProfileModViewModel> _visibleProfileMods = new();

    [ObservableProperty]
    private ObservableCollection<ProfileModViewModel> _profileRows = new();

    /// <summary>当前滚动到视口顶部、需要吸附在列表上方的展开分组标题；同一时间只有一个。</summary>
    [ObservableProperty]
    private ProfileModViewModel? _stickyGroupHeader;

    [ObservableProperty]
    private ObservableCollection<ProfileModViewModel> _profileSeparators = new();

    [ObservableProperty]
    private string _separatorName = string.Empty;

    [ObservableProperty]
    private Color _separatorSelectedColor = Colors.CornflowerBlue;

    [ObservableProperty]
    private bool _useDefaultSeparatorColor = true;

    [ObservableProperty]
    private bool _isSeparatorNameEditable = true;

    [ObservableProperty]
    private bool _isSeparatorDialogOpen;

    [ObservableProperty]
    private string _separatorDialogTitle = string.Empty;

    [ObservableProperty]
    private string _separatorError = string.Empty;

    private Guid? _editingSeparatorId;
    private int _newSeparatorOrder;
    private Guid _separatorProfileId;

    private readonly ProfileModViewModel _luaSeparator = new()
    {
        IsSeparator = true,
        ModName = "依赖加载器的模组与 Lua 加载器"
    };

    private bool _bottomToTop;
    private bool _pinExpandedGroups;
    private bool _loaderOrderLocked = true;
    private bool _keepLoaderGroups = true;
    public event EventHandler? DeploymentDirectionChanged;

    [ObservableProperty]
    private bool _hasNoModResults;

    [ObservableProperty]
    private bool _isProfileModsEmpty = true;

    [ObservableProperty]
    private bool _hasProfileModsError;

    [ObservableProperty]
    private string _profileModsErrorMessage = string.Empty;

    [ObservableProperty]
    private ObservableCollection<LibraryModChoiceViewModel> _availableLibraryMods = new();

    [ObservableProperty]
    private string _addModSearchText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoAddModSearchResults))]
    private ObservableCollection<LibraryModChoiceViewModel> _visibleAvailableLibraryMods = new();

    public bool HasNoAddModSearchResults => !HasNoAvailableMods && VisibleAvailableLibraryMods.Count == 0;

    partial void OnAddModSearchTextChanged(string value) => ApplyAddModFilter();

    private void ApplyAddModFilter()
    {
        var query = AddModSearchText.Trim();
        var options = SearchMatchOptions.FromSettings(_settingsService);
        VisibleAvailableLibraryMods = new(AvailableLibraryMods.Where(mod => query.Length == 0
            || SearchMatcher.MatchAny(query, options, mod.Name, mod.Author, mod.Version) != SearchMatchKind.None));
        OnPropertyChanged(nameof(HasNoAvailableMods));
    }

    [RelayCommand]
    private void ClearAddModSearch() => AddModSearchText = string.Empty;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isProfileModsLoading;

    [ObservableProperty]
    private bool _isAddModOpen;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private bool _isCompareOpen;

    [ObservableProperty]
    private ProfileItemViewModel? _compareLeftProfile;

    [ObservableProperty]
    private ProfileItemViewModel? _compareRightProfile;

    [ObservableProperty]
    private ObservableCollection<ProfileCompareItemViewModel> _compareResults = new();

    [ObservableProperty]
    private string _compareFilter = "全部";

    private CancellationTokenSource? _compareCts;
    private CancellationTokenSource? _profileModsCts;
    private Guid? _loadedProfileId;
    private string? _loadedProfileContent;

    private static string ProfileContentSignature(Profile profile) => System.Text.Json.JsonSerializer.Serialize(new
    {
        profile.Mods, profile.Separators, profile.IsLuaGroupCollapsed, profile.LuaSeparatorColor, profile.IsLibraryLayout
    });

    public IEnumerable<string> CompareFilterOptions { get; } = new[] { "全部", "仅左侧", "仅右侧", "状态不同", "两边共有" };

    public bool HasSelectedProfile => SelectedProfile != null;
    public bool HasNoSelectedProfile => SelectedProfile == null;
    public bool IsProfileModsContentVisible => HasSelectedProfile && !IsProfileModsLoading && !HasProfileModsError && !HasNoModResults;
    public bool IsProfileModsEmptyStateVisible => HasSelectedProfile && !IsProfileModsLoading && IsProfileModsEmpty && !HasProfileModsError;
    public bool IsProfileModsLoadingStateVisible => HasSelectedProfile && IsProfileModsLoading;
    public bool IsProfileModsErrorStateVisible => HasSelectedProfile && !IsProfileModsLoading && HasProfileModsError;
    public bool HasNoAvailableMods => AvailableLibraryMods.Count == 0;

    public ProfileViewModel(ProfileService profileService, ModService modService, NotificationService notificationService, IConfirmationService confirmationService, SettingsService settingsService, ImagePreviewService? imagePreview = null, DeploymentService? deploymentService = null, ModCompatibilityViewModel? compatibility = null, ModelPreviewViewModel? modelPreview = null, AudioPreviewViewModel? audioPreview = null, OptionTranslationService? optionTranslation = null, IHd2ClConversionService? hd2Cl = null,
        IHd2ClVariantPrompt? hd2ClVariantPrompt = null, ModGpuUsageService? gpuUsageService = null,
        IIas2ConversionService? ias2 = null, IIas2VariantPrompt? ias2VariantPrompt = null)
    {
        _gpuUsageService = gpuUsageService;
        _optionTranslation = optionTranslation;
        _hd2Cl = hd2Cl;
        _hd2ClVariantPrompt = hd2ClVariantPrompt;
        _ias2 = ias2;
        _ias2VariantPrompt = ias2VariantPrompt;
        ModelPreview = modelPreview;
        AudioPreview = audioPreview;
        Compatibility = compatibility;
        LocalVersions = new(modService, confirmationService, async () =>
        {
            await RefreshAfterProfilesChangedAsync();
            if (ModContentChanged != null) await ModContentChanged();
        });
        _profileService = profileService;
        _modService = modService;
        _modService.NoticeDismissed += OnModNoticeDismissed;
        _notificationService = notificationService;
        _confirmationService = confirmationService;
        _settingsService = settingsService;
        _imagePreview = imagePreview;
        _deploymentService = deploymentService;
        _modSelection = new(() => VisibleProfileMods, () => ProfileMods.Where(mod => mod.IsSelected),
            ApplyModSelection, (mod, focused) => mod.IsFocused = focused, mod => mod.CanSelect);
        _profileMods.CollectionChanged += OnProfileModsCollectionChanged;
        _settingsService.SettingChanged += OnDeploymentDirectionChanged;
    }

    /// <summary>配置页右键：把当前 Profile 中的 HD2IAS 模组转换为 HD2CL 角色库模型。</summary>
    [RelayCommand]
    private async Task ConvertModToHd2ClAsync(ProfileModViewModel? mod)
    {
        if (mod is null || _hd2Cl is null || mod.SourceInfo?.IsHd2Ir != true) return;
        if (_hd2ClBusy)
        {
            _notificationService.ShowInfo("已有 HD2CL 转换正在进行，请等待完成。", "HD2CL");
            return;
        }
        _hd2ClBusy = true;
        try
        {
            var (variant, canceled) = await Hd2ClVariantSelection.ResolveAsync(_hd2Cl, _hd2ClVariantPrompt, mod.ModId);
            if (canceled)
            {
                _notificationService.ShowInfo("HD2CL 转换已取消。", "HD2CL");
                return;
            }
            _notificationService.ShowInfo($"正在转换 {mod.ModName} 为 HD2CL 角色库模型…", "HD2CL");
            var progress = new Progress<string>(message =>
                _notificationService.ShowInfo(message, "HD2CL", 1500));
            var result = await _hd2Cl.ConvertAsync(mod.ModId, variant?.ComponentFolders, variant?.Name, progress);
            await RefreshAfterProfilesChangedAsync();
            if (ModContentChanged != null) await ModContentChanged();
            _notificationService.ShowSuccess(result.SourceDisabled
                ? $"已生成「{result.Name}」并加入当前配置，源 IAS 模组已在当前配置中禁用。"
                : $"已生成「{result.Name}」并导入模组库；当前没有配置文件，源 IAS 模组未改动。", "HD2CL");
        }
        catch (OperationCanceledException)
        {
            _notificationService.ShowInfo("HD2CL 转换已取消。", "HD2CL");
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"HD2CL 转换失败：{ex.Message}", "HD2CL");
        }
        finally
        {
            _hd2ClBusy = false;
        }
    }

    /// <summary>配置页右键：把当前 Profile 中的 HD2IAS 模组转换为 IAS 2.0 模型（转换后直接入库）。</summary>
    [RelayCommand]
    private async Task ConvertModToIas2Async(ProfileModViewModel? mod)
    {
        // 菜单已按实验开关过滤；这里兜底，避免开关关闭后残留入口仍改写模组库。
        if (mod is null || _ias2 is null || !IsIas2ConversionEnabled) return;
        if (_hd2ClBusy || _ias2Busy)
        {
            _notificationService.ShowInfo("已有转换正在进行，请等待完成。", "IAS 2.0");
            return;
        }
        _ias2Busy = true;
        try
        {
            var inspection = await _ias2.InspectAsync(mod.ModId);
            var check = Ias2ConversionGuard.Check(mod.ModName, inspection);
            if (!check.CanConvert)
            {
                if (check.IsError) _notificationService.ShowError(check.Message, "IAS 2.0");
                else _notificationService.ShowInfo(check.Message, "IAS 2.0");
                return;
            }
            var (variant, canceled) = await Ias2VariantSelection.ResolveAsync(_ias2, _ias2VariantPrompt, mod.ModId);
            if (canceled)
            {
                _notificationService.ShowInfo("IAS 2.0 转换已取消。", "IAS 2.0");
                return;
            }
            _notificationService.ShowInfo($"正在转换 {mod.ModName} 为 IAS 2.0 模型…", "IAS 2.0");
            var progress = new Progress<string>(message =>
                _notificationService.ShowInfo(message, "IAS 2.0", 1500));
            var result = await _ias2.ConvertAsync(mod.ModId, variant?.Folders, variant?.Name,
                inspection.RigPack, progress);
            await RefreshAfterProfilesChangedAsync();
            if (ModContentChanged != null) await ModContentChanged();
            var summary = result.SourceDisabled
                ? $"已生成「{result.Name}」并加入当前配置，源模组已在当前配置中禁用。"
                : $"已生成「{result.Name}」并导入模组库；当前没有配置文件，源模组未改动。";
            if (result.Notes is { Count: > 0 }) summary += " 注意：" + string.Join("；", result.Notes);
            _notificationService.ShowSuccess(summary, "IAS 2.0");
        }
        catch (OperationCanceledException)
        {
            _notificationService.ShowInfo("IAS 2.0 转换已取消。", "IAS 2.0");
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"IAS 2.0 转换失败：{ex.Message}", "IAS 2.0");
        }
        finally
        {
            _ias2Busy = false;
        }
    }

    /// <summary>配置页批量入口：把选中的多个 HD2IAS 源模组转换为 IAS 2.0 模型。</summary>
    [RelayCommand(CanExecute = nameof(HasIas2Selection))]
    private async Task BatchConvertToIas2Async()
    {
        if (_ias2 is null || !IsIas2ConversionEnabled) return;
        if (_hd2ClBusy || _ias2Busy || IsBatchModOperationRunning)
        {
            _notificationService.ShowInfo("已有操作正在进行，请等待完成。", "IAS 2.0");
            return;
        }
        var items = ProfileMods
            .Where(mod => mod.CanSelect && mod.IsSelected
                          && mod.SourceInfo is { IsHd2Ir: true, IsHd2Cl: false, IsIas2: false })
            .Select(mod => new Ias2BatchConversion.Item(mod.ModId, mod.ModName)).ToList();
        if (items.Count == 0) return;

        _ias2Busy = true;
        IsBatchModOperationRunning = true;
        try
        {
            var summary = await Ias2BatchConversion.RunAsync(_ias2, _ias2VariantPrompt, items,
                message => _notificationService.ShowInfo(message, "IAS 2.0", 1800));
            await RefreshAfterProfilesChangedAsync();
            if (ModContentChanged != null) await ModContentChanged();
            _notificationService.ShowSuccess(summary.Describe(), "IAS 2.0");
        }
        catch (OperationCanceledException)
        {
            _notificationService.ShowInfo("IAS 2.0 批量转换已取消。", "IAS 2.0");
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"IAS 2.0 批量转换失败：{ex.Message}", "IAS 2.0");
        }
        finally
        {
            _ias2Busy = false;
            IsBatchModOperationRunning = false;
        }
    }

    /// <summary>配置页批量入口：把选中的多个 HD2IAS 模组转换为 HD2CL 角色库模型。</summary>
    [RelayCommand(CanExecute = nameof(HasHd2IrSelection))]
    private async Task BatchConvertToHd2ClAsync()
    {
        if (_hd2Cl is null) return;
        if (_hd2ClBusy || IsBatchModOperationRunning)
        {
            _notificationService.ShowInfo("已有操作正在进行，请等待完成。", "HD2CL");
            return;
        }
        var items = ProfileMods
            .Where(mod => mod.CanSelect && mod.IsSelected && mod.SourceInfo?.IsHd2Ir == true)
            .Select(mod => new Hd2ClBatchConversion.Item(mod.ModId, mod.ModName)).ToList();
        if (items.Count == 0) return;

        _hd2ClBusy = true;
        IsBatchModOperationRunning = true;
        try
        {
            var summary = await Hd2ClBatchConversion.RunAsync(_hd2Cl, _hd2ClVariantPrompt, items,
                message => _notificationService.ShowInfo(message, "HD2CL", 1800));
            await RefreshAfterProfilesChangedAsync();
            if (ModContentChanged != null) await ModContentChanged();
            _notificationService.ShowSuccess(summary.Describe(), "HD2CL");
        }
        catch (OperationCanceledException)
        {
            _notificationService.ShowInfo("HD2CL 批量转换已取消。", "HD2CL");
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"HD2CL 批量转换失败：{ex.Message}", "HD2CL");
        }
        finally
        {
            _hd2ClBusy = false;
            IsBatchModOperationRunning = false;
        }
    }

    private void OnModNoticeDismissed(object? sender, Guid id)
    {
        void Apply()
        {
            foreach (var mod in ProfileMods)
                if (mod.SourceInfo?.Id == id) mod.SourceInfo.DismissNotice();
        }
        if (Avalonia.Application.Current == null || Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    private void OnDeploymentDirectionChanged(object? sender, SettingChangedEventArgs e)
    {
        if (e.Key == SettingKeys.Ias2ConversionEnabled)
        {
            // 实验开关只影响入口：刷新派生状态，已在进行的转换不打断。
            void ApplyGate()
            {
                OnPropertyChanged(nameof(IsIas2ConversionEnabled));
                UpdateModSelectionState();
            }
            if (Avalonia.Application.Current == null || Dispatcher.UIThread.CheckAccess()) ApplyGate();
            else Dispatcher.UIThread.Post(ApplyGate);
            return;
        }
        if (e.Key == SettingKeys.ShowGpuUsage)
        {
            void ApplyGpuUsage()
            {
                if (ShowGpuUsage) RefreshGpuUsage();
                else ClearGpuUsage();
            }
            if (Avalonia.Application.Current == null || Dispatcher.UIThread.CheckAccess()) ApplyGpuUsage();
            else Dispatcher.UIThread.Post(ApplyGpuUsage);
            return;
        }
        if (e.Key is SettingKeys.SearchFuzzy or SettingKeys.SearchPinyin)
        {
            void ApplySearch()
            {
                ApplyModFilter();
                ApplyAddModFilter();
            }
            if (Avalonia.Application.Current == null || Dispatcher.UIThread.CheckAccess()) ApplySearch();
            else Dispatcher.UIThread.Post(ApplySearch);
            return;
        }
        if (e.Key is SettingKeys.ProfilesLockLoaders or SettingKeys.ProfilesFreeLoaderOrder)
        {
            void Reload()
            {
                if (SelectedProfile != null) _ = LoadProfileModsAsync(SelectedProfile.Id);
                DeploymentDirectionChanged?.Invoke(this, EventArgs.Empty);
            }
            if (Avalonia.Application.Current == null || Dispatcher.UIThread.CheckAccess()) Reload();
            else Dispatcher.UIThread.Post(Reload);
            return;
        }
        if (e.Key == SettingKeys.ModNoticeStyle)
        {
            var style = e.NewValue as string;
            void ApplyNoticeStyle() { foreach (var mod in ProfileMods) mod.SourceInfo?.ApplyNoticeStyle(style); }
            if (Avalonia.Application.Current == null || Dispatcher.UIThread.CheckAccess()) ApplyNoticeStyle();
            else Dispatcher.UIThread.Post(ApplyNoticeStyle);
            return;
        }
        if (e.Key == SettingKeys.ProfilesPinExpandedGroups)
        {
            void Reload()
            {
                _pinExpandedGroups = e.NewValue is bool enabled && enabled;
                ApplyModFilter();
            }
            if (Avalonia.Application.Current == null || Dispatcher.UIThread.CheckAccess()) Reload();
            else Dispatcher.UIThread.Post(Reload);
            return;
        }
        if (e.Key != SettingKeys.DefaultDeploymentOrder) return;
        void Apply()
        {
            _bottomToTop = e.NewValue?.ToString() == DeploymentOrder.BottomToTop.ToString();
            _luaSeparator.ChevronAngle = _bottomToTop ? -90 : 90;
            ArrangeBslDisplay();
            RenumberProfileMods();
            ApplyModFilter();
            DeploymentDirectionChanged?.Invoke(this, EventArgs.Empty);
            MarkGpuUsageDirty();
            RefreshGpuUsage();
        }
        if (Avalonia.Application.Current == null || Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    private void ArrangeBslDisplay()
    {
        if (!_loaderOrderLocked)
        {
            ProfileMods = new ObservableCollection<ProfileModViewModel>(ProfileMods.OrderBy(mod => mod.Order));
            return;
        }
        var normal = ProfileMods.Where(mod => !mod.IsFixedGroupMember).ToList();
        var dependencies = ProfileMods.Where(mod => mod.BslRole == BslModRole.Dependency).OrderBy(mod => mod.Order).ToList();
        var loaders = ProfileMods.Where(mod => mod.IsBslLoader).OrderBy(mod => mod.Order).ToList();
        var smoothBoot = ProfileMods.Where(mod => mod.BslRole == BslModRole.SmoothBoot).OrderBy(mod => mod.Order).ToList();
        ProfileMods = new ObservableCollection<ProfileModViewModel>(_bottomToTop
            ? smoothBoot.AsEnumerable().Reverse().Concat(loaders.AsEnumerable().Reverse()).Concat(dependencies.AsEnumerable().Reverse()).Concat(normal)
            : normal.Concat(dependencies).Concat(loaders).Concat(smoothBoot));
    }

    [RelayCommand]
    public async Task LoadProfilesAsync()
    {
        IsLoading = true;
        HasError = false;
        ErrorMessage = string.Empty;
        try
        {
            var profiles = await _profileService.GetAllProfilesAsync();
            Profiles.Clear();
            foreach (var profile in profiles)
            {
                Profiles.Add(new ProfileItemViewModel(profile) { Owner = this });
            }

            // 选中激活的 Profile
            var activeProfile = Profiles.FirstOrDefault(p => p.IsActive);
            if (activeProfile != null)
            {
                SelectedProfile = activeProfile;
                _suppressActiveProfileSelection = true;
                ActiveProfileSelection = activeProfile;
                _suppressActiveProfileSelection = false;
                await LoadProfileModsAsync(activeProfile.Id);
            }
        }
        catch (Exception ex)
        {
            HasError = true;
            ErrorMessage = $"加载配置文件失败: {ex.Message}";
            _notificationService.ShowError(ErrorMessage, "配置文件");
        }
        finally
        {
            IsLoading = false;
        }
    }

    partial void OnModSearchTextChanged(string value)
    {
        UpdateTagSuggestions(value);
        ApplyModFilter();
    }

    /// <summary>搜索框末尾输入 @词元时，按前缀/拼音给出当前配置内的标签补全。</summary>
    private void UpdateTagSuggestions(string? text)
    {
        if (!TagSuggestion.TryGetTrailingToken(text, out var token, out var start))
        {
            CloseTagSuggestions();
            return;
        }
        _tagPool ??= ProfileMods
            .Where(row => !row.IsSeparator && row.SourceInfo != null)
            .SelectMany(row => row.SourceInfo!.SearchableTags)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var matches = TagSuggestion.Rank(_tagPool, token);
        if (matches.Count == 0)
        {
            CloseTagSuggestions();
            return;
        }
        _tagSuggestionTokenStart = start;
        TagSuggestions = matches;
        IsTagSuggestionOpen = true;
    }

    public void ApplyTagSuggestion(string tag)
    {
        ModSearchText = TagSuggestion.Apply(ModSearchText, _tagSuggestionTokenStart, tag);
        CloseTagSuggestions();
    }

    public void CloseTagSuggestions()
    {
        IsTagSuggestionOpen = false;
        TagSuggestions = [];
    }

    /// <summary>包一层抑制标记：服务端事件触发时不再重复重载本页。</summary>
    private async Task SuppressLocalChangeAsync(Func<Task> mutation)
    {
        _suppressProfilesChangedRefresh = true;
        try
        {
            await mutation();
        }
        finally
        {
            _suppressProfilesChangedRefresh = false;
        }
    }

    /// <summary>
    /// ProfileService.ProfilesChanged 事件联动：就地刷新配置文件列表（名称/激活态/模组数/顺序）
    /// 并重载当前查看 Profile 的模组列表，不改变用户正在查看的选中项。
    /// </summary>
    public async Task RefreshAfterProfilesChangedAsync(bool skipUnchangedProfile = false)
    {
        if (_suppressProfilesChangedRefresh) return;

        try
        {
            var latest = (await _profileService.GetAllProfilesAsync()).ToList();

            foreach (var stale in Profiles.Where(p => latest.All(l => l.Id != p.Id)).ToArray())
            {
                Profiles.Remove(stale);
                if (ReferenceEquals(SelectedProfile, stale))
                {
                    SelectedProfile = Profiles.FirstOrDefault(item => item.IsActive) ?? Profiles.FirstOrDefault();
                }
            }

            foreach (var profile in latest)
            {
                var vm = Profiles.FirstOrDefault(p => p.Id == profile.Id);
                if (vm == null)
                {
                    Profiles.Add(new ProfileItemViewModel(profile) { Owner = this });
                }
                else
                {
                    vm.Name = profile.Name;
                    vm.Description = profile.Description;
                    vm.IsActive = profile.IsActive;
                    vm.ModCount = profile.Mods.Count;
                }
            }

            // 与服务端顺序对齐（第一位仍是默认配置）
            for (var target = 0; target < latest.Count; target++)
            {
                var vm = Profiles.FirstOrDefault(p => p.Id == latest[target].Id);
                if (vm == null) continue;
                var current = Profiles.IndexOf(vm);
                if (current != target) Profiles.Move(current, target);
            }

            // 激活态变化时同步页头选择器（不触发选中即切换）
            var active = Profiles.FirstOrDefault(p => p.IsActive);
            if (active != null && !ReferenceEquals(ActiveProfileSelection, active))
            {
                _suppressActiveProfileSelection = true;
                ActiveProfileSelection = active;
                _suppressActiveProfileSelection = false;
            }

            OnPropertyChanged(nameof(HasSelectedProfile));
            OnPropertyChanged(nameof(HasNoSelectedProfile));

            if (SelectedProfile != null)
            {
                var selected = latest.FirstOrDefault(profile => profile.Id == SelectedProfile.Id);
                if (!skipUnchangedProfile || selected == null || selected.Id != _loadedProfileId
                    || ProfileContentSignature(selected) != _loadedProfileContent)
                    await LoadProfileModsAsync(SelectedProfile.Id);
            }
            // 激活配置可能不是正在查看的那个，列表变化后仍需单独重算状态栏标签。
            await RefreshActiveProfileDeploymentStatusAsync();
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"同步配置文件变更失败: {ex.Message}", "配置文件");
        }
    }

    partial void OnActiveProfileSelectionChanged(ProfileItemViewModel? value)
    {
        if (_suppressActiveProfileSelection || value == null || value.IsActive) return;
        _ = SetActiveProfileAsync(value);
    }

    partial void OnIsProfileModsLoadingChanged(bool value)
    {
        RefreshProfileModStateProperties();
        UpdateModSelectionState();
    }

    partial void OnIsProfileModsEmptyChanged(bool value) => RefreshProfileModStateProperties();

    partial void OnHasProfileModsErrorChanged(bool value) => RefreshProfileModStateProperties();

    partial void OnHasNoModResultsChanged(bool value) => RefreshProfileModStateProperties();

    partial void OnAvailableLibraryModsChanged(ObservableCollection<LibraryModChoiceViewModel> value)
        => ApplyAddModFilter();

    partial void OnCompareRightProfileChanged(ProfileItemViewModel? value)
    {
        if (IsCompareOpen) _ = LoadCompareAsync();
    }

    partial void OnCompareLeftProfileChanged(ProfileItemViewModel? value)
    {
        if (IsCompareOpen) _ = LoadCompareAsync();
    }

    partial void OnCompareFilterChanged(string value) => ApplyCompareFilter();

    [RelayCommand]
    private void ClearModSearch() => ModSearchText = string.Empty;

    private void ApplyModFilter()
    {
        var options = SearchMatchOptions.FromSettings(_settingsService);
        var (keyword, tagFilters) = TagQuery.Parse(ModSearchText);
        bool Matches(ProfileModViewModel row)
        {
            if (tagFilters.Count > 0
                && (row.SourceInfo is not { } info
                    || !TagQuery.MatchesAllTags(info.SearchableTags, tagFilters)))
                return false;
            return keyword.Length == 0
                || SearchMatcher.MatchAny(keyword, options, row.ModName, row.ModVersion) != SearchMatchKind.None;
        }
        var query = ModSearchText.Trim();
        var separator = _luaSeparator;
        var luaMembers = ProfileMods.Where(mod => mod.IsLuaGroupMember).ToList();
        separator.GroupModCount = luaMembers.Count;
        // 命中 Lua 分组标题时显示全部组员，避免组员名称不含搜索词时被过滤掉。
        var separatorMatches = query.Length > 0 && Matches(separator);
        bool RowMatches(ProfileModViewModel row) => Matches(row) || separatorMatches && row.IsLuaGroupMember;

        var ordinary = BuildOrdinaryRows();
        var freeWithGroups = _keepLoaderGroups && !_loaderOrderLocked;
        var visibleOrdinary = new List<ProfileModViewModel>();
        var group = (ProfileModViewModel?)null;
        var groupMatches = false;
        var remainingMembers = 0;
        foreach (var row in ordinary)
        {
            if (row.IsUserSeparator)
            {
                group = row;
                groupMatches = Matches(row);
                var members = GetSeparatorMembers(row);
                row.GroupModCount = members.Count;
                remainingMembers = members.Count;
                if (query.Length == 0 || groupMatches || members.Any(RowMatches)) visibleOrdinary.Add(row);
            }
            // 搜索时显示匹配成员，避免折叠组藏住搜索结果；不改变已保存的折叠状态。
            else
            {
                if (remainingMembers == 0) { group = null; groupMatches = false; }
                if (query.Length > 0 ? groupMatches || RowMatches(row) : group?.IsCollapsed != true)
                    visibleOrdinary.Add(row);
                if (remainingMembers > 0) remainingMembers--;
            }
        }

        var rows = new List<ProfileModViewModel>();
        if (freeWithGroups)
        {
            // 分组只负责显示与自动归类，不限制保存顺序；折叠时隐藏组员，展开时按保存顺序混排。
            if (query.Length == 0 && separator.IsCollapsed)
                visibleOrdinary.RemoveAll(row => row.IsLuaGroupMember);
            rows.AddRange(visibleOrdinary);
            var matchedLuaMembers = visibleOrdinary.Count(row => row.IsLuaGroupMember);
            // 搜索无命中时不再保留空的 Lua 分组占位。
            if (luaMembers.Count > 0 && (query.Length == 0 || matchedLuaMembers > 0))
            {
                var visibleMembers = visibleOrdinary.Where(row => row.IsLuaGroupMember).ToList();
                if (_bottomToTop)
                {
                    if (visibleMembers.Count > 0) rows.Insert(rows.IndexOf(visibleMembers[^1]) + 1, separator);
                    else rows.Insert(0, separator);
                }
                else
                {
                    if (visibleMembers.Count > 0) rows.Insert(rows.IndexOf(visibleMembers[0]), separator);
                    else rows.Add(separator);
                }
            }
        }
        else
        {
            var fixedRows = ProfileMods.Where(mod => mod.IsFixedGroupMember
                && (query.Length > 0 ? Matches(separator) || Matches(mod) : !separator.IsCollapsed)).ToList();
            var showLuaSeparator = separator.GroupModCount > 0 && (query.Length == 0 || fixedRows.Count > 0);
            if (_bottomToTop)
            {
                rows.AddRange(fixedRows);
                if (showLuaSeparator) rows.Add(separator);
                rows.AddRange(visibleOrdinary);
            }
            else
            {
                rows.AddRange(visibleOrdinary);
                if (showLuaSeparator) rows.Add(separator);
                rows.AddRange(fixedRows);
            }
        }
        MarkGroupSlabs(rows);
        // 演示行只参与显示：插在可见列表最前面，不进 ProfileMods，也不影响分组与保存顺序。
        // 搜索词同样挡不住它——演示时作者要能直接点到自己刚注入的那一条。
        if (_demoRows.Count > 0) rows.InsertRange(0, _demoRows);
        var visible = rows.Where(row => !row.IsSeparator).ToList();
        // 同一配置内只改变成员/顺序时就地同步，避免整表换新导致容器与样式全部重建。
        if (SyncRows(VisibleProfileMods, visible) == false)
            VisibleProfileMods = new ObservableCollection<ProfileModViewModel>(visible);
        if (SyncRows(ProfileRows, rows) == false)
            ProfileRows = new ObservableCollection<ProfileModViewModel>(rows);
        StickyGroupHeader = null;
        HasNoModResults = query.Length > 0 && rows.Count == 0 && (ProfileMods.Count > 0 || ProfileSeparators.Count > 0);
    }

    // 返回 false 表示两批行没有共同对象（例如切换了配置），由调用方整表换新更划算。
    private static bool SyncRows(ObservableCollection<ProfileModViewModel> target,
        IReadOnlyList<ProfileModViewModel> desired)
    {
        if (target.Count == 0) return desired.Count == 0;
        if (desired.Count == 0) { target.Clear(); return true; }
        var keep = new HashSet<ProfileModViewModel>(desired);
        var overlap = target.Any(keep.Contains);
        if (!overlap) return false;
        for (var i = target.Count - 1; i >= 0; i--)
            if (!keep.Contains(target[i])) target.RemoveAt(i);
        for (var i = 0; i < desired.Count; i++)
        {
            if (i < target.Count && ReferenceEquals(target[i], desired[i])) continue;
            var existing = target.IndexOf(desired[i]);
            if (existing < 0) target.Insert(i, desired[i]);
            else target.Move(existing, i);
        }
        return true;
    }

    /// <summary>按视口顶部行更新吸顶标题：只吸附当前展开用户分组，进入下一个分组时自然替换。</summary>
    public void UpdateStickyGroupHeader(int? topRowIndex)
    {
        if (!_pinExpandedGroups || topRowIndex is not { } index
            || index < 0 || index >= ProfileRows.Count)
        {
            StickyGroupHeader = null;
            return;
        }
        var top = ProfileRows[index];
        for (var cursor = index - 1; cursor >= 0; cursor--)
        {
            var row = ProfileRows[cursor];
            if (!row.IsSeparator) continue;
            StickyGroupHeader = row.IsUserSeparator && row.IsExpanded && GetSeparatorMembers(row).Contains(top)
                ? row : null;
            return;
        }
        StickyGroupHeader = null;
    }

    private int GetLuaGroupBoundary(IEnumerable<ProfileModViewModel> mods)
        => mods.TakeWhile(mod => mod.IsFixedGroupMember == _bottomToTop).Count();

    [RelayCommand]
    private void OpenAddSeparator(ProfileModViewModel? target)
    {
        if (SelectedProfile == null || IsProfileModsLoading) return;
        _separatorProfileId = SelectedProfile.Id;
        _editingSeparatorId = null;
        var normal = ProfileMods.Where(mod => !mod.IsFixedGroupMember).ToList();
        _newSeparatorOrder = target is { IsUserSeparator: true } ? target.Order
            : target != null && normal.Contains(target) ? normal.IndexOf(target) : normal.Count;
        SeparatorName = string.Empty;
        IsSeparatorNameEditable = true;
        UseDefaultSeparatorColor = true;
        SeparatorSelectedColor = Colors.CornflowerBlue;
        SeparatorError = string.Empty;
        SeparatorDialogTitle = "添加分隔符分组";
        IsSeparatorDialogOpen = true;
    }

    [RelayCommand]
    private void OpenRenameSeparator(ProfileModViewModel? separator)
    {
        if (SelectedProfile == null || separator?.IsSeparator != true) return;
        _separatorProfileId = SelectedProfile.Id;
        _editingSeparatorId = separator.ModId;
        SeparatorName = separator.ModName;
        IsSeparatorNameEditable = separator.IsUserSeparator;
        UseDefaultSeparatorColor = !separator.HasCustomSeparatorColor;
        SeparatorSelectedColor = Color.TryParse(separator.SeparatorColor, out var color) ? color : Colors.CornflowerBlue;
        SeparatorError = string.Empty;
        SeparatorDialogTitle = separator.IsUserSeparator ? "编辑分组名称与颜色" : "编辑依赖加载器分组颜色";
        IsSeparatorDialogOpen = true;
    }

    [RelayCommand]
    private void CancelSeparatorDialog() => IsSeparatorDialogOpen = false;

    [RelayCommand]
    private async Task ConfirmSeparatorAsync()
    {
        if (SelectedProfile?.Id != _separatorProfileId) return;
        if (string.IsNullOrWhiteSpace(SeparatorName)) { SeparatorError = "请输入分组名称。"; return; }
        try
        {
            var color = UseDefaultSeparatorColor ? string.Empty
                : $"#{SeparatorSelectedColor.R:X2}{SeparatorSelectedColor.G:X2}{SeparatorSelectedColor.B:X2}";
            await SuppressLocalChangeAsync(async () =>
            {
                if (_editingSeparatorId is { } id)
                {
                    await _profileService.UpdateSeparatorAsync(_separatorProfileId, id, SeparatorName, color);
                    if (SelectedProfile?.Id != _separatorProfileId) return;
                    var row = id == Guid.Empty ? _luaSeparator : ProfileSeparators.First(item => item.ModId == id);
                    if (row.IsUserSeparator) row.ModName = SeparatorName.Trim();
                    row.SeparatorColor = color;
                }
                else
                {
                    var separator = await _profileService.AddSeparatorAsync(_separatorProfileId, SeparatorName, _newSeparatorOrder, color);
                    if (SelectedProfile?.Id == _separatorProfileId) ProfileSeparators.Add(CreateSeparatorRow(separator));
                }
            });
            IsSeparatorDialogOpen = false;
            ApplyModFilter();
            UpdateProfileModsEmptyFlag();
        }
        catch (Exception ex) { SeparatorError = $"保存分组失败: {ex.Message}"; }
    }

    [RelayCommand]
    private async Task ToggleSeparatorAsync(ProfileModViewModel? separator)
    {
        if (separator?.IsSeparator != true || SelectedProfile is not { } profile) return;
        try
        {
            var collapsed = !separator.IsCollapsed;
            var memberCount = GetSeparatorMembers(separator).Count;
            await SuppressLocalChangeAsync(() => _profileService.SetSeparatorCollapsedAsync(profile.Id, separator.ModId, collapsed));
            if (SelectedProfile != profile) return;
            if (separator.IsUserSeparator) separator.MemberCount ??= memberCount;
            separator.IsCollapsed = collapsed;
            foreach (var member in GetSeparatorMembers(separator)) member.IsSelected = false;
            ApplyModFilter();
            _modSelection.RemoveMissingAnchor(VisibleProfileMods);
            if (FocusedMod != null && !VisibleProfileMods.Contains(FocusedMod)) FocusedMod = null;
        }
        catch (Exception ex) { _notificationService.ShowError($"保存分隔符状态失败: {ex.Message}", "配置文件"); }
    }

    [RelayCommand]
    private async Task RemoveSeparatorAsync(ProfileModViewModel? separator)
    {
        if (separator?.IsUserSeparator != true || SelectedProfile is not { } profile) return;
        try
        {
            await SuppressLocalChangeAsync(() => _profileService.RemoveSeparatorAsync(profile.Id, separator.ModId));
            if (SelectedProfile != profile) return;
            ProfileSeparators.Remove(separator);
            ApplyModFilter();
            UpdateProfileModsEmptyFlag();
        }
        catch (Exception ex) { _notificationService.ShowError($"删除分隔符失败: {ex.Message}", "配置文件"); }
    }

    private static ProfileModViewModel CreateSeparatorRow(ProfileSeparator separator) => new()
    {
        ModId = separator.Id, ProfileId = separator.ProfileId, IsSeparator = true, IsUserSeparator = true,
        ModName = separator.Name, Order = separator.Order, IsCollapsed = separator.IsCollapsed,
        MemberCount = separator.MemberCount,
        SeparatorColor = separator.Color
    };

    private List<ProfileModViewModel> BuildOrdinaryRows()
    {
        var normal = ProfileMods.Where(mod => !mod.IsFixedGroupMember).ToList();
        var rows = new List<ProfileModViewModel>();
        var separators = ProfileSeparators.OrderBy(row => row.Order).ToArray();
        var next = 0;
        for (var index = 0; index <= normal.Count; index++)
        {
            while (next < separators.Length && Math.Clamp(separators[next].Order, 0, normal.Count) <= index)
                rows.Add(separators[next++]);
            if (index < normal.Count) rows.Add(normal[index]);
        }
        return rows;
    }

    public List<ProfileModViewModel> GetSeparatorMembers(ProfileModViewModel separator)
        => separator.IsUserSeparator
            ? BuildOrdinaryRows().SkipWhile(row => row != separator).Skip(1).TakeWhile(row => !row.IsUserSeparator)
                .Take(separator.MemberCount ?? int.MaxValue).ToList()
            : ProfileMods.Where(row => row.IsLuaGroupMember).ToList();

    /// <summary>
    /// 展开的分隔符分组为成员卡片标记连贯半透明色板：颜色取分隔符自定义色，
    /// 空值保持 null 由样式回退到主题强调色；只标记当前显示的行，首尾成员决定色板圆角。
    /// </summary>
    private void MarkGroupSlabs(IReadOnlyList<ProfileModViewModel> rows)
    {
        foreach (var row in rows)
        {
            row.IsInsideGroup = false;
            row.GroupTintBrush = null;
            row.IsSlabStart = false;
            row.IsSlabEnd = false;
        }
        var visible = new HashSet<ProfileModViewModel>(rows);
        foreach (var separator in rows.Where(row => row.IsUserSeparator))
            MarkSlabMembers(GetSeparatorMembers(separator).Where(visible.Contains).ToList(), separator.SeparatorColor);
        if (rows.Contains(_luaSeparator))
            MarkSlabMembers(ProfileMods.Where(mod => mod.IsLuaGroupMember && visible.Contains(mod)).ToList(),
                _luaSeparator.SeparatorColor);
    }

    private static void MarkSlabMembers(List<ProfileModViewModel> members, string separatorColor)
    {
        if (members.Count == 0) return;
        IBrush? tint = null;
        if (Color.TryParse(separatorColor, out var color))
            // 不可变画刷没有线程亲和限制，列表刷新可能在后台上下文构建。
            tint = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromArgb(38, color.R, color.G, color.B));
        for (var index = 0; index < members.Count; index++)
        {
            var member = members[index];
            member.IsInsideGroup = true;
            member.GroupTintBrush = tint;
            member.IsSlabStart = index == 0;
            member.IsSlabEnd = index == members.Count - 1;
        }
    }

    private void AdjustSeparatorPositionsAfterRemoval(IReadOnlyCollection<ProfileModViewModel> removed)
    {
        var normal = ProfileMods.Where(mod => !mod.IsFixedGroupMember).ToList();
        foreach (var separator in ProfileSeparators.Where(row => row.MemberCount != null || row.IsCollapsed))
        {
            var members = GetSeparatorMembers(separator);
            separator.MemberCount = members.Count - members.Count(removed.Contains);
        }
        foreach (var separator in ProfileSeparators)
            separator.Order -= normal.Take(separator.Order).Count(removed.Contains);
    }

    partial void OnSelectedProfileChanged(ProfileItemViewModel? value)
    {
        _gpuUsageCts?.Cancel();
        // 保留占位对象，避免标签绑定在 null 路径上反复报错。
        ProfileGpuUsage = new(null, GpuUsageScope.ProfileTotal);
        ProfileGpuUsageVisible = false;
        CloseDetailPanel();
        ClearModSelection();
        IsAddModOpen = false;
        CloseConflictPicker();
        IsSeparatorDialogOpen = false;
        IsAddToGroupDialogOpen = false;
        AddToGroupChoices.Clear();
        SelectedAddToGroup = null;
        StickyGroupHeader = null;
        ProfileSeparators.Clear();
        _luaSeparator.IsCollapsed = false;
        _luaSeparator.SeparatorColor = string.Empty;
        AvailableLibraryMods.Clear();
        AddModSearchText = string.Empty;
        ApplyAddModFilter();
        if (value == null && IsCompareOpen)
        {
            IsCompareOpen = false;
            CompareResults.Clear();
        }
        HasProfileModsError = false;
        ProfileModsErrorMessage = string.Empty;
        IsProfileModsEmpty = value == null;
        OnPropertyChanged(nameof(HasSelectedProfile));
        OnPropertyChanged(nameof(HasNoSelectedProfile));
        RefreshProfileModStateProperties();
        if (value != null)
        {
            // 设置开启时，点击列表即切换为当前配置（默认关闭，见设置页“配置文件”）
            if (!value.IsActive)
            {
                _ = ActivateOnSelectIfEnabledAsync(value);
            }
            _ = LoadProfileModsAsync(value.Id);
        }
    }

    /// <summary>读取“点击列表自动设为当前”设置后切换；仍处于选中态才生效，避免过期读取误切换。</summary>
    private async Task ActivateOnSelectIfEnabledAsync(ProfileItemViewModel profile)
    {
        try
        {
            var enabled = await _settingsService.GetSettingAsync(SettingKeys.ProfilesAutoSwitchOnSelect, true);
            if (enabled && !profile.IsActive && ReferenceEquals(SelectedProfile, profile))
            {
                await SetActiveProfileAsync(profile);
            }
        }
        catch
        {
            // 设置读取失败时保持仅选中不切换
        }
    }

    private async Task LoadProfileModsAsync(Guid profileId)
    {
        CloseDetailPanel();
        StickyGroupHeader = null;
        _profileModsCts?.Cancel();
        _profileModsCts?.Dispose();
        _profileModsCts = new CancellationTokenSource();
        var cancellationToken = _profileModsCts.Token;

        IsProfileModsLoading = true;
        IsProfileModsEmpty = false;
        HasProfileModsError = false;
        ProfileModsErrorMessage = string.Empty;
        try
        {
            _bottomToTop = await _settingsService.GetSettingAsync(SettingKeys.DefaultDeploymentOrder, DeploymentOrder.TopToBottom.ToString())
                == DeploymentOrder.BottomToTop.ToString();
            _pinExpandedGroups = await _settingsService.GetSettingAsync(SettingKeys.ProfilesPinExpandedGroups, false);
            var lockLoaders = await _settingsService.GetSettingAsync(SettingKeys.ProfilesLockLoaders, true);
            var freeLoaderOrder = await _settingsService.GetSettingAsync(SettingKeys.ProfilesFreeLoaderOrder, false);
            _keepLoaderGroups = lockLoaders;
            _loaderOrderLocked = lockLoaders && !freeLoaderOrder;
            var profile = await _profileService.NormalizeProfileAsync(profileId, cancellationToken);
            if (profile == null)
            {
                HasProfileModsError = true;
                ProfileModsErrorMessage = "找不到所选 Profile。";
                return;
            }

            var modsById = (await _modService.GetModsByIdsAsync(
                profile.Mods.Select(profileMod => profileMod.ModId), cancellationToken))
                .ToDictionary(mod => mod.Id);
            IReadOnlySet<Guid> deployedModIds = _deploymentService == null
                ? new HashSet<Guid>()
                : await _deploymentService.GetDeployedModIdsAsync(cancellationToken);
            _deployedModIds = deployedModIds;
            var noticeStyle = _settingsService.GetSetting(SettingKeys.ModNoticeStyle, "Badge");
            var tagColors = await _modService.GetTagColorsAsync(cancellationToken);
            var profileMods = new List<ProfileModViewModel>();
            foreach (var profileMod in profile.Mods.OrderBy(m => m.Order))
            {
                if (modsById.TryGetValue(profileMod.ModId, out var mod))
                {
                    var sourceInfo = new ModItemViewModel(mod) { CompatibilityBadge = Compatibility?.GetBadge(mod.Id) };
                    sourceInfo.ApplyNoticeStyle(noticeStyle);
                    sourceInfo.ApplyTagColors(tagColors);
                    var cardVm = new ProfileModViewModel
                    {
                        ProfileId = profileMod.ProfileId,
                        ModId = profileMod.ModId,
                        ModName = mod.Name,
                        ModVersion = mod.PlatformLink?.InstalledVersion ?? mod.Version,
                        SourceInfo = sourceInfo,
                        Enabled = profileMod.Enabled,
                        IsDeployed = deployedModIds.Contains(mod.Id),
                        Order = profileMod.Order,
                        BslRole = BslProfilePolicy.Role(mod),
                        LoaderLockEnabled = _loaderOrderLocked,
                        KeepLoaderGroups = _keepLoaderGroups,
                        HasLuaResources = mod.ResourceTypeIds?.Contains(0xa14e8dfa2cd117e2UL) == true,
                        ModPath = mod.Path,
                        ThumbnailPath = mod.ThumbnailPath
                    };
                    // 清单与已保存的选项选择随卡片保存，点开选项覆盖层时使用
                    cardVm.InitializeOptions(
                        mod.Manifest,
                        ProfileModOptionResolver.ResolveEffective(mod.Manifest, profileMod.OptionsJson));
                    profileMods.Add(cardVm);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            ProfileMods = new ObservableCollection<ProfileModViewModel>(profileMods);
            _tagPool = null;
            _loadedProfileId = profile.Id;
            _loadedProfileContent = ProfileContentSignature(profile);
            _luaSeparator.ProfileId = profile.Id;
            _luaSeparator.IsCollapsed = profile.IsLuaGroupCollapsed;
            _luaSeparator.SeparatorColor = profile.LuaSeparatorColor;
            _luaSeparator.ChevronAngle = _bottomToTop ? -90 : 90;
            ProfileSeparators = new ObservableCollection<ProfileModViewModel>(profile.Separators
                .OrderBy(separator => separator.Order)
                .Select(CreateSeparatorRow));
            ArrangeBslDisplay();
            RenumberProfileMods();
            ApplyModFilter();
            UpdateProfileModsEmptyFlag();
            await RefreshActiveProfileDeploymentStatusAsync();
            _ = LoadProfileModIconsAsync(cancellationToken);
            MarkGpuUsageDirty();
            RefreshGpuUsage();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (_profileModsCts?.Token == cancellationToken)
            {
                ProfileMods = new ObservableCollection<ProfileModViewModel>();
                IsProfileModsEmpty = false;
                HasProfileModsError = true;
                ProfileModsErrorMessage = $"加载 Profile Mod 失败: {ex.Message}";
                _notificationService.ShowError(ProfileModsErrorMessage, "配置文件");
            }
        }
        finally
        {
            if (_profileModsCts?.Token == cancellationToken)
            {
                IsProfileModsLoading = false;
            }
        }
    }

    /// <summary>
    /// 引导预览注入的虚拟模组行。它们不在 <see cref="ProfileMods"/> 里，只参与列表渲染，
    /// 因此拖动排序、启停、移除、部署与写库都碰不到它们；预览结束整批移除。
    /// </summary>
    private readonly List<ProfileModViewModel> _demoRows = [];

    /// <summary>
    /// 「虚拟模组入列」在配置页的那一半：把内存模组作为一张只读卡片插到当前配置的列表顶部，
    /// 让“当前配置里有哪些模组”这类步骤在真实模组为空时也能演示。
    /// 与模组库那边不同，这里不碰 <see cref="ProfileMods"/>，配置内容签名与持久化顺序保持不变。
    /// </summary>
    public void AddDemoMod(Mod demoMod)
    {
        ArgumentNullException.ThrowIfNull(demoMod);
        if (_demoRows.Any(row => row.ModId == demoMod.Id)) return;

        var row = new ProfileModViewModel
        {
            ProfileId = SelectedProfile?.Id ?? Guid.Empty,
            ModId = demoMod.Id,
            ModName = demoMod.Name,
            ModVersion = demoMod.PlatformLink?.InstalledVersion ?? demoMod.Version,
            SourceInfo = new ModItemViewModel(demoMod) { CompatibilityBadge = Compatibility?.GetBadge(demoMod.Id) },
            // 演示模组不在配置里，但卡片要长得像真实模组：启用态、选项清单都有，
            // 复选框/选项弹窗的改动只留内存；它没有保存位次，位次胶囊由“含演示数据”徽标替代。
            Enabled = true,
            IsDeployed = false,
            Order = -1,
            BslRole = BslProfilePolicy.Role(demoMod),
            LoaderLockEnabled = false,
            KeepLoaderGroups = false,
            HasLuaResources = false,
            ModPath = demoMod.Path,
            ThumbnailPath = demoMod.ThumbnailPath,
            IsDemo = true
        };
        row.InitializeOptions(demoMod.Manifest, new ProfileModOptionsState());
        _demoRows.Add(row);

        ApplyModFilter();
        UpdateProfileModsEmptyFlag();
    }

    /// <summary>撤掉全部演示行；可重复调用。</summary>
    public void RemoveDemoMods()
    {
        if (_demoRows.Count == 0) return;
        _demoRows.Clear();
        ApplyModFilter();
        UpdateProfileModsEmptyFlag();
    }

    public void ApplyDeploymentState(IReadOnlySet<Guid> deployedModIds)
    {
        _deployedModIds = deployedModIds;
        foreach (var mod in ProfileMods)
            mod.IsDeployed = deployedModIds.Contains(mod.ModId);
        if (SelectedModDetail != null)
            SelectedModDetail.IsDeployed = deployedModIds.Contains(SelectedModDetail.Id);
        _ = RefreshActiveProfileDeploymentStatusAsync();
    }

    private IReadOnlySet<Guid> _deployedModIds = new HashSet<Guid>();

    /// <summary>状态栏的部署标签：保存资源原文，由展示层反查重译。</summary>
    [ObservableProperty]
    private string _activeProfileDeploymentStatus = "Not Deployed";

    /// <summary>按激活配置中启用模组的部署情况聚合：停用的模组本来就不参与部署，不计入判定。</summary>
    private async Task RefreshActiveProfileDeploymentStatusAsync()
    {
        try
        {
            var active = Profiles.FirstOrDefault(profile => profile.IsActive);
            var enabledMods = active == null ? null
                : (await _profileService.GetProfileByIdAsync(active.Id))?.Mods
                    .Where(mod => mod.Enabled).ToList();
            var total = enabledMods?.Count ?? 0;
            var deployed = enabledMods?.Count(mod => _deployedModIds.Contains(mod.ModId)) ?? 0;
            ActiveProfileDeploymentStatus = total == 0 || deployed == 0 ? "Not Deployed"
                : deployed == total ? "Deployed" : "Partially Deployed";
        }
        catch
        {
            // 标签读不到时保留上一次结果，不打断配置页流程。
        }
    }

    private void RefreshProfileModStateProperties()
    {
        OnPropertyChanged(nameof(IsProfileModsContentVisible));
        OnPropertyChanged(nameof(IsProfileModsEmptyStateVisible));
        OnPropertyChanged(nameof(IsProfileModsLoadingStateVisible));
        OnPropertyChanged(nameof(IsProfileModsErrorStateVisible));
    }

    /// <summary>按库页同样的模式后台加载卡片缩略图；已加载或无缩略图的项自动跳过。</summary>
    private async Task LoadProfileModIconsAsync(CancellationToken cancellationToken)
    {
        foreach (var mod in ProfileMods.ToArray())
        {
            if (cancellationToken.IsCancellationRequested) return;
            await mod.LoadIconAsync(cancellationToken);
        }
    }

    [RelayCommand]
    private void OpenModLocation(ProfileModViewModel? profileMod)
    {
        if (profileMod == null || string.IsNullOrWhiteSpace(profileMod.ModPath)) return;
        try
        {
            if (Directory.Exists(profileMod.ModPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = profileMod.ModPath,
                    UseShellExecute = true
                });
            }
            else
            {
                _notificationService.ShowWarning("模组目录不存在", "打开模组目录");
            }
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"打开模组目录失败: {ex.Message}", "打开模组目录");
        }
    }

    [RelayCommand]
    private Task RetryProfileModsAsync() => SelectedProfile == null
        ? Task.CompletedTask
        : LoadProfileModsAsync(SelectedProfile.Id);

    [RelayCommand]
    private async Task OpenAddModAsync()
    {
        if (SelectedProfile == null) return;

        try
        {
            var profile = await _profileService.GetProfileByIdAsync(SelectedProfile.Id);
            if (profile == null) return;

            var usedModIds = profile.Mods.Select(mod => mod.ModId).ToHashSet();
            var available = (await _modService.GetAllModsAsync())
                .Where(mod => !usedModIds.Contains(mod.Id))
                .OrderBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase)
                .Select(mod => new LibraryModChoiceViewModel
                {
                    Id = mod.Id,
                    Name = mod.Name,
                    Version = mod.PlatformLink?.InstalledVersion ?? mod.Version,
                    Author = mod.PlatformLink?.Author ?? mod.Author
                })
                .ToList();

            AddModSearchText = string.Empty;
            AvailableLibraryMods = new ObservableCollection<LibraryModChoiceViewModel>(available);
            IsAddModOpen = true;
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"读取模组库失败: {ex.Message}", "添加模组");
        }
    }

    [RelayCommand]
    private void CloseAddMod() => IsAddModOpen = false;

    [RelayCommand]
    private async Task AddModToProfileAsync(LibraryModChoiceViewModel? mod)
    {
        if (mod == null || SelectedProfile == null) return;

        try
        {
            await SuppressLocalChangeAsync(() =>
                _profileService.AddModToProfileAsync(SelectedProfile.Id, mod.Id));
            SelectedProfile.ModCount++;
            AvailableLibraryMods.Remove(mod);
            ApplyAddModFilter();
            await LoadProfileModsAsync(SelectedProfile.Id);
            _notificationService.ShowSuccess($"已将“{mod.Name}”添加到当前查看的 Profile", "添加模组");
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"添加模组失败: {ex.Message}", "添加模组");
        }
    }

    [RelayCommand]
    private async Task OpenCompareAsync(ProfileItemViewModel? leftProfile)
    {
        if (leftProfile == null) return;

        CompareLeftProfile = leftProfile;
        CompareRightProfile = Profiles.FirstOrDefault(profile => profile.Id != leftProfile.Id);
        IsCompareOpen = true;
        await LoadCompareAsync();
    }

    [RelayCommand]
    private void CloseCompare()
    {
        _compareCts?.Cancel();
        IsCompareOpen = false;
        CompareResults.Clear();
    }

    private async Task LoadCompareAsync()
    {
        if (CompareLeftProfile == null || CompareRightProfile == null) return;

        _compareCts?.Cancel();
        _compareCts?.Dispose();
        _compareCts = new CancellationTokenSource();
        var cancellationToken = _compareCts.Token;

        try
        {
            var profilesTask = Task.WhenAll(
                _profileService.GetProfileByIdAsync(CompareLeftProfile.Id, cancellationToken),
                _profileService.GetProfileByIdAsync(CompareRightProfile.Id, cancellationToken));
            await profilesTask;

            var left = profilesTask.Result[0];
            var right = profilesTask.Result[1];
            if (left == null || right == null) return;

            var leftMods = left.Mods.ToDictionary(mod => mod.ModId);
            var rightMods = right.Mods.ToDictionary(mod => mod.ModId);
            var names = (await _modService.GetModsByIdsAsync(
                leftMods.Keys.Concat(rightMods.Keys), cancellationToken))
                .ToDictionary(mod => mod.Id, mod => mod.Name);
            var results = leftMods.Keys.Concat(rightMods.Keys).Distinct()
                .Select(id => CreateCompareItem(id, leftMods, rightMods, names))
                .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            cancellationToken.ThrowIfCancellationRequested();
            CompareResults = new ObservableCollection<ProfileCompareItemViewModel>(results);
            ApplyCompareFilter();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"配置文件对比失败: {ex.Message}", "配置文件对比");
        }
    }

    private void ApplyCompareFilter()
    {
        foreach (var item in CompareResults)
        {
            item.IsVisible = CompareFilter switch
            {
                "仅左侧" => item.Status == ProfileCompareStatus.OnlyLeft,
                "仅右侧" => item.Status == ProfileCompareStatus.OnlyRight,
                "状态不同" => item.Status == ProfileCompareStatus.EnabledStateDifferent,
                "两边共有" => item.Status == ProfileCompareStatus.Common,
                _ => true
            };
        }
    }

    private static ProfileCompareItemViewModel CreateCompareItem(
        Guid modId,
        IReadOnlyDictionary<Guid, ProfileMod> left,
        IReadOnlyDictionary<Guid, ProfileMod> right,
        IReadOnlyDictionary<Guid, string> names)
    {
        var hasLeft = left.TryGetValue(modId, out var leftMod);
        var hasRight = right.TryGetValue(modId, out var rightMod);
        var status = !hasLeft ? ProfileCompareStatus.OnlyRight
            : !hasRight ? ProfileCompareStatus.OnlyLeft
            : leftMod!.Enabled == rightMod!.Enabled ? ProfileCompareStatus.Common
            : ProfileCompareStatus.EnabledStateDifferent;

        return new ProfileCompareItemViewModel
        {
            ModId = modId,
            Name = names.TryGetValue(modId, out var name) ? name : modId.ToString(),
            Status = status,
            StatusText = status switch
            {
                ProfileCompareStatus.OnlyLeft => "仅左侧",
                ProfileCompareStatus.OnlyRight => "仅右侧",
                ProfileCompareStatus.EnabledStateDifferent => "启用状态不同",
                _ => "两边共有"
            },
            LeftState = !hasLeft ? "-" : leftMod!.Enabled ? "已启用" : "已禁用",
            RightState = !hasRight ? "-" : rightMod!.Enabled ? "已启用" : "已禁用"
        };
    }

    [RelayCommand]
    private async Task CreateProfileAsync()
    {
        var name = NewProfileName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            _notificationService.ShowWarning("请输入配置文件名称", "新建配置文件");
            return;
        }

        try
        {
            await SuppressLocalChangeAsync(() =>
                _profileService.CreateProfileAsync(name));
            NewProfileName = string.Empty;
            await LoadProfilesAsync();
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"创建失败: {ex.Message}", "新建配置文件");
        }
    }

    public async Task DeleteProfileAsync(ProfileItemViewModel? profile)
    {
        if (profile == null) return;

        if (profile.IsDefault)
        {
            _notificationService.ShowWarning("默认配置文件不能删除", "删除配置文件");
            return;
        }

        if (profile.IsActive)
        {
            _notificationService.ShowWarning("请先切换到其他配置文件，再删除当前配置", "删除配置文件");
            return;
        }

        if (!await _confirmationService.ConfirmAsync("删除配置文件", $"确定删除配置文件“{profile.Name}”吗？模组库中的模组不会被删除。"))
        {
            return;
        }

        try
        {
            await SuppressLocalChangeAsync(() =>
                _profileService.DeleteProfileAsync(profile.Id));
            Profiles.Remove(profile);
            if (ReferenceEquals(SelectedProfile, profile))
            {
                SelectedProfile = Profiles.FirstOrDefault(item => item.IsActive) ?? Profiles.FirstOrDefault();
            }
            _notificationService.ShowSuccess($"已删除配置文件“{profile.Name}”", "删除配置文件");
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"删除失败: {ex.Message}", "删除配置文件");
        }
    }

    public Task RenameProfileAsync(ProfileItemViewModel? profile)
    {
        if (profile == null) return Task.CompletedTask;
        _profileToRename = profile;
        RenameProfileName = profile.Name;
        IsRenameProfileDialogOpen = true;
        return Task.CompletedTask;
    }

    [RelayCommand]
    private void CancelRenameProfile() => IsRenameProfileDialogOpen = false;

    [RelayCommand]
    private async Task ConfirmRenameProfileAsync()
    {
        var profile = _profileToRename;
        if (profile == null) return;
        var name = RenameProfileName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            _notificationService.ShowWarning("请输入配置文件名称", "重命名配置文件");
            return;
        }
        try
        {
            await SuppressLocalChangeAsync(() =>
                _profileService.RenameProfileAsync(profile.Id, name));
            IsRenameProfileDialogOpen = false;
            await LoadProfilesAsync();
            _notificationService.ShowSuccess("配置文件名称已更新", "重命名配置文件");
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"重命名失败: {ex.Message}", "重命名配置文件");
        }
    }

    public async Task DuplicateProfileAsync(ProfileItemViewModel? profile)
    {
        if (profile == null) return;

        var newName = $"{profile.Name} (Copy)";
        try
        {
            await SuppressLocalChangeAsync(() =>
                _profileService.DuplicateProfileAsync(profile.Id, newName));
            await LoadProfilesAsync();
            _notificationService.ShowSuccess($"已复制配置文件为“{newName}”", "复制配置文件");
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"复制失败: {ex.Message}", "复制配置文件");
        }
    }

    /// <summary>设为当前配置（右键菜单 / 选中自动切换共用）。</summary>
    public async Task SetActiveProfileAsync(ProfileItemViewModel? profile)
    {
        if (profile == null) return;

        try
        {
            await SuppressLocalChangeAsync(() =>
                _profileService.SetActiveProfileAsync(profile.Id));

            // 更新所有 Profile 的激活状态
            foreach (var p in Profiles)
            {
                p.IsActive = p.Id == profile.Id;
            }
            SelectedProfile = profile;
            _suppressActiveProfileSelection = true;
            ActiveProfileSelection = profile;
            _suppressActiveProfileSelection = false;
            await LoadProfileModsAsync(profile.Id);
            if (ActiveProfileChanged != null)
                foreach (Func<Task> refresh in ActiveProfileChanged.GetInvocationList()) await refresh();
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"切换失败: {ex.Message}", "切换配置文件");
        }
    }

    [RelayCommand]
    private async Task ToggleModEnabledAsync(ProfileModViewModel? profileMod)
    {
        if (profileMod == null || SelectedProfile == null) return;

        // 演示行不属于配置：启停只翻内存里的开关，让教程能演示这个动作，但绝不写库。
        if (profileMod.IsDemo)
        {
            profileMod.Enabled = !profileMod.Enabled;
            return;
        }

        var enabled = !profileMod.Enabled;
        try
        {
            await SuppressLocalChangeAsync(() =>
                _profileService.SetModEnabledAsync(SelectedProfile.Id, profileMod.ModId, enabled));
            profileMod.Enabled = enabled;
            if (profileMod.IsBslLoader && enabled)
            {
                var saved = await _profileService.GetProfileByIdAsync(SelectedProfile.Id);
                if (saved != null)
                {
                    var states = saved.Mods.ToDictionary(item => item.ModId, item => item.Enabled);
                    foreach (var card in ProfileMods)
                        if (states.TryGetValue(card.ModId, out var value)) card.Enabled = value;
                }
            }
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"更新模组状态失败: {ex.Message}", "配置文件");
        }
    }

    // ── 模组选项覆盖层（应用内模态弹窗，非独立页面） ──

    [ObservableProperty]
    private bool _isModOptionsDialogOpen;

    [ObservableProperty]
    private ProfileModOptionsDialogViewModel? _modOptionsDialog;

    /// <summary>右键“移动到指定位置”输入面板。</summary>
    [ObservableProperty]
    private bool _isMoveToPositionDialogOpen;

    [ObservableProperty]
    private string _moveToPositionText = string.Empty;

    [ObservableProperty]
    private string _moveToPositionError = string.Empty;

    public bool HasMoveToPositionError => !string.IsNullOrWhiteSpace(MoveToPositionError);

    partial void OnMoveToPositionErrorChanged(string value) => OnPropertyChanged(nameof(HasMoveToPositionError));

    [RelayCommand]
    private void OpenMoveToPosition(ProfileModViewModel? target)
    {
        if (target == null || !target.CanDrag || ProfileMods.Count == 0) return;
        if (!target.IsSelected)
        {
            foreach (var mod in ProfileMods) mod.IsSelected = false;
            target.IsSelected = true;
        }

        SetModSelectionAnchor(target);
        MoveToPositionText = target.Position.ToString(CultureInfo.InvariantCulture);
        MoveToPositionError = string.Empty;
        IsMoveToPositionDialogOpen = true;
    }

    [RelayCommand]
    private void CancelMoveToPosition()
    {
        IsMoveToPositionDialogOpen = false;
        MoveToPositionError = string.Empty;
    }

    [RelayCommand]
    private async Task ConfirmMoveToPositionAsync()
    {
        MoveToPositionError = string.Empty;
        if (!int.TryParse(MoveToPositionText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var targetPosition))
        {
            MoveToPositionError = "请输入有效的整数位置。";
            return;
        }

        if (targetPosition < 1 || targetPosition > ProfileMods.Count)
        {
            MoveToPositionError = $"位置必须在 1 到 {ProfileMods.Count} 之间。";
            return;
        }

        var moving = ProfileMods.Where(mod => mod.IsSelected).ToList();
        if (moving.Count == 0 || moving.Any(mod => !mod.CanDrag))
        {
            MoveToPositionError = "当前选择中包含不能调整位置的模组。";
            return;
        }

        var movingIds = moving.Select(mod => mod.ModId).ToList();
        var others = ProfileMods.Where(mod => !movingIds.Contains(mod.ModId)).ToList();
        var insertIndex = Math.Clamp(targetPosition - 1, 0, others.Count);
        Guid? anchor = insertIndex < others.Count ? others[insertIndex].ModId : null;
        // 分隔符前一组的末尾使用分隔符锚点，不能借用另一组首项的 ID。
        if (_loaderOrderLocked
            && moving.All(mod => mod.IsFixedGroupMember == _bottomToTop)
            && insertIndex == GetLuaGroupBoundary(others))
            anchor = Guid.Empty;

        if (!CanMoveMods(movingIds, anchor))
        {
            MoveToPositionError = "该位置会破坏 Lua 模组或加载器的固定顺序。";
            return;
        }

        await MoveModsAsync(movingIds, anchor);
        CancelMoveToPosition();
    }

    /// <summary>右键“加入指定分组”：把当前或多选普通模组移动到用户分组末尾。</summary>
    [ObservableProperty]
    private bool _isAddToGroupDialogOpen;

    [ObservableProperty]
    private ProfileGroupChoiceViewModel? _selectedAddToGroup;

    public ObservableCollection<ProfileGroupChoiceViewModel> AddToGroupChoices { get; } = new();

    private Guid _addToGroupProfileId;

    [RelayCommand]
    private void OpenAddToGroup(ProfileModViewModel? target)
    {
        if (SelectedProfile is not { } profile || target is not { IsSeparator: false, CanDrag: true }
            || target.IsFixedGroupMember || IsProfileModsLoading) return;
        if (!target.IsSelected)
        {
            foreach (var mod in ProfileMods) mod.IsSelected = false;
            target.IsSelected = true;
        }
        SetModSelectionAnchor(target);

        var moving = ProfileMods.Where(mod => mod.IsSelected && mod.CanSelect).ToList();
        if (moving.Count == 0)
        {
            _notificationService.ShowInfo("请先选择要加入分组的普通模组。", "加入指定分组");
            return;
        }
        if (moving.Any(mod => mod.IsFixedGroupMember))
        {
            _notificationService.ShowWarning("固定区域中的模组不能加入用户分组。", "加入指定分组");
            return;
        }

        var groups = ProfileSeparators.Where(row => row.IsUserSeparator).OrderBy(row => row.Order).ToList();
        if (groups.Count == 0)
        {
            _notificationService.ShowInfo("当前配置文件还没有分组，请先添加分组。", "加入指定分组");
            return;
        }

        _addToGroupProfileId = profile.Id;
        AddToGroupChoices.Clear();
        foreach (var group in groups)
            AddToGroupChoices.Add(new ProfileGroupChoiceViewModel(group.ModId, group.ModName));
        SelectedAddToGroup = AddToGroupChoices[0];
        IsAddToGroupDialogOpen = true;
    }

    [RelayCommand]
    private void CancelAddToGroup()
    {
        IsAddToGroupDialogOpen = false;
        AddToGroupChoices.Clear();
        SelectedAddToGroup = null;
    }

    [RelayCommand]
    private async Task ConfirmAddToGroupAsync()
    {
        if (SelectedProfile is not { } profile || SelectedAddToGroup is not { } group
            || profile.Id != _addToGroupProfileId) return;
        var movingIds = ProfileMods.Where(mod => mod.IsSelected && mod.CanSelect && !mod.IsFixedGroupMember)
            .Select(mod => mod.ModId).ToArray();
        if (movingIds.Length == 0)
        {
            CancelAddToGroup();
            return;
        }
        try
        {
            var moved = 0;
            await SuppressLocalChangeAsync(async () =>
                moved = await _profileService.MoveModsToGroupAsync(profile.Id, group.Id, movingIds));
            IsAddToGroupDialogOpen = false;
            AddToGroupChoices.Clear();
            SelectedAddToGroup = null;
            await ApplySavedProfileOrderAsync(profile.Id);
            _notificationService.ShowSuccess($"已将 {moved} 个模组加入分组“{group.Name}”", "加入指定分组");
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"加入分组失败: {ex.Message}", "加入指定分组");
        }
    }

    /// <summary>拖动模组到冻结分组标题上松手：把拖动集加入该分组。</summary>
    public async Task DropModsIntoGroupAsync(ProfileModViewModel separator, IReadOnlyList<Guid> movingIds)
    {
        if (SelectedProfile is not { } profile || !separator.IsUserSeparator || IsProfileModsLoading) return;
        var expanded = ExpandMovingRows(movingIds);
        var modIds = ProfileMods.Where(mod => expanded.Contains(mod.ModId) && mod.CanSelect && !mod.IsFixedGroupMember)
            .Select(mod => mod.ModId).ToArray();
        if (modIds.Length == 0) return;
        var groupName = separator.ModName;
        try
        {
            var moved = 0;
            await SuppressLocalChangeAsync(async () =>
                moved = await _profileService.MoveModsToGroupAsync(profile.Id, separator.ModId, modIds));
            await ApplySavedProfileOrderAsync(profile.Id);
            if (moved > 0)
                _notificationService.ShowSuccess($"已将 {moved} 个模组加入分组“{groupName}”", "加入指定分组");
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"加入分组失败: {ex.Message}", "加入指定分组");
        }
    }

    /// <summary>
    /// 分组移动只改变顺序和边界：读取已保存配置后就地重排现有卡片，
    /// 不重建 ProfileMods，避免拖放后整页闪烁和缩略图重新解码。
    /// </summary>
    private async Task ApplySavedProfileOrderAsync(Guid profileId)
    {
        if (SelectedProfile?.Id != profileId) return;
        var saved = await _profileService.GetProfileByIdAsync(profileId);
        if (saved == null || SelectedProfile?.Id != profileId) return;
        foreach (var separator in saved.Separators)
        {
            var row = ProfileSeparators.FirstOrDefault(item => item.ModId == separator.Id);
            if (row == null) continue;
            row.Order = separator.Order;
            row.MemberCount = separator.MemberCount;
        }
        var cards = ProfileMods.ToDictionary(row => row.ModId);
        if (saved.Mods.Count != cards.Count || saved.Mods.Any(item => !cards.ContainsKey(item.ModId)))
        {
            await LoadProfileModsAsync(profileId);
            return;
        }
        var ordered = saved.Mods.OrderBy(item => item.Order).Select(item => cards[item.ModId]).ToList();
        for (var index = 0; index < ordered.Count; index++) ordered[index].Order = index;
        ProfileMods = new ObservableCollection<ProfileModViewModel>(ordered);
        RenumberProfileMods();
        ApplyModFilter();
        _loadedProfileId = saved.Id;
        _loadedProfileContent = ProfileContentSignature(saved);
    }

    [RelayCommand]
    private void OpenModOptions(ProfileModViewModel? profileMod)
    {
        if (profileMod == null || !profileMod.HasOptions) return;

        // 重新打开前先释放上一个弹窗解码的位图，避免连续开关累积原生内存。
        ReleaseModOptionsDialog();
        ModOptionsDialog = new ProfileModOptionsDialogViewModel(this, profileMod, _optionTranslation);
        IsModOptionsDialogOpen = true;
        _ = ModOptionsDialog.LoadImagesAsync();
        _ = ModOptionsDialog.LoadCachedTranslationsAsync();
    }

    [RelayCommand]
    public void CloseModOptions()
    {
        IsModOptionsDialogOpen = false;
        ReleaseModOptionsDialog();
        ModOptionsDialog = null;
    }

    /// <summary>关闭弹窗时释放位图；预览覆盖层若正显示弹窗图片，先关闭预览。</summary>
    private void ReleaseModOptionsDialog()
    {
        var dialog = ModOptionsDialog;
        if (dialog == null) return;
        if (_imagePreview is { IsOpen: true } preview && dialog.OwnsImage(preview.Image)) preview.Close();
        dialog.Dispose();
    }

    /// <summary>点击图片（模组图标/选项图/子选项图）：在主窗口顶层的覆盖层预览原图。</summary>
    public void ShowImagePreview(Bitmap? image, string? title) => _imagePreview?.Show(image, title);

    public Task ShowModImagePreviewAsync(Guid modId, string? title)
        => _imagePreview?.ShowOriginalAsync(() => _modService.ReadOriginalPreviewAsync(modId), title) ?? Task.CompletedTask;

    /// <summary>关闭共享预览覆盖层（选项弹窗释放自己按需解码的原图时使用）。</summary>
    internal void CloseImagePreview() => _imagePreview?.Close();

    /// <summary>预览覆盖层当前是否正显示指定位图。</summary>
    internal bool IsImagePreviewShowing(Bitmap? image)
        => _imagePreview is { IsOpen: true } preview && ReferenceEquals(preview.Image, image);

    /// <summary>
    /// 把模组卡片的当前选项选择持久化到当前 Profile。
    /// 本地状态已同步，抑制 ProfilesChanged 重载，避免重建卡片列表丢失覆盖层状态。
    /// </summary>
    public async Task PersistModOptionsAsync(ProfileModViewModel profileMod)
    {
        if (SelectedProfile == null) return;

        // 演示模组的选项改动只留在内存：它不在配置里，写库会生成一条指向虚拟模组的配置项。
        if (profileMod.IsDemo) return;

        try
        {
            await SuppressLocalChangeAsync(() =>
                _profileService.SetModOptionsAsync(SelectedProfile.Id, profileMod.ModId, profileMod.StoredOptions));
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"保存模组选项失败: {ex.Message}", "配置文件");
        }
    }

    [RelayCommand]
    private async Task RemoveModFromProfileAsync(ProfileModViewModel? profileMod)
    {
        if (profileMod == null || SelectedProfile == null) return;

        // 演示行没有对应的配置记录：只把这张卡片从当前列表撤掉，别去删真实的配置项。
        if (profileMod.IsDemo)
        {
            _demoRows.Remove(profileMod);
            ApplyModFilter();
            UpdateProfileModsEmptyFlag();
            return;
        }

        try
        {
            await SuppressLocalChangeAsync(() =>
                _profileService.RemoveModFromProfileAsync(SelectedProfile.Id, profileMod.ModId));
            AdjustSeparatorPositionsAfterRemoval(new[] { profileMod });
            ProfileMods.Remove(profileMod);
            SelectedProfile.ModCount = Math.Max(0, SelectedProfile.ModCount - 1);
            RenumberProfileMods();
            ApplyModFilter();
            UpdateProfileModsEmptyFlag();
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"移除模组失败: {ex.Message}", "配置文件");
        }
    }

    /// <summary>
    /// 拖拽排序落点处理：左侧配置文件列表第一位固定为最早创建的默认配置，其余可自由移动。
    /// </summary>
    public async Task MoveProfileAsync(Guid profileId, int targetIndex)
    {
        if (Profiles.Count == 0) return;
        var profile = Profiles.FirstOrDefault(p => p.Id == profileId);
        if (profile == null) return;

        // 默认配置（列表第一位）不可移动
        if (ReferenceEquals(profile, Profiles[0])) return;

        var currentIndex = Profiles.IndexOf(profile);
        var target = Math.Clamp(targetIndex, 1, Profiles.Count - 1);
        if (target == currentIndex) return;

        Profiles.Move(currentIndex, target);
        try
        {
            await SuppressLocalChangeAsync(() =>
                _profileService.ReorderProfilesAsync(Profiles.Select(p => p.Id).ToList()));
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"保存配置文件顺序失败: {ex.Message}", "配置文件");
            await LoadProfilesAsync();
        }
    }

    /// <summary>
    /// 拖拽排序落点处理：模组卡片拖到 anchorModId 之前（为空表示末尾）；
    /// movingModIds 可包含多个（多选拖动），保持其相对顺序整体移动。
    /// </summary>
    public async Task MoveModsAsync(IReadOnlyList<Guid> movingModIds, Guid? anchorModId)
    {
        if (SelectedProfile == null || IsProfileModsLoading) return;
        if (!CanMoveMods(movingModIds, anchorModId)) return;

        var fullRows = GetSortableRows();
        var movingSet = ExpandMovingRows(movingModIds).ToHashSet();
        if (movingSet.Count == 0 || movingSet.Count == fullRows.Count || movingSet.Contains(anchorModId ?? Guid.Empty)) return;

        var moving = fullRows.Where(mod => movingSet.Contains(mod.ModId)).ToList();
        var others = fullRows.Where(mod => !movingSet.Contains(mod.ModId)).ToList();
        // 收起分组带走的成员范围有明确终点，不能因组后插入或整组移动而吸收其它模组。
        var boundedMembers = ProfileSeparators.Where(row => row.MemberCount != null || row.IsCollapsed)
            .ToDictionary(row => row, row => GetSeparatorMembers(row).Select(member => member.ModId).ToHashSet());
        var originalInsertIndex = anchorModId == Guid.Empty ? GetLuaGroupBoundary(fullRows)
            : anchorModId is { } targetId ? fullRows.FindIndex(row => row.ModId == targetId) : fullRows.Count;
        foreach (var (separator, members) in boundedMembers)
        {
            var start = fullRows.IndexOf(separator);
            // 展开后仍允许向可见成员范围内插入模组。
            if (!separator.IsCollapsed && !movingSet.Contains(separator.ModId)
                && originalInsertIndex > start && originalInsertIndex <= start + 1 + members.Count)
                members.UnionWith(moving.Where(row => !row.IsSeparator && !row.IsFixedGroupMember).Select(row => row.ModId));
        }

        // 落点换算为"anchor 之前的非拖动项数量"，anchor 本身也在拖动集中时视为放到末尾
        var insertIndex = others.Count;
        if (anchorModId == Guid.Empty)
            insertIndex = GetLuaGroupBoundary(others);
        if (anchorModId is { } anchorId)
        {
            var anchorPos = -1;
            for (var i = 0; i < fullRows.Count; i++)
            {
                if (fullRows[i].ModId == anchorId)
                {
                    anchorPos = i;
                    break;
                }
            }
            if (anchorPos >= 0)
            {
                insertIndex = fullRows.Take(anchorPos).Count(mod => !movingSet.Contains(mod.ModId));
            }
        }

        var newOrder = new List<ProfileModViewModel>(fullRows.Count);
        newOrder.AddRange(others.Take(insertIndex));
        newOrder.AddRange(moving);
        newOrder.AddRange(others.Skip(insertIndex));

        if (newOrder.Select(mod => mod.ModId).SequenceEqual(fullRows.Select(mod => mod.ModId))) return;

        foreach (var (separator, members) in boundedMembers)
            separator.MemberCount = newOrder.SkipWhile(row => row != separator).Skip(1)
                .TakeWhile(row => !row.IsSeparator && !row.IsFixedGroupMember && members.Contains(row.ModId)).Count();
        ProfileMods = new ObservableCollection<ProfileModViewModel>(newOrder.Where(row => !row.IsSeparator));
        var ordinaryCount = 0;
        foreach (var row in newOrder.Where(row => !row.IsFixedGroupMember))
        {
            if (row.IsUserSeparator) row.Order = ordinaryCount;
            else ordinaryCount++;
        }
        ProfileSeparators = new ObservableCollection<ProfileModViewModel>(newOrder.Where(row => row.IsUserSeparator));
        RenumberProfileMods();
        ApplyModFilter();

        try
        {
            await SuppressLocalChangeAsync(() =>
                _profileService.ReorderProfileRowsAsync(
                    SelectedProfile.Id, CanonicalModIds(), BuildOrdinaryRows().Select(row => row.ModId).ToArray(),
                    ProfileSeparators.Where(row => row.MemberCount != null).ToDictionary(row => row.ModId, row => row.MemberCount!.Value)));
            // 更新卡片的持久化位次，切换方向时仍保持依赖模组之间的实际覆盖顺序。
            var canonicalIds = CanonicalModIds();
            for (var i = 0; i < canonicalIds.Count; i++) ProfileMods.First(mod => mod.ModId == canonicalIds[i]).Order = i;
        }
        catch (Exception ex)
        {
            _notificationService.ShowError($"保存部署顺序失败: {ex.Message}", "配置文件");
            await LoadProfileModsAsync(SelectedProfile.Id);
        }
    }

    private List<Guid> CanonicalModIds()
    {
        if (!_loaderOrderLocked)
            return ProfileMods.Select(mod => mod.ModId).ToList();
        var dependencies = ProfileMods.Where(mod => mod.BslRole == BslModRole.Dependency);
        if (_bottomToTop) dependencies = dependencies.Reverse();
        return ProfileMods.Where(mod => !mod.IsFixedGroupMember).Concat(dependencies)
            .Concat(ProfileMods.Where(mod => mod.IsBslLoader).OrderBy(mod => mod.Order))
            .Concat(ProfileMods.Where(mod => mod.BslRole == BslModRole.SmoothBoot).OrderBy(mod => mod.Order))
            .Select(mod => mod.ModId).ToList();
    }

    public bool CanMoveMods(IReadOnlyList<Guid> ids, Guid? anchor)
    {
        var rows = GetSortableRows();
        if (ids.Any(id => rows.All(row => row.ModId != id))) return false;
        var expandedIds = ExpandMovingRows(ids);
        if (anchor is { } target && expandedIds.Contains(target)) return false;
        var moving = rows.Where(mod => expandedIds.Contains(mod.ModId)).ToList();
        if (!_loaderOrderLocked)
            return moving.Count > 0 && moving.All(mod => mod.CanDrag)
                && (anchor == null || rows.Any(row => row.ModId == anchor));
        if (moving.Count == 0 || moving.Any(mod => !mod.CanDrag) || moving.Select(mod => mod.IsFixedGroupMember).Distinct().Count() != 1)
            return false;
        var beforeSeparator = moving[0].IsFixedGroupMember == _bottomToTop;
        if (beforeSeparator && anchor == null && rows.Any(mod => mod.IsFixedGroupMember)
            || !beforeSeparator && anchor == Guid.Empty) return false;
        // 两种部署方向都以分隔符为边界，不能借另一组的卡片越过分隔符。
        if (beforeSeparator && anchor is { } id
            && rows.Any(mod => mod.ModId == id && mod.IsFixedGroupMember != moving[0].IsFixedGroupMember)) return false;
        if (anchor is { } validAnchor && validAnchor != Guid.Empty && rows.All(row => row.ModId != validAnchor)) return false;
        var others = rows.Where(mod => !expandedIds.Contains(mod.ModId)).ToList();
        var index = anchor == Guid.Empty ? GetLuaGroupBoundary(others)
            : anchor is { } anchorId ? others.FindIndex(mod => mod.ModId == anchorId) : others.Count;
        if (index < 0) index = others.Count;
        others.InsertRange(index, moving);
        var ranks = others.Select(mod => BslProfilePolicy.PriorityRank(mod.BslRole)).ToList();
        return ranks.SequenceEqual(_bottomToTop ? ranks.OrderDescending() : ranks.Order());
    }

    private List<ProfileModViewModel> GetSortableRows()
    {
        var ordinary = BuildOrdinaryRows();
        var fixedRows = ProfileMods.Where(mod => mod.IsFixedGroupMember);
        return (_bottomToTop ? fixedRows.Concat(ordinary) : ordinary.Concat(fixedRows)).ToList();
    }

    public IReadOnlyList<Guid> ExpandMovingRows(IReadOnlyList<Guid> ids)
    {
        var expanded = ids.ToHashSet();
        foreach (var group in ProfileSeparators.Where(row => ids.Contains(row.ModId)))
            foreach (var member in GetSeparatorMembers(group)) expanded.Add(member.ModId);
        return GetSortableRows().Where(row => expanded.Contains(row.ModId)).Select(row => row.ModId).ToArray();
    }

    private void RenumberProfileMods()
    {
        for (var index = 0; index < ProfileMods.Count; index++)
        {
            ProfileMods[index].Position = index + 1;
        }
    }

    /// <summary>没有真实模组、也没有演示行时才算空配置，否则“暂无模组”会压住演示卡片。</summary>
    private void UpdateProfileModsEmptyFlag()
        => IsProfileModsEmpty = ProfileMods.Count == 0 && ProfileSeparators.Count == 0 && _demoRows.Count == 0;
}
