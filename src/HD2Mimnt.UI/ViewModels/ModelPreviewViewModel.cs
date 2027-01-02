using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.ModelPreview;
using HD2Mimnt.UI.Localization;
using HD2Mimnt.UI.Services;

namespace HD2Mimnt.UI.ViewModels;

public sealed record ModelPreviewScene(IReadOnlyList<ModelPreviewMesh> Meshes,
    IReadOnlyDictionary<ulong, TexturePreviewData> Textures, Matrix4x4 PresentationTransform,
    ModelPreviewMaterialShaderExtension? MaterialShader = null);

public sealed record ModelPreviewResolutionOption(string Display, int Value);

public partial class ModelPreviewViewModel : ObservableObject, IAsyncDisposable
{
    private readonly ModelPreviewService _service;
    private CancellationTokenSource? _cancellation;
    private Task _operation = Task.CompletedTask;
    private int _generation;
    private ModelPreviewSource? _source;
    private ModelPreviewResult? _result;
    /// <summary>演示数据的模型根目录与模型文件；非空时预览走目录读取，不查模组库。</summary>
    private string? _demoRootPath;
    private string? _demoModelPath;
    private Dictionary<ulong, TexturePreviewData> _textures = new();
    private ModelPreviewMaterialShaderExtension _materialShader = ModelPreviewMaterialShaderExtension.Empty;
    private bool _updatingRows;
    private Matrix4x4 _presentationTransform = Matrix4x4.Identity;
    private int _missingTextureCount;
    private bool _sessionEntered;

    public ModelPreviewViewModel(ModelPreviewService service)
    {
        _service = service;
        UiLocalization.Current.PropertyChanged += OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs args)
    {
        var allName = UiLocalization.Current["ModelPreview.AllArmors"];
        foreach (var armor in Armors.Where(static armor => armor.IsAll)) armor.Name = allName;
        OnPropertyChanged(nameof(Summary));
    }

    public async ValueTask DisposeAsync()
    {
        UiLocalization.Current.PropertyChanged -= OnLanguageChanged;
        await StopAsync();
    }

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private string _error = string.Empty;
    [ObservableProperty] private ModelPreviewScene? _scene;
    [ObservableProperty] private bool _wireframe;
    [ObservableProperty] private bool _useTextures = true;
    [ObservableProperty] private bool _useAlpha;
    [ObservableProperty] private bool _showGrid = true;
    [ObservableProperty] private bool _showBones;
    [ObservableProperty] private bool _showStockyBody;
    [ObservableProperty] private bool _showFilteredMeshes;
    [ObservableProperty] private bool _isolateSelectedMesh;
    [ObservableProperty] private ModelPreviewMeshRow? _selectedMesh;
    [ObservableProperty] private ModelPreviewBoneRow? _selectedBone;
    [ObservableProperty] private ModelPreviewArmorOption? _selectedArmor;
    [ObservableProperty] private int _textureResolution = 1024;
    [ObservableProperty] private int _legacySelectedIndex;
    [ObservableProperty] private bool _forceDecodeOversizedStreams;
    public IReadOnlyList<ModelPreviewResolutionOption> TextureResolutions { get; } =
    [
        new("512", 512), new("1024", 1024), new("2048", 2048),
        new("Original", ModelPreviewService.OriginalTextureResolution)
    ];
    public ObservableCollection<ModelPreviewOptionRow> Options { get; } = [];
    public ObservableCollection<ModelPreviewPartRow> Parts { get; } = [];
    public ObservableCollection<ModelPreviewArmorOption> Armors { get; } = [];
    public ObservableCollection<ModelPreviewMeshRow> Meshes { get; } = [];
    public ObservableCollection<ModelPreviewBoneRow> Bones { get; } = [];
    public ObservableCollection<string> LegacyOptions { get; } = [];
    public bool HasLegacyOptions => LegacyOptions.Count > 0;
    public bool HasBones => Bones.Count > 0;
    public bool HasOptions => HasLegacyOptions || Options.Count > 0;
    public bool HasParts => Parts.Count > 0;
    public bool HasArmorSwitch => Armors.Count > 2;
    public bool HasError => Error.Length > 0;
    public bool HasBodyShapes => _result is not null && ModelPreviewBodyShapeSelection.GetSwitchableSlots(_result.Meshes).Count > 0;
    public Task Completion => _operation;
    public string Summary
    {
        get
        {
            if (_result is null)
                return UiLocalization.Current[IsBusy ? "ModelPreview.Loading" : "ModelPreview.Empty"];
            var meshes = Scene?.Meshes;
            var summary = UiLocalization.Current.Format("ModelPreview.Summary",
                meshes?.Count ?? 0, meshes?.Sum(mesh => mesh.TriangleCount) ?? 0,
                _textures.Count, _result.SkippedStreams);
            if (_missingTextureCount > 0)
                summary += " · " + UiLocalization.Current.Format("ModelPreview.MissingTextures", _missingTextureCount);
            // 带独立球面 MatCap 的材质走平涂明暗 + 球面高光近似，在摘要中说明，
            // 避免用户把它当成执行了游戏着色器的精确结果。
            var matcapCount = meshes?.Count(static mesh =>
                mesh.MaterialTextures.Get(ModelPreviewTextureRole.MatCap).Count > 0) ?? 0;
            if (matcapCount > 0)
                summary += " · " + UiLocalization.Current.Format("ModelPreview.MatCapApproximation", matcapCount);
            // 插件材质着色器（插件自行分发渲染逻辑）：只提示数量，具体来源由插件决定。
            var pluginShaderCount = meshes is null || _materialShader.IsEmpty ? 0 : meshes.Count(mesh =>
                mesh.MaterialId is { } materialId && _materialShader.MaterialTextures.ContainsKey(materialId));
            if (pluginShaderCount > 0)
                summary += " · " + UiLocalization.Current.Format("ModelPreview.PluginShaderApproximation", pluginShaderCount);
            return summary;
        }
    }

