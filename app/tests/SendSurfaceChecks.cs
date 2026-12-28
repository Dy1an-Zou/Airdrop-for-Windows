// SPDX-License-Identifier: MIT
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Winawdl.Xiatiao;

internal static partial class FileInteractionChecks
{
    private static void CheckSendSurface(string root)
    {
        var folder = Path.Combine(root, "send-surface");
        Directory.CreateDirectory(folder);
        var oldFile = Path.Combine(folder, "old.txt");
        var first = Path.Combine(folder, "一份文件.txt");
        var second = Path.Combine(folder, "two files.txt");
        foreach (var path in new[] { first, second, oldFile }) File.WriteAllText(path, "sender fixture");
        using (var model = new AppController(true))
        {
            model.Preview(false);
            model.Sender.Preview();
            var window = new XiatiaoWindow(model);
            var overlay = (SendSurface)window.FindName("SendOverlay");
            overlay.SetDropHint(true, true);
            AppChecks.Save(window, 860, 720, Path.Combine(folder, "drop-target.png"));
            Require(!overlay.IsOpen && !overlay.IsHitTestVisible, "Drop hint does not intercept the device or shelf underneath");
            overlay.SetDropHint(false, true);
            Require(window.ShowSendFiles([first, second]) && window.IsSendPanelOpen &&
                model.Sender.Files.Select(x => x.FullPath).SequenceEqual([first, second]) &&
                model.Sender.SelectedPeer == null && !model.Sender.IsSending && model.Sender.SelectionError == null,
                "Explorer replaces stale files, opens the real picker, and never attempts automatic transmission");
            AppChecks.Save(window, 860, 720, Path.Combine(folder, "choose-recipient.png"));
            Require(!window.ShowSendFiles([first, folder]) && model.Sender.Files.Count == 2 && !overlay.CanChoose,
                "A rejected shell selection neither mutates nor permits sending the previous selection");
            Require(window.ShowSendFiles([second]) && overlay.CanChoose && model.Sender.Files.Single().FullPath == second,
                "A fresh valid shell request recovers the same sheet without old files");
            Require(window.CloseSendPanel() && !window.IsSendPanelOpen && model.Sender.IsLooking &&
                !window.CloseSendPanel(), "Dismissing the sheet leaves the sidebar search intact");
            Require(model.Sender.Files.Count == 0 && model.Sender.SelectedPeer is null,
                "Cancelling a draft clears its files and recipient");
            foreach (var source in new[] { "picker", "drop", "history", "Explorer" })
            {
                window.BeginSend();
                if (source == "picker") model.Sender.TryAddFiles([oldFile], replace: true);
                else if (source == "drop") FileDropInput.Receive(model.Sender, FileData(oldFile), DragDropEffects.Copy);
                else window.ShowSendFiles([oldFile]);
                Require(model.Sender.Files.Single().FullPath == oldFile, "Draft selected via " + source);
                overlay.DismissButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.BeginSend();
                FileDropInput.Receive(model.Sender, FileData(second), DragDropEffects.Copy);
                Require(model.Sender.Files.Single().FullPath == second && model.Sender.SelectionError is null &&
                        model.Sender.SelectedPeer is null, "Cancelled " + source + " draft never joins the next drop");
                FileDropInput.Receive(model.Sender, FileData(first), DragDropEffects.Copy);
                Require(model.Sender.Files.Count == 2, "Drop still appends inside one " + source + " draft");
                window.CloseSendPanel();
            }
            window.Close();
        }

        using (var model = new AppController(true))
        {
            model.Preview(false);
            var window = new XiatiaoWindow(model);
            void Search(object message) => model.Sender.HandleEvent(JsonSerializer.SerializeToElement(message));
            model.Sender.SetReady(true);
            model.Sender.BeginLooking();
            Search(new { @event = "looking", on = false, why = "search_unavailable" });
            Require(window.PeerHint.Text == L.T("搜索启动失败，请重新搜索。"),
                "Sidebar exposes a failed search with retry guidance");
            Search(new { @event = "looking", on = true, beacon = false });
            Require(window.PeerHint.Text == L.T("蓝牙发现未启动，请在 Apple 设备上保持 AirDrop 页面打开。"),
                "Sidebar explains missing Bluetooth discovery");
            Search(new { @event = "looking", on = true, beacon = true });
            Search(new { @event = "peer", id = "back", name = "Phone" });
            Require(window.PeerHint.Text == "", "A real peer replaces the discovery hint");
            Search(new { @event = "peer_gone", id = "back" });
            Require(window.PeerHint.Text == L.T("正在搜索附近设备…"), "Sidebar resumes searching when a device leaves");
            window.Close();
        }

        var commands = new List<JsonElement>();
        var sender = new SenderController(value => commands.Add(JsonSerializer.SerializeToElement(value)), (_, _) => { });
        void Emit(object value) => sender.HandleEvent(JsonSerializer.SerializeToElement(value));
        void Peer(string id, string name, string model) => Emit(new { @event = "peer", id, name, model });
        void SendUpdate(string id, string state, int done = 0) =>
            Emit(new { @event = "send", id, state, done, total = 100, reason = "broken" });
        sender.BeginLooking();
        sender.SetReady(true);
        Peer("phone", "My iPad", "iPhone15,2");
        Peer("tablet", "My iPad", "");
        Peer("computer", "Office", "MacBookPro18,2");
        Require(sender.Peers.Select(x => x.Kind).SequenceEqual(["iPhone", "iPad", "Mac"]),
            "The advertised model takes precedence over device-name guesses");
        var target = sender.Peers[0];
        var button = new Button { Tag = "SendPeer", DataContext = target };
        Require(ReferenceEquals(target, XiatiaoWindow.SidebarTarget(button)) &&
            XiatiaoWindow.SidebarTarget(new Button { DataContext = target }) == null,
            "Only explicitly marked device buttons are direct drop targets");
        sender.AddFiles([oldFile]);
        var own = FileData(first);
        own.SetData(ReceivedFileDrag.SourceFormat, true);
        Require(FileDropInput.Receive(sender, own, DragDropEffects.Copy, directTarget: target) == DragDropEffects.None &&
            sender.Files.Single().FullPath == oldFile && !sender.IsSending, "Dragging out across the sidebar cannot start a transfer");
        Require(FileDropInput.Receive(sender, FileData(first, second), DragDropEffects.Copy, directTarget: target) == DragDropEffects.Copy &&
            sender.IsSending && commands.Last().GetProperty("files").EnumerateArray().Select(x => x.GetString()).SequenceEqual([first, second]),
            "Direct device drop transmits exactly the dropped selection");
        var id = commands.Last().GetProperty("id").GetString()!;
        var shell = new SendWindow(sender);
        SendUpdate(id, "asking");
        sender.DismissSelection();
        Require(sender.IsSending && sender.Files.Count == 2, "Hide preserves an active batch");
        Require(target.IsWaiting && target.HasAction && !sender.SendTo(sender.Peers[1]), "Waiting for the peer allows cancellation but blocks a second transmission");
        SendUpdate(id, "sending", 62);
        AppChecks.Save(shell, 680, 560, Path.Combine(folder, "progress.png"));
        Require(!target.IsWaiting && target.ShowRing && target.ActivityText.Contains("62%"), "Progress follows the receiver's byte reports");
        SendUpdate(id, "failed", 62);
        sender.DismissSelection();
        AppChecks.Save(shell, 680, 560, Path.Combine(folder, "retry.png"));
        Require(target.HasFailed && target.ShowRing && sender.Files.Count == 2 && target.ActivityText.Contains("62%"),
            "Failed transfer keeps its progress and exact batch available for retry");
        Emit(new { @event = "peer_gone", id = target.Id });
        Require(!sender.SendTo(target) && sender.PanelPeers.Contains(target), "A departed device retains status without remaining a valid recipient");
        Peer("phone", "My iPad", "iPhone15,2");
        Require(sender.SendTo(target), "A rediscovered recipient can be selected again explicitly");
        id = commands.Last().GetProperty("id").GetString()!;
        SendUpdate(id, "declined");
        sender.DismissSelection();
        Require(target.HasFailed && target.HasAction && !target.ShowRing && sender.Files.Count == 2,
            "Declined transfers offer resend without pretending any bytes were delivered");
        Require(sender.SendTo(target), "The retained batch can be sent after a decline");
        id = commands.Last().GetProperty("id").GetString()!;
        sender.EndLooking();
        Require(sender.PanelPeers.Contains(target) && sender.IsSending && !sender.Peers.Any(),
            "Closing discovery during a transfer keeps the active recipient and cancel action visible");
        sender.CancelCommand.Execute(null);
        SendUpdate(id, "sending", 80);
        Require(!target.HasAction && sender.IsSending, "Late progress cannot re-enable a cancellation already requested");
        SendUpdate(id, "cancelled");
        sender.BeginLooking();
        Peer("phone", "My iPad", "iPhone15,2");
        File.AppendAllText(first, "changed after selection");
        Require(!sender.SendTo(target) && sender.Files.Count == 2 && sender.SelectionError != null,
            "The new picker still blocks a file whose identity changed before transmission");
        shell.Close();
    }
}
