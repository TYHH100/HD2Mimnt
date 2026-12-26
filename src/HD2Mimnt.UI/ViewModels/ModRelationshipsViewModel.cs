using CommunityToolkit.Mvvm.ComponentModel;
using HD2Mimnt.Application.Services;
using HD2Mimnt.UI.Localization;

namespace HD2Mimnt.UI.ViewModels;

/// <summary>模组详情里一条跨模组资源引用关系的展示项。</summary>
public sealed class ModRelationshipItemViewModel
{
    public Guid TargetModId { get; }
    public string TargetModName { get; }
    public int ResourceCount { get; }
    public ModRelationshipKind Kind { get; }
    public bool IsTagged => Kind != ModRelationshipKind.ResourceReference;
    public string KindText => Kind switch
    {
        ModRelationshipKind.SharedRenderConfig => UiLocalization.Current["UI.RelationshipsSharedPrerequisite"],
        ModRelationshipKind.Loader => UiLocalization.Current["UI.RelationshipsLoader"],
        ModRelationshipKind.LoaderChoice => UiLocalization.Current["UI.RelationshipsLoaderChoice"],
        _ => string.Empty
    };
    public string CountText { get; }
    public IReadOnlyList<string> Samples { get; }

    public ModRelationshipItemViewModel(ModRelationship relationship)
    {
        TargetModId = relationship.TargetModId;
        TargetModName = relationship.TargetModName;
        ResourceCount = relationship.ResourceCount;
        Kind = relationship.Kind;
        CountText = UiLocalization.Current.Format("UI.RelationshipResourceCount", relationship.ResourceCount);
        Samples = relationship.Samples.Select(sample => sample.Description).ToArray();
    }
}

/// <summary>二选一加载器展示项：同时支持 IAS 2.0 与 HD2CL 的模型任选一个加载器。</summary>
public sealed class ModLoaderChoiceViewModel
{
    public string OptionsText { get; }
    public string Hint { get; }

    public ModLoaderChoiceViewModel(ModLoaderChoice choice)
    {
        OptionsText = string.Join(" / ", choice.Options.Select(option =>
            $"{option.ModName}（{RoleText(option.Role)}）"));
        Hint = UiLocalization.Current["UI.RelationshipsLoaderEither"];
    }

    private static string RoleText(string role) => role == "HD2CL"
        ? UiLocalization.Current["UI.RelationshipsLoaderRoleHd2Cl"]
        : UiLocalization.Current["UI.RelationshipsLoaderRoleIas"];
}

/// <summary>
/// 模组详情面板的资源引用关系区块状态：空闲、加载中、结果或错误。
/// 默认处于空闲状态（区块隐藏），打开详情时由宿主 ViewModel 启动分析。
/// </summary>
public sealed partial class ModRelationshipsViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLoaderChoices))]
    [NotifyPropertyChangedFor(nameof(HasAny))]
    [NotifyPropertyChangedFor(nameof(IsEmptyStateVisible))]
    private IReadOnlyList<ModLoaderChoiceViewModel> _loaderChoices = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDependsOn))]
    [NotifyPropertyChangedFor(nameof(HasAny))]
    [NotifyPropertyChangedFor(nameof(IsEmptyStateVisible))]
    private IReadOnlyList<ModRelationshipItemViewModel> _dependsOn = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDependedBy))]
    [NotifyPropertyChangedFor(nameof(HasAny))]
    [NotifyPropertyChangedFor(nameof(IsEmptyStateVisible))]
    private IReadOnlyList<ModRelationshipItemViewModel> _dependedBy = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyStateVisible))]
    private bool _isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyStateVisible))]
    private bool _hasResult;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyStateVisible))]
    [NotifyPropertyChangedFor(nameof(IsErrorVisible))]
    private bool _isActive;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsErrorVisible))]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private int _scannedModCount;

    public bool HasLoaderChoices => LoaderChoices.Count > 0;
    public bool HasDependsOn => DependsOn.Count > 0;
    public bool HasDependedBy => DependedBy.Count > 0;
    public bool HasAny => HasLoaderChoices || HasDependsOn || HasDependedBy;
    public bool IsEmptyStateVisible => IsActive && HasResult && !HasAny;
    public bool IsErrorVisible => IsActive && !string.IsNullOrEmpty(ErrorMessage);

    public void BeginLoad()
    {
        IsActive = true;
        IsLoading = true;
        HasResult = false;
        ErrorMessage = string.Empty;
        DependsOn = [];
        DependedBy = [];
        LoaderChoices = [];
        ScannedModCount = 0;
        StatusText = UiLocalization.Current["UI.RelationshipsLoading"];
    }

    public void Apply(ModRelationshipReport report)
    {
        IsActive = true;
        IsLoading = false;
        HasResult = true;
        ErrorMessage = string.Empty;
        LoaderChoices = report.LoaderChoices.Select(choice => new ModLoaderChoiceViewModel(choice)).ToArray();
        DependsOn = report.DependsOn.Select(link => new ModRelationshipItemViewModel(link)).ToArray();
        DependedBy = report.DependedBy.Select(link => new ModRelationshipItemViewModel(link)).ToArray();
        ScannedModCount = report.ScannedModCount;
        StatusText = report.IsEmpty ? UiLocalization.Current["UI.RelationshipsEmpty"] : string.Empty;
    }

    public void Fail(string message)
    {
        IsActive = true;
        IsLoading = false;
        HasResult = false;
        DependsOn = [];
        DependedBy = [];
        LoaderChoices = [];
        StatusText = string.Empty;
        ErrorMessage = UiLocalization.Current.Format("UI.RelationshipsError", message);
    }

    public void Reset()
    {
        IsActive = false;
        IsLoading = false;
        HasResult = false;
        ErrorMessage = string.Empty;
        DependsOn = [];
        DependedBy = [];
        LoaderChoices = [];
        ScannedModCount = 0;
        StatusText = string.Empty;
    }
}
