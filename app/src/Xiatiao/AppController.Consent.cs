// SPDX-License-Identifier: MIT
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Input;

namespace Winawdl.Xiatiao;

public enum ReceiveMode { Always, Ask, Off }

public sealed partial class TransferItem
{
    private Action<bool>? _reply;
    internal long ExpiresAt { get; private set; }
    internal long RemainingMilliseconds => Math.Clamp(ExpiresAt - Environment.TickCount64, 0, 30000);
    internal int LinkCount { get; init; }
    private string LinkDescription => LinkCount == 1 ? L.T("1 个网页链接") : L.F("{0} 个网页链接", LinkCount);
    public bool AwaitingDecision => _reply is not null;
    public ICommand? AcceptCommand { get; private set; }
    public ICommand? DeclineCommand { get; private set; }

    internal void RequestDecision(Action<bool> reply)
    {
        _reply = reply;
        ExpiresAt = Environment.TickCount64 + 30000;
        AcceptCommand = new ActionCommand(_ => Decide(true));
        DeclineCommand = new ActionCommand(_ => Decide(false));
        Update("请在 30 秒内选择，超时将拒绝。");
    }
    internal void Withdraw()
    {
        if (_reply is null) return;
        _reply = null;
        Changed(nameof(AwaitingDecision));
    }
    private void Decide(bool accept)
    {
        // Both the inline buttons and the tray prompt refer to this one offer.
        var reply = _reply;
        if (reply is null) return;
        accept &= RemainingMilliseconds > 0;
        Withdraw();
        Update(accept ? "正在确认接收…" : "已拒绝");
        reply(accept);
    }
}

public sealed partial class AppController
{
    private ReceiveMode? _modeBeforeChange;
    private bool _offSavePending;
    public ReceiveMode Mode => !_enabled ? ReceiveMode.Off : _modeBeforeChange ??
        (_settings.AskBeforeReceiving ? ReceiveMode.Ask : ReceiveMode.Always);
    public bool CanChooseMode => !IsBusy && !_shuttingDown && !_disposed;
    public bool AlwaysMode { get => Mode == ReceiveMode.Always; set { if (value) _ = SetModeAsync(ReceiveMode.Always); } }
    public bool AskMode { get => Mode == ReceiveMode.Ask; set { if (value) _ = SetModeAsync(ReceiveMode.Ask); } }
    // A paused radio can restart at the next login. Leave Off selectable until
    // the user has actually saved that preference, including after an IO error.
    public bool OffMode { get => !_enabled && (_busy || (!_settings.Enabled && !_offSavePending)); set { if (value) _ = SetModeAsync(ReceiveMode.Off); } }
    public string EmptyHint => L.T(Mode switch
    {
        ReceiveMode.Always => "在 iPhone 的分享菜单中选择 AirDrop，\n点这台电脑，文件会自动保存到这里。",
        ReceiveMode.Ask => "收到投送请求后，点「接收」才会保存文件或链接。",
        _ => "选择「每次询问」或「始终允许」即可开启隔空投送。"
    });
    private string ReceiveDetail => _settings.AskBeforeReceiving
        ? "每次收到文件或链接，都会先问你。"
        : "附近设备发来的文件和链接会自动保存。";
    internal TransferItem? Invitation => AskMode && !_modeBeforeChange.HasValue && !_shuttingDown && !_disposed
        ? Pending.FirstOrDefault(p => p.AwaitingDecision) : null;
    internal event Action? InvitationsChanged;

    private void NotifyMode()
    {
        Changed(nameof(Mode)); Changed(nameof(CanChooseMode));
        Changed(nameof(AlwaysMode)); Changed(nameof(AskMode)); Changed(nameof(OffMode));
        Changed(nameof(EmptyHint)); Changed(nameof(StatusDetail));
    }

    internal static bool ConfirmedPolicy(JsonElement reply, bool ask) =>
        reply.ValueKind == JsonValueKind.Object &&
        reply.TryGetProperty("refused", out var refused) && refused.ValueKind == JsonValueKind.Object &&
        !refused.EnumerateObject().Any() && reply.TryGetProperty("ask", out var actual) &&
        actual.ValueKind == (ask ? JsonValueKind.True : JsonValueKind.False);

