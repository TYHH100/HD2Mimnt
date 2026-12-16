using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using HD2Mimnt.UI.ViewModels;

namespace HD2Mimnt.UI.Controls;

public partial class ModOptionsSelector : UserControl
{
    public ModOptionsSelector() => InitializeComponent();

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateCardColumns();
    }

    /// <summary>卡片网格的列数按控件可用宽度自适应，与浏览模组页的分档一致。</summary>
    private void UpdateCardColumns()
    {
        var width = Bounds.Width;
        if (!double.IsFinite(width) || width <= 0) return;
        var columns = width >= 960 ? 4 : width >= 620 ? 3 : width >= 380 ? 2 : 1;
        foreach (var grid in this.GetVisualDescendants().OfType<UniformGrid>()
                     .Where(grid => grid.Classes.Contains("sub-option-grid")))
        {
            if (grid.Columns != columns) grid.Columns = columns;
        }
    }

    private void SubOptionCardsPanel_Loaded(object? sender, RoutedEventArgs e) => UpdateCardColumns();

    private void OptionPreview_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control control && e.GetCurrentPoint(control).Properties.IsLeftButtonPressed)
            e.Handled = true;
    }
    private void SubChoice_Tapped(object? sender, TappedEventArgs e)
    {
        // 标记已处理，避免卡片内嵌套变体的点击继续冒泡到外层卡片再切换一次父级开关。
        e.Handled = true;
        if (sender is Control { DataContext: ProfileModSubOptionChoiceViewModel choice }
            && DataContext is IModOptionsSelection selection) selection.SelectSubOption(choice);
    }
    private void SubToggle_Tapped(object? sender, TappedEventArgs e) => e.Handled = true;

    private void NestedExpand_Tapped(object? sender, TappedEventArgs e)
    {
        // 行尾展开箭头的 tap 由 ToggleButton 自身消费，避免冒泡到所在行的 SubChoice_Tapped 误改分支选择。
        e.Handled = true;
    }
    private void LegacyChoice_Tapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        if (sender is Control { DataContext: ProfileModLegacyChoiceViewModel choice }
            && DataContext is IModOptionsSelection selection) selection.SelectLegacyChoice(choice);
    }
    private void GroupCard_Tapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: ProfileModOptionGroupViewModel group }
            && DataContext is IModOptionsSelection selection && group.CanOpen)
            selection.OpenGroupCommand.Execute(group);
    }
    private void PreviewImage_Tapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        if (DataContext is not IModOptionsSelection selection || sender is not Control control) return;
        if (control.DataContext is ProfileModOptionCardViewModel card) selection.ShowImagePreview(card.Image, card.Name);
        if (control.DataContext is ProfileModSubOptionChoiceViewModel sub) selection.ShowImagePreview(sub.Image, sub.Name);
        if (control.DataContext is ProfileModOptionGroupViewModel group) selection.ShowImagePreview(group.Image, group.Name);
    }
}
