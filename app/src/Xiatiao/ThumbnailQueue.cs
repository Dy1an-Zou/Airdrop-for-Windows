// SPDX-License-Identifier: MIT
using System.Windows.Threading;

namespace Winawdl.Xiatiao;

// Owned by the shelf's dispatcher. Bound decoder memory and do not queue
// work for tiles left behind during a fast scroll.
internal sealed class ThumbnailQueue(Dispatcher dispatcher)
{
    private HashSet<ReceivedItem> _wanted = new(), _next = new();
    private readonly HashSet<ReceivedItem> _tried = new();
    private readonly HashSet<ReceivedItem> _active = new();
    private const int MaxDecoders = 2;
    private int _pixels = 320;
    internal bool IsIdle => _active.Count == 0;

    internal void Update(IEnumerable<ReceivedItem> visible, int pixels = 320)
    {
        if (_pixels != pixels)
        {
            _pixels = pixels;
            // Keep the previous frame during zoom, replace it in the background.
            _tried.Clear();
        }
        foreach (var item in visible)
            if (item.CanPreview || GalleryVideo.CanPreview(item)) _next.Add(item);
        foreach (var item in _wanted)
        {
            if (_next.Contains(item)) continue;
            item.SetThumbnail(null);
            _tried.Remove(item);
        }
        (_wanted, _next) = (_next, _wanted);
        _next.Clear();
        StartNext();
    }

    private void StartNext()
    {
        if (_active.Count >= MaxDecoders || dispatcher.HasShutdownStarted) return;
        foreach (var item in _wanted)
        {
            if (_active.Contains(item) || !_tried.Add(item)) continue;
            _active.Add(item);
            _ = DecodeAsync(item, item.FullPath, item.Identity, _pixels);
            if (_active.Count >= MaxDecoders) return;
        }
    }

    private async Task DecodeAsync(ReceivedItem item, string path, string? identity, int pixels)
    {
        var video = GalleryVideo.CanPreview(item);
        var bitmap = await Task.Run(() => video
            ? GalleryVideo.Decode(path, identity, pixels)
            : ReceivedItem.Decode(path, identity, pixels)).ConfigureAwait(false);
        if (dispatcher.HasShutdownStarted) return;
        _ = dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _active.Remove(item);
            // An old thumbnail must never migrate to a recycled tile or to a
            // different file behind the same pathname.
            if (_wanted.Contains(item) && item.FullPath == path && item.Identity == identity && pixels == _pixels)
            {
                _tried.Add(item);
                item.SetThumbnail(bitmap);
            }
            StartNext();
        }));
    }
}
