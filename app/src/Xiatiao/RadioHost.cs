// SPDX-License-Identifier: MIT
// Console ownership and graceful interrupt approach adapted from raph559/winawdl
// app/src/Radio/RadioSupervisor.cs, Copyright (c) 2026 Raphaël Richaud.
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Winawdl.Xiatiao;

/// <summary>Fixed installed helper. It never installs a driver, changes test signing,
/// accepts executable paths from a client, or handles received files.</summary>
public static class RadioHost
{
    public static string InstallFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "XiatiaoAirDrop");
    internal static string LogsFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "XiatiaoAirDrop", "radio");
    internal const string StopMarker = "Radio STOP confirmed: stopped=1 quiescent=1 ready=0.";
    internal const string SupportedHardware = @"PCI\VEN_14C3&DEV_7925&SUBSYS_60001A3B&REV_00";
    private static string? _instance;
    internal static string Instance => _instance ?? throw new IOException("尚未确认专用 MT7925 网卡");
    private const string DriverSha = "938148d69b14c911c18c4c7a9ef00703ad5625e46d876143b8f887df6762aafb";
    internal static RadioBackend Backend { get; private set; } = RadioBackend.MediaTek;

    public static int Run(string[] args)
    {
        if (args.Length != 0) return 2;
        using var diagnostics = new HostDiagnostics();
        try
        {
            if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                throw new UnauthorizedAccessException("无线助手必须由已安装的高权限任务运行");
            diagnostics.VerifyDirectory();
            ValidateInstalledLocation();
            var manifestPath = Path.Combine(InstallFolder, "runtime-manifest.json");
            ProtectedFiles.CheckChain(manifestPath, InstallFolder);
            using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
            Backend = RadioBackend.FromManifest(manifest.RootElement);
            ProtectedFiles.VerifyManifest(InstallFolder, Backend.Pins, Backend.IsMulti);
            using var unique = new Mutex(true, @"Local\" + RadioClient.PipeName + ".host", out var first);
            if (!first) return 0;
            return ServeAsync(diagnostics).GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            diagnostics.Record(error.GetType().Name + "：" + error.Message);
            Console.Error.WriteLine("无线助手：" + error.Message);
            return 2;
        }
    }

    public static void ValidateInstalledLocation()
    {
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory)),
            Path.TrimEndingDirectorySeparator(InstallFolder), StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("请从 Program Files 中安装好的 Airdrop for Windows 启动");
        ProtectedFiles.CheckChain(InstallFolder,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        ProtectedFiles.CheckChain(Path.Combine(InstallFolder, "XiatiaoAirDrop.exe"), InstallFolder);
    }

    private static async Task<int> ServeAsync(HostDiagnostics diagnostics)
    {
        var sid = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("缺少用户标识");
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.FullControl, AccessControlType.Allow));
        using var pipe = NamedPipeServerStreamAcl.Create(RadioClient.PipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, security);
        var accepted = await AcceptOwnerAsync(pipe, sid, diagnostics);
        if (accepted is null) return 0;
        var (client, input, firstCommand) = accepted.Value;
        using var owner = client;
        using var reader = input;

        using var disconnected = new CancellationTokenSource();
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true) { AutoFlush = true, NewLine = "\n" };
        using var writerGate = new SemaphoreSlim(1, 1);
        async Task Say(string state, string detail, int port)
        {
            var frame = EncodeState(state, detail, out var shortened, port);
            if (state == "error" || shortened) diagnostics.Record(detail, shortened);
            if (disconnected.IsCancellationRequested) return;
            try
            {
                await writerGate.WaitAsync();
                try { await writer.WriteLineAsync(frame).WaitAsync(TimeSpan.FromSeconds(3)); }
                finally { writerGate.Release(); }
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException or TimeoutException)
            { disconnected.Cancel(); pipe.Dispose(); }
        }
        using var session = new RadioSession(Say, detail => diagnostics.Record(detail));
        var ownerExit = Task.Run(async () =>
        {
            try { await owner.WaitForExitAsync(disconnected.Token); disconnected.Cancel(); }
            catch (OperationCanceledException) { }
        });
        // Connection alone is not a radio state transition. The client has already
        // requested START; an unsolicited "off" here would revoke that request.
        try
        {
            var command = firstCommand;
            while (!disconnected.IsCancellationRequested)
            {
                if (command == "start") _ = session.StartAsync();
                else await session.StopAsync();
                var line = await RadioProtocol.ReadLineAsync(reader, disconnected.Token);
                if (line is null) break;
                command = RadioProtocol.ParseCommand(line);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException or JsonException)
        { /* Invalid input and disconnect both revoke the sole owner's radio session. */ }
        finally
        {
            disconnected.Cancel();
            await ownerExit;
            await session.StopAsync(disconnecting: true);
        }
        return session.Faulted ? 3 : 0;
    }

    private static async Task<(Process, StreamReader, string)?> AcceptOwnerAsync(
        NamedPipeServerStream pipe, SecurityIdentifier sid, HostDiagnostics diagnostics)
    {
        using var arrival = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var rejected = false;
        while (!arrival.IsCancellationRequested)
        {
            try { await pipe.WaitForConnectionAsync(arrival.Token); }
            catch (OperationCanceledException) when (arrival.IsCancellationRequested) { break; }
            Process? owner = null;
            StreamReader? reader = null;
            var stage = "验证客户端进程";
            try
            {
                if (!Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid))
                    throw new UnauthorizedAccessException("无法识别无线助手客户端");
                owner = Process.GetProcessById(checked((int)pid));
                // Keep the process object alive during authentication, including the first read.
                _ = owner.SafeHandle;
                using var self = Process.GetCurrentProcess();
                if (owner.HasExited || owner.SessionId != self.SessionId ||
                    !string.Equals(Native.ProcessImage(owner.Id), Path.Combine(InstallFolder, "XiatiaoAirDrop.exe"),
                        StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException("无线助手仅接受当前会话中已安装的 Airdrop for Windows");
                reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
                using var firstRead = CancellationTokenSource.CreateLinkedTokenSource(arrival.Token);
                firstRead.CancelAfter(TimeSpan.FromSeconds(10));
                stage = "读取首条命令";
                var first = await ReadAuthenticatedCommandAsync(reader, () =>
                {
                    // Windows impersonates the writer of the last message read from this pipe.
                    stage = "验证首条命令的发送人";
                    string? clientSid = null;
                    pipe.RunAsClient(() => { using var identity = WindowsIdentity.GetCurrent(true); clientSid = identity?.User?.Value; });
                    if (clientSid != sid.Value || owner.HasExited ||
                        !Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var currentPid) || currentPid != pid)
                        throw new UnauthorizedAccessException("无线助手无法确认首条命令的所有者");
                    stage = "校验首条命令格式";
                }, firstRead.Token);
                return (owner, reader, first);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or ArgumentException or OverflowException or
                UnauthorizedAccessException or InvalidDataException or InvalidOperationException or JsonException or
                OperationCanceledException or Win32Exception)
            {
                // Peer-supplied JSON never enters diagnostics. Reject only this connection.
                rejected = true;
                diagnostics.Record(stage + "失败：" + e.GetType().Name + " (0x" + e.HResult.ToString("X8") + ")",
                    handshake: true);
                reader?.Dispose();
                owner?.Dispose();
                pipe.Disconnect();
            }
        }
        if (rejected) throw new IOException("无线助手未收到通过身份验证的首条命令");
        return null;
    }

    private static async Task<string> ReadAuthenticatedCommandAsync(StreamReader reader, Action verifySender, CancellationToken token)
    {
        var line = await RadioProtocol.ReadLineAsync(reader, token);
        if (line is null) throw new EndOfStreamException("客户端在发送首条命令前断开");
        verifySender();
        return RadioProtocol.ParseCommand(line);
    }

    internal static string EncodeState(string state, string detail, out bool shortened, int port = ReceiverPorts.Preferred)
    {
        string Pack(string detail) => state == "on" ? JsonSerializer.Serialize(new { state, detail, port })
            : JsonSerializer.Serialize(new { state, detail });
        var frame = Pack(detail);
        shortened = frame.Length > 8192;
        if (!shortened) return frame;
        // System.Text.Json can escape each UTF-16 code unit to six ASCII characters.
        var count = Math.Min(1300, detail.Length);
        if (count > 0 && char.IsHighSurrogate(detail[count - 1])) count--;
        return Pack(detail[..count] + "…（详细信息见无线助手诊断日志）");
    }

    internal static async Task VerifyDeviceAsync()
    {
        if (Backend.IsMulti)
        {
            var inventory = await RadioInventory.ReadAsync(verify: true);
            var (device, plan) = inventory.Select(_instance, Backend.ChinaIndoor);
            RadioInventory.VerifyDriver(device);
            Backend = Backend.Bind(plan, device.Id);
            _instance = device.Instance;
            return;
        }
        if (Backend.IsRealtek) { await VerifyRealtekAsync(); return; }
        var json = await SystemCommand.PowerShellAsync(
            "$matches=@(Get-PnpDevice -PresentOnly -InstanceId '" + SupportedHardware + "\\*' -ErrorAction Stop | Where-Object {" +
            "$_.InstanceId.StartsWith('" + SupportedHardware + "\\',[StringComparison]::OrdinalIgnoreCase)});" +
            "if($matches.Count -ne 1){throw 'Exactly one supported dedicated MT7925 adapter is required.'};$d=$matches[0];" +
            "$s=(Get-PnpDeviceProperty -InstanceId $d.InstanceId -KeyName DEVPKEY_Device_Service).Data;" +
            "$p=(Get-PnpDeviceProperty -InstanceId $d.InstanceId -KeyName DEVPKEY_Device_ProblemCode).Data;" +
            "$v=Get-ItemProperty -LiteralPath HKLM:\\SYSTEM\\CurrentControlSet\\Services\\mt7925_bringup;" +
            "@{instance=$d.InstanceId;status=$d.Status;service=$s;problem=$p;image=$v.ImagePath}|ConvertTo-Json -Compress");
        using var doc = JsonDocument.Parse(json);
        var value = doc.RootElement;
        var candidate = ValidateInstance(value.GetProperty("instance").GetString());
        if (_instance is not null && !string.Equals(candidate, _instance, StringComparison.OrdinalIgnoreCase))
            throw new IOException("专用 MT7925 网卡在本次连接中发生变化");
        if (value.GetProperty("status").GetString() != "OK" ||
            value.GetProperty("service").GetString() != "mt7925_bringup" ||
            value.GetProperty("problem").GetInt32() != 0)
            throw new IOException("专用 MT7925 网卡的实验驱动未就绪；没有修改其他网卡");
        var image = value.GetProperty("image").GetString() ?? "";
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!image.StartsWith(@"\SystemRoot\System32\DriverStore\FileRepository\", StringComparison.OrdinalIgnoreCase))
            throw new IOException("专用网卡的驱动路径不符合已验证版本");
        var path = Path.Combine(windows, image[@"\SystemRoot\".Length..]);
        if (!File.Exists(path) || ProtectedFiles.Hash(path) != DriverSha)
            throw new IOException("专用网卡驱动与已验证的 r36 版本不同");
        _instance = candidate;
    }

    private static async Task VerifyRealtekAsync()
    {
        // The exact PnP instance is checked before any use. No driver binding or
        // restart is attempted; Get-WindowsDriver only reads the installed package.
        var json = await SystemCommand.PowerShellAsync(
            "$system=[Environment]::SystemDirectory;" +
            "foreach($dll in @('vcruntime140.dll','vcruntime140_1.dll','msvcp140.dll')){" +
            "if(-not (Test-Path -LiteralPath (Join-Path $system $dll))){throw 'RTL8852CE requires Microsoft Visual C++ 2015-2022 x64 Redistributable'}};" +
            "$priv=& (Join-Path $system 'whoami.exe') /priv /fo csv /nh;" +
            "if($LASTEXITCODE -ne 0 -or -not ($priv -match 'SeLockMemoryPrivilege')){throw 'RTL8852CE requires Lock pages in memory for this account; sign out and sign in after granting it'};" +
            "$matches=@(Get-PnpDevice -PresentOnly -InstanceId '" + RadioBackend.Realtek.Hardware + "*' -ErrorAction Stop | Where-Object {" +
            "$_.InstanceId -match '^PCI\\\\VEN_10EC&DEV_C852(?:&|\\\\)'});" +
            "if($matches.Count -ne 1){throw '需要且仅支持一块专用 RTL8852CE 网卡。'};$d=$matches[0];" +
            "$s=(Get-PnpDeviceProperty -InstanceId $d.InstanceId -KeyName DEVPKEY_Device_Service).Data;" +
            "$p=(Get-PnpDeviceProperty -InstanceId $d.InstanceId -KeyName DEVPKEY_Device_ProblemCode).Data;" +
            "$g=(Get-PnpDeviceProperty -InstanceId $d.InstanceId -KeyName DEVPKEY_Device_ClassGuid).Data;" +
            "$ids=@((Get-PnpDeviceProperty -InstanceId $d.InstanceId -KeyName DEVPKEY_Device_HardwareIds).Data);" +
            "$inf=(Get-PnpDeviceProperty -InstanceId $d.InstanceId -KeyName DEVPKEY_Device_DriverInfPath).Data;" +
            "if($inf -notmatch '^oem[0-9]+\\.inf$'){throw 'RTL8852CE driver INF is not an installed OEM package'};" +
            "$packages=@(Get-WindowsDriver -Online -Driver $inf -ErrorAction Stop | ForEach-Object { [string]$_.OriginalFileName } | Sort-Object -Unique);" +
            "if($packages.Count -ne 1){throw 'RTL8852CE driver package is ambiguous'};" +
            "@{instance=$d.InstanceId;status=$d.Status;service=$s;problem=$p;classGuid=[string]$g;hardwareIds=$ids;" +
            "inf=$packages[0]}|ConvertTo-Json -Compress");
        using var doc = JsonDocument.Parse(json);
        var candidate = RadioBackend.ValidateRealtekDevice(doc.RootElement);
        if (_instance is not null && !string.Equals(candidate, _instance, StringComparison.OrdinalIgnoreCase))
            throw new IOException("专用无线网卡在本次连接中发生变化");
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var path = RadioBackend.RealtekDriverPath(windows, doc.RootElement.GetProperty("inf").GetString());
        ProtectedFiles.CheckChain(path, Path.Combine(windows, "System32", "DriverStore", "FileRepository"));
        if (RadioBackend.RealtekDriverImageHash(File.ReadAllBytes(path)) != RadioBackend.RealtekDriverSha)
            throw new IOException("RTL8852CE 驱动与固定的 winawdl 0.3.0 版本不同");
        _instance = candidate;
    }

    internal static string ValidateInstance(string? value)
    {
        var prefix = SupportedHardware + "\\";
        if (value is null || !value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            value.Length <= prefix.Length || value.Length > 240 ||
            !value[prefix.Length..].All(c => char.IsAsciiLetterOrDigit(c) || c is '&' or '_'))
            throw new InvalidDataException("专用 MT7925 网卡标识无效");
        return value;
    }

    /// <summary>Offline checks only: no task, pipe server, firewall, driver handle, or RF is opened.</summary>
    public static int Check(string[] args)
    {
        if (args.Length != 0) return 2;
        var checks = 0;
        void Expect(bool condition) { checks++; if (!condition) throw new InvalidOperationException("host check " + checks); }
        void Refuses(Action action)
        {
            var refused = false;
            try { action(); } catch (Exception e) when (e is IOException or InvalidDataException or JsonException or ArgumentException or UnauthorizedAccessException) { refused = true; }
            Expect(refused);
        }
        try
        {
            var supported = SupportedHardware + @"\6&1234ABCD&0&0011";
            Expect(ValidateInstance(supported) == supported);
            foreach (var invalid in new[] { SupportedHardware, SupportedHardware + "\\", supported + "'", supported + "\\other", supported.Replace("DEV_7925", "DEV_7922"), "USB\\VEN_14C3&DEV_7925" })
                Refuses(() => ValidateInstance(invalid));
            Expect(RadioProtocol.ParseCommand("{\"command\":\"start\"}") == "start");
            Expect(RadioProtocol.ParseCommand("{\"command\":\"stop\"}") == "stop");
            foreach (var invalid in new[] { "{}", "[]", "{\"command\":true}", "{\"command\":\"exec\"}",
                "{\"command\":\"start\",\"path\":\"evil.exe\"}", "{\"command\":\"start\",\"command\":\"stop\"}", new string('a', 1025) })
                Refuses(() => RadioProtocol.ParseCommand(invalid));
            foreach (var path in new[] { "../evil.exe", "runtime/../../evil", "C:/evil.exe", "/evil", "runtime/a:b", "runtime//a", "runtime/./a", "runtime\\..\\a" })
                Refuses(() => ProtectedFiles.MemberPath(@"C:\\Program Files\\XiatiaoAirDrop", path));
            Expect(ProtectedFiles.MemberPath(@"C:\Program Files\XiatiaoAirDrop", "runtime/awdld.exe") == @"C:\Program Files\XiatiaoAirDrop\runtime\awdld.exe");
            var clean = new RadioStatus(0, 0, 0, 0, 1, 1, 1, 1);
            var signals = new DaemonSignals("host interface awdl0, index ", true);
            var alive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readyWait = signals.WaitForReadyAsync("awdl", alive.Task, TimeSpan.FromSeconds(2), CancellationToken.None);
            var initial = signals.WhenChannelChanges(0);
            signals.Record("06:45:58 INFO : peer auto channel confirmed 149");
            signals.Record("06:45:58 INFO : auto channel confirmed 44");
            Expect(!readyWait.IsCompleted && !initial.IsCompleted && !signals.Stopped);
            signals.Record("06:45:58 INFO : auto channel confirmed 6");
            Expect(initial.IsCompletedSuccessfully && signals.Channel == 6 && !signals.Ready);
            var nextChannel = signals.WhenChannelChanges(6);
            signals.Record("06:45:58 INFO : auto channel confirmed 6");
            Expect(!nextChannel.IsCompleted);
            signals.Record("06:45:58 INFO : host interface awdl0, index 123");
            readyWait.GetAwaiter().GetResult();
            Expect(signals.Ready && !signals.Stopped);
            signals.Record("06:45:58 INFO : auto channel confirmed 149");
            Expect(nextChannel.IsCompletedSuccessfully && signals.WhenChannelChanges(6).IsCompletedSuccessfully);
            Expect(signals.Channel == 149 && !signals.WhenChannelChanges(149).IsCompleted);
            signals.Record(RadioHost.StopMarker);
            Expect(signals.Stopped);
            // Early exit must win even when stdout already contained a ready marker.
            Refuses(() => signals.WaitForReadyAsync("awdl", Task.CompletedTask, TimeSpan.FromSeconds(1), CancellationToken.None).GetAwaiter().GetResult());
            var radio = new DaemonSignals(RadioBackend.MediaTek.ReadyMarker, false);
            radio.Record("06:45:58 INFO : auto channel confirmed 149");
            Expect(radio.Channel == 0 && !radio.Ready);
            var timedOut = false;
            try { radio.WaitForReadyAsync("radio", alive.Task, TimeSpan.Zero, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (TimeoutException) { timedOut = true; }
            Expect(timedOut);
            using var cancel = new CancellationTokenSource();
            var pending = radio.WaitForReadyAsync("radio", alive.Task, TimeSpan.FromSeconds(5), cancel.Token);
            cancel.Cancel();
            try { pending.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            Expect(pending.IsCanceled);
            radio.Record(RadioBackend.MediaTek.ReadyMarker);
            radio.WaitForReadyAsync("radio", alive.Task, TimeSpan.Zero, CancellationToken.None).GetAwaiter().GetResult();
            Expect(radio.Ready && !radio.Stopped);
            alive.SetResult();

            // Exercise the same Windows PowerShell stdin/stdout transport without loading NetSecurity.
            var approved = new List<string>();
            var acknowledged = false;
            var reply = SystemCommand.PowerShellAsync(
                "foreach($p in @('TCP','UDP')){[Console]::Out.WriteLine($p);if([Console]::ReadLine() -cne 'continue'){throw 'denied'}};" +
                "@{configured=18771}|ConvertTo-Json -Compress", async (from, to) =>
                {
                    acknowledged = await FirewallRecovery.AuthorizeRulesAsync(from, to, p => { approved.Add(p); return Task.CompletedTask; });
                }).GetAwaiter().GetResult();
            Expect(acknowledged && approved.SequenceEqual(new[] { "TCP", "UDP" }));
            Expect(JsonSerializer.Deserialize<JsonElement>(reply).GetProperty("configured").GetInt32() == 18771);
            foreach (var wrong in new[] { "UDP\nTCP\n", "bad\n", "TCP\nTCP\n" })
            {
                using var from = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(wrong)));
                using var to = new StreamWriter(Stream.Null);
                Refuses(() => FirewallRecovery.AuthorizeRulesAsync(from, to, _ => Task.CompletedTask).GetAwaiter().GetResult());
            }
            using (var from = new StreamReader(new MemoryStream("TCP\nUDP\n"u8.ToArray())))
            using (var sent = new MemoryStream())
            using (var to = new StreamWriter(sent, new UTF8Encoding(false)))
            {
                var revoked = false;
                try { FirewallRecovery.AuthorizeRulesAsync(from, to, p => p == "TCP" ? Task.CompletedTask : Task.FromCanceled(cancel.Token)).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { revoked = true; }
                Expect(revoked && Encoding.UTF8.GetString(sent.ToArray()) == "continue" + Environment.NewLine);
            }
            Expect(clean.IsStopped && !clean.IsFresh);
            Expect(new RadioStatus(0, 0, 0, 0, 0, 0, 0, 0).IsFresh);
            foreach (var bad in new[] { clean with { Error = 1 }, clean with { StopError = 1 }, clean with { Ready = 1 },
                clean with { Stopped = 0 }, clean with { Quiescent = 0 }, clean with { Result = 1 } }) Expect(!bad.IsStopped);
            Expect(StopDecision.Confirmed(true, true, true, true, true));
            for (var omitted = 0; omitted < 5; omitted++)
            {
                var gates = Enumerable.Repeat(true, 5).ToArray(); gates[omitted] = false;
                Expect(!StopDecision.Confirmed(gates[0], gates[1], gates[2], gates[3], gates[4]));
            }
            // A writable owner remains unsafe even if its data ACL happens to be read-only.
            Expect(!ProtectedFiles.TrustedWriter(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null)));
            Expect(!ProtectedFiles.TrustedWriter(WindowsIdentity.GetCurrent().User!));
            Expect(ProtectedFiles.TrustedWriter(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)));
            using (var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes("{\"command\":\"stop\"}\n"))))
                Expect(RadioProtocol.ReadLineAsync(reader, CancellationToken.None).GetAwaiter().GetResult() == "{\"command\":\"stop\"}");
            foreach (var invalid in new[] { "unterminated", new string('x', 1025) + "\n" })
                Refuses(() => { using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(invalid))); RadioProtocol.ReadLineAsync(reader, CancellationToken.None).GetAwaiter().GetResult(); });
            foreach (var cmd in new[] { "start", "stop" })
            {
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { command = cmd }) + "\n");
                using var input = new MemoryStream(bytes);
                using var reader = new StreamReader(input);
                var authenticated = false;
                var command = ReadAuthenticatedCommandAsync(reader, () =>
                {
                    Expect(input.Position == bytes.Length);
                    authenticated = true;
                }, CancellationToken.None).GetAwaiter().GetResult();
                Expect(authenticated && command == cmd);
                using var stranger = new StreamReader(new MemoryStream(bytes));
                Refuses(() => ReadAuthenticatedCommandAsync(stranger,
                    () => throw new UnauthorizedAccessException(), CancellationToken.None).GetAwaiter().GetResult());
            }
            foreach (var incomplete in new[] { "", "{", new string('a', 1025) + "\n" })
            {
                using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(incomplete)));
                Refuses(() => ReadAuthenticatedCommandAsync(reader,
                    () => throw new InvalidOperationException("incomplete first message reached impersonation"),
                    CancellationToken.None).GetAwaiter().GetResult());
            }
            var ordinary = EncodeState("starting", "正在连接", out var shortOrdinary);
            Expect(!shortOrdinary && JsonSerializer.Deserialize<JsonElement>(ordinary).GetProperty("detail").GetString() == "正在连接");
            foreach (var detail in new[] { new string('错', 5000), new string('x', 10000), new string('"', 6000) })
            {
                var frame = EncodeState("error", detail, out var shortened);
                Expect(shortened && frame.Length <= 8192 && JsonSerializer.Deserialize<JsonElement>(frame).GetProperty("state").GetString() == "error");
                using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(frame + "\n")));
                Expect(RadioProtocol.ReadLineAsync(reader, CancellationToken.None, 8192).GetAwaiter().GetResult() == frame);
            }
            var simulatedAcl = new DirectorySecurity();
            simulatedAcl.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            simulatedAcl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            ProtectedFiles.CheckAcl(simulatedAcl, "read-only-users"); checks++;
            simulatedAcl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.WriteData, AccessControlType.Allow));
            Refuses(() => ProtectedFiles.CheckAcl(simulatedAcl, "writable-users"));
            var userOwnedAcl = new DirectorySecurity();
            userOwnedAcl.SetOwner(WindowsIdentity.GetCurrent().User!);
            Refuses(() => ProtectedFiles.CheckAcl(userOwnedAcl, "user-owned-read-only"));
            var scratch = Directory.CreateTempSubdirectory("xiatiao-host-check-");
            var writeProbe = Path.Combine(scratch.FullName, "ordinary-user-write.txt");
            try
            {
                // Exercise the real ordinary-user directory as created. Changing its
                // owner or DACL is unnecessary and may itself require extra privileges.
                File.WriteAllText(writeProbe, "ordinary-user writable");
                Refuses(() => ProtectedFiles.CheckChain(scratch.FullName, scratch.FullName));
            }
            finally { if (File.Exists(writeProbe)) File.Delete(writeProbe); scratch.Delete(false); }
            Console.WriteLine(JsonSerializer.Serialize(new { checks, passed = true, radioStarted = false, systemChanged = false }));
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}

