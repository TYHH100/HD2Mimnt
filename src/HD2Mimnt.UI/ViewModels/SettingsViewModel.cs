using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Infrastructure.Services;
using HD2Mimnt.Core.Localization;
using HD2Mimnt.UI.Localization;
using HD2Mimnt.UI.Services;

namespace HD2Mimnt.UI.ViewModels;

public partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly SettingsService _settingsService;
    private readonly GameDetectionService _gameDetectionService;
    private readonly NotificationService _notificationService;
    private readonly IImageCacheService _imageCacheService;
    private readonly DownloadSettingsService _downloadSettingsService;
    private readonly StorageSettingsService? _storageSettings;
    private readonly UiLocalization? _localization;
    private readonly IConfirmationService? _confirmationService;
    private readonly IBrowserLauncher _browserLauncher;
    private bool _syncingLanguage;
    private readonly SemaphoreSlim _languageGate = new(1, 1);
    private int _pendingLanguageChanges;

    [ObservableProperty] private string _selectedLanguageCode = LanguageCodes.Automatic;
    [ObservableProperty] private bool _isChangingLanguage;
    public Task LanguageChangeTask { get; private set; } = Task.CompletedTask;
    public IReadOnlyList<LanguageInfo> LanguageOptions { get; }
    public string CurrentLanguageText
    {
        get
        {
            var language = _localization?.Service?.CurrentLanguage ?? LanguageCodes.SimplifiedChinese;
            var name = LanguageOptions.FirstOrDefault(option => option.Code == language)?.NativeName ?? language;
            return (_localization ?? UiLocalization.Current).Format("Settings.Language.Current", name);
        }
    }

    [ObservableProperty] private string _gamePath = string.Empty;
    [ObservableProperty] private string _hellForgePath = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHellForgeGameSource))]
    private bool _isOfficialGameSource = true;
    [ObservableProperty] private bool _autoDetectGame = true;

    public bool IsHellForgeGameSource
    {
        get => !IsOfficialGameSource;
        set
        {
            if (!OperatingSystem.IsWindows()) return;
            IsOfficialGameSource = !value;
        }
    }

    /// <summary>HellForge 游戏源与专页仅 Windows 可用。</summary>
    public bool IsHellForgeSourceSupported => OperatingSystem.IsWindows();
    [ObservableProperty] private DeploymentMethod _defaultDeploymentMethod = DeploymentMethod.Copy;
    [ObservableProperty] private bool _deployBottomToTop;
    [ObservableProperty] private bool _autoDeployAfterChange;
    [ObservableProperty] private int _autoDeployDelaySeconds = SettingKeys.DefaultAutoDeployDelaySeconds;
    [ObservableProperty] private bool _checkBeforeDeploy = true;
    [ObservableProperty] private bool _overwriteDeploymentConflicts = true;
    [ObservableProperty] private bool _deleteUnmanagedPatches = true;
    [ObservableProperty] private bool _showThumbnails = true;
    [ObservableProperty] private bool _showGpuUsage;
    // 模组创建页：点击子选项跳到右侧卡片、双击当前选项回到顶部。
    [ObservableProperty] private bool _creatorJumpToSubOption = true;
    [ObservableProperty] private bool _creatorDoubleClickScrollTop = true;
    // 左侧选项列表是否启用树状折叠、是否自动展开选中项的子选项。
    [ObservableProperty] private bool _creatorEnableOptionTree = true;
    [ObservableProperty] private bool _creatorAutoExpandOptionTree = true;
    [ObservableProperty] private bool _searchFuzzy;
    [ObservableProperty] private bool _searchPinyin;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGlassMaterialVisible))]
    [NotifyPropertyChangedFor(nameof(IsGlassBlurEnabled))]
    private string _theme = AppThemeService.DefaultTheme;
    [ObservableProperty] private string _listDensity = "Comfortable";
    [ObservableProperty] private string _backgroundImagePath = string.Empty;
    [ObservableProperty] private string _backgroundImageFolder = string.Empty;
    [ObservableProperty] private bool _backgroundRandomOnStartup;
    [ObservableProperty] private double _backgroundImageOpacity = 25;
    [ObservableProperty] private double _backgroundBlur = 0;
    [ObservableProperty] private double _cardOpacity = 100;
    /// <summary>界面字体来源：内置默认、系统字体族或字体文件。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFontFamilySelectionVisible))]
    [NotifyPropertyChangedFor(nameof(IsFontFileSelectionVisible))]
    [NotifyPropertyChangedFor(nameof(FontPreviewFamily))]
    private string _fontSource = AppFontService.SourceDefault;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FontPreviewFamily))]
    private string _fontFamilyName = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FontPreviewFamily))]
    private string _fontFilePath = string.Empty;
    /// <summary>浅色主题的窗口毛玻璃强度；0 为关闭。仅浅色变体生效，深色与皮肤主题保持原观感。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGlassBlurEnabled))]
    private double _glassIntensity = GlassMaterialService.DefaultIntensity;
    /// <summary>实时玻璃的模糊半径（DIP）；0 为完全清晰（纯玻璃），越大越朦胧。</summary>
    [ObservableProperty] private double _glassBlur = LiveBackdropService.DefaultBlur;
    /// <summary>
    /// 自绘实时玻璃，默认关闭：只有它能提供可调的模糊半径，但代价是必须把窗口排除在截屏之外——
    /// 开启期间窗口在截图/录屏里是一片空白。关闭时走系统丙烯酸：窗口能被正常拍到，模糊程度由系统固定。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGlassBlurEnabled))]
    private bool _glassLiveBackdrop;
    [ObservableProperty] private bool _enableAnimations = true;
    [ObservableProperty] private bool _autoSwitchProfileOnSelect = true;
    [ObservableProperty] private bool _autoCheckConflicts;
    [ObservableProperty] private bool _lockLoaders;
    [ObservableProperty] private bool _freeLoaderOrder;
    [ObservableProperty] private bool _autoAddImportedMods;
    [ObservableProperty] private bool _chooseGroupWhenAdding;
    [ObservableProperty] private bool _pinExpandedGroups;
    [ObservableProperty] private bool _modOptionsCardLayout;
    [ObservableProperty] private bool _importAutoClose;
    [ObservableProperty] private bool _keepModVersions;
    [ObservableProperty] private bool _allowDuplicateImports;
    [ObservableProperty] private string _modNoticeStyle = "Badge";
    [ObservableProperty] private string _modNoticeDismiss = "Click";
    [ObservableProperty] private bool _updateSameGuidOnImport = true;
    [ObservableProperty] private bool _luaAutoExtract;
    [ObservableProperty] private bool _compatibilityCheckOnStartup;
    [ObservableProperty] private bool _compatibilityEnableBatchRepair;
    [ObservableProperty] private bool _compatibilityAutoCheckImport;
    [ObservableProperty] private bool _forceManifestV1 = true;
    /// <summary>实验功能总开关之一：模组库右键的纹理降采样工具，默认关闭。</summary>
    [ObservableProperty] private bool _textureDownscaleEnabled;
    /// <summary>实验功能总开关之一：资源引用关系与统一持久化索引，默认关闭。</summary>
    [ObservableProperty] private bool _resourceRelationshipsEnabled;
    [ObservableProperty] private string _selectedCategory = "游戏";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private string _cacheStatus = "缓存信息未加载";
    [ObservableProperty] private int _downloadParallelSegments = 4;
    [ObservableProperty] private int _downloadSegmentSizeKiB = 256;
    [ObservableProperty] private int _downloadMaxRetries = 2;
    [ObservableProperty] private int _downloadRetryDelayMs = 500;
    [ObservableProperty] private bool _downloadEnableResume = true;
    [ObservableProperty] private string _appDataPath = string.Empty;
    [ObservableProperty] private string _modsStoragePath = string.Empty;
    [ObservableProperty] private string _tempCachePath = string.Empty;
    [ObservableProperty] private bool _storageRestartRequired;
    public string ActiveStoragePaths => _storageSettings == null ? string.Empty :
        (_localization ?? UiLocalization.Current).Format("Settings.Storage.ActivePaths",
            _storageSettings.Current.AppDataPath, _storageSettings.Current.ModsPath, _storageSettings.Current.CachePath);

    public IEnumerable<DeploymentMethod> DeploymentMethods => Enum.GetValues<DeploymentMethod>();
    public IEnumerable<string> ThemeOptions { get; } = new[]
        { AppThemeService.Dark, AppThemeService.Light, AppThemeService.System, AppThemeService.Ore, AppThemeService.Helldivers };
    public IEnumerable<string> ListDensityOptions { get; } = new[] { "Comfortable", "Compact" };
    public IEnumerable<string> NoticeStyleOptions { get; } = new[] { "Badge", "Outline", "BadgeBlink" };
    public IEnumerable<string> NoticeDismissOptions { get; } = new[] { "Click", "Hover" };
    public IEnumerable<string> FontSourceOptions { get; } = new[] { AppFontService.SourceDefault, AppFontService.SourceInstalled, AppFontService.SourceFile };
    /// <summary>已安装字体族；枚举完成后一次性替换，避免下拉打开期间集合增减。</summary>
    [ObservableProperty] private IReadOnlyList<string> _systemFontFamilies = Array.Empty<string>();
    public bool IsFontFamilySelectionVisible => FontSource == AppFontService.SourceInstalled;
    public bool IsFontFileSelectionVisible => FontSource == AppFontService.SourceFile;
    /// <summary>设置页的即时预览；默认字体显示内置默认字体。</summary>
    public Avalonia.Media.FontFamily FontPreviewFamily =>
        AppFontService.Resolve(FontSource, FontFamilyName, FontFilePath)
        ?? new Avalonia.Media.FontFamily(AppFontService.DefaultFontFamily);
    public NexusModsAccountViewModel? NexusAccount { get; }
    public AyakaModsAccountViewModel? AyakaAccount { get; }
    public event EventHandler<string>? ThemeChanged;
    public event EventHandler<string>? ListDensityChanged;
    public event EventHandler? AppearanceChanged;
    public event EventHandler<bool>? AutoCheckConflictsChanged;
    /// <summary>游戏分类保存后游戏源实际变化（true = HellForge）；保存失败不发布。</summary>
    public event EventHandler<bool>? GameSourceChanged;

    /// <summary>HellForge 专页入口只在已保存的游戏源为 HellForge 时显示，不随未保存的草稿切换。</summary>
    public bool ShowHellForgeEntry => OperatingSystem.IsWindows()
        && _settingsService.GetGameInstallationMode() == GameInstallationMode.HellForge;

    public bool IsGameCategoryVisible => IsSectionVisible("游戏");
    public bool IsProfileCategoryVisible => IsSectionVisible("配置文件");
    public bool IsDeploymentCategoryVisible => IsSectionVisible("部署");
    public bool IsLibraryCategoryVisible => IsSectionVisible("模组库");
    public bool IsCreatorCategoryVisible => IsSectionVisible("模组创建");
    public bool IsSearchCategoryVisible => IsSectionVisible("搜索");
    public bool IsCompatibilityCategoryVisible => IsSectionVisible("兼容性");
    public bool IsAppearanceCategoryVisible => IsSectionVisible("外观");

    /// <summary>
    /// 毛玻璃只在浅色生效时展示：深色与皮肤主题不参与该材质，
    /// 「跟随系统」时按系统实际变体判断。
    /// </summary>
    public bool IsGlassMaterialVisible => Theme switch
    {
        AppThemeService.Light => true,
        AppThemeService.System => GlassMaterialService.IsLightThemeActive(),
        _ => false
    };

    /// <summary>毛玻璃关闭（强度 0）时窗口不着色，模糊参数没有作用对象，滑块置灰。
    /// 未开启自绘实时玻璃时走系统丙烯酸，半径由系统固定，模糊滑块同样没有作用对象。</summary>
    public bool IsGlassBlurEnabled =>
        IsGlassMaterialVisible && GlassIntensity > GlassMaterialService.MinIntensity && GlassLiveBackdrop;
    public bool IsCacheCategoryVisible => IsSectionVisible("缓存");
    public bool IsDownloadCategoryVisible => IsSectionVisible("下载");
    public bool IsStorageCategoryVisible => IsSectionVisible("存储位置");
    public bool IsAccountCategoryVisible => IsSectionVisible("账号");
    public bool IsAiCategoryVisible => IsSectionVisible("AI 服务");
    public bool IsExperimentalCategoryVisible => IsSectionVisible("实验功能");
    public AiTranslationSettingsViewModel? AiTranslation { get; }

    public SettingsViewModel(SettingsService settingsService, GameDetectionService gameDetectionService, NotificationService notificationService, IImageCacheService imageCacheService,
        DownloadSettingsService? downloadSettings = null, UiLocalization? localization = null, StorageSettingsService? storageSettings = null,
        NexusModsAccountViewModel? nexusAccount = null, AyakaModsAccountViewModel? ayakaAccount = null,
        IConfirmationService? confirmationService = null, ModCompatibilityService? compatibilityService = null,
        AiTranslationSettingsViewModel? aiTranslation = null, AppUpdateViewModel? appUpdate = null,
        IBrowserLauncher? browserLauncher = null, IGameCpuSchedulingService? cpuScheduling = null)
    {
        AiTranslation = aiTranslation;
        AppUpdate = appUpdate;
        _browserLauncher = browserLauncher ?? new SystemBrowserLauncher();
        _settingsService = settingsService;
        _gameDetectionService = gameDetectionService;
        _notificationService = notificationService;
        _imageCacheService = imageCacheService;
        // 测试直接构造时可省略；宿主注入共享单例，避免重复读取下载设置
        _downloadSettingsService = downloadSettings ?? new DownloadSettingsService(settingsService);
        _storageSettings = storageSettings;
        _localization = localization;
        _confirmationService = confirmationService;
        _compatibilityService = compatibilityService;
        NexusAccount = nexusAccount;
        AyakaAccount = ayakaAccount;
        LanguageOptions = new[] { new LanguageInfo(LanguageCodes.Automatic, "跟随系统") }
            .Concat(localization?.Service?.SupportedLanguages ?? new HD2Mimnt.Application.Localization.TranslationCatalog().SupportedLanguages)
            .ToArray();
        if (_localization != null) _localization.PropertyChanged += OnUiLanguageChanged;
        SynchronizeLanguage();
        LoadEntryVisibility();
        LoadLogSettings();
        // 「跟随系统」时系统深浅色切换会改变毛玻璃滑块的可见性。
        if (global::Avalonia.Application.Current is { } app) app.ActualThemeVariantChanged += OnActualThemeVariantChanged;
        InitializeCpuScheduling(cpuScheduling);
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e)
    {
        if (Theme != AppThemeService.System) return;
        OnPropertyChanged(nameof(IsGlassMaterialVisible));
        OnPropertyChanged(nameof(IsGlassBlurEnabled));
    }

    partial void OnSelectedLanguageCodeChanged(string value)
    {
        // ComboBox 初始化/重建选中项时可能短暂回写 null；这不是用户的语言选择。
        if (string.IsNullOrWhiteSpace(value)) return;
        if (!_syncingLanguage && _localization?.Service is { } service && (_pendingLanguageChanges > 0 || value != service.SelectedLanguage))
            LanguageChangeTask = ApplyLanguageAsync(value);
    }

    private async Task ApplyLanguageAsync(string code)
    {
        _pendingLanguageChanges++;
        IsChangingLanguage = true;
        await _languageGate.WaitAsync();
        try
        {
            await _localization!.Service!.SetLanguageAsync(code);
        }
        catch (Exception ex)
        {
            StatusMessage = _localization!.Format("Settings.Language.ChangeFailed", ex.Message);
            _notificationService.ShowError(StatusMessage, _localization["Settings.Title"]);
        }
        finally
        {
            _languageGate.Release();
            _pendingLanguageChanges--;
            IsChangingLanguage = _pendingLanguageChanges > 0;
            if (!IsChangingLanguage) SynchronizeLanguage();
        }
    }

    private void OnUiLanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(UiLocalization.Revision)) return;
        if (!IsChangingLanguage) SynchronizeLanguage();
        OnPropertyChanged(nameof(CurrentLanguageText));
        OnPropertyChanged(nameof(ActiveStoragePaths));
        OnPropertyChanged(nameof(CompatibilityDataStatusText));
        OnPropertyChanged(nameof(ArmorIndexStatusText));
        RefreshCpuSchedulingLocalizedText();
    }

    private void SynchronizeLanguage()
    {
        _syncingLanguage = true;
        try { SelectedLanguageCode = _localization?.Service?.SelectedLanguage ?? LanguageCodes.Automatic; }
        finally { _syncingLanguage = false; }
        OnPropertyChanged(nameof(CurrentLanguageText));
    }

    public void Dispose()
    {
        _compatibilityDataOperation?.Cancel();
        DisposeCpuScheduling();
        if (_localization != null) _localization.PropertyChanged -= OnUiLanguageChanged;
        if (global::Avalonia.Application.Current is { } app) app.ActualThemeVariantChanged -= OnActualThemeVariantChanged;
        NexusAccount?.Dispose();
    }

    public async Task StopAccountsAsync()
    {
        var nexus = NexusAccount?.StopAsync() ?? Task.CompletedTask;
        var ayaka = AyakaAccount?.StopAsync() ?? Task.CompletedTask;
        await Task.WhenAll(nexus, ayaka);
    }

    partial void OnSelectedCategoryChanged(string value)
    {
        var category = GetCategory(value);
        if (category != value)
        {
            SelectedCategory = category;
            return;
        }
        NotifyCategoryVisibilityChanged();
        if (value != "账号") _ = StopAccountsAsync();
        if (value == "兼容性") _ = UpdateStaleCompatibilityDataAsync();
        if (value == "外观") _ = LoadSystemFontsAsync();
    }

    /// <summary>系统字体枚举在后台执行且只做一次；完成后整体替换候选列表。</summary>
    private async Task LoadSystemFontsAsync()
    {
        if (SystemFontFamilies.Count > 0) return;
        var families = await Task.Run(AppFontService.GetInstalledFontFamilies);
        if (families.Count > 0 && SystemFontFamilies.Count == 0) SystemFontFamilies = families;
    }

    private void NotifyCategoryVisibilityChanged()
    {
        OnPropertyChanged(nameof(IsLogCategoryVisible));
        OnPropertyChanged(nameof(IsGameCategoryVisible));
        OnPropertyChanged(nameof(IsProfileCategoryVisible));
        OnPropertyChanged(nameof(IsDeploymentCategoryVisible));
        OnPropertyChanged(nameof(IsLibraryCategoryVisible));
        OnPropertyChanged(nameof(IsCreatorCategoryVisible));
        OnPropertyChanged(nameof(IsSearchCategoryVisible));
        OnPropertyChanged(nameof(IsCompatibilityCategoryVisible));
        OnPropertyChanged(nameof(IsAppearanceCategoryVisible));
        OnPropertyChanged(nameof(IsCacheCategoryVisible));
        OnPropertyChanged(nameof(IsDownloadCategoryVisible));
        OnPropertyChanged(nameof(IsStorageCategoryVisible));
        OnPropertyChanged(nameof(IsAccountCategoryVisible));
        OnPropertyChanged(nameof(IsAiCategoryVisible));
        OnPropertyChanged(nameof(IsExperimentalCategoryVisible));
        OnPropertyChanged(nameof(IsEntriesCategoryVisible));
        OnPropertyChanged(nameof(IsAboutCategoryVisible));
        OnPropertyChanged(nameof(IsSaveBarVisible));
    }

    partial void OnThemeChanged(string value) => ThemeChanged?.Invoke(this, value);

    partial void OnListDensityChanged(string value) => ListDensityChanged?.Invoke(this, value);

    /// <summary>关闭锁定时不再保留“自由排序（保留分组）”，避免重新开启锁定时意外恢复自由顺序。</summary>
    partial void OnLockLoadersChanged(bool value)
    {
        if (!value) FreeLoaderOrder = false;
    }


    [RelayCommand]
    public async Task LoadAsync()
    {
        IsLoading = true;
        try
        {
            SynchronizeLanguage();
            LoadEntryVisibility();
            LoadStoragePaths();
            LoadLogSettings();
            IsOfficialGameSource = !OperatingSystem.IsWindows()
                || _settingsService.GetGameInstallationMode() == GameInstallationMode.Official;
            OnPropertyChanged(nameof(ShowHellForgeEntry));
            GamePath = await _settingsService.GetSettingAsync(SettingKeys.GamePath, string.Empty);
            HellForgePath = await _settingsService.GetSettingAsync(SettingKeys.HellForgePath, string.Empty);
            AutoDetectGame = await _settingsService.GetSettingAsync(SettingKeys.GameAutoDetect, true);
            LoadCpuScheduling();
            AutoSwitchProfileOnSelect = await _settingsService.GetSettingAsync(SettingKeys.ProfilesAutoSwitchOnSelect, true);
            AutoCheckConflicts = await _settingsService.GetSettingAsync(SettingKeys.ProfilesAutoCheckConflicts, false);
            FreeLoaderOrder = await _settingsService.GetSettingAsync(SettingKeys.ProfilesFreeLoaderOrder, false);
            LockLoaders = await _settingsService.GetSettingAsync(SettingKeys.ProfilesLockLoaders, false);
            AutoAddImportedMods = await _settingsService.GetSettingAsync(SettingKeys.ProfilesAutoAddImportedMods, false);
            ChooseGroupWhenAdding = await _settingsService.GetSettingAsync(SettingKeys.ProfilesChooseGroupWhenAdding, false);
            PinExpandedGroups = await _settingsService.GetSettingAsync(SettingKeys.ProfilesPinExpandedGroups, false);
            ModOptionsCardLayout = await _settingsService.GetSettingAsync(SettingKeys.ProfilesModOptionsCardLayout, false);
            ImportAutoClose = await _settingsService.GetSettingAsync(SettingKeys.ImportAutoClose, false);
            KeepModVersions = await _settingsService.GetSettingAsync(SettingKeys.KeepModVersions, false);
            AllowDuplicateImports = await _settingsService.GetSettingAsync(SettingKeys.AllowDuplicateImports, false);
            ModNoticeStyle = await _settingsService.GetSettingAsync(SettingKeys.ModNoticeStyle, "Badge");
            ModNoticeDismiss = await _settingsService.GetSettingAsync(SettingKeys.ModNoticeDismiss, "Click");
            UpdateSameGuidOnImport = await _settingsService.GetSettingAsync(SettingKeys.UpdateSameGuidOnImport, true);
            LuaAutoExtract = await _settingsService.GetSettingAsync(SettingKeys.LuaAutoExtract, false);
            ForceManifestV1 = await _settingsService.GetSettingAsync(SettingKeys.ForceManifestV1, true);
            TextureDownscaleEnabled = await _settingsService.GetSettingAsync(SettingKeys.TextureDownscaleEnabled, false);
            ResourceRelationshipsEnabled = await _settingsService.GetSettingAsync(SettingKeys.ResourceRelationshipsEnabled, false);
            LoadCompatibilitySettings();
            AutoCheckConflictsChanged?.Invoke(this, AutoCheckConflicts);
            var method = await _settingsService.GetSettingAsync(SettingKeys.DefaultDeploymentMethod, DeploymentMethod.Copy.ToString());
            DefaultDeploymentMethod = Enum.TryParse<DeploymentMethod>(method, out var parsed) ? parsed : DeploymentMethod.Copy;
            DeployBottomToTop = await _settingsService.GetSettingAsync(SettingKeys.DefaultDeploymentOrder, DeploymentOrder.TopToBottom.ToString())
                == DeploymentOrder.BottomToTop.ToString();
            AutoDeployAfterChange = await _settingsService.GetSettingAsync(SettingKeys.DeploymentAutoDeployAfterChange, false);
            AutoDeployDelaySeconds = Math.Clamp(
                await _settingsService.GetSettingAsync(SettingKeys.DeploymentAutoDeployDelaySeconds, SettingKeys.DefaultAutoDeployDelaySeconds),
                SettingKeys.MinAutoDeployDelaySeconds, SettingKeys.MaxAutoDeployDelaySeconds);
            CheckBeforeDeploy = await _settingsService.GetSettingAsync(SettingKeys.DeploymentCheckBeforeDeploy, true);
            OverwriteDeploymentConflicts = await _settingsService.GetSettingAsync(SettingKeys.DeploymentOverwriteConflicts, true);
            DeleteUnmanagedPatches = await _settingsService.GetSettingAsync(SettingKeys.DeploymentDeleteUnmanagedPatches, true);
            ShowThumbnails = await _settingsService.GetSettingAsync(SettingKeys.ShowModThumbnails, true);
            ShowGpuUsage = await _settingsService.GetSettingAsync(SettingKeys.ShowGpuUsage, false);
            CreatorJumpToSubOption = await _settingsService.GetSettingAsync(SettingKeys.CreatorJumpToSubOption, true);
            CreatorDoubleClickScrollTop = await _settingsService.GetSettingAsync(SettingKeys.CreatorDoubleClickScrollTop, true);
            CreatorEnableOptionTree = await _settingsService.GetSettingAsync(SettingKeys.CreatorEnableOptionTree, true);
            CreatorAutoExpandOptionTree = await _settingsService.GetSettingAsync(SettingKeys.CreatorAutoExpandOptionTree, true);
            SearchFuzzy = await _settingsService.GetSettingAsync(SettingKeys.SearchFuzzy, false);
            SearchPinyin = await _settingsService.GetSettingAsync(SettingKeys.SearchPinyin, false);
            Theme = await _settingsService.GetSettingAsync(SettingKeys.Theme, AppThemeService.DefaultTheme);
            ListDensity = await _settingsService.GetSettingAsync(SettingKeys.ListDensity, "Comfortable");
            BackgroundImagePath = await _settingsService.GetSettingAsync(SettingKeys.BackgroundImagePath, string.Empty);
            BackgroundImageFolder = await _settingsService.GetSettingAsync(SettingKeys.BackgroundImageFolder, string.Empty);
            BackgroundRandomOnStartup = await _settingsService.GetSettingAsync(SettingKeys.BackgroundRandomOnStartup, false);
            BackgroundImageOpacity = await _settingsService.GetSettingAsync(SettingKeys.BackgroundImageOpacity, 25.0);
            BackgroundBlur = await _settingsService.GetSettingAsync(SettingKeys.BackgroundBlur, 0.0);
            CardOpacity = await _settingsService.GetSettingAsync(SettingKeys.CardOpacity, 100.0);
            FontSource = await _settingsService.GetSettingAsync(SettingKeys.FontSource, AppFontService.SourceDefault);
            FontFamilyName = await _settingsService.GetSettingAsync(SettingKeys.FontFamilyName, string.Empty);
            FontFilePath = await _settingsService.GetSettingAsync(SettingKeys.FontFilePath, string.Empty);
            GlassIntensity = await _settingsService.GetSettingAsync(SettingKeys.GlassIntensity, GlassMaterialService.DefaultIntensity);
            GlassBlur = await _settingsService.GetSettingAsync(SettingKeys.GlassBlur, LiveBackdropService.DefaultBlur);
            GlassLiveBackdrop = await _settingsService.GetSettingAsync(SettingKeys.GlassLiveBackdrop, false);
            EnableAnimations = await _settingsService.GetSettingAsync(SettingKeys.EnableAnimations, true);
            var downloads = await _downloadSettingsService.GetOptionsAsync();
            DownloadParallelSegments = downloads.MaxParallelSegments;
            DownloadSegmentSizeKiB = (int)(downloads.MinimumSegmentSize / 1024);
            DownloadMaxRetries = downloads.MaxRetries;
            DownloadRetryDelayMs = (int)downloads.RetryDelay.TotalMilliseconds;
            DownloadEnableResume = downloads.EnableResume;
            if (AiTranslation != null) await AiTranslation.LoadAsync();
            RefreshCacheStatus();
            StatusMessage = "设置已加载";
        }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        IsLoading = true;
        try
        {
            var category = SelectedCategory;
            if (category == "日志")
            {
                await SaveLogSettingsAsync();
                return;
            }
            if (category == "账号") return;
            if (category == "关于") return;
            if (category == "AI 服务")
            {
                if (AiTranslation == null)
                {
                    StatusMessage = "AI 设置未初始化";
                    return;
                }

                if (!await AiTranslation.SaveAsync())
                {
                    StatusMessage = AiTranslation.StatusMessage;
                    _notificationService.ShowError(StatusMessage, "设置");
                    return;
                }

                StatusMessage = AiTranslation.StatusMessage;
                _notificationService.ShowSuccess(StatusMessage, "设置");
                return;
            }
            if (category == "入口自定义")
            {
                await SaveEntryVisibilityAsync();
                StatusMessage = (_localization ?? UiLocalization.Current)["Settings.Entries.Saved"];
            }
            else if (category == "存储位置")
            {
                if (!IsStorageCategoryVisible) return;
                if (_storageSettings == null) throw new InvalidOperationException("存储设置服务未初始化。");
                await _storageSettings.SaveAsync(new(AppDataPath, ModsStoragePath, TempCachePath));
                LoadStoragePaths();
                StatusMessage = (_localization ?? UiLocalization.Current)[StorageRestartRequired
                    ? "Settings.Storage.Saved" : "Settings.Storage.Unchanged"];
            }
            else if (category == "下载")
            {
                var downloads = new DownloadOptions
                {
                    MaxParallelSegments = DownloadParallelSegments,
                    MinimumSegmentSize = DownloadSegmentSizeKiB * 1024L,
                    MaxRetries = DownloadMaxRetries,
                    RetryDelay = TimeSpan.FromMilliseconds(DownloadRetryDelayMs),
                    EnableResume = DownloadEnableResume
                };
                await _downloadSettingsService.SaveAsync(downloads);
                if (DownloadParallelSegments > DownloadOptions.ParallelSegmentsWarningThreshold)
                {
                    StatusMessage = (_localization ?? UiLocalization.Current)["Settings.Download.HighConcurrencyWarning"];
                    _notificationService.ShowWarning(StatusMessage, "设置");
                    return;
                }
                StatusMessage = "下载设置已保存，下次下载生效";
            }
            else if (category == "游戏")
            {
                var mode = !OperatingSystem.IsWindows() || IsOfficialGameSource
                    ? GameInstallationMode.Official : GameInstallationMode.HellForge;
                var previousMode = _settingsService.GetGameInstallationMode();
                await _gameDetectionService.SavePreferencesAsync(mode, GamePath, HellForgePath, AutoDetectGame);
                GamePath = await _settingsService.GetSettingAsync(SettingKeys.GamePath, string.Empty);
                HellForgePath = await _settingsService.GetSettingAsync(SettingKeys.HellForgePath, string.Empty);
                OnPropertyChanged(nameof(ShowHellForgeEntry));
                await SaveCpuSchedulingAsync();
                if (previousMode != mode) GameSourceChanged?.Invoke(this, mode == GameInstallationMode.HellForge);
                StatusMessage = "设置已保存";
            }
            else
            {
                var values = category switch
                {
                    "配置文件" => GetProfilePreferences().Concat(GetDeploymentPreferences())
                        .ToDictionary(pair => pair.Key, pair => pair.Value),
                    "模组库" => GetLibraryPreferences().Concat(GetSearchPreferences())
                        .ToDictionary(pair => pair.Key, pair => pair.Value),
                    "模组创建" => new Dictionary<string, object>
                    {
                        [SettingKeys.CreatorJumpToSubOption] = CreatorJumpToSubOption,
                        [SettingKeys.CreatorDoubleClickScrollTop] = CreatorDoubleClickScrollTop,
                        [SettingKeys.CreatorEnableOptionTree] = CreatorEnableOptionTree,
                        [SettingKeys.CreatorAutoExpandOptionTree] = CreatorAutoExpandOptionTree
                    },
                    "外观" => GetAppearancePreferences(),
                    "兼容性" => new Dictionary<string, object>
                    {
                        [SettingKeys.CompatibilityCheckOnStartup] = CompatibilityCheckOnStartup,
                        [SettingKeys.CompatibilityEnableBatchRepair] = CompatibilityEnableBatchRepair,
                        [SettingKeys.CompatibilityAutoCheckImport] = CompatibilityAutoCheckImport
                    },
                    "实验功能" => new Dictionary<string, object>
                    {
                        [SettingKeys.TextureDownscaleEnabled] = TextureDownscaleEnabled,
                        [SettingKeys.ResourceRelationshipsEnabled] = ResourceRelationshipsEnabled
                    },
                    _ => throw new InvalidOperationException("请选择有效的设置分类。")
                };
                // 同标签内的全部设置一次提交；失败不发布部分设置或运行时事件。
                await _settingsService.SetSettingsAsync(values);
                if (category == "配置文件") AutoCheckConflictsChanged?.Invoke(this, AutoCheckConflicts);
                if (category == "外观") AppearanceChanged?.Invoke(this, EventArgs.Empty);
                StatusMessage = category switch
                {
                    "配置文件" => "配置文件设置已保存",
                    "兼容性" => (_localization ?? UiLocalization.Current)["Settings.Compatibility.Saved"],
                    _ => "设置已保存"
                };
            }
            _notificationService.ShowSuccess(StatusMessage, "设置");
        }
        catch (Exception ex)
        {
            StatusMessage = (_localization ?? UiLocalization.Current).Format("Settings.SaveFailed", ex.Message);
            _notificationService.ShowError(StatusMessage, "设置");
        }
        finally { IsLoading = false; }
    }

    private Dictionary<string, object> GetProfilePreferences() => new()
    {
        [SettingKeys.ProfilesAutoAddImportedMods] = AutoAddImportedMods,
        [SettingKeys.ProfilesChooseGroupWhenAdding] = ChooseGroupWhenAdding,
        [SettingKeys.ProfilesPinExpandedGroups] = PinExpandedGroups,
        [SettingKeys.ProfilesModOptionsCardLayout] = ModOptionsCardLayout,
        [SettingKeys.ProfilesLockLoaders] = LockLoaders,
        [SettingKeys.ProfilesFreeLoaderOrder] = FreeLoaderOrder,
        [SettingKeys.ProfilesAutoSwitchOnSelect] = AutoSwitchProfileOnSelect,
        [SettingKeys.ProfilesAutoCheckConflicts] = AutoCheckConflicts
    };

    private Dictionary<string, object> GetDeploymentPreferences() => new()
    {
        [SettingKeys.DefaultDeploymentMethod] = DefaultDeploymentMethod.ToString(),
        [SettingKeys.DefaultDeploymentOrder] = (DeployBottomToTop ? DeploymentOrder.BottomToTop : DeploymentOrder.TopToBottom).ToString(),
        [SettingKeys.DeploymentAutoDeployAfterChange] = AutoDeployAfterChange,
        [SettingKeys.DeploymentAutoDeployDelaySeconds] = Math.Clamp(
            AutoDeployDelaySeconds,
            SettingKeys.MinAutoDeployDelaySeconds, SettingKeys.MaxAutoDeployDelaySeconds),
        [SettingKeys.DeploymentCheckBeforeDeploy] = CheckBeforeDeploy,
        [SettingKeys.DeploymentOverwriteConflicts] = OverwriteDeploymentConflicts,
        [SettingKeys.DeploymentDeleteUnmanagedPatches] = DeleteUnmanagedPatches
    };

    private Dictionary<string, object> GetLibraryPreferences() => new()
    {
        [SettingKeys.ShowModThumbnails] = ShowThumbnails,
        [SettingKeys.ShowGpuUsage] = ShowGpuUsage,
        [SettingKeys.ImportAutoClose] = ImportAutoClose,
        [SettingKeys.KeepModVersions] = KeepModVersions,
        [SettingKeys.AllowDuplicateImports] = AllowDuplicateImports,
        [SettingKeys.ModNoticeStyle] = ModNoticeStyle,
        [SettingKeys.ModNoticeDismiss] = ModNoticeDismiss,
        [SettingKeys.UpdateSameGuidOnImport] = UpdateSameGuidOnImport,
        [SettingKeys.LuaAutoExtract] = LuaAutoExtract
    };

    private Dictionary<string, object> GetSearchPreferences() => new()
    {
        [SettingKeys.SearchFuzzy] = SearchFuzzy,
        [SettingKeys.SearchPinyin] = SearchPinyin
    };

    private Dictionary<string, object> GetAppearancePreferences() => new()
    {
        [SettingKeys.Theme] = Theme,
        [SettingKeys.ListDensity] = ListDensity,
        [SettingKeys.BackgroundImagePath] = BackgroundImagePath,
        [SettingKeys.BackgroundImageFolder] = BackgroundImageFolder,
        [SettingKeys.BackgroundRandomOnStartup] = BackgroundRandomOnStartup,
        [SettingKeys.BackgroundImageOpacity] = BackgroundImageOpacity,
        [SettingKeys.BackgroundBlur] = BackgroundBlur,
        [SettingKeys.CardOpacity] = CardOpacity,
        [SettingKeys.FontSource] = FontSource,
        [SettingKeys.FontFamilyName] = FontFamilyName,
        [SettingKeys.FontFilePath] = FontFilePath,
        [SettingKeys.GlassIntensity] = Math.Clamp(GlassIntensity, GlassMaterialService.MinIntensity, GlassMaterialService.MaxIntensity),
        [SettingKeys.GlassBlur] = Math.Clamp(GlassBlur, LiveBackdropService.MinBlur, LiveBackdropService.MaxBlur),
        [SettingKeys.GlassLiveBackdrop] = GlassLiveBackdrop,
        [SettingKeys.EnableAnimations] = EnableAnimations
    };

    [RelayCommand]
    private async Task ToggleKeepModVersionsAsync()
    {
        // 切换控件会先切换自身状态；等待确认期间立即恢复已确认的值。
        OnPropertyChanged(nameof(KeepModVersions));
        if (!KeepModVersions && (_confirmationService == null || !await _confirmationService.ConfirmAsync(
                "保留模组历史版本", "开启后，使用压缩包或在线更新模组会保留之前的完整文件，可在模组详情中切换本地版本。每个版本都会额外占用磁盘空间，更新越多占用越大，且不会自动清理。切换后需检查模组选项；若该模组当前已部署，会自动增量更新游戏文件。关闭只停止保留新版本，已有版本仍可切换或手动删除。确定开启吗？")))
        {
            OnPropertyChanged(nameof(KeepModVersions));
            return;
        }
        KeepModVersions = !KeepModVersions;
    }

    [RelayCommand]
    private async Task DetectGameAsync()
    {
        // "自动识别"只适用于官方安装，HellForge 副本不参与 Steam 扫描。
        if (!IsOfficialGameSource) return;
        await _gameDetectionService.AutoDetectAsync(scanEvenIfConfigured: true);
        GamePath = _gameDetectionService.CurrentGameInfo?.Path ?? string.Empty;
        StatusMessage = _gameDetectionService.CurrentGameInfo?.Status.ToString() ?? "未检测到游戏";
    }

    [RelayCommand]
    private async Task ValidateGameAsync()
    {
        var mode = !OperatingSystem.IsWindows() || IsOfficialGameSource
            ? GameInstallationMode.Official : GameInstallationMode.HellForge;
        var path = IsOfficialGameSource ? GamePath : HellForgePath;
        var valid = await _gameDetectionService.ValidateGameInstallationAsync(mode, path);
        StatusMessage = valid
            ? IsOfficialGameSource ? "游戏目录有效" : "HellForge 安装目录有效"
            : IsOfficialGameSource ? "游戏目录无效" : "HellForge 安装目录无效";
        if (!valid)
        {
            _notificationService.ShowWithNavigation(
                NotificationLevel.Warning,
                IsOfficialGameSource ? "未找到有效的 Helldivers 2 游戏目录" : "未找到有效的 HellForge 安装目录",
                "打开设置",
                NotificationNavigationTarget.Settings,
                "游戏设置");
        }
    }

    [RelayCommand]
    private async Task ResetAsync()
    {
        IsLoading = true;
        try { await ResetSelectedCategoryAsync(); }
        catch (Exception ex)
        {
            StatusMessage = (_localization ?? UiLocalization.Current).Format("Settings.ResetFailed", ex.Message);
            _notificationService.ShowError(StatusMessage, "设置");
        }
        finally { IsLoading = false; }
    }

    private async Task ResetSelectedCategoryAsync()
    {
        var category = SelectedCategory;
        if (category == "账号") return;
        if (category == "关于") return;
        if (category == "AI 服务")
        {
            if (AiTranslation != null)
            {
                await AiTranslation.ResetAsync();
                StatusMessage = AiTranslation.StatusMessage;
            }
            return;
        }
        if (category == "入口自定义")
        {
            await _settingsService.SetSettingAsync(SettingKeys.HiddenEntries, Array.Empty<string>());
            LoadEntryVisibility();
            StatusMessage = (_localization ?? UiLocalization.Current)["Settings.Entries.Reset"];
            return;
        }
        if (category == "存储位置")
        {
            if (!IsStorageCategoryVisible || _storageSettings == null) return;
            AppDataPath = _storageSettings.Defaults.AppDataPath;
            ModsStoragePath = _storageSettings.Defaults.ModsPath;
            TempCachePath = _storageSettings.Defaults.CachePath;
            StatusMessage = (_localization ?? UiLocalization.Current)["Settings.Storage.Defaults"];
            return;
        }
        if (category == "外观")
        {
            // UI 分类还包含语言与隐藏入口；外观重置不能清空 UI.HiddenEntries。
            var defaults = new Dictionary<string, object>
            {
                [SettingKeys.Theme] = AppThemeService.DefaultTheme, [SettingKeys.ListDensity] = "Comfortable",
                [SettingKeys.BackgroundImagePath] = string.Empty, [SettingKeys.BackgroundImageFolder] = string.Empty,
                [SettingKeys.BackgroundRandomOnStartup] = false, [SettingKeys.BackgroundImageOpacity] = 25d,
                [SettingKeys.BackgroundBlur] = 0d, [SettingKeys.CardOpacity] = 100d,
                [SettingKeys.GlassIntensity] = GlassMaterialService.DefaultIntensity,
                [SettingKeys.GlassBlur] = LiveBackdropService.DefaultBlur,
                [SettingKeys.GlassLiveBackdrop] = false,
                [SettingKeys.EnableAnimations] = true, [SettingKeys.Language] = LanguageCodes.Automatic,
                [SettingKeys.FontSource] = AppFontService.SourceDefault,
                [SettingKeys.FontFamilyName] = string.Empty,
                [SettingKeys.FontFilePath] = string.Empty
            };
            await _settingsService.SetSettingsAsync(defaults);
        }
        else
        {
            var categories = category switch
            {
                "游戏" => new[] { "Game" },
                "配置文件" => new[] { "Profiles", "Deployment" },
                "模组库" => new[] { "Library", "Search" },
                "模组创建" => new[] { "Creator" },
                "下载" => new[] { "Download" },
                "兼容性" => new[] { "Compatibility" },
                "实验功能" => new[] { "Experimental" },
                "日志" => new[] { "Diagnostics" },
                _ => throw new InvalidOperationException("请选择有效的设置分类。")
            };
            await _settingsService.ResetCategoriesAsync(categories);
        }
        await LoadAsync();
        if (category == "游戏") await _gameDetectionService.ApplyConfiguredGameAsync();
        if (category == "外观") AppearanceChanged?.Invoke(this, EventArgs.Empty);
        StatusMessage = category switch
        {
            "兼容性" => (_localization ?? UiLocalization.Current)["Settings.Compatibility.Reset"],
            "下载" => "下载设置已恢复默认值",
            "日志" => "日志设置已恢复默认值",
            _ => "设置已恢复默认值"
        };
        _notificationService.ShowInfo(StatusMessage, "设置");
    }

    /// <summary>选图与清空共用保存流程，失败保持已保存的背景并提示。</summary>
    public async Task SetBackgroundImagePathAsync(string path)
    {
        try
        {
            await _settingsService.SetSettingAsync(SettingKeys.BackgroundImagePath, path);
            BackgroundImagePath = path;
            AppearanceChanged?.Invoke(this, EventArgs.Empty);
            StatusMessage = "背景图片已更新";
        }
        catch (Exception ex)
        {
            StatusMessage = (_localization ?? UiLocalization.Current).Format("Settings.SaveFailed", ex.Message);
            _notificationService.ShowError(StatusMessage, "设置");
        }
    }

    [RelayCommand]
    private Task ClearBackgroundImageAsync() => SetBackgroundImagePathAsync(string.Empty);

    /// <summary>选择或清空背景图片文件夹共用保存流程，失败保持已保存的文件夹并提示。</summary>
    public async Task SetBackgroundImageFolderAsync(string path)
    {
        try
        {
            await _settingsService.SetSettingAsync(SettingKeys.BackgroundImageFolder, path);
            BackgroundImageFolder = path;
            AppearanceChanged?.Invoke(this, EventArgs.Empty);
            StatusMessage = "背景文件夹已更新";
        }
        catch (Exception ex)
        {
            StatusMessage = (_localization ?? UiLocalization.Current).Format("Settings.SaveFailed", ex.Message);
            _notificationService.ShowError(StatusMessage, "设置");
        }
    }

    [RelayCommand]
    private Task ClearBackgroundImageFolderAsync() => SetBackgroundImageFolderAsync(string.Empty);

    /// <summary>选择字体文件后切到文件来源并刷新预览；保存设置后才应用到整个界面。</summary>
    public void SetFontFilePath(string? path)
    {
        FontFilePath = path ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(FontFilePath)) FontSource = AppFontService.SourceFile;
    }

    [RelayCommand]
    private void ClearFontFile()
    {
        FontFilePath = string.Empty;
        FontSource = AppFontService.SourceDefault;
    }

    [RelayCommand]
    private async Task ClearImageCacheAsync()
    {
        try
        {
            await _imageCacheService.ClearAllCachesAsync();
            RefreshCacheStatus();
            StatusMessage = "图片缓存已清理";
            _notificationService.ShowSuccess("图片缓存已清理", "缓存");
        }
        catch (Exception ex)
        {
            StatusMessage = $"缓存清理失败: {ex.Message}";
            _notificationService.ShowError(StatusMessage, "缓存");
        }
    }

    [RelayCommand]
    private void RefreshCache() => RefreshCacheStatus();

    private void RefreshCacheStatus()
    {
        var stats = _imageCacheService.GetStats();
        CacheStatus = $"内存 {stats.MemoryCacheCount} 项，磁盘 {stats.DiskCacheCount} 项，磁盘占用 {FormatBytes(stats.DiskCacheSizeBytes)}";
    }

    private void LoadStoragePaths()
    {
        if (_storageSettings == null) return;
        AppDataPath = _storageSettings.Selected.AppDataPath;
        ModsStoragePath = _storageSettings.Selected.ModsPath;
        TempCachePath = _storageSettings.Selected.CachePath;
        StorageRestartRequired = _storageSettings.RestartRequired;
        OnPropertyChanged(nameof(ActiveStoragePaths));
    }

    private void LoadCompatibilitySettings()
    {
        CompatibilityCheckOnStartup = _settingsService.GetSetting(SettingKeys.CompatibilityCheckOnStartup, false);
        CompatibilityEnableBatchRepair = _settingsService.GetSetting(SettingKeys.CompatibilityEnableBatchRepair, false);
        CompatibilityAutoCheckImport = _settingsService.GetSetting(SettingKeys.CompatibilityAutoCheckImport, false);
    }

    partial void OnForceManifestV1Changed(bool value)
    {
        _ = _settingsService.SetSettingAsync(SettingKeys.ForceManifestV1, value);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024d:0.##} KB";
        return $"{bytes / (1024d * 1024):0.##} MB";
    }
}
