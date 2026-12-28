// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Winawdl.Xiatiao;

// Only the protected radio helper selects a port. Each session installs one
// inbound TCP rule for its selected port, including after a Windows reservation.
internal static class ReceiverPorts
{
    internal const int Preferred = 8771;
    private static readonly int[] Candidates = [Preferred, 18771, 28771];
    internal static bool Allowed(int port) => Candidates.Contains(port);

    internal static Socket Reserve()
    {
        foreach (var port in Candidates)
        {
            var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.DualMode = false;
                socket.ExclusiveAddressUse = true;
                socket.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
                return socket;
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.AccessDenied or SocketError.AddressAlreadyInUse)
            { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new IOException("接收端口均不可用，请稍后重新开启 AirDrop。");
    }

    internal static int Read(JsonElement state)
    {
        if (state.TryGetProperty("port", out var number) && number.ValueKind == JsonValueKind.Number &&
            number.TryGetInt32(out var port) && Allowed(port)) return port;
        throw new IOException("无线助手返回了无效的接收端口。");
    }
}

/// <summary>The unelevated UI talks only to the installed, same-user radio task.</summary>
public sealed class RadioClient : IRadioControl
{
    public const string TaskName = "XiatiaoAirDrop-Radio";
    public int ReceiverPort { get; private set; } = ReceiverPorts.Preferred;
    // A timeout hint only. The elevated host independently selects and verifies
    // the package. A multi-radio stop can span a firmware reset and several
    // driver / firewall probes. An early reply still completes immediately.
    TimeSpan IRadioControl.StopReplyTimeout => TimeSpan.FromSeconds(
        File.Exists(Path.Combine(AppContext.BaseDirectory, "runtime", "nekodrop-radio.exe")) ? 180 : 30);
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private NamedPipeClientStream? _pipe;
    private StreamWriter? _writer;
    private volatile bool _disposed;
    private volatile bool _requested;
    private volatile bool _radioMayBeRunning;
    public event Action<string, string>? StateChanged;

    internal static string PipeName => "XiatiaoAirDrop.Radio." +
        (WindowsIdentity.GetCurrent().User?.Value ?? throw new InvalidOperationException("无法识别当前用户"));

    public async Task StartAsync()
    {
        if (_disposed) return;
        _requested = true;
        ReportStarting("正在连接无线助手…");
        try
        {
            await _connectionGate.WaitAsync(_lifetime.Token);
            try
            {
                if (!_requested) return;
                await EnsureConnectedLockedAsync();
                ReportStarting("正在提交无线连接开启请求…");
                await SendRequestedLockedAsync();
            }
            finally { _connectionGate.Release(); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException or ArgumentException)
        {
            if (_requested && !_disposed) StateChanged?.Invoke("error", "无线助手未启动：" + error.Message);
        }
        catch (OperationCanceledException) { }
    }

    public async Task StopAsync()
    {
        if (_disposed) return;
        _requested = false;
        StateChanged?.Invoke("stopping", "正在关闭 AirDrop…");
        try
        {
            // START may still be establishing and authenticating its pipe. Wait
            // for that operation before deciding whether a writer is available.
            await _connectionGate.WaitAsync(_lifetime.Token);
            try
            {
                if (_requested) return;
                if ((_pipe is not { IsConnected: true } || _writer is null) && !_radioMayBeRunning)
                {
                    StateChanged?.Invoke("off", "AirDrop 已关闭");
                    return;
                }
                // A STOP on a replacement connection makes the host verify the old
                // session's device, adapter and rules before acknowledging shutdown.
                await EnsureConnectedLockedAsync();
                await SendRequestedLockedAsync();
            }
            finally { _connectionGate.Release(); }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or TimeoutException or ArgumentException)
        {
            if (!_requested && !_disposed) StateChanged?.Invoke("error", "关闭请求未确认：" + error.Message);
        }
        catch (OperationCanceledException) { }
    }

    private async Task EnsureConnectedLockedAsync()
    {
        if (_pipe is { IsConnected: true } && _writer is not null) return;
        _pipe?.Dispose();
        _pipe = null;
        _writer = null;
        try
        {
            ReportStarting("正在检查软件安装位置…");
            RadioHost.ValidateInstalledLocation();
            ReportStarting("正在连接无线助手…");
            if (!await ConnectAsync(200))
            {
                ReportStarting("正在启动无线助手…");
                await RunInstalledTaskAsync();
                ReportStarting("正在等待无线助手完成启动检查…");
                if (!await ConnectAsync(6000))
                {
                    // Task Scheduler ignores /Run while the old helper finishes cleanup.
                    await RunInstalledTaskAsync();
                    if (!await ConnectAsync(12000)) throw new IOException("无线助手没有响应，请查看诊断日志");
                }
            }
            ReportStarting("正在核对无线助手连接…");
            var pipe = _pipe!;
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid))
                throw new IOException("无法验证无线助手进程");
            using var server = Process.GetProcessById(checked((int)pid));
            var expected = Path.Combine(RadioHost.InstallFolder, "XiatiaoAirDrop.exe");
            using var self = Process.GetCurrentProcess();
            if (!string.Equals(Native.ProcessImage(server.Id), expected, StringComparison.OrdinalIgnoreCase) ||
                server.SessionId != self.SessionId)
                throw new UnauthorizedAccessException("无线助手不属于已安装的当前会话");
            _writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
            _ = ReadAsync(pipe);
        }
        catch
        {
            _pipe?.Dispose();
            _pipe = null;
            _writer = null;
            throw;
        }
    }

