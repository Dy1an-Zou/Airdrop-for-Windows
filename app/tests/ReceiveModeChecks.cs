// SPDX-License-Identifier: MIT
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Winawdl.Xiatiao;

internal static partial class FileInteractionChecks
{
    private static void CheckReceiveModes(string root)
    {
        var data = Directory.CreateDirectory(Path.Combine(root, "receive-modes")).FullName;
        var path = Path.Combine(data, "settings.json");
        Require(Store.LoadPreferences(data, out var bad, out var first).AskBeforeReceiving && !bad && first,
            "Fresh installs ask before receiving");
        Store.Write(path, new { Enabled = true, Name = "Office", Folder = data });
        var old = Store.LoadPreferences(data, out bad);
        Require(old.Enabled && !old.AskBeforeReceiving && !bad, "Existing enabled installs retain automatic reception");
        Store.Write(path, new { Enabled = false, Name = "Office", Folder = data });
        using (var off = new AppController(false, data, new NoRadio()))
        {
            off.StartSaved();
            Require(off.OffMode && !off.IsBusy, "Existing disabled profile stays off");
        }
        Store.Write(path, new { Enabled = true, Name = "Office", Folder = data, AskBeforeReceiving = "false" });
        Require(!Store.LoadPreferences(data, out bad).Enabled && bad, "Malformed consent choice cannot enable a receiver");
        Store.Write(path, new Preferences { Name = "Office", Folder = data, Enabled = true });
        var failedRadio = new NoRadio();
        using (var paused = new AppController(false, data, failedRadio))
        {
            paused.StartSaved();
            failedRadio.Fail();
            var dispatcher = Dispatcher.CurrentDispatcher;
            void Flush() => dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
            void ChooseOff()
            {
                var stop = dispatcher.InvokeAsync(() => paused.SetModeAsync(ReceiveMode.Off)).Task.Unwrap();
                var deadline = DateTime.UtcNow.AddSeconds(6);
                while (!stop.IsCompleted && DateTime.UtcNow < deadline) Flush();
                Require(stop.IsCompletedSuccessfully && !paused.IsEnabled, "Pausing does not prevent an explicit stop");
            }
            Flush();
            Require(!paused.IsEnabled && !paused.OffMode && Store.LoadPreferences(data, out bad).Enabled,
                "An adapter fault cannot masquerade as a saved Off setting");
            var hold = Directory.CreateDirectory(path + ".tmp");
            try
            {
                ChooseOff();
                Require(!paused.OffMode && Store.LoadPreferences(data, out bad).Enabled,
                    "Off remains selectable when the save failed");
            }
            finally { hold.Delete(); }
            ChooseOff();
            Require(paused.OffMode && !paused.IsBusy && !paused.HasError && failedRadio.Starts == 1 &&
                !Store.LoadPreferences(data, out bad).Enabled && !bad,
                "Choosing Off again saves the preference without restarting the receiver");
        }
        foreach (var ask in new[] { true, false })
        {
            Store.Write(path, new Preferences { Enabled = false, Name = "Office", Folder = data, AskBeforeReceiving = !ask });
            var radio = new NoRadio();
            using var model = new AppController(false, data, radio);
            var chosen = ask ? ReceiveMode.Ask : ReceiveMode.Always;
            model.SetModeAsync(chosen).GetAwaiter().GetResult();
            var saved = Store.LoadPreferences(data, out bad);
            Require(!bad && saved.Enabled && saved.AskBeforeReceiving == ask && radio.Starts == 1 && model.Mode == chosen,
                "The requested policy persists before startup " + chosen);
            var transition = model.SetModeAsync(ReceiveMode.Off);
            var dp = Dispatcher.CurrentDispatcher;
            var deadline = DateTime.UtcNow.AddSeconds(6);
            while (!transition.IsCompleted && DateTime.UtcNow < deadline)
                dp.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
            Require(transition.IsCompletedSuccessfully && !Store.LoadPreferences(data, out bad).Enabled && !bad &&
                !model.IsBusy && !model.IsEnabled && model.OffMode, "Off supersedes a pending start " + chosen);
            using var restart = new AppController(false, data, new NoRadio());
            restart.StartSaved();
            Require(restart.OffMode && !restart.IsBusy, "Off survives restart " + chosen);
        }
        JsonElement Ack(object value) => JsonSerializer.SerializeToElement(value);
        foreach (var ask in new[] { true, false })
        {
            Require(AppController.ConfirmedPolicy(Ack(new { ask, refused = new { } }), ask), "Matching policy acknowledgement");
            Require(!AppController.ConfirmedPolicy(Ack(new { ask = !ask, refused = new { } }), ask), "Opposite policy is rejected");
            Require(!AppController.ConfirmedPolicy(Ack(new { ask = ask.ToString(), refused = new { } }), ask), "String policy is rejected");
            Require(!AppController.ConfirmedPolicy(Ack(new { ask, refused = new { ask = "denied" } }), ask), "Refused policy is rejected");
            Require(!AppController.ConfirmedPolicy(Ack(new { ask }), ask), "Incomplete acknowledgement is rejected");
        }
        var decisions = new List<bool>();
        var single = new TransferItem();
        single.RequestDecision(decisions.Add);
        single.DeclineCommand!.Execute(null);
        single.AcceptCommand!.Execute(null);
        Require(decisions.SequenceEqual([false]), "Close or decline wins against a second reply");
        var revoked = new TransferItem();
        revoked.RequestDecision(decisions.Add);
        revoked.Withdraw();
        revoked.AcceptCommand!.Execute(null);
        Require(decisions.SequenceEqual([false]), "Revoked prompt cannot grant a transfer");
        Require(AppController.OfferLabel("\u202eOffice\r\n\u2069").Equals("Office"), "Prompt labels strip visual overrides");

        using var preview = new AppController(true);
        preview.Preview(false);
        var window = new XiatiaoWindow(preview);
        string Image(string name) => Path.Combine(data, name + ".png");
        AppChecks.Save(window, 860, 900, Image("ask"));
        RadioButton Option(string name) => (RadioButton)window.FindName(name + "Option");
        Require(Option("Ask").IsChecked == true && Option("Always").IsChecked == false &&
            Option("Off").IsChecked == false, "Main window presents one active mode");
        void Pick(string name, ReceiveMode mode)
        {
            Option(name).SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, (bool?)true);
            window.UpdateLayout();
            Require(preview.Mode == mode && Option(name).IsChecked == true &&
                new[] { "Always", "Ask", "Off" }.Count(n => Option(n).IsChecked == true) == 1,
                "WPF selection and model agree " + name);
        }
        Pick("Always", ReceiveMode.Always);
        Pick("Off", ReceiveMode.Off);
        Pick("Ask", ReceiveMode.Ask);
        preview.HandleEvent(Ack(new { @event = "asked", id = "ask1", sender = "同事的 iPhone", waits = true,
            files = new[] { new { name = "周末合照.heic" } } }));
        var offer = preview.Invitation ?? throw new Exception("Receiver did not create a prompt");
        var prompt = new InvitationWindow(offer);
        AppChecks.Save(prompt, 372, 204, Image("invitation"));
        AppChecks.Save(window, 860, 900, Image("incoming"));
        Require(!prompt.ShowActivated && !prompt.ShowInTaskbar && !prompt.Accept.IsDefault &&
            prompt.Accept.Command == offer.AcceptCommand && prompt.Decline.Command == offer.DeclineCommand,
            "Non-activating prompt buttons target the exact offer, with no default acceptance");
        preview.HandleEvent(Ack(new { @event = "asked", id = "ask2", sender = "iPad", waits = true, files = Array.Empty<object>(), links = 2 }));
        Require(preview.Invitation == offer, "New sender cannot replace the question on screen");
        preview.HandleEvent(Ack(new { @event = "answered", id = "ask1", how = "expired" }));
        Require(!offer.AwaitingDecision && preview.Invitation is { Id: "ask2", Description: "2 个网页链接" },
            "Expired file offer yields to the waiting link offer");
        var next = preview.Invitation!;
        offer.AcceptCommand!.Execute(null);
        Require(next.AwaitingDecision && !next.IsTransferring, "Stale click never applies to the next sender");
        preview.Language = "en";
        AppChecks.Save(window, 640, 720, Image("english-compact"));
        Require(next.Description == "2 web links" && Option("Ask").Content?.ToString() == "Ask every time",
            "Active confirmation and modes switch language in place");
        preview.Language = "zh-CN";
        Pick("Always", ReceiveMode.Always);
        Require(preview.Invitation is null && !next.AwaitingDecision, "Changing mode invalidates all old prompts");
        prompt.Dismiss();
        window.Close();
    }
}
