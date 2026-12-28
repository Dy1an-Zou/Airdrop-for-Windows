// SPDX-License-Identifier: MIT
using System.Windows;
using System.Windows.Controls;

namespace Winawdl.Xiatiao;

internal sealed record GalleryBatch(ReceivedItem Seed, int First, int Count)
{
    public string Sender => string.IsNullOrWhiteSpace(Seed.SenderName) ? L.T("未知设备") : Seed.SenderName;
    public string Time => GalleryHeaders.Timestamp(Seed.ReceivedAt);
    public string DragLabel => Count == 1 && L.IsEnglish ? "Drag item" : L.F("拖走全部 {0} 项", Count);
}

// Reuse a presenter per visible header. Keeping the overlay outside the items
// generator allows keyboard navigation and Ctrl+A to skip the headings.
public sealed class GalleryHeaders : Canvas
{
    internal static string Timestamp(DateTimeOffset time)
    {
        var local = time.LocalDateTime;
        var day = DateTime.Today;
        if (day == local.Date) return L.F("今天 {0}", local.ToString("HH:mm", L.Culture));
        if (day.AddDays(-1) == local.Date) return L.F("昨天 {0}", local.ToString("HH:mm", L.Culture));
        return local.ToString(L.IsEnglish ? "MMM d, HH:mm" : "M月d日 HH:mm", L.Culture);
    }

    internal void Display(ReceivedListBox list, GalleryLayout layout, double offset, double height)
    {
        int i = 0;
        foreach (var (batch, top) in layout.Headers(offset, height))
        {
            if (i == Children.Count)
                Children.Add(new ContentPresenter
                {
                    Height = GalleryLayout.HeaderHeight,
                    ContentTemplate = (DataTemplate)FindResource("GalleryBatchTemplate")
                });
            var presenter = (ContentPresenter)Children[i++];
            var seed = (ReceivedItem)list.Items[batch.First];
            if (presenter.Content is not GalleryBatch previous ||
                previous.First != batch.First || previous.Count != batch.Count || previous.Seed != seed)
                presenter.Content = new GalleryBatch(seed, batch.First, batch.Count);
            if (presenter.Width != layout.Width) presenter.Width = layout.Width;
            if (GetTop(presenter) != top) SetTop(presenter, top);
        }
        if (Children.Count > i) Children.RemoveRange(i, Children.Count - i);
    }
}
