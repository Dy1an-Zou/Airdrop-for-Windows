// SPDX-License-Identifier: MIT
using System.Text.Json;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Winawdl.Xiatiao;

internal static partial class FileInteractionChecks
{
    private static void CheckLiveReceipt(string root)
    {
        using var model = new AppController(true);
        model.Preview(false);
        var folder = Path.Combine(root, "pvt");
        using var message = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "stored.json")));
        var stored = message.RootElement;
        var path = Path.GetFullPath(stored.GetProperty("folder").GetString()!);
        Require(Path.GetDirectoryName(path) == folder && File.ReadAllText(Path.Combine(path, "clip.mov")) == "keep",
            "Streamed Live Photo leaves an existing MOV untouched");
        model.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "asked", id = "live-receipt" }));
        model.HandleEvent(stored);
        Require(!model.HasError && model.Files.Count == 1 && model.Files.Single().IsLivePhoto &&
            LivePhotos.Expand(model.Files).Select(FileIdentity.VerifiedPath).Select(Path.GetFileName)
                .SequenceEqual(new[] { "clip-1.jpg", "clip-1.mov" }),
            "Streaming CPIO .pvt -> engine receipt -> one item with two verified paths, even after renaming");
    }

    private static void CheckLivePhotos(string root)
    {
        Require(LivePhotoMetadataChecks.Run() >= 15, "Read bounded Apple identifiers across JPEG, HEIF and QuickTime");
        Require(LivePhotoPreviewChecks.Run() >= 10, "Preview on demand, stop on drag, preserve verified file locks");
        var folder = Directory.CreateDirectory(Path.Combine(root, "pair")).FullName;
        var dest = Directory.CreateDirectory(Path.Combine(folder, "output")).FullName;
        ReceivedItem Make(string name)
        {
            var path = Path.Combine(folder, name);
            File.WriteAllText(path, "fixture " + name);
            return FileIdentity.Capture(path, DateTimeOffset.Now);
        }
        var a = Make("A.JPG"); var b = Make("A.mov"); var c = Make("other.mov");
        var names = new[] { a.FileName, b.FileName };
        List<ReceivedItem> Group(object pairs) =>
            LivePhotos.Group([a, b, c], JsonSerializer.SerializeToElement(pairs));
        Require(LivePhotos.Group([a, b]).Count == 2, "Same stem is insufficient evidence");
        Require(Group(new object[] { 1, new[] { "else.jpg", b.FileName }, new[] { a.FileName, "../A.mov" } }).Count == 3,
            "Malformed and unrelated bundle hints do not create files");
        Require(Group(new[] { names, new[] { a.FileName, c.FileName } }).Count == 3,
            "One photo cannot belong to two reported bundles");
        var original = b.Identity;
        b.Identity = null;
        Require(Group(new[] { names }).Count == 3, "Never trust old unverified movie paths");
        b.Identity = original;
        using var model = new AppController(true);
        model.Preview(false);
        model.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "asked", id = "paired" }));
        model.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "stored", id = "paired", folder,
            names, identities = new[] { a.Identity, b.Identity }, live = new[] { names } }));
        var still = model.Files.Single();
        Require(still.IsLivePhoto && still.LiveVideo!.FullPath == b.FullPath && still.FullPath == a.FullPath,
            "Receiver's .pvt hint creates one still tile with a movie");
        var history = Path.Combine(folder, "history.json");
        new Store.HistoryTarget(history).Save(LivePhotos.Expand(model.Files).ToArray());
        var flat = Store.LoadHistory(folder, out _, out var damaged);
        Require(!damaged && flat.Count == 2 && flat.Sum(r => r.Bytes) == a.Bytes + b.Bytes &&
            LivePhotos.Group(flat).Single().LiveVideo!.Identity == b.Identity, "History retains both identities across restarts");
        using (var app = new AppController(false, folder))
        {
            Require(app.Files.Count == 1 && app.Files[0].IsLivePhoto, "Application reloads persisted bundle as a single item");
            Require(app.RemoveRecycled([app.Files.Single()]) && app.Files.Single().FullPath == b.FullPath &&
                Store.LoadHistory(folder, out _, out _).Single().LiveGroup == null, "A partial recycle clears the persisted group");
            new Store.HistoryTarget(history).Save(LivePhotos.Expand(model.Files).ToArray());
        }
        var win = new XiatiaoWindow(model);
        var view = (FrameworkElement)win.Content;
        view.Measure(new Size(860, 900)); view.Arrange(new Rect(0, 0, 860, 900)); view.UpdateLayout();
        var list = (ListBox)win.FindName("FileList");
        var tile = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
        list.SelectAll();
        AppChecks.Save(win, 860, 900, Path.Combine(root, "live-photo.png"));
        var drag = new ReceivedFileDrag(list, model.ReportFileError, model.ClearTransientFileError);
        string[] Drag(bool photoOnly = false)
        {
            drag.Begin(tile, new Point(0, 0), photoOnly ? ModifierKeys.Alt : ModifierKeys.None, 1);
            return drag.TakePayload(new Point(200, 200), true, photoOnly)!.GetFileDropList().Cast<string>().ToArray();
        }
        Require(Drag().SequenceEqual(new[] { a.FullPath, b.FullPath }), "CF_HDROP exports both originals in photo-first order");
        Require(Drag(true).SequenceEqual(new[] { a.FullPath }), "Still-only drag omits the movie");
        File.WriteAllText(Path.Combine(dest, "A.mov"), "keep");
        int copied = 0;
        ReceivedFileActions.CopyLivePhoto(still, dest, () => copied++);
        Require(copied == 2 && File.ReadAllText(Path.Combine(dest, "A.mov")) == "keep" &&
            File.ReadAllText(Path.Combine(dest, "A (1).JPG")) == File.ReadAllText(a.FullPath) &&
            File.ReadAllText(Path.Combine(dest, "A (1).mov")) == File.ReadAllText(b.FullPath),
            "A collision on just the movie suffix keeps both copied filenames in sync");
        File.WriteAllText(b.FullPath, "changed");
        try { Drag(); throw new Exception("replaced clip was included"); }
        catch (IOException) { Require(Drag(true).Single() == a.FullPath, "Fail whole drag on stale clip; explicit photo-only drag still works"); }
        try { ReceivedFileActions.CopyLivePhoto(still, dest, () => copied++); throw new Exception("replaced clip was copied"); }
        catch (IOException) { Require(copied == 2 && Directory.GetFiles(dest).Length == 3, "Stale companion cannot leave half a copied pair"); }
        Require(LivePhotos.Group(Store.LoadHistory(folder, out _, out _)).Count == 2,
            "Changed clip is not silently re-paired on launch");
        Require(model.RemoveRecycled([still]) && model.Files.Single().FullPath == b.FullPath,
            "Partial recycling still displays the surviving file");
        Require(model.RemoveHistory(model.Files) && File.Exists(a.FullPath) && File.Exists(b.FullPath),
            "Removing a history item preserves physical originals");
        win.Close();
    }
}
