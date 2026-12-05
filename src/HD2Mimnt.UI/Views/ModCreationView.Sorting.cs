using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HD2Mimnt.UI.ViewModels;

namespace HD2Mimnt.UI.Views;

public partial class ModCreationView
{
    private enum SortLevel { None, Options, SubOptions }

    private ModCreationViewModel? _sortingModel;
    private IPointer? _sortingPointer;
    private ItemsControl? _sortingList;
    private ScrollViewer? _sortingScroll;
    private object? _sortingItem;
    private ModCreationOptionViewModel? _sortingParent;
    private SortLevel _sortingLevel;
    private ModCreationOptionViewModel? _lastOptionPress;
    private DateTime _lastOptionPressAt;
    private Point _sortingStart;
    private bool _isSorting;
    private readonly List<(Control Control, double Opacity)> _sortingSources = [];

    private void InitializeSorting()
    {
        AddHandler(PointerPressedEvent, SortPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, SortMoved, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, SortReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerWheelChangedEvent, SortWheelChanged, RoutingStrategies.Tunnel);
        PointerCaptureLost += (_, _) => ClearSorting();
        DataContextChanged += (_, _) => AttachSortingModel(Model);
        AttachedToVisualTree += (_, _) => AttachSortingModel(Model);
        DetachedFromVisualTree += (_, _) => AttachSortingModel(null);
        CreationTabs.SelectionChanged += (_, args) =>
        { if (ReferenceEquals(args.Source, CreationTabs)) ClearSorting(); };
    }

    private void AttachSortingModel(ModCreationViewModel? model)
    {
        ClearSorting();
        if (_sortingModel != null)
        {
            _sortingModel.SortCancellationRequested -= CancelSorting;
            _sortingModel.PropertyChanged -= SortingModelChanged;
        }
        _sortingModel = model;
        if (_sortingModel != null)
        {
            _sortingModel.SortCancellationRequested += CancelSorting;
            _sortingModel.PropertyChanged += SortingModelChanged;
        }
    }

