namespace HD2Mimnt.Core.Tutorials;

/// <summary>引导步骤的目标定位方式：稳定锚点、窗口内归一化矩形区域，或不指向任何区域。</summary>
public enum TutorialTargetKind
{
    /// <summary>按锚点键查找真实控件，窗口缩放后自动跟随控件位置。</summary>
    Anchor,
    /// <summary>按相对窗口内容区的归一化矩形定位，适合没有名称的视觉区域。</summary>
    Region,
    /// <summary>
    /// 不指向任何界面区域：预览时整窗遮罩、卡片独立展示，不做高亮与挖洞。
    /// 适合开场介绍、章节小结这类“只有文案、没有具体控件”的步骤。
    /// </summary>
    None
}

/// <summary>说明卡片相对目标区域的位置偏好。</summary>
public enum TutorialCardPlacement
{
    /// <summary>自动选择不与目标重叠且有空间的方位。</summary>
    Auto,
    /// <summary>卡片在窗口内容区居中，适合目标占满大部分窗口、四周都放不下卡片时。</summary>
    Center,
    Top,
    Bottom,
    Left,
    Right,
    /// <summary>卡片放在目标左上角外侧，空间不足时退化为目标上方。</summary>
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight,
    /// <summary>自由位置：使用 <see cref="TutorialStepDefinition.CardPosition"/>，预览时可直接拖动卡片调整。</summary>
    Free
}

/// <summary>
/// 自由定位时卡片左上角相对窗口内容区的归一化坐标（0~1）。
/// 与区域目标一样用归一化值，窗口缩放后卡片停留在相同相对位置。
/// </summary>
public sealed class TutorialCardPosition
{
    public double X { get; set; } = 0.5;
    public double Y { get; set; } = 0.5;

    public TutorialCardPosition Clone() => new() { X = X, Y = Y };

    public TutorialCardPosition Normalized() => new()
    {
        X = Math.Clamp(X, 0, 1),
        Y = Math.Clamp(Y, 0, 1)
    };
}

/// <summary>
/// 相对窗口内容区的归一化矩形，取值 0~1。
/// 使用归一化坐标而不是像素，窗口缩放后区域仍然贴合原功能块。
/// </summary>
public sealed class TutorialRegion
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }

    public TutorialRegion Clone() => new() { X = X, Y = Y, Width = Width, Height = Height };

    /// <summary>把越界或过小的矩形收敛到可用范围，返回新对象。</summary>
    public TutorialRegion Normalized()
    {
        var width = Math.Clamp(Width, 0.005, 1);
        var height = Math.Clamp(Height, 0.005, 1);
        var x = Math.Clamp(X, 0, 1 - width);
        var y = Math.Clamp(Y, 0, 1 - height);
        return new TutorialRegion { X = x, Y = y, Width = width, Height = height };
    }

    public bool IsUsable => Width > 0.004 && Height > 0.004;
}

/// <summary>
/// 一个步骤要指向的界面区域。锚点模式保存一组候选键，
/// 预览时按顺序尝试，控件改名后仍有机会命中后续候选。
/// </summary>
public sealed class TutorialTarget
{
    public TutorialTargetKind Kind { get; set; } = TutorialTargetKind.Anchor;

    /// <summary>首选锚点键，格式见 <see cref="TutorialAnchorKeys"/>。</summary>
    public string? AnchorKey { get; set; }

    /// <summary>兜底候选键，命中首个可见控件即采用。</summary>
    public List<string> Candidates { get; set; } = [];

    /// <summary>区域模式下的归一化矩形。</summary>
    public TutorialRegion? Region { get; set; }

    /// <summary>制作器里显示的控件名称，仅用于阅读，不参与定位。</summary>
    public string? DisplayName { get; set; }

    /// <summary>控件类型名，仅用于阅读与排错。</summary>
    public string? ControlType { get; set; }

    public TutorialTarget Clone() => new()
    {
        Kind = Kind,
        AnchorKey = AnchorKey,
        Candidates = [.. Candidates],
        Region = Region?.Clone(),
        DisplayName = DisplayName,
        ControlType = ControlType
    };

