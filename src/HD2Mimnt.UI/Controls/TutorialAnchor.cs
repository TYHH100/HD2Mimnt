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
    /// 优先级：显式锚点 &gt; 可交互容器 &gt; 首个具名元素。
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

        foreach (var control in chain)
            if (TryGetKey(control, out var key)) return (control, key!);

        return null;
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
            foreach (var control in root.GetVisualDescendants().OfType<Control>())
            {
                if (!Matches(control, key)) continue;
                if (control.IsEffectivelyVisible && control.Bounds.Width > 0 && control.Bounds.Height > 0)
                    return control;
                fallback ??= control;
            }
        }

        return fallback;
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

    /// <summary>用于制作器展示的可读名称。</summary>
    public static string Describe(Control control)
    {
        var automationId = AutomationProperties.GetAutomationId(control);
        if (!string.IsNullOrWhiteSpace(control.Name)) return control.Name!;
        if (!string.IsNullOrWhiteSpace(automationId)) return automationId!;
        return control.GetType().Name;
    }

    private static bool TryGetKey(Control control, out string? key)
    {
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
