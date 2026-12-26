using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Core.Hd2IAS;
using HD2Mimnt.Core.Resources;
using HD2Mimnt.Core.Services;
using System.Diagnostics;
using HD2Mimnt.UI.Services;
using HD2Mimnt.UI.Localization;

namespace HD2Mimnt.UI.ViewModels;

/// <summary>
/// 分类枚举的中文显示名（列表胶囊、分类下拉、详情面板共用，避免直接显示英文名）。
/// </summary>
public static class ModCategoryText
{
    public static string ToDisplay(ModCategory category) => category switch
    {
        ModCategory.Armor => "护甲",
        ModCategory.Weapon => "武器",
        ModCategory.Character => "角色",
        ModCategory.Audio => "音频",
        ModCategory.UI => "界面",
        ModCategory.Gameplay => "玩法",
        ModCategory.Visual => "视觉",
        ModCategory.Script => "脚本",
        ModCategory.Mixed => "混合",
        ModCategory.Other => "其他",
        _ => "未分类"
    };
}

/// <summary>
/// 模组列表项 ViewModel
/// 用于模组库列表显示，包含启用状态和选择状态
/// </summary>
public partial class ModItemViewModel : ObservableObject
{
    private Mod _mod;
    [ObservableProperty] private GpuUsageDisplay? _gpuUsage = new(null, GpuUsageScope.Library);
    [ObservableProperty] private bool _gpuUsageVisible;
    public ModCompatibilityBadgeViewModel? CompatibilityBadge { get; set; }
    public System.Windows.Input.ICommand? CheckCompatibilityCommand { get; set; }
    [ObservableProperty] private ModVersionsViewModel? _localVersions;
    /// <summary>详情面板的资源引用关系区块；实例恒定，未打开详情时保持空闲隐藏。</summary>
    public ModRelationshipsViewModel Relationships { get; } = new();

    public void ApplyContent(Mod saved)
    {
        _mod = saved;
        IsDeployed = false;
        RefreshUserTagItems();
        OnPropertyChanged(string.Empty);
    }

    /// <summary>仅同步名称/描述等摘要字段，保留当前部署状态和图片编辑状态。</summary>
    public void ApplyMetadata(Mod saved)
    {
        _mod = saved;
        RefreshUserTagItems();
        OnPropertyChanged(string.Empty);
    }

    public void SetThumbnailPath(string thumbnailPath)
    {
        _mod.ThumbnailPath = thumbnailPath;
        OnPropertyChanged(nameof(ThumbnailPath));
    }

    public async Task ApplyThumbnailAsync(string thumbnailPath, CancellationToken cancellationToken = default)
    {
        SetThumbnailPath(thumbnailPath);
        await ReloadIconAsync(cancellationToken);
    }

    /// <summary>图片文件已替换但路径不变，必须丢弃当前位图并重新解码（缓存键含修改时间）。</summary>
    public async Task ReloadIconAsync(CancellationToken cancellationToken = default)
    {
        Icon = null;
        if (string.IsNullOrEmpty(ThumbnailPath)) return;
        try
        {
            Icon = await ModImageCache.DecodeAsync(ThumbnailPath, 256, cancellationToken);
        }
        catch (OperationCanceledException) { }
        catch
        {
            // 图标加载失败，保持为 null
        }
    }

