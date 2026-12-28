// SPDX-License-Identifier: MIT
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Winawdl.Xiatiao;

internal interface IRadioControl : IDisposable
{
    int ReceiverPort => ReceiverPorts.Preferred;
    TimeSpan StopReplyTimeout => TimeSpan.FromSeconds(30);
    event Action<string, string>? StateChanged;
    Task StartAsync();
    Task StopAsync();
}

internal interface ILoginStartup
{
    bool Enabled { get; set; }
}

internal sealed class WindowsLoginStartup : ILoginStartup
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Entry = "XiatiaoAirDrop";
    public bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Run);
            return key?.GetValue(Entry) is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(Run);
            if (value) key.SetValue(Entry, "\"" + Path.Combine(AppContext.BaseDirectory, "XiatiaoAirDrop.exe") + "\" --hidden");
            else key.DeleteValue(Entry, false);
        }
    }
}

public sealed partial class AppController : Observable, IDisposable
{
    private readonly Dispatcher _ui;
    private readonly string _data;
    private readonly bool _preview;
    internal string? WindowStateFile => _preview ? null : Path.Combine(_data, "window-state.json");
    public string DiscoveryText => _enabled && (Sender.IsReady || _preview) && !IsBusy
        ? L.T("附近设备可以找到") : StatusText;
    public bool Discoverable => _enabled && (Sender.IsReady || _preview) && !IsBusy;
    public string FolderName => Path.GetFileName(Path.TrimEndingDirectorySeparator(SaveFolder)) is { Length: > 0 } name ? name : SaveFolder;
    private readonly Preferences _settings;
    private readonly Store.HistoryTarget _history;
    private bool _damagedSettings, _firstRun;
    private readonly ILoginStartup _startup;
    private Task _settingsTail = Task.CompletedTask;
    private string? _requestedName;
    internal string EditingName => _requestedName ?? DeviceName;
    private readonly IRadioControl _radio;
    private ReceiverProcess? _receiver;
    private ReceiverProcess? _drainingReceiver;
    private TaskCompletionSource? _fileOperation;
    private readonly HashSet<string> _receiveFolders = new(StringComparer.OrdinalIgnoreCase);
    private bool _enabled, _busy, _disposed, _faultCleanup, _shuttingDown, _detailIsLiteral;
    private bool _receiverWasReady, _automaticRetryUsed;
    private int _intentVersion;
    private bool _recovering;
    private string _name, _status = "AirDrop 已关闭", _detail = "打开后，附近的 Apple 设备可以向你发送文件。", _error = "";
    // A local file operation must never replace the failure used by radio recovery.
    private Exception? _fileWarning;
    private (string Template, object[] Arguments)? _batchError;
    private readonly DispatcherTimer _fileErrorTimer;
    private bool _errorDismissed;
    private TaskCompletionSource<bool>? _radioStopped;
    private Task<bool>? _stopping;
    public event Action<string, string>? Notification;
    public event Action? ReceiveAccepted;
    public event Action? FilesReceived;
    internal event Action<IReadOnlyList<ReceivedItem>>? Receipt;
    public ObservableCollection<ReceivedItem> Files { get; }
    private int? _liveCount;
    private int LiveCount => _liveCount ??= Files.Count(f => f.IsLivePhoto);
    public ObservableCollection<TransferItem> Pending { get; } = new();
    public SenderController Sender { get; }
    public string DeviceName { get => _name; set { _name = value; Changed(); } }
    public string SaveFolder => _settings.Folder;
    internal AppTheme Theme => _settings.Theme;
    internal bool TrySetTheme(AppTheme mode)
    {
        if (!Enum.IsDefined(mode)) return false;
        if (mode == Theme) return true;
        var previous = Theme;
        _settings.Theme = mode;
        try { Save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _settings.Theme = previous;
            ReportFileError("主题未能保存，已保留原来的选择。");
            return false;
        }
        DesktopTheme.Select(mode);
        return true;
    }
    public LanguageOption[] LanguageOptions => L.Options;
    public string Language
    {
        get => _settings.Language;
        set
        {
            var next = L.Normalize(value);
            if (_settings.Language == next) return;
            var previous = _settings.Language;
            try { _settings.Language = next; Save(); L.SetLanguage(next); Changed(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { _settings.Language = previous; Error("语言设置未保存：" + error.Message); Changed(); }
        }
    }
    private const string StartupSaveFailure = "自启动设置未保存：";
    public bool AutoStart
    {
        get => _settings.AutoStart;
        set
        {
            if (_settings.AutoStart == value) return;
            var previous = AutoStart;
            var saved = false;
            try
            {
                // Never touch Windows if the preference cannot be committed.
                _settings.AutoStart = value;
                Save();
                saved = true;
                if (!_preview) _startup.Enabled = value;
                if (_error.StartsWith(StartupSaveFailure, StringComparison.Ordinal)) ClearError();
            }
            catch (Exception e) when (StartupError(e))
            {
                _settings.AutoStart = previous;
                if (saved)
                {
                    try { Save(); }
                    catch (Exception restore) when (StartupError(restore))
                    { Trace.TraceWarning("Startup preference rollback: {0}", restore.Message); }
                }
                Error(StartupSaveFailure + e.Message);
            }
            Changed();
        }
    }
    private static bool StartupError(Exception e) => e is IOException or UnauthorizedAccessException or System.Security.SecurityException;
    public bool IsEnabled { get => _enabled; set { if ((!_busy || !value) && value != _enabled) _ = SetEnabledAsync(value); } }
    public bool IsBusy => _busy || _modeBeforeChange.HasValue;
    public string StatusText => L.T(_status);
    private int _channel;
    private bool _automatic;
    public string ChannelText => _channel == 0 ? "" :
        L.F(_automatic ? "自动 · {0} GHz · 信道 {1}" : "{0} GHz · 信道 {1}",
            _channel == 6 ? "2.4" : "5", _channel);
    private void SetChannel(string? frame)
    {
        var (channel, automatic) = frame switch
        {
            "auto/6" => (6, true), "auto/149" => (149, true),
            "fixed/6" => (6, false), "fixed/149" => (149, false),
            _ => (0, false)
        };
        if (_channel == channel && _automatic == automatic) return;
        (_channel, _automatic) = (channel, automatic);
        Changed(nameof(ChannelText));
        RecordState();
    }
    public string StatusDetail => _enabled && _modeBeforeChange.HasValue ? L.T("正在切换接收方式…") :
        _detailIsLiteral ? _detail : L.T(_detail);
    public string ErrorText
    {
        get
        {
            var message = _errorDismissed ? "" : L.Error(_error);
            if (_batchError is { } batch)
                message = Append(message, L.F(batch.Template, batch.Arguments.Select(arg => arg is Exception e ? FileErrorText(e) : arg).ToArray()));
            return _fileWarning is null ? message : Append(message, FileErrorText(_fileWarning));

            static string Append(string previous, string text) => previous.Length == 0 ? text : previous + Environment.NewLine + text;
        }
    }
    public bool HasError => (!_errorDismissed && _error.Length != 0) || _batchError is not null || _fileWarning is not null;
    public ICommand DismissErrorCommand { get; }
    public string FileCountText => L.F(LiveCount != 0 ? "{0} 项" : "{0} 个文件", Files.Count);
    public ICommand SaveNameCommand { get; }
    public ICommand BrowseFolderCommand { get; }
    public ICommand OpenFolderCommand { get; }
    public ICommand OpenFileCommand { get; }
    public ICommand ShowFileCommand { get; }
    public ICommand ClearHistoryCommand { get; }
    public ICommand OpenNoticesCommand { get; }

    public AppController(bool preview = false, string? dataRoot = null) : this(preview, dataRoot, new RadioClient()) { }
    internal AppController(bool preview, string? dataRoot, IRadioControl radio, ILoginStartup? startup = null)
    {
        _startup = startup ?? new WindowsLoginStartup();
        _ui = Dispatcher.CurrentDispatcher; _preview = preview; _data = dataRoot ?? Store.Root; _radio = radio;
        _fileErrorTimer = new DispatcherTimer(DispatcherPriority.Background, _ui) { Interval = TimeSpan.FromSeconds(8) };
        _fileErrorTimer.Tick += (_, _) => ClearTransientFileError();
        DismissErrorCommand = new ActionCommand(_ =>
        {
            if (_fileWarning is not null) ClearTransientFileError();
            else if (_batchError is not null) { _batchError = null; NotifyError(); }
            else { _errorDismissed = true; NotifyError(); }
        });
        _settings = preview ? new() : Store.LoadPreferences(_data, out _damagedSettings, out _firstRun);
        _settings.Language = L.Normalize(_settings.Language);
        if (!preview)
        {
            L.SetLanguage(_settings.Language);
            DesktopTheme.Select(_settings.Theme);
        }
        else _settings.Language = L.Language;
        _name = _settings.Name;
        Sender = new SenderController(command =>
        {
            if (_preview) throw new IOException("预览模式不会发送文件");
            if (_receiver is null) throw new IOException("请先打开 AirDrop");
            _receiver.Send(command);
        }, Notify);
        Sender.PropertyChanged += (_, args) => { if (args.PropertyName is nameof(SenderController.StatusText) or nameof(SenderController.IsSending)) RecordState(); };
        if (!preview)
        {
            _settings.AutoStart = _startup.Enabled;
            var rows = Store.LoadHistory(_data, out _history, out var damagedHistory);
            Files = new(LivePhotos.Group(rows));
            if (damagedHistory)
                _batchError = (string.IsNullOrEmpty(_history.Path)
                    ? "接收记录和恢复副本均不可读。原件已保留，暂时无法保存新记录。"
                    : "原接收记录不完整，已保留原件。新记录将单独保存到恢复副本。", Array.Empty<object>());
            if (_damagedSettings) _error = "设置读取失败，接收已暂停。请检查名称和储存位置后手动开启。";
        }
        else Files = new();
        Files.CollectionChanged += (_, _) => _liveCount = null;
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SaveFolder)) Changed(nameof(FolderName));
            if (e.PropertyName is nameof(IsBusy) or nameof(IsEnabled) or nameof(StatusText))
            { Changed(nameof(DiscoveryText)); Changed(nameof(Discoverable)); }
        };
        Sender.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SenderController.IsReady))
            { Changed(nameof(DiscoveryText)); Changed(nameof(Discoverable)); }
        };
        SaveNameCommand = new ActionCommand(_ => Protect(SaveName));
        BrowseFolderCommand = new ActionCommand(_ => Protect(BrowseFolder));
        OpenFolderCommand = new ActionCommand(_ => FileAction(() => { Directory.CreateDirectory(SaveFolder); Open(SaveFolder); }));
        OpenFileCommand = new ActionCommand(item => FileAction(() => OpenItem(item, false)));
        ShowFileCommand = new ActionCommand(item => FileAction(() => OpenItem(item, true)));
        ClearHistoryCommand = new ActionCommand(_ => RemoveHistory(Files));
        OpenNoticesCommand = new ActionCommand(_ => Protect(() => Open(Path.Combine(AppContext.BaseDirectory, "licenses", "THIRD-PARTY-NOTICES.md"))));
        _radio.StateChanged += (state, detail) => Dispatch(() => RadioState(state, detail));
        L.Changed += LanguageChanged;
    }
    public void StartSaved()
    {
        if (_preview) return;
        if (!_settings.Enabled) { RecordState(); return; }
        if (_firstRun)
        {
            try { Save(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _settings.Enabled = false;
                Error("首次设置未能保存，接收已暂停。");
                return;
            }
        }
        _ = SetEnabledAsync(true);
    }
    private const string OffSaveWarning = "关闭偏好未能保存。正在停止接收，下次启动时可能仍会开启。";
    private void Save()
    {
        if (_preview) return;
        var path = Path.Combine(_data, "settings.json");
        if (_damagedSettings && File.Exists(path))
        {
            var backup = path + ".unreadable";
            if (!File.Exists(backup)) File.Copy(path, backup, false);
            else if (!File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(backup)))
                throw new IOException("已有不同的损坏设置备份，原件已保留。");
        }
        Store.Write(path, _settings);
        _damagedSettings = _firstRun = false;
        if (_offSavePending)
        {
            _offSavePending = false;
            if (_error == OffSaveWarning) ClearError();
            NotifyMode();
        }
    }
    private void SaveHistory(ReceivedItem[] records)
    {
        if (!_preview) _history.Save(LivePhotos.Expand(records).ToArray());
    }
    internal void ConfirmFiles(ReceivedItem[] old, ReceivedItem[] current)
    {
        if (old.Length != current.Length || old.Length == 0) throw new IOException(FileIdentity.Changed);
        var updates = new Dictionary<ReceivedItem, ReceivedItem>();
        for (int i = 0; i < old.Length; ++i)
        {
            if (!Files.Contains(old[i]) || !string.Equals(old[i].FullPath, current[i].FullPath, StringComparison.OrdinalIgnoreCase))
                throw new IOException(FileIdentity.Changed);
            FileIdentity.VerifiedPath(current[i]);
            if (old[i].LiveVideo is { } before)
            {
                if (current[i].LiveVideo is not { } after ||
                    !before.FullPath.Equals(after.FullPath, StringComparison.OrdinalIgnoreCase))
                    throw new IOException(FileIdentity.Changed);
                FileIdentity.VerifiedPath(after);
            }
            else if (current[i].IsLivePhoto) throw new IOException(FileIdentity.Changed);
            updates.Add(old[i], current[i]);
        }
        SaveHistory(Files.Select(f => updates.GetValueOrDefault(f, f)).ToArray());
        foreach (var pair in updates) Files[Files.IndexOf(pair.Key)] = pair.Value;
        RecordState();
    }
    public bool RemoveHistory(IEnumerable<ReceivedItem> items)
    {
        var selected = items.ToHashSet();
        if (selected.Count == 0) return true;
        // Do not announce a successful removal if it will be undone at the next launch.
        try { SaveHistory(Files.Where(file => !selected.Contains(file)).ToArray()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ReportFileError("接收记录未能保存：{0}", e);
            return false;
        }
        if (ReferenceEquals(items, Files)) Files.Clear();
        else foreach (var item in selected) Files.Remove(item);
        Changed(nameof(FileCountText));
        RecordState();
        ClearTransientFileError();
        return true;
    }

    // Shell recycling is one operation per physical file. A partial success
    // must leave the remaining original visible and independently actionable.
    internal bool RemoveRecycled(IEnumerable<ReceivedItem> completed)
    {
        var done = completed.ToHashSet();
        if (done.Count == 0) return true;
        static ReceivedItem Single(ReceivedItem item) => new()
        {
            FullPath = item.FullPath, ReceivedAt = item.ReceivedAt, Identity = item.Identity, Bytes = item.Bytes,
            SenderName = item.SenderName, BatchId = item.BatchId
        };
        var survivors = new Dictionary<ReceivedItem, ReceivedItem?>();
        foreach (var row in Files)
        {
            if (done.Contains(row))
                survivors[row] = row.LiveVideo is { } video && !done.Contains(video) ? Single(video) : null;
            else if (row.LiveVideo is { } moved && done.Contains(moved))
                survivors[row] = Single(row);
        }
        try { SaveHistory(Files.Select(row => survivors.GetValueOrDefault(row, row)).OfType<ReceivedItem>().ToArray()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ReportFileError("接收记录未能保存：{0}", e);
            return false;
        }
        foreach (var (row, left) in survivors)
        {
            if (left == null) Files.Remove(row);
            else Files[Files.IndexOf(row)] = left;
        }
        Changed(nameof(FileCountText));
        RecordState();
        ClearTransientFileError();
        return true;
    }
    private static string FileErrorText(Exception error) => error is FileNotFoundException { FileName: { Length: > 0 } name }
        ? L.F("找不到文件“{0}”。文件可能已移动或删除，接收记录仍保留。", Path.GetFileName(name))
        : L.Error(error.Message);
    internal void FileAction(Action action)
    {
        try { action(); ClearTransientFileError(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException or
            System.Security.SecurityException or InvalidOperationException) { ReportFileError(e); }
    }
    public void ReportFileError(string message) => ReportFileError(new IOException(message));
    internal void ReportFileError(Exception error)
    {
        _fileErrorTimer.Stop();
        _fileWarning = error;
        if (error is FileNotFoundException { FileName: { } path })
            foreach (var file in Files.Where(f => string.Equals(f.FullPath, path, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(f.LiveVideo?.FullPath, path, StringComparison.OrdinalIgnoreCase)))
                file.RefreshAvailability();
        _fileErrorTimer.Start();
        NotifyError();
    }
    // Preserve partial operation counts until acknowledged, even when a later transfer succeeds.
    public void ReportFileError(string template, params object[] arguments)
    {
        _fileErrorTimer.Stop();
        _fileWarning = null;
        _batchError = (template, arguments);
        NotifyError();
    }
    internal void ClearTransientFileError()
    {
        if (_fileWarning is null) return;
        _fileErrorTimer.Stop();
        _fileWarning = null;
        NotifyError();
    }
    private void SaveName()
    {
        var name = DeviceName.Trim();
        if (!Store.ValidName(name))
            throw new IOException("名称请使用 1–63 个 UTF-8 字节，不能包含路径符号或控制字符。");
        _ = ApplySettingAsync("name", name);
    }

    internal static bool AcceptedSetting(JsonElement reply, string field, string value)
    {
        if (!reply.TryGetProperty("refused", out var refused) || refused.ValueKind != JsonValueKind.Object ||
            refused.EnumerateObject().Any() || !reply.TryGetProperty(field, out var actual) || actual.ValueKind != JsonValueKind.String)
            return false;
        if (field == "name") return actual.GetString() == value;
        return string.Equals(Path.TrimEndingDirectorySeparator(actual.GetString()!), Path.TrimEndingDirectorySeparator(value),
            StringComparison.OrdinalIgnoreCase);
    }

    internal Task ApplySettingAsync(string field, string value)
    {
        if (field == "name")
        {
            if (_requestedName == value) return _settingsTail;
            _requestedName = value;
        }
        return _settingsTail = ApplyAfterAsync(_settingsTail, field, value);
    }

    private async Task ApplyAfterAsync(Task previous, string field, string value)
    {
        await previous;
        // A panel can close or reopen while the engine is acknowledging a
        // name. The latest edit belongs to the application, not to the panel.
        if (field == "name" && _requestedName != value) return;
        try
        {
            if (IsBusy || _shuttingDown || _disposed) { Error("请等待上一次设置生效。"); return; }
            await CommitSettingAsync(field, value);
        }
        finally
        {
            if (field == "name" && _requestedName == value) _requestedName = null;
        }
    }

    private async Task CommitSettingAsync(string field, string value)
    {
        var name = field == "name";
        var before = name ? _settings.Name : _settings.Folder;
        var process = _receiver;
        var mayHaveChanged = false;
        try
        {
            if (name && !Store.ValidName(value)) throw new IOException("名称请使用 1–63 个 UTF-8 字节，不能包含路径符号或控制字符。");
            if (!name && !Directory.Exists(value)) throw new IOException("目标文件夹不存在。");
            if (process is not null)
            {
                // A transfer may start as soon as the receiver handles this command,
                // even when the settings file subsequently fails to commit.
                if (!name) _receiveFolders.Add(Path.GetFullPath(value));
                mayHaveChanged = true;
                var reply = await process.ChangeAsync(field, value);
                if (!AcceptedSetting(reply, field, value) || !ReferenceEquals(process, _receiver) || _disposed)
                    throw new IOException("接收服务未确认设置，已取消本次修改。");
            }
            if (name) _settings.Name = value; else _settings.Folder = value;
            Save();
            if (name) DeviceName = value;
            else { _receiveFolders.Add(value); Changed(nameof(SaveFolder)); }
            ClearError();
            if (name && _enabled && Pending.Count == 0) Status("接收已开启", "名称已保存，新的发送请求将使用这个名称。");
        }
        catch (Exception error)
        {
            if (name) { _settings.Name = before; DeviceName = before; } else _settings.Folder = before;
            if (mayHaveChanged && process is not null && ReferenceEquals(process, _receiver) && !_disposed)
            {
                try
                {
                    var restored = await process.ChangeAsync(field, before);
                    if (!AcceptedSetting(restored, field, before)) throw new IOException();
                }
                catch
                {
                    if (ReferenceEquals(process, _receiver) && !_disposed)
                        RadioFault("无法确认设置已恢复，接收已暂停。请重新开启。");
                    return;
                }
            }
            if (!_disposed) Error(error is TimeoutException ? "接收服务未确认设置，已取消本次修改。" : error.Message);
        }
    }

    private void BrowseFolder()
    {
        if (Pending.Count != 0) throw new IOException("请等当前来件传输结束，再更换储存位置。");
        var picker = new OpenFolderDialog { Title = L.T("选择 AirDrop 文件储存位置"), InitialDirectory = Directory.Exists(SaveFolder) ? SaveFolder : "" };
        if (picker.ShowDialog() != true) return;
        var chosen = Path.GetFullPath(picker.FolderName);
        Store.ReceivedPath(chosen, ".xiatiao-path-check");
        var probe = Path.Combine(chosen, ".xiatiao-" + Guid.NewGuid().ToString("N"));
        using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
        if (Pending.Count != 0) throw new IOException("请等当前来件传输结束，再更换储存位置。");
        _ = ApplySettingAsync("folder", chosen);
    }
    private void OpenItem(object? item, bool reveal)
    {
        if (item is not ReceivedItem file || !Files.Contains(file)) return;
        file.RefreshAvailability();
        if (reveal) ReceivedFileActions.RegularFile(file.FullPath);
        else FileIdentity.VerifiedPath(file);
        if (reveal)
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) { UseShellExecute = true };
            info.Arguments = "/select,\"" + file.FullPath.Replace("\"", "") + "\""; Process.Start(info);
        }
        else
        {
            // Never launch an executable/script received over the radio from a thumbnail click.
            var allowed = new[] { ".jpg", ".jpeg", ".png", ".heic", ".heif", ".gif", ".webp", ".bmp", ".tif", ".tiff", ".pdf", ".txt", ".mp4", ".mov", ".mp3", ".wav", ".m4a" };
            if (!allowed.Contains(Path.GetExtension(file.FullPath).ToLowerInvariant())) { OpenItem(file, true); return; }
            Open(file.FullPath);
        }
    }
    private static void Open(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    public Task SetEnabledAsync(bool enabled) => SetPowerAsync(enabled, _settings.AskBeforeReceiving);
    private async Task SetPowerAsync(bool enabled, bool ask)
    {
        if ((IsBusy && enabled) || _disposed || _shuttingDown) return;
        var intent = ++_intentVersion;
        if (!enabled) { _modeBeforeChange = null; WithdrawInvitations(); }
        _enabled = enabled; _busy = true; _recovering = false; _receiverWasReady = false; NotifyState();
        SetChannel(null);
        try
        {
            if (_settings.Enabled != enabled || _settings.AskBeforeReceiving != ask || _offSavePending)
            {
                var previous = _settings.Enabled;
                var previousAsk = _settings.AskBeforeReceiving;
                try { _settings.Enabled = enabled; _settings.AskBeforeReceiving = ask; Save(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    if (enabled) { _settings.Enabled = previous; _settings.AskBeforeReceiving = previousAsk; throw; }
                    _offSavePending = true;
                    Error(OffSaveWarning);
                }
            }
            if (_preview)
            {
                if (!enabled) Pending.Clear();
                _busy = false;
                Status(enabled ? "AirDrop 已开启" : "AirDrop 已关闭", enabled ? ReceiveDetail : "停止设备发现和文件收发。");
                NotifyState(); return;
            }
            if (enabled)
            {
                // Finish the previous STOP before submitting a new START on the same connection.
                if (_stopping is { IsCompleted: false } previous) await previous;
                if (intent != _intentVersion || !_enabled || _shuttingDown || _disposed) return;
                _automaticRetryUsed = false; _faultCleanup = false; ClearError();
                Status("正在开启…", "正在准备无线连接和接收服务。"); NotifyState(); await _radio.StartAsync();
            }
            else
            {
                Status("正在关闭…", "正在结束文件传输并关闭无线连接。"); Sender.SetReady(false);
                if (await StopReceiverAndRadioAsync() && intent == _intentVersion && !_enabled && _busy)
                {
                    // A shared stop may already have delivered its last radio event.
                    _busy = false;
                    Status("AirDrop 已关闭", "停止设备发现和文件收发。");
                    NotifyState();
                }
            }
        }
        catch (Exception e) { RadioFault(e.Message); }
    }
    private void RadioState(string state, string detail)
    {
        if (_disposed) return;
        if (state == "channel")
        {
            if (_enabled && !_shuttingDown && !_faultCleanup && _radioStopped is null) SetChannel(detail);
            return;
        }
        if ((state == "off" && (!_enabled || _radioStopped is not null)) ||
            state is "disconnected" or "retry" or "error") SetChannel(null);
        if (state == "on")
        {
            if (!_enabled || _faultCleanup || _shuttingDown || _radioStopped is not null) return;
            try
            {
                if (_receiver is null)
                {
                    var receiver = AttachReceiver();
                    receiver.Start(_settings.Name, SaveFolder, _data, port: _radio.ReceiverPort, ask: _settings.AskBeforeReceiving);
                    Status("正在开启…", "无线连接已就绪，正在启动接收服务。");
                }
            }
            catch (Exception e) { RadioFault(e.Message); }
        }
        else if (state == "off")
        {
            TakeStopReply()?.TrySetResult(true);
            if (_enabled) return; // A STOP reply cannot revoke a newer switch-on request.
            _busy = false; Sender.SetReady(false); Status("AirDrop 已关闭", detail); NotifyState();
        }
        else if ((state == "retry" || (state == "disconnected" && _receiverWasReady)) && _enabled &&
            !_automaticRetryUsed && !_shuttingDown && !_faultCleanup)
        {
            _receiverWasReady = false; _automaticRetryUsed = true; _recovering = true; _faultCleanup = true;
            _busy = true; Sender.SetReady(false); Error(detail);
            Status("正在恢复无线连接…", "正在确认旧连接已关闭，然后重新开启接收。"); NotifyState();
            _ = RecoverConnectionAsync(_intentVersion);
        }
        else if (state is "error" or "disconnected" or "retry") RadioFault(detail);
        else if (!_faultCleanup && ((state == "starting" && _enabled) || (state == "stopping" && !_enabled)))
        {
            _busy = true; Status(state == "starting" ? "正在开启…" : "正在关闭…", detail); NotifyState();
        }
    }
    internal ReceiverProcess AttachReceiver()
    {
        if (!_enabled || _receiver is not null || _disposed || _shuttingDown || _faultCleanup || _preview)
            throw new InvalidOperationException("接收服务未就绪");
        var receiver = new ReceiverProcess();
        _receiver = receiver;
        receiver.Event += message => Dispatch(() =>
        {
            if (ReferenceEquals(_receiver, receiver)) HandleEvent(message);
            else if (ReferenceEquals(_drainingReceiver, receiver))
            {
                // Keep the original offer for a completed automatic transfer.
                // Never reactivate discovery or consent while turning off.
                var kind = Text(message, "event");
                if (kind is "stored" or "link_failed" ||
                    (kind == "asked" && message.TryGetProperty("waits", out var waits) && waits.ValueKind == JsonValueKind.False))
                    HandleEvent(message);
            }
        });
        receiver.Failed += message => Dispatch(() => { if (ReferenceEquals(_receiver, receiver)) RadioFault(message); });
        _receiveFolders.Clear(); _receiveFolders.Add(Path.GetFullPath(SaveFolder));
        return receiver;
    }
    private async Task RecoverConnectionAsync(int intent)
    {
        try
        {
            var confirmed = await StopReceiverAndRadioAsync();
            if (intent != _intentVersion || !_enabled || _disposed || _shuttingDown) return;
            if (!confirmed) { RadioFault(_error); return; }
            _faultCleanup = false;
            await _radio.StartAsync();
        }
        catch (Exception error)
        {
            if (intent == _intentVersion && !_disposed && !_shuttingDown) RadioFault(error.Message);
        }
    }
    private TaskCompletionSource<bool>? TakeStopReply()
    {
        var pending = _radioStopped;
        _radioStopped = null;
        return pending;
    }
    private void RadioFault(string detail, bool requestCleanup = true)
    {
        SetChannel(null);
        var pending = TakeStopReply();
        pending?.TrySetResult(false);
        if (pending is not null && _enabled) return; // A retry is waiting for this STOP reply.
        var first = !_faultCleanup;
        if (first && !_recovering) Error(detail);
        _recovering = false; _receiverWasReady = false; _faultCleanup = true;
        _enabled = false; _busy = false; Sender.SetReady(false);
        Status("AirDrop 已暂停", "无线状态未经确认。可以重新开启 AirDrop 或退出程序。"); NotifyState();
        if (first && requestCleanup && pending is null && !_shuttingDown) _ = StopReceiverAndRadioAsync();
    }
    private Task<bool> StopReceiverAndRadioAsync()
    {
        if (_stopping is { IsCompleted: false }) return _stopping;
        return _stopping = StopCoreAsync();
    }
    private async Task<bool> StopCoreAsync()
    {
        var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            WithdrawInvitations();
            bool receiverStopped = true;
            if (_receiver is { } receiver)
            {
                _drainingReceiver = receiver;
                _receiver = null;
                try { await receiver.StopAsync(); }
                catch (IOException) { receiverStopped = false; }
                finally
                {
                    // StopAsync joins the stdout reader. Wait behind its last
                    // queued Normal-priority message even on a synchronous stop.
                    await _ui.InvokeAsync(() => _drainingReceiver = null, DispatcherPriority.Normal);
                }
            }
            Pending.Clear();
            var timeout = TimeSpan.FromSeconds(30);
            _radioStopped = stopped;
            await _radio.StopAsync().WaitAsync(timeout);
            var radioStopped = await stopped.Task.WaitAsync(_radio.StopReplyTimeout);
            if (!receiverStopped) RadioFault("接收服务未确认退出", requestCleanup: false);
            return receiverStopped && radioStopped;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException)
        {
            if (!stopped.Task.IsCompleted)
                RadioFault(error is TimeoutException ? "无线助手未及时确认关闭" : error.Message, requestCleanup: false);
            return false;
        }
        finally
        {
            if (ReferenceEquals(_radioStopped, stopped)) _radioStopped = null;
            stopped.TrySetResult(false);
        }
    }
    internal void HandleEvent(JsonElement message)
    {
        try
        {
            var type = Text(message, "event"); var id = Text(message, "id"); var item = Pending.FirstOrDefault(x => x.Id == id);
            Sender.HandleEvent(message);
            switch (type)
            {
                case "ready":
                    if (_receiver is not null && _enabled && (!message.TryGetProperty("ask", out var policy) ||
                        policy.ValueKind != (_settings.AskBeforeReceiving ? JsonValueKind.True : JsonValueKind.False)))
                        RadioFault("接收服务没有确认新设置，已暂停接收。请重新选择接收方式。");
                    break;
                case "receiving":
                    if (!_enabled || _faultCleanup || _shuttingDown) break;
                    if (message.GetProperty("on").GetBoolean())
                    {
                        _receiverWasReady = true;
                        if (_recovering) { _recovering = false; ClearError(); }
                        _busy = false; Sender.SetReady(true); Status("AirDrop 已开启", ReceiveDetail); NotifyState();
                    }
                    else { Sender.SetReady(false); Status("等待无线连接", Text(message, "reason")); }
                    break;
                case "asked":
                    if (id.Length == 0 || item is not null) break;
                    AddIncoming(id, message); break;
                case "answered":
                    if (item is null) break;
                    EndInvitation(item);
                    if (Text(message, "how") == "accepted")
                    {
                        if (item.IsTransferring) break;
                        item.Update("等待发送端传输…", transferring: true);
                        InvitationsChanged?.Invoke();
                        ReceiveAccepted?.Invoke();
                    }
                    else { Pending.Remove(item); FinishReceive("本次请求已结束。"); }
                    break;
                case "incoming":
                    Status("正在接收文件", item?.SourceDescription ?? "文件传输中…", detailIsLiteral: item is { FileCount: null });
                    var done = message.TryGetProperty("done", out var d) && d.TryGetDouble(out var dv) ? dv : 0;
                    var total = message.TryGetProperty("total", out var t) && t.TryGetDouble(out var tv) ? tv : 0;
                    item?.Update(total > 0 ? $"正在接收 · {Math.Min(100, done * 100 / total):0}%" : "正在接收…", transferring: true, progress: total > 0 ? done * 100 / total : 0); break;
                case "stored":
                    if (item is null) break;
                    Pending.Remove(item);
                    HandleStored(message, item);
                    break;
                case "log_unavailable":
                    ReportFileError("诊断日志暂时无法写入，文件收发仍将继续。");
                    break;
                case "link_limit":
                    ReportFileError("一次最多接收 16 个网页链接，已拒绝整批，请分批发送。", Array.Empty<object>());
                    break;
                case "link_failed":
                    if (item is null) break;
                    Pending.Remove(item);
                    var saved = message.GetProperty("names").GetArrayLength();
                    var count = message.GetProperty("total").GetInt32();
                    if (saved != 0 && !HandleStored(message, item, partial: true)) break;
                    if (saved == 0) FinishReceive("本次请求已结束。");
                    ReportFileError("已保存 {0}/{1} 个网页链接。请检查储存位置。", saved, count);
                    break;
                case "lost":
                    if (item is null) break;
                    EndInvitation(item);
                    Pending.Remove(item);
                    FinishReceive("本次请求已结束。");
                    if (Text(message, "reason") == "incomplete offer")
                        ReportFileError("收到的文件与投送清单不符，本批未保存。请让对方重新发送。", Array.Empty<object>());
                    else if (Text(message, "reason") is not ("policy changed" or "link changed"))
                        ReportFileError("本次传输中断：{0}", Text(message, "reason"));
                    break;
                case "fatal": case "error": Error("接收服务：" + Text(message, "detail", Text(message, "reason"))); break;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or KeyNotFoundException) { Error(e.Message); }
    }
    private bool HandleStored(JsonElement message, TransferItem source, bool partial = false)
    {
        // Validate the entire batch before changing history or announcing a receipt.
        var records = new List<ReceivedItem>();
        var batch = Guid.NewGuid().ToString("N");
        var received = DateTimeOffset.Now;
        try
        {
            var folder = Path.GetFullPath(Text(message, "folder"));
            if (!_receiveFolders.Contains(folder) && !_preview) throw new IOException("接收文件目录与当前设置不一致");
            var names = message.GetProperty("names");
            var stamped = message.TryGetProperty("identities", out var stamps) && stamps.ValueKind == JsonValueKind.Array &&
                stamps.GetArrayLength() == names.GetArrayLength();
            foreach (var entry in names.EnumerateArray())
            {
                var path = Store.ReceivedPath(folder, entry.GetString() ?? "");
                var file = new FileInfo(path);
                if (!file.Exists) throw new IOException("接收服务报告完成，但文件未找到");
                // Never upgrade a later occupant of this path to a trusted receipt.
                var stamp = stamped && stamps[records.Count].ValueKind == JsonValueKind.String
                    ? stamps[records.Count].GetString() : null;
                var record = new ReceivedItem { FullPath = path, Bytes = file.Length, ReceivedAt = received,
                    SenderName = source.Sender, BatchId = batch,
                    Identity = stamp, UnverifiedReceipt = string.IsNullOrEmpty(stamp) };
                records.Add(record);
            }
            if (records.Count == 0) throw new IOException("接收服务报告完成，但文件未找到");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            FinishReceive("本次请求已结束。");
            ReportFileError("未能确认本批接收文件：{0}", e);
            return false;
        }
        var rows = LivePhotos.Group(records, message.TryGetProperty("live", out var live) ? live : null);
        foreach (var record in rows) Files.Insert(0, record);
        Changed(nameof(FileCountText));
        try { SaveHistory(Files.ToArray()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            FinishReceive("文件已收到，但接收记录未保存。");
            ReportFileError("接收记录未能保存：{0}", e);
            return false;
        }
        ClearTransientFileError();
        FinishReceive(partial ? "本次请求已结束。" : "文件已收到，可以继续发送。");
        FilesReceived?.Invoke();
        Receipt?.Invoke(rows);
        return true;
    }
    private void FinishReceive(string detail)
    {
        if (!_enabled || _shuttingDown || _faultCleanup || _recovering) return;
        var next = Pending.FirstOrDefault(transfer => transfer.IsTransferring);
        if (next is null && Invitation is not null) Status("等待你确认", "请在 30 秒内选择，超时将拒绝。");
        else if (next is null) Status("接收已开启", detail);
        else Status("正在接收文件", next.SourceDescription, detailIsLiteral: next.FileCount is null);
    }
    private static string Text(JsonElement message, string key, string fallback = "") => message.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? fallback : fallback;
    private void Dispatch(Action action) { if (!_disposed) _ui.BeginInvoke(() => { if (!_disposed) action(); }); }
    private void Protect(Action action) { try { action(); } catch (Exception e) { Error(e.Message); } }
    private void NotifyError() { Changed(nameof(ErrorText)); Changed(nameof(HasError)); RecordState(); }
    private void ClearError() => Error("");
    private void Error(string message) { _error = message; _errorDismissed = false; NotifyError(); }
    private void Status(string status, string detail, bool detailIsLiteral = false)
    {
        bool titleChanged = status != _status;
        bool detailChanged = detail != _detail || detailIsLiteral != _detailIsLiteral;
        (_status, _detail, _detailIsLiteral) = (status, detail, detailIsLiteral);
        if (titleChanged) Changed(nameof(StatusText));
        if (detailChanged) Changed(nameof(StatusDetail));
        RecordState();
    }
    private void NotifyState() { Changed(nameof(IsEnabled)); Changed(nameof(IsBusy)); NotifyMode(); RecordState(); }
    private void Notify(string title, string detail) => Notification?.Invoke(L.T(title), L.T(detail));
    private void LanguageChanged(object? sender, EventArgs args)
    {
        Changed(nameof(Language)); Changed(nameof(StatusText)); Changed(nameof(StatusDetail)); Changed(nameof(ErrorText)); Changed(nameof(FileCountText));
        Changed(nameof(EmptyHint));
        Changed(nameof(ChannelText));
        foreach (var file in Files) file.RefreshLanguage();
        foreach (var item in Pending) item.RefreshLanguage();
        Sender.RefreshLanguage();
    }
    // Progress belongs to the transfer items. Publish the diagnostic file only
    // when one of its fields changes; a failed write must remain retryable.
    private readonly record struct RuntimeState(bool Enabled, bool Busy, ReceiveMode Mode, string Status, string Detail, string Error,
        bool Sending, string SendStatus, int Channel, bool Automatic, int LivePhotos);
    private RuntimeState? _written;
    private void RecordState()
    {
        if (_preview) return;
        var state = new RuntimeState(_enabled, IsBusy, Mode, _status, _detail, ErrorText, Sender.IsSending,
            Sender.StatusText, _channel, _automatic, LiveCount);
        if (_written == state) return;
        try
        {
            Store.Write(Path.Combine(_data, "runtime-state.json"), new
            {
                updatedUtc = DateTimeOffset.UtcNow, enabled = state.Enabled, busy = state.Busy,
                receiveMode = state.Mode.ToString().ToLowerInvariant(),
                status = state.Status, detail = state.Detail, error = state.Error, processId = Environment.ProcessId,
                sending = state.Sending, sendStatus = state.SendStatus, channel = state.Channel,
                autoChannel = state.Automatic, livePhotos = state.LivePhotos
            });
            _written = state;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _written = null; }
    }
    internal void Preview(bool filled, string? image = null)
    {
        _settings.Name = DeviceName = "Airdrop for Windows";
        _settings.Folder = @"C:\Users\You\Downloads\AirDrop";
        _enabled = true; Status("AirDrop 已开启", ReceiveDetail); NotifyState();
        if (filled)
        {
            var incoming = new TransferItem { Id = "preview", Sender = L.IsEnglish ? "My iPhone" : "我的 iPhone", Description = L.IsEnglish ? "Weekend walk.jpg" : "周末散步的照片.jpg" }; Pending.Add(incoming);
            foreach (var name in new[] { "IMG_9303.jpg", "海边的下午.png", "项目参考资料.pdf", "IMG_20261016_一张很长名字的照片.jpg" })
            {
                var record = new ReceivedItem { FullPath = image ?? Path.Combine(SaveFolder, name), Bytes = 394085, ReceivedAt = DateTimeOffset.Now };
                record.LoadThumbnail(); Files.Add(record);
            }
            Changed(nameof(FileCountText));
        }
    }
    internal bool FileOperationBusy => _fileOperation is not null || _shuttingDown || _disposed;
    internal bool BeginFileOperation()
    {
        if (FileOperationBusy) return false;
        _fileOperation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return true;
    }
    internal void EndFileOperation()
    {
        var operation = _fileOperation;
        _fileOperation = null;
        operation?.TrySetResult();
    }

    public async Task<bool> ShutdownAsync()
    {
        // The worker is only part of the operation. Wait until the UI has
        // committed history or reported any partial result before exiting.
        while (_fileOperation is not null || !_settingsTail.IsCompleted)
            await (_fileOperation?.Task ?? _settingsTail);
        if (_disposed) throw new ObjectDisposedException(nameof(AppController));
        if (Sender.IsSending || Pending.Any(item => !item.AwaitingDecision))
            throw new InvalidOperationException("请等当前文件传输结束后再退出。");
        _shuttingDown = true;
        WithdrawInvitations();
        _intentVersion++;
        _enabled = false; _busy = true; Sender.SetReady(false); NotifyState();
        try { return _preview || await StopReceiverAndRadioAsync(); }
        catch { _shuttingDown = false; _busy = false; NotifyState(); throw; }
    }
    public void Dispose() { _disposed = true; Sender.ReleaseFiles(); _fileErrorTimer.Stop(); L.Changed -= LanguageChanged; _receiver?.Dispose(); _radio.Dispose(); }
}
