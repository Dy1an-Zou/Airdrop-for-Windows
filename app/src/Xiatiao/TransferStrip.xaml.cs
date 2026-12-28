// SPDX-License-Identifier: MIT
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Winawdl.Xiatiao;

public partial class TransferStrip : UserControl
{
    private TransferItem? _offer;
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private long _seconds = -1;
    public TransferStrip()
    {
        InitializeComponent();
        _tick.Tick += (_, _) => UpdateClock();
        IsVisibleChanged += (_, _) => ManageTimer();
        Loaded += (_, _) => { ManageTimer(); L.Changed += LanguageChanged; };
        Unloaded += (_, _) => { _tick.Stop(); L.Changed -= LanguageChanged; };
    }

    internal void Compact()
    {
        Backdrop.Background = Brushes.Transparent;
        Body.Margin = new Thickness(14, 0, 14, 0);
        Body.RowDefinitions[0].Height = new GridLength(54);
        Grid.SetRow(Choices, 1);
        Grid.SetColumn(Choices, 0);
        Choices.Margin = new Thickness(0, 6, 0, 14);
    }
    internal void Present(TransferItem? offer)
    {
        if (_offer == offer) return;
        bool wasReceiving = _offer?.IsTransferring == true;
        if (_offer != null) _offer.PropertyChanged -= Changed;
        _offer = offer;
        _seconds = -1;
        _tick.Stop();
        if (offer == null)
        {
            if (wasReceiving && IsVisible && SystemParameters.ClientAreaAnimation)
            {
                var collapse = new DoubleAnimation(ActualHeight, 0, TimeSpan.FromMilliseconds(160));
                collapse.Completed += (_, _) => { if (_offer == null) Visibility = Visibility.Collapsed; };
                BeginAnimation(HeightProperty, collapse);
            }
            else Visibility = Visibility.Collapsed;
            DataContext = null;
            return;
        }
        BeginAnimation(HeightProperty, null);
        DataContext = offer;
        Visibility = Visibility.Visible;
        offer.PropertyChanged += Changed;
        Refresh();
    }
    private void LanguageChanged(object? sender, EventArgs e) { _seconds = -1; Refresh(); }
    private void Changed(object? sender, PropertyChangedEventArgs e) => Refresh();
    private void ManageTimer()
    {
        if (IsVisible && _offer?.AwaitingDecision == true) _tick.Start();
        else _tick.Stop();
    }
    private void Refresh()
    {
        if (_offer is not { } item) return;
        Choices.Visibility = item.AwaitingDecision ? Visibility.Visible : Visibility.Collapsed;
        if (item.AwaitingDecision)
        {
            Heading.Text = L.F("{0} 想分享 {1}", item.Sender, item.Description);
            UpdateClock();
        }
        else
        {
            Heading.Text = L.F("正在接收 {0}", item.Description);
            Detail.Text = L.F("来自{0} · {1}", item.Sender, item.ProgressText);
            Line.Value = item.Progress;
        }
        ManageTimer();
    }
    private void UpdateClock()
    {
        if (_offer is not { AwaitingDecision: true } item) { _tick.Stop(); return; }
        var ms = item.RemainingMilliseconds;
        Line.Value = ms / 300d;
        var seconds = (ms + 999) / 1000;
        if (seconds != _seconds)
        {
            _seconds = seconds;
            Detail.Text = L.F("还剩 {0} 秒，超时会自动拒绝", seconds);
        }
        if (ms == 0) item.DeclineCommand?.Execute(null);
    }
}
