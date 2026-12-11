using System.Text.Json;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Core.Tutorials;
using HD2Mimnt.UI.ViewModels;

namespace HD2Mimnt.UI.Services;

/// <summary>
/// 演示场景：预览某类步骤前注入虚拟数据，让依赖真实数据的功能页在没有数据时也能演示。
/// 每个场景自己负责“注入”与“撤除”，注册表只保证切换与结束预览时一定撤干净。
/// </summary>
public interface ITutorialDemoScene
{
    TutorialDemoKind Kind { get; }

    /// <summary>注入虚拟数据；返回 false 表示数据不完整、无法进入（引导仍按原样继续）。</summary>
    Task<bool> EnterAsync(JsonElement data);

    /// <summary>撤除注入的数据并恢复进入前的现场。</summary>
    void Exit();
}

/// <summary>
/// 演示场景注册表：按步骤切换场景，切换前先撤掉上一个，预览结束统一撤除。
/// 虚拟数据绝不写库，撤除后界面回到真实数据。
/// </summary>
public sealed class TutorialDemoSceneRegistry
{
    /// <summary>不需要数据的场景（入列）用空对象兜底，作者不必准备 JSON 文件。</summary>
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    private readonly IReadOnlyDictionary<TutorialDemoKind, ITutorialDemoScene> _scenes;
    private ITutorialDemoScene? _active;
    private string _activeKey = string.Empty;

    public TutorialDemoSceneRegistry(IEnumerable<ITutorialDemoScene> scenes)
        => _scenes = scenes.ToDictionary(scene => scene.Kind);

    /// <summary>当前已注册的场景，制作器据此决定下拉里能选哪些（按枚举声明顺序，界面稳定）。</summary>
    public IReadOnlyList<TutorialDemoKind> AvailableKinds => [.. _scenes.Keys.Order()];

    public bool IsSupported(TutorialDemoKind kind) => kind == TutorialDemoKind.None || _scenes.ContainsKey(kind);

    /// <summary>
    /// 切到该步骤的演示场景；同一场景 + 同一份数据不重复进出，避免面板反复开关。
    /// 返回 true 表示“界面已处于该步骤期望的演示状态”（无场景也算就绪），
    /// 返回 false 表示场景缺数据或注入失败，调用方据此提示作者。
    /// </summary>
    public async Task<bool> SwitchToAsync(TutorialDemo? demo)
    {
        var kind = demo?.Kind ?? TutorialDemoKind.None;
        var key = kind + "|" + (demo?.Data?.GetRawText() ?? string.Empty);
        if (_activeKey == key) return _active != null;

        Exit();
        if (kind == TutorialDemoKind.None) return true;
        if (!_scenes.TryGetValue(kind, out var scene)) return false;

        // 需要数据的场景（详情/模型预览）缺 JSON 直接放弃注入；
        // 不需要数据的场景（入列）用空对象兜底，走内置示例。
        var hasData = demo?.Data is { ValueKind: JsonValueKind.Object };
        if (TutorialDemoKinds.RequiresData(kind) && !hasData) return false;
        var data = hasData ? demo!.Data!.Value : EmptyObject;

        bool entered;
        try
        {
            entered = await scene.EnterAsync(data);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 演示数据只影响展示效果，注入失败不阻断引导本身。
            System.Diagnostics.Debug.WriteLine($"演示场景 {kind} 注入失败：{ex.Message}");
            return false;
        }

        if (!entered) return false;
        _active = scene;
        _activeKey = key;
        return true;
    }

    /// <summary>撤掉当前场景；可重复调用。</summary>
    public void Exit()
    {
        var scene = _active;
        _active = null;
        _activeKey = string.Empty;
        if (scene == null) return;
        try
        {
            scene.Exit();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"演示场景 {scene.Kind} 撤除失败：{ex.Message}");
        }
    }
}

/// <summary>模组库为演示场景提供的入口：注入的模组只存在于内存，不写库、不进真实集合。</summary>
public interface ITutorialModDetailDemoHost
{
    void ShowDemoModDetail(Mod demoMod);

    void CloseDemoModDetail();
}

