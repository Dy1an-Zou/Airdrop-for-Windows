// SPDX-License-Identifier: MIT
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Winawdl.Xiatiao;

internal static partial class FileInteractionChecks
{
    // Read explicitly supplied local pictures for visual QA only. There are no
    // sample photos, fixture directories or preview assets in the application.
    private static int RenderGallery(string root, string images)
    {
        var source = Directory.EnumerateFiles(images, "*.jpg").Order().Take(21).ToArray();
        if (source.Length < 12) throw new ArgumentException("Provide at least twelve JPEG files");
        using var model = new AppController(true);
        model.Preview(false);
        model.DeviceName = "书房的电脑";
        model.Sender.Preview();
        model.Sender.Peers.Add(new ApplePeer { Id = "pad", Name = "会议室的 iPad", Model = "iPad" });
        string[] senders = ["我的 iPhone", "客厅的 Mac", "我的 iPhone"];
        var now = DateTimeOffset.Now;
        for (int i = 0; i < source.Length; ++i)
        {
            var batch = i < 9 ? 0 : i < 13 ? 1 : 2;
            var row = FileIdentity.Capture(source[i], now.AddHours(-4 * batch));
            row.SenderName = senders[batch];
            row.BatchId = batch.ToString();
            model.Files.Add(row);
        }
        var window = new XiatiaoWindow(model);
        var thumbnails = new ThumbnailQueue(window.Dispatcher);
        var original = DesktopTheme.Dark;
        var originalMode = DesktopTheme.Mode;
        var errors = new StringWriter();
        System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Add(new System.Diagnostics.TextWriterTraceListener(errors));
        string Image(string name) => Path.Combine(root, name + ".png");
        void Capture(string name, int width = 860, int height = 720)
        {
            var content = (FrameworkElement)window.Content;
            window.ApplyLayout(width);
            content.Measure(new Size(width, height));
            content.Arrange(new Rect(0, 0, width, height));
            content.UpdateLayout();
            // Offscreen controls intentionally have IsVisible=false. Feed the real
            // decoder the same realized tiles without opening a native window.
            var panel = FileMarqueeSelection.FindChild<ShelfPanel>(window.FileList)!;
            var visible = panel.Realized.ToArray();
            thumbnails.Update(visible, window.GalleryViewIndex switch { 0 => 184, 1 => 100, 2 => 58, _ => 48 });
            var end = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < end && !thumbnails.IsIdle)
                window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            if (visible.Length == 0 || visible.Any(r => r.Thumbnail == null)) throw new IOException("Preview decoding failed");
            AppChecks.Save(window, width, height, Image(name));
        }
        try
        {
            DesktopTheme.Apply(false);
            model.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "asked", id = "preview", sender = "林的 iPhone",
                waits = true, files = new[] { new { name = "一张图片.jpg" }, new { name = "第二张.jpg" }, new { name = "第三张.jpg" } } }));
            Capture("medium");
            var offer = model.Invitation ?? throw new InvalidOperationException("Missing invitation");
            var notification = new InvitationWindow(offer);
            AppChecks.Save(notification, 364, 132, Image("notice"));
            notification.Dismiss();
            model.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "answered", id = "preview", how = "accepted" }));
            model.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "incoming", id = "preview", done = 42, total = 100 }));
            Capture("receiving");
            model.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "lost", id = "preview", reason = "link changed" }));
            window.ShowSettings();
            window.Settings!.LightTheme.IsChecked = true;
            AppChecks.Save(window, 860, 720, Image("settings-light"), 2);
            window.DismissSettings();
            window.SetGalleryView(0); Capture("large");
            window.SetGalleryView(2); Capture("small");
            window.SetGalleryView(3); Capture("list");
            window.SetGalleryView(1);
            DesktopTheme.Apply(true);
            Capture("dark");
            window.ShowSettings();
            window.Settings!.DarkTheme.IsChecked = true;
            AppChecks.Save(window, 860, 720, Image("settings-dark"), 2);
            window.DismissSettings();
            AppChecks.Save(window, 860, 720, Image("dark-2x"), 2);
            if (window.Category0.Foreground.ToString() != window.FindResource("LabelOnSelectionBrush").ToString())
                throw new InvalidOperationException("Sidebar labels must follow the dark color palette");
            Capture("compact", 640, 480);
            var receipt = new InvitationWindow(model.Files.Take(3).ToArray(), () => { });
            AppChecks.Save(receipt, 364, 156, Image("received"));
            receipt.Dismiss();
        }
        finally { thumbnails.Update([]); DesktopTheme.Select(originalMode); DesktopTheme.Apply(original); window.Close(); }
        File.WriteAllText(Path.Combine(root, "binding-errors.txt"), errors.ToString());
        return errors.ToString().Contains("Error:") ? 1 : 0;
    }
}