    private void ReportStarting(string detail)
    {
        // Connection checks can finish after STOP has been requested. A progress
        // label must not replace that newer intent with a starting state.
        if (_requested) StateChanged?.Invoke("starting", detail);
    }

    private async Task RunInstalledTaskAsync()
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var item in new[] { "/Run", "/TN", TaskName }) info.ArgumentList.Add(item);
        using var task = Process.Start(info) ?? throw new IOException("无法启动已安装的无线助手任务");
        var output = task.StandardOutput.ReadToEndAsync();
        var errors = task.StandardError.ReadToEndAsync();
        await task.WaitForExitAsync(_lifetime.Token).WaitAsync(TimeSpan.FromSeconds(10), _lifetime.Token);
        await output;
        var reason = (await errors).Trim();
        if (task.ExitCode != 0)
            throw new IOException(reason.Length > 0 ? reason : "请先完成 Airdrop for Windows 安装");
    }

    private async Task<bool> ConnectAsync(int milliseconds)
    {
        var next = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            await next.ConnectAsync(milliseconds, _lifetime.Token);
            _pipe = next;
            return true;
        }
        catch (TimeoutException) { next.Dispose(); return false; }
        catch { next.Dispose(); throw; }
    }

    private async Task SendRequestedLockedAsync()
    {
        var writer = _writer ?? throw new IOException("无线助手已断开");
        try
        {
            // Read the latest user intent only after acquiring the write gate;
            // a queued START must never overtake a later STOP request.
            var command = _requested ? "start" : "stop";
            if (command == "start") _radioMayBeRunning = true;
            // Only fixed verbs cross this pipe. AutoFlush commits the complete line.
            var frame = command == "start" ? "{\"command\":\"start\"}" : "{\"command\":\"stop\"}";
            await writer.WriteLineAsync(frame.AsMemory(), _lifetime.Token);
        }
        catch
        {
            _pipe?.Dispose();
            _pipe = null;
            _writer = null;
            throw;
        }
    }

    private async Task ReadAsync(NamedPipeClientStream pipe)
    {
        var failure = "无线助手连接已结束；接收已暂停";
        try
        {
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
            while (await RadioProtocol.ReadLineAsync(reader, _lifetime.Token, RadioProtocol.MaxStateLength) is { } line)
            {
                if (_disposed || !ReferenceEquals(_pipe, pipe)) return;
                using var document = JsonDocument.Parse(line);
                var state = document.RootElement.GetProperty("state").GetString() ?? "error";
                if (state is not ("off" or "starting" or "on" or "stopping" or "error" or "channel" or "retry"))
                    throw new IOException("无线助手返回了无效状态");
                var detail = document.RootElement.GetProperty("detail").GetString() ?? "";
                // Server progress cannot undo a newer user request to stop.
                if (!_requested && state is ("on" or "starting" or "channel" or "retry")) continue;
                if (state == "channel" && detail is not ("auto/6" or "auto/149" or "fixed/6" or "fixed/149")) continue;
                if (state == "on") ReceiverPort = ReceiverPorts.Read(document.RootElement);
                if (state == "off") _radioMayBeRunning = false;
                StateChanged?.Invoke(state, detail);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or InvalidOperationException or
            KeyNotFoundException or OperationCanceledException or ObjectDisposedException)
        {
            failure = "无线助手连接中断：" + error.Message;
        }
        finally
        {
            pipe.Dispose();
            await _connectionGate.WaitAsync();
            try
            {
                if (ReferenceEquals(_pipe, pipe))
                {
                    _pipe = null;
                    _writer = null;
                    if (!_disposed && (_requested || _radioMayBeRunning))
                        StateChanged?.Invoke("disconnected", failure);
                }
            }
            finally { _connectionGate.Release(); }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        // EOF is an authenticated owner's shutdown, even if an explicit stop cannot be delivered.
        _pipe?.Dispose();
        _pipe = null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
}

internal static class RadioProtocol
{
    internal const int MaxStateLength = 8192;
    internal static string ParseCommand(string line)
    {
        if (line.Length > 1024) throw new InvalidDataException("命令过长");
        using var json = JsonDocument.Parse(line);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1 ||
            !root.TryGetProperty("command", out var value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not ("start" or "stop"))
            throw new InvalidDataException("只允许开启或关闭无线助手");
        return value.GetString()!;
    }

    internal static async Task<string?> ReadLineAsync(StreamReader reader, CancellationToken cancellation, int maxLength = 1024)
    {
        var text = new StringBuilder();
        var one = new char[1];
        while (await reader.ReadAsync(one.AsMemory(), cancellation) != 0)
        {
            if (one[0] == '\n') return text.ToString().TrimEnd('\r');
            if (text.Length >= maxLength) throw new InvalidDataException("助手消息超出长度限制");
            text.Append(one[0]);
        }
        if (text.Length != 0) throw new InvalidDataException("助手消息不完整");
        return null;
    }
}
