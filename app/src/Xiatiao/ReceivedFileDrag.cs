// SPDX-License-Identifier: MIT
using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Winawdl.Xiatiao;

/// <summary>File tiles use native OLE copy; blank-space drags remain marquee selection.</summary>
internal sealed class ReceivedFileDrag
{
    internal const string SourceFormat = "AirdropForWindows.ReceivedFileDrag";
    private readonly ListBox _list;
    private readonly Action<Exception> _error;
    private readonly Action _succeeded;
    private ReceivedItem? _pressed;
    private ListBoxItem? _capture;
    private Point _origin;
    private bool _deferSelection;

    internal ReceivedFileDrag(ListBox list, Action<Exception> error, Action succeeded)
    {
        _list = list; _error = error; _succeeded = succeeded;
        list.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is not DependencyObject source || !Begin(source, e.GetPosition(list), Keyboard.Modifiers, e.ClickCount))
                return;
            e.Handled = true;
            // Suppressing the ListBox's default down also suppresses its capture.
            // Keep a fast drag alive when the pointer leaves the window in one move.
            if (ItemsControl.ContainerFromElement(list, source) is ListBoxItem tile)
            {
                tile.Focus();
                if (Mouse.Capture(tile, CaptureMode.SubTree)) _capture = tile;
            }
        };
        list.PreviewMouseMove += Move;
        list.PreviewMouseLeftButtonUp += (_, e) => { if (EndClick()) e.Handled = true; };
        list.Unloaded += (_, _) => Reset();
        list.LostMouseCapture += (_, _) => Reset();
    }

    internal bool Begin(DependencyObject source, Point point, ModifierKeys modifiers, int clickCount)
    {
        Reset();
        if (LivePhotoPreview.IsPlayButton(source) || !_list.IsEnabled || clickCount != 1 ||
            ItemsControl.ContainerFromElement(_list, source) is not ListBoxItem { Content: ReceivedItem item } tile) return false;
        _origin = point; _pressed = item;
        // Defer normal collapse until release so a selected group can be dragged intact.
        _deferSelection = tile.IsSelected && modifiers is ModifierKeys.None or ModifierKeys.Alt;
        return _deferSelection;
    }

    internal DataObject? TakePayload(Point point, bool leftPressed, bool stillOnly = false)
    {
        if (!leftPressed || !_list.IsEnabled) { Reset(); return null; }
        if (_pressed is null ||
            (Math.Abs(point.X - _origin.X) < SystemParameters.MinimumHorizontalDragDistance &&
             Math.Abs(point.Y - _origin.Y) < SystemParameters.MinimumVerticalDragDistance)) return null;
        var pressed = _pressed; Reset();
        if (!_list.SelectedItems.Contains(pressed)) return null;
        return BuildPayload(_list.SelectedItems.Cast<ReceivedItem>(), stillOnly);
    }

    internal static DataObject? BuildPayload(IEnumerable<ReceivedItem> selected, bool stillOnly)
    {
        var paths = LivePhotos.Expand(selected, stillOnly)
            .Select(FileIdentity.VerifiedPath).ToArray();
        if (paths.Length == 0) return null;
        var files = new StringCollection(); files.AddRange(paths);
        var data = new DataObject(); data.SetFileDropList(files);
        data.SetData(SourceFormat, true);
        return data;
    }

    internal bool EndClick()
    {
        var pressed = _pressed; var collapse = _deferSelection; Reset();
        if (!collapse || pressed is null || !_list.IsEnabled || !_list.Items.Contains(pressed)) return false;
        _list.UnselectAll(); _list.SelectedItems.Add(pressed); return true;
    }

    private void Move(object sender, MouseEventArgs e)
    {
        try
        {
            var data = TakePayload(e.GetPosition(_list), e.LeftButton == MouseButtonState.Pressed,
                (Keyboard.Modifiers & ModifierKeys.Alt) != 0);
            if (data is null) return;
            e.Handled = true;
            if (_list.IsMouseCaptured) _list.ReleaseMouseCapture();
            // No Move effect: recipients may copy/upload the files, but originals stay in the shelf.
            if (DragDrop.DoDragDrop(_list, data, DragDropEffects.Copy) == DragDropEffects.Copy) _succeeded();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or
            ArgumentException or NotSupportedException or System.Security.SecurityException)
        { Reset(); e.Handled = true; _error(error); }
    }

    private void Reset()
    {
        var captured = _capture;
        _capture = null;
        _pressed = null;
        _deferSelection = false;
        if (captured?.IsMouseCaptured == true) captured.ReleaseMouseCapture();
    }
}
