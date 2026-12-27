// SPDX-License-Identifier: MIT
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Winawdl.Xiatiao;

public sealed class ReceivedListBox : ListBox
{
    internal void SelectBatch(HashSet<object> items)
    {
        if (SelectedItems.Count != items.Count || !items.SetEquals(SelectedItems.Cast<object>()))
            SetSelectedItems(items);
    }
}

// Uniform tiles, pixel scrolling. The same geometry drives layout, reveal and
// hit testing, so a marquee also includes rows no longer on the screen.
public sealed class ShelfPanel : VirtualizingPanel, IScrollInfo
{
    private Size _cell, _viewport, _extent;
    private Thickness _margin;
    private int _columns = 1;
    private double _offset;
    private readonly ThumbnailQueue _thumbnails;
    internal IEnumerable<ReceivedItem> Realized => InternalChildren.OfType<ListBoxItem>()
        .Select(tile => tile.Content).OfType<ReceivedItem>();

    public ShelfPanel()
    {
        _thumbnails = new(Dispatcher);
        IsVisibleChanged += (_, _) => UpdateThumbnails();
        Unloaded += (_, _) => _thumbnails.Update([]);
    }

    private void UpdateThumbnails() => _thumbnails.Update(IsVisible ? Realized : []);

    internal void RefreshVisible()
    {
        foreach (var row in Realized) row.RefreshAvailability();
    }

    protected override Size MeasureOverride(Size available)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        if (owner is null) return default;
        int count = owner.Items.Count;
        double width = double.IsFinite(available.Width) ? available.Width : 860;
        double height = double.IsFinite(available.Height) ? available.Height : 900;
        if (count == 0 || width <= 0 || height <= 0)
        {
            Trim(0, 0);
            SetMetrics(new Size(width, height), 0);
            return _viewport;
        }
        if (_cell.IsEmpty || _cell.Width == 0 || _cell.Height == 0)
        {
            // Use the actual styled tile (including margins) for this DPI.
            Generate(0, 1, new Size(double.PositiveInfinity, double.PositiveInfinity));
            var first = (FrameworkElement)InternalChildren[0];
            _cell = first.DesiredSize;
            _margin = first.Margin;
            if (_cell.Width <= 0 || _cell.Height <= 0) return default;
        }
        int columns = Math.Max(1, (int)(width / _cell.Width));
        if (columns != _columns)
        {
            int first = (int)(_offset / _cell.Height) * _columns;
            _offset = (first / columns) * _cell.Height + _offset % _cell.Height;
            _columns = columns;
        }
        SetMetrics(new Size(width, height), Math.Ceiling((double)count / _columns) * _cell.Height);
        // One row of overscan on each side keeps keyboard and wheel navigation smooth.
        int start = Math.Max(0, (int)(_offset / _cell.Height) - 1) * _columns;
        int end = Math.Min(count, ((int)Math.Ceiling((_offset + height) / _cell.Height) + 1) * _columns);
        Trim(start, end);
        Generate(start, end, _cell);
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
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            var index = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            var point = new Point(index % _columns * _cell.Width, index / _columns * _cell.Height - _offset);
            InternalChildren[i].Arrange(new Rect(point, _cell));
        }
        UpdateThumbnails();
        return size;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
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
        if (_cell.Width <= 0 || _cell.Height <= 0 || contentBounds.IsEmpty) yield break;
        var origin = TranslatePoint(default, list);
        contentBounds.Offset(-origin.X, -origin.Y);
        int start = Math.Max(0, (int)Math.Floor(contentBounds.Top / _cell.Height)) * _columns;
        int end = Math.Min(list.Items.Count, (int)Math.Ceiling(contentBounds.Bottom / _cell.Height) * _columns);
        for (int i = start; i < end; ++i)
        {
            var bounds = new Rect((i % _columns) * _cell.Width + _margin.Left, (i / _columns) * _cell.Height + _margin.Top,
                _cell.Width - _margin.Left - _margin.Right, _cell.Height - _margin.Top - _margin.Bottom);
            var overlap = Rect.Intersect(bounds, contentBounds);
            if (overlap.Width > 0 && overlap.Height > 0) yield return list.Items[i];
        }
    }

    protected override void BringIndexIntoView(int index)
    {
        if (index < 0 || _cell.Height <= 0) return;
        double top = index / _columns * _cell.Height;
        if (top < _offset) SetVerticalOffset(top);
        else if (top + _cell.Height > _offset + ViewportHeight)
            SetVerticalOffset(Math.Max(0, top + _cell.Height - ViewportHeight));
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (visual == this || !IsAncestorOf(visual) || rectangle.IsEmpty) return Rect.Empty;
        var rect = visual.TransformToAncestor(this).TransformBounds(rectangle);
        double old = _offset;
        if (rect.Top < 0) SetVerticalOffset(old + rect.Top);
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
