// SPDX-License-Identifier: MIT
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Winawdl.Xiatiao;

internal static partial class FileInteractionChecks
{
    private static void CheckGallery(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "gallery")).FullName;
        using var model = new AppController(true, folder);
        var received = DateTimeOffset.Now;
        var fakeMovie = Path.Combine(folder, "plain-text.mov");
        File.WriteAllText(fakeMovie, "This is a note, not a video.");
        var movie = FileIdentity.Capture(fakeMovie, received);
        Require(!GalleryVideo.CanPreview(new ReceivedItem { FullPath = fakeMovie }) &&
                GalleryVideo.CanPreview(movie) && GalleryVideo.Decode(movie.FullPath, movie.Identity, 96) == null,
            "A video thumbnail requires a verified receipt and matching container header");
        for (int i = 0; i < 11; ++i)
        {
            var file = Path.Combine(folder, $"{11 - i:00}.txt");
            File.WriteAllText(file, new string('X', i + 1));
            var row = FileIdentity.Capture(file, received.AddSeconds(-i));
            row.SenderName = "Test phone";
            row.BatchId = i < 9 ? "batch A" : "batch B";
            model.Files.Add(row);
        }
        var window = new XiatiaoWindow(model);
        try
        {
            var list = (ReceivedListBox)window.FindName("FileList");
            var view = (FrameworkElement)window.Content;
            void Layout()
            {
                view.Measure(new Size(860, 720));
                view.Arrange(new Rect(0, 0, 860, 720));
                view.UpdateLayout();
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            }
            window.SetGalleryView(1);
            Layout();
            var medium = new GalleryLayout(list.Items, 1, 660);
            var large = new GalleryLayout(list.Items, 0, 660);
            var small = new GalleryLayout(list.Items, 2, 660);
            Require(medium.Bounds(0) == new Rect(20, 36, 112, 114) &&
                    medium.Bounds(4).Right == 640 && medium.Bounds(5).Top == 158 &&
                    large.Bounds(2).Right == 640 && large.Bounds(3).Top == 220 &&
                    small.Bounds(7).Top == 36 && small.Bounds(8).Top == 126,
                "The three icon sizes fit 3, 5 and 8 items at the reference width");
            var pinned = medium.Headers(270, 250).ToArray();
            Require(pinned.Length == 2 && pinned[0].Y == -24 && pinned[1].Y == 12 &&
                    pinned[0].Batch.Count == 9 && pinned[1].Batch.Count == 2 && medium.Bounds(9).Top == 318,
                "Separate transfers from the same device retain separate headers and push each other up");
            Require(list.Items.Count == model.Files.Count && list.Headers?.Children.Count == 2,
                "Visible batch headers do not become selectable list items");
            var shelf = FileMarqueeSelection.FindChild<ShelfPanel>(list)!;
            Require(!shelf.Intersecting(list, new Rect(5, 4, 405, 22)).Any(),
                "Marquee over a batch title does not select a hidden row");
            var captured = model.Files[0];
            var review = XiatiaoWindow.ReviewFiles([captured]).Current.Single();
            Require(review.SenderName == captured.SenderName && review.BatchId == captured.BatchId,
                "Reconfirming a receipt preserves sender and transfer metadata");
            var batchButton = FileMarqueeSelection.FindChild<Button>(list.Headers!)!;
            batchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(list.SelectedItems.Cast<ReceivedItem>().ToHashSet().SetEquals(model.Files.Take(9)),
                "The batch action includes its own files only");
            window.SetGalleryView(3);
            Layout();
            Require(list.Headers!.Children.Count == 0 && list.SelectedItems.Count == 9,
                "Switching to the flat list keeps selection and removes sticky headings");
            var name = (Button)window.FindName("GallerySortName");
            name.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout();
            Require(list.Items[0] == model.Files[^1] && model.Files[0] == captured && window.GallerySortKey == "name" &&
                    !window.GalleryDescending && list.SelectedItems.Contains(captured),
                "Sorting the list changes presentation only and preserves selected file identities");
            window.SetGalleryFilter(row => row.BatchId == "batch B");
            window.SetGalleryView(2);
            Layout();
            Require(list.Items.Count == 2 && list.Items[0] == model.Files[9] && list.Headers.Children.Count == 1,
                "Filtered icon view returns to receipt order and calculates headers from visible files");
            window.SetGalleryFilter(_ => false);
            Layout();
            Require(!list.HasItems && list.Headers.Children.Count == 0, "Empty filter has no stale batch actions");
            window.SetGalleryFilter(null);
            Layout();
            list.SelectedItem = captured;
            Require(window.RemoveHistoryMenu.InputGestureText == "Delete" && window.RecycleFilesMenu.InputGestureText == "Shift+Delete" &&
                    window.SendFilesMenu.Header?.ToString() == L.T("隔空投送"),
                "The local context menu exposes AirDrop and distinct removal shortcuts");
            window.RemoveHistoryMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Require(model.Files.Count == 10 && !model.Files.Contains(captured) && File.Exists(captured.FullPath),
                "Removing a receipt leaves the original file in place");
        }
        finally { window.Close(); }
    }
}
