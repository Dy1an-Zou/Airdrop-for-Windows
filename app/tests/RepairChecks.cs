// SPDX-License-Identifier: MIT
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Winawdl.Xiatiao;

internal static partial class FileInteractionChecks
{
    private sealed class TestStartup(bool initial) : ILoginStartup
    {
        public bool Reject;
        public int Writes;
        private bool _enabled = initial;
        public bool Enabled
        {
            get => _enabled;
            set
            {
                Writes++;
                if (Reject) throw new UnauthorizedAccessException("Startup fixture");
                _enabled = value;
            }
        }
    }

    private static void CheckStartupCommit(string root)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "login")).FullName;
        var prefs = Path.Combine(dir, "settings.json");
        foreach (var initial in new[] { true, false })
        {
            Store.Write(prefs, new Preferences { Name = "Login", Folder = dir, Enabled = false, AutoStart = initial });
            var startup = new TestStartup(initial);
            using var model = new AppController(false, dir, new NoRadio(), startup);
            var block = Directory.CreateDirectory(prefs + ".tmp");
            try { model.AutoStart = !initial; }
            finally { block.Delete(); }
            Require(model.HasError && model.AutoStart == initial && startup.Writes == 0 && startup.Enabled == initial &&
                Store.LoadPreferences(dir, out _).AutoStart == initial,
                "Failed preference save leaves Windows startup unchanged " + initial);
            startup.Reject = true;
            model.AutoStart = !initial;
            Require(model.AutoStart == initial && startup.Enabled == initial && Store.LoadPreferences(dir, out _).AutoStart == initial,
                "Registry refusal rolls back the startup preference " + initial);
            startup.Reject = false;
            model.AutoStart = !initial;
            Require(!model.HasError && model.AutoStart != initial && startup.Enabled != initial && Store.LoadPreferences(dir, out _).AutoStart != initial,
                "Retry synchronizes Windows startup with the profile " + initial);
        }
    }
    private sealed class NoRadio : IRadioControl
    {
        public int Starts;
        public event Action<string,string>? StateChanged;
        public Task StartAsync() { Starts++; return Task.CompletedTask; }
        public void Fail() => StateChanged?.Invoke("error", "test adapter unavailable");
        public Task StopAsync() { StateChanged?.Invoke("off", "stopped"); return Task.CompletedTask; }
        public void Dispose() { }
    }

    private static void CheckEngineRecovery(string root)
    {
        var log = Path.Combine(root, "loopback-state", "receiver.log");
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        File.WriteAllText(log, new string('x', 999995));
        AppChecks.CheckTransfer(root, Results);
        var lines = File.ReadAllText(log);
        Require(File.Exists(log + ".previous") && lines.Contains("response /Upload 200") &&
            !lines.Contains("Local check") && !lines.Contains("loopback-payload") && !lines.Contains("虾条回环验证") &&
            !lines.Contains("::1") && !lines.Contains(root), "Live transfer rotates the receiver log and excludes device, path, address and filename");
        var blocked = Directory.CreateDirectory(Path.Combine(root, "blocked-log")).FullName;
        Directory.CreateDirectory(Path.Combine(blocked, "loopback-state", "receiver.log"));
        int selected;
        using (var held = ReceiverPorts.Reserve())
        {
            var first = ((System.Net.IPEndPoint)held.LocalEndPoint!).Port;
            if (first != ReceiverPorts.Preferred) selected = first;
            else
            {
                using var alternate = ReceiverPorts.Reserve();
                selected = ((System.Net.IPEndPoint)alternate.LocalEndPoint!).Port;
            }
        }
        var state = RadioHost.EncodeState("on", "ready", out _, selected);
        using (var doc = JsonDocument.Parse(state))
            Require(selected is 18771 or 28771 && ReceiverPorts.Read(doc.RootElement) == selected,
                "A bound preferred port switches to one permitted alternate and the radio frame carries that exact port");
        static bool Rejects(int value)
        {
            try { ReceiverPorts.Read(JsonSerializer.SerializeToElement(new { port = value })); return false; }
            catch (IOException) { return true; }
        }
        Require(new[] { 0, 5353, 65535 }.All(Rejects), "Only the program's fixed receiving ports are accepted");
        AppChecks.CheckTransfer(blocked, Results, selected);
        Require(File.Exists(Path.Combine(blocked, "loopback.json")), "A real upload succeeds and the receiver exits with an unwritable log");
        CheckLiveSettings(Path.Combine(root, "ack"));
    }

    private static void CheckLiveSettings(string root)
    {
        var receive = Directory.CreateDirectory(Path.Combine(root, "receive")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
        var prefs = Path.Combine(root, "settings.json");
        Store.Write(prefs, new Preferences { Name = "Before", Folder = receive, Enabled = false });
        using var vm = new AppController(false, root, new NoRadio());
        using var process = new ReceiverProcess();
        // Supply the real loopback child without touching the machine's radio or introducing a production test switch.
        var field = typeof(AppController).GetField("_receiver", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        using var started = new ManualResetEventSlim();
        process.Event += msg =>
        {
            if (msg.GetProperty("event").GetString() == "receiving" && msg.GetProperty("on").GetBoolean()) started.Set();
        };
        process.Start("Before", receive, root, loopback: true, port: 0);
        try
        {
            if (!started.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Settings fixture did not start");
            field.SetValue(vm, process);
            void Apply(string key, string value)
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var task = dispatcher.InvokeAsync(() => vm.ApplySettingAsync(key, value)).Task.Unwrap();
                var until = DateTime.UtcNow.AddSeconds(15);
                while (!task.IsCompleted && DateTime.UtcNow < until)
                    dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
                if (!task.IsCompleted) throw new TimeoutException("No settings acknowledgement");
                task.GetAwaiter().GetResult();
            }
            var block = Directory.CreateDirectory(prefs + ".tmp");
            try
            {
                Apply("name", "After");
                var first = process.ChangeAsync("folder", receive).GetAwaiter().GetResult();
                Require(vm.HasError && first.GetProperty("name").GetString() == "Before" && vm.DeviceName == "Before",
                    "A failed save after real name acknowledgement restores the child and UI");
                Apply("folder", other);
                var second = process.ChangeAsync("name", "Before").GetAwaiter().GetResult();
                Require(vm.HasError && second.GetProperty("folder").GetString() == receive && vm.SaveFolder == receive,
                    "A failed save after real folder acknowledgement restores the child and UI");
            }
            finally { block.Delete(); }
            var incoming = Path.Combine(other, "in-flight.txt");
            File.WriteAllText(incoming, "new");
            var expected = FileIdentity.Capture(incoming, DateTimeOffset.Now);
            vm.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "asked", id = "during" }));
            vm.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "stored", id = "during", folder = other,
                names = new[] { "in-flight.txt" }, identities = new[] { expected.Identity } }));
            Require(vm.SaveFolder == receive && FileIdentity.VerifiedPath(vm.Files.Single()) == incoming,
                "A receipt started before folder rollback is recorded without changing the restored preference");
            vm.Language = "en";
            var disk = Store.LoadPreferences(root, out var damaged);
            Require(!damaged && disk.Name == "Before" && disk.Folder == receive, "Later saves cannot resurrect rolled-back receiver changes");
            vm.Language = "zh-CN";
            Apply("name", "After");
            Apply("folder", other);
            var state = process.ChangeAsync("name", "After").GetAwaiter().GetResult();
            using var restarted = new AppController(false, root, new NoRadio());
            Require(!vm.HasError && restarted.DeviceName == "After" && restarted.SaveFolder == other &&
                state.GetProperty("folder").GetString() == other, "UI, restart and live child agree on the committed settings");
            var window = new XiatiaoWindow(vm);
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var change = dispatcher.InvokeAsync(() =>
                {
                    window.ShowSettings();
                    var sheet = window.Settings!;
                    sheet.DeviceField.Text = "First edit";
                    sheet.SaveName();
                    sheet.DeviceField.Text = "Last edit";
                    window.DismissSettings();
                    window.ShowSettings();
                    Require(window.Settings!.DeviceField.Text == "Last edit",
                        "Reopening Settings reflects the latest queued name");
                    window.DismissSettings();
                    // The following folder command must run after the name.
                    return vm.ApplySettingAsync("folder", other);
                }).Task.Unwrap();
                var until = DateTime.UtcNow.AddSeconds(15);
                while (!change.IsCompleted && DateTime.UtcNow < until)
                    dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
                if (!change.IsCompleted) throw new TimeoutException("Name queue did not drain");
                change.GetAwaiter().GetResult();
                var live = process.ChangeAsync("folder", other).GetAwaiter().GetResult();
                Require(!vm.HasError && vm.DeviceName == "Last edit" && Store.LoadPreferences(root, out _).Name == "Last edit" &&
                    live.GetProperty("name").GetString() == "Last edit",
                    "Rapid rename then close commits the final edit to UI, disk and the receiver");
            }
            finally { window.Close(); }
        }
        finally
        {
            field.SetValue(vm, null);
            process.StopAsync().GetAwaiter().GetResult();
        }
    }

    private static void CheckFileShutdown(string root)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "file-shutdown")).FullName;
        var still = Path.Combine(dir, "photo.jpg");
        var clip = Path.Combine(dir, "photo.mov");
        File.WriteAllText(still, "image");
        File.WriteAllBytes(clip, new byte[1024 * 1024]);
        var destination = Directory.CreateDirectory(Path.Combine(dir, "result")).FullName;
        var dispatcher = Dispatcher.CurrentDispatcher;
        foreach (var recycle in new[] { false, true })
        {
            using var model = new AppController(true);
            var row = FileIdentity.Capture(still, DateTimeOffset.Now);
            row.LiveVideo = FileIdentity.Capture(clip, DateTimeOffset.Now);
            model.Files.Add(row);
            var window = new XiatiaoWindow(model);
            using var release = new ManualResetEventSlim();
            var calls = new List<string>();
            var task = dispatcher.InvokeAsync(async () =>
            {
                var worker = recycle ? window.RecycleRowsAsync([row], file =>
                {
                    if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                    calls.Add(file.FullPath);
                }) : window.CopyToFolderAsync([row], destination);
                var exit = model.ShutdownAsync();
                Require((worker.IsCompleted && !recycle) || (!exit.IsCompleted && model.FileOperationBusy),
                    "Exit cannot interrupt an active file operation " + recycle);
                release.Set();
                Require(await exit && worker.IsCompletedSuccessfully, "File work commits before shutdown " + recycle);
            }).Task.Unwrap();
            try
            {
                var until = DateTime.UtcNow.AddSeconds(12);
                while (!task.IsCompleted && DateTime.UtcNow < until)
                    dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
                if (!task.IsCompleted) throw new TimeoutException("File work did not drain");
                task.GetAwaiter().GetResult();
                if (recycle)
                    Require(calls.SequenceEqual([still, clip]) && model.Files.Count == 0 && File.Exists(still) && File.Exists(clip),
                        "Exit waits for both simulated recycle moves and the history update");
                else
                    Require(Directory.GetFiles(destination).Length == 2 && File.ReadAllText(Path.Combine(destination, "photo.jpg")) == "image"
                        && new FileInfo(Path.Combine(destination, "photo.mov")).Length == 1024 * 1024,
                        "Exit waits for both copied Live Photo components without temporary files");
            }
            finally { release.Set(); window.Close(); }
        }
    }

    private static void CheckRepairs(string root)
    {
        CheckStartupCommit(root);
        CheckFileShutdown(root);
        var dir = Directory.CreateDirectory(Path.Combine(root, "repair")).FullName;
        string PathOf(string name) => Path.Combine(dir, name);
        static bool Refused(Action action)
        {
            try { action(); return false; }
            catch (IOException) { return true; }
        }
        var data = PathOf("sample.txt");
        File.WriteAllText(data, "first");
        var original = FileIdentity.Capture(data, DateTimeOffset.Now);
        var commands = new List<JsonElement>();
        var sender = new SenderController(value => commands.Add(JsonSerializer.SerializeToElement(value)), (_, _) => {});
        void Event(object msg) => sender.HandleEvent(JsonSerializer.SerializeToElement(msg));
        sender.SetReady(true);
        sender.BeginLooking();
        Require(!sender.IsLooking, "Search is not confirmed before an engine reply");
        Event(new { @event = "looking", on = false, why = "search_unavailable" });
        sender.SearchCommand.Execute(null);
        Event(new { @event = "looking", on = true });
        Require(sender.IsLooking && commands.Count == 2, "One click retries failed discovery");
        Event(new { @event = "peer", id = "here", name = "Local fixture" });
        sender.SelectedPeer = sender.Peers.Single();
        sender.AddFiles([data]);
        File.Move(data, PathOf("kept.txt"));
        File.WriteAllText(data, "other");
        sender.SendCommand.Execute(null);
        Require(!sender.IsSending && commands.Count == 2 && sender.Files.Count == 1, "Replacement of a queued file never submits a send");
        var copies = Directory.CreateDirectory(PathOf("copies")).FullName;
        Require(Refused(() => ReceivedFileActions.CopyTo(original, copies)) && !Directory.EnumerateFiles(copies).Any(),
            "Replacing a received file with a same-size namesake blocks copying");
        var sink = new RecycleFiles.RecycleSink { Record = original };
        Require(sink.PreDeleteItem(0x80, IntPtr.Zero) < 0 && sink.IdentityRejected && File.Exists(data),
            "Shell pre-delete vetoes a replaced target without moving any files");
        var legacy = new ReceivedItem { FullPath = data, Bytes = 5 };
        Require(Refused(() => FileIdentity.VerifiedPath(legacy)), "A legacy row must be confirmed before use");
        var active = FileIdentity.Capture(data, DateTimeOffset.Now);
        File.WriteAllText(data, "again");
        Require(Refused(() => FileIdentity.VerifiedPath(active)), "In-place edits with identical length invalidate a received record");
        sender.Files.Clear();
        sender.AddFiles([data]);
        sender.SendCommand.Execute(null);
        Require(sender.IsSending && Refused(() => File.WriteAllText(data, "wrong")),
            "Queued content stays read-locked while the recipient decides");
        var sent = commands.Last();
        Require(sent.GetProperty("identities")[0].GetString() == FileIdentity.Capture(data, DateTimeOffset.Now).Identity,
            "Desktop emits the actual open-handle identity");
        File.WriteAllText(PathOf("send.json"), sent.GetRawText());
        Event(new { @event = "send", id = sent.GetProperty("id").GetString(), state = "cancelled" });
        using (File.Open(data, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Require(!sender.IsSending && sender.Files.Count == 1, "Cancellation releases the read lock and retains the queue");
        sender.SetReady(false);
        sender.SetReady(true);
        Require(!sender.IsLooking && commands.Last().GetProperty("on").GetBoolean(),
            "Interface recovery requests a fresh discovery acknowledgement");
        sender.SetReady(false);
        sender.EndLooking();
        var closed = commands.Count;
        sender.SetReady(true);
        Require(!sender.IsLooking && commands.Count == closed, "Closing search while disconnected prevents restarting it");
        var markSource = PathOf("marked.txt");
        File.WriteAllText(markSource, "marked");
        const string zone = ":Zone.Identifier";
        File.WriteAllText(markSource + zone, "[ZoneTransfer]\r\nZoneId=3\r\n");
        File.WriteAllText(Path.Combine(copies, "marked.txt"), "keep");
        var marked = FileIdentity.Capture(markSource, DateTimeOffset.Now);
        var copied = ReceivedFileActions.CopyTo(marked, copies);
        Require(File.ReadAllText(copied) == "marked" && File.ReadAllText(copied + zone) == File.ReadAllText(markSource + zone)
            && File.ReadAllText(Path.Combine(copies, "marked.txt")) == "keep", "Built-in copy preserves origin metadata and existing files");
        var fresh = Directory.CreateDirectory(PathOf("new-profile")).FullName;
        var fake = new NoRadio();
        using (var initial = new AppController(false, fresh, fake))
        {
            initial.StartSaved();
            Require(fake.Starts == 1 && Store.LoadPreferences(fresh, out var firstError).Enabled && !firstError,
                "First start persists defaults so the second launch does not mistake it for lost settings");
            var hold = Directory.CreateDirectory(Path.Combine(fresh, "settings.json.tmp"));
            try
            {
                var dp = Dispatcher.CurrentDispatcher;
                var stop = dp.InvokeAsync(() => initial.SetEnabledAsync(false)).Task.Unwrap();
                var until = DateTime.UtcNow.AddSeconds(10);
                while (!stop.IsCompleted && DateTime.UtcNow < until) dp.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
                Require(stop.IsCompletedSuccessfully && !initial.IsEnabled && initial.HasError,
                    "Failure to persist a switch-off never prevents stopping the receiver");
            }
            finally { hold.Delete(); }
            initial.Language = "en";
            Require(!Store.LoadPreferences(fresh, out _).Enabled, "A later successful save preserves the explicit off intent");
            initial.Language = "zh-CN";
        }
        var radio = new NoRadio();
        var prefs = PathOf("settings.json");
        File.WriteAllText(prefs, "{\"Enabled\":");
        using (var broken = new AppController(false, dir, radio))
        {
            broken.StartSaved();
            Require(!broken.IsEnabled && broken.HasError && radio.Starts == 0 && File.ReadAllText(prefs) == "{\"Enabled\":",
                "Truncated preferences do not enable receiving or overwrite the damaged file");
        }
        File.WriteAllText(prefs, "{}");
        Require(!Store.LoadPreferences(dir, out var bad).Enabled && bad, "Missing receive preference fails closed");
        Store.Write(prefs, new Preferences { Name = "Before", Folder = dir, Enabled = false });
        using (var locked = File.Open(prefs, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Require(!Store.LoadPreferences(dir, out var unreadable).Enabled && unreadable, "Unavailable settings fail closed");
        using (var model = new AppController(false, dir, radio))
        {
            model.DeviceName = "PC:Desk";
            model.SaveNameCommand.Execute(null);
            Require(model.HasError && Store.Read(prefs, new Preferences()).Name == "Before", "UI rejects engine-incompatible names");
            var block = Directory.CreateDirectory(prefs + ".tmp");
            try { model.DeviceName = "After"; model.SaveNameCommand.Execute(null); }
            finally { block.Delete(); }
            model.Language = "en";
            Require(model.DeviceName == "Before" && Store.Read(prefs, new Preferences()).Name == "Before",
                "Changing language cannot silently commit a previous failed rename");
            model.Language = "zh-CN";
            model.ApplySettingAsync("folder", PathOf("nonexistent")).GetAwaiter().GetResult();
            Require(model.SaveFolder == dir && model.HasError, "A vanished destination does not replace the last working folder");
            var absent = new ReceivedItem { FullPath = PathOf("gone.txt") };
            var review = XiatiaoWindow.ReviewFiles([legacy, absent]);
            Require(review.Original.Single() == legacy && FileIdentity.VerifiedPath(review.Current.Single()) == data,
                "Batch review preserves inaccessible rows and offers only verifiable candidates");
            model.Files.Add(legacy);
            model.ConfirmFiles([legacy], [FileIdentity.Capture(data, legacy.ReceivedAt)]);
            Require(FileIdentity.VerifiedPath(model.Files.Single()) == data, "Explicit review binds the current file to the existing row");
        }
        Require(!AppController.AcceptedSetting(JsonSerializer.SerializeToElement(new { name = "After", refused = new { name = "invalid" } }), "name", "After"),
            "Receiver refusal prevents committing a setting");
        var history = PathOf("history.json");
        File.WriteAllText(history, "[null," + JsonSerializer.Serialize(marked) + ",42]");
        using (var model = new AppController(false, dir, radio))
        {
            Require(model.Files.Count == 1 && model.HasError && model.Files[0].FullPath == markSource,
                "Bad rows do not discard intact entries or crash startup");
            Require(model.RemoveHistory(model.Files) && File.ReadAllText(history).StartsWith("[null") && File.ReadAllText(PathOf("history.recovery.json")) == "[]",
                "History changes after corruption preserve the original and use the recovery snapshot");
        }
        var separate = Directory.CreateDirectory(PathOf("truncated")).FullName;
        var brokenFile = Path.Combine(separate, "history.json");
        File.WriteAllText(brokenFile, "[{");
        var recovered = Store.LoadHistory(separate, out var destination, out var damaged);
        recovered.Add(marked);
        destination.Save(recovered.ToArray());
        Require(damaged && File.ReadAllText(brokenFile) == "[{" && Store.LoadHistory(separate, out _, out _).Single().Identity == marked.Identity,
            "A new receipt survives a restart without overwriting truncated history");
        var transient = Directory.CreateDirectory(PathOf("locked")).FullName;
        var lockedFile = Path.Combine(transient, "history.json");
        Store.Write(lockedFile, new[] { marked });
        var previousBytes = File.ReadAllBytes(lockedFile);
        var added = FileIdentity.Capture(data, DateTimeOffset.Now);
        using (File.Open(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var pending = Store.LoadHistory(transient, out var target, out var locked);
            Require(locked && pending.Count == 0 && target.AwaitingOriginal, "Unavailable original history enters pending mode");
            target.Save([added]);
        }
        var merged = Store.LoadHistory(transient, out var snapshot, out _);
        Require(merged.Select(x => x.Identity).SequenceEqual(new[] { added.Identity, marked.Identity }),
            "A released history lock restores original rows alongside new receipts");
        snapshot.Save([added]);
        Require(Store.LoadHistory(transient, out _, out _).Single().Identity == added.Identity &&
            File.ReadAllBytes(lockedFile).SequenceEqual(previousBytes), "Removed rows stay removed and recovery leaves the original untouched");
        File.WriteAllText(snapshot.Path, "[null]");
        var fallback = Store.LoadHistory(transient, out var blocked, out var damagedTwice);
        Require(damagedTwice && fallback.Count == 1 && Refused(() => blocked.Save([])) && File.ReadAllText(snapshot.Path) == "[null]",
            "A damaged recovery file cannot be overwritten by another save");
        using (var vm = new AppController(true))
        {
            vm.Preview(false);
            void Incoming(object value) => vm.HandleEvent(JsonSerializer.SerializeToElement(value));
            var lateFile = PathOf("late.txt");
            File.WriteAllText(lateFile, "first");
            var before = FileIdentity.Capture(lateFile, DateTimeOffset.Now);
            File.Move(lateFile, PathOf("pre-UI.txt"));
            File.WriteAllText(lateFile, "newer");
            Incoming(new { @event = "asked", id = "early" });
            using (File.Open(markSource, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Incoming(new { @event = "stored", id = "early", folder = dir, names = new[] { "late.txt", "marked.txt" },
                    identities = new[] { before.Identity, marked.Identity } });
            Require(vm.Files.Count == 2 && Refused(() => FileIdentity.VerifiedPath(vm.Files.Single(f => f.FullPath == lateFile))) &&
                FileIdentity.VerifiedPath(vm.Files.Single(f => f.FullPath == markSource)) == markSource,
                "A replacement before UI delivery is not rebound and a locked sibling remains in history");
            vm.Files.Clear();
            Incoming(new { @event = "asked", id = "link1" });
            Incoming(new { @event = "link_failed", id = "link1", folder = dir, total = 2, names = new[] {"marked.txt"} });
            Require(vm.Pending.Count == 0 && vm.Files.Count == 1 && vm.ErrorText.Contains("1/2"), "Partial link save closes the request and retains successes");
            Incoming(new { @event = "asked", id = "link2" });
            Incoming(new { @event = "link_failed", id = "link2", folder = dir, total = 1, names = Array.Empty<string>() });
            Require(vm.Pending.Count == 0 && vm.ErrorText.Contains("0/1") && vm.ShutdownAsync().GetAwaiter().GetResult(),
                "First-link failure also allows shutdown");
        }
        var logPath = PathOf("radio.log");
        using (var rotating = new RollingLog(logPath, 14))
            foreach (var line in new[] { "one", "two", "three", "four", "five" }) rotating.WriteLine(line);
        Require(File.ReadAllText(logPath).Contains("five") && File.ReadAllText(logPath + ".previous").Contains("three")
            && new FileInfo(logPath).Length + new FileInfo(logPath + ".previous").Length <= 28, "Newest logs survive rotation within two segments");
        var warnings = 0;
        using (var unavailable = new RollingLog(dir, 4096, () => warnings++))
        using (var lines = new StringReader(string.Concat(Enumerable.Repeat("XAT INFO test\n", 20000))))
        {
            ReceiverProcess.DrainErrorsAsync(lines, unavailable).GetAwaiter().GetResult();
            Require(warnings == 1 && lines.Peek() == -1, "Unwritable diagnostics drain all 20,000 lines and report once");
        }
    }
}