internal sealed class HostDiagnostics : IDisposable
{
    private readonly object _gate = new();
    private FileStream? _log;
    private bool _directoryVerified, _firstRecorded, _handshakeRecorded;
    private string? _lastLongDetail;
    private static string Boundary => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "XiatiaoAirDrop");

    internal void VerifyDirectory()
    {
        ProtectedFiles.CheckChain(RadioHost.LogsFolder, Boundary);
        _directoryVerified = true;
    }

    internal void Record(string detail, bool longStatus = false, bool handshake = false)
    {
        lock (_gate)
        {
            if (!_directoryVerified || (handshake ? _handshakeRecorded :
                _firstRecorded && (!longStatus || _lastLongDetail == detail))) return;
            try
            {
                if (_log is null)
                {
                    ProtectedFiles.CheckChain(RadioHost.LogsFolder, Boundary);
                    // Never append to an existing path. Hold the verified handle until process exit.
                    var path = Path.Combine(RadioHost.LogsFolder, $"host-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}.jsonl");
                    _log = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    ProtectedFiles.CheckChain(path, Boundary);
                }
                JsonSerializer.Serialize(_log, new { utc = DateTime.UtcNow, processId = Environment.ProcessId, detail });
                _log.WriteByte((byte)'\n');
                _log.Flush(true);
                if (handshake) _handshakeRecorded = true;
                else _firstRecorded = true;
                if (longStatus) _lastLongDetail = detail;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { _log?.Dispose(); _log = null; Console.Error.WriteLine("无法写入无线助手诊断日志：" + e.GetType().Name); }
        }
    }

    public void Dispose() { lock (_gate) { _log?.Dispose(); } }
}

