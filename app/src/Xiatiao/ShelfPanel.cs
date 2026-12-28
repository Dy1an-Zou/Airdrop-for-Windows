// SPDX-License-Identifier: MIT
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Winawdl.Xiatiao;

public sealed class ReceivedListBox : ListBox
{
    public static readonly DependencyProperty ViewIndexProperty =
        DependencyProperty.Register(nameof(ViewIndex), typeof(int), typeof(ReceivedListBox), new FrameworkPropertyMetadata(1));
    public int ViewIndex { get => (int)GetValue(ViewIndexProperty); internal set => SetValue(ViewIndexProperty, value); }
    internal GalleryHeaders? Headers { get; set; }

    internal void SelectBatch(HashSet<object> items)
    {
        if (SelectedItems.Count != items.Count || !items.SetEquals(SelectedItems.Cast<object>()))
            SetSelectedItems(items);
    }
}

// One shared layout drives scrolling, recycling, keyboard reveal and marquee hits.
public sealed class ShelfPanel : VirtualizingPanel, IScrollInfo
{
    private GalleryLayout? _layout;
    private Size _viewport, _extent;
    private double _offset;
    private DateTime _today = DateTime.Today;
    private readonly ThumbnailQueue _thumbnails;
    internal IEnumerable<ReceivedItem> Realized => InternalChildren.OfType<ListBoxItem>()
        .Select(tile => tile.Content).OfType<ReceivedItem>();

    public ShelfPanel()
    {
        _thumbnails = new(Dispatcher);
        IsVisibleChanged += (_, _) => UpdateThumbnails();
        Unloaded += (_, _) => _thumbnails.Update([]);
    }

    private void UpdateThumbnails()
    {
        int width = _layout?.View switch { 0 => 184, 2 => 58, 3 => 24, _ => 100 };
        int pixels = (int)Math.Ceiling(width * VisualTreeHelper.GetDpi(this).DpiScaleX);
        _thumbnails.Update(IsVisible ? Realized : [], Math.Clamp(pixels, 48, 512));
    }

    internal void RefreshVisible()
    {
        var today = DateTime.Today;
        bool newDay = _today != today;
        _today = today;
        if (newDay && ItemsControl.GetItemsOwner(this) is ReceivedListBox list)
        {
            list.Headers?.Children.Clear();
            InvalidateArrange();
        }
        foreach (var row in Realized)
        {
            row.RefreshAvailability();
            if (newDay) row.RefreshLanguage();
        }
    }

