// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.IO;
using System.Media;
using System.Security.Principal;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Winawdl.Xiatiao;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Keep Explorer arguments out of every maintenance and service switch.
        string[]? selection = null;
        if (args is ["--send-files", ..])
        {
            selection = args[1..];
            if (!ExplorerInbox.Valid(selection)) return 2;
            args = [];
        }
        else if (args.Contains("--send-files")) return 2;
        if (args.Contains("--xiatiao-radio-host")) return RadioHost.Run(Array.Empty<string>());
        if (args.Contains("--xiatiao-host-check")) return RadioHost.Check(Array.Empty<string>());
        if (args is ["--xiatiao-adapters"]) return RadioInventory.Check(false, false);
        if (args is ["--xiatiao-adapter-check"] or ["--xiatiao-adapter-check", "--china-indoor"])
            return RadioInventory.Check(true, args.Length == 2);
        if (args is ["--xiatiao-radio-bundle-check"])
        {
            try { RadioBundle.CheckPackage(AppContext.BaseDirectory); return 0; }
            catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
        }
        if (Array.IndexOf(args, "--xiatiao-backend-check") is var backendIndex && backendIndex >= 0)
            return RadioBackendChecks.Run(backendIndex + 1 < args.Length ? args[backendIndex + 1] : null);
        if (args.Contains("--xiatiao-check")) return AppChecks.Run(args);
        if (Array.IndexOf(args, "--xiatiao-language-check") is var languageIndex && languageIndex >= 0 && languageIndex + 1 < args.Length) return LanguageChecks.Run(args[languageIndex + 1]);
        if (Array.IndexOf(args, "--xiatiao-ui-check") is var uiIndex && uiIndex >= 0 && uiIndex + 1 < args.Length) return UiChecks.Run(args[uiIndex + 1]);
        if (args.Contains("--xiatiao-render")) return AppChecks.Render(args);
        // The task elevates only the radio host. Never start a network receiver as admin.
        if (new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) return 8;
        Directory.CreateDirectory(Store.Root);
        var sid = WindowsIdentity.GetCurrent().User!.Value;
        using var mutex = new Mutex(true, "Local\\XiatiaoAirDrop.App." + sid, out var first);
        using var wake = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\XiatiaoAirDrop.Show." + sid);
        using var stop = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\XiatiaoAirDrop.Stop." + sid);
        if (args.Contains("--shutdown")) { if (!first) stop.Set(); return 0; }
        var inboxName = ExplorerInbox.SessionName(sid);
        if (!first && selection is not null)
            return ExplorerInbox.ForwardAsync(inboxName, selection).GetAwaiter().GetResult() ? 0 : 3;
        if (!first) { if (!args.Contains("--hidden")) wake.Set(); return 0; }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        DesktopTheme.Monitor(app);
        var smoke = args.Contains("--tray-check");
        using var model = new AppController(preview: smoke);
        // A tray-only session can run for days without needing a visual tree.
        XiatiaoWindow? main = null;
        var closing = false;
        using var notices = new TransferNotices(model, () => closing || main?.ForegroundWindow == true);
        notices.OpenRequested += Show;
        XiatiaoWindow GetWindow()
        {
            if (main is not null) return main;
            var window = new XiatiaoWindow(model);
            var area = SystemParameters.WorkArea;
            window.MinHeight = Math.Min(window.MinHeight, area.Height);
            window.MinWidth = Math.Min(window.MinWidth, area.Width);
            window.Width = Math.Min(window.Width, area.Width);
            window.Height = Math.Min(window.Height, area.Height);
            window.Closing += (_, e) => { if (!closing) { e.Cancel = true; window.Hide(); } };
            window.Activated += (_, _) => notices.Queue();
            window.Deactivated += (_, _) => notices.Queue();
            window.IsVisibleChanged += (_, _) => notices.Queue();
            window.SettingsVisibilityChanged += notices.Queue;
            app.MainWindow = main = window;
            return window;
        }
        using var icon = new System.Drawing.Icon(Path.Combine(AppContext.BaseDirectory, "assets", "xiatiao-airdrop.ico"));
        using var tray = new Forms.NotifyIcon { Icon = icon, Text = L.ProductName, Visible = true };
        void Show()
        {
            if (closing) return;
            var window = GetWindow();
            window.Show();
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            if (!window.Activate() && !window.Topmost)
            {
                // Windows may reserve keyboard focus for the foreground application.
                window.Topmost = true;
                window.Topmost = false;
            }
        }
        using var inviteSound = new SoundPlayer(Path.Combine(AppContext.BaseDirectory, "assets", "airdrop_invite.wav"));
        model.ReceiveAccepted += () =>
        {
            try { inviteSound.Load(); inviteSound.Play(); }
            catch (Exception error) when (error is IOException or TimeoutException or InvalidOperationException)
            { Trace.TraceWarning("AirDrop invitation sound: {0}", error.Message); }
        };
        using var inbox = smoke ? null : new ExplorerInbox(inboxName, files => app.Dispatcher.InvokeAsync(() =>
        {
            if (closing) return false;
            Show();
            return GetWindow().ShowSendFiles(files);
        }).Task);
        using var menu = new Forms.ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = true, AutoSize = false,
            Width = 226, Height = 286, Font = new System.Drawing.Font("Microsoft YaHei UI", 9) };
        var header = new Forms.ToolStripLabel { TextAlign = System.Drawing.ContentAlignment.MiddleLeft };
        var statusLine = new Forms.ToolStripLabel { TextAlign = System.Drawing.ContentAlignment.MiddleLeft };
        menu.Items.Add(header);
        menu.Items.Add(statusLine);
        menu.Items.Add(new Forms.ToolStripSeparator());
        var policies = new[] { (ReceiveMode.Always, "始终允许"), (ReceiveMode.Ask, "每次询问"), (ReceiveMode.Off, "彻底关闭") }
            .Select(option =>
            {
                var item = new Forms.ToolStripMenuItem();
                item.Click += async (_, _) => await model.SetModeAsync(option.Item1);
                menu.Items.Add(item);
                return (Mode: option.Item1, Label: option.Item2, Item: item);
            }).ToArray();
        menu.Items.Add(new Forms.ToolStripSeparator());
        var open = menu.Items.Add("", null, (_, _) => Show());
        var send = menu.Items.Add("", null, (_, _) => { Show(); GetWindow().BeginSend(); });
        var settings = menu.Items.Add("", null, (_, _) => { Show(); GetWindow().ShowSettings(); });
        var folder = menu.Items.Add("", null, (_, _) => model.OpenFolderCommand.Execute(null));
        menu.Items.Add(new Forms.ToolStripSeparator());
        var quit = new Forms.ToolStripMenuItem(L.T("退出")); menu.Items.Add(quit);
        void UpdateTrayLanguage(object? sender = null, EventArgs? args = null)
        {
            header.Text = model.DeviceName.Replace("&", "&&");
            statusLine.Text = "● " + model.DiscoveryText;
            open.Text = L.T("打开 Airdrop for Windows"); folder.Text = L.T("打开储存位置");
            send.Text = L.T("发送文件…"); settings.Text = L.T("设置…"); quit.Text = L.T("退出");
            foreach (var option in policies)
            {
                option.Item.Text = L.T(option.Label);
                option.Item.Checked = option.Mode == ReceiveMode.Off ? model.OffMode : option.Mode == model.Mode;
                option.Item.Enabled = option.Mode == ReceiveMode.Off || model.CanChooseMode;
            }
            var status = L.ProductName + " · " + model.StatusText +
                (model.IsEnabled ? " · " + L.T(model.AskMode ? "每次询问" : "始终允许") : "");
            tray.Text = status[..Math.Min(63, status.Length)];
        }
        void SyncClassicMenu(object? sender, EventArgs args) => ExplorerInbox.RefreshClassicTitle();
        if (!smoke)
        {
            ExplorerInbox.RefreshClassicTitle();
            L.Changed += SyncClassicMenu;
        }
        L.Changed += UpdateTrayLanguage; UpdateTrayLanguage();
        menu.Opening += (_, _) =>
        {
            UpdateTrayLanguage();
            send.Enabled = main?.IsSettingsOpen != true;
            settings.Enabled = main?.IsSendPanelOpen != true;
            TrayAppearance.Apply(menu, header, statusLine);
        };
        async void Exit()
        {
            if (closing) return; closing = true; quit.Enabled = false;
            try
            {
                if (!await model.ShutdownAsync()) Trace.TraceWarning("Exiting without a confirmed radio shutdown.");
                tray.Visible = false; app.Shutdown();
            }
            catch (Exception error)
            {
                closing = false; quit.Enabled = true;
                tray.ShowBalloonTip(8000, L.T("操作未完成"), L.Error(error.Message), Forms.ToolTipIcon.Warning);
            }
        }
        quit.Click += (_, _) => Exit();
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) Show(); };
        tray.BalloonTipClicked += (_, _) => Show();
        model.Notification += (title, text) => tray.ShowBalloonTip(10000, title, text, Forms.ToolTipIcon.Info);
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(model.Mode) or nameof(model.StatusText)) UpdateTrayLanguage();
        };
        app.SessionEnding += (_, _) => model.Dispose();
        var registered = ThreadPool.RegisterWaitForSingleObject(wake, (_, _) => app.Dispatcher.BeginInvoke((Action)Show), null, -1, false);
        var stopRegistered = ThreadPool.RegisterWaitForSingleObject(stop, (_, _) => app.Dispatcher.BeginInvoke((Action)Exit), null, -1, false);
        app.DispatcherUnhandledException += (_, e) =>
        {
            try { File.AppendAllText(Path.Combine(Store.Root, "application.log"), DateTimeOffset.Now + " " + e.Exception + Environment.NewLine); } catch (IOException) { }
            tray.ShowBalloonTip(8000, L.T("操作未完成"), L.Error(e.Exception.Message), Forms.ToolTipIcon.Warning); e.Handled = true;
        };
        DispatcherTimer? checkTimer = null;
        app.Startup += (_, _) =>
        {
            if (smoke)
            {
                checkTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                checkTimer.Tick += (_, _) =>
                {
                    checkTimer.Stop();
                    var index = Array.IndexOf(args, "--tray-check");
                    if (index + 1 < args.Length) Store.Write(Path.Combine(args[index + 1], "tray-check.json"), new { hiddenWindow = main?.IsVisible != true, createdWindow = main is not null, trayConfigured = tray.Visible, iconLoaded = icon.Width > 0, radioStarted = false, processId = Environment.ProcessId });
                    Exit();
                };
                checkTimer.Start();
            }
            else
            {
                if (!args.Contains("--hidden")) Show();
                if (selection is not null) GetWindow().ShowSendFiles(selection);
                model.StartSaved();
            }
        };
        try { app.Run(); }
        finally { L.Changed -= SyncClassicMenu; L.Changed -= UpdateTrayLanguage; registered.Unregister(null); stopRegistered.Unregister(null); tray.Visible = false; }
        return 0;
    }
}
