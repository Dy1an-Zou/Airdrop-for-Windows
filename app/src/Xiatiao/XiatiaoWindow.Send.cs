// SPDX-License-Identifier: MIT
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Winawdl.Xiatiao;

public partial class XiatiaoWindow
{
    public static readonly DependencyProperty IsFileDragOverProperty =
        DependencyProperty.Register(nameof(IsFileDragOver), typeof(bool), typeof(XiatiaoWindow), new PropertyMetadata(false));
    public bool IsFileDragOver
    {
        get => (bool)GetValue(IsFileDragOverProperty);
        private set => SetValue(IsFileDragOverProperty, value);
    }

    private bool _searchVisible;
    private int _dragGeneration;
    internal bool IsSendPanelOpen => SendOverlay.IsOpen;
    internal SendWindow CreateSendWindow() => new(_model.Sender);

    private void InitializeSending()
    {
        SendOverlay.Initialize(_model.Sender);
        SendOverlay.Dismissed += (_, _) => SettingsVisibilityChanged?.Invoke();
        AllowDrop = true;
        PreviewDragEnter += SendingDragOver;
        PreviewDragOver += SendingDragOver;
        PreviewDragLeave += (_, _) =>
        {
            // Moving between child controls produces leave/enter pairs in the same turn.
            if (!IsFileDragOver) return;
            var generation = ++_dragGeneration;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (_dragGeneration == generation) SetDropFeedback(false);
            }));
        };
        PreviewDrop += SendingDrop;
        IsVisibleChanged += (_, _) => UpdateDiscovery();
        StateChanged += (_, _) => UpdateDiscovery();
        Closed += (_, _) =>
        {
            CloseSendPanel();
            if (_searchVisible) _model.Sender.EndLooking();
            _searchVisible = false;
        };
        UpdateDiscovery();
    }

    private void UpdateDiscovery()
    {
        // Discovery belongs to the sidebar. SetReady resumes a requested search
        // after a mode switch or radio restart, even if no sheet is open.
        var visible = IsVisible && WindowState != WindowState.Minimized;
        if (visible == _searchVisible) return;
        _searchVisible = visible;
        if (visible) _model.Sender.BeginLooking();
        else
        {
            SetDropFeedback(false);
            if (!IsVisible) CloseSendPanel();
            _model.Sender.EndLooking();
        }
    }

    private void RefreshPeersClicked(object sender, RoutedEventArgs e)
    {
        if (_searchVisible) _model.Sender.SearchCommand.Execute(null);
    }

    private void SendClicked(object sender, RoutedEventArgs e) => OpenSendPanel();
    internal void BeginSend() => OpenSendPanel();

    private void SendToPeerClicked(object sender, RoutedEventArgs e)
    {
        if (IsSettingsOpen) return;
        if (sender is FrameworkElement { DataContext: ApplePeer peer } && _model.Sender.Peers.Contains(peer))
        {
            if (!_model.Sender.IsSending) _model.Sender.SelectedPeer = peer;
            OpenSendPanel();
            SendOverlay.FocusPeer(peer);
        }
    }

    // Both Explorer and the shelf enter here. This method never selects a peer
    // or issues a send. A rejected selection leaves the existing queue intact.
    internal bool ShowSendFiles(IEnumerable<string> paths)
    {
        if (Settings is { } sheet)
        {
            L.Bind(sheet.SettingsError, TagProperty, "请先关闭设置，再发起投送。");
            return false;
        }
        var busy = !_model.Sender.CanEditFiles;
        var accepted = !busy && _model.Sender.TryAddFiles(paths, replace: true);
        OpenSendPanel();
        SendOverlay.FocusDefault();
        if (busy) SendOverlay.ShowBusyNotice();
        return accepted;
    }

    private void OpenSendPanel()
    {
        if (IsSettingsOpen) return;
        SetDropFeedback(false);
        SendOverlay.Open();
        SettingsVisibilityChanged?.Invoke();
    }

    internal bool CloseSendPanel() => SendOverlay.Dismiss();

    private void SendingDragOver(object sender, DragEventArgs e)
    {
        if (IsSettingsOpen) { e.Handled = true; e.Effects = DragDropEffects.None; return; }
        var accepted = FileDropInput.Over(_model.Sender, e, mainWindow: !IsSendPanelOpen);
        SetDropFeedback(accepted && !IsSendPanelOpen);
    }

    private void SetDropFeedback(bool show)
    {
        ++_dragGeneration;
        if (show == IsFileDragOver) return;
        IsFileDragOver = show;
        SendOverlay.SetDropHint(show, ActualWidth >= 720);
    }

    private void SendingDrop(object sender, DragEventArgs e)
    {
        if (IsSettingsOpen) { e.Handled = true; e.Effects = DragDropEffects.None; return; }
        SetDropFeedback(false);
        if (!FileDropInput.ContainsFiles(e.Data)) return;
        e.Handled = true;
        if (IsSendPanelOpen)
        {
            e.Effects = FileDropInput.Receive(_model.Sender, e.Data, e.AllowedEffects);
            return;
        }
        var peer = SidebarTarget(e.OriginalSource as DependencyObject) ??
            SidebarTarget(InputHitTest(e.GetPosition(this)) as DependencyObject);
        e.Effects = FileDropInput.Receive(_model.Sender, e.Data, e.AllowedEffects, OpenSendPanel, peer);
    }

    internal static ApplePeer? SidebarTarget(DependencyObject? source)
    {
        for (var node = source; node != null; node = node is Visual
                 ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            if (node is Button { Tag: "SendPeer", DataContext: ApplePeer peer, IsEnabled: true }) return peer;
        return null;
    }
}