internal static class ProtectedFiles
{
    private const FileSystemRights WriteRights = FileSystemRights.Write | FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
    internal static bool TrustedWriter(SecurityIdentifier sid) => sid.Value is "S-1-5-18" or "S-1-5-32-544" or
        "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    internal static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
    }

    internal static string MemberPath(string root, string relative)
    {
        var components = relative.Replace('\\', '/').Split('/');
        if (Path.IsPathRooted(relative) || relative.Contains(':') ||
            components.Any(part => part is "" or "." or ".." || part.EndsWith('.') || part.EndsWith(' ')))
            throw new InvalidDataException("安装清单路径无效");
        var result = Path.GetFullPath(Path.Combine(root, Path.Combine(components)));
        if (!result.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("安装清单路径越界");
        return result;
    }

    internal static void CheckChain(string path, string boundary)
    {
        var full = Path.GetFullPath(path);
        var basePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(boundary));
        if (!string.Equals(full, basePath, StringComparison.OrdinalIgnoreCase) &&
            !full.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("安装路径越界");
        var cursor = full;
        while (true)
        {
            FileSystemInfo item = Directory.Exists(cursor) ? new DirectoryInfo(cursor) : new FileInfo(cursor);
            if (!item.Exists || (item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("助手路径不存在或经过重解析点：" + cursor);
            FileSystemSecurity acl = item is DirectoryInfo directory ? directory.GetAccessControl() : ((FileInfo)item).GetAccessControl();
            CheckAcl(acl, cursor);
            if (string.Equals(cursor, basePath, StringComparison.OrdinalIgnoreCase)) return;
            cursor = Path.GetDirectoryName(cursor) ?? throw new UnauthorizedAccessException("无法验证安装路径");
        }
    }

    internal static void CheckAcl(FileSystemSecurity acl, string path)
    {
        if (acl.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !TrustedWriter(owner))
            throw new UnauthorizedAccessException("助手文件所有者不受保护：" + path);
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow ||
                (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0 || (rule.FileSystemRights & WriteRights) == 0) continue;
            if (!TrustedWriter((SecurityIdentifier)rule.IdentityReference))
                throw new UnauthorizedAccessException("助手路径允许普通用户修改：" + path);
        }
    }

    internal static void VerifyManifest(string root, IReadOnlyDictionary<string, string> pinned, bool strictRuntime = false)
    {
        var manifestPath = Path.Combine(root, "runtime-manifest.json");
        CheckChain(manifestPath, root);
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        if (doc.RootElement.GetProperty("schema").GetString() != "xiatiao.runtime.v1")
            throw new InvalidDataException("无线助手安装清单版本不匹配");
        var members = doc.RootElement.GetProperty("files");
        if (members.ValueKind != JsonValueKind.Object) throw new InvalidDataException("无线助手安装清单无文件");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in members.EnumerateObject())
        {
            var name = member.Name.Replace('\\', '/');
            if (!seen.Add(name)) throw new InvalidDataException("无线助手安装清单有重复文件");
            if (strictRuntime && name.StartsWith("runtime/", StringComparison.OrdinalIgnoreCase) && !pinned.ContainsKey(name))
                throw new InvalidDataException("发现未登记的无线组件");
            var path = MemberPath(root, name);
            CheckChain(path, root);
            var expected = member.Value.GetString() ?? "";
            if (expected.Length != 64 || !expected.All(Uri.IsHexDigit) || Hash(path) != expected.ToLowerInvariant())
                throw new IOException("安装文件校验失败：" + name);
            if (pinned.TryGetValue(name, out var fixedHash) && expected.ToLowerInvariant() != fixedHash)
                throw new IOException("无线组件与已验证版本不同：" + name);
        }
        foreach (var required in pinned.Keys.Concat(new[] { "XiatiaoAirDrop.exe", "XiatiaoAirDrop.dll", "python/python.exe", "receiver/engine.py" }))
            if (!seen.Contains(required)) throw new InvalidDataException("安装清单缺少必需文件：" + required);
        // An unlisted Python/DLL module must not enter the installed execution chain.
        foreach (var folder in new[] { "runtime", "firmware", "python", "receiver" })
            foreach (var path in Directory.Exists(Path.Combine(root, folder))
                ? Directory.EnumerateFileSystemEntries(Path.Combine(root, folder), "*", SearchOption.AllDirectories) : [])
            {
                CheckChain(path, root);
                if (File.Exists(path) && !seen.Contains(Path.GetRelativePath(root, path).Replace('\\', '/')))
                    throw new IOException("安装目录包含未登记文件：" + Path.GetRelativePath(root, path));
            }
    }
}

