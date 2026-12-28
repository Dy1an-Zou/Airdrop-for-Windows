// SPDX-License-Identifier: MIT
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows.Input;
using Microsoft.Win32;

namespace Winawdl.Xiatiao;

public sealed class OutgoingFile
{
    public string FullPath { get; init; } = "";
    public long Bytes { get; init; }
    internal string? Identity { get; init; }
    public string FileName => Path.GetFileName(FullPath);
    public string SizeText => Bytes >= 1048576 ? $"{Bytes / 1048576d:0.#} MB" : $"{Bytes / 1024d:0.#} KB";
}

/// <summary>User-selected files and discovered peers; shares the receive engine and radio.</summary>
public sealed class SenderController : Observable
{
    private readonly Action<object> _command;
    private readonly Action<string, string> _notify;
    private ApplePeer? _selected;
    private ApplePeer? _target;
    private OutgoingFile[] _lastSent = [];
    private string? _transferId;
    private OutgoingFile[] _sendingFiles = Array.Empty<OutgoingFile>();
    private readonly List<FileStream> _pinned = new();
    private bool _wanted, _cancelRequested, _startingSearch;
    private string _targetName = "";
    public ObservableCollection<OutgoingFile> Files { get; } = new();
    public ObservableCollection<ApplePeer> Peers { get; } = new();
    // A departing device may still be transferring. Keep its cancel button available,
    // but never treat the retained tile as a live destination.
    public IEnumerable<ApplePeer> PanelPeers => _target is { } target && !Peers.Contains(target)
        ? Peers.Where(peer => peer.Id != target.Id).Prepend(target) : Peers;
    internal IReadOnlyList<OutgoingFile> DisplayFiles => Files.Count > 0 ? Files : _lastSent;
    internal ApplePeer? Target => _target;
    internal string? SelectionError { get; private set; }
    public ApplePeer? SelectedPeer { get => _selected; set { _selected = value; Changed(); Changed(nameof(CanSend)); } }
    public bool IsReady { get; private set; }
    public bool IsLooking { get; private set; }
    private bool _beaconMissing;
    internal string SearchHint => L.T(!IsReady ? "等待 AirDrop 开启" :
        _startingSearch ? "正在启动附近设备发现…" :
        !IsLooking ? (_wanted ? "搜索启动失败，请重新搜索。" : "搜索已停止") :
        _beaconMissing ? "蓝牙发现未启动，请在 Apple 设备上保持 AirDrop 页面打开。" : "正在搜索附近设备…");
    public bool IsSending => _transferId is not null;
    public bool CanSend => IsReady && !IsSending && _target?.DeliveryUnknown != true && SelectionError == null && Files.Count > 0 &&
        SelectedPeer is not null && Peers.Contains(SelectedPeer);
    public bool CanEditFiles => !IsSending;
    public bool IsIndeterminate { get; private set; }
    public double Progress { get; private set; }
    private string _status = "选择文件和接收设备", _detail = "请先打开 AirDrop。";
    public string StatusText => L.T(_status);
    public string DetailText => L.Error(_detail);
    public ICommand ChooseFilesCommand { get; }
    public ICommand RemoveFileCommand { get; }
    public ICommand SearchCommand { get; }
    public ICommand SendCommand { get; }
    public ICommand CancelCommand { get; }

    internal SenderController(Action<object> command, Action<string, string> notify)
    {
        _command = command; _notify = notify;
        ChooseFilesCommand = new ActionCommand(option => Protect(() =>
        {
            if (!CanEditFiles) return;
            var picker = new OpenFileDialog { Title = L.T("选择要发送的文件"), Multiselect = true, CheckFileExists = true };
            if (picker.ShowDialog() == true) ChangeFiles(picker.FileNames, replace: option is "replace");
        }, selecting: true));
        RemoveFileCommand = new ActionCommand(value =>
        {
            if (CanEditFiles && value is OutgoingFile file && Files.Remove(file)) ClearResult(edited: true);
        });
        SearchCommand = new ActionCommand(_ => Protect(() => { if (IsLooking) EndLooking(); BeginLooking(); }));
        SendCommand = new ActionCommand(_ => Protect(Send));
        CancelCommand = new ActionCommand(_ => Protect(Cancel));
        Files.CollectionChanged += (_, _) => Changed(nameof(CanSend));
        Peers.CollectionChanged += (_, _) => { Changed(nameof(CanSend)); Changed(nameof(PanelPeers)); };
    }

    internal void AddFiles(IEnumerable<string> paths) => ChangeFiles(paths, replace: false);

