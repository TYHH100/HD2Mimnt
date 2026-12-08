using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.VisualTree;
using HD2Mimnt.Core.Tutorials;

namespace HD2Mimnt.UI.Controls;

/// <summary>
/// 给模块控件登记稳定锚点键，供功能引导按语义定位。
/// 未登记的控件退回自动化 ID / <see cref="StyledElement.Name"/>，因此不登记也能制作引导；
/// 名称容易随布局重构变化的功能区建议显式登记。
/// </summary>
public sealed class TutorialAnchor
{
    private TutorialAnchor()
    {
    }

    public static readonly AttachedProperty<string?> KeyProperty =
        AvaloniaProperty.RegisterAttached<TutorialAnchor, Control, string?>("Key");

    public static void SetKey(Control element, string? value) => element.SetValue(KeyProperty, value);

    public static string? GetKey(Control element) => element.GetValue(KeyProperty);
}

/// <summary>
/// 引导目标的拾取与解析：制作器点选控件、预览层定位控件共用同一套规则，
/// 保证“制作时看到的高亮”与“预览时看到的高亮”一致。
/// </summary>
public static class TutorialTargetResolver
{
    /// <summary>候选键数量上限，避免深层布局把配置写得很长。</summary>
    private const int MaxCandidates = 5;

    /// <summary>
    /// 从命中元素向上找出最合适的引导目标。
    /// 优先级：显式锚点 &gt; 可交互容器 &gt; 可交互容器的相对路径 &gt; 首个具名元素 &gt; 相对路径。
    /// </summary>
    public static (Control Target, string Key)? FindPickTarget(InputElement? hit, Visual source)
    {
        if (hit is not Visual visual) return null;

        var chain = new List<Control>();
        for (Visual? current = visual; current != null && current != source; current = current.GetVisualParent())
            if (current is Control control) chain.Add(control);
        if (chain.Count == 0) return null;

        foreach (var control in chain)
        {
            var explicitKey = TutorialAnchor.GetKey(control);
            if (!string.IsNullOrWhiteSpace(explicitKey))
                return (control, TutorialAnchorKeys.FromAnchor(explicitKey));
        }

        foreach (var control in chain)
        {
            if (!IsInteractiveContainer(control)) continue;
            if (TryGetKey(control, out var key)) return (control, key!);
        }

        // 模板里的列表行、卡片内的开关与导航项都没有名字：记成“具名祖先 → 控件”的相对路径。
        // 少了这一步，在模组列表里怎么点都只能选中整块列表，做不了“这一行的开关”这种步骤。
        var interactive = chain.FirstOrDefault(IsInteractiveContainer);
        if (interactive != null && BuildPathKey(interactive, source) is { } interactivePath)
            return (interactive, interactivePath);

        foreach (var control in chain)
            if (TryGetKey(control, out var key)) return (control, key!);

        // 连名字都没有的界面（自绘卡片）：退到命中元素本身的相对路径。
        var loose = chain.FirstOrDefault(control => !IsTemplateOwned(control));
        return loose != null && BuildPathKey(loose, source) is { } loosePath ? (loose, loosePath) : null;
    }

    /// <summary>生成从目标向上的候选键序列，控件改名后仍有机会按父级名称命中。</summary>
    public static List<string> BuildCandidates(Control target, Visual source)
    {
        var candidates = new List<string>();
        var explicitKey = TutorialAnchor.GetKey(target);
        if (!string.IsNullOrWhiteSpace(explicitKey))
            candidates.Add(TutorialAnchorKeys.FromAnchor(explicitKey));

        for (Visual? current = target; current != null && current != source; current = current.GetVisualParent())
        {
            if (current is not Control control || !TryGetKey(control, out var key)) continue;
            if (string.IsNullOrWhiteSpace(key)) continue;
            if (candidates.Contains(key, StringComparer.Ordinal)) continue;
            candidates.Add(key);
            if (candidates.Count >= MaxCandidates) break;
        }

        return candidates;
    }

    /// <summary>按候选键寻找控件；先找可见且已布局的，再退回任意匹配。</summary>
    public static Control? Resolve(Visual root, TutorialTarget target)
    {
        var keys = target.EnumerateAnchorKeys();
        if (keys.Count == 0) return null;

        Control? fallback = null;
        foreach (var key in keys)
        {
            if (key.StartsWith(TutorialAnchorKeys.PathPrefix, StringComparison.Ordinal))
            {
                var pathControl = ResolvePath(root, key[TutorialAnchorKeys.PathPrefix.Length..]);
                if (pathControl == null) continue;
                if (IsUsable(pathControl)) return pathControl;
                fallback ??= pathControl;
                continue;
            }

            var control = ResolveKey(root, key);
            if (control == null) continue;
            if (IsUsable(control)) return control;
            fallback ??= control;
        }

        return fallback;
    }