internal static class StopDecision
{
    internal static bool Confirmed(bool processes, bool marker, bool driver, bool adapters, bool rules) =>
        processes && marker && driver && adapters && rules;
}

internal sealed class RadioSession(Func<string, string, int, Task> sendState, Action<string> recordError) : IDisposable
{
    private bool _fixedFallback;
    private int _receiverPort = ReceiverPorts.Preferred;
    private Task SayAsync(string state, string detail) => sendState(state, detail, _receiverPort);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _starting;
    private DaemonProcess? _radio, _awdl;
    private SafeFileHandle? _job;
    private bool _rulesMayExist;
    private string? _sessionFolder;
    private bool _running;
    private bool _launchAttempted;
    private bool _verifiedOff;
    public bool Faulted { get; private set; }

    public async Task StartAsync()
    {
        // Repeated UI requests must not queue a second START behind a pending STOP.
        if (!await _gate.WaitAsync(0)) return;
        var stage = "开启无线连接";
        Task ProgressAsync(string next)
        {
            stage = next;
            return SayAsync("starting", "正在" + next + "…");
        }
        try
        {
            if (_running) { await SayAsync("on", "AirDrop 已开启"); return; }
            if (Faulted) { await SayAsync("error", "上次关闭未完整确认，请查看诊断日志"); return; }
            _verifiedOff = false;
            _starting = new CancellationTokenSource();
            _sessionFolder = null;
            _launchAttempted = false;
            var token = _starting.Token;
            RadioHost.ValidateInstalledLocation();
            if (!RadioHost.Backend.IsMulti)
            {
                await ProgressAsync("检查专用 " + RadioHost.Backend.Name + " 网卡和驱动");
                await RadioHost.VerifyDeviceAsync();
            }
            token.ThrowIfCancellationRequested();
            await ProgressAsync("检查无线连接是否被占用");
            await ProgressAsync("检查上次连接的清理状态");
            // The recovery probe also verifies worker processes, awdl0 and its listener when there are no rules.
            var recoveredRules = await FirewallRecovery.RecoverAsync();
            if (recoveredRules > 0)
                await ProgressAsync("恢复上次中断的连接，已清理旧规则");
            token.ThrowIfCancellationRequested();
            if (RadioHost.Backend.IsMulti)
            {
                // The native SDK opens the first proxy / matching VID:PID. Check
                // uniqueness after stale rule recovery and again before attaching AWDL.
                await ProgressAsync("检查专用 PCIe / USB 网卡和驱动");
                await RadioHost.VerifyDeviceAsync();
                token.ThrowIfCancellationRequested();
            }
            var automatic = RadioHost.Backend.UsesMt7925Driver && !_fixedFallback && RadioBackend.IndoorChannelsEnabled();
            await ProgressAsync(RadioHost.Backend.IsMulti ? "启动 " + RadioHost.Backend.Name + " 的 AirDrop 网络接口" : "启动 AirDrop 网络接口");
            try { await StartGenerationAsync(automatic, token); }
            catch (Exception error) when (automatic && error is IOException or TimeoutException or Win32Exception)
            {
                recordError("自动信道启动失败：" + error.Message);
                if (!await CleanupAsync()) throw;
                token.ThrowIfCancellationRequested();
                _fixedFallback = true;
                automatic = false;
                await ProgressAsync("恢复信道 6");
                await StartGenerationAsync(false, token);
            }
            await ProgressAsync("确认 AirDrop 网络接口已就绪");
            token.ThrowIfCancellationRequested();
            using (var reservation = ReceiverPorts.Reserve())
            {
                _receiverPort = ((System.Net.IPEndPoint)reservation.LocalEndPoint!).Port;
                await FirewallRecovery.ConfigureAsync(_receiverPort, async protocol =>
                {
                    token.ThrowIfCancellationRequested();
                    await ProgressAsync(protocol == "TCP" ? "配置并核验文件传输通道" : "配置并核验设备发现通道");
                    token.ThrowIfCancellationRequested();
                    // Arm recovery before allowing the first write, never on an adapter/name conflict.
                    _rulesMayExist = true;
                });
            }
            token.ThrowIfCancellationRequested();
            if (_radio!.Process.HasExited || _awdl!.Process.HasExited) throw new IOException("无线进程意外结束");
            _running = true;
            await SayAsync("on", "AirDrop 已开启");
            _ = MonitorAsync(_radio!, _awdl!, automatic);
        }
        catch (OperationCanceledException) { await CleanupAsync(); }
        catch (Exception error)
        {
            recordError(stage + "失败：" + error.Message);
            var cleaned = await CleanupAsync();
            await SayAsync("error", stage + "失败：" + error.Message + (cleaned ? "" : "；停止未完整确认"));
        }
        finally { _gate.Release(); }
    }