    protected override Size MeasureOverride(Size available)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        if (owner is null) return default;
        int count = owner.Items.Count;
        double width = double.IsFinite(available.Width) ? available.Width : 860;
        double height = double.IsFinite(available.Height) ? available.Height : 900;
        int view = (owner as ReceivedListBox)?.ViewIndex ?? 1;
        if (_layout is null || _layout.Width != width || _layout.View != view)
        {
            var previous = _layout;
            _layout = new GalleryLayout(owner.Items, view, width);
            if (count > 0 && previous != null && _offset > 0)
            {
                // Keep the leading visible file in place on a resize or zoom.
                var first = Math.Min(count - 1, previous.Range(_offset + previous.Pinned, _offset + height).First);
                _offset = _layout.Bounds(first).Top - _layout.Pinned;
            }
        }
        SetMetrics(new Size(width, height), _layout.Height);
        var (start, end) = _layout.Range(_offset, _offset + height, overscan: true);
        Trim(start, end);
        if (start < end) Generate(start, end, _layout.Cell);
        return _viewport;
    }

    private void SetMetrics(Size viewport, double height)
    {
        var extent = new Size(viewport.Width, height);
        var offset = Math.Clamp(_offset, 0, Math.Max(0, height - viewport.Height));
        if (_viewport == viewport && _extent == extent && _offset == offset) return;
        (_viewport, _extent, _offset) = (viewport, extent, offset);
        ScrollOwner?.InvalidateScrollInfo();
    }

    private void Trim(int start, int end)
    {
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        for (int i = children.Count - 1; i >= 0; i--)
        {
            var pos = new GeneratorPosition(i, 0);
            var index = generator.IndexFromGeneratorPosition(pos);
            if (index >= start && index < end) continue;
            if (generator is IRecyclingItemContainerGenerator recycling) recycling.Recycle(pos, 1);
            else generator.Remove(pos, 1);
            RemoveInternalChildRange(i, 1);
        }
    }

    private void Generate(int first, int end, Size cell)
    {
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        var position = generator.GeneratorPositionFromIndex(first);
        int next = position.Offset == 0 ? position.Index : position.Index + 1;
        using var scope = generator.StartAt(position, GeneratorDirection.Forward, true);
        for (int i = first; i < end; ++i, ++next)
        {
            var child = (UIElement)generator.GenerateNext(out var created);
            if (created || next >= children.Count || children[next] != child)
            {
                if (next == children.Count) AddInternalChild(child);
                else InsertInternalChild(next, child);
                generator.PrepareItemContainer(child);
                if (child is ListBoxItem { Content: ReceivedItem row }) row.RefreshAvailability();
            }
            child.Measure(cell);
        }
    }

    protected override Size ArrangeOverride(Size size)
    {
        if (_layout is null) return size;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            var index = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (index < 0) continue;
            var rect = _layout.Bounds(index);
            rect.Offset(0, -_offset);
            InternalChildren[i].Arrange(rect);
        }
        if (ItemsControl.GetItemsOwner(this) is ReceivedListBox list)
            list.Headers?.Display(list, _layout, _offset, size.Height);
        UpdateThumbnails();
        return size;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        _layout = null;
        base.OnItemsChanged(sender, args);
        if (args.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Move)
        {
            int first = (args.Action == NotifyCollectionChangedAction.Move ? args.OldPosition : args.Position).Index;
            if (first >= 0 && args.ItemUICount > 0) RemoveInternalChildRange(first, args.ItemUICount);
        }
        InvalidateMeasure();
    }

    internal IEnumerable<object> Intersecting(ListBox list, Rect contentBounds)
    {
        if (_layout is null || contentBounds.IsEmpty) yield break;
        var origin = TranslatePoint(default, list);
        contentBounds.Offset(-origin.X, -origin.Y);
        var (start, end) = _layout.Range(contentBounds.Top, contentBounds.Bottom);
        for (int i = start; i < end; ++i)
        {
            var overlap = Rect.Intersect(_layout.Bounds(i), contentBounds);
            if (overlap.Width > 0 && overlap.Height > 0) yield return list.Items[i];
        }
    }

    protected override void BringIndexIntoView(int index)
    {
        if (index < 0 || _layout is null) return;
        var rect = _layout.Bounds(index);
        if (rect.Top < _offset + _layout.Pinned) SetVerticalOffset(rect.Top - _layout.Pinned);
        else if (rect.Bottom > _offset + ViewportHeight)
            SetVerticalOffset(Math.Max(0, rect.Bottom - ViewportHeight));
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (visual == this || !IsAncestorOf(visual) || rectangle.IsEmpty) return Rect.Empty;
        var rect = visual.TransformToAncestor(this).TransformBounds(rectangle);
        double old = _offset;
        var pinned = _layout?.Pinned ?? 0;
        if (rect.Top < pinned) SetVerticalOffset(old + rect.Top - pinned);
        else if (rect.Bottom > ViewportHeight) SetVerticalOffset(old + rect.Bottom - ViewportHeight);
        rect.Offset(0, old - _offset);
        return Rect.Intersect(rect, new Rect(_viewport));
    }

    public ScrollViewer? ScrollOwner { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public double ExtentWidth => _extent.Width;
    public double ExtentHeight => _extent.Height;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => 0;
    public double VerticalOffset => _offset;
    public void SetVerticalOffset(double value)
    {
        double next = Math.Clamp(value, 0, Math.Max(0, ExtentHeight - ViewportHeight));
        if (!double.IsFinite(next) || next == _offset) return;
        _offset = next;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }
    public void LineUp() => SetVerticalOffset(_offset - 16);
    public void LineDown() => SetVerticalOffset(_offset + 16);
    public void PageUp() => SetVerticalOffset(_offset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(_offset + ViewportHeight);
    private double Wheel => SystemParameters.WheelScrollLines < 0 ? ViewportHeight : SystemParameters.WheelScrollLines * 16;
    public void MouseWheelUp() => SetVerticalOffset(_offset - Wheel);
    public void MouseWheelDown() => SetVerticalOffset(_offset + Wheel);
    public void SetHorizontalOffset(double offset) { }
    public void LineLeft() { }
    public void LineRight() { }
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
}