    private void CancelSorting(object? sender, EventArgs args) => ClearSorting();
    private void SortingModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ModCreationViewModel.SelectedOption) or nameof(ModCreationViewModel.CanEdit)) ClearSorting();
    }

    private void SortPressed(object? sender, PointerPressedEventArgs args)
    {
        if (Model is not { CanEdit: true } model || args.Source is not Visual source
            || !args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var ancestors = source.GetSelfAndVisualAncestors().OfType<Control>().ToArray();
        var handle = ancestors.FirstOrDefault(control => control.Classes.Contains("creation-sort-handle"));
        var row = ancestors.FirstOrDefault(control => control.Classes.Contains("creation-tree-row"));
        var item = handle?.DataContext ?? row?.DataContext;
        ItemsControl? list;
        ScrollViewer? scroll;
        ModCreationOptionViewModel? parent = null;
        SortLevel level;
        if (item is ModCreationOptionViewModel option && model.Options.Contains(option)
            && ancestors.Contains(CreationOptionTree))
        {
            if (handle == null && ancestors.Any(control => control is TextBox or Button or CheckBox)) return;
            // 折叠箭头优先于排序与选中：关闭树状图时箭头不可用，只吞掉这次点击。
            if (ancestors.Any(control => control.Classes.Contains("creation-tree-chevron")))
            {
                args.Handled = true;
                if (model.EnableOptionTree) option.IsTreeExpanded = !option.IsTreeExpanded;
                return;
            }
            // 选项行按下即被本方法捕获，Tapped/DoubleTapped 不会触发，双击只能按平台间隔自行判定：
            // 单击只做选择，双击当前选项才把右侧编辑器滚回顶端，避免误触重置滚动位置。
            if (handle == null && model.DoubleClickOptionScrollsToTop && IsOptionDoublePress(option, args.Pointer.Type))
                ScrollOptionsToTop();
            model.SelectedOption = option;
            list = CreationOptionTree;
            scroll = CreationOptionTreeScroll;
            level = SortLevel.Options;
        }
        else if (handle != null && item is ModCreationSubOptionViewModel child
            && model.SelectedOption is { } selected && selected.SubOptions.Contains(child))
        {
            parent = selected;
            // 子选项排序有两个入口：开启树状图时是左侧子节点列表，关闭后是右侧卡片列表。
            list = ancestors.OfType<ItemsControl>().FirstOrDefault(control =>
                control.Name is "CreationSubOptionTree" or "CreationSubOptionList");
            scroll = ReferenceEquals(list?.Name, "CreationSubOptionList") ? CreationOptionsScroll : CreationOptionTreeScroll;
            level = SortLevel.SubOptions;
        }
        else return;
        if (list == null || scroll == null) return;
        ClearSorting();
        _sortingItem = item; _sortingList = list; _sortingScroll = scroll; _sortingParent = parent; _sortingLevel = level;
        _sortingStart = args.GetPosition(this); _sortingPointer = args.Pointer;
        args.Pointer.Capture(this);
        args.Handled = true;
    }

    // 双击判定自己维护：命中同一选项且间隔不超过平台双击时长才算第二次；
    // 返回 true 时清空记录，三连击不会连续回顶。
    private bool IsOptionDoublePress(ModCreationOptionViewModel option, PointerType pointerType)
    {
        var interval = Avalonia.Application.Current?.PlatformSettings?.GetDoubleTapTime(pointerType)
            ?? TimeSpan.FromMilliseconds(500);
        var repeat = ReferenceEquals(_lastOptionPress, option) && DateTime.UtcNow - _lastOptionPressAt <= interval;
        _lastOptionPress = repeat ? null : option;
        _lastOptionPressAt = DateTime.UtcNow;
        return repeat;
    }

    private void SortMoved(object? sender, PointerEventArgs args)
    {
        if (!ReferenceEquals(_sortingPointer, args.Pointer)) return;
        if (!args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) { ClearSorting(); return; }
        var position = args.GetPosition(this);
        var delta = position - _sortingStart;
        if (!_isSorting && Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4) return;
        if (!_isSorting && _sortingLevel == SortLevel.Options && Model is { } model)
            // 拖动选项行时自动收起子选项树，插入线只按选项行计算，避免展开的子节点占位。
            model.IsOptionSorting = true;
        _isSorting = true;
        UpdateSortPreview(position);
        args.Handled = true;
    }

    // 预览与提交共用插入槽位；这里只处理位置，松开前不修改草稿集合。
    private bool TryGetSortSlot(Point position, out int slot, out double edge)
    {
        slot = -1; edge = 0;
        if (!_isSorting || _sortingList == null || _sortingScroll == null || Model?.CanEdit != true
            || this.TranslatePoint(position, _sortingScroll) is not { } inViewport
            || !new Rect(_sortingScroll.Bounds.Size).Contains(inViewport)
            || this.TranslatePoint(position, _sortingList) is not { } inList
            || inList.X < 0 || inList.X > _sortingList.Bounds.Width
            // 子选项只能在所属选项的子节点区间内排序，越出即视为无效落点。
            || (_sortingLevel == SortLevel.SubOptions && (inList.Y < 0 || inList.Y > _sortingList.Bounds.Height))) return false;
        for (var index = 0; index < _sortingList.ItemCount; index++)
        {
            if (SortRowOf(_sortingList.ContainerFromIndex(index)) is not { } row
                || row.TranslatePoint(default, _sortingList) is not { } top) continue;
            var before = inList.Y < top.Y + row.Bounds.Height / 2;
            if (row.TranslatePoint(new Point(0, before ? 0 : row.Bounds.Height), CreationSortLayer) is not { } boundary) continue;
            slot = before ? index : index + 1; edge = boundary.Y;
            if (before) break;
        }
        return slot >= 0;
    }

    /// <summary>取容器内代表该行的 <c>creation-tree-row</c>；选项容器的展开子节点不计入行高。</summary>
    private static Control? SortRowOf(Control? container) => container == null ? null
        : container.GetVisualDescendants().OfType<Border>().FirstOrDefault(border =>
            border.Classes.Contains("creation-tree-row") && ReferenceEquals(border.DataContext, container.DataContext))
          ?? container;

    private void UpdateSortPreview(Point position)
    {
        RestoreSortingSources();
        if (_sortingList == null) return;
        foreach (var container in _sortingList.GetRealizedContainers())
        {
            if (!ReferenceEquals(container.DataContext, _sortingItem)) continue;
            _sortingSources.Add((container, container.Opacity)); container.Opacity *= 0.35;
        }
        if (!TryGetSortSlot(position, out _, out var edge)
            || _sortingScroll?.TranslatePoint(default, CreationSortLayer) is not { } viewport
            || _sortingList.TranslatePoint(default, CreationSortLayer) is not { } origin)
        { CreationSortMarker.IsVisible = false; return; }
        CreationSortMarker.Width = Math.Max(1, Math.Min(_sortingList.Bounds.Width, _sortingScroll.Bounds.Width) - 8);
        Canvas.SetLeft(CreationSortMarker, origin.X + 4);
        Canvas.SetTop(CreationSortMarker, Math.Clamp(edge, viewport.Y + 2,
            Math.Max(viewport.Y + 2, viewport.Y + _sortingScroll.Bounds.Height - 3)));
        CreationSortMarker.IsVisible = true;
    }

    private void SortReleased(object? sender, PointerReleasedEventArgs args)
    {
        if (!ReferenceEquals(_sortingPointer, args.Pointer) || args.InitialPressMouseButton != MouseButton.Left) return;
        var valid = TryGetSortSlot(args.GetPosition(this), out var slot, out _);
        var item = _sortingItem; var parent = _sortingParent; var level = _sortingLevel; var model = Model;
        ClearSorting();
        if (valid && model != null)
        {
            if (item is ModCreationOptionViewModel option && level == SortLevel.Options) model.MoveOption(option, slot);
            else if (item is ModCreationSubOptionViewModel sub && parent != null && level == SortLevel.SubOptions)
                model.MoveSubOption(parent, sub, slot);
        }
        args.Handled = true;
    }

    private void SortWheelChanged(object? sender, PointerWheelEventArgs args)
    {
        if (_sortingPointer == null || _sortingScroll == null) return;
        args.Handled = true;
        var position = args.GetPosition(this);
        if (this.TranslatePoint(position, _sortingScroll) is not { } point
            || !new Rect(_sortingScroll.Bounds.Size).Contains(point)) return;
        _sortingScroll.SetCurrentValue(ScrollViewer.OffsetProperty,
            _sortingScroll.Offset - new Vector(0, args.Delta.Y * Math.Max(16, _sortingScroll.SmallChange.Height) * 3));
        var pointer = _sortingPointer;
        Dispatcher.UIThread.Post(() =>
        { if (_isSorting && ReferenceEquals(_sortingPointer, pointer)) UpdateSortPreview(position); }, DispatcherPriority.Loaded);
    }

    private void RestoreSortingSources()
    {
        foreach (var (control, opacity) in _sortingSources) control.Opacity = opacity;
        _sortingSources.Clear();
    }

    private void ClearSorting()
    {
        var pointer = _sortingPointer;
        _sortingPointer = null; _sortingItem = null; _sortingParent = null; _sortingList = null; _sortingScroll = null;
        _sortingLevel = SortLevel.None; _isSorting = false;
        CreationSortMarker.IsVisible = false;
        RestoreSortingSources();
        if (Model is { IsOptionSorting: true } model) model.IsOptionSorting = false;
        if (ReferenceEquals(pointer?.Captured, this)) pointer.Capture(null);
    }
}