    private async Task StartGenerationAsync(bool automatic, CancellationToken token)
    {
        var backend = RadioHost.Backend;
        token.ThrowIfCancellationRequested();
        if (backend.UsesMt7925Driver && !RadioStatus.Read().IsFresh)
        {
            if (!RadioStatus.Read().IsStopped) throw new IOException("专用网卡未确认停止");
            await SystemCommand.RunAsync(Path.Combine(Environment.SystemDirectory, "pnputil.exe"),
                ["/restart-device", RadioHost.Instance], TimeSpan.FromSeconds(65));
            await RadioHost.VerifyDeviceAsync();
            if (!RadioStatus.Read().IsFresh) throw new IOException("专用网卡重新初始化未完成");
        }
        token.ThrowIfCancellationRequested();
        _verifiedOff = false;
        _sessionFolder = Path.Combine(RadioHost.LogsFolder, DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffZ") + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_sessionFolder);
        ProtectedFiles.CheckChain(_sessionFolder, RadioHost.LogsFolder);
        _job = Native.KillOnCloseJob();
        _launchAttempted = true;
        _radio = DaemonProcess.Launch("radio", Path.Combine(RadioHost.InstallFolder, "runtime", backend.Executable),
            backend.ChannelArguments(RadioHost.InstallFolder, automatic), _sessionFolder, _job);
        await _radio.WaitForReadyAsync(TimeSpan.FromSeconds(backend.Plan?.ReadyTimeoutSeconds ?? 65), token);
        if (backend.IsMulti)
        {
            await RadioHost.VerifyDeviceAsync();
            token.ThrowIfCancellationRequested();
            if (_radio.Process.HasExited) throw new IOException("无线进程意外结束");
        }
        var args = backend.SessionArguments(automatic);
        _awdl = DaemonProcess.Launch("awdl", Path.Combine(RadioHost.InstallFolder, "runtime", "awdld.exe"), args, _sessionFolder, _job);
        await _awdl.WaitForReadyAsync(TimeSpan.FromSeconds(35), token);
        if (automatic && _awdl.Signals.Channel == 0) throw new IOException("自动信道未确认");
    }

    private async Task MonitorAsync(DaemonProcess radio, DaemonProcess awdl, bool automatic)
    {
        var exited = Task.WhenAny(radio.Exited, awdl.Exited);
        int reported = 0;
        while (!exited.IsCompleted)
        {
            int channel = automatic ? awdl.Signals.Channel : int.Parse(RadioHost.Backend.Channel, System.Globalization.CultureInfo.InvariantCulture);
            if (channel != reported && channel is 6 or 149)
            {
                await _gate.WaitAsync();
                try
                {
                    if (!_running || !ReferenceEquals(_awdl, awdl)) return;
                    await SayAsync("channel", (automatic ? "auto/" : "fixed/") + channel);
                    reported = channel;
                }
                finally { _gate.Release(); }
            }
            if (!automatic) { await exited; break; }
            await Task.WhenAny(exited, awdl.Signals.WhenChannelChanges(reported));
        }
        await _gate.WaitAsync();
        try
        {
            if (!_running || !ReferenceEquals(_radio, radio)) return;
            recordError("无线进程意外结束");
            if (automatic && await CleanupAsync())
            {
                // The client revokes the old receiver and retries once through
                // the authenticated start path. Never guess the operating channel.
                _fixedFallback = true;
                await SayAsync("retry", "自动信道连接中断，正在恢复信道 6。");
                return;
            }
            if (!automatic) await CleanupAsync();
            await SayAsync("error", "无线进程意外结束，AirDrop 已暂停；请查看诊断日志");
        }
        finally { _gate.Release(); }
    }

    public async Task StopAsync(bool disconnecting = false)
    {
        _starting?.Cancel();
        await _gate.WaitAsync();
        try
        {
            if (_radio is null && _awdl is null && !_launchAttempted)
            {
                // EOF after a failed owned STOP must not reclassify that attempt as clean.
                if (disconnecting) return;
                if (!_verifiedOff || Faulted)
                {
                    try
                    {
                        await SayAsync("stopping", "正在核实无线连接的关闭状态…");
                        await RadioHost.VerifyDeviceAsync();
                        if (RadioHost.Backend.UsesMt7925Driver)
                        {
                            var status = RadioStatus.Read();
                            if (!status.IsFresh && !status.IsStopped) throw new IOException("专用网卡未确认停止");
                        }
                        await FirewallRecovery.RecoverAsync();
                        _rulesMayExist = false;
                        _verifiedOff = true;
                        Faulted = false;
                    }
                    catch (Exception e)
                    {
                        Faulted = true;
                        await SayAsync("error", "关闭状态未确认：" + e.Message);
                        return;
                    }
                }
                await SayAsync("off", "AirDrop 已关闭");
                return;
            }
            await SayAsync("stopping", "正在停止无线连接…");
            var clean = await CleanupAsync();
            await SayAsync(clean ? "off" : "error", clean ? "AirDrop 已关闭" : "停止未完整确认，请查看诊断日志");
        }
        finally { _gate.Release(); }
    }

    private async Task<bool> CleanupAsync()
    {
        _running = false;
        var radio = _radio;
        var awdl = _awdl;
        if (radio is null && awdl is null && !_launchAttempted && !_rulesMayExist) return true;
        var notes = new List<string>();
        var processOk = true;
        async Task StopAwdlAsync()
        {
            if (awdl is null || awdl.Process.HasExited) return;
            Native.Interrupt(awdl.Process);
            if (RadioHost.Backend.IsMulti)
            {
                try { await awdl.Exited.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (TimeoutException) { notes.Add("AWDL shutdown pending"); }
            }
        }
        async Task StopRadioAsync()
        {
            if (radio is null || radio.Process.HasExited) return;
            if (RadioHost.Backend.Plan?.AcceptsQuit == true)
            {
                try { await radio.Process.StandardInput.WriteLineAsync("quit").WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException) { notes.Add(e.Message); }
            }
            try { await radio.Exited.WaitAsync(TimeSpan.FromSeconds(RadioHost.Backend.IsMulti ? 15 : 2)); }
            catch (TimeoutException) { Native.Interrupt(radio.Process); }
        }
        await RadioPlan.StopPairAsync(RadioHost.Backend.Plan, StopRadioAsync, StopAwdlAsync);
        foreach (var daemon in new[] { radio, awdl })
        {
            if (daemon is null) continue;
            try { await daemon.Exited.WaitAsync(TimeSpan.FromSeconds(25)); }
            catch (TimeoutException)
            {
                processOk = false; notes.Add(daemon.Name + " graceful stop timed out; forced termination is a fault");
                try { daemon.Process.Kill(entireProcessTree: true); await daemon.Exited.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException or TimeoutException) { notes.Add(e.Message); }
            }
            if (!daemon.Process.HasExited || daemon.Process.ExitCode != 0) processOk = false;
            if (daemon.Process.HasExited) daemon.Process.WaitForExit(); // Flush redirected line callbacks.
        }
        var rulesOk = true;
        if (_rulesMayExist)
        {
            try
            {
                // A name can be reused after creation. Recheck fixed filter ownership before removal.
                await FirewallRecovery.RecoverAsync();
                _rulesMayExist = false;
            }
            catch (Exception e) when (e is IOException or TimeoutException or Win32Exception) { rulesOk = false; notes.Add(e.Message); }
        }
        var adapterOk = false;
        var driverOk = !_launchAttempted;
        try { adapterOk = await AdapterCountAsync() == 0; }
        catch (Exception e) when (e is IOException or JsonException or TimeoutException or Win32Exception) { notes.Add(e.Message); }
        if (_launchAttempted)
        {
            try
            {
                if (!RadioHost.Backend.UsesMt7925Driver) { await RadioHost.VerifyDeviceAsync(); driverOk = true; }
                else driverOk = RadioStatus.Read().IsStopped;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or Win32Exception or TimeoutException or JsonException or UnauthorizedAccessException) { notes.Add(e.Message); }
        }
        var marker = !_launchAttempted || radio is not null && radio.Signals.Stopped;
        var ready = !_launchAttempted || radio is not null && radio.Signals.Ready;
        var clean = RadioHost.Backend.StopConfirmed(processOk, ready, marker, driverOk, adapterOk, rulesOk);
        Faulted = !clean;
        if (_sessionFolder is not null)
        {
            try
            {
                File.WriteAllText(Path.Combine(_sessionFolder, "stop.json"), JsonSerializer.Serialize(new
                { utc = DateTime.UtcNow, backend = RadioHost.Backend.Id, clean, processOk, ready, marker, driverOk, adapterOk, rulesOk,
                    model = RadioHost.Backend.Name, hardwareQuiescenceReadback = RadioHost.Backend.UsesMt7925Driver, notes }, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { clean = false; Faulted = true; }
        }
        radio?.Dispose(); awdl?.Dispose();
        _radio = _awdl = null;
        _job?.Dispose(); _job = null;
        _launchAttempted = false;
        _verifiedOff = clean;
        return clean;
    }

    private static async Task<int> AdapterCountAsync()
    {
        var result = await SystemCommand.PowerShellAsync("@(Get-NetAdapter -IncludeHidden | Where-Object { $_.Name -eq 'awdl0' -or " +
            "[string]$_.InterfaceGuid -in @('{2BE941EA-A750-450A-BA41-FDD8DF0870B6}', '2be941ea-a750-450a-ba41-fdd8df0870b6') }).Count | ConvertTo-Json -Compress");
        return JsonSerializer.Deserialize<int>(result);
    }

    public void Dispose()
    {
        _starting?.Cancel();
        _job?.Dispose();
    }
}

// The marker may arrive before the caller starts waiting. Keep the observed
// state and subscribe under the same lock so transitions cannot be missed.
internal sealed class DaemonSignals(string readyMarker, bool observeChannel)
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private TaskCompletionSource? _changed;
    private volatile int _channel;
    private volatile bool _stopped;
    internal int Channel => _channel;
    internal bool Ready => _ready.Task.IsCompletedSuccessfully;
    internal bool Stopped => _stopped;

    internal void Record(string text)
    {
        if (observeChannel && !Ready &&
            text.Contains("no host interface, AWDL data will be dropped:", StringComparison.Ordinal))
            _ready.TrySetException(new IOException("无法建立 awdl0 接口，请检查 Wintun 和 IPv6"));
        if (observeChannel && text.Contains("auto channel confirmed ", StringComparison.Ordinal) &&
            DaemonProcess.ConfirmedChannel(text) is int next)
        {
            lock (_gate)
            {
                if (_channel != next)
                {
                    _channel = next;
                    _changed?.TrySetResult();
                    _changed = null;
                }
            }
        }
        if (!Ready && text.Contains(readyMarker, StringComparison.Ordinal)) _ready.TrySetResult();
        if (!_stopped && text.Contains(RadioHost.StopMarker, StringComparison.Ordinal)) _stopped = true;
    }

    internal Task WhenChannelChanges(int reported)
    {
        lock (_gate)
        {
            if (_channel != reported) return Task.CompletedTask;
            return (_changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    internal async Task WaitForReadyAsync(string name, Task exited, TimeSpan limit, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        try { await Task.WhenAny(_ready.Task, exited).WaitAsync(limit, cancellation); }
        catch (TimeoutException) { throw new TimeoutException(name + " 启动超时"); }
        cancellation.ThrowIfCancellationRequested();
        if (_ready.Task.IsFaulted) await _ready.Task;
        if (exited.IsCompleted || !Ready) throw new IOException(name + " 启动失败，请查看诊断日志");
    }
}

internal sealed class DaemonProcess : IDisposable
{
    private readonly object _gate = new();
    private readonly RollingLog _log;
    private bool _disposed;
    internal DaemonSignals Signals { get; }
    internal Task Exited { get; private set; } = null!;
    public string Name { get; }
    public Process Process { get; }
    private DaemonProcess(string name, Process process, RollingLog log)
    {
        Name = name; Process = process; _log = log;
        Signals = new(name == "awdl" ? "host interface awdl0, index " : RadioHost.Backend.ReadyMarker, name == "awdl");
    }

    internal static DaemonProcess Launch(string name, string executable, string[] arguments, string logs, SafeFileHandle job)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = false, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(executable),
        };
        if (RadioHost.Backend.IsMulti)
        {
            foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("NEKODROP_", StringComparison.OrdinalIgnoreCase)).ToArray())
                info.Environment.Remove(key);
            if (name == "radio")
            {
                info.Environment["NEKODROP_PIN_CHANNEL"] = RadioHost.Backend.Channel;
                info.RedirectStandardInput = RadioHost.Backend.Plan!.AcceptsQuit;
                if (info.RedirectStandardInput) info.StandardInputEncoding = Encoding.ASCII;
            }
        }
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        var process = new Process { StartInfo = info };
        var log = new RollingLog(Path.Combine(logs, name + ".log"), 2 * 1024 * 1024);
        var daemon = new DaemonProcess(name, process, log);
        process.OutputDataReceived += daemon.Record;
        process.ErrorDataReceived += daemon.Record;
        try
        {
            process.Start();
            if (!Native.AssignProcessToJobObject(job, process.Handle))
            {
                Native.Interrupt(process);
                if (!process.WaitForExit(25000)) process.Kill();
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法约束无线子进程生命周期");
            }
            process.BeginOutputReadLine(); process.BeginErrorReadLine();
            daemon.Exited = process.WaitForExitAsync();
            return daemon;
        }
        catch { daemon.Dispose(); throw; }
    }

    private void Record(object sender, DataReceivedEventArgs line)
    {
        if (line.Data is not { } text) return;
        lock (_gate)
        {
            if (_disposed) return;
            Signals.Record(text);
            _log.WriteLine(text);
        }
    }

    internal Task WaitForReadyAsync(TimeSpan limit, CancellationToken cancellation) =>
        Signals.WaitForReadyAsync(Name, Exited, limit, cancellation);

    internal static int? ConfirmedChannel(string line)
    {
        if (line.Length is < 30 or > 56) return null;
        var match = System.Text.RegularExpressions.Regex.Match(line,
            @"\A[0-9]{2}:[0-9]{2}:[0-9]{2} INFO\s*: auto channel confirmed (6|149)\z");
        return match.Success ? match.Groups[1].Value == "6" ? 6 : 149 : null;
    }

    public void Dispose() { lock (_gate) { _disposed = true; _log.Dispose(); } Process.Dispose(); }
}

internal static class SystemCommand
{
    internal static Task<string> PowerShellAsync(string script, Func<StreamReader, StreamWriter, Task>? exchange = null) => RunAsync(
        Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
        ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand",
         Convert.ToBase64String(Encoding.Unicode.GetBytes("$ErrorActionPreference='Stop';" + script))], TimeSpan.FromSeconds(35), exchange);

    internal static async Task<string> RunAsync(string executable, string[] arguments, TimeSpan timeout,
        Func<StreamReader, StreamWriter, Task>? exchange = null)
    {
        var info = new ProcessStartInfo(executable)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
          RedirectStandardInput = exchange is not null };
        if (exchange is not null) info.StandardInputEncoding = Encoding.ASCII;
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("无法启动系统工具");
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            if (exchange is not null)
            {
                using var input = process.StandardInput;
                await exchange(process.StandardOutput, input);
            }
            var output = process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(timeout);
            var result = await output;
            var error = await errors;
            if (process.ExitCode != 0) throw new IOException(error.Trim().Length > 0 ? error.Trim() : "系统工具执行失败：" + process.ExitCode);
            return result.Trim();
        }
        catch
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            throw;
        }
    }
}

