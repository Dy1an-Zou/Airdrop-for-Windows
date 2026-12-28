// SPDX-License-Identifier: MIT
using System.IO;
using System.IO.Pipes;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Winawdl.Xiatiao;

internal static partial class FileInteractionChecks
{
    private static void CheckExplorer(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "explorer")).FullName;
        var first = Path.Combine(folder, "一张照片 100% & (1) #.jpg");
        var second = Path.Combine(folder, "--shutdown.txt");
        string[] paths = [first, second];
        foreach (var file in paths) File.WriteAllText(file, "Explorer handoff fixture");
        Require(ExplorerInbox.Valid(paths) && !ExplorerInbox.Valid([]) &&
            !ExplorerInbox.Valid(["relative"]) && !ExplorerInbox.Valid([first, "--shutdown"]) &&
            !ExplorerInbox.Valid([first + "\0anything"]) && !ExplorerInbox.Valid([@"\\.\COM1"]) &&
            !ExplorerInbox.Valid([@"\\?\GLOBALROOT\Device\"]) && !ExplorerInbox.Valid(Enumerable.Repeat(first, 257).ToArray()),
            "Shell handoff accepts absolute file names and rejects switches, control characters, devices and oversized batches");
        Require(Program.Main(["--send-files", "--shutdown"]) == 2 && Program.Main(["--shutdown", "--send-files", second]) == 2 &&
                Program.Main(["--send-files", "--xiatiao-radio-host"]) == 2 && Program.Main(["--send-files"]) == 2,
            "Explorer arguments cannot enter shutdown or privileged service dispatch");
        using var model = new AppController(true);
        model.Preview(false);
        var window = new XiatiaoWindow(model);
        var dispatcher = Dispatcher.CurrentDispatcher;
        string name = "Xiatiao.Test." + Guid.NewGuid().ToString("N");
        int requests = 0;
        using var inbox = new ExplorerInbox(name, files => dispatcher.InvokeAsync(() =>
        {
            ++requests;
            return window.ShowSendFiles(files);
        }).Task);
        bool Deliver(string[] files)
        {
            var task = ExplorerInbox.ForwardAsync(name, files);
            while (!task.IsCompleted) dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            return task.GetAwaiter().GetResult();
        }
        using (var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.CurrentUserOnly))
        {
            pipe.Connect(3000);
            pipe.Write(new byte[] { 0xff, 0xff, 0xff, 0x7f });
        }
        Require(Deliver(paths) && requests == 1 && window.IsSendPanelOpen &&
            model.Sender.Files.Select(f => f.FullPath).SequenceEqual(paths) && model.Sender.SelectedPeer is null && !model.Sender.IsSending,
            "Current-user pipe recovers after invalid length and places the exact Explorer selection in one picker");
        Require(!Deliver([first, folder]) && requests == 2 && !model.Sender.IsSending &&
                model.Sender.Files.Count == 2 && Deliver([second]) && model.Sender.Files.Single().FullPath == second,
            "A folder is rejected atomically and a later click replaces, rather than appends to, the stale selection");
        window.CloseSendPanel();
        model.Files.Add(new ReceivedItem { FullPath = first, ReceivedAt = DateTimeOffset.Now });
        model.Files.Add(new ReceivedItem { FullPath = second, ReceivedAt = DateTimeOffset.Now });
        window.Category1.IsChecked = true;
        Require(window.FileList.Items.Count == 1 && window.FileList.Items[0] == model.Files[0], "Photo category filters the shelf");
        window.ApplyLayout(640);
        Require(window.Category0.IsChecked == true && window.FileList.Items.Count == 2, "Compact width never hides the active filter");
        var fontFolder = Path.Combine(AppContext.BaseDirectory, "assets", "fonts");
        foreach (var family in new[] { "Inter", "Noto Sans SC" })
        foreach (var weight in new[] { FontWeights.Regular, FontWeights.Medium, FontWeights.SemiBold })
        {
            var font = new FontFamily(new Uri(fontFolder + Path.DirectorySeparatorChar), "./#" + family);
            var face = new Typeface(font, FontStyles.Normal, weight, FontStretches.Normal);
            Require(face.TryGetGlyphTypeface(out var glyphs) && glyphs.Weight == weight &&
                glyphs.FontUri.LocalPath.StartsWith(fontFolder, StringComparison.OrdinalIgnoreCase) &&
                glyphs.GlyphCount > (family == "Inter" ? 2500 : 30000), "Full local typeface " + family + " " + weight);
        }
        window.Close();
    }
}
