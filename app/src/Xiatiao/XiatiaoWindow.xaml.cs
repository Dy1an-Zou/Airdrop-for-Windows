// SPDX-License-Identifier: MIT
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Winawdl.Xiatiao;

public partial class XiatiaoWindow : Window
{
    private readonly AppController _model;
    private ImageSource? _brand;
    private Window? _about;
    internal SettingsPanel? Settings => SettingsHost.Content as SettingsPanel;
    internal bool IsSettingsOpen => Settings is not null;
    private int _category;
    private readonly int[] _totals = new int[5];
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private record ViewSettings(double Width = 860, double Height = 720, int View = 1, string Sort = "time", bool Descending = true);
    // A dimmed invitation is not actionable. Keep consent notices available while a sheet owns input.
    internal bool ForegroundWindow => IsVisible && IsActive && WindowState != WindowState.Minimized &&
        !IsSettingsOpen && !IsSendPanelOpen && _about is null;
    internal event Action? SettingsVisibilityChanged;

    public XiatiaoWindow(AppController model)
    {
        _model = model;
        InitializeComponent();
        DataContext = model;
        var state = model.WindowStateFile is string path ? Store.Read(path, new ViewSettings()) : new();
        Width = double.IsFinite(state.Width) ? Math.Clamp(state.Width, MinWidth, 16384) : 860;
        Height = double.IsFinite(state.Height) ? Math.Clamp(state.Height, MinHeight, 16384) : 720;
        InitializeGallery(state.View, state.Sort, state.Descending);
        InitializeSending();
        _ = new ReceivedFileDrag(FileList, model.ReportFileError, model.ClearTransientFileError);
        Activated += (_, _) =>
        {
            FileMarqueeSelection.FindChild<ShelfPanel>(FileList)?.RefreshVisible();
            Settings?.FocusSettings();
        };
        IsVisibleChanged += (_, _) => { if (!IsVisible) DismissSettings(restoreFocus: false); };
        Closing += (_, _) => DismissSettings(restoreFocus: false);
        _saveTimer.Tick += (_, _) => SaveView();
        GalleryChanged += UpdateView;
        Category0.IsChecked = true;
        UpdateView();
        ApplyLayout(Width);
        StateChanged += (_, _) =>
        {
            ShellFrame.Margin = WindowState == WindowState.Maximized ? SystemParameters.WindowResizeBorderThickness : new Thickness();
            WindowEdge.Visibility = WindowState == WindowState.Maximized ? Visibility.Collapsed : Visibility.Visible;
            MaximizeIcon.Data = Geometry.Parse(WindowState == WindowState.Maximized
                ? "M2,5 H10 V13 H2 Z M5,5 V2 H13 V10 H10" : "M2.5,2.5 H11.5 V11.5 H2.5 Z");
        };
        PreviewKeyDown += (_, e) =>
        {
            if (Settings is { } sheet)
            {
                if (e.Key == Key.Escape && !sheet.LanguageChoice.IsDropDownOpen)
                {
                    e.Handled = true;
                    DismissSettings(discardEdit: true);
                }
                else if (e.Key == Key.System && e.SystemKey == Key.F4)
                {
                    e.Handled = true;
                    DismissSettings();
                }
                return;
            }
            if (e.Key != Key.Escape) return;
            if (CloseSendPanel()) e.Handled = true;
            else if (!FileList.IsKeyboardFocusWithin && FileList.SelectedItems.Count > 0)
            { FileList.UnselectAll(); e.Handled = true; }
        };
        var artwork = Path.Combine(AppContext.BaseDirectory, "assets", "xiatiao-airdrop.png");
        if (File.Exists(artwork))
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 320;
            bitmap.UriSource = new Uri(artwork, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            BrandLogo.Source = _brand = bitmap;
        }
        var icon = Path.Combine(AppContext.BaseDirectory, "assets", "xiatiao-airdrop.ico");
        if (File.Exists(icon)) Icon = BitmapFrame.Create(new Uri(icon, UriKind.Absolute));
        L.Changed += LanguageChanged;
        model.Files.CollectionChanged += FilesChanged;
        model.Receipt += Received;
        model.Pending.CollectionChanged += PendingChanged;
        model.InvitationsChanged += ShowTransfer;
        model.Sender.Peers.CollectionChanged += PeersChanged;
        model.Sender.PropertyChanged += SearchChanged;
        model.PropertyChanged += StatusChanged;
        Closed += (_, _) =>
        {
            if (_saveTimer.IsEnabled) SaveView();
            L.Changed -= LanguageChanged;
            model.Files.CollectionChanged -= FilesChanged;
            model.Receipt -= Received;
            model.Pending.CollectionChanged -= PendingChanged;
            model.InvitationsChanged -= ShowTransfer;
            model.Sender.Peers.CollectionChanged -= PeersChanged;
            model.Sender.PropertyChanged -= SearchChanged;
            model.PropertyChanged -= StatusChanged;
        };
        FilesChanged(null, new(NotifyCollectionChangedAction.Reset));
        RefreshInfo();
        ShowTransfer();
    }