    private void ChangeFiles(IEnumerable<string> paths, bool replace)
    {
        if (!CanEditFiles) return;
        // Validate the whole selection before changing it; the engine validates again at send time.
        var added = new List<OutgoingFile>();
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!replace)
            foreach (var file in Files) { known.Add(file.FullPath); names.Add(file.FileName); }
        foreach (var path in paths)
        {
            var full = Path.GetFullPath(path);
            if (!known.Add(full)) continue;
            var info = new FileInfo(full);
            if (!info.Exists) throw new IOException("文件不存在：" + info.Name);
            if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) throw new IOException("请选择普通文件：" + info.Name);
            if (!names.Add(info.Name)) throw new IOException("本次文件中有重名，请分开发送：" + info.Name);
            if (known.Count > 256) throw new IOException("一次最多选择 256 个文件。请分批发送。");
            using var source = FileIdentity.Open(full, null, capture: true);
            if (source.Length > FileIdentity.MaxSendBytes) throw new IOException(FileIdentity.TooLarge);
            added.Add(new OutgoingFile { FullPath = full, Bytes = source.Length, Identity = FileIdentity.Read(source) });
        }
        if (replace)
        {
            if (added.Count == 0) throw new IOException("请选择要发送的文件。");
            SelectedPeer = null;
            Files.Clear();
        }
        ClearResult(edited: true);
        foreach (var file in added) Files.Add(file);
    }

    internal bool TryAddFiles(IEnumerable<string> paths, bool replace = false)
    {
        if (!CanEditFiles) return false;
        var accepted = false;
        Protect(() => { ChangeFiles(paths, replace); accepted = true; }, selecting: true);
        return accepted;
    }

    internal bool SendTo(ApplePeer peer)
    {
        if (IsSending || !IsReady || SelectionError != null || Files.Count == 0 || !Peers.Contains(peer)) return false;
        SelectedPeer = peer;
        SendCommand.Execute(null);
        return IsSending;
    }

    private void SetSelectionError(string? value)
    {
        if (SelectionError == value) return;
        SelectionError = value;
        Changed(nameof(SelectionError)); Changed(nameof(CanSend));
    }

    internal void ClearResult(bool edited = false)
    {
        if (IsSending) return;
        if (edited) SetSelectionError(null);
        if (_target == null) return;
        _lastSent = [];
        _target.Update(SendPhase.Idle);
        _target = null;
        Changed(nameof(Target)); Changed(nameof(PanelPeers));
    }

    internal void DismissSelection()
    {
        // "Hide" leaves a running transfer alone. A failed or declined transfer
        // still offers an explicit retry. "Cancel" always ends the draft.
        if (IsSending || _target?.HasFailed == true) return;
        SelectedPeer = null;
        Files.Clear();
        ClearResult(edited: true);
    }

    public void BeginLooking()
    {
        _wanted = true;
        if (!IsReady) { SetStatus("等待 AirDrop 开启", "请先在主窗口打开 AirDrop，开启后会自动搜索。", false); return; }
        if (IsLooking || _startingSearch) return;
        Protect(() =>
        {
            _startingSearch = true;
            try { _command(new { @do = "look", on = true }); }
            catch { _startingSearch = false; throw; }
            if (!IsSending && _startingSearch) SetStatus("正在搜索 Apple 设备", "正在启动附近设备发现…", true);
        });
        Changed(nameof(IsLooking));
    }
    public void EndLooking()
    {
        _wanted = false; _startingSearch = false;
        if (IsReady) Protect(() => _command(new { @do = "look", on = false }));
        IsLooking = false; Peers.Clear(); SelectedPeer = null; Changed(nameof(IsLooking));
        if (!IsSending) SetStatus("搜索已停止", "点击搜索，重新查找附近的 Apple 设备。", false);
    }
    internal void SetReady(bool ready)
    {
        IsReady = ready; Changed(nameof(IsReady)); Changed(nameof(CanSend));
        if (ready) { if (_wanted) BeginLooking(); else if (!IsSending) SetStatus("选择文件和接收设备", "打开搜索，查找附近的 Apple 设备。", false); return; }
        _startingSearch = false; IsLooking = false; Peers.Clear(); SelectedPeer = null; Changed(nameof(IsLooking));
        if (IsSending && _target?.IsFinishing == true) FinishUnknown();
        else if (IsSending) Finish("发送已中断", "AirDrop 连接已关闭，未确认发送完成。", false);
        else SetStatus("AirDrop 尚未就绪", "请在主窗口打开 AirDrop。", false);
    }
    private void Send()
    {
        if (!CanSend) return;
        try
        {
            foreach (var file in Files)
            {
                if (file.Bytes > FileIdentity.MaxSendBytes) throw new IOException(FileIdentity.TooLarge);
                _pinned.Add(FileIdentity.Open(file.FullPath, file.Identity));
            }
        }
        catch (Exception error)
        {
            ReleaseFiles();
            SetSelectionError(error.Message);
            throw;
        }
        var id = Guid.NewGuid().ToString("N");
        _sendingFiles = Files.ToArray();
        ClearResult();
        _target = SelectedPeer!;
        _target.Update(SendPhase.Connecting);
        _targetName = _target.Name; _transferId = id; _cancelRequested = false; Progress = 0;
        SetStatus("正在连接「" + _targetName + "」", "正在发送接收请求…", true); NotifyTransfer();
        try { _command(new { @do = "send", id, peer = _target.Id, files = _sendingFiles.Select(x => x.FullPath).ToArray(), identities = _sendingFiles.Select(x => x.Identity).ToArray() }); }
        catch { ReleaseFiles(); _target.Update(SendPhase.Failed); _transferId = null; _sendingFiles = []; NotifyTransfer(); throw; }
    }
    internal void ReleaseFiles()
    {
        foreach (var file in _pinned) file.Dispose();
        _pinned.Clear();
    }
    private void Cancel()
    {
        if (_transferId is null || _cancelRequested || _target?.IsFinishing == true) return;
        _command(new { @do = "cancel", id = _transferId }); _cancelRequested = true;
        _target?.Update(SendPhase.Cancelling);
        SetStatus("正在取消", "正在结束这次传输…", true);
    }
    internal void HandleEvent(JsonElement message)
    {
        var type = Text(message, "event");
        switch (type)
        {
            case "peer":
                if (!IsReady || !_wanted || (!IsLooking && !_startingSearch)) return;
                var id = Text(message, "id"); var name = AppController.OfferLabel(Text(message, "name"));
                if (id.Length == 0 || name.Length == 0 || Peers.Any(x => x.Id == id)) return;
                var model = AppController.OfferLabel(Text(message, "model", "Apple 设备"));
                // Restoring discovery after minimizing may reannounce the exact same device.
                var fresh = _target is not null && _target.Id == id && _target.Name == name && _target.SourceModel == model
                    ? _target : new ApplePeer { Id = id, Name = name, SourceModel = model };
                if (_target?.Id == id && !ReferenceEquals(_target, fresh) && !IsSending) ClearResult();
                Peers.Add(fresh);
                if (!IsSending) SetStatus("找到附近设备", "点按设备即可发送。", false);
                break;
            case "peer_gone":
                var peer = Peers.FirstOrDefault(x => x.Id == Text(message, "id"));
                if (peer is not null) { Peers.Remove(peer); if (ReferenceEquals(SelectedPeer, peer)) SelectedPeer = null; }
                if (!IsSending && IsLooking && Peers.Count == 0) SetStatus("正在搜索 Apple 设备", "设备暂时离开，正在继续搜索…", true);
                break;
            case "looking":
                _startingSearch = false;
                IsLooking = IsReady && _wanted && message.TryGetProperty("on", out var on) && on.ValueKind == JsonValueKind.True;
                _beaconMissing = IsLooking && !(message.TryGetProperty("beacon", out var b) && b.ValueKind == JsonValueKind.True);
                if (!IsLooking) { Peers.Clear(); SelectedPeer = null; }
                Changed(nameof(IsLooking));
                if (IsSending) break;
                if (IsLooking)
                {
                    SetStatus(Peers.Count > 0 ? "找到附近设备" : "正在搜索 Apple 设备", _beaconMissing ? "蓝牙发现未启动，请在 Apple 设备上保持 AirDrop 页面打开。" : "请让接收设备保持解锁，并将 AirDrop 设为“所有人”。", Peers.Count == 0);
                }
                else SetStatus("搜索已停止", Text(message, "why") == "search_unavailable" ? "搜索启动失败，请重新搜索。" : Text(message, "why", "点击搜索，重新查找附近设备。"), false);
                break;
            case "unwilling":
                if (!IsSending && message.TryGetProperty("count", out var count) && count.TryGetInt32(out var n) && n > 0)
                    SetStatus("附近设备限制了接收", "请在接收设备上将 AirDrop 改为“所有人，10 分钟”。", IsLooking);
                break;
            case "send":
                if (_transferId is null || Text(message, "id") != _transferId) return;
                var state = Text(message, "state");
                if (_cancelRequested && state is "asking" or "sending") return;
                if (_target?.IsFinishing == true && state is "asking" or "sending") return;
                var done = Number(message, "done"); var total = Number(message, "total");
                switch (state)
                {
                    case "asking": _target?.Update(SendPhase.Asking); SetStatus("等待「" + _targetName + "」确认", "请在接收设备上点“接受”。", true); break;
                    case "sending":
                        Progress = total > 0 ? Math.Clamp(done * 100 / total, 0, 100) : 0;
                        _target?.Update(SendPhase.Uploading, total > 0 ? Progress : null);
                        SetStatus("正在发送到「" + _targetName + "」", $"已传输 {Progress:0}%", total <= 0);
                        break;
                    case "finishing": Progress = 100; _target?.Update(SendPhase.Finishing, 100); SetStatus("等待接收完成确认", "文件已上传，正在等待对方确认。", true); break;
                    case "sent": Progress = 100; Finish("发送完成", "「" + _targetName + "」已确认收到文件。", true); break;
                    case "unknown":
                    case "cancelled" when _target?.IsFinishing == true:
                    case "failed" when _target?.IsFinishing == true:
                        FinishUnknown(); break;
                    case "cancelled": Finish("已取消发送", "这次发送已结束。", false, SendPhase.Cancelled); break;
                    case "declined": Finish("对方拒绝了接收", "可以选择其他设备，或稍后再试。", false, SendPhase.Declined); break;
                    case "refused": Finish("接收设备不允许连接", "请将接收设备的 AirDrop 设为“所有人”。", false); break;
                    case "failed": Finish("发送未完成", FailureDetail(Text(message, "reason")), false); break;
                }
                break;
        }
    }
    private static string FailureDetail(string reason) => reason switch
    {
        "too_large" => FileIdentity.TooLarge,
        "changed" => FileIdentity.Changed,
        "gone" => "接收设备已离开，请重新搜索并选择设备。",
        "same_name" => "文件名重复，请将同名文件分开发送。",
        "not_a_file" or "unreadable" => "文件无法读取，可能已移动、删除或被占用。",
        "no_answer" => "对方没有及时确认，请保持设备解锁后重试。",
        "stalled" => "传输长时间没有进展，请检查两端无线连接。",
        "unreachable" => "无法连接接收设备，请保持 AirDrop 页面打开后重试。",
        "broken" => "传输连接中断，对方尚未确认收到完整文件。",
        _ => "这次发送没有完成，请重新选择设备后重试。"
    };
    private static string Text(JsonElement e, string key, string fallback = "") => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;
    private static double Number(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) && double.IsFinite(n) ? n : 0;
    private void FinishUnknown() => Finish("已上传，送达状态未知", "请先向对方确认是否收到，避免重复发送。", false, SendPhase.Unknown);
    private void Finish(string status, string detail, bool success, SendPhase failure = SendPhase.Failed)
    {
        // Remove only this acknowledged batch, while editing is still locked.
        // An upload, cancellation or failed transfer must leave files available for retry.
        ReleaseFiles();
        _target?.Update(success ? SendPhase.Sent : failure, Progress);
        _lastSent = success ? _sendingFiles : [];
        if (success) foreach (var file in _sendingFiles) Files.Remove(file);
        _sendingFiles = Array.Empty<OutgoingFile>();
        _transferId = null; _cancelRequested = false; SetStatus(status, detail, false); NotifyTransfer();
        if (success) _notify("文件已发送", detail);
    }
    private void NotifyTransfer() { Changed(nameof(IsSending)); Changed(nameof(CanSend)); Changed(nameof(CanEditFiles)); Changed(nameof(Progress)); }
    private void SetStatus(string status, string detail, bool indeterminate)
    {
        bool title = _status != status, body = _detail != detail, mode = indeterminate != IsIndeterminate;
        _status = status; _detail = detail; IsIndeterminate = indeterminate;
        if (title) Changed(nameof(StatusText));
        if (body) Changed(nameof(DetailText));
        if (mode) Changed(nameof(IsIndeterminate));
        Changed(nameof(Progress));
    }
    internal void RefreshLanguage()
    {
        Changed(nameof(StatusText)); Changed(nameof(DetailText));
        foreach (var peer in Peers) peer.RefreshLanguage();
        if (_target != null && !Peers.Contains(_target)) _target.RefreshLanguage();
    }
    private void Protect(Action action, bool selecting = false)
    {
        try { action(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        {
            if (selecting) SetSelectionError(error.Message);
            SetStatus("操作未完成", error.Message, false);
        }
    }
    internal void Preview()
    {
        IsReady = true; IsLooking = true;
        Files.Add(new OutgoingFile { FullPath = L.IsEnglish ? @"C:\Preview\Seaside afternoon.jpg" : @"C:\Preview\海边的下午.jpg", Bytes = 2530000 });
        Peers.Add(new ApplePeer { Id = "preview-only", Name = L.IsEnglish ? "My iPhone" : "我的 iPhone", Model = "iPhone" });
        Peers.Add(new ApplePeer { Id = "preview-mac", Name = L.IsEnglish ? "My Mac" : "我的 Mac", Model = "Mac" });
        SelectedPeer = Peers[0]; SetStatus("找到附近设备", "点按设备即可发送。", false);
    }
}
