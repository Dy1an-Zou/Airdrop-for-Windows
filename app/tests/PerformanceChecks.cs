// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Winawdl.Xiatiao;

internal static partial class FileInteractionChecks
{
    private static void CheckPerformance(string root)
    {
        var scratch = Path.Combine(root, "shelf");
        Directory.CreateDirectory(scratch);
        CheckStatusWrites(scratch);
        CheckThumbnailLifetime(scratch);
        CheckVirtualShelf(scratch);
    }

    private static void CheckStatusWrites(string scratch)
    {
        string path = Path.Combine(scratch, "runtime-state.json");
        using var model = new AppController(false, scratch);
        model.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "asked", id = "updates", files = new[] { new { name = "one.txt" } } }));
        void Progress(int done) => model.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "incoming", id = "updates", done, total = 1000 }));
        int titleChanges = 0;
        model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(model.StatusText)) ++titleChanges; };
        // A failed atomic write must not mark the state as persisted.
        using (File.Open(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None)) Progress(1);
        Require(!File.Exists(path), "Locked temporary status cannot publish an incomplete snapshot");
        Progress(2);
        Require(File.Exists(path), "Retry the first snapshot after an I/O failure");
        var first = File.ReadAllBytes(path);
        for (int i = 3; i <= 1000; ++i) Progress(i);
        Require(first.SequenceEqual(File.ReadAllBytes(path)), "Progress alone does not rewrite the runtime snapshot");
        Require(model.Pending.Single().Progress == 100 && titleChanges == 1,
            "Each transfer reaches its final progress without duplicate title changes");
        model.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "lost", id = "updates", reason = "interrupt-test" }));
        using var state = JsonDocument.Parse(File.ReadAllBytes(path));
        Require(state.RootElement.GetProperty("error").GetString()!.Contains("interrupt-test") && model.Pending.Count == 0,
            "Lost transfer publishes its final error and clears pending state");
    }

    private static void CheckThumbnailLifetime(string scratch)
    {
        var image = Path.Combine(scratch, "preview.png");
        var logo = Path.Combine(AppContext.BaseDirectory, "assets", "xiatiao-airdrop.png");
        File.Copy(logo, image, true);
        var old = FileIdentity.Capture(image, DateTimeOffset.Now);
        File.Move(image, image + ".old", true);
        File.Copy(logo, image);
        var current = FileIdentity.Capture(image, DateTimeOffset.Now);
        var corrupt = Path.Combine(scratch, "broken.png");
        File.WriteAllText(corrupt, "not a bitmap");
        var queue = new ThumbnailQueue(Dispatcher.CurrentDispatcher);
        void Drain()
        {
            var elapsed = Stopwatch.StartNew();
            while (!queue.IsIdle)
            {
                if (elapsed.Elapsed.TotalSeconds > 10) throw new TimeoutException("thumbnail dispatcher stalled");
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(5) };
                timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
                timer.Start();
                Dispatcher.PushFrame(frame);
            }
        }
        var bad = FileIdentity.Capture(corrupt, DateTimeOffset.Now);
        queue.Update([old, bad, current]);
        Drain();
        Require(old.Thumbnail == null && bad.Thumbnail == null, "Reject replaced originals and invalid images before presenting thumbnails");
        Require(current.Thumbnail is BitmapSource { IsFrozen: true, PixelWidth: 320 }, "Thumbnail decoder proceeds past a failed tile");
        queue.Update([current], 184);
        queue.Update([current], 58);
        Drain();
        Require(current.Thumbnail is BitmapSource { PixelWidth: 58 }, "Zoom discards stale thumbnail sizes");
        queue.Update([]);
        Require(current.Thumbnail == null, "Leaving the shelf releases decoded thumbnails");
        queue.Update([current]);
        queue.Update([bad]);
        Drain();
        Require(current.Thumbnail == null, "A late decode cannot resurrect a recycled tile");
        queue.Update([current]);
        Drain();
        Require(current.Thumbnail != null, "Returning to a tile decodes it again");
        queue.Update([]);

        using (var model = new AppController(true))
        {
            model.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "asked", id = "unstamped" }));
            model.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "stored", id = "unstamped", folder = scratch, names = new[] { "preview.png" } }));
            queue.Update(model.Files);
            Drain();
            Require(model.Files.Single().Thumbnail == null, "Unverified new receipts never auto-preview");
        }

        var profile = Directory.CreateDirectory(Path.Combine(scratch, "profile")).FullName;
        Store.Write(Path.Combine(profile, "settings.json"), new Preferences { Enabled = false, Folder = scratch });
        Store.Write(Path.Combine(profile, "history.json"), new[] { current });
        using var history = new AppController(false, profile);
        Require(history.Files.Single().Thumbnail == null, "Tray startup reads history without decoding every image");
    }

    private static void CheckVirtualShelf(string scratch)
    {
        using var model = new AppController(true);
        string file = Path.Combine(scratch, "sample.txt");
        File.WriteAllText(file, "test");
        ReceivedItem Row() => new() { FullPath = file, ReceivedAt = DateTimeOffset.Now, Bytes = 4 };
        for (int i = 0; i < 4000; i++) model.Files.Add(Row());
        var window = new XiatiaoWindow(model);
        var list = (ListBox)window.FindName("FileList");
        var view = (FrameworkElement)window.Content;
        void Layout(double width = 860, double height = 900)
        {
            window.ApplyLayout(width);
            view.Measure(new Size(width, height));
            view.Arrange(new Rect(0, 0, width, height));
            view.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
        }
        Layout();
        var shelf = FileMarqueeSelection.FindChild<ShelfPanel>(list) ?? throw new InvalidOperationException("Shelf panel disconnected");
        var first = model.Files[0];
        var last = model.Files[^1];
        Require(shelf.Realized.First() == first && shelf.Realized.Count() is >= 4 and < 50 && shelf.ExtentHeight > 100 * shelf.ViewportHeight,
            "Large shelf creates only a bounded viewport of tiles");
        list.SelectedItems.Add(first);
        list.ScrollIntoView(last);
        Layout();
        Require(shelf.Realized.Contains(last) && !shelf.Realized.Contains(first) && list.SelectedItems.Contains(first),
            "Recycled shelf reveals the last file while preserving selection");
        var page = shelf.Realized.ToArray();
        Require(page.SequenceEqual(model.Files.TakeLast(page.Length)) && page.Length < 50,
            "Recycled tiles map to the correct data after a page jump");
        var through = shelf.Intersecting(list, new Rect(0, 0, 860, shelf.ExtentHeight + 50)).ToArray();
        Require(through.SequenceEqual(model.Files), "Marquee geometry includes rows outside the viewport");
        list.ScrollIntoView(first);
        Layout();
        Require(shelf.Realized.First() == first && list.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem { IsSelected: true },
            "Restored selected tile retains selection");
        list.SelectAll();
        Require(list.SelectedItems.Count == 4000 && shelf.Realized.Count() < 50, "Select all does not generate offscreen containers");
        list.UnselectAll();
        model.Files.Insert(0, Row());
        model.Files.RemoveAt(2);
        model.Files[1] = Row();
        model.Files.Move(3, 4);
        Layout(640, 720);
        Require(shelf.Realized.SequenceEqual(model.Files.Take(shelf.Realized.Count())) && shelf.Realized.Any(),
            "Insert, remove, replace, move and resize preserve visible order");
        shelf.SetVerticalOffset(double.PositiveInfinity);
        Layout(640, 720);
        Require(shelf.Realized.Last() == last, "Compact shelf keeps the last row reachable");
        model.Files.Clear();
        Layout();
        Require(!shelf.Realized.Any() && shelf.VerticalOffset == 0, "Clearing history discards visible tiles and offset");
        model.Files.Add(Row());
        Layout();
        Require(shelf.Realized.Single() == model.Files[0], "First receipt after a reset becomes visible");
        window.Close();
    }
}