    /// <summary>按优先级返回去重后的锚点键序列。</summary>
    public IReadOnlyList<string> EnumerateAnchorKeys()
    {
        var keys = new List<string>(Candidates.Count + 1);
        if (!string.IsNullOrWhiteSpace(AnchorKey)) keys.Add(AnchorKey);
        foreach (var candidate in Candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            if (keys.Contains(candidate, StringComparer.Ordinal)) continue;
            keys.Add(candidate);
        }
        return keys;
    }

    /// <summary>是否具备可用的定位信息；<see cref="TutorialTargetKind.None"/> 不需要定位，因此恒为真。</summary>
    public bool HasLocator => Kind switch
    {
        TutorialTargetKind.None => true,
        TutorialTargetKind.Region => Region?.IsUsable == true,
        _ => !string.IsNullOrWhiteSpace(AnchorKey) || Candidates.Count > 0
    };
}

/// <summary>锚点键的构造与解析约定，制作器与预览层共用。</summary>
public static class TutorialAnchorKeys
{
    public const string AnchorPrefix = "anchor:";
    public const string AutomationPrefix = "automation:";
    public const string NamePrefix = "name:";

    /// <summary>
    /// 相对路径键：<c>path:&lt;起点键&gt;/段/段…</c>。
    /// 模板里的列表行与卡片内部控件没有名字，只能记“从具名祖先往下的第几个同类控件”，
    /// 否则拾取永远只能落到整块列表或整条导航上。
    /// </summary>
    public const string PathPrefix = "path:";

    public static string FromAnchor(string key) => AnchorPrefix + key;
    public static string FromAutomationId(string id) => AutomationPrefix + id;
    public static string FromName(string name) => NamePrefix + name;
    public static string FromPath(string path) => PathPrefix + path;

    /// <summary>把整键拆成 (前缀, 值)；未知前缀按名称处理。</summary>
    public static (string Prefix, string Value) Split(string key)
    {
        if (key.StartsWith(PathPrefix, StringComparison.Ordinal))
            return (PathPrefix, key[PathPrefix.Length..]);
        if (key.StartsWith(AnchorPrefix, StringComparison.Ordinal))
            return (AnchorPrefix, key[AnchorPrefix.Length..]);
        if (key.StartsWith(AutomationPrefix, StringComparison.Ordinal))
            return (AutomationPrefix, key[AutomationPrefix.Length..]);
        if (key.StartsWith(NamePrefix, StringComparison.Ordinal))
            return (NamePrefix, key[NamePrefix.Length..]);
        return (NamePrefix, key);
    }
}

/// <summary>一个引导步骤：目标区域 + 标题与说明文案 + 展示偏好。</summary>
public sealed class TutorialStepDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public TutorialTarget Target { get; set; } = new();
    public TutorialCardPlacement CardPlacement { get; set; } = TutorialCardPlacement.Auto;

    /// <summary>自由定位（<see cref="TutorialCardPlacement.Free"/>）时卡片左上角的归一化坐标。</summary>
    public TutorialCardPosition? CardPosition { get; set; }

    /// <summary>目标区域外扩的像素，便于把描边包住控件留白。</summary>
    public double TargetPadding { get; set; } = 6;

    /// <summary>点击目标区域本身即进入下一步。</summary>
    public bool AdvanceOnTargetClick { get; set; }

    /// <summary>目标所在页面编号（主窗口导航 Tag），预览前先切页。</summary>
    public int? PageIndex { get; set; }

    /// <summary>
    /// 演示数据：预览该步骤前先注入虚拟数据（如不存在的模组），展示依赖真实数据的页面。
    /// 无目标步骤也可以带演示数据——开场介绍可以直接站在一个虚拟详情页上。
    /// </summary>
    public TutorialDemo? Demo { get; set; }

    /// <summary>
    /// 操作演示动画：预览时用虚拟指针演示移动、点击、拖拽等动作，按顺序播放。
    /// 只做动画，不真的触发控件；适合演示拖动排序这类不敢自动执行的操作。
    /// </summary>
    public List<TutorialAction> Actions { get; set; } = [];

    /// <summary>动作播完是否从头循环，方便边看边讲解。</summary>
    public bool ActionLoop { get; set; }

    public TutorialStepDefinition Clone() => new()
    {
        Id = Id,
        Title = Title,
        Body = Body,
        Target = Target.Clone(),
        CardPlacement = CardPlacement,
        CardPosition = CardPosition?.Clone(),
        TargetPadding = TargetPadding,
        AdvanceOnTargetClick = AdvanceOnTargetClick,
        PageIndex = PageIndex,
        Demo = Demo?.Clone(),
        Actions = [.. Actions.Select(action => action.Clone())],
        ActionLoop = ActionLoop
    };
}