/// <summary>
/// 虚拟模组入列场景：把一条只存在于内存的模组直接加进模组库列表与当前配置的列表，列表、搜索、详情都能看到它。
/// 与详情场景不同，它不打开面板也不切页：配合步骤的 pageIndex 可以在任意页面演示“库里有内容”。
/// 演示数据可留空，缺省用内置示例模组。
/// </summary>
public sealed class ModListedDemoScene(Func<MainWindowViewModel?> hostAccessor) : ITutorialDemoScene
{
    public TutorialDemoKind Kind => TutorialDemoKind.ModListed;

    public Task<bool> EnterAsync(JsonElement data)
    {
        if (hostAccessor() is not { } mainWindow) return Task.FromResult(false);
        var demoMod = TutorialDemoModFactory.Create(data);
        mainWindow.LibraryViewModel.AddDemoMod(demoMod);
        // 配置页与模组库各自维护一份列表：只往库页插，作者停在配置页就看不到任何虚拟内容。
        mainWindow.ProfileViewModel.AddDemoMod(demoMod);
        return Task.FromResult(true);
    }

    public void Exit()
    {
        if (hostAccessor() is not { } mainWindow) return;
        mainWindow.LibraryViewModel.RemoveDemoMods();
        mainWindow.ProfileViewModel.RemoveDemoMods();
    }
}

/// <summary>虚拟模组详情场景：一条内存模组 + 打开的详情面板，适合演示“模组详情”这类需要数据的页面。</summary>
public sealed class ModDetailDemoScene(Func<MainWindowViewModel?> hostAccessor) : ITutorialDemoScene
{
    /// <summary>模组库页在主窗口导航里的编号（固定页顺序见 MainWindowViewModel）。</summary>
    public const int LibraryPageIndex = 1;

    public TutorialDemoKind Kind => TutorialDemoKind.ModDetail;

    public Task<bool> EnterAsync(JsonElement data)
    {
        if (hostAccessor() is not { } mainWindow) return Task.FromResult(false);
        var library = mainWindow.LibraryViewModel;

        // 详情面板长在模组库页里：不先切过去，注入的虚拟详情根本看不见。
        mainWindow.NavigateToTutorialPage(LibraryPageIndex);
        library.ShowDemoModDetail(TutorialDemoModFactory.Create(data));
        return Task.FromResult(true);
    }

    public void Exit() => hostAccessor()?.LibraryViewModel.CloseDemoModDetail();
}

/// <summary>
/// 虚拟模型预览场景：用演示数据里指定的模型文件直接打开模型预览，不依赖模组库记录。
/// 演示数据字段：<c>modelPath</c>（必填）、<c>rootPath</c>（可选，默认模型所在目录）、<c>name</c>（可选，浮层标题）。
/// </summary>
public sealed class ModelPreviewDemoScene(Func<ModelPreviewViewModel?> previewAccessor) : ITutorialDemoScene
{
    public TutorialDemoKind Kind => TutorialDemoKind.ModelPreview;

    public Task<bool> EnterAsync(JsonElement data)
    {
        if (previewAccessor() is not { } preview) return Task.FromResult(false);

        var modelPath = ReadString(data, "modelPath");
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath)) return Task.FromResult(false);

        var rootPath = ReadString(data, "rootPath");
        if (string.IsNullOrWhiteSpace(rootPath)) rootPath = Path.GetDirectoryName(modelPath);
        if (string.IsNullOrWhiteSpace(rootPath)) return Task.FromResult(false);

        var name = ReadString(data, "name");
        if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileNameWithoutExtension(modelPath);

        _ = preview.OpenFromFolderAsync(name, rootPath, modelPath);
        return Task.FromResult(true);
    }

    /// <summary>预览结束撤掉浮层；StopAsync 会释放 Worker 会话与贴图内存。</summary>
    public void Exit()
    {
        if (previewAccessor() is { IsOpen: true } preview) _ = preview.StopAsync();
    }

    private static string? ReadString(JsonElement data, string name)
        => data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

