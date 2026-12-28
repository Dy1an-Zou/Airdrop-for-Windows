// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Winawdl.Xiatiao;

internal static partial class FileInteractionChecks
{
    // Real HTTPS offers to ::1 using the packaged engine. A link carries its entire
    // payload in /Ask, whereas a file has a second, separately gated /Upload.
    private static void CheckReceiveConsent(string root)
    {
        const string client = """
            import sender, sys
            port, keys, payload, kind = sys.argv[1:]
            peer = ('::1', int(port), 0, sender.client_context(keys))
            if kind == 'link':
                conn = sender.Connection(*peer, 45)
                try:
                    status, _ = sender.post_plist(conn, '/Ask', {
                        'SenderComputerName': 'Consent fixture',
                        'TransferType': {'links': {}}, 'Items': [payload]})
                    print({200: 'sent', 401: 'declined'}[status])
                finally:
                    conn.close()
            elif kind == 'held':
                # Wait for a response to the headers before writing any archive.
                # Otherwise Windows can abort sendall before it reads the 401.
                import uuid
                conn = sender.Connection(*peer, 8)
                try:
                    tid = str(uuid.uuid4()).upper()
                    files = sender.outgoing([payload])
                    status, _ = sender.post_plist(conn, '/Ask',
                        sender.ask_body('Consent fixture', files, tid))
                    if status != 200:
                        raise ValueError('expected an automatic acceptance')
                    print('before upload', flush=True)
                    if input() != 'continue':
                        raise ValueError('missing upload signal')
                    conn.request('POST', '/Upload', headers={
                        **sender.HEADERS, 'TransferID': tid, 'Expect': '100-continue',
                        'Transfer-Encoding': 'chunked', 'TotalBytes': str(files[0].size),
                        'Content-Type': 'application/x-dvzip'})
                    reply = conn.getresponse()
                    if reply.status != 401:
                        raise ValueError('expected rejection before upload')
                    print('refused')
                finally:
                    conn.close()
            else:
                print(sender.deliver(*peer, 'Consent fixture', sender.outgoing([payload])))
            """;

        // Separate listeners also verify both startup policies within the real
        // per-sender burst limit. No listener advertises over Bluetooth or mDNS.
        Exercise(true);
        Exercise(false);
        void Exercise(bool initiallyAsk)
        {
            var state = Directory.CreateDirectory(Path.Combine(root, "consent-" + Guid.NewGuid().ToString("N"))).FullName;
            var inbox = Directory.CreateDirectory(Path.Combine(state, "inbox")).FullName;
            using var messages = new BlockingCollection<JsonElement>();
            Store.Write(Path.Combine(state, "settings.json"), new Preferences
                { Name = "Consent test", Folder = inbox, AskBeforeReceiving = initiallyAsk });
            var radio = new NoRadio();
            using var model = new AppController(false, state, radio);
            model.StartSaved();
            using var receiver = model.AttachReceiver();
            static void Drain() => Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
            static void Wait(Task task)
            {
                var timer = Stopwatch.StartNew();
                while (!task.IsCompleted && timer.Elapsed.TotalSeconds < 12) { Drain(); Thread.Sleep(1); }
                if (!task.IsCompleted) throw new TimeoutException("Desktop reply timed out");
                task.GetAwaiter().GetResult();
                Drain();
            }
            receiver.Event += messages.Add;
            receiver.Failed += reason => messages.Add(JsonSerializer.SerializeToElement(new { @event = "failed", reason }));
            JsonElement Next(string expected, string? id = null, int seconds = 15, bool pump = true)
            {
                while (messages.TryTake(out var msg, TimeSpan.FromSeconds(seconds)))
                {
                    var kind = msg.GetProperty("event").GetString();
                    if (kind == "link" && expected == "receiving") continue;
                    if (kind == "incoming" && expected == "stored" && msg.GetProperty("id").GetString() == id) continue;
                    if (kind != expected || (id != null && msg.GetProperty("id").GetString() != id))
                        throw new IOException($"Expected {expected} for {id}, received {msg}");
                    if (pump) Drain();
                    return msg;
                }
                throw new TimeoutException($"No {expected} event for {id}");
            }
            void SetAsk(bool value)
            {
                Wait(model.SetModeAsync(value ? ReceiveMode.Ask : ReceiveMode.Always));
                Require(model.IsEnabled && model.AskMode == value && radio.Starts == 1 && !model.IsBusy &&
                    Store.LoadPreferences(state, out var bad).AskBeforeReceiving == value && !bad,
                    $"The live receiver acknowledges ask={value} with a boolean");
            }
            void Answer(string id, bool accept)
            {
                var item = model.Invitation ?? throw new IOException("No consent prompt");
                Require(item.Id == id && item.AwaitingDecision, "Desktop question belongs to this live offer");
                var prompt = new InvitationWindow(item);
                Drain();
                var button = accept ? prompt.Accept : prompt.Decline;
                button.Command!.Execute(null);
                prompt.Dismiss();
                Require(!item.AwaitingDecision, "The prompt can only be answered once");
            }

            receiver.Start("Consent test", inbox, state, loopback: true, port: 0, ask: initiallyAsk);
            try
            {
                Require(Next("ready").GetProperty("ask").GetBoolean() == initiallyAsk, $"Engine starts with ask={initiallyAsk}");
                var ready = Next("receiving");
                if (!ready.GetProperty("on").GetBoolean()) throw new IOException(ready.ToString());
                var port = ready.GetProperty("port").GetInt32();
                var seen = new HashSet<string>();
                string Offer(string label, string kind, string expected, Action<string>? decide = null, bool expire = false, bool defer = false)
                {
                    var link = kind == "link";
                    var payload = link ? "https://example.invalid/" + label : Path.Combine(state, label + ".txt");
                    if (!link) File.WriteAllText(payload, "Local transfer " + label);
                    var before = Directory.GetFileSystemEntries(inbox).Order().ToArray();
                    var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "python", "python.exe"))
                    {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                        RedirectStandardError = true, RedirectStandardInput = true
                    };
                    foreach (var arg in new[] { "-B", "-u", "-c", client, port.ToString(), Path.Combine(state, "keys"), payload, kind })
                        info.ArgumentList.Add(arg);
                    using var sender = Process.Start(info) ?? throw new IOException("Failed to start consent fixture");
                    var errors = sender.StandardError.ReadToEndAsync();
                    try
                    {
                        var offer = Next("asked", pump: !defer);
                        var id = offer.GetProperty("id").GetString()!;
                        Require(seen.Add(id) && offer.GetProperty("waits").GetBoolean() == (decide != null) &&
                            offer.GetProperty("links").GetInt32() == (link ? 1 : 0) &&
                            offer.GetProperty("files").GetArrayLength() == (link ? 0 : 1),
                            label + " offers the expected content under the current policy");
                        if (decide != null)
                        {
                            Require(!sender.HasExited && Directory.GetFileSystemEntries(inbox).Order().SequenceEqual(before),
                                label + " remains pending without publishing any content");
                            decide(id);
                        }
                        var how = Next("answered", id, expire ? 42 : 15, pump: !defer).GetProperty("how").GetString();
                        Require(how == (expire ? "expired" : expected == "declined" ? "declined" : "accepted"),
                            label + " has exactly the intended decision");
                        if (kind == "held")
                        {
                            // The sending peer has read the automatic 200, but it has
                            // not yet written any bytes of its archive.
                            var marker = sender.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                            if (marker != "before upload") throw new IOException("Sender did not pause before /Upload");
                            SetAsk(true);
                            Next("lost", id);
                            sender.StandardInput.WriteLine("continue");
                            sender.StandardInput.Flush();
                        }
                        if (expected == "sent") Next("stored", id, pump: !defer);
                        if (!sender.WaitForExit(10000)) throw new TimeoutException(label + " sender did not finish");
                        if (sender.ExitCode != 0) throw new IOException(errors.GetAwaiter().GetResult());
                        Require(sender.StandardOutput.ReadToEnd().Trim() == expected, label + " returns " + expected + " to the actual sender");
                        var after = Directory.GetFileSystemEntries(inbox).Order().ToArray();
                        if (expected == "sent")
                        {
                            var path = after.Except(before).Single();
                            Require(after.Length == before.Length + 1 && (link
                                ? Path.GetExtension(path) == ".url" && File.ReadAllLines(path).Contains("URL=" + payload)
                                : File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(payload))),
                                label + " stores only the exact accepted content");
                        }
                        else Require(after.SequenceEqual(before), label + " leaves no received or temporary file");
                        return id;
                    }
                    finally { if (!sender.HasExited) sender.Kill(entireProcessTree: true); }
                }

