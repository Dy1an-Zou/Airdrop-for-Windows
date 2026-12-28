// SPDX-License-Identifier: MIT
using System.Collections.Specialized;
using System.Windows.Threading;

namespace Winawdl.Xiatiao;

// A consent request always takes priority. Foreground changes only reparent the
// decision visually; they must not change the decision or restart its deadline.
internal sealed class TransferNotices : IDisposable
{
    private readonly AppController _model;
    private readonly Func<bool> _foreground;
    internal event Action? OpenRequested;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private InvitationWindow? _notice;
    private TransferItem? _dismissed;
    private IReadOnlyList<ReceivedItem>? _receipt;
    private bool _queued, _disposed;

    internal TransferNotices(AppController model, Func<bool> foreground)
    {
        (_model, _foreground) = (model, foreground);
        model.Pending.CollectionChanged += PendingChanged;
        model.InvitationsChanged += Queue;
        model.Receipt += Received;
    }

    private void PendingChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_dismissed != null && !_model.Pending.Contains(_dismissed)) _dismissed = null;
        Queue();
    }
    private void Received(IReadOnlyList<ReceivedItem> files) { _receipt = files; Queue(); }
    internal void Queue()
    {
        if (_disposed || _queued || _dispatcher.HasShutdownStarted) return;
        _queued = true;
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Refresh));
    }
    private void Close()
    {
        var old = _notice;
        _notice = null;
        old?.Dismiss();
    }
    private void Refresh()
    {
        _queued = false;
        var receipt = _receipt;
        _receipt = null;
        if (_disposed || _foreground()) { Close(); return; }
        var offer = _model.Invitation ?? _model.Pending.FirstOrDefault(p => p.IsTransferring && p != _dismissed);
        if (offer is null && receipt == null && _notice?.DataContext is null) return;
        if (offer != null && offer == _notice?.DataContext) return;
        Close();
        if (offer == null && receipt == null) return;
        var current = offer != null ? new InvitationWindow(offer) : new InvitationWindow(receipt!, () => OpenRequested?.Invoke());
        _notice = current;
        current.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_notice, current)) return;
            _notice = null;
            if (offer?.IsTransferring == true) _dismissed = offer;
        };
        current.Show();
    }
    public void Dispose()
    {
        _disposed = true;
        _model.Pending.CollectionChanged -= PendingChanged;
        _model.InvitationsChanged -= Queue;
        _model.Receipt -= Received;
        Close();
    }
}
