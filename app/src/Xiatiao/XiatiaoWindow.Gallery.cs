// SPDX-License-Identifier: MIT
using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;

namespace Winawdl.Xiatiao;

public partial class XiatiaoWindow
{
    private ListCollectionView _gallery = null!;
    private (Point Origin, GalleryBatch Group)? _batchPress;
    internal int GalleryViewIndex => FileList.ViewIndex;
    internal string GallerySortKey { get; private set; } = "time";
    internal bool GalleryDescending { get; private set; } = true;
    internal event Action? GalleryChanged;

    internal void InitializeGallery(int view = 1, string sort = "time", bool descending = true)
    {
        GallerySortKey = sort is "name" or "from" or "size" ? sort : "time";
        GalleryDescending = descending;
        // Filtering and list sorting must not change the stored history or other consumers.
        _gallery = new ListCollectionView(_model.Files);
        FileList.ItemsSource = _gallery;
        FileList.Headers = GalleryHeadings;
        ((INotifyCollectionChanged)FileList.Items).CollectionChanged += GalleryItemsChanged;
        _model.PropertyChanged += GalleryModelChanged;
        Closed += (_, _) => _model.PropertyChanged -= GalleryModelChanged;
        PreviewKeyDown += GalleryShortcut;
        ApplyGalleryView(Math.Clamp(view, 0, 3));
        ShowSelectionSummary();
    }