    partial void OnErrorChanged(string value) => OnPropertyChanged(nameof(HasError));
    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(Summary));
    partial void OnShowStockyBodyChanged(bool value) => RebuildScene();
    partial void OnShowFilteredMeshesChanged(bool value) => RebuildScene();
    partial void OnIsolateSelectedMeshChanged(bool value) => RebuildScene();
    partial void OnSelectedMeshChanged(ModelPreviewMeshRow? value) => RebuildScene();

    partial void OnSelectedArmorChanged(ModelPreviewArmorOption? value)
    {
        if (_result is null) return;
        if (SelectedMesh is not null && !GetArmorFilteredMeshes().Contains(SelectedMesh.Mesh))
            SelectedMesh = null;
        if (_updatingRows) return;
        // 切换护甲可能显示此前未参与渲染的网格，补加载缺失贴图后再重建场景。
        _ = RunAsync(LoadPartTexturesAsync);
    }

    public Task OpenAsync(Guid modId, Guid? profileId = null)
    {
        IsOpen = true;
        EnterPreviewSession();
        ClearContent();
        return RunAsync(async token =>
        {
            var source = await _service.GetSourceAsync(modId, profileId, token);
            token.ThrowIfCancellationRequested();
            _source = source;
            Title = source.Name;
            SetOptions(source);
            await LoadAsync(token);
        });
    }

    /// <summary>
    /// 按磁盘目录直接预览模型：供教程演示数据使用，不查模组库、不写库。
    /// </summary>
    public Task OpenFromFolderAsync(string name, string rootPath, string modelFilePath)
    {
        IsOpen = true;
        EnterPreviewSession();
        ClearContent();
        _demoRootPath = rootPath;
        _demoModelPath = modelFilePath;
        return RunAsync(async token =>
        {
            _source = new ModelPreviewSource(Guid.Empty, name, null, new ProfileModOptionsState());
            Title = name;
            await LoadAsync(token);
        });
    }

    private void SetOptions(ModelPreviewSource source)
    {
        Options.Clear(); LegacyOptions.Clear();
        if (source.Manifest?.ManifestVersion == ManifestVersion.V1 && source.Manifest.Options is { } options)
        {
            for (var i = 0; i < options.Count; i++)
            {
                var option = options[i];
                var group = source.Manifest.OptionGroups?.FirstOrDefault(group => group.Id == option.GroupId)?.Name;
                var optionState = source.Options;
                var multiSelect = ProfileModOptionResolver.SupportsSubOptionMultiSelect(option);
                var selectedIndex = optionState.OptionSelections![i];
                var subOptionSelections = i < optionState.SubOptionSelections?.Count
                    ? optionState.SubOptionSelections[i] : null;
                var subOptionToggles = i < optionState.SubOptionToggles?.Count
                    ? optionState.SubOptionToggles[i] : null;
                var subOptions = new List<ModelPreviewSubOptionRow>();
                var optionSubOptions = option.SubOptions ?? [];
                for (var subIndex = 0; subIndex < optionSubOptions.Count; subIndex++)
                {
                    var subOption = optionSubOptions[subIndex];
                    subOptions.Add(new ModelPreviewSubOptionRow
                    {
                        Name = subOption.Name,
                        NestedSubOptions = subOption.SubOptions?.Select(item => item.Name).ToArray() ?? [],
                        IsEnabled = multiSelect
                            ? subOptionToggles is null || subIndex >= subOptionToggles.Count || subOptionToggles[subIndex]
                            : subIndex == selectedIndex,
                        SelectedNestedIndex = subIndex < subOptionSelections?.Count
                            ? subOptionSelections[subIndex] : 0
                    });
                }
                var row = new ModelPreviewOptionRow
                {
                    Name = string.IsNullOrEmpty(group) ? option.Name : $"{group} / {option.Name}",
                    IsEnabled = optionState.OptionToggles![i],
                    SupportsSubOptionMultiSelect = multiSelect,
                    SubOptions = subOptions,
                    SelectedIndex = selectedIndex
                };
                foreach (var subOption in row.SubOptions) subOption.ParentEnabled = row.IsEnabled;
                Options.Add(row);
            }
        }
        else if (source.Manifest?.LegacyOptions is { } legacy)
        {
            foreach (var name in legacy) LegacyOptions.Add(name);
            LegacySelectedIndex = source.Options.LegacySelectedIndex ?? 0;
        }
        OnPropertyChanged(nameof(HasOptions)); OnPropertyChanged(nameof(HasLegacyOptions));
    }

    [RelayCommand]
    private Task ReloadAsync() => _source is null || !IsOpen ? Task.CompletedTask : RunAsync(LoadAsync);

    private async Task LoadAsync(CancellationToken token)
    {
        var source = _source!;
        var state = HasLegacyOptions ? new ProfileModOptionsState { LegacySelectedIndex = LegacySelectedIndex }
            : new ProfileModOptionsState { OptionToggles = Options.Select(option => option.IsEnabled).ToList(),
                OptionSelections = Options.Select(option => option.SelectedIndex).ToList() };
        if (!HasLegacyOptions)
        {
            var subOptionSelections = Options.Select(option =>
                option.SubOptions.Select(subOption => subOption.SelectedNestedIndex).ToList()).ToList();
            state.SubOptionSelections = subOptionSelections.Any(row => row.Count > 0) ? subOptionSelections : null;
            var subOptionToggles = Options.Select(option => option.SubOptions
                .Select((subOption, index) => option.SupportsSubOptionMultiSelect
                    ? subOption.IsEnabled : index == option.SelectedIndex).ToList()).ToList();
            state.SubOptionToggles = subOptionToggles.Any(row => row.Count > 0) ? subOptionToggles : null;
        }
        var resolution = TextureResolution;
        // 重新预览会同时持有上一代和新一代贴图；旧场景断开引用后先压实大对象堆，
        // 避免 1024 → 原版这类切换在 UI 进程里叠加两份大缓冲区。
        var replacingContent = _result is not null;
        ClearResult();
        if (replacingContent)
        {
            token.ThrowIfCancellationRequested();
            await PreviewMemoryReclaimer.CompactLargeObjectHeapAsync();
            token.ThrowIfCancellationRequested();
        }
        var result = _demoRootPath is { } demoRoot && _demoModelPath is { } demoModel
            ? await _service.LoadFromFolderAsync(demoRoot, demoModel, ForceDecodeOversizedStreams, token)
            : await _service.LoadAsync(source.ModId, state.ToJson(), ForceDecodeOversizedStreams, token);
        token.ThrowIfCancellationRequested();
        var partUnitIds = result.Parts.SelectMany(part => part.Options).SelectMany(option => option.UnitIds).ToHashSet();
        IReadOnlyList<ModelPreviewMesh> orientationMeshes = result.CatalogUnitIds.Count == 0
            ? result.Meshes
            : result.Meshes.Where(mesh => result.CatalogUnitIds.Contains(mesh.UnitId)).ToArray();
        var (selection, rotation) = await Task.Run(() => (ModelPreviewMeshSelector.Select(result.Meshes, partUnitIds),
            ModelPreviewCharacterOrientation.GetRequiredRotation(orientationMeshes)), token);
        SetParts(result);
        SetArmors(result);
        var partVisible = FilterParts(result, selection.VisibleMeshes);
        var visibleMeshes = ModelPreviewArmorSelection.Filter(partVisible.ToArray(), SelectedArmor?.Ids);
        _materialShader = result.MaterialShader ?? ModelPreviewMaterialShaderExtension.Empty;
        var (colorAndEmissiveIds, textureIds) = GetTextureIds(visibleMeshes);
        var textures = await LoadTexturesForSourceAsync(result.Textures, textureIds, token);
        var normalized = await Task.Run(() => NormalizeTextures(textures, resolution, token), token);
        token.ThrowIfCancellationRequested();
        _result = result; _textures = normalized;
        _missingTextureCount = colorAndEmissiveIds.Count(id => !normalized.ContainsKey(id));
        _presentationTransform = GetPresentationTransform(rotation);
        Error = result.Error ?? string.Empty;
        _updatingRows = true;
        try
        {
            foreach (var mesh in result.Meshes)
            {
                var row = new ModelPreviewMeshRow(mesh);
                row.PropertyChanged += OnMeshChanged;
                Meshes.Add(row);
            }
        }
        finally { _updatingRows = false; }
        OnPropertyChanged(nameof(HasBodyShapes));
        RebuildScene();
    }

    private void SetParts(ModelPreviewResult result)
    {
        foreach (var row in Parts) row.PropertyChanged -= OnPartChanged;
        Parts.Clear();
        foreach (var group in result.Parts)
        {
            var row = new ModelPreviewPartRow
            {
                Name = group.Name,
                OptionNames = group.Options.Select(option => option.Name).ToArray(),
                SelectedIndex = group.SelectedIndex
            };
            row.PropertyChanged += OnPartChanged;
            Parts.Add(row);
        }
        OnPropertyChanged(nameof(HasParts));
    }

    private void SetArmors(ModelPreviewResult result)
    {
        var previousUpdating = _updatingRows;
        _updatingRows = true;
        try
        {
            Armors.Clear();
            foreach (var armor in result.Armors)
            {
                if (armor.IsAll) armor.Name = UiLocalization.Current["ModelPreview.AllArmors"];
                Armors.Add(armor);
            }
            // 默认选中第一个具体护甲套装而非“全部模型部件”：多套装替换模组若默认全显，
            // 不同套装的网格会叠加在一起；没有套装元数据时回落“全部”。
            SelectedArmor = Armors.FirstOrDefault(static armor => !armor.IsAll) ?? Armors.FirstOrDefault();
            OnPropertyChanged(nameof(HasArmorSwitch));
        }
        finally { _updatingRows = previousUpdating; }
    }

    private IReadOnlyList<ModelPreviewMesh> GetArmorFilteredMeshes() =>
        ModelPreviewArmorSelection.Filter(Meshes.Select(static row => row.Mesh).ToArray(), SelectedArmor?.Ids);

    private IReadOnlyList<ModelPreviewMesh> FilterParts(ModelPreviewResult result, IEnumerable<ModelPreviewMesh> meshes)
    {
        var scoped = result.CatalogUnitIds.Count == 0
            ? meshes
            : meshes.Where(mesh => result.CatalogUnitIds.Contains(mesh.UnitId));
        return ModelPreviewPartSelection.Filter(scoped.ToArray(), result.Parts, Parts.Select(row => row.SelectedIndex).ToArray());
    }

    private (ulong[] ColorAndEmissiveIds, ulong[] TextureIds) GetTextureIds(IEnumerable<ModelPreviewMesh> meshes)
    {
        var visibleMeshes = meshes.ToArray();
        var colorAndEmissiveIds = visibleMeshes
            .SelectMany(static mesh =>
            {
                IEnumerable<ulong> ids = mesh.MaterialTextures.Get(ModelPreviewTextureRole.Emissive);
                if (mesh.ColorTextureId is { } colorId)
                    ids = ids.Prepend(colorId);
                return ids;
            })
            .Distinct()
            .ToArray();
        IEnumerable<ulong> pluginTextureIds = _materialShader.IsEmpty
            ? Enumerable.Empty<ulong>()
            : visibleMeshes
                .Where(static mesh => mesh.MaterialId is not null)
                .SelectMany(mesh => _materialShader.GetTextures(mesh.MaterialId!.Value));
        var dataTextureIds = visibleMeshes
            .SelectMany(static mesh => mesh.MaterialTextures.Get(ModelPreviewTextureRole.NormalOcclusionRoughness)
                .Concat(mesh.MaterialTextures.Get(ModelPreviewTextureRole.NormalRoughnessOpacity))
                .Concat(mesh.MaterialTextures.Get(ModelPreviewTextureRole.MetallicRoughnessOcclusion))
                .Concat(mesh.MaterialTextures.Get(ModelPreviewTextureRole.MatCap)))
            .Concat(pluginTextureIds)
            .Distinct()
            .ToArray();
        return (colorAndEmissiveIds, colorAndEmissiveIds.Concat(dataTextureIds).Distinct().ToArray());
    }

    private void OnPartChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!_updatingRows && args.PropertyName == nameof(ModelPreviewPartRow.SelectedIndex) && _result is not null)
            _ = RunAsync(LoadPartTexturesAsync);
    }

    private async Task LoadPartTexturesAsync(CancellationToken token)
    {
        if (_source is null || _result is null) return;
        var (colorAndEmissiveIds, textureIds) = GetTextureIds(GetRenderableMeshes());
        var missingIds = textureIds.Except(_textures.Keys).ToArray();
        if (missingIds.Length > 0)
        {
            var loaded = await LoadTexturesForSourceAsync(_result.Textures, missingIds, token);
            var normalized = await Task.Run(() => NormalizeTextures(loaded, TextureResolution, token), token);
            token.ThrowIfCancellationRequested();
            foreach (var (id, texture) in normalized)
                _textures.TryAdd(id, texture);
        }
        _missingTextureCount = colorAndEmissiveIds.Count(id => !_textures.ContainsKey(id));
        RebuildScene();
    }

    /// <summary>
    /// 贴图解码按来源分流：演示数据从指定目录读，常规预览按模组标识读。
    /// </summary>
    private Task<IReadOnlyDictionary<ulong, TexturePreviewData>> LoadTexturesForSourceAsync(
        IReadOnlyList<TextureInspectionItem> textures, IReadOnlyCollection<ulong> ids, CancellationToken token)
        => _demoRootPath is { } demoRoot
            ? _service.LoadTexturesFromFolderAsync(demoRoot, textures, ids, TextureResolution, token)
            : _service.LoadTexturesAsync(_source!.ModId, textures, ids, TextureResolution, token);

    private static Dictionary<ulong, TexturePreviewData> NormalizeTextures(        IReadOnlyDictionary<ulong, TexturePreviewData> source, int resolution, CancellationToken token)
    {
        var result = new Dictionary<ulong, TexturePreviewData>();
        foreach (var (id, texture) in source)
        {
            token.ThrowIfCancellationRequested();
            if (texture.BgraPixels is not null) { result.Add(id, texture); continue; }
            if (texture.EncodedImageBytes is not { } bytes) continue;
            try
            {
                using var stream = new MemoryStream(bytes);
                var targetWidth = resolution == ModelPreviewService.OriginalTextureResolution
                    ? texture.Width
                    : Math.Min(resolution, texture.Width);
                using var bitmap = Bitmap.DecodeToWidth(stream, targetWidth);
                using var converted = new WriteableBitmap(bitmap.PixelSize, bitmap.Dpi,
                    Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Unpremul);
                using var buffer = converted.Lock();
                bitmap.CopyPixels(buffer);
                var stride = checked(bitmap.PixelSize.Width * 4);
                var pixels = new byte[checked(stride * bitmap.PixelSize.Height)];
                for (var row = 0; row < bitmap.PixelSize.Height; row++)
                    Marshal.Copy(buffer.Address + row * buffer.RowBytes, pixels, row * stride, stride);
                result.Add(id, new TexturePreviewData { Width = bitmap.PixelSize.Width, Height = bitmap.PixelSize.Height,
                    BgraPixels = pixels, Description = texture.Description });
            }
            catch (Exception error) when (error is ArgumentException or InvalidDataException or NotSupportedException)
            {
                System.Diagnostics.Trace.TraceWarning("Texture {0:x16}: {1}", id, error.Message);
            }
        }
        return result;
    }

    private void OnMeshChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!_updatingRows && args.PropertyName == nameof(ModelPreviewMeshRow.IsVisible)) RebuildScene();
    }

    private ModelPreviewMesh[] GetRenderableMeshes()
    {
        if (_result is null) return [];
        var partVisible = FilterParts(_result, Meshes.Select(row => row.Mesh)).ToHashSet();
        var armorVisible = ModelPreviewArmorSelection.Filter(partVisible.ToArray(), SelectedArmor?.Ids).ToHashSet();
        var meshes = Meshes.Where(row => armorVisible.Contains(row.Mesh) && row.IsVisible &&
            (ShowFilteredMeshes || row.Mesh.RenderStatus == ModelPreviewMeshRenderStatus.Visible)).Select(row => row.Mesh).ToArray();
        return ModelPreviewBodyShapeSelection.Filter(meshes, meshes, ShowStockyBody).ToArray();
    }

    private void RebuildScene()
    {
        if (_result is null || !IsOpen) { Scene = null; ClearBones(); return; }
        var filtered = GetRenderableMeshes();
        if (IsolateSelectedMesh && SelectedMesh is { } selected)
            filtered = filtered.Where(mesh => ReferenceEquals(mesh, selected.Mesh)).ToArray();
        Scene = new(filtered, _textures, _presentationTransform, _materialShader);
        RebuildBones(filtered);
        OnPropertyChanged(nameof(Summary));
    }

    /// <summary>
    /// 骨骼列表跟随当前实际参与渲染的网格：按骨架去重（同一 Unit 的多个网格共享一份骨架），
    /// 保留原选中骨骼（按骨架身份 + 序号重新定位），避免切换网格可见性时选中丢失。
    /// </summary>
    private void RebuildBones(IReadOnlyList<ModelPreviewMesh> meshes)
    {
        var selected = SelectedBone;
        var skeletons = new List<ModelPreviewSkeleton>();
        var seen = new HashSet<(ulong BonesId, ulong StateMachineId, int BoneCount)>();
        foreach (var mesh in meshes)
        {
            if (mesh.Skinning?.Skeleton is not { } skeleton || skeleton.Bones.Count == 0) continue;
            if (seen.Add(SkeletonIdentity(skeleton))) skeletons.Add(skeleton);
        }
        if (skeletons.Count == 0) { ClearBones(); return; }

        Bones.Clear();
        ModelPreviewBoneRow? match = null;
        for (var skeletonIndex = 0; skeletonIndex < skeletons.Count; skeletonIndex++)
        {
            var skeleton = skeletons[skeletonIndex];
            for (var index = 0; index < skeleton.Bones.Count; index++)
            {
                var bone = skeleton.Bones[index];
                var row = new ModelPreviewBoneRow(skeleton, skeletonIndex, skeletons.Count,
                    index, bone.ParentIndex, bone.NameHash, bone.BindTransform.Translation);
                Bones.Add(row);
                if (selected is not null && selected.Index == index &&
                    SkeletonIdentity(selected.Skeleton) == SkeletonIdentity(skeleton))
                    match = row;
            }
        }
        SelectedBone = match;
        OnPropertyChanged(nameof(HasBones));
    }

    private static (ulong BonesId, ulong StateMachineId, int BoneCount) SkeletonIdentity(ModelPreviewSkeleton skeleton) =>
        (skeleton.BonesId, skeleton.StateMachineId, skeleton.Bones.Count);

    private void ClearBones()
    {
        if (Bones.Count == 0 && SelectedBone is null) return;
        Bones.Clear();
        SelectedBone = null;
        OnPropertyChanged(nameof(HasBones));
    }

    private static Matrix4x4 GetPresentationTransform(ModelPreviewPresentationRotation rotation) => rotation switch
    {
        ModelPreviewPresentationRotation.PositiveZToPositiveY => Matrix4x4.CreateRotationX(-MathF.PI / 2),
        ModelPreviewPresentationRotation.NegativeZToPositiveY => Matrix4x4.CreateRotationX(MathF.PI / 2),
        ModelPreviewPresentationRotation.PositiveXToPositiveY => Matrix4x4.CreateRotationZ(MathF.PI / 2),
        ModelPreviewPresentationRotation.NegativeXToPositiveY => Matrix4x4.CreateRotationZ(-MathF.PI / 2),
        _ => Matrix4x4.Identity
    };

    private Task RunAsync(Func<CancellationToken, Task> work)
    {
        _cancellation?.Cancel();
        var previous = _operation;
        var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        var generation = ++_generation;
        IsBusy = true; Error = string.Empty;
        _operation = ExecuteAsync();
        return _operation;

        async Task ExecuteAsync()
        {
            try
            {
                await previous;
                cancellation.Token.ThrowIfCancellationRequested();
                await work(cancellation.Token);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (generation == _generation) Error = error.Message;
            }
            finally
            {
                if (generation == _generation) { IsBusy = false; _cancellation = null; }
                cancellation.Dispose();
            }
        }
    }

    [RelayCommand]
    private void Cancel() => _cancellation?.Cancel();

    [RelayCommand]
    private Task CloseAsync() => StopAsync();

    public async Task StopAsync()
    {
        IsOpen = false;
        var generation = ++_generation;
        _cancellation?.Cancel(); _cancellation = null;
        ClearContent();
        await _operation;
        if (generation == _generation) IsBusy = false;
        await ExitPreviewSessionAsync();
        PreviewMemoryReclaimer.Schedule();
    }

    /// <summary>打开预览时进入共享的预览 Worker 会话；关闭后退出并在最后一个使用者离开时终止进程。</summary>
    private void EnterPreviewSession()
    {
        if (_sessionEntered || _service.PreviewSession is not { } session) return;
        session.Enter();
        _sessionEntered = true;
    }

    private async Task ExitPreviewSessionAsync()
    {
        if (!_sessionEntered) return;
        _sessionEntered = false;
        if (_service.PreviewSession is { } session) await session.ExitAsync();
    }

    private void ClearContent()
    {
        _source = null; Title = string.Empty; Error = string.Empty;
        _demoRootPath = null; _demoModelPath = null;
        ForceDecodeOversizedStreams = false;
        Options.Clear(); LegacyOptions.Clear();
        OnPropertyChanged(nameof(HasOptions)); OnPropertyChanged(nameof(HasLegacyOptions));
        ClearResult();
    }

    private void ClearResult()
    {
        _result = null; Scene = null; SelectedMesh = null; _missingTextureCount = 0;
        SelectedArmor = null;
        Armors.Clear();
        foreach (var row in Parts) row.PropertyChanged -= OnPartChanged;
        Parts.Clear();
        foreach (var row in Meshes) row.PropertyChanged -= OnMeshChanged;
        Meshes.Clear();
        ClearBones();
        _textures = new Dictionary<ulong, TexturePreviewData>();
        _materialShader = ModelPreviewMaterialShaderExtension.Empty;
        OnPropertyChanged(nameof(HasParts)); OnPropertyChanged(nameof(HasArmorSwitch));
        OnPropertyChanged(nameof(HasBodyShapes)); OnPropertyChanged(nameof(Summary));
    }

    public void ReportRenderFailure(string message) => Error = message;

    /// <summary>贴图已全部上传 GPU：释放 CPU BGRA/编码像素，原版分辨率下不再长期双份占用。</summary>
    public void ReleaseTexturePixels(IReadOnlyDictionary<ulong, TexturePreviewData> uploadedTextures)
    {
        // 上传事件可能晚于一次重载到达；只有当前场景的贴图字典才允许释放。
        if (!ReferenceEquals(uploadedTextures, _textures)) return;
        var released = false;
        foreach (var texture in _textures.Values) released |= texture.ReleasePixelData();
        if (released) PreviewMemoryReclaimer.Schedule();
    }

    /// <summary>GL 上下文重建导致 GPU 贴图丢失且 CPU 像素已释放时，重新加载当前预览。</summary>
    public void RequestTextureReload()
    {
        if (!IsOpen) return;
        ReloadCommand.Execute(null);
    }
}