    /// <summary>按单个键（anchor:/automation:/name:）寻找控件，可见且已布局的优先。</summary>
    private static Control? ResolveKey(Visual root, string key)
    {
        Control? fallback = null;
        foreach (var control in root.GetVisualDescendants().OfType<Control>())
        {
            if (!Matches(control, key)) continue;
            if (IsUsable(control)) return control;
            fallback ??= control;
        }

        return fallback;
    }

    /// <summary>可见且有尺寸：虚拟化列表里的回收容器尺寸为 0，不能当作定位成功。</summary>
    private static bool IsUsable(Control control)
        => control.IsEffectivelyVisible && control.Bounds.Width > 0 && control.Bounds.Height > 0;

    /// <summary>
    /// 生成相对路径键：从最近的具名/锚点祖先往下走到 <paramref name="target"/>，
    /// 每层记录“同类控件的序号”。起点自身没有名字时以被引导的根为起点。
    /// </summary>
    private static string? BuildPathKey(Control target, Visual source)
    {
        Control? anchor = null;
        var baseKey = string.Empty;
        for (Visual? current = target.GetVisualParent(); current != null && !ReferenceEquals(current, source); current = current.GetVisualParent())
        {
            if (current is not Control control || IsTemplateOwned(control) || !TryGetKey(control, out var key)) continue;
            anchor = control;
            baseKey = key!;
            break;
        }

        var segments = new List<string>();
        Visual? node = target;
        while (node != null && !ReferenceEquals(node, anchor ?? source))
        {
            if (node.GetVisualParent() is not { } parent) return null;
            segments.Insert(0, $"{node.GetType().Name}#{IndexAmongSameType(parent, node)}");
            node = parent;
        }

        if (node == null || segments.Count == 0) return null;
        return TutorialAnchorKeys.FromPath(baseKey + "/" + string.Join("/", segments));
    }

    /// <summary>按相对路径键还原控件；虚拟化导致序号漂移时退到同层的相邻同类控件。</summary>
    private static Control? ResolvePath(Visual root, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var parts = path.Split('/');
        Visual current = root;
        if (parts[0].Length > 0)
        {
            if (ResolveKey(root, parts[0]) is not { } baseControl) return null;
            current = baseControl;
        }

        Control? last = null;
        for (var index = 1; index < parts.Length; index++)
        {
            var (typeName, position) = SplitSegment(parts[index]);
            if (typeName.Length == 0) return null;
            if (ChildAt(current, typeName, position) is not { } child)
            {
                child = DescendantAt(current, typeName, position);
                if (child == null) return null;
            }

            current = child;
            last = child;
        }

        return last;
    }

    private static (string TypeName, int Index) SplitSegment(string segment)
    {
        var hash = segment.LastIndexOf('#');
        if (hash <= 0) return (segment, 0);
        return int.TryParse(segment[(hash + 1)..], out var index)
            ? (segment[..hash], index)
            : (segment, 0);
    }

    private static Control? ChildAt(Visual parent, string typeName, int index)
    {
        var matches = parent.GetVisualChildren()
            .OfType<Control>()
            .Where(control => string.Equals(control.GetType().Name, typeName, StringComparison.Ordinal))
            .ToList();
        return index >= 0 && index < matches.Count ? matches[index] : null;
    }

    private static Control? DescendantAt(Visual parent, string typeName, int index)
    {
        var matches = parent.GetVisualDescendants()
            .OfType<Control>()
            .Where(control => string.Equals(control.GetType().Name, typeName, StringComparison.Ordinal))
            .ToList();
        if (matches.Count == 0) return null;
        return matches[Math.Clamp(index, 0, matches.Count - 1)];
    }

    /// <summary>同级同类控件里的序号：路径段用它，模板重建后仍按同一顺序找到同一个位置。</summary>
    private static int IndexAmongSameType(Visual parent, Visual child)
    {
        var index = 0;
        foreach (var sibling in parent.GetVisualChildren())
        {
            if (ReferenceEquals(sibling, child)) return index;
            if (sibling is Control control && control.GetType() == child.GetType()) index++;
        }

        return index;
    }

    /// <summary>用于制作器展示的可读名称。</summary>
    public static string Describe(Control control)
    {
        // 显式锚点最贴近语义（nav.library），比控件名更值得展示。
        if (TutorialAnchor.GetKey(control) is { Length: > 0 } anchorKey) return anchorKey;

        var automationId = AutomationProperties.GetAutomationId(control);
        if (!IsTemplateOwned(control) && !string.IsNullOrWhiteSpace(control.Name)) return control.Name!;
        if (!string.IsNullOrWhiteSpace(automationId)) return automationId!;
        // 列表行没有名字：数据项名称比“ListBoxItem”更容易辨认。
        if (DataItemName(control) is { Length: > 0 } itemName) return itemName;
        return control.GetType().Name;
    }