    private void WindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0 || WindowState == WindowState.Minimized || AirDropSwitch == null) return;
        ApplyLayout(e.NewSize.Width);
        ScheduleSave();
    }

    internal void ApplyLayout(double width)
    {
        bool small = width < 720;
        SideWidth.Width = new GridLength(small ? 0 : 192);
        Sidebar.Visibility = small ? Visibility.Collapsed : Visibility.Visible;
        MiniSettings.Visibility = small ? Visibility.Visible : Visibility.Collapsed;
        // A hidden sidebar cannot leave the user stranded inside a category.
        if (small && _category != 0) Category0.IsChecked = true;
        double available = width - SideWidth.Width.Value - 20;
        double modes = L.IsEnglish ? Math.Clamp(available - (small ? 400 : 358), 240, 294) : 208;
        AirDropSwitch.Width = modes;
        // Reserve the three caption buttons and the view switcher before assigning space to text.
        var tight = available < modes + (small ? 458 : 358);
        SendButton.Margin = tight ? new Thickness(3, 0, 2, 0) : new Thickness(10, 0, 9, 0);
        var sendWidth = L.IsEnglish ? 76 : 66;
        var iconOnly = !small && available - modes < 4 * 23 + 3 * 42 + 5 + sendWidth + 9;
        SendLabel.Visibility = iconOnly ? Visibility.Collapsed : Visibility.Visible;
        SendButton.Width = iconOnly ? 36 : sendWidth;
        TitleActions.Width = 3 * 42 + (tight ? 4 * 23 + 5 : 4 * 31 + 19) + SendButton.Width;
        MiniName.MaxWidth = Math.Clamp(available - modes - TitleActions.Width - 54, 0, 100);
        AlwaysOption.FontSize = AskOption.FontSize = OffOption.FontSize = modes < 281 && L.IsEnglish ? (modes < 260 ? 10 : 11) : 12;
    }

    private void ScheduleSave()
    {
        if (_model.WindowStateFile == null || !IsLoaded) return;
        _saveTimer.Stop(); _saveTimer.Start();
    }
    private void SaveView()
    {
        _saveTimer.Stop();
        if (_model.WindowStateFile is not string file) return;
        try { Store.Write(file, new ViewSettings(Width, Height, GalleryViewIndex, GallerySortKey, GalleryDescending)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Trace.TraceWarning("Unable to store window preferences: {0}", ex.Message); }
    }

    private void UpdateView()
    {
        foreach (Button view in ViewControls.Children)
        {
            bool selected = (string)view.Tag == GalleryViewIndex.ToString();
            view.SetResourceReference(ForegroundProperty, selected ? "TextPrimaryBrush" : "TextSecondaryBrush");
            if (selected) view.SetResourceReference(BackgroundProperty, "FillSelectedBrush");
            else view.ClearValue(BackgroundProperty);
        }
        ScheduleSave();
    }

    private void ViewClicked(object sender, RoutedEventArgs args) => SetGalleryView(int.Parse((string)((Button)sender).Tag));
    internal static int CategoryOf(ReceivedItem file) => Path.GetExtension(file.FullPath).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".png" or ".heic" or ".heif" or ".gif" or ".bmp" or ".webp" or ".avif" or ".tif" or ".tiff" or ".dng" => 1,
        ".mov" or ".mp4" or ".m4v" or ".avi" or ".mkv" or ".webm" or ".wmv" or ".mpg" or ".mpeg" or ".3gp" => 2,
        ".url" or ".webloc" => 4,
        _ => 3
    };

    private void FilesChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.Action == NotifyCollectionChangedAction.Reset)
        {
            Array.Clear(_totals);
            foreach (var item in _model.Files) ++_totals[CategoryOf(item)];
        }
        else
        {
            if (args.OldItems is not null) foreach (ReceivedItem item in args.OldItems) --_totals[CategoryOf(item)];
            if (args.NewItems is not null) foreach (ReceivedItem item in args.NewItems) ++_totals[CategoryOf(item)];
        }
        _totals[0] = _model.Files.Count;
        var labels = new[] { Count0, Count1, Count2, Count3, Count4 };
        for (int i = 0; i < labels.Length; i++) labels[i].Text = _totals[i] == 0 ? "" : _totals[i].ToString();
        RefreshEmpty();
    }
    private void Received(IReadOnlyList<ReceivedItem> items)
    {
        if (!IsVisible || FileList.SelectedItems.Count > 0 || IsSendPanelOpen || IsSettingsOpen) return;
        if (!items.Any(file => _category == 0 || _category == CategoryOf(file))) Category0.IsChecked = true;
        var newest = items.LastOrDefault(file => _category == 0 || _category == CategoryOf(file));
        if (newest != null) FileList.ScrollIntoView(newest);
    }

    private void CategoryChecked(object sender, RoutedEventArgs args)
    {
        _category = int.Parse((string)((RadioButton)sender).Tag);
        SetGalleryFilter(_category == 0 ? null : item => CategoryOf(item) == _category);
        RefreshEmpty();
    }
    private void RefreshEmpty()
    {
        EmptyView.Visibility = FileList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = L.T(_category == 0 ? "还没有收到文件" : "这个分类里还没有文件");
        EmptyDetail.Text = _category == 0 ? _model.EmptyHint : "";
    }

    private void LanguageChanged(object? sender, EventArgs args)
    {
        ApplyLayout(ActualWidth > 0 ? ActualWidth : Width);
        RefreshGalleryLanguage();
        RefreshInfo();
    }
    private void PeersChanged(object? sender, NotifyCollectionChangedEventArgs args) => RefreshInfo();
    private void SearchChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(SenderController.IsLooking) or nameof(SenderController.IsReady))
            RefreshInfo();
    }
    private void StatusChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(AppController.Mode) or nameof(AppController.Discoverable) or nameof(AppController.EmptyHint))
            RefreshInfo();
    }
    private void RefreshInfo()
    {
        OffBanner.Visibility = _model.OffMode ? Visibility.Visible : Visibility.Collapsed;
        PeerHint.Text = _model.OffMode ? L.T("打开接收后会重新搜索。") :
            _model.Sender.Peers.Count > 0 ? "" : _model.Sender.SearchHint;
        RefreshEmpty();
    }
    private void PendingChanged(object? sender, NotifyCollectionChangedEventArgs args) => ShowTransfer();
    private void ShowTransfer() => Incoming.Present(_model.Invitation ?? _model.Pending.FirstOrDefault(t => t.IsTransferring));

    private async void EnableClicked(object sender, RoutedEventArgs args) => await _model.SetModeAsync(ReceiveMode.Ask);
    private void MinimizeClicked(object sender, RoutedEventArgs args) => SystemCommands.MinimizeWindow(this);
    private void MaximizeClicked(object sender, RoutedEventArgs args)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    private void CloseClicked(object sender, RoutedEventArgs args) => Close();
    private void SettingsClicked(object sender, RoutedEventArgs args) => ShowSettings();
    internal void ShowSettings()
    {
        if (Settings is { } current) { current.FocusSettings(); return; }
        if (IsSendPanelOpen || _about is not null) return;
        var panel = new SettingsPanel(_model, ShowAbout, () => DismissSettings());
        FileMarqueeSelection.Cancel(FileList);
        if (FileList.ContextMenu is { IsOpen: true } menu) menu.IsOpen = false;
        SetDropFeedback(false);
        SettingsHost.Content = panel;
        SettingsHost.Visibility = Visibility.Visible;
        RootLayout.IsEnabled = false;
        SettingsVisibilityChanged?.Invoke();
    }

    internal void DismissSettings(bool discardEdit = false, bool restoreFocus = true)
    {
        if (Settings is not { } panel) return;
        panel.Finish(discardEdit);
        SettingsHost.Visibility = Visibility.Collapsed;
        SettingsHost.Content = null;
        RootLayout.IsEnabled = true;
        if (restoreFocus && IsActive && IsVisible)
            (SettingsButton.IsVisible ? SettingsButton : MiniSettings).Focus();
        SettingsVisibilityChanged?.Invoke();
    }

    // Called only by explicit About actions (window or tray); never by background events.
    public void ShowAbout()
    {
        if (_about is not null) { _about.Activate(); return; }
        var dialog = CreateAboutWindow();
        if (IsVisible) dialog.Owner = this;
        else dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _about = dialog;
        try { SettingsVisibilityChanged?.Invoke(); dialog.ShowDialog(); }
        finally { _about = null; SettingsVisibilityChanged?.Invoke(); }
    }

    internal Window CreateAboutWindow()
    {
        var dialog = new Window
        {
            Width = 470, Height = 620,
            MinWidth = 420, MinHeight = 540, ResizeMode = ResizeMode.CanResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontFamily = FontFamily, Icon = Icon,
            ShowInTaskbar = false, UseLayoutRounding = true
        };
        L.Bind(dialog, Window.TitleProperty, "关于 Airdrop for Windows");
        dialog.Resources.MergedDictionaries.Add(Resources);
        dialog.SetResourceReference(BackgroundProperty, "CanvasBrush");
        dialog.SetResourceReference(ForegroundProperty, "InkBrush");
        var layout = new Grid { Margin = new Thickness(28, 22, 28, 22) };
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        // Cards/alexruix_tough-shrimp-75: image-led centered identity, without its animation.
        var body = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch };
        body.Children.Add(new Image { Source = _brand, Height = 140, Width = 140, Margin = new Thickness(0, 5, 0, 12), Stretch = Stretch.Uniform });
        body.Children.Add(Centered(L.ProductName, 25, FontWeights.SemiBold));
        body.Children.Add(Centered("作者  Dy1an-Zou", 15, FontWeights.Medium, 22));
        body.Children.Add(Centered($"版本 {typeof(XiatiaoWindow).Assembly.GetName().Version!.ToString(3)}", 13, FontWeights.Normal, 7));
        body.Children.Add(Centered("基于 winawdl 及开放源代码项目构建", 13, FontWeights.Normal, 22));
        body.Children.Add(LinkButton("winawdl · 上游项目", "https://github.com/raph559/winawdl"));
        body.Children.Add(LinkButton("Uiverse / Galaxy · 界面组件来源", "https://github.com/uiverse-io/galaxy"));
        var notices = new Button
        {
            Command = _model.OpenNoticesCommand,
            Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 3, 0, 0)
        };
        L.Bind(notices, ContentControl.ContentProperty, "第三方项目与许可证");
        body.Children.Add(notices);
        body.Children.Add(Centered("AirDrop 是 Apple Inc. 的商标。\n本项目为独立软件，与 Apple 无关联或背书。", 11, FontWeights.Normal, 17));
        var scroller = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        layout.Children.Add(scroller);
        var done = new Button
        {
            Width = 100, IsDefault = true, IsCancel = true,
            Style = (Style)FindResource("PrimaryButton"), HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        L.Bind(done, ContentControl.ContentProperty, "确定");
        done.Click += (_, _) => dialog.Close();
        Grid.SetRow(done, 1);
        layout.Children.Add(done);
        dialog.Content = layout;
        return dialog;
    }

    private TextBlock Centered(string text, double size, FontWeight weight, double top = 0)
    {
        var block = new TextBlock
        {
            FontSize = size, FontWeight = weight,
            TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, top, 0, 0), LineHeight = size * 1.55
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, size <= 13 ? "MutedBrush" : "InkBrush");
        L.Bind(block, TextBlock.TextProperty, text);
        return block;
    }

    private Button LinkButton(string text, string url)
    {
        var button = new Button
        {
            Style = (Style)FindResource("QuietButton"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 3, 0, 0), FontSize = 12, ToolTip = url
        };
        L.Bind(button, ContentControl.ContentProperty, text);
        button.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                L.Bind(button, ContentControl.ContentProperty, "浏览器未能打开，请稍后重试");
            }
        };
        return button;
    }
}
