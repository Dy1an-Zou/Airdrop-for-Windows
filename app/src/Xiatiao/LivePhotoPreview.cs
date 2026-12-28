// SPDX-License-Identifier: MIT
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Winawdl.Xiatiao;

// MediaPlayer reopens the path. Keep both originals locked until the player closes.
internal sealed class LivePhotoSource : IDisposable
{
    internal const string Unavailable = "此视频无法预览，照片和视频原件仍保留。";
    private readonly FileStream _photo, _movie;
    internal Uri MovieUri { get; }

    internal LivePhotoSource(ReceivedItem still)
    {
        if (still.LiveVideo is not { } movie ||
            !Path.GetExtension(movie.FullPath).Equals(".mov", StringComparison.OrdinalIgnoreCase) ||
            Path.GetExtension(still.FullPath).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".heic" or ".heif"))
            throw new IOException(Unavailable);
        var photo = LocalPath(still.FullPath);
        var video = LocalPath(movie.FullPath);
        if (!string.Equals(Path.GetDirectoryName(photo), Path.GetDirectoryName(video), StringComparison.OrdinalIgnoreCase))
            throw new IOException(Unavailable);
        MovieUri = new Uri(video, UriKind.Absolute);
        if (!MovieUri.IsFile || MovieUri.IsUnc || !MovieUri.LocalPath.Equals(video, StringComparison.OrdinalIgnoreCase))
            throw new IOException(Unavailable);
        _photo = FileIdentity.Open(photo, still.Identity);
        try
        {
            _movie = FileIdentity.Open(video, movie.Identity);
            // Do not submit a renamed playlist or shortcut to the Windows player.
            Span<byte> header = stackalloc byte[12];
            if (_movie.Read(header) != header.Length || !header[4..8].SequenceEqual("ftyp"u8))
                throw new IOException(Unavailable);
        }
        catch { _movie?.Dispose(); _photo.Dispose(); throw; }
    }

    internal static string LocalPath(string path)
    {
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(2).Contains(':') || new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException(Unavailable);
        var full = Path.GetFullPath(path);
        for (var dir = Path.GetDirectoryName(full); dir is not null; dir = Path.GetDirectoryName(dir))
            if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) throw new IOException(Unavailable);
        return full;
    }

    public void Dispose() { _movie.Dispose(); _photo.Dispose(); }
}

/// <summary>One explicit preview at a time. Selection and drag retain mouse capture.</summary>
public sealed class LivePhotoPreview : Grid
{
    public static readonly DependencyProperty IsPlayingProperty =
        DependencyProperty.Register(nameof(IsPlaying), typeof(bool), typeof(LivePhotoPreview));
    public bool IsPlaying { get => (bool)GetValue(IsPlayingProperty); private set => SetValue(IsPlayingProperty, value); }

    private static LivePhotoPreview? _active;
    private Window? _window;
    private ListBoxItem? _tile;
    private Point? _press;
    private DispatcherTimer? _timer;
    private MediaPlayer? _player;
    private LivePhotoSource? _source;
    private Image? _screen;