    public async Task SetModeAsync(ReceiveMode next)
    {
        if (_shuttingDown || _disposed || !Enum.IsDefined(next)) return;
        // Off must remain available throughout start, recovery and a policy change.
        if (next == ReceiveMode.Off)
        {
            if (_enabled || _settings.Enabled || _offSavePending) await SetEnabledAsync(false);
            return;
        }
        if (!CanChooseMode || Mode == next) return;
        var ask = next == ReceiveMode.Ask;
        if (!_enabled) { await SetPowerAsync(true, ask); return; }
        var previous = Mode;
        var receiver = _receiver;
        var intent = _intentVersion;
        _modeBeforeChange = previous;
        NotifyState();
        try
        {
            // Never relax live consent before the preference is safely persisted.
            _settings.AskBeforeReceiving = ask;
            try { Save(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _settings.AskBeforeReceiving = !ask;
                if (ask) await SetEnabledAsync(false);
                Error(ask ? "无法保存询问模式，本次已停止接收。请检查设置文件后再开启。" :
                    "无法保存接收方式，仍会在接收前询问。");
                return;
            }
            WithdrawInvitations();
            if (!_preview)
            {
                if (receiver is null) throw new IOException();
                var reply = await receiver.ChangeAskAsync(ask);
                if (intent != _intentVersion || _disposed || _shuttingDown || !_enabled ||
                    !ReferenceEquals(_receiver, receiver)) return;
                if (!ConfirmedPolicy(reply, ask)) throw new IOException();
            }
            if (!Pending.Any(item => item.IsTransferring)) Status("AirDrop 已开启", ReceiveDetail);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException)
        {
            if (intent == _intentVersion && !_disposed && !_shuttingDown && _enabled && ReferenceEquals(receiver, _receiver))
            {
                await SetEnabledAsync(false);
                Error("接收服务没有确认新设置，已暂停接收。请重新选择接收方式。");
            }
        }
        finally
        {
            if (_modeBeforeChange == previous)
            {
                _modeBeforeChange = null;
                if (!_disposed) { NotifyState(); InvitationsChanged?.Invoke(); }
            }
        }
    }

    // Never let control characters, bidirectional overrides or an arbitrarily
    // long peer-provided name impersonate the text or buttons of a prompt.
    internal static string OfferLabel(string value)
    {
        var text = new string(value.Take(512).Where(c => !char.IsControl(c) &&
            char.GetUnicodeCategory(c) is not (UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)).ToArray());
        if (text.Length > 0 && char.IsHighSurrogate(text[^1])) text = text[..^1];
        return text.Trim();
    }

    private void AddIncoming(string id, JsonElement message)
    {
        var names = message.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array
            ? files.GetArrayLength() : 0;
        int links = message.TryGetProperty("links", out var count) && count.ValueKind == JsonValueKind.Number &&
            count.TryGetInt32(out int n) && n > 0 ? n : 0;
        var item = new TransferItem
        {
            Id = id, Sender = OfferLabel(Text(message, "sender")),
            Description = names == 1 ? OfferLabel(Text(files[0], "name")) : "",
            FileCount = names > 1 ? names : null, LinkCount = links
        };
        if (message.TryGetProperty("waits", out var waits) && waits.ValueKind == JsonValueKind.True)
        {
            var source = _receiver;
            if (!_enabled || !_settings.AskBeforeReceiving || _shuttingDown || _faultCleanup ||
                (names == 0 && links == 0) || (links > 0 && names > 0))
            {
                if (source is not null) Reply(source, id, false);
                return;
            }
            item.RequestDecision(accept =>
            {
                if (Pending.Contains(item) && _enabled && !_disposed && !_shuttingDown && !_faultCleanup &&
                    ReferenceEquals(source, _receiver) && source is not null)
                    Reply(source, id, accept && AskMode && !_modeBeforeChange.HasValue);
                InvitationsChanged?.Invoke();
            });
        }
        Pending.Add(item);
        if (item.AwaitingDecision)
        {
            if (!Pending.Any(other => other.IsTransferring)) Status("等待你确认", "请在 30 秒内选择，超时将拒绝。");
            InvitationsChanged?.Invoke();
        }
    }

    private void Reply(ReceiverProcess source, string id, bool accept)
    {
        try { source.Send(new { @do = "answer", id, accept }); }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        { RadioFault("无法回复投送请求，已暂停接收。"); }
    }
    private void EndInvitation(TransferItem item)
    {
        if (!item.AwaitingDecision) return;
        item.Withdraw();
        InvitationsChanged?.Invoke();
    }
    private void WithdrawInvitations()
    {
        foreach (var transfer in Pending) transfer.Withdraw();
        InvitationsChanged?.Invoke();
    }
}