    // 基础信息
    public Guid Id => _mod.Id;
    public string Name => _mod.Name;
    public string Version => PlatformLink?.InstalledVersion ?? _mod.Version;
    public string Author => PlatformLink?.Author ?? _mod.Author;
    public string Description => _mod.Description;
    public bool IsHd2Ir => _mod.WorkflowType == "HD2IAS"
        || _mod.Tags.Contains(HD2Mimnt.Core.Hd2IAS.Hd2IasSourceTag.Value, StringComparer.OrdinalIgnoreCase);
    public bool IsHd2Cl => _mod.Tags.Contains(Hd2ClProductTag.Value, StringComparer.OrdinalIgnoreCase);
    public bool IsIas2 => _mod.Tags.Contains(HD2Mimnt.Core.Hd2IAS.Ias2ProductTag.Value, StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<string> Hd2IrComponents => _mod.LogicalMod?.Components
        .Select(component => $"{component.Name} · {component.DeployableFiles.Count}").ToArray() ?? [];
    public ModPlatformLink? PlatformLink => _mod.PlatformLink;
    public bool HasPlatformLink => PlatformLink != null;
    public bool CanCheckUpdates => PlatformLink?.SupportsUpdates == true;
    public bool HasAuthorPage => !string.IsNullOrWhiteSpace(AuthorPageUrl);
    public string SourceName => PlatformLink?.PlatformId switch
    { "ayakamods" => "Ayaka Mods", "nexusmods" => "Nexus Mods", _ => "作者主页" };
    public string AuthorPageUrl => AuthorWebsite.Normalize(PlatformLink?.AuthorUrl)
        ?? AuthorWebsite.Normalize(_mod.Manifest?.AuthorUrl) ?? string.Empty;
    public string PlatformLinkSummary => UiLocalization.Current.Translate(PlatformLink);
    public string PlatformLinkUrl => PlatformLink?.Url ?? string.Empty;

    public void ApplyPlatformLink(Mod saved)
    {
        _mod.PlatformLink = saved.PlatformLink;
        _mod.PlatformId = saved.PlatformId;
        _mod.PlatformModId = saved.PlatformModId;
        _mod.PlatformVersion = saved.PlatformVersion;
        _mod.NexusModId = saved.NexusModId;
        _mod.LastUpdateCheck = saved.LastUpdateCheck;
        _mod.ModifiedAt = saved.ModifiedAt;
        OnPropertyChanged(nameof(PlatformLink));
        OnPropertyChanged(nameof(HasPlatformLink));
        OnPropertyChanged(nameof(PlatformLinkSummary));
        OnPropertyChanged(nameof(PlatformLinkUrl));
        OnPropertyChanged(nameof(Version));
        OnPropertyChanged(nameof(Author));
        OnPropertyChanged(nameof(CanCheckUpdates));
        OnPropertyChanged(nameof(HasAuthorPage));
        OnPropertyChanged(nameof(SourceName));
        OnPropertyChanged(nameof(AuthorPageUrl));
        OpenSourcePageCommand.NotifyCanExecuteChanged();
        OpenAuthorPageCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ModifiedAtDisplay));
    }
    public string Path => _mod.Path;
    public ModCategory Category => _mod.Category;
    public ModStatus Status => _mod.Status;
    public ModNoticeKind Notice => _mod.Notice;
    public bool HasNotice => Notice != ModNoticeKind.None;

    /// <summary>提示方式：Badge（仅标志）、Outline（仅描边）、BadgeBlink（标志并闪烁）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNewNoticeBadge))]
    [NotifyPropertyChangedFor(nameof(ShowUpdatedNoticeBadge))]
    [NotifyPropertyChangedFor(nameof(ShowNoticeOutline))]
    [NotifyPropertyChangedFor(nameof(ShowNoticeBlink))]
    private string _noticeStyle = "Badge";

    public bool ShowNewNoticeBadge => HasNotice && Notice == ModNoticeKind.New && NoticeStyle != "Outline";
    public bool ShowUpdatedNoticeBadge => HasNotice && Notice == ModNoticeKind.Updated && NoticeStyle != "Outline";
    public bool ShowNoticeOutline => HasNotice && NoticeStyle == "Outline";
    public bool ShowNoticeBlink => HasNotice && NoticeStyle == "BadgeBlink";

    public void ApplyNoticeStyle(string? style)
        => NoticeStyle = style is "Outline" or "BadgeBlink" ? style : "Badge";

    // HellForge 模式标记：同步时算出、只在 HellForge 模式显示；切回官方模式由库页清空，不写库也不进 Tags。
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHellForgeMark))]
    private string? _hellForgeMarkText;

    [ObservableProperty]
    private string? _hellForgeMarkTip;

    public bool HasHellForgeMark => !string.IsNullOrEmpty(HellForgeMarkText);

    public void ApplyHellForgeMark(string text, string? tip)
    {
        HellForgeMarkText = text;
        HellForgeMarkTip = tip;
    }

    public void ClearHellForgeMark()
    {
        if (HellForgeMarkText == null && HellForgeMarkTip == null) return;
        HellForgeMarkText = null;
        HellForgeMarkTip = null;
    }

    public void DismissNotice()
    {
        if (!HasNotice) return;
        _mod.Notice = ModNoticeKind.None;
        OnPropertyChanged(string.Empty);
    }
    public List<string> Tags => _mod.Tags;
    public List<string> UserTags => _mod.UserTags;
    /// <summary>@ 搜索可命中的标签：来源/用户标签 + 全部系统虚拟标签。</summary>
    public IEnumerable<string> SearchableTags => HD2Mimnt.Application.Search.TagQuery.EnumerateModTags(_mod);
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasContentMatch))]
    private string _contentMatchSummary = string.Empty;
    [ObservableProperty]
    private string _contentMatchTip = string.Empty;
    /// <summary>内容搜索（# 语法）命中时在卡片上显示匹配摘要与生效状态。</summary>
    public bool HasContentMatch => !string.IsNullOrEmpty(ContentMatchSummary);

    public void ApplyContentMatch(ModContentSearchHit? hit)
    {
        if (hit == null)
        {
            if (ContentMatchSummary.Length == 0 && ContentMatchTip.Length == 0) return;
            ContentMatchSummary = string.Empty;
            ContentMatchTip = string.Empty;
            return;
        }
        var localization = UiLocalization.Current;
        var key = hit.State switch
        {
            ModContentMatchState.Effective => "Library.ContentMatch.Effective",
            ModContentMatchState.Overridden => "Library.ContentMatch.Overridden",
            ModContentMatchState.NotInProfile => "Library.ContentMatch.NotInProfile",
            ModContentMatchState.Disabled => "Library.ContentMatch.Disabled",
            _ => "Library.ContentMatch.Unknown"
        };
        ContentMatchSummary = string.Format(localization.Culture, localization[key], hit.MatchedCount);
        ContentMatchTip = hit.Sample;
    }
    public bool HasUserTags => UserTags.Count > 0;
    /// <summary>库卡片与配置文件行最多露 2 个标签，其余折叠为 +N。</summary>
    public IReadOnlyList<UserTagChipViewModel> UserTagPreviewChips => UserTags.Take(2)
        .Select(tag => new UserTagChipViewModel(tag, UserTagPalette.BrushFor(tag, _tagColors))).ToArray();
    public bool HasUserTagsOverflow => UserTags.Count > 2;
    public string UserTagsOverflowText => HasUserTagsOverflow ? $"+{UserTags.Count - 2}" : string.Empty;
    public string UserTagsTooltip => string.Join("、", UserTags);

    private IReadOnlyDictionary<string, string> _tagColors =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    [ObservableProperty]
    private IReadOnlyList<UserTagItemViewModel> _userTagItems = [];

    public void ApplyTagColors(IReadOnlyDictionary<string, string> colors)
    {
        _tagColors = new Dictionary<string, string>(colors, StringComparer.OrdinalIgnoreCase);
        // 标签集合没变时就地更新颜色，正在打开的取色面板不会被重建。
        if (UserTagItems.Select(item => item.Name).SequenceEqual(UserTags, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var item in UserTagItems)
                item.ApplyColorSilently(Avalonia.Media.Color.Parse(UserTagPalette.ColorFor(item.Name, _tagColors)));
        }
        else RefreshUserTagItems();
        OnPropertyChanged(nameof(UserTagPreviewChips));
    }

    private void RefreshUserTagItems()
    {
        UserTagItems = UserTags
            .Select(tag => new UserTagItemViewModel(tag, UserTagPalette.ColorFor(tag, _tagColors), SetTagColorAsync))
            .ToArray();
    }

    private async Task SetTagColorAsync(string tag, Avalonia.Media.Color color)
    {
        if (SetTagColorHandler == null) return;
        await SetTagColorHandler(tag, color);
    }

    // 详情面板内联编辑自定义标签
    [ObservableProperty]
    private string _newUserTag = string.Empty;

    [ObservableProperty]
    private bool _isSavingUserTag;

    public bool CanAddUserTag => !string.IsNullOrWhiteSpace(NewUserTag) && !IsSavingUserTag && AddUserTagHandler != null;

    // 添加前可选颜色：未选时用标签名的自动配色
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NewUserTagBrush))]
    private Avalonia.Media.Color _newUserTagColor = Avalonia.Media.Color.Parse("#4F8DFD");
    private bool _hasPendingTagColor;
    public Avalonia.Media.IBrush NewUserTagBrush => _hasPendingTagColor
        ? new Avalonia.Media.SolidColorBrush(NewUserTagColor)
        : UserTagPalette.BrushFor(NewUserTag.Trim(), _tagColors);

    [ObservableProperty]
    private IReadOnlyList<string> _userTagSuggestions = [];

    public Func<ModItemViewModel, string, Avalonia.Media.Color?, Task>? AddUserTagHandler { get; set; }
    public Func<ModItemViewModel, string, Task>? RemoveUserTagHandler { get; set; }
    public Func<string, Avalonia.Media.Color, Task>? SetTagColorHandler { get; set; }
    public IAsyncRelayCommand AddUserTagCommand { get; }
    public IRelayCommand<string> RemoveUserTagCommand { get; }

    public long Size => _mod.Size;
    public DateTime CreatedAt => _mod.CreatedAt;
    public DateTime ImportedAt => _mod.ImportedAt;
    public string ImportedAtDisplay => FormatLocalTime(ImportedAt, "未记录（旧记录缺失导入时间）");
    public string ModifiedAtDisplay => FormatLocalTime(ModifiedAt, "未记录");

    private static string FormatLocalTime(DateTime value, string missingText)
    {
        if (value == DateTime.MinValue) return missingText;
        var timestamp = value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value;
        return timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    }
    public string ThumbnailPath => _mod.ThumbnailPath;

    // 显示属性
    public IReadOnlyList<ulong> ResourceTypeIds => _mod.ResourceTypeIds ?? (IReadOnlyList<ulong>)Array.Empty<ulong>();
    public string CategoryDisplay => ResourceTypeIds.Count == 0 ? "未识别资源"
        : string.Join("、", ResourceTypeIds.Select(ResourceTypeCatalog.GetDisplayName));
    public string ResourceTypeDetails => ResourceTypeIds.Count == 0 ? "未识别出游戏资源 Type ID"
        : string.Join(Environment.NewLine, ResourceTypeIds.Select(id => $"{ResourceTypeCatalog.GetDisplayName(id)} · 0x{id:X16}"));
    public string SizeFormatted => FormatSize(Size);
    public string StatusDisplay => Status.ToString();
    public bool HasTags => Tags != null && Tags.Count > 0;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public string Hash => _mod.Hash;
    public string HashDisplay => !string.IsNullOrWhiteSpace(Hash) ? Hash
        : IsCalculatingHash ? "正在计算 SHA-256…" : HashError ?? "未计算";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HashDisplay))]
    private bool _isCalculatingHash;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HashDisplay))]
    private string? _hashError;

    public void SetHash(string hash)
    {
        _mod.Hash = hash;
        HashError = null;
        OnPropertyChanged(nameof(Hash));
        OnPropertyChanged(nameof(HashDisplay));
    }
    public DateTime ModifiedAt => _mod.ModifiedAt;
    public Bitmap? IconBitmap => Icon;
    public string EnableButtonText => !IsInCurrentProfile
        ? "加入并启用当前 Profile"
        : IsEnabled ? "禁用当前 Profile Mod" : "启用当前 Profile Mod";
    public bool IsProfileEnabled => IsInCurrentProfile && IsEnabled;
    public bool IsProfileMemberDisabled => IsInCurrentProfile && !IsEnabled;
    public bool IsNotInCurrentProfile => !IsInCurrentProfile;
    public string ProfileStateText => IsProfileEnabled
        ? "已启用"
        : IsProfileMemberDisabled ? "已加入" : "未加入当前 Profile";
    public string ProfileStateDetailText => IsProfileMemberDisabled ? "未启用" : string.Empty;
    public string MetadataLine => $"{Version} · {CategoryDisplay} · {Author}";

    // 状态属性（从外部设置）
    [ObservableProperty]
    private bool _isEnabled;

    [ObservableProperty]
    private bool _isInCurrentProfile;

    [ObservableProperty]
    private bool _isDeployed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHighlighted))]
    private bool _isSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHighlighted))]
    private bool _isFocused;

    public bool IsHighlighted => IsSelected || IsFocused;


    [ObservableProperty]
    private int _order;

    // 详情面板内联编辑名称/描述
    [ObservableProperty]
    private bool _isEditingMetadata;

    [ObservableProperty]
    private string _editName = string.Empty;

    [ObservableProperty]
    private string _editDescription = string.Empty;

    [ObservableProperty]
    private bool _isSavingMetadata;

    [ObservableProperty]
    private bool _isChangingImage;

    /// <summary>由详情面板宿主页面提供：保存名称与描述并返回是否成功。</summary>
    public Func<ModItemViewModel, string, string, Task<bool>>? SaveMetadataHandler { get; set; }

    // 图标
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IconBitmap))]
    private Bitmap? _icon;

    [ObservableProperty]
    private bool _isLoadingIcon;

    // Commands
    public IRelayCommand? ToggleEnabledCommand { get; set; }
    public IRelayCommand? RemoveFromProfileCommand { get; set; }
    public IRelayCommand? DeleteCommand { get; set; }
    public IRelayCommand? OpenFolderCommand { get; set; }
    public IRelayCommand? CloseDetailPanelCommand { get; set; }
    public IAsyncRelayCommand? CheckUpdatesCommand { get; set; }
    public IRelayCommand OpenSourcePageCommand { get; }
    public IRelayCommand OpenAuthorPageCommand { get; }

    public ModItemViewModel(Mod mod, IBrowserLauncher? browser = null)
    {
        _mod = mod;

        // Initialize commands
        OpenFolderCommand = new RelayCommand(OpenFolder);
        AddUserTagCommand = new AsyncRelayCommand(AddUserTagAsync, () => CanAddUserTag);
        RemoveUserTagCommand = new RelayCommand<string>(tag =>
        {
            if (!string.IsNullOrEmpty(tag)) _ = RemoveUserTagAsync(tag);
        });
        var launcher = browser ?? new SystemBrowserLauncher();
        OpenSourcePageCommand = new RelayCommand(() => OpenPage(PlatformLinkUrl, launcher), () => HasPlatformLink);
        OpenAuthorPageCommand = new RelayCommand(() => OpenPage(AuthorPageUrl, launcher), () => HasAuthorPage);
        RefreshUserTagItems();
    }

    private static void OpenPage(string url, IBrowserLauncher browser)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && string.IsNullOrEmpty(uri.UserInfo))
            browser.Open(uri.AbsoluteUri);
    }

    [RelayCommand]
    private void BeginEditMetadata()
    {
        if (IsSavingMetadata) return;
        EditName = Name;
        EditDescription = Description;
        IsEditingMetadata = true;
    }

    [RelayCommand]
    private void CancelEditMetadata() => IsEditingMetadata = false;

    [RelayCommand]
    private async Task SaveMetadataAsync()
    {
        if (IsSavingMetadata || SaveMetadataHandler == null) return;
        IsSavingMetadata = true;
        try
        {
            if (await SaveMetadataHandler(this, EditName.Trim(), EditDescription.Trim()))
                IsEditingMetadata = false;
        }
        finally { IsSavingMetadata = false; }
    }

    private async Task AddUserTagAsync()
    {
        if (IsSavingUserTag || AddUserTagHandler == null || string.IsNullOrWhiteSpace(NewUserTag)) return;
        IsSavingUserTag = true;
        try
        {
            await AddUserTagHandler(this, NewUserTag.Trim(), _hasPendingTagColor ? NewUserTagColor : null);
            _hasPendingTagColor = false;
            NewUserTag = string.Empty;
            OnPropertyChanged(nameof(NewUserTagBrush));
        }
        finally { IsSavingUserTag = false; }
    }

    private async Task RemoveUserTagAsync(string tag)
    {
        if (IsSavingUserTag || RemoveUserTagHandler == null) return;
        IsSavingUserTag = true;
        try { await RemoveUserTagHandler(this, tag); }
        finally { IsSavingUserTag = false; }
    }

    partial void OnNewUserTagChanged(string value)
    {
        OnPropertyChanged(nameof(CanAddUserTag));
        OnPropertyChanged(nameof(NewUserTagBrush));
        AddUserTagCommand.NotifyCanExecuteChanged();
    }

    partial void OnNewUserTagColorChanged(Avalonia.Media.Color value)
    {
        _hasPendingTagColor = true;
        OnPropertyChanged(nameof(NewUserTagBrush));
    }

    partial void OnIsSavingUserTagChanged(bool value) => OnPropertyChanged(nameof(CanAddUserTag));

    partial void OnIsEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(EnableButtonText));
        OnPropertyChanged(nameof(IsProfileEnabled));
        OnPropertyChanged(nameof(IsProfileMemberDisabled));
        OnPropertyChanged(nameof(ProfileStateText));
        OnPropertyChanged(nameof(ProfileStateDetailText));
    }

    partial void OnIsInCurrentProfileChanged(bool value)
    {
        OnPropertyChanged(nameof(EnableButtonText));
        OnPropertyChanged(nameof(IsProfileEnabled));
        OnPropertyChanged(nameof(IsProfileMemberDisabled));
        OnPropertyChanged(nameof(IsNotInCurrentProfile));
        OnPropertyChanged(nameof(ProfileStateText));
        OnPropertyChanged(nameof(ProfileStateDetailText));
    }


    /// <summary>
    /// 在文件管理器中打开模组文件夹
    /// </summary>
    private void OpenFolder()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = Path,
                    UseShellExecute = true
                });
            }
        }
        catch
        {
            // 打开失败，忽略
        }
    }

    /// <summary>
    /// 异步加载图标。缩略图同样由库页/配置页共享解码缓存（弱引用，不永久占内存），
    /// 避免页面刷新时重复解码同一张图。
    /// </summary>
    public async Task LoadIconAsync(CancellationToken cancellationToken = default)
    {
        if (Icon != null || IsLoadingIcon) return;
        if (string.IsNullOrEmpty(ThumbnailPath)) return;

        IsLoadingIcon = true;
        try
        {
            Icon = await ModImageCache.DecodeAsync(ThumbnailPath, 256, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // 图标加载失败，保持为 null
        }
        finally
        {
            IsLoadingIcon = false;
        }
    }

    /// <summary>
    /// 从实体更新
    /// </summary>
    public void UpdateFromEntity(Mod mod)
    {
        // 基础信息由实体直接提供，无需更新
        // 只更新可变状态
    }

    /// <summary>
    /// 获取底层实体
    /// </summary>
    public Mod GetEntity() => _mod;

    private static string FormatSize(long bytes)
    {
        string[] sizes = { "B", "KB", "MB", "GB", "TB" };
        double len = bytes;
        int order = 0;
        while (len >= 1024 && order < sizes.Length - 1)
        {
            order++;
            len = len / 1024;
        }
        return $"{len:0.##} {sizes[order]}";
    }
}