/// <summary>把演示数据 JSON 变成一条内存模组；缺字段就用示例默认值，保证面板总有内容可看。</summary>
public static class TutorialDemoModFactory
{
    public static Mod Create(JsonElement data)
    {
        var now = DateTime.Now;
        var mod = new Mod
        {
            // 固定标识让演示模组不会撞上真实条目，也便于排查“这条是哪来的”。
            Id = DemoModId,
            Name = ReadString(data, "name") ?? "示例模组 · Sample Mod",
            Version = ReadString(data, "version") ?? "1.0.0",
            Author = ReadString(data, "author") ?? "示例作者",
            Description = ReadString(data, "description")
                ?? "这条模组只存在于预览期间，用来展示详情面板的排版与功能，不会写入模组库。",
            Path = ReadString(data, "path") ?? string.Empty,
            Category = ReadEnum(data, "category", ModCategory.Other),
            Tags = ReadStrings(data, "tags"),
            UserTags = ReadStrings(data, "userTags"),
            ThumbnailPath = ReadString(data, "thumbnailPath") ?? string.Empty,
            Size = ReadLong(data, "size") ?? 0,
            Source = ModSource.Manual,
            Status = ModStatus.Ready,
            ImportedAt = now,
            CreatedAt = now,
            ModifiedAt = now
        };

        // 演示模组也带选项清单：配置页卡片才会出现「选项」按钮与“含选项”标签，
        // 与真实模组的操作区一致；打开选项弹窗也只在内存里改勾选，不写库。
        mod.Manifest = CreateDemoManifest(mod);
        return mod;
    }

    private static ModManifest CreateDemoManifest(Mod mod) => new()
    {
        Guid = DemoModId,
        Name = mod.Name,
        Description = mod.Description,
        Version = mod.Version,
        Author = mod.Author,
        ManifestVersion = ManifestVersion.V1,
        Options =
        [
            new ModOption
            {
                Name = "示例选项 A",
                Description = "演示用选项：勾选状态只存在内存，不会写进配置。",
                DefaultEnabled = true,
                Include = []
            },
            new ModOption
            {
                Name = "示例选项 B",
                Description = "第二条演示选项，用来展示多个选项卡片的排版。",
                DefaultEnabled = false,
                Include = []
            }
        ]
    };

    /// <summary>演示模组的固定标识：预览结束即丢弃，不会与真实模组冲突。</summary>
    public static readonly Guid DemoModId = new("7d3c2f4e-2b7a-4c5e-9f1a-6c8d0e2b4a91");

    private static bool TryGet(JsonElement data, string name, out JsonElement value)
    {
        // 入列场景允许空数据，这里对非对象输入保持安静，缺字段自然走默认值。
        if (data.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in data.EnumerateObject())
            {
                if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? ReadString(JsonElement data, string name)
        => TryGet(data, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long? ReadLong(JsonElement data, string name)
        => TryGet(data, name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : null;

    private static List<string> ReadStrings(JsonElement data, string name)
    {
        if (!TryGet(data, name, out var value) || value.ValueKind != JsonValueKind.Array) return [];
        return [.. value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!)
            .Where(text => !string.IsNullOrWhiteSpace(text))];
    }

    private static TEnum ReadEnum<TEnum>(JsonElement data, string name, TEnum fallback) where TEnum : struct, Enum
        => ReadString(data, name) is { } text && Enum.TryParse<TEnum>(text, ignoreCase: true, out var parsed)
            ? parsed
            : fallback;
}

/// <summary>
/// 演示场景的默认宿主：主窗口的视图模型在预览期间一定存在，
/// 场景通过它拿到模组库，避免协调器与模组库互相持有引用。
/// </summary>
public static class TutorialDemoHosts
{
    public static MainWindowViewModel? MainWindow() => CurrentMainWindowViewModel();

    public static ModelPreviewViewModel? ModelPreview() => CurrentMainWindowViewModel()?.ModelPreview;

    private static HD2Mimnt.UI.ViewModels.MainWindowViewModel? CurrentMainWindowViewModel()
        => (global::Avalonia.Application.Current?.ApplicationLifetime as global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
            ?.MainWindow is MainWindow { DataContext: HD2Mimnt.UI.ViewModels.MainWindowViewModel viewModel }
            ? viewModel
            : null;
}