    private void GalleryModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppController.SaveFolder) && !_fileOperationBusy && FileList.Items.Count == 0)
            ShowSelectionSummary();
    }

    private void GalleryItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_fileOperationBusy) ShowSelectionSummary();
    }

    internal void SetGalleryFilter(Predicate<ReceivedItem>? filter)
    {
        FileMarqueeSelection.Cancel(FileList);
        FileList.UnselectAll();
        _gallery.Filter = filter is null ? null : row => filter((ReceivedItem)row);
        FileMarqueeSelection.FindChild<ShelfPanel>(FileList)?.SetVerticalOffset(0);
        ShowSelectionSummary();
    }

    internal void SetGalleryView(int view)
    {
        if (view is < 0 or > 3 || view == GalleryViewIndex) return;
        ApplyGalleryView(view);
        GalleryChanged?.Invoke();
    }

    private void ApplyGalleryView(int view)
    {
        FileMarqueeSelection.Cancel(FileList);
        FileList.ViewIndex = view;
        GalleryColumns.Visibility = view == 3 ? Visibility.Visible : Visibility.Collapsed;
        FileList.ItemTemplate = (DataTemplate)FindResource(view == 3 ? "GalleryRow" : "GalleryTile");
        ApplyGallerySort();
        FileMarqueeSelection.FindChild<ShelfPanel>(FileList)?.InvalidateMeasure();
    }

    private void GalleryShortcut(object sender, KeyEventArgs e)
    {
        if (IsSettingsOpen || IsSendPanelOpen || Keyboard.Modifiers != ModifierKeys.Control || e.OriginalSource is TextBoxBase) return;
        int view = e.Key switch
        {
            Key.D1 or Key.NumPad1 => 0,
            Key.D2 or Key.NumPad2 => 1,
            Key.D3 or Key.NumPad3 => 2,
            Key.D4 or Key.NumPad4 => 3,
            _ => -1
        };
        if (view >= 0) { SetGalleryView(view); e.Handled = true; }
    }

    private void GalleryWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            SetGalleryView(GalleryViewIndex - Math.Sign(e.Delta));
            e.Handled = true;
        }
        else if (GalleryHeadings.IsMouseOver && FileMarqueeSelection.FindChild<ShelfPanel>(FileList) is { } panel)
        {
            if (e.Delta < 0) panel.MouseWheelDown(); else panel.MouseWheelUp();
            e.Handled = true;
        }
    }

    private void GallerySortClicked(object sender, RoutedEventArgs e)
    {
        var key = ((Button)sender).Tag as string ?? "time";
        GalleryDescending = key == GallerySortKey ? !GalleryDescending : key is "time" or "size";
        GallerySortKey = key;
        ApplyGallerySort();
        GalleryChanged?.Invoke();
    }

    private void RefreshGalleryColumns()
    {
        foreach (var button in GalleryColumns.Children.OfType<Button>())
        {
            bool selected = Equals(button.Tag, GallerySortKey);
            button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            button.SetResourceReference(ForegroundProperty, selected ? "TextPrimaryBrush" : "TextSecondaryBrush");
            button.Content = L.T(button.Tag switch { "name" => "名称", "from" => "来自", "size" => "大小", _ => "时间" })
                + (selected ? (GalleryDescending ? " ↓" : " ↑") : "");
        }
    }

    private void ApplyGallerySort()
    {
        RefreshGalleryColumns();
        IComparer? sorter = GalleryViewIndex == 3 ? new GalleryComparer(GallerySortKey, GalleryDescending) : null;
        if (_gallery.CustomSort is null && sorter is null) return;
        var selectedRows = FileList.SelectedItems.Cast<object>().ToHashSet();
        _gallery.CustomSort = sorter;
        if (selectedRows.Count > 0) FileList.SelectBatch(selectedRows);
    }

    internal void RefreshGalleryLanguage()
    {
        GalleryHeadings.Children.Clear();
        FileMarqueeSelection.FindChild<ShelfPanel>(FileList)?.InvalidateArrange();
        RefreshFileSummary();
        RefreshGalleryColumns();
    }

    private sealed class GalleryComparer(string key, bool descending) : IComparer
    {
        public int Compare(object? x, object? y)
        {
            var a = (ReceivedItem)x!;
            var b = (ReceivedItem)y!;
            if (descending) (a, b) = (b, a);
            return key switch
            {
                "name" => StringComparer.CurrentCultureIgnoreCase.Compare(a.FileName, b.FileName),
                "from" => StringComparer.CurrentCultureIgnoreCase.Compare(a.SenderName, b.SenderName),
                "size" => (a.Bytes + (a.LiveVideo?.Bytes ?? 0)).CompareTo(b.Bytes + (b.LiveVideo?.Bytes ?? 0)),
                _ => a.ReceivedAt.CompareTo(b.ReceivedAt)
            };
        }
    }

    private ReceivedItem[] SelectGalleryBatch(object sender)
    {
        if (_fileOperationBusy || sender is not Button { DataContext: GalleryBatch group } ||
            group.First + group.Count > FileList.Items.Count || FileList.Items[group.First] != group.Seed)
            return [];
        var rows = Enumerable.Range(group.First, group.Count).Select(i => (ReceivedItem)FileList.Items[i]).ToArray();
        FileList.SelectBatch(rows.Cast<object>().ToHashSet());
        return rows;
    }

    private void GalleryBatchClicked(object sender, RoutedEventArgs e)
    {
        _batchPress = null;
        FileList.Focus();
        SelectGalleryBatch(sender);
    }

    private void GalleryBatchPressed(object sender, MouseButtonEventArgs e) =>
        _batchPress = !_fileOperationBusy && sender is Button { DataContext: GalleryBatch group }
            ? (e.GetPosition(FileList), group) : null;

    private void GalleryBatchMove(object sender, MouseEventArgs e)
    {
        if (_batchPress is not { } press || sender is not Button { IsMouseCaptured: true } button ||
            e.LeftButton != MouseButtonState.Pressed || LivePhotoPreview.Holding(press.Origin, e.GetPosition(FileList), true)) return;
        _batchPress = null;
        button.ReleaseMouseCapture();
        e.Handled = true;
        if (!ReferenceEquals(button.DataContext, press.Group)) return;
        var rows = SelectGalleryBatch(sender);
        FileAction(() =>
        {
            var data = ReceivedFileDrag.BuildPayload(rows, Keyboard.Modifiers.HasFlag(ModifierKeys.Alt));
            if (data != null) DragDrop.DoDragDrop(FileList, data, DragDropEffects.Copy);
        });
    }
}