public partial class ModelPreviewOptionRow : ObservableObject
{
    public required string Name { get; init; }
    public IReadOnlyList<ModelPreviewSubOptionRow> SubOptions { get; init; } = [];
    public bool SupportsSubOptionMultiSelect { get; init; }
    public bool HasSubOptions => SubOptions.Count > 0;
    public bool HasExclusiveSubOptions => HasSubOptions && !SupportsSubOptionMultiSelect;
    public ModelPreviewSubOptionRow? SelectedSubOption => SubOptions.ElementAtOrDefault(SelectedIndex);
    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private int _selectedIndex;

    partial void OnIsEnabledChanged(bool value)
    {
        foreach (var subOption in SubOptions) subOption.ParentEnabled = value;
    }

    partial void OnSelectedIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedSubOption));
        foreach (var subOption in SubOptions)
        {
            subOption.ParentEnabled = IsEnabled;
            if (!SupportsSubOptionMultiSelect) subOption.IsEnabled = ReferenceEquals(subOption, SelectedSubOption);
        }
    }
}

public partial class ModelPreviewSubOptionRow : ObservableObject
{
    public required string Name { get; init; }
    public string[] NestedSubOptions { get; init; } = [];
    public bool HasNestedSubOptions => NestedSubOptions.Length > 0;
    public bool CanEdit => ParentEnabled && IsEnabled;
    [ObservableProperty] private bool _parentEnabled = true;
    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private int _selectedNestedIndex;