                if (!initiallyAsk)
                {
                    Offer("Revoked-before-upload", "held", "refused");
                    // Run one real, unmodified desktop deadline here. A delayed
                    // click on an expired card must never authorize a new offer.
                    TransferItem? stale = null;
                    var timer = Stopwatch.StartNew();
                    Offer("Timed-out-link", "link", "declined", id =>
                    {
                        stale = model.Invitation;
                        Require(stale?.Id == id, "The unanswered request reached the desktop");
                        timer.Restart();
                    }, expire: true);
                    Require(timer.Elapsed.TotalSeconds is >= 29 and < 43 && stale is { AwaitingDecision: false }
                        && model.Invitation is null && model.Pending.Count == 0,
                        "The receiver rejects an unanswered offer at the 30-second deadline");
                    Offer("Dismissed-link", "link", "declined", id =>
                    {
                        stale!.AcceptCommand!.Execute(null);
                        var current = model.Invitation ?? throw new IOException("Missing current question");
                        Require(current.Id == id && current.AwaitingDecision, "Late consent cannot answer a new request");
                        var prompt = new InvitationWindow(current);
                        Drain();
                        prompt.Close();
                        Drain();
                        Require(!current.AwaitingDecision, "Closing the invitation declines the offer");
                    });
                    Require(model.Files.Count == 0 && model.Pending.Count == 0, "No stale, expired or dismissed content in history");
                    SetAsk(false);
                    // Here the engine has already committed the file and the
                    // peer has its 200, but the UI has yet to consume stdout.
                    Offer("._Last-before-off", "file", "sent", defer: true);
                    Require(model.Files.Count == 0, "Receipt is still queued when Off starts");
                    Wait(model.SetModeAsync(ReceiveMode.Off));
                    using var reopened = new AppController(false, state, new NoRadio());
                    Require(model.Pending.Count == 0 && !model.IsEnabled && model.Files.Count == 1 &&
                        reopened.Files.Single().FullPath == Path.Combine(inbox, "._Last-before-off.txt"),
                        "Off drains the last committed receipt into history exactly once");
                    return;
                }
                var old = Offer("Declined-file", "file", "declined", id =>
                {
                    receiver.Send(new { @do = "answer", id, accept = "true" });
                    Require(Next("error", id).GetProperty("operation").GetString() == "answer",
                        "A string cannot serve as consent for a real file");
                    Answer(id, false);
                });
                Offer("Declined-link", "link", "declined", id =>
                {
                    receiver.Send(new { @do = "answer", id = old, accept = true });
                    Answer(id, false);
                });
                Offer("Accepted-file", "file", "sent", id => Answer(id, true));
                Offer("Unanswered-link", "link", "declined", _ => SetAsk(false));
                Offer("Next-automatic-file", "file", "sent");
                SetAsk(true);
                Offer("Accepted-link", "link", "sent", id => Answer(id, true));
                Require(model.Pending.Count == 0 && model.Files.Count == 3,
                    "Only three approved offers reached desktop history");
                Wait(model.SetModeAsync(ReceiveMode.Off));
                Require(!model.IsEnabled && !model.IsBusy && model.Invitation is null &&
                    !Store.LoadPreferences(state, out _).Enabled, "The desktop closed the real receiver and persisted Off");
                using var closed = new System.Net.Sockets.TcpClient(System.Net.Sockets.AddressFamily.InterNetworkV6);
                try { closed.Connect(System.Net.IPAddress.IPv6Loopback, port); throw new IOException("Off left a listener behind"); }
                catch (System.Net.Sockets.SocketException e) when (e.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionRefused)
                { Require(true, "Off no longer accepts TCP connections"); }
            }
            finally { receiver.StopAsync().GetAwaiter().GetResult(); }
        }
    }
}
