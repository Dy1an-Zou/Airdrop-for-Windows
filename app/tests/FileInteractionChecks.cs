// SPDX-License-Identifier: MIT
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Winawdl.Xiatiao;

internal static partial class FileInteractionChecks
{
    private static readonly List<string> Results = new();
    [STAThread]
    public static int Main(string[] args)
    {
        var root = Path.GetFullPath(args.First());
        Directory.CreateDirectory(root);
        try
        {
            if (args is [_, "--multi-radio", var inputs])
            {
                MultiRadioChecks.Run();
                MultiRadioChecks.VerifyPinnedInputs(inputs);
                return 0;
            }
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            if (args is [_, "--preview-gallery", var images]) return RenderGallery(root, images);
            if (args.Length == 3 && args[1] == "--probe-live")
            {
                var rows = JsonSerializer.Deserialize<ReceivedItem[]>(File.ReadAllText(args[2]))!;
                var single = LivePhotos.Group(rows).Single();
                if (rows.Length != 2 || !single.IsLivePhoto) throw new InvalidDataException("Live Photo pairing failed");
                Console.WriteLine(LivePhotoPreviewChecks.Probe(single));
                return 0;
            }
            LanguageChecks.Check(root, Results);
            Require(RadioBackendChecks.Run() == 0, "Radio profiles and confirmed channel reports");
            Require(MultiRadioChecks.Run() > 0, "Multi-card PnP, firmware, launch and stop contracts");
            AppChecks.CheckRadioFault(root, Results);
            CheckReceiveModes(root);
            CheckSending(root);
            CheckDrops(root);
            CheckExplorer(root);
            CheckSettingsPanel(root);
            CheckSendSurface(root);
            CheckGallery(root);
            CheckDragOut(root);
            CheckRepairs(root);
            CheckLivePhotos(root);
            CheckPerformance(root);
            CheckAlerts(root);
            if (args.Contains("--check-live-receipt")) CheckLiveReceipt(root);
            if (args.Contains("--loopback"))
            {
                CheckEngineRecovery(root);
                CheckReceiveConsent(root);
            }
            File.WriteAllText(Path.Combine(root, "checks.json"), JsonSerializer.Serialize(new { passed = true, checks = Results, desktopInputSent = false, radioStarted = false }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"PASS: {Results.Count} checks"); return 0;
        }
        catch (Exception e)
        {
            File.WriteAllText(Path.Combine(root, "checks.json"), JsonSerializer.Serialize(new { passed = false, checks = Results, error = e.ToString() }));
            Console.Error.WriteLine(e); return 1;
        }
    }
    private static void Require(bool value, string message)
    {
        if (!value) throw new Exception(message);
        Results.Add(message);
    }
    private static void CheckSending(string root)
    {
        var first = Path.Combine(root, "first.txt"); var second = Path.Combine(root, "second.txt");
        File.WriteAllText(first, "first payload"); File.WriteAllText(second, "second payload");
        var commands = new List<JsonElement>(); var notifications = 0;
        var sender = new SenderController(value => commands.Add(JsonSerializer.SerializeToElement(value)), (_, _) => notifications++);
        void Event(string id, string state) => sender.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "send", id, state, done = 100, total = 100 }));
        string Start()
        {
            sender.SendCommand.Execute(null);
            return commands.Last().GetProperty("id").GetString()!;
        }
        sender.SetReady(true); sender.BeginLooking();
        sender.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "peer", id = "fixture-peer", name = "Fixture", model = "iPhone" }));
        sender.SelectedPeer = sender.Peers.Single();
        sender.AddFiles(new[] { first, second });
        var id = Start();
        Event("foreign-id", "sent");
        Require(sender.IsSending && sender.Files.Count == 2, "Foreign completion cannot clear the active batch");
        Event(id, "finishing");
        Require(sender.IsSending && sender.Files.Count == 2 && notifications == 0, "Upload completion retains files until receiver acknowledgement");
        sender.CancelCommand.Execute(null);
        Require(sender.Target is { HasAction: false, IsFinishing: true } && commands.Last().GetProperty("do").GetString() == "send",
            "Waiting for a receipt disables both the button and cancellation command");
        Event(id, "sent");
        Require(!sender.IsSending && sender.Files.Count == 0 && notifications == 1, "Acknowledged batch automatically leaves the outgoing queue");
        Require(File.ReadAllText(first) == "first payload" && File.ReadAllText(second) == "second payload", "Successful send preserves source files");
        sender.AddFiles(new[] { second });
        Event(id, "sent");
        Require(sender.Files.Count == 1 && notifications == 1, "Late completion cannot clear newly queued files");
        foreach (var state in new[] { "cancelled", "declined", "refused", "failed" })
        {
            id = Start(); Event(id, state);
            Require(!sender.IsSending && sender.Files.Count == 1 && notifications == 1, $"{state} retains the outgoing files for retry");
        }
        id = Start();
        sender.Files.Add(new OutgoingFile { FullPath = first, Bytes = 13 });
        Event(id, "sent");
        Require(sender.Files.Count == 1 && sender.Files[0].FullPath == first, "Completion removes the submitted snapshot, not unrelated queued files");
        sender.Files.Clear(); sender.AddFiles(new[] { second }); notifications = 1;
        id = Start(); sender.SetReady(false);
        Event(id, "sent");
        Require(!sender.IsSending && sender.Files.Count == 1 && notifications == 1, "Connection loss retains the queue and ignores late success");
        sender.SetReady(true);
        sender.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "peer", id = "fixture-peer", name = "Fixture" }));
        sender.SelectedPeer = sender.Peers.Single();
        id = Start();
        sender.CancelCommand.Execute(null);
        Event(id, "finishing");
        Event(id, "sent");
        Require(sender.Target?.WasSent == true && sender.Files.Count == 0 && notifications == 2,
            "Successful receipt wins a cancellation race");
        sender.AddFiles([second]);
        id = Start();
        Event(id, "finishing");
        Event(id, "unknown");
        Require(!sender.IsSending && sender.Target is { DeliveryUnknown: true, HasAction: false } &&
                sender.StatusText == L.T("已上传，送达状态未知") && !sender.CanSend && notifications == 2,
            "Unconfirmed delivery never pretends to be a cancellation or invites an immediate retry");
        sender.DismissSelection();
        Require(sender.Files.Count == 0 && File.Exists(second), "Dismiss unconfirmed delivery without keeping a stale draft");
    }

    private static DataObject FileData(params string[] files) => new(DataFormats.FileDrop, files);
    private static void CheckDrops(string root)
    {
        var commands = new List<JsonElement>();
        var sender = new SenderController(value => commands.Add(JsonSerializer.SerializeToElement(value)), (_, _) => { });
        var first = Path.Combine(root, "first.txt"); var second = Path.Combine(root, "second.txt");
        var opened = 0;
        var dropped = FileDropInput.Receive(sender, FileData(first, second), DragDropEffects.Copy | DragDropEffects.Move, () => opened++);
        Require(dropped == DragDropEffects.Copy && opened == 1 && sender.Files.Select(f => f.FullPath).SequenceEqual(new[] { first, second }), "External multi-file drop queues real paths and opens sender");
        FileDropInput.Receive(sender, FileData(first), DragDropEffects.Copy);
        Require(sender.Files.Count == 2, "Repeated drop deduplicates file paths");
        Require(FileDropInput.Receive(sender, new DataObject(DataFormats.Text, first), DragDropEffects.Copy) == DragDropEffects.None, "Plain text is not treated as an Explorer file drop");
        Require(FileDropInput.Receive(sender, FileData(first), DragDropEffects.Move) == DragDropEffects.None, "Move-only drag is not accepted as a copy");
        var duplicateFolder = Path.Combine(root, "duplicate"); Directory.CreateDirectory(duplicateFolder);
        var duplicate = Path.Combine(duplicateFolder, "first.txt"); File.WriteAllText(duplicate, "duplicate name");
        var third = Path.Combine(root, "third.txt"); File.WriteAllText(third, "third payload");
        Require(FileDropInput.Receive(sender, FileData(third, duplicate), DragDropEffects.Copy) == DragDropEffects.None && sender.Files.Count == 2, "Invalid filename collision rejects the whole dropped batch");
        Require(FileDropInput.Receive(sender, FileData(third, root), DragDropEffects.Copy) == DragDropEffects.None && sender.Files.Count == 2, "Folder mixed with files leaves the queue unchanged");
        var own = FileData(third); own.SetData(ReceivedFileDrag.SourceFormat, true);
        Require(FileDropInput.Receive(sender, own, DragDropEffects.Copy, () => opened++) == DragDropEffects.None && opened == 1, "Dragging out over our main window does not reopen sender");
        Require(FileDropInput.Receive(sender, own, DragDropEffects.Copy) == DragDropEffects.Copy && sender.Files.Count == 3, "Received files can be dropped into an already open send window");
        sender.SetReady(true); sender.BeginLooking();
        sender.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "peer", id = "peer", name = "Fixture" }));
        sender.SelectedPeer = sender.Peers.Single(); sender.SendCommand.Execute(null);
        Require(!FileDropInput.Accepts(sender, FileData(first), DragDropEffects.Copy, false), "Busy sender advertises no-drop feedback");
        Require(FileDropInput.Receive(sender, FileData(first), DragDropEffects.Copy) == DragDropEffects.None && sender.Files.Count == 3, "Drop during transmission cannot mutate the batch");
        sender.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "send", id = commands.Last().GetProperty("id").GetString(), state = "sent" }));
        Require(sender.Files.Count == 0, "Dropped files use the same acknowledged-send queue cleanup");
        var window = new SendWindow(sender);
        Require(window.AllowDrop, "The actual send window enables Windows drops");
        window.Close();
    }

    private static void CheckDragOut(string root)
    {
        using var model = new AppController(true);
        foreach (var name in new[] { "first.txt", "second.txt" })
            model.Files.Add(FileIdentity.Capture(Path.Combine(root, name), DateTimeOffset.Now));
        var window = new XiatiaoWindow(model);
        AppChecks.Save(window, 860, 900, Path.Combine(root, "received-drag-ready.png"));
        Require(window.AllowDrop, "The actual main window enables Windows drops");
        var list = (ListBox)window.FindName("FileList");
        var tile = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
        var drag = new ReceivedFileDrag(list, model.ReportFileError, model.ClearTransientFileError);
        var origin = new Point(10, 10); var far = new Point(10 + SystemParameters.MinimumHorizontalDragDistance + 2, 10);
        list.SelectAll();
        Require(drag.Begin(tile, origin, ModifierKeys.None, 1), "Press on selected tile defers collapse of multi-selection");
        Require(drag.TakePayload(new Point(11, 10), true) is null && list.SelectedItems.Count == 2, "Small mouse movement keeps selection without starting drag");
        var data = drag.TakePayload(far, true)!;
        Require(data is not null && data.GetFileDropList().Cast<string>().SequenceEqual(new[] { Path.Combine(root, "first.txt"), Path.Combine(root, "second.txt") }), "Multi-selection creates native CF_HDROP with actual full file paths");
        Require(!drag.EndClick() && list.SelectedItems.Count == 2 && model.Files.All(f => File.Exists(f.FullPath)), "Finished drag preserves selection, history and original files");
        drag.Begin(tile, origin, ModifierKeys.None, 1); drag.EndClick();
        Require(list.SelectedItems.Count == 1 && list.SelectedItem == model.Files[0], "Click without drag still collapses selection normally");
        drag.Begin(tile, origin, ModifierKeys.None, 1);
        Require(drag.TakePayload(far, false) is null, "Released button cannot start a stale drag");
        Require(!drag.Begin(list, origin, ModifierKeys.None, 1) && drag.TakePayload(far, true) is null, "Blank-space gestures stay available for marquee selection");
        Require(!drag.Begin(tile, origin, ModifierKeys.None, 2) && drag.TakePayload(far, true) is null, "Double-click remains open-file interaction");
        Require(!drag.Begin(tile, origin, ModifierKeys.Control, 1), "Ctrl selection is left to normal list selection handling");
        drag.EndClick(); list.SelectAll();
        var missing = new ReceivedItem { FullPath = Path.Combine(root, "missing.txt") }; model.Files.Add(missing); list.SelectAll();
        drag.Begin(tile, origin, ModifierKeys.None, 1);
        try { drag.TakePayload(far, true); throw new Exception("Missing source was advertised as draggable"); }
        catch (FileNotFoundException error)
        {
            model.ReportFileError(error);
            Require(model.ErrorText.Contains("missing.txt") && model.ErrorText.Contains("接收记录仍保留"),
                "Missing source blocks partial drag and names the missing file in the current language");
        }
        list.SelectedItem = model.Files[0];
        list.UnselectAll();
        Require(!model.HasError && model.Files.Contains(missing), "Selection change clears a drag error without removing history");
        window.Close();
    }

    private static void CheckAlerts(string root)
    {
        const string name = "已移动 {1} 测试.zip";
        var data = Path.Combine(root, "alert-fixture");
        var missing = new ReceivedItem { FullPath = Path.Combine(data, name), Bytes = 10 };
        var present = FileIdentity.Capture(Path.Combine(root, "first.txt"), DateTimeOffset.Now);
        Store.Write(Path.Combine(data, "history.json"), new[] { missing, present });
        Require(!Store.LoadPreferences(data, out var lostSettings).Enabled && lostSettings,
            "Missing settings in an existing profile pause receiving");
        Store.Write(Path.Combine(data, "settings.json"), new Preferences { Folder = data, Enabled = false });
        var original = File.ReadAllBytes(Path.Combine(data, "history.json"));
        using var model = new AppController(false, data);
        string RuntimeError() => Store.Read(Path.Combine(data, "runtime-state.json"), new JsonElement()).GetProperty("error").GetString()!;
        var window = new XiatiaoWindow(model);
        var list = (ListBox)window.FindName("FileList");
        var banner = (Border)window.FindName("ErrorBanner");
        var dismiss = (Button)window.FindName("DismissErrorButton");
        // The native window has loaded its bound history before an item can be opened.
        AppChecks.Save(window, 860, 900, Path.Combine(root, "shelf-loaded.png"));
        list.SelectedIndex = 0;
        Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
        Require(list.SelectedItem == model.Files[0] && !model.Files[0].Exists && !model.HasError,
            "The missing tile is selected and its initial binding has settled");
        void Fail() => model.OpenFileCommand.Execute(model.Files[0]);
        Fail();
        Require(model.HasError && model.ErrorText.Contains(name) && RuntimeError() == model.ErrorText,
            "A missing item reports the correct file immediately, before presentation");
        AppChecks.Save(window, 860, 900, Path.Combine(root, "alert-zh.png"));
        Require(banner.Visibility == Visibility.Visible && model.ErrorText.Contains(name) &&
                !model.ErrorText.Contains(data) && RuntimeError() == model.ErrorText,
            "Opening missing file shows a localized, short banner and records the same visible error");
        Require(dismiss.Command == model.DismissErrorCommand && dismiss.ActualWidth >= 28 && dismiss.ActualHeight >= 28,
            "The offscreen WPF dismiss control is laid out and connected to the actual command");
        dismiss.Command.Execute(null);
        AppChecks.Save(window, 860, 900, Path.Combine(root, "alert-cleared.png"));
        Require(banner.Visibility == Visibility.Collapsed && !model.HasError && RuntimeError() == "",
            "Dismissal removes the space and clears the persisted diagnostic, with no restart");
        Fail();
        list.SelectedIndex = 1;
        Require(!model.HasError && RuntimeError() == "", "Selecting another file clears the previous warning");
        model.ShowFileCommand.Execute(model.Files[0]);
        model.Language = "en";
        AppChecks.Save(window, 640, 720, Path.Combine(root, "alert-en.png"));
        Require(model.ErrorText.Contains(name) && model.ErrorText.Contains("Could not find") && model.ErrorText == RuntimeError(),
            "A failed reveal follows language changes without interpreting braces in a user file name");
        model.Language = "zh-CN";
        model.FileAction(() => ReceivedFileActions.RegularFile(present.FullPath));
        Require(!model.HasError && RuntimeError() == "", "A successful file retry clears a stale error");
        Fail();
        var frame = new DispatcherFrame();
        var limit = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        limit.Tick += (_, _) => frame.Continue = false;
        model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(model.HasError) && !model.HasError) frame.Continue = false; };
        limit.Start();
        Dispatcher.PushFrame(frame);
        limit.Stop();
        Require(!model.HasError && RuntimeError() == "", "Real dispatcher timeout expires the file warning");
        var copies = Directory.CreateDirectory(Path.Combine(data, "copies"));
        var summary = (TextBlock)window.FindName("FileSelectionSummary");
        list.SelectAll();
        var partial = window.Dispatcher.InvokeAsync(() => window.CopyToFolderAsync(
            new[] { model.Files[1], model.Files[0] }, copies.FullName)).Task.Unwrap();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!partial.IsCompleted && DateTime.UtcNow < deadline)
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
        if (!partial.IsCompleted) throw new TimeoutException("Partial-copy check did not finish");
        partial.GetAwaiter().GetResult();
        Require(model.ErrorText.Contains("已复制 1 个文件") && model.ErrorText.Contains(name) &&
                !summary.Text.Contains("正在复制") && list.IsEnabled && File.Exists(Path.Combine(copies.FullName, "first.txt")),
            "Real partial copy restores the shelf, reports the correct count and keeps the successfully copied file");
        model.DismissErrorCommand.Execute(null);
        Require(original.SequenceEqual(File.ReadAllBytes(Path.Combine(data, "history.json"))) && model.Files.Count == 2,
            "Dismissal, timeout and selection leave history byte-for-byte unchanged");
        var obstruction = Directory.CreateDirectory(Path.Combine(data, "history.json.tmp"));
        try
        {
            Require(!model.RemoveHistory(new[] { model.Files[0] }) && model.Files.Count == 2 &&
                    model.ErrorText.Contains("未能保存") && original.SequenceEqual(File.ReadAllBytes(Path.Combine(data, "history.json"))),
                "A failed history write cannot remove items in memory or report success");
            model.ClearHistoryCommand.Execute(null);
            Require(model.Files.Count == 2 && model.HasError, "Clear-all also preserves the shelf when storage fails");
        }
        finally { obstruction.Delete(); }
        model.DismissErrorCommand.Execute(null);
        Require(model.RemoveHistory(new[] { model.Files[0] }) && model.Files.Count == 1 &&
                Store.Read(Path.Combine(data, "history.json"), Array.Empty<ReceivedItem>()).Single().FullPath == present.FullPath &&
                File.Exists(present.FullPath), "Successful retry persists only the intended history change and keeps the file");
        window.Close();

        using var receiver = new AppController(true);
        receiver.Preview(false);
        void Receive(string id)
        {
            receiver.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "asked", id }));
            receiver.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "stored", id, folder = root, names = new[] { "first.txt" } }));
        }
        receiver.ReportFileError(new FileNotFoundException("missing", name));
        Receive("fresh");
        Require(!receiver.HasError && receiver.Files.Count == 1 && receiver.StatusDetail == "文件已收到，可以继续发送。",
            "A verified new receipt cannot display an earlier missing ZIP error");
        receiver.ReportFileError(new IOException("stale"));
        receiver.ReportFileError("已复制 {0} 个文件。其余文件复制失败：{1}", 2, new FileNotFoundException("missing", name));
        Receive("next");
        receiver.ReportFileError("a newer transient warning");
        receiver.ClearTransientFileError();
        Require(receiver.ErrorText.Contains("已复制 2 个文件") && receiver.ErrorText.Contains(name),
            "A partial-copy result survives the old timeout and unrelated incoming work");
        receiver.DismissErrorCommand.Execute(null);
        Require(!receiver.HasError && receiver.Files.Count == 2, "Partial result can be acknowledged without changing received files");
        void Start(string id)
        {
            receiver.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "asked", id, files = new[] { new { name = id } } }));
            receiver.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "incoming", id, done = 1, total = 10 }));
        }
        Start("one"); Start("two");
        receiver.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "lost", id = "two", reason = "fixture" }));
        Require(receiver.Pending.Count == 1 && receiver.StatusDetail == "one" && receiver.HasError,
            "An interrupted batch yields status back to the other active transfer");
        receiver.DismissErrorCommand.Execute(null);
        receiver.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "stored", id = "one", folder = root,
            names = new[] { "first.txt", "never-stored.txt" } }));
        Require(receiver.Pending.Count == 0 && receiver.StatusText == "接收已开启" && receiver.Files.Count == 2 &&
                receiver.ErrorText.Contains("未能确认") && !receiver.StatusDetail.Contains("文件已收到"),
            "A missing member ends progress without claiming a successful batch");
        receiver.DismissErrorCommand.Execute(null);
        receiver.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "lost", id = "two", reason = "late" }));
        Require(!receiver.HasError, "A duplicate terminal event cannot revive a dismissed error");
    }
}
