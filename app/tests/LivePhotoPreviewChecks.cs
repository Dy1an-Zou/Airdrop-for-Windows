// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Winawdl.Xiatiao;

internal static class LivePhotoPreviewChecks
{
    internal static int Run()
    {
        var count = 0;
        void Check(bool condition, string why)
        {
            if (!condition) throw new InvalidOperationException(why);
            count++;
        }
        static bool Rejected(ReceivedItem item)
        {
            try { using var source = new LivePhotoSource(item); return false; }
            catch (IOException) { return true; }
        }
        static bool Locked(string path)
        {
            try { using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read); return false; }
            catch (IOException) { return true; }
        }

        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "checks", "live-preview")).FullName;
        var photo = Path.Combine(root, "实况 #5.jpg");
        var video = Path.ChangeExtension(photo, ".MOV");
        File.WriteAllBytes(photo, "still"u8.ToArray());
        File.WriteAllBytes(video, "\0\0\0\u0014ftypqt  "u8.ToArray());
        var still = FileIdentity.Capture(photo, DateTimeOffset.Now);
        var movie = FileIdentity.Capture(video, still.ReceivedAt);
        Check(Rejected(still), "A single file cannot initiate a preview");
        still.LiveVideo = movie;
        using (var source = new LivePhotoSource(still))
        {
            Check(source.MovieUri.IsFile && source.MovieUri.LocalPath == video, "Preserve local Unicode and # characters");
            Check(Locked(photo) && Locked(video), "Hold both originals through media close");
        }
        Check(!Locked(photo) && !Locked(video), "Release both preview locks");
        var p = new Point(2, 5);
        Check(LivePhotoPreview.Holding(p, p, true) && !LivePhotoPreview.Holding(p, p, false), "A released press never starts a preview");
        Check(!LivePhotoPreview.Holding(p, new Point(p.X + SystemParameters.MinimumHorizontalDragDistance, p.Y), true) &&
              !LivePhotoPreview.Holding(p, new Point(p.X, p.Y - SystemParameters.MinimumVerticalDragDistance), true),
              "Both OLE drag thresholds cancel a held preview");

        using var model = new AppController(true, root);
        model.Files.Add(still);
        model.Files.Add(new ReceivedItem { FullPath = photo });
        var window = new XiatiaoWindow(model);
        try
        {
            var view = (FrameworkElement)window.Content;
            view.Measure(new Size(860, 900)); view.Arrange(new Rect(0, 0, 860, 900)); view.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var list = (ListBox)window.FindName("FileList");
            Check(list.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem &&
                  list.ItemContainerGenerator.ContainerFromIndex(1) is ListBoxItem,
                  "A short shelf must include the final ordinary tile");
            var tile = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            var live = Child<LivePhotoPreview>(tile)!;
            var normal = Child<LivePhotoPreview>(list.ItemContainerGenerator.ContainerFromIndex(1));
            var badge = Child<Button>(live)!;
            Check(live.Visibility == Visibility.Visible && live.DataContext == still && !live.IsPlaying,
                "The paired tile binds its preview without starting playback");
            Check(normal == null, "Ordinary file tiles do not construct media controls");
            Check(!string.IsNullOrWhiteSpace(AutomationProperties.GetName(badge)) && badge.Focusable &&
                  LivePhotoPreview.IsPlayButton(badge) && !LivePhotoPreview.IsPlayButton(live),
                  "The live badge is an accessible action separate from the drag surface");
            list.SelectedItem = still;
            var drag = new ReceivedFileDrag(list, model.ReportFileError, model.ClearTransientFileError);
            Check(!drag.Begin(badge, p, ModifierKeys.None, 1) && drag.TakePayload(new Point(80, 80), true) is null &&
                  drag.Begin(live, p, ModifierKeys.None, 1), "Badge actions bypass OLE while the selected thumbnail remains draggable");
            drag.EndClick();
            model.Files[0] = new ReceivedItem { FullPath = photo };
            model.Files[1] = still;
            view.Measure(new Size(860, 900)); view.Arrange(new Rect(0, 0, 860, 900)); view.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var moved = Child<LivePhotoPreview>(list.ItemContainerGenerator.ContainerFromIndex(1));
            Check(Child<LivePhotoPreview>(list.ItemContainerGenerator.ContainerFromIndex(0)) == null &&
                  moved?.DataContext == still && !moved.IsPlaying, "A recycled tile displays the correct Live Photo controls");
        }
        finally { window.Close(); }

        still.Identity = null;
        Check(Rejected(still), "A missing still identity prevents preview");
        still.Identity = FileIdentity.Capture(photo, still.ReceivedAt).Identity;
        movie.Identity = "changed";
        Check(Rejected(still) && !Locked(photo), "A movie identity mismatch cannot leave the photo locked");
        File.WriteAllText(video, "[playlist]");
        still.Identity = FileIdentity.Capture(photo, still.ReceivedAt).Identity;
        still.LiveVideo = FileIdentity.Capture(video, still.ReceivedAt);
        Check(Rejected(still) && !Locked(video), "Renamed non-movie data is not submitted to the player");
        still.LiveVideo = new ReceivedItem { FullPath = @"\\invalid\share\remote.mov", Identity = "invalid" };
        Check(Rejected(still), "Network paths are rejected before file access");
        return count;
    }

    private static T? Child<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T match) return match;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (Child<T>(VisualTreeHelper.GetChild(parent, i)) is { } found) return found;
        return null;
    }

    // Explicit, local-only decode check. Never call Play, create a window, or persist frames.
    internal static string Probe(ReceivedItem still)
    {
        using var pair = new LivePhotoSource(still);
        var player = new MediaPlayer { Volume = 0, IsMuted = true, ScrubbingEnabled = true };
        var frame = new DispatcherFrame();
        var clock = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        string? status = null, failure = null;
        bool visible = false;
        player.MediaOpened += (_, _) =>
        {
            if (!player.HasVideo || player.NaturalVideoWidth < 1 || player.NaturalVideoHeight < 1 ||
                !player.IsMuted || player.Volume != 0)
            {
                failure = "WPF could not open a muted video track.";
                frame.Continue = false;
                return;
            }
            status = $"WPF MOV {player.NaturalVideoWidth}x{player.NaturalVideoHeight}, audio={player.HasAudio}, muted=true";
            player.Pause();
            player.Position = TimeSpan.FromMilliseconds(180);
        };
        player.MediaFailed += (_, e) =>
        {
            failure = $"WPF MOV decoder unavailable: {e.ErrorException.HResult:X8}";
            frame.Continue = false;
        };
        timer.Tick += (_, _) =>
        {
            if (clock.Elapsed.TotalSeconds > 6) { frame.Continue = false; return; }
            if (status == null) return;
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen()) dc.DrawVideo(player, new Rect(0, 0, 48, 48));
            var bitmap = new RenderTargetBitmap(48, 48, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var pixels = new uint[48 * 48];
            bitmap.CopyPixels(pixels, 48 * 4, 0);
            visible = pixels.Any(pixel => (pixel & 0xFFFFFF) != 0);
            if (visible) frame.Continue = false;
        };
        try
        {
            timer.Start();
            player.Open(pair.MovieUri);
            Dispatcher.PushFrame(frame);
            if (failure != null) throw new InvalidOperationException(failure);
            if (!visible) throw new TimeoutException((status ?? "WPF did not open MOV") + "; no non-black frame rendered.");
            return status + ", decoded-frame=true";
        }
        finally { timer.Stop(); player.Close(); }
    }
}