internal readonly record struct RadioStatus(uint Result, uint Error, uint StopError, uint Ready,
    uint StartAttempted, uint Stopped, uint Published, uint Quiescent)
{
    internal bool IsFresh => Result == 0 && Error == 0 && StopError == 0 && Ready == 0 && StartAttempted == 0 && Stopped == 0 && Published == 0;
    internal bool IsStopped => Result == 0 && Error == 0 && StopError == 0 && Ready == 0 && Stopped == 1 && Quiescent == 1;
    internal static RadioStatus Read()
    {
        var guid = new Guid("3c9e8b97-7d9b-4db2-913d-da4279250001");
        var list = Native.SetupDiGetClassDevs(ref guid, null, IntPtr.Zero, 0x12);
        if (list == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        string? path = null;
        try
        {
            for (uint index = 0; index < 16; index++)
            {
                var entry = new Native.DeviceInterface { Size = Marshal.SizeOf<Native.DeviceInterface>() };
                if (!Native.SetupDiEnumDeviceInterfaces(list, IntPtr.Zero, ref guid, index, ref entry))
                {
                    if (Marshal.GetLastWin32Error() == 259) break;
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                Native.SetupDiGetDeviceInterfaceDetail(list, ref entry, IntPtr.Zero, 0, out var bytes, IntPtr.Zero);
                if (bytes < 8 || bytes > 65536) throw new IOException("网卡接口长度无效");
                var memory = Marshal.AllocHGlobal(checked((int)bytes));
                try
                {
                    Marshal.WriteInt32(memory, IntPtr.Size == 8 ? 8 : 6);
                    if (!Native.SetupDiGetDeviceInterfaceDetail(list, ref entry, memory, bytes, out _, IntPtr.Zero))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    if (path is not null) throw new IOException("存在多个实验网卡接口，未启动无线");
                    path = Marshal.PtrToStringUni(memory + 4);
                }
                finally { Marshal.FreeHGlobal(memory); }
            }
        }
        finally { Native.SetupDiDestroyDeviceInfoList(list); }
        if (path is null) throw new IOException("没有找到已安装的 MT7925 实验驱动");
        using var handle = Native.CreateFile(path, 0x80000000, 0, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var data = new byte[96];
        if (!Native.DeviceIoControl(handle, (0x22u << 16) | (1u << 14) | (0x806u << 2), IntPtr.Zero, 0,
            data, 96, out var returned, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
        uint At(int offset) => BitConverter.ToUInt32(data, offset * 4);
        if (returned != 96 || At(0) != 96 || At(1) != 1) throw new IOException("实验驱动状态格式不匹配");
        return new RadioStatus(At(2), At(3), At(4), At(5), At(6), At(7), At(9), At(10));
    }
}

internal static class Native
{
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder name, ref uint length);
    internal static string ProcessImage(int pid)
    {
        // Limited query works from the ordinary client to its elevated helper; MainModule needs stronger access.
        using var process = OpenProcess(0x1000, false, pid);
        var name = new StringBuilder(32768); uint length = 32768;
        if (process.IsInvalid || !QueryFullProcessImageName(process, 0, name, ref length))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法验证无线助手路径");
        return name.ToString();
    }
    [StructLayout(LayoutKind.Sequential)] internal struct DeviceInterface { public int Size; public Guid Guid; public int Flags; public UIntPtr Reserved; }
    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetClassDevsW", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr SetupDiGetClassDevs(ref Guid guid, string? enumerator, IntPtr window, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)] internal static extern bool SetupDiEnumDeviceInterfaces(IntPtr list, IntPtr device, ref Guid guid, uint index, ref DeviceInterface entry);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfaceDetailW", SetLastError = true)] internal static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr list, ref DeviceInterface entry, IntPtr detail, uint size, out uint needed, IntPtr device);
    [DllImport("setupapi.dll")] internal static extern bool SetupDiDestroyDeviceInfoList(IntPtr list);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, uint inputBytes, byte[] output, uint capacity, out uint length, IntPtr overlap);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool AttachConsole(int pid);
    [DllImport("kernel32.dll")] private static extern bool FreeConsole();
    [DllImport("kernel32.dll")] private static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GenerateConsoleCtrlEvent(uint ctrl, uint group);
    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateJobObject(IntPtr security, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits info, int length);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
    [StructLayout(LayoutKind.Sequential)] private struct BasicLimits { public long ProcessTime, JobTime; public uint Flags; public UIntPtr MinWorkingSet, MaxWorkingSet; public uint Active; public UIntPtr Affinity; public uint Priority, Scheduling; }
    [StructLayout(LayoutKind.Sequential)] private struct IoCounters { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
    [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimits { public BasicLimits Basic; public IoCounters Io; public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory; }
    internal static SafeFileHandle KillOnCloseJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = 0x2000 } };
        if (job.IsInvalid || !SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<ExtendedLimits>()))
        { job.Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error(), "无法创建无线进程监督组"); }
        return job;
    }
    internal static void Interrupt(Process process)
    {
        if (process.HasExited || !AttachConsole(process.Id)) return;
        SetConsoleCtrlHandler(IntPtr.Zero, true);
        GenerateConsoleCtrlEvent(0, 0);
        FreeConsole();
        Thread.Sleep(200);
        SetConsoleCtrlHandler(IntPtr.Zero, false);
    }
}