    partial void OnParentEnabledChanged(bool value) => OnPropertyChanged(nameof(CanEdit));
    partial void OnIsEnabledChanged(bool value) => OnPropertyChanged(nameof(CanEdit));
}

public partial class ModelPreviewPartRow : ObservableObject
{
    public required string Name { get; init; }
    public required IReadOnlyList<string> OptionNames { get; init; }
    [ObservableProperty] private int _selectedIndex;
}

public partial class ModelPreviewMeshRow(ModelPreviewMesh mesh) : ObservableObject
{
    public ModelPreviewMesh Mesh { get; } = mesh;
    public string Name => $"{Mesh.UnitId:x16} / {Mesh.MeshInfoIndex} / {Mesh.StreamIndex}";
    public string Details => $"{Mesh.PatchFile} · {Mesh.VertexCount:N0} / {Mesh.TriangleCount:N0}";
    [ObservableProperty] private bool _isVisible = true;
}

/// <summary>
/// 预览骨架中的一根骨骼（含刚性挂接使用的变换节点）。名称在游戏资源里只有 32 位哈希，
/// 列表直接给出序号、哈希、父骨骼与绑定位置，供对照资源原始变换表定位挂接点。
/// </summary>
public sealed class ModelPreviewBoneRow
{
    public ModelPreviewBoneRow(ModelPreviewSkeleton skeleton, int skeletonIndex, int skeletonCount,
        int index, int parentIndex, uint nameHash, Vector3 position)
    {
        Skeleton = skeleton;
        Index = index;
        ParentIndex = parentIndex;
        NameHash = nameHash;
        Position = position;
        Label = (skeletonCount > 1 ? $"S{skeletonIndex + 1} " : string.Empty) +
                $"#{index:D3}  0x{nameHash:X8}";
        Details = FormattableString.Invariant(
            $"{(parentIndex >= 0 ? $"← #{parentIndex:D3} · " : string.Empty)}({position.X:0.###}, {position.Y:0.###}, {position.Z:0.###})");
    }

    public ModelPreviewSkeleton Skeleton { get; }
    public int Index { get; }
    public int ParentIndex { get; }
    public uint NameHash { get; }
    public Vector3 Position { get; }
    public string Label { get; }
    public string Details { get; }
}
