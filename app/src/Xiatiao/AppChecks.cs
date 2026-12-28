// SPDX-License-Identifier: MIT
using System.IO;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Winawdl.Xiatiao;

internal static class AppChecks
{
    private static string Output(string[] args, string mode)
    {
        var index = Array.IndexOf(args, mode);
        if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("需要证据输出目录");
        var path = Path.GetFullPath(args[index + 1]); Directory.CreateDirectory(path); return path;
    }
    public static int Run(string[] args)
    {
        var folder = Output(args, "--xiatiao-check"); var results = new List<string>();
        try
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            LanguageChecks.Check(folder, results);
            var receive = Path.Combine(folder, "files"); Directory.CreateDirectory(receive);
            foreach (var bad in new[] { "../outside", "C:\\escape", "file.txt:payload", "\\\\host\\share\\x" })
            {
                try { Store.ReceivedPath(receive, bad); throw new Exception("路径逃逸未被拦截：" + bad); }
                catch (IOException) { results.Add("reject path " + bad); }
            }
            var payload = Path.Combine(receive, "received.txt"); File.WriteAllText(payload, "received payload");
            using var model = new AppController(true);
            int sounds = 0, windows = 0, balloons = 0;
            model.ReceiveAccepted += () => sounds++;
            model.FilesReceived += () => windows++;
            model.Notification += (_, _) => balloons++;
            void Event(object value) => model.HandleEvent(JsonSerializer.SerializeToElement(value));
            void Offer(string id)
            {
                Event(new { @event = "asked", id, sender = "iPhone", files = new[] { new { name = "received.txt" } } });
                Event(new { @event = "answered", id, how = "accepted" });
            }
            Offer("r1");
            Offer("r1"); // An already-accepted batch should ring only once.
            if (model.Pending.Count != 1 || sounds != 1 || windows != 0 || balloons != 0) throw new Exception("来件应响一次，完成前不得弹窗");
            File.WriteAllText(Path.Combine(receive, "second.txt"), "second file");
            var storedEvent = new { @event = "stored", id = "r1", folder = receive, names = new[] { "second.txt", "received.txt" } };
            Event(storedEvent); Event(storedEvent);
            if (model.Pending.Count != 0 || model.Files.Count != 2 || model.Files[0].Bytes != new FileInfo(payload).Length || windows != 1 || sounds != 1 || balloons != 0) throw new Exception("一批来件应完整入库，并且只显示一次主窗口");
            Offer("r2"); Event(new { @event = "lost", id = "r2", reason = "cancelled" });
            Offer("r3"); Event(new { @event = "stored", id = "r3", folder = receive, names = Array.Empty<string>() });
            Offer("r4"); Event(new { @event = "stored", id = "r4", folder = receive, names = new[] { "second.txt", "missing.txt" } });
            if (model.Files.Count != 2 || windows != 1 || balloons != 0 || model.Pending.Count != 0) throw new Exception("中断、空批次和未落盘的文件不能触发成功窗口或收件通知");
            results.Add("one invite sound per accepted batch; one window after verified storage; no receive balloons, premature or duplicate completion");
            var history = Path.Combine(folder, "history.json"); Store.Write(history, model.Files.ToArray());
            if (Store.Read(history, Array.Empty<ReceivedItem>()).First().FullPath != payload) throw new Exception("历史记录持久化失败");
            results.Add("stored event preserves file and history roundtrip");
            model.ClearHistoryCommand.Execute(null);
            if (model.Files.Count != 0 || !File.Exists(payload)) throw new Exception("清除记录误删了文件"); results.Add("clear history preserves received files");
            ReceiverProcess.EnsureIdentity(Path.Combine(folder, "keys")); results.Add("per-user certificate generated without openssl");
            CheckRadioFault(folder, results);
            CheckSending(folder, results);
            CheckFileActions(folder, results);
            CheckTransfer(folder, results);
            Store.Write(Path.Combine(folder, "checks.json"), new { passed = true, checks = results, radioStarted = false }); return 0;
        }
        catch (Exception error) { Store.Write(Path.Combine(folder, "checks.json"), new { passed = false, checks = results, error = error.ToString() }); return 1; }
    }
    private sealed class FixtureRadio : IRadioControl
    {
        public event Action<string, string>? StateChanged;
        public int Starts, Stops;
        public bool ConfirmStop;
        public bool DeferStopReply;
        public void Emit(string state, string detail) => StateChanged?.Invoke(state, detail);
        public Task StartAsync() { Starts++; Emit("starting", "准备无线"); return Task.CompletedTask; }
        public Task StopAsync()
        {
            Stops++;
            Emit("stopping", "正在关闭 AirDrop…");
            if (!DeferStopReply) Emit(ConfirmStop ? "off" : "error", ConfirmStop ? "AirDrop 已关闭" : "无线助手未连接，无法确认无线已关闭");
            return Task.CompletedTask;
        }
        public void Dispose() { }
    }

    internal static void CheckRadioFault(string folder, List<string> results)
    {
        static void Drain() => Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
        static void PumpUntil(Func<bool> done)
        {
            var clock = Stopwatch.StartNew();
            while (!done() && clock.Elapsed < TimeSpan.FromSeconds(3)) { Drain(); Thread.Sleep(1); }
            if (!done()) throw new TimeoutException("Radio UI fixture did not settle");
        }
        static void Expect(bool value, string invariant) { if (!value) throw new InvalidOperationException(invariant); }
        var data = Path.Combine(folder, "radio-ui");
        Directory.CreateDirectory(data);
        var settings = Path.Combine(data, "settings.json");
        Store.Write(settings, new Preferences { Name = "Fixture", Folder = data, Language = "zh-CN" });
        var radio = new FixtureRadio();
        using var model = new AppController(false, data, radio);
        model.IsEnabled = true;
        Drain();
        Expect(model.IsEnabled && radio.Starts == 1, "Switch must request START");
        var originalSettings = File.ReadAllBytes(settings);
        radio.Emit("channel", "auto/6");
        Drain();
        Expect(model.ChannelText == "自动 · 2.4 GHz · 信道 6", "Display confirmed starting band");
        radio.Emit("channel", "auto/149");
        Drain();
        using (var state = JsonDocument.Parse(File.ReadAllText(Path.Combine(data, "runtime-state.json"))))
            Expect(model.ChannelText == "自动 · 5 GHz · 信道 149" &&
                state.RootElement.GetProperty("autoChannel").GetBoolean() &&
                state.RootElement.GetProperty("channel").GetInt32() == 149 && radio.Starts == 1 && radio.Stops == 0,
                "Channel changes must update the shelf without restarting the receiver");
        radio.Emit("off", "过期回复");
        Drain();
        Expect(model.ChannelText.EndsWith("149"), "A late STOP must not erase the new confirmed channel");
        const string cause = "无线助手连接中断：fixture pipe";
        radio.Emit("disconnected", cause);
        Drain();
        Expect(!model.IsEnabled && !model.IsBusy && model.StatusText == "AirDrop 已暂停", "Disconnected receiver must reach a retryable terminal state");
        radio.Emit("channel", "auto/149");
        Drain();
        Expect(model.ChannelText == "", "A disconnected receiver cannot display a stale channel");
        Expect(model.ErrorText == cause && radio.Stops == 1, "Cleanup must preserve the first fault and must not loop");
        model.ReportFileError(new FileNotFoundException("missing", "offline.zip"));
        Expect(model.ErrorText.Contains(cause) && model.ErrorText.Contains("offline.zip"), "A file action must not mask a radio fault");
        model.DismissErrorCommand.Execute(null);
        Expect(model.ErrorText == cause && model.HasError, "Dismissing a file alert must preserve the original radio fault");
        radio.Emit("on", "旧会话");
        model.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "receiving", on = true }));
        Drain();
        Expect(!model.IsEnabled && !model.IsBusy && radio.Stops == 1 && model.StatusText == "AirDrop 已暂停", "Late ready events must not revive a faulted receiver");
        model.IsEnabled = true;
        radio.Emit("off", "旧的关闭确认");
        PumpUntil(() => radio.Starts == 2);
        Drain();
        Expect(model.IsEnabled && model.IsBusy && !model.HasError && radio.Starts == 2, "Late STOP acknowledgement must not cancel a fresh START");

        model.Pending.Add(new TransferItem { Id = "active" });
        var blocked = model.ShutdownAsync();
        PumpUntil(() => blocked.IsCompleted);
        try { blocked.GetAwaiter().GetResult(); throw new Exception("Active transfer must not be interrupted on quit"); }
        catch (InvalidOperationException) { }
        Expect(radio.Stops == 1, "Quitting during a transfer must not stop the radio");
        model.Pending.Clear();
        var exit = model.ShutdownAsync();
        PumpUntil(() => exit.IsCompleted);
        Expect(!exit.GetAwaiter().GetResult(), "Quit must distinguish unconfirmed radio shutdown");
        Expect(!model.IsBusy && model.StatusText == "AirDrop 已暂停" && model.HasError, "Failed shutdown must leave the last status truthful");
        Expect(originalSettings.SequenceEqual(File.ReadAllBytes(settings)), "Fault, retry and quit must preserve user preferences");

        radio = new FixtureRadio { ConfirmStop = true };
        using var normal = new AppController(false, data, radio);
        normal.IsEnabled = true;
        normal.IsEnabled = false;
        Drain();
        Expect(!normal.IsEnabled && !normal.IsBusy && normal.StatusText == "AirDrop 已关闭", "Confirmed STOP must still publish the normal off state");
        var confirmed = normal.ShutdownAsync();
        PumpUntil(() => confirmed.IsCompleted);
        Expect(confirmed.GetAwaiter().GetResult(), "Normal quit needs a confirmed STOP");
        radio = new FixtureRadio { ConfirmStop = true };
        using (var fallback = new AppController(false, data, radio))
        {
            fallback.IsEnabled = true;
            PumpUntil(() => radio.Starts == 1);
            radio.Emit("retry", "fixture: automatic tuning unavailable");
            PumpUntil(() => radio.Starts == 2);
            radio.Emit("channel", "fixed/6");
            Drain();
            Expect(fallback.IsEnabled && fallback.ChannelText == "2.4 GHz · 信道 6" && radio.Stops == 1,
                "An automatic failure can recover once on a confirmed fixed channel");
            radio.Emit("retry", "fixture: second failure");
            PumpUntil(() => radio.Starts > 2 || (!fallback.IsEnabled && !fallback.IsBusy));
            Expect(radio.Starts == 2 && fallback.ChannelText == "", "A failed fallback must stop without a restart loop");
        }
        results.Add("automatic and fixed channel status, stale confirmations, one bounded recovery");
        radio = new FixtureRadio { ConfirmStop = true };
        using var recoverable = new AppController(false, data, radio);
        recoverable.IsEnabled = true;
        Drain();
        void Ready(AppController controller) => controller.HandleEvent(JsonSerializer.SerializeToElement(new { @event = "receiving", on = true }));
        Ready(recoverable);
        radio.Emit("disconnected", cause);
        PumpUntil(() => radio.Starts == 2);
        Ready(recoverable);
        Expect(recoverable.IsEnabled && !recoverable.HasError && recoverable.StatusText == "AirDrop 已开启", "Confirmed cleanup may restore a previously ready receiver once");
        radio.Emit("disconnected", cause);
        Drain();
        Expect(radio.Starts == 2 && !recoverable.IsEnabled && !recoverable.IsBusy && recoverable.ErrorText == cause,
            "A second disconnect must not loop; even confirmed cleanup preserves its cause");

        radio = new FixtureRadio();
        using var uncertain = new AppController(false, data, radio);
        uncertain.IsEnabled = true;
        Drain();
        Ready(uncertain);
        radio.Emit("disconnected", cause);
        PumpUntil(() => radio.Stops == 1 && !uncertain.IsEnabled && !uncertain.IsBusy);
        Expect(radio.Stops == 1 && radio.Starts == 1 && !uncertain.IsEnabled && uncertain.ErrorText == cause,
            "An unconfirmed STOP must end automatic recovery without submitting a new START");

        foreach (var quit in new[] { false, true })
        {
            radio = new FixtureRadio { DeferStopReply = true };
            using var interrupted = new AppController(false, data, radio);
            interrupted.IsEnabled = true;
            Drain();
            Ready(interrupted);
            radio.Emit("disconnected", cause);
            Drain();
            Expect(radio.Stops == 1 && interrupted.IsEnabled, "A pending automatic STOP must keep manual off available");
            Task<bool>? quitting = null;
            if (quit) quitting = interrupted.ShutdownAsync();
            else interrupted.IsEnabled = false;
            radio.Emit("off", "AirDrop 已关闭");
            Drain();
            if (quitting is not null) PumpUntil(() => quitting.IsCompleted);
            Expect(!interrupted.IsEnabled && radio.Starts == 1, "Manual off or quit must cancel a queued automatic START");
            Expect(Store.Read(settings, new Preferences()).Enabled == quit, "Only explicit off may clear the saved receive preference");
        }
        results.Add("radio disconnect preserves first fault; only a ready receiver retries once after confirmed STOP; manual off, quit, unconfirmed shutdown and stale replies use real controller paths");
    }

    private static void CheckFileActions(string folder, List<string> results)
    {
        var root = Path.Combine(folder, "file-action-fixtures"); Directory.CreateDirectory(root);
        var src = Path.Combine(root, "original.txt"); File.WriteAllText(src, "retain original");
        var target = Path.Combine(root, "target"); Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "original.txt"), "retain destination");
        var copy = ReceivedFileActions.CopyTo(FileIdentity.Capture(src, DateTimeOffset.Now), target);
        if (copy == src || File.ReadAllText(copy) != "retain original" || File.ReadAllText(Path.Combine(target, "original.txt")) != "retain destination") throw new Exception("复制覆盖了已有内容");
        var sink = new RecycleFiles.RecycleSink();
        if (sink.PreDeleteItem(0, IntPtr.Zero) >= 0 || !sink.PermanentDeleteBlocked) throw new Exception("永久删除回退未拒绝");
        var disposable = Path.Combine(root, "recycle-fixture-" + Guid.NewGuid().ToString("N") + ".txt"); File.WriteAllText(disposable, "disposable offline check");
        RecycleFiles.Move(FileIdentity.Capture(disposable, DateTimeOffset.Now), IntPtr.Zero);
        if (File.Exists(disposable) || !File.Exists(src)) throw new Exception("回收站操作未正确处理专用测试文件");
        results.Add("copy preserves source and existing destination; recycle COM accepted disposable fixture; permanent fallback vetoed");
    }
    private static void CheckSending(string folder, List<string> results)
    {
        var commands = new List<JsonElement>(); var notifications = new List<string>();
        var sender = new SenderController(value => commands.Add(JsonSerializer.SerializeToElement(value)), (title, _) => notifications.Add(title));
        void Event(object value) => sender.HandleEvent(JsonSerializer.SerializeToElement(value));
        var first = Path.Combine(folder, "outgoing.txt"); File.WriteAllText(first, "test sender selection");
        sender.AddFiles(new[] { first, first });
        if (sender.Files.Count != 1 || sender.CanSend) throw new Exception("发送选择或就绪门控失败");
        sender.BeginLooking(); if (commands.Count != 0) throw new Exception("无线尚未就绪时发起了搜索");
        sender.SetReady(true);
        Event(new { @event = "peer", id = "peer-1", name = "Local test", model = "Mac" });
        if (sender.Peers.Count != 1 || sender.CanSend) throw new Exception("发现设备后不应自动发送或选择");
        sender.SelectedPeer = new ApplePeer { Id = "untrusted", Name = "not discovered" };
        if (sender.CanSend) throw new Exception("未发现的设备可被发送");
        sender.SelectedPeer = sender.Peers[0]; sender.SendCommand.Execute(null);
        var send = commands.Last(); var id = send.GetProperty("id").GetString();
        Event(new { @event = "send", id = "other", state = "sent", done = 100, total = 100 });
        if (!sender.IsSending || notifications.Count != 0) throw new Exception("其他传输事件错误结束当前发送");
        Event(new { @event = "send", id, state = "sending", done = 50, total = 100 });
        if (sender.Progress != 50 || sender.CanEditFiles) throw new Exception("真实进度或发送中编辑门控失败");
        Event(new { @event = "send", id, state = "finishing", done = 100, total = 100 });
        if (!sender.IsSending || notifications.Count != 0) throw new Exception("上传完成被误当作接收完成");
        Event(new { @event = "send", id, state = "sent", done = 100, total = 100 });
        if (sender.IsSending || notifications.Count != 1) throw new Exception("确认完成后未正确结束发送");
        if (sender.Files.Count != 0 || !File.Exists(first)) throw new Exception("确认完成后应清空待发送，并保留源文件");
        results.Add("sender requires selected discovered peer; ignores foreign events; upload is not completion");
        sender.AddFiles(new[] { first });
        sender.SendCommand.Execute(null); id = commands.Last().GetProperty("id").GetString(); sender.CancelCommand.Execute(null);
        Event(new { @event = "send", id, state = "sending", done = 70, total = 100 });
        if (sender.StatusText != "正在取消") throw new Exception("迟到进度覆盖了取消意图");
        Event(new { @event = "send", id, state = "cancelled", done = (int?)null, total = 100 });
        if (sender.IsSending || notifications.Count != 1) throw new Exception("取消错误报告成功");
        sender.SendCommand.Execute(null); sender.SetReady(false);
        if (sender.IsSending || sender.CanSend || sender.Peers.Count != 0) throw new Exception("无线结束后保留了可发送状态");
        results.Add("cancel suppresses late progress; null byte counts accepted; radio loss clears stale peers");
        var duplicateDir = Path.Combine(folder, "duplicate"); Directory.CreateDirectory(duplicateDir);
        var second = Path.Combine(duplicateDir, "outgoing.txt"); File.WriteAllText(second, "second");
        try { sender.AddFiles(new[] { second }); throw new Exception("重名发送未拒绝"); }
        catch (IOException) { }
        if (sender.Files.Count != 1) throw new Exception("无效选择破坏了原文件列表");
        results.Add("duplicate outgoing names rejected atomically");
    }
    internal static void CheckTransfer(string folder, List<string> results, int requestedPort = 0)
    {
        var receive = Path.Combine(folder, "loopback-received"); Directory.CreateDirectory(receive);
        var data = Path.Combine(folder, "loopback-state");
        var source = Path.Combine(folder, "loopback-payload.txt");
        File.WriteAllText(source, "Airdrop for Windows 真实 HTTPS/CPIO 回环接收验证 " + Guid.NewGuid());
        var events = new BlockingCollection<JsonElement>();
        using var receiver = new ReceiverProcess();
        receiver.Event += events.Add;
        receiver.Failed += text => events.Add(JsonSerializer.SerializeToElement(new { @event = "failed", reason = text }));
        using var model = new AppController(true);
        model.Preview(false);
        model.ReportFileError(new FileNotFoundException("missing", "old.zip"));
        JsonElement Wait(string expected)
        {
            var limit = DateTime.UtcNow.AddSeconds(25);
            while (DateTime.UtcNow < limit)
            {
                if (!events.TryTake(out var message, 500)) continue;
                model.HandleEvent(message);
                var type = message.GetProperty("event").GetString();
                if (type == expected) return message;
                if (type is "fatal" or "failed" or "lost") throw new IOException(message.ToString());
            }
            throw new TimeoutException("没有收到接收服务事件：" + expected);
        }
        receiver.Start("Airdrop for Windows", receive, data, loopback: true, port: requestedPort);
        Process? sender = null;
        try
        {
            var ready = Wait("receiving");
            if (!ready.GetProperty("on").GetBoolean()) throw new IOException(ready.ToString());
            if (requestedPort != 0 && ready.GetProperty("port").GetInt32() != requestedPort)
                throw new IOException("The receiver did not bind the selected port");
            var refused = receiver.ChangeAsync("name", "PC:Desk").GetAwaiter().GetResult();
            var renamed = receiver.ChangeAsync("name", "-Local check").GetAwaiter().GetResult();
            var missing = receiver.ChangeAsync("folder", Path.Combine(folder, "absent")).GetAwaiter().GetResult();
            var confirmed = receiver.ChangeAsync("folder", receive).GetAwaiter().GetResult();
            if (!refused.GetProperty("refused").TryGetProperty("name", out _) ||
                !AppController.AcceptedSetting(renamed, "name", "-Local check") ||
                !missing.GetProperty("refused").TryGetProperty("folder", out _) ||
                !AppController.AcceptedSetting(confirmed, "folder", receive))
                throw new IOException("Receiver settings and acknowledgements diverged");
            results.Add("Receiver acknowledges individual valid changes and explicitly refuses invalid names and missing folders");
            var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "python", "python.exe"))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "-B", "-c", "import sender,sys; result=sender.deliver('::1',int(sys.argv[1]),0,sender.client_context(sys.argv[2]),'Local check',sender.outgoing([sys.argv[3]])); print(result); sys.exit(0 if result==sender.SENT else 1)", ready.GetProperty("port").GetInt32().ToString(), Path.Combine(data, "keys"), source }) info.ArgumentList.Add(argument);
            sender = Process.Start(info) ?? throw new IOException("测试发送进程未启动");
            var stdout = sender.StandardOutput.ReadToEndAsync(); var stderr = sender.StandardError.ReadToEndAsync();
            var asked = Wait("asked");
            if (asked.GetProperty("waits").GetBoolean() || model.Pending.Count != 1) throw new Exception("自动收件仍在等待人工确认");
            if (Wait("answered").GetProperty("how").GetString() != "accepted") throw new Exception("接收请求未自动接受");
            Wait("stored");
            if (!sender.WaitForExit(10000)) throw new TimeoutException("测试发送进程未退出");
            if (sender.ExitCode != 0) throw new IOException(stderr.GetAwaiter().GetResult());
            var stored = model.Files.Single();
            if (FileIdentity.VerifiedPath(stored) != stored.FullPath) throw new IOException("Receipt identity mismatch");
            results.Add("A completed, marked loopback file can immediately be verified from its history row");
            if (model.HasError || model.StatusDetail != L.T("文件已收到，可以继续发送。"))
                throw new Exception("文件已保存，但仍显示旧的文件操作错误或接收进度");
            if (SHA256.HashData(File.ReadAllBytes(source)).SequenceEqual(SHA256.HashData(File.ReadAllBytes(stored.FullPath))) == false) throw new Exception("实际传输后的文件摘要不一致");
            results.Add("packaged Python engine -> HTTPS/CPIO -> automatic acceptance -> controller history -> identical SHA256");
            Store.Write(Path.Combine(folder, "loopback.json"), new { passed = true, radioStarted = false, bytes = stored.Bytes, sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(stored.FullPath))).ToLowerInvariant() });
        }
        finally
        {
            if (sender is not null) { if (!sender.HasExited) sender.Kill(true); sender.Dispose(); }
            receiver.StopAsync().GetAwaiter().GetResult();
        }
    }
    public static int Render(string[] args)
    {
        var folder = Output(args, "--xiatiao-render");
        try
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var languageIndex = Array.IndexOf(args, "--language");
            L.SetLanguage(languageIndex >= 0 && languageIndex + 1 < args.Length ? args[languageIndex + 1] : "zh-CN");
            var bindingErrors = new StringWriter();
            System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Add(new System.Diagnostics.TextWriterTraceListener(bindingErrors));
            using var empty = new AppController(true); empty.Preview(false);
            var blank = new XiatiaoWindow(empty); Save(blank, 860, 900, Path.Combine(folder, "empty.png"));
            CheckDesktop(blank, folder);
            using var full = new AppController(true); full.Preview(true);
            full.Files.Clear();
            var sample = Path.Combine(folder, L.IsEnglish ? "Xiatiao icon.png" : "虾条图标.png"); File.Copy(Path.Combine(AppContext.BaseDirectory, "assets", "xiatiao-airdrop.png"), sample, true);
            var picture = new ReceivedItem { FullPath = sample, Bytes = new FileInfo(sample).Length, ReceivedAt = DateTimeOffset.Now }; picture.LoadThumbnail(); full.Files.Add(picture);
            var note = Path.Combine(folder, L.IsEnglish ? "Project notes.txt" : "项目资料.txt"); File.WriteAllText(note, "Offline interface preview only"); full.Files.Add(new ReceivedItem { FullPath = note, Bytes = new FileInfo(note).Length, ReceivedAt = DateTimeOffset.Now });
            full.Files.Add(new ReceivedItem { FullPath = Path.Combine(folder, L.IsEnglish ? "Moved reference document.pdf" : "已经移动的参考文件.pdf"), Bytes = 182000, ReceivedAt = DateTimeOffset.Now });
            var window = new XiatiaoWindow(full); Save(window, 860, 900, Path.Combine(folder, "incoming.png"));
            Save(window, 640, 720, Path.Combine(folder, "compact.png"));
            Save(window.CreateAboutWindow(), 470, 620, Path.Combine(folder, "about.png"));
            Save(window.CreateSendWindow(), 680, 740, Path.Combine(folder, "send-empty.png"));
            full.Sender.Preview();
            Save(window.CreateSendWindow(), 680, 740, Path.Combine(folder, "send-ready.png"));
            Save(window.CreateSendWindow(), 560, 650, Path.Combine(folder, "send-compact.png"));
            if (window.FindName("FileList") is System.Windows.Controls.ListBox files) files.SelectAll();
            Save(window, 860, 900, Path.Combine(folder, "selected.png"));
            File.WriteAllText(Path.Combine(folder, "binding-errors.txt"), bindingErrors.ToString());
            Store.Write(Path.Combine(folder, "language-render.json"), new { language = L.Language, radioStarted = false, desktopInputSent = false, userSettingsChanged = false });
            return bindingErrors.ToString().Contains("Error:") ? 1 : 0;
        }
        catch (Exception error) { File.WriteAllText(Path.Combine(folder, "render-error.txt"), error.ToString()); return 1; }
    }
    internal static void Save(Window window, double width, double height, string path, double scale = 1)
    {
        // Render the actual WPF view without showing a native window or taking focus.
        window.Width = width; window.Height = height;
        if (window is XiatiaoWindow main) main.ApplyLayout(width);
        var view = (FrameworkElement)window.Content; view.Width = double.NaN; view.Height = double.NaN;
        if (VisualTreeHelper.GetParent(view) is null && VisualTreeHelper.GetDpi(view).DpiScaleX != scale)
            VisualTreeHelper.SetRootDpi(view, new DpiScale(scale, scale));
        view.Measure(new Size(width, height)); view.Arrange(new Rect(0, 0, width, height)); view.UpdateLayout();
        var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false)); Dispatcher.PushFrame(frame);
        // A detached view has no composition pass after deferred binding and theme changes.
        view.Measure(new Size(width, height)); view.Arrange(new Rect(0, 0, width, height)); view.UpdateLayout();
        var image = new RenderTargetBitmap((int)Math.Round(width * scale), (int)Math.Round(height * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var background = new DrawingVisual(); using (var context = background.RenderOpen()) context.DrawRectangle(window.Background, null, new Rect(0, 0, width, height));
        image.Render(background); image.Render(view);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image)); using var stream = File.Create(path); encoder.Save(stream);
    }

    private static void CheckDesktop(XiatiaoWindow window, string folder)
    {
        var model = (AppController)window.DataContext;
        var original = DesktopTheme.Dark;
        try
        {
            foreach (bool dark in new[] { false, true })
            {
                DesktopTheme.Apply(dark);
                var theme = dark ? "dark" : "light";
                window.ShowSettings();
                var settings = window.Settings ?? throw new InvalidOperationException("Missing settings panel");
                Save(window, 640, 480, Path.Combine(folder, $"settings-{theme}.png"), 2);
                if (settings.AutoStartSwitch.IsChecked != model.AutoStart || settings.DeviceField.Text != model.DeviceName ||
                    !Equals(settings.LanguageChoice.SelectedValue, model.Language)) throw new InvalidOperationException("Settings binding");
                window.DismissSettings();
                foreach (int width in new[] { 640, 719, 720, 860 })
                {
                    Save(window, width, width == 640 ? 480 : 720, Path.Combine(folder, $"desktop-{width}-{theme}.png"));
                    CheckTitleBar(window, width);
                    if (window.Sidebar.Visibility != (width < 720 ? Visibility.Collapsed : Visibility.Visible)
                        || window.AirDropSwitch.ActualWidth < 195 || window.AskOption.ActualWidth < 60 ||
                        window.Sidebar.Visibility == window.MiniSettings.Visibility || window.FileList.ActualHeight < 160)
                        throw new InvalidOperationException("Desktop layout at " + width);
                }
            }
        }
        finally { DesktopTheme.Apply(original); }
    }

    internal static void CheckTitleBar(XiatiaoWindow window, int width)
    {
        double Left(FrameworkElement view) => view.TranslatePoint(new Point(), window.ShellFrame).X;
        double Right(FrameworkElement view) => Left(view) + view.ActualWidth;
        if (Math.Abs(Right(window.WindowCloseButton) - width) > 1 ||
            Right(window.AirDropSwitch) > Left(window.ViewControls) ||
            (window.SendLabel.Visibility == Visibility.Visible && Right(window.SendLabel) > Right(window.SendButton)) ||
            Right(window.SendButton) > Left(window.WindowCloseButton) - 82)
            throw new InvalidOperationException($"Title bar at {width}, modes end {Right(window.AirDropSwitch)}, " +
                $"views start {Left(window.ViewControls)}, send end {Right(window.SendButton)}, close end {Right(window.WindowCloseButton)}");
    }
}