/// <summary>
/// 一份可保存、可导出的功能引导配置。
/// 后续正式文案只需替换 <see cref="TutorialStepDefinition.Title"/> 与
/// <see cref="TutorialStepDefinition.Body"/>，结构与目标定位保持不变。
/// </summary>
public sealed class TutorialDefinition
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>稳定标识，同时作为本地保存的文件名。</summary>
    public string Id { get; set; } = "tutorial-" + Guid.NewGuid().ToString("N")[..8];

    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? Author { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<TutorialStepDefinition> Steps { get; set; } = [];

    public TutorialDefinition Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        Id = Id,
        Title = Title,
        Description = Description,
        Author = Author,
        CreatedUtc = CreatedUtc,
        UpdatedUtc = UpdatedUtc,
        Steps = [.. Steps.Select(step => step.Clone())]
    };

    /// <summary>补齐空标识、收敛区域、清理纯空白文案，供保存与预览共用。</summary>
    public TutorialDefinition Normalize()
    {
        if (string.IsNullOrWhiteSpace(Id)) Id = "tutorial-" + Guid.NewGuid().ToString("N")[..8];
        SchemaVersion = CurrentSchemaVersion;
        Title = Title?.Trim() ?? string.Empty;
        Description = Description?.Trim() ?? string.Empty;
        Steps ??= [];
        foreach (var step in Steps)
        {
            if (string.IsNullOrWhiteSpace(step.Id)) step.Id = Guid.NewGuid().ToString("N");
            step.Title = step.Title?.Trim() ?? string.Empty;
            step.Body = step.Body?.Trim() ?? string.Empty;
            step.Target ??= new TutorialTarget();
            // 定位方式决定使用哪一个定位器：锚点步骤不保留残留区域，避免导出文件里出现两套互相矛盾的坐标。
            if (step.Target.Kind == TutorialTargetKind.Region && step.Target.Region?.IsUsable == true)
                step.Target.Region = step.Target.Region.Normalized();
            else
                step.Target.Region = null;
            // 无目标步骤没有可点击的高亮框，“点目标进入下一步”没有意义，保存时清掉以免导出文件自相矛盾。
            // pageIndex 同理：它记录的是“目标所在页面”，拾取时顺带写入；无目标步骤再保留它，
            // 预览就会先跳到当初拾取时所在的页面（实测停在工具页创建的开场介绍会自己跳回工具页）。
            // 带演示数据的步骤也不靠 pageIndex：页面由演示场景自己负责（虚拟详情会切到模组库）。
            if (step.Target.Kind == TutorialTargetKind.None)
            {
                step.AdvanceOnTargetClick = false;
                step.PageIndex = null;
            }
            if (step.Demo is { Kind: TutorialDemoKind.None }) step.Demo = null;
            step.Actions ??= [];
            foreach (var action in step.Actions) action.Normalize();
            step.TargetPadding = Math.Clamp(step.TargetPadding, 0, 48);
            // 非自由模式下保留拖动过的位置：切回「自由」时能直接复用，不必重新拖一次。
            if (step.CardPosition != null) step.CardPosition = step.CardPosition.Normalized();
            if (step.PageIndex is < 0) step.PageIndex = null;
        }
        return this;
    }
}

/// <summary>教程列表条目，避免列表页反序列化整份步骤。</summary>
public sealed record TutorialSummary(
    string Id,
    string Title,
    string Description,
    int StepCount,
    DateTimeOffset UpdatedUtc,
    string FilePath);
