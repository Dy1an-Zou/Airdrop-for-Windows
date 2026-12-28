// SPDX-License-Identifier: MIT
using System.Windows;
using System.Windows.Controls;

namespace Winawdl.Xiatiao;

// Headers are visual overlays. Item indices, selection and drag payloads always
// refer to real receipts, including when only a subset of a batch is visible.
internal sealed class GalleryLayout
{
    internal const int HeaderHeight = 36;
    internal readonly record struct Batch(int First, int Count, double Top, double End);

    private readonly List<Batch> _batches = new();
    private readonly int _columns;
    private readonly double _left, _step, _pitch;
    internal int View { get; }
    internal double Width { get; }
    internal Size Cell { get; }
    internal double Height => _batches.Count == 0 ? 0 : _batches[^1].End + (View == 3 ? 4 : 12);
    internal int Pinned => View == 3 ? 0 : HeaderHeight;

    internal GalleryLayout(ItemCollection items, int view, double width)
    {
        (View, Width) = (view, width);
        if (view == 3)
        {
            _columns = 1;
            _left = 10;
            _pitch = 26;
            Cell = new Size(Math.Max(0, width - 12), _pitch);
            if (items.Count > 0) _batches.Add(new Batch(0, items.Count, 4, 4 + items.Count * _pitch));
            return;
        }
        var (w, h, gap) = view switch { 0 => (196, 176, 16), 2 => (70, 82, 8), _ => (112, 114, 15) };
        _left = 20;
        // The scroll track always reserves the last eight pixels.
        var room = Math.Max(0, width - 2 * _left);
        _columns = Math.Max(1, (int)((room + gap + 2) / (w + gap)));
        Cell = new Size(Math.Min(w, room), h);
        _step = _columns == 1 ? 0 : Math.Min(w + gap, (room - w) / (_columns - 1));
        _pitch = h + 8;

        double top = 0;
        for (int first = 0; first < items.Count;)
        {
            var seed = (ReceivedItem)items[first];
            int end = first + 1;
            while (end < items.Count && SameBatch(seed, (ReceivedItem)items[end])) end++;
            int rows = (end - first + _columns - 1) / _columns;
            double bottom = top + HeaderHeight + rows * _pitch + 2;
            _batches.Add(new Batch(first, end - first, top, bottom));
            first = end;
            top = bottom;
        }
    }

    internal static bool SameBatch(ReceivedItem seed, ReceivedItem other)
    {
        if (!string.Equals(seed.SenderName, other.SenderName, StringComparison.Ordinal)) return false;
        if (!string.IsNullOrEmpty(seed.BatchId) || !string.IsNullOrEmpty(other.BatchId))
            return seed.BatchId == other.BatchId;
        // Old history had no transfer ID. Group contiguous entries by minute.
        return seed.ReceivedAt.UtcTicks / TimeSpan.TicksPerMinute == other.ReceivedAt.UtcTicks / TimeSpan.TicksPerMinute;
    }

    private int Locate(double value, bool byIndex)
    {
        int left = 0, right = _batches.Count - 1;
        while (left < right)
        {
            int mid = (left + right) / 2;
            var batch = _batches[mid];
            if (value < (byIndex ? batch.First + batch.Count : batch.End)) right = mid;
            else left = mid + 1;
        }
        return left;
    }

    internal Rect Bounds(int index)
    {
        var batch = _batches[Locate(index, true)];
        int local = index - batch.First;
        return new Rect(new Point(_left + local % _columns * _step,
            batch.Top + Pinned + local / _columns * _pitch), Cell);
    }

    internal (int First, int End) Range(double top, double bottom, bool overscan = false)
    {
        if (_batches.Count == 0) return (0, 0);
        if (overscan) { top -= _pitch; bottom += _pitch; }
        var start = _batches[Locate(top, false)];
        var finish = _batches[Locate(bottom, false)];
        int firstRow = (int)Math.Floor((top - start.Top - Pinned) / _pitch);
        int endRow = (int)Math.Ceiling((bottom - finish.Top - Pinned) / _pitch);
        return (start.First + Math.Clamp(firstRow * _columns, 0, start.Count),
            finish.First + Math.Clamp(endRow * _columns, 0, finish.Count));
    }

    internal IEnumerable<(Batch Batch, double Y)> Headers(double offset, double height)
    {
        if (View == 3) yield break;
        for (int i = Locate(offset, false); i < _batches.Count; ++i)
        {
            var batch = _batches[i];
            if (batch.Top >= offset + height) yield break;
            double y = Math.Min(Math.Max(0, batch.Top - offset), batch.End - offset - HeaderHeight);
            yield return (batch, y);
        }
    }
}
