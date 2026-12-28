// SPDX-License-Identifier: MIT
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Winawdl.Xiatiao;

public partial class SendSurface : UserControl
{
    public static readonly DependencyProperty CanChooseProperty =
        DependencyProperty.Register(nameof(CanChoose), typeof(bool), typeof(SendSurface), new PropertyMetadata(false));
    public bool CanChoose
    {
        get => (bool)GetValue(CanChooseProperty);
        private set => SetValue(CanChooseProperty, value);
    }

    private readonly ThumbnailQueue _thumbnails;
    private SenderController _sender = null!;
    private OutgoingFile[] _sample = [];
    private IInputElement? _returnFocus;
    private bool _busyNotice, _waitingForPeer, _filesChanged;
    internal bool IsOpen => PanelLayer.Visibility == Visibility.Visible;
    internal event EventHandler? Dismissed;

    public SendSurface()
    {
        _thumbnails = new ThumbnailQueue(Dispatcher);
        InitializeComponent();
        SizeChanged += (_, _) =>
        {
            PlaceCard();
            if (IsOpen && _sender.IsSending) RefreshStatus();
        };
    }

    internal void Initialize(SenderController sender)
    {
        DataContext = _sender = sender;
    }

    internal void SetDropHint(bool show, bool sidebar)
    {
        if (IsOpen) return;
        DropHint.Margin = new Thickness(sidebar ? 200 : 8, 52, 8, 8);
        DropTip.Visibility = sidebar && _sender.Peers.Count != 0 ? Visibility.Visible : Visibility.Collapsed;
        IsHitTestVisible = false;
        Visibility = DropHint.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void Open()
    {
        if (IsOpen) return;
        _returnFocus = Keyboard.FocusedElement;
        _sender.PropertyChanged += StateChanged;
        _sender.Files.CollectionChanged += FilesChanged;
        L.Changed += LanguageChanged;
        _busyNotice = _waitingForPeer = false;
        DropHint.Visibility = Visibility.Collapsed;
        IsHitTestVisible = true;
        Visibility = PanelLayer.Visibility = Visibility.Visible;
        RefreshFiles();
        RefreshPeers();
        RefreshStatus();
        if (!IsVisible) return; // Off-screen snapshots use the final layout.
        if (SystemParameters.ClientAreaAnimation)
        {
            var slide = new DoubleAnimation(-8, 0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop
            };
            ((TranslateTransform)Card.RenderTransform).BeginAnimation(TranslateTransform.YProperty, slide);
        }
        FocusDefault();
    }

    internal void FocusDefault()
    {
        // Loading a new Explorer batch must not leave keyboard focus on a prior recipient.
        if (IsVisible && Window.GetWindow(this)?.IsActive == true)
            (ReplaceFiles.IsVisible ? ReplaceFiles : DismissButton).Focus();
    }

    internal void ShowBusyNotice()
    {
        _busyNotice = true;
        RefreshStatus();
    }

    internal void FocusPeer(ApplePeer peer)
    {
        if (!IsVisible || !ReferenceEquals(peer, _sender.SelectedPeer)) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!IsOpen || !ReferenceEquals(peer, _sender.SelectedPeer) || Window.GetWindow(this)?.IsActive != true) return;
            if (PeerItems.ItemContainerGenerator.ContainerFromItem(peer) is ContentPresenter tile &&
                FileMarqueeSelection.FindChild<Button>(tile) is { } button)
            {
                button.BringIntoView();
                button.Focus();
            }
        }));
    }

    internal bool Dismiss()
    {
        if (!IsOpen) return false;
        var focus = _returnFocus;
        Detach();
        _sender.DismissSelection();
        if (focus is UIElement { IsVisible: true } previous && Window.GetWindow(this)?.IsActive == true)
            previous.Focus();
        Dismissed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    internal void Detach()
    {
        _sender.PropertyChanged -= StateChanged;
        _sender.Files.CollectionChanged -= FilesChanged;
        L.Changed -= LanguageChanged;
        _returnFocus = null;
        _sample = [];
        _thumbnails.Update([]);
        PeerItems.ItemsSource = Previews.ItemsSource = null;
        Visibility = PanelLayer.Visibility = FileEditor.Visibility = Visibility.Collapsed;
    }

    private void DismissClicked(object sender, RoutedEventArgs e) => Dismiss();
    private void ScrimClicked(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        Dismiss();
    }

    private void PlaceCard()
    {
        if (ActualHeight <= 0) return;
        var desired = FileEditor.Visibility == Visibility.Visible ? 445 : 310;
        Card.Margin = new Thickness(0, Math.Clamp(ActualHeight - desired, 12, 118), 0, 0);
    }

    private void SummaryClicked(object sender, RoutedEventArgs e)
    {
        if (!_sender.CanEditFiles) return;
        if (_sender.Files.Count == 0) _sender.ChooseFilesCommand.Execute("replace");
        else FileEditor.Visibility = FileEditor.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        PlaceCard();
    }

    private void PeerClicked(object sender, RoutedEventArgs e)
    {
        if (!CanChoose || sender is not Button { DataContext: ApplePeer peer }) return;
        if (_sender.Files.Count == 0)
        {
            // A file picker can outlive a discovery session. Require a new click after choosing.
            _sender.ChooseFilesCommand.Execute("replace");
            return;
        }
        if (_sender.SelectionError == null) _sender.SendTo(peer);
    }

    private void PeerActionClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ApplePeer peer } || !ReferenceEquals(peer, _sender.Target)) return;
        if (_sender.IsSending) _sender.CancelCommand.Execute(null);
        else if (_sender.SelectionError == null && peer.HasFailed)
        {
            if (_sender.Peers.Contains(peer)) _sender.SendTo(peer);
            else
            {
                _waitingForPeer = true;
                _sender.SearchCommand.Execute(null);
                RefreshStatus();
            }
        }
    }

    private void LanguageChanged(object? sender, EventArgs e)
    {
        _sample = [];
        RefreshFiles();
        RefreshStatus();
    }

    private void FilesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_filesChanged) return;
        _filesChanged = true;
        // Collapse the collection notifications of a large multiselect into one refresh.
        Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
        {
            _filesChanged = false;
            if (IsOpen) { RefreshFiles(); RefreshStatus(); }
        }));
    }

    private void StateChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SenderController.PanelPeers):
                RefreshPeers();
                break;
            case nameof(SenderController.IsSending):
                _busyNotice = _waitingForPeer = false;
                RefreshFiles();
                break;
            case nameof(SenderController.IsReady):
            case nameof(SenderController.IsLooking):
            case nameof(SenderController.SelectionError):
            case nameof(SenderController.Target):
            case nameof(SenderController.StatusText):
            case nameof(SenderController.DetailText):
                break;
            default: return;
        }
        RefreshStatus();
    }

    private void RefreshPeers()
    {
        var peers = _sender.PanelPeers.ToArray();
        PeerItems.ItemsSource = peers;
        SearchState.Visibility = peers.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        PeerScroller.Visibility = peers.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_sender.Target is null || _sender.Peers.Contains(_sender.Target)) _waitingForPeer = false;
    }

    private void RefreshFiles()
    {
        var files = _sender.DisplayFiles;
        var sample = files.Take(3).ToArray();
        if (!_sample.SequenceEqual(sample))
        {
            _sample = sample;
            var items = sample.Select(file => new ReceivedItem
            {
                FullPath = file.FullPath, Identity = file.Identity, Bytes = file.Bytes,
                UnverifiedReceipt = string.IsNullOrEmpty(file.Identity)
            }).ToArray();
            Previews.ItemsSource = items;
            var pixels = (int)Math.Ceiling(40 * VisualTreeHelper.GetDpi(this).DpiScaleX);
            _thumbnails.Update(items, pixels);
        }
        Previews.Visibility = files.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        FileTitle.Text = files.Count switch
        {
            0 => L.T("发送文件"),
            1 => files[0].FileName,
            _ => L.F("发送 {0} 项", files.Count)
        };
        FileSize.Text = files.Count == 0 ? L.T("将文件拖到这里，或从电脑中选择") : L.F("共 {0}", FormatSize(files.Sum(x => x.Bytes)));
        Summary.ToolTip = files.Count == 1 ? files[0].FullPath : L.T("待发送文件");
        Summary.IsEnabled = _sender.CanEditFiles;
        ReplaceFiles.Content = L.T(_sender.Files.Count == 0 ? "选择文件…" : "换文件…");
        if (!_sender.CanEditFiles || _sender.Files.Count == 0) FileEditor.Visibility = Visibility.Collapsed;
        PlaceCard();
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824d:0.#} GB",
        >= 1048576 => $"{bytes / 1048576d:0.#} MB",
        >= 1024 => $"{bytes / 1024d:0.#} KB",
        _ => $"{bytes} B"
    };

    private void RefreshStatus()
    {
        var target = _sender.Target;
        var sending = _sender.IsSending;
        var error = _sender.SelectionError;
        CanChoose = !sending && error == null && _sender.IsReady && target?.DeliveryUnknown != true;
        DismissButton.Content = L.T(sending ? "收起" : target == null ? "取消" : "完成");
        SearchTitle.Text = _sender.StatusText;
        SearchDetail.Text = _sender.DetailText;
        var text = error != null ? L.Error(error)
            : _busyNotice && sending ? L.T("正在发送，暂时无法添加新文件。")
            : !_sender.IsReady ? L.T("请先在主窗口打开 AirDrop，开启后会自动搜索。")
            : sending ? L.T(ActualWidth < 720 ? "收起后会在后台继续。" : "收起后会在后台继续，进度看左侧。")
            : _waitingForPeer ? L.T("正在重新搜索，找到后请再点一次重试。")
            : target?.DeliveryUnknown == true ? L.T("请先向对方确认是否收到，避免重复发送。")
            : target?.HasFailed == true ? L.T("没发完的可以重试，不用重新选文件。")
            : target?.WasSent == true ? L.T("发送完成")
            : L.T("找不到对方？请对方把隔空投送设为“所有人”。");
        Footer.Text = text;
        Footer.ToolTip = error != null ? text : _sender.DetailText;
        Footer.SetResourceReference(TextBlock.ForegroundProperty,
            error != null || _busyNotice ? "WarningTextBrush" : "TextSecondaryBrush");
    }
}