    public LivePhotoPreview()
    {
        // A press on a selected tile is already handled by ReceivedFileDrag.
        AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(Down), true);
        AddHandler(Button.ClickEvent, new RoutedEventHandler(Toggle));
        Unloaded += Cancel;
        DataContextChanged += (_, _) => Stop();
        IsVisibleChanged += (_, _) => { if (!IsVisible) Stop(); };
        IsEnabledChanged += (_, _) => { if (!IsEnabled) Stop(); };
    }

    private static T? Ancestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null && node is not T)
            node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        return node as T;
    }

    internal static bool IsPlayButton(DependencyObject source) => Ancestor<Button>(source)?.Parent is LivePhotoPreview;

    internal static bool Holding(Point origin, Point now, bool pressed) => pressed &&
        Math.Abs(now.X - origin.X) < SystemParameters.MinimumHorizontalDragDistance &&
        Math.Abs(now.Y - origin.Y) < SystemParameters.MinimumVerticalDragDistance;

    private void Down(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.ClickCount != 1 || Keyboard.Modifiers != ModifierKeys.None ||
            e.OriginalSource is not DependencyObject source || IsPlayButton(source)) return;
        Begin(e.GetPosition(this));
    }

    private void Toggle(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_active == this) Stop();
        else Begin(null);
    }

    private void Begin(Point? press)
    {
        if (!IsVisible || !IsEnabled || DataContext is not ReceivedItem { IsLivePhoto: true } item ||
            Window.GetWindow(this) is not { IsActive: true } window || Ancestor<ListBoxItem>(this) is not { } tile) return;
        _active?.Stop();
        if (press is null && !tile.IsSelected && ItemsControl.ItemsControlFromItemContainer(tile) is ListBox list)
            list.SelectedItem = item;
        _active = this;
        _press = press;
        _tile = tile;
        _tile.Unselected += Cancel;
        _tile.LostKeyboardFocus += FocusLost;
        _window = window;
        _window.Deactivated += Cancel;
        _window.PreviewKeyDown += Key;
        _window.PreviewMouseDown += OtherPress;
        _window.PreviewMouseMove += Move;
        _window.PreviewMouseUp += Up;
        _window.MouseLeave += Leave;
        _window.PreviewMouseWheel += Cancel;
        _timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(350) };
        _timer.Tick += Tick;
        if (press.HasValue) _timer.Start();
        else Open();
    }

    private void OtherPress(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject origin || Ancestor<Button>(origin)?.Parent != this) Stop();
    }
    private void Key(object sender, KeyEventArgs e) { if (e.Key == System.Windows.Input.Key.Escape) Stop(); }
    private void FocusLost(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_tile?.IsKeyboardFocusWithin == false) Stop();
    }
    private void Leave(object sender, MouseEventArgs e) { if (_press.HasValue) Stop(); }
    private void Up(object sender, MouseButtonEventArgs e) { if (_press.HasValue && e.ChangedButton == MouseButton.Left) Stop(); }
    private void Move(object sender, MouseEventArgs e)
    {
        if (_press is Point p && !Holding(p, e.GetPosition(this), e.LeftButton == MouseButtonState.Pressed)) Stop();
    }
    private void Cancel(object? sender, EventArgs e) => Stop();
    private void Tick(object? sender, EventArgs e)
    {
        if (_timer != sender) return;
        if (_player is not null) { Failed(); return; }
        if (_press is Point p && Holding(p, Mouse.GetPosition(this), Mouse.LeftButton == MouseButtonState.Pressed)) Open();
        else Stop();
    }

    private static bool PreviewError(Exception e) => e is IOException or UnauthorizedAccessException or
        InvalidOperationException or NotSupportedException or COMException or ArgumentException or FormatException or
        System.Security.SecurityException;

    private void Open()
    {
        if (_tile?.IsSelected != true || DataContext is not ReceivedItem { IsLivePhoto: true } item) { Stop(); return; }
        try
        {
            _source = new LivePhotoSource(item);
            _player = new MediaPlayer();
            _player.MediaOpened += Opened;
            _player.MediaEnded += Ended;
            _player.MediaFailed += Error;
            _timer!.Interval = TimeSpan.FromSeconds(8);
            _timer.Start();
            _player.Open(_source.MovieUri);
        }
        catch (Exception error) when (PreviewError(error)) { Failed(error as IOException); }
    }

    private void Opened(object? sender, EventArgs e)
    {
        if (_player is not { } player || player != sender) return;
        if (_press is Point p && !Holding(p, Mouse.GetPosition(this), Mouse.LeftButton == MouseButtonState.Pressed))
        { Stop(); return; }
        try
        {
            if (!player.HasVideo || player.NaturalVideoWidth <= 0 || player.NaturalVideoHeight <= 0) { Failed(); return; }
            var drawing = new VideoDrawing { Player = player, Rect = new Rect(0, 0, player.NaturalVideoWidth, player.NaturalVideoHeight) };
            _screen = new Image { Source = new DrawingImage(drawing), Stretch = Stretch.Uniform, IsHitTestVisible = false };
            Children.Insert(0, _screen);
            IsPlaying = true;
            _timer!.Interval = TimeSpan.FromSeconds(15);
            player.Play();
        }
        catch (Exception error) when (PreviewError(error)) { Failed(); }
    }

    private void Ended(object? sender, EventArgs e) { if (sender == _player) Stop(); }
    private void Error(object? sender, ExceptionEventArgs e) { if (sender == _player) Failed(); }
    private void Failed(IOException? error = null)
    {
        var model = _window?.DataContext as AppController;
        Stop();
        model?.ReportFileError(error ?? new IOException(LivePhotoSource.Unavailable));
    }

    private void Stop()
    {
        if (_active != this) return;
        _active = null;
        _timer!.Stop();
        _timer.Tick -= Tick;
        _timer = null;
        _tile!.Unselected -= Cancel;
        _tile.LostKeyboardFocus -= FocusLost;
        _tile = null;
        _window!.Deactivated -= Cancel;
        _window.PreviewKeyDown -= Key;
        _window.PreviewMouseDown -= OtherPress;
        _window.PreviewMouseMove -= Move;
        _window.PreviewMouseUp -= Up;
        _window.MouseLeave -= Leave;
        _window.PreviewMouseWheel -= Cancel;
        _window = null;
        _press = null;
        if (_screen is not null) Children.Remove(_screen);
        _screen = null;
        IsPlaying = false;
        if (_player is { } player)
        {
            _player = null;
            player.MediaOpened -= Opened;
            player.MediaEnded -= Ended;
            player.MediaFailed -= Error;
            try { player.Close(); }
            catch (Exception e) when (PreviewError(e)) { }
        }
        _source?.Dispose();
        _source = null;
    }
}