    private static string? DataItemName(Control control)
    {
        if (control.DataContext is not { } data) return null;
        var type = data.GetType();
        return type.GetProperty("ModName")?.GetValue(data) as string
            ?? type.GetProperty("Name")?.GetValue(data) as string;
    }

    /// <summary>
    /// 把一个目标换算成相对 <paramref name="root"/> 的矩形；无法定位时返回 null。
    /// 区域模式按 <paramref name="source"/> 的尺寸换算归一化坐标。
    /// </summary>
    public static Rect? Measure(Visual root, Visual source, TutorialTarget target)
    {
        if (target.Kind == TutorialTargetKind.Region)
        {
            var region = target.Region?.Normalized();
            if (region is not { IsUsable: true }) return null;
            var bounds = (source as Control)?.Bounds.Size ?? default;
            var origin = source.TranslatePoint(default, root);
            if (bounds.Width <= 0 || bounds.Height <= 0 || origin == null) return null;
            return new Rect(
                origin.Value.X + bounds.Width * region.X,
                origin.Value.Y + bounds.Height * region.Y,
                Math.Max(1, bounds.Width * region.Width),
                Math.Max(1, bounds.Height * region.Height));
        }

        var control = Resolve(source, target);
        var targetOrigin = control?.TranslatePoint(default, root);
        if (control == null || targetOrigin == null || control.Bounds.Width <= 0 || control.Bounds.Height <= 0)
            return null;

        return new Rect(targetOrigin.Value, control.Bounds.Size);
    }

    /// <summary>取控件自身的键：显式锚点 &gt; 自动化 ID &gt; 控件名；模板部件不算。</summary>
    private static bool TryGetKey(Control control, out string? key)
    {
        key = null;
        // 模板内部的命名（如 ListBoxItem 模板里的 PART_ContentPresenter）不是语义锚点：
        // 同名元素会在每个同类容器里重复出现，按名字解析只会命中第一个实例。
        if (IsTemplateOwned(control)) return false;

        var explicitKey = TutorialAnchor.GetKey(control);
        if (!string.IsNullOrWhiteSpace(explicitKey))
        {
            key = TutorialAnchorKeys.FromAnchor(explicitKey);
            return true;
        }

        var automationId = AutomationProperties.GetAutomationId(control);
        if (!string.IsNullOrWhiteSpace(automationId))
        {
            key = TutorialAnchorKeys.FromAutomationId(automationId);
            return true;
        }

        if (!string.IsNullOrWhiteSpace(control.Name))
        {
            key = TutorialAnchorKeys.FromName(control.Name!);
            return true;
        }

        key = null;
        return false;
    }

    private static bool Matches(Control control, string key)
    {
        // 解析时同样跳过模板部件，避免旧配置里的 name:PART_* 命中无关容器。
        if (IsTemplateOwned(control)) return false;

        var (prefix, value) = TutorialAnchorKeys.Split(key);
        if (string.IsNullOrEmpty(value)) return false;

        return prefix switch
        {
            TutorialAnchorKeys.AnchorPrefix =>
                string.Equals(TutorialAnchor.GetKey(control), value, StringComparison.Ordinal),
            TutorialAnchorKeys.AutomationPrefix =>
                string.Equals(AutomationProperties.GetAutomationId(control), value, StringComparison.Ordinal),
            _ => string.Equals(control.Name, value, StringComparison.Ordinal)
        };
    }

    /// <summary>
    /// 是否为控件模板内部实例化的元素。模板里以 <c>PART_</c> 命名、或由 <c>TemplatedParent</c> 派生的控件，
    /// 名称只在本模板实例内有意义，跨页面按名字查找会命中别人的模板部件。
    /// </summary>
    private static bool IsTemplateOwned(Control control)
        => control.TemplatedParent != null
           || (control.Name?.StartsWith("PART_", StringComparison.Ordinal) ?? false);

    /// <summary>可点击/可输入容器整块高亮，比高亮容器里的单个文本更易看清。</summary>
    private static bool IsInteractiveContainer(Control control) => control switch
    {
        TextBox => true,
        ComboBox => true,
        ListBoxItem => true,
        TreeViewItem => true,
        Expander => true,
        // Button 覆盖 Button/ToggleButton/CheckBox/RadioButton 等可点击容器；
        // TabItem 继承 ListBoxItem，已由上一条命中。
        Button => true,
        _ => false
    };
}
