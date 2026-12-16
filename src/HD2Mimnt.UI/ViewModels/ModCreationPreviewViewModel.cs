using System.Windows.Input;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.Input;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.UI.Services;

namespace HD2Mimnt.UI.ViewModels;

/// <summary>预览选择只保存在快照中，不修改创建草稿或配置文件。</summary>
public sealed class ModCreationPreviewViewModel : IModOptionsSelection, IDisposable
{
    private readonly ImagePreviewService? _imagePreview;
    private readonly List<(string? Path, Action<Bitmap> Set)> _images = [];
    private readonly List<Bitmap> _owned = [];
    public string Name { get; }
    public string Author { get; }
    public string Description { get; }
    public Bitmap? Cover { get; private set; }
    public bool IsLegacyMode { get; }
    /// <summary>与模组选项弹窗共用“卡片网格”设置，预览和导出截图都会跟随；设置变化时由创建页重建实例。</summary>
    public bool UseCardLayout { get; set; }
    public bool UseListLayout => !UseCardLayout;
    public IReadOnlyList<ProfileModOptionCardViewModel> OptionCards { get; }
    public IReadOnlyList<ProfileModLegacyChoiceViewModel> LegacyChoices { get; }
    public ICommand ToggleOptionCommand { get; }
    public ICommand ToggleSubOptionCommand { get; }

    // 创建预览只展示本次草稿的清单，不生成组件分组，也不保存到任何配置。
    public bool HasGroups => false;
    public bool ShowGroupList => false;
    public bool ShowOptionList => !IsLegacyMode;
    public bool IsGroupPage => false;
    public IReadOnlyList<ProfileModOptionGroupViewModel> GroupCards => Array.Empty<ProfileModOptionGroupViewModel>();
    public IReadOnlyList<ProfileModOptionCardViewModel> VisibleOptionCards => OptionCards;
    public ICommand OpenGroupCommand { get; }
    public ICommand ToggleGroupCommand { get; }
    public ICommand ReturnCommand { get; }

    public ModCreationPreviewViewModel(ModManifest manifest, ImagePreviewService? imagePreview, bool useCardLayout = false)
    {
        _imagePreview = imagePreview;
        UseCardLayout = useCardLayout;
        Name = manifest.Name; Author = manifest.Author; Description = manifest.Description;
        IsLegacyMode = manifest.ManifestVersion == ManifestVersion.Legacy;
        ToggleOptionCommand = new RelayCommand<ProfileModOptionCardViewModel>(card => { if (card != null) card.IsEnabled = !card.IsEnabled; });
        ToggleSubOptionCommand = new RelayCommand<ProfileModSubOptionChoiceViewModel>(choice =>
        { if (choice is { HasSubOptions: true }) choice.IsEnabled = !choice.IsEnabled; });
        OpenGroupCommand = new RelayCommand<ProfileModOptionGroupViewModel>(_ => { });
        ToggleGroupCommand = new RelayCommand<ProfileModOptionGroupViewModel>(_ => { });
        ReturnCommand = new RelayCommand(() => { });
        LegacyChoices = IsLegacyMode ? (manifest.LegacyOptions ?? []).Select((name, index) =>
            new ProfileModLegacyChoiceViewModel { Name = name, IsSelected = index == 0 }).ToList() : [];
        OptionCards = IsLegacyMode ? [] : (manifest.Options ?? []).Select(option =>
        {
            var multiSelect = ProfileModOptionResolver.SupportsSubOptionMultiSelect(option);
            var children = (option.SubOptions ?? []).Select((sub, index) =>
            {
                // 嵌套（第三层）：快照展示同样支持，选中态不进草稿
                var grandchildren = (sub.SubOptions ?? []).Select((nested, nestedIndex) =>
                {
                    var grandchild = new ProfileModSubOptionChoiceViewModel
                    { Name = nested.Name, Description = nested.Description, IsSelected = nestedIndex == 0 };
                    _images.Add((nested.Image, image => grandchild.Image = image)); return grandchild;
                }).ToList();
                var child = new ProfileModSubOptionChoiceViewModel
                {
                    Name = sub.Name, Description = sub.Description,
                    IsSelected = !multiSelect && index == 0, IsEnabled = multiSelect || index == 0,
                    SubOptions = grandchildren
                };
                foreach (var grandchild in grandchildren) grandchild.Parent = child;
                _images.Add((sub.Image, image => child.Image = image)); return child;
            }).ToList();
            var card = new ProfileModOptionCardViewModel { Name = option.Name, Description = option.Description,
                IsEnabled = option.DefaultEnabled ?? true, SubOptions = children };
            _images.Add((option.Image, image => card.Image = image)); return card;
        }).ToList();
        _images.Add((manifest.IconPath, image => Cover = image));
    }

    public async Task LoadImagesAsync(ModCreationService service, string root, CancellationToken token)
    {
        // 同一路径或内容完全相同的预览图只解码一次并共享同一张位图，不反复加载同一张图。
        var byPath = new Dictionary<string, Bitmap?>(StringComparer.OrdinalIgnoreCase);
        var byHash = new Dictionary<string, Bitmap>(StringComparer.Ordinal);
        foreach (var (path, set) in _images)
        {
            if (string.IsNullOrEmpty(path)) continue;
            if (byPath.TryGetValue(path, out var known))
            {
                if (known != null) set(known);
                continue;
            }

            var bytes = await service.ReadPreviewImageAsync(root, path, token);
            if (bytes == null)
            {
                byPath[path] = null;
                continue;
            }

            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            if (byHash.TryGetValue(hash, out var shared))
            {
                byPath[path] = shared;
                set(shared);
                continue;
            }

            Bitmap bitmap;
            // 创建预览卡片默认按 128 像素宽解码；卡片网格封面更大时与选项弹窗一致按 256 解码。
            var decodeWidth = UseCardLayout
                ? ProfileModImageHolderViewModel.CardGridImageDecodeWidth
                : ProfileModImageHolderViewModel.CardImageDecodeWidth;
            try { bitmap = await Task.Run(() => { using var stream = new MemoryStream(bytes); return Bitmap.DecodeToWidth(stream, decodeWidth); }, token); }
            catch (Exception error) when (error is not OperationCanceledException) { byPath[path] = null; continue; }
            byPath[path] = bitmap;
            byHash[hash] = bitmap;
            _owned.Add(bitmap); token.ThrowIfCancellationRequested(); set(bitmap);
        }
    }

    public void SelectSubOption(ProfileModSubOptionChoiceViewModel? choice)
    {
        if (choice == null) return;
        if (choice.HasSubOptions)
        {
            choice.IsEnabled = !choice.IsEnabled;
            return;
        }
        if (choice.Parent is { } parent)
        {
            foreach (var nested in parent.SubOptions) nested.IsSelected = ReferenceEquals(nested, choice);
            return;
        }
        var card = OptionCards.FirstOrDefault(card => card.SubOptions.Contains(choice));
        if (card != null) foreach (var sub in card.SubOptions)
        {
            sub.IsSelected = ReferenceEquals(sub, choice);
            sub.IsEnabled = sub.IsSelected;
        }
    }
    public void SelectLegacyChoice(ProfileModLegacyChoiceViewModel? choice)
    { foreach (var item in LegacyChoices) item.IsSelected = ReferenceEquals(item, choice); }
    public void ShowImagePreview(Bitmap? image, string? title) => _imagePreview?.Show(image, title);
    public void Dispose()
    {
        if (_imagePreview?.Image is { } showing && _owned.Contains(showing)) _imagePreview.Close();
        foreach (var image in _owned) image.Dispose(); _owned.Clear();
    }
}
