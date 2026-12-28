// SPDX-License-Identifier: MIT
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Winawdl.Xiatiao;

public partial class InvitationWindow : Window
{
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetStyle(nint handle, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetStyle(nint handle, int index, nint value);
    private const int ExtendedStyle = -20, NoActivate = 0x08000000;
    private bool _dismissed, _closed, _dragging;
    private IReadOnlyList<ReceivedItem>? _files;
    private Action? _open;
    private Point? _down;
    internal Button Accept => Strip.Accept;
    internal Button Decline => Strip.Decline;
    private InvitationWindow()
    {
        InitializeComponent();
        var logo = Path.Combine(AppContext.BaseDirectory, "assets", "xiatiao-airdrop.png");
        if (File.Exists(logo)) Mark.Source = new BitmapImage(new Uri(logo));
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(1, area.Width - 24));
        Left = area.Right - Width - 12;
        Top = Math.Max(area.Top, area.Bottom - 180);
        SizeChanged += (_, _) => Top = Math.Max(area.Top, area.Bottom - ActualHeight - 12);
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            SetStyle(hwnd, ExtendedStyle, GetStyle(hwnd, ExtendedStyle) | NoActivate);
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        Closed += (_, _) => _closed = true;
    }

    internal InvitationWindow(TransferItem offer) : this()
    {
        DataContext = offer;
        Strip.Compact();
        Strip.Present(offer);
        Closed += (_, _) =>
        {
            Strip.Present(null);
            if (!_dismissed && offer.AwaitingDecision) offer.DeclineCommand?.Execute(null);
        };
    }

    internal InvitationWindow(IReadOnlyList<ReceivedItem> files, Action open) : this()
    {
        _files = files;
        _open = open;
        ReceiptPanel.Visibility = Visibility.Visible;
        ReceiptTitle.Text = files.Count == 1 ? L.F("收到 {0}", files[0].FileName) : L.F("收到 {0} 项", files.Count);
        ReceiptDetail.Text = L.F("来自{0}，可以从这里直接拖走", files[0].SenderName ?? L.T("附近设备"));
        foreach (var file in files.Take(3))
        {
            var slot = new Border { Width = 64, Height = 56, Margin = new Thickness(0, 0, 6, 0),
                CornerRadius = new CornerRadius(4), ToolTip = file.FileName,
                Child = new TextBlock { Text = file.Kind, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center } };
            slot.SetResourceReference(Border.BackgroundProperty, "ControlBgBrush");
            Thumbnails.Children.Add(slot);
            if (file.CanPreview && !string.IsNullOrEmpty(file.Identity)) Load(slot, file);
        }
        var expiry = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        expiry.Tick += (_, _) => { if (!IsMouseOver && !_dragging) Dismiss(); };
        MouseEnter += (_, _) => expiry.Stop();
        MouseLeave += (_, _) => { if (!_closed) expiry.Start(); };
        Loaded += (_, _) => expiry.Start();
        Closed += (_, _) => expiry.Stop();
    }

    private async void Load(Border slot, ReceivedItem item)
    {
        var ui = Dispatcher;
        var image = item.Thumbnail ?? await Task.Run(() => ReceivedItem.Decode(item.FullPath, item.Identity, 144)).ConfigureAwait(false);
        if (image is null || ui.HasShutdownStarted) return;
        _ = ui.BeginInvoke(new Action(() =>
        {
            if (_closed) return;
            slot.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
            slot.Child = null;
        }));
    }

    private void BeginDrag(object sender, MouseButtonEventArgs e) => _down = e.GetPosition(Thumbnails);
    private void DragReceipt(object sender, MouseEventArgs e)
    {
        if (_files is null || !_down.HasValue || _dragging || e.LeftButton != MouseButtonState.Pressed) return;
        var distance = e.GetPosition(Thumbnails) - _down.Value;
        if (Math.Abs(distance.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(distance.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _down = null;
        _dragging = true;
        try
        {
            var data = ReceivedFileDrag.BuildPayload(_files, Keyboard.Modifiers.HasFlag(ModifierKeys.Alt));
            if (data != null) DragDrop.DoDragDrop(Thumbnails, data, DragDropEffects.Copy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or InvalidOperationException)
        { ReceiptDetail.Text = L.T("文件已变化，请在主窗口查看。"); }
        finally { _dragging = false; }
    }
    private void OpenClicked(object sender, RoutedEventArgs e) { Dismiss(); _open?.Invoke(); }
    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
    internal void Dismiss()
    {
        if (_closed) return;
        _dismissed = true;
        Close();
    }
}
