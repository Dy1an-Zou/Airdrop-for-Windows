// SPDX-License-Identifier: MIT
using System.Windows.Media;

namespace Winawdl.Xiatiao;

internal enum SendPhase
{
    Idle, Connecting, Asking, Uploading, Finishing, Cancelling, Cancelled, Sent, Declined, Failed, Unknown
}

public sealed class ApplePeer : Observable
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    internal string SourceModel { get; init; } = "";
    public string Model { get => SourceModel is "" or "Apple 设备" ? L.T("Apple 设备") : SourceModel; init => SourceModel = value; }
    public string Kind => DeviceKind(SourceModel) ?? DeviceKind(Name) ?? "Apple";
    private static string? DeviceKind(string label)
    {
        if (label.Contains("iPad", StringComparison.OrdinalIgnoreCase)) return "iPad";
        if (label.Contains("iPhone", StringComparison.OrdinalIgnoreCase)) return "iPhone";
        if (label.Contains("Mac", StringComparison.OrdinalIgnoreCase)) return "Mac";
        return null;
    }

    private SendPhase _phase;
    private double? _percent;
    public bool HasFailed => _phase is SendPhase.Declined or SendPhase.Failed;
    public bool WasSent => _phase == SendPhase.Sent;
    internal bool IsFinishing => _phase == SendPhase.Finishing;
    internal bool DeliveryUnknown => _phase == SendPhase.Unknown;
    public bool IsActive => _phase is SendPhase.Connecting or SendPhase.Asking or SendPhase.Uploading
        or SendPhase.Finishing or SendPhase.Cancelling;
    public bool IsWaiting => IsActive && !_percent.HasValue;
    public bool ShowRing => IsActive || (_phase == SendPhase.Failed && _percent > 0);
    public bool HasAction => (IsActive && !IsFinishing && _phase != SendPhase.Cancelling) || HasFailed;
    public string ActionText => L.T(IsActive ? "取消" : _phase == SendPhase.Declined ? "重新发送" : "重试");
    public string ActivityText => _phase switch
    {
        SendPhase.Connecting => L.T("正在连接…"),
        SendPhase.Asking => L.T("等待对方接受"),
        SendPhase.Uploading => _percent is double pct ? L.F("正在发送 {0:0}%", pct) : L.T("正在发送…"),
        SendPhase.Finishing => L.T("等待对方确认"),
        SendPhase.Cancelling => L.T("正在取消"),
        SendPhase.Cancelled => L.T("已取消发送"),
        SendPhase.Unknown => L.T("送达状态未知"),
        SendPhase.Sent => L.T("已发送"),
        SendPhase.Declined => L.T("对方已拒绝"),
        SendPhase.Failed when _percent is > 0 and < 100 => L.F("传输中断，发到 {0:0}%", _percent.Value),
        SendPhase.Failed => L.T("发送未完成"),
        _ => ""
    };
    public string Caption => _phase != SendPhase.Idle ? ActivityText : Kind == "Apple" ? Model : Kind;
    public string CompactActivityText => _phase == SendPhase.Uploading && _percent is double pct
        ? $"{pct:0}%" : ActivityText;
    // WPF dash lengths are multiples of StrokeThickness. The ring diameter is 72 DIP.
    public DoubleCollection Arc => new() { (_percent ?? 22) * Math.PI * 69 / 300, 80 };

    internal void Update(SendPhase phase, double? percent = null)
    {
        var next = percent.HasValue ? Math.Round(percent.Value, 1) : (double?)null;
        if (phase == _phase && _percent == next) return;
        var stateChange = phase != _phase || _percent.HasValue != next.HasValue;
        (_phase, _percent) = (phase, next);
        Changed(nameof(Arc)); Changed(nameof(ActivityText)); Changed(nameof(CompactActivityText)); Changed(nameof(Caption));
        if (!stateChange) return;
        Changed(nameof(IsActive)); Changed(nameof(IsWaiting)); Changed(nameof(ShowRing));
        Changed(nameof(WasSent)); Changed(nameof(HasFailed)); Changed(nameof(HasAction)); Changed(nameof(ActionText));
    }

    internal void RefreshLanguage()
    {
        Changed(nameof(Model)); Changed(nameof(ActivityText)); Changed(nameof(CompactActivityText));
        Changed(nameof(Caption)); Changed(nameof(ActionText));
    }
}
