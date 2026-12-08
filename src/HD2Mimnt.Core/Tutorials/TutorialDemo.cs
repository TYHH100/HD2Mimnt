using System.Text.Json;

namespace HD2Mimnt.Core.Tutorials;

/// <summary>
/// 演示场景类型：预览该步骤时先向界面注入虚拟数据，
/// 好让“模组详情”这类依赖真实数据的页面在没有数据时也能演示。
/// </summary>
public enum TutorialDemoKind
{
    /// <summary>不注入演示数据，按真实数据预览。</summary>
    None,
    /// <summary>虚拟模组详情：注入一条只存在于内存的模组，并打开详情面板。</summary>
    ModDetail,
    /// <summary>虚拟模型预览：用演示数据里指定的模型文件打开模型预览浮层。</summary>
    ModelPreview,
    /// <summary>
    /// 虚拟模组入列：把一条只存在于内存的模组直接加进模组库列表。
    /// 与 <see cref="ModDetail"/> 不同，它不限定页面——列表、搜索、详情等任何用到模组数据的页面都能演示，
    /// 数据可以留空，缺省用内置示例模组。
    /// </summary>
    ModListed
}

/// <summary>场景的共性规则：是否需要一份 JSON 数据、是否自己负责切页。</summary>
public static class TutorialDemoKinds
{
    /// <summary>
    /// 场景是否必须带一份 JSON 数据。入列场景缺省用内置示例，作者不必准备文件；
    /// 详情与模型预览都需要真实字段（比如模型路径），缺数据就演示不出来。
    /// </summary>
    public static bool RequiresData(TutorialDemoKind kind)
        => kind is not (TutorialDemoKind.None or TutorialDemoKind.ModListed);

    /// <summary>
    /// 场景是否自己负责把界面切到需要的页面。为 false 时预览层仍按步骤的 pageIndex 切页，
    /// 这样入列场景可以配合“模组库”步骤一起跳到列表页。
    /// </summary>
    public static bool ManagesNavigation(TutorialDemoKind kind)
        => kind is TutorialDemoKind.ModDetail or TutorialDemoKind.ModelPreview;
}

/// <summary>
/// 一个步骤的演示数据。Core 只保证它是可解析的 JSON 对象，
/// 字段含义由具体场景实现解释：新增场景不需要改动配置契约，导出时原样保留。
/// </summary>
public sealed class TutorialDemo
{
    public TutorialDemoKind Kind { get; set; } = TutorialDemoKind.None;

    /// <summary>场景私有数据（camelCase JSON 对象），由演示数据文件提供。</summary>
    public JsonElement? Data { get; set; }

    public TutorialDemo Clone() => new() { Kind = Kind, Data = Data?.Clone() };

    /// <summary>
    /// 场景是否可用：有数据必须是 JSON 对象（数组/标量一律算配置错误）；
    /// 没数据时只有“不需要数据”的场景（入列）才算合法。
    /// </summary>
    public bool IsUsable => Kind != TutorialDemoKind.None
        && (Data is { ValueKind: JsonValueKind.Object }
            || Data is null && !TutorialDemoKinds.RequiresData(Kind));
}
