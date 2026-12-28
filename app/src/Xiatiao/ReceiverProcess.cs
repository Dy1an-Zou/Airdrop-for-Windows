// SPDX-License-Identifier: MIT
// Certificate creation adapted from winawdl (c) 2026 Raphaël Richaud, MIT.
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Winawdl.Xiatiao;

internal sealed class ReceiverProcess : IDisposable
{
    private Process? _process;
    private volatile bool _stopping;
    private Task? _reader;
    private readonly object _write = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pendingSettings = new();
    public event Action<JsonElement>? Event;
    public event Action<string>? Failed;
    public static void EnsureIdentity(string keys)
    {
        Directory.CreateDirectory(keys);
        var cert = Path.Combine(keys, "certificate.self-signed.pem"); var key = Path.Combine(keys, "key.self-signed.pem");
        if (File.Exists(cert) && File.Exists(key))
        {
            using var existing = X509Certificate2.CreateFromPemFile(cert, key);
            if (existing.NotAfter > DateTime.Now.AddDays(1)) return;
        }
        using var pair = RSA.Create(2048);
        var request = new CertificateRequest("CN=AirDrop receiver", pair, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(365));
        File.WriteAllText(key, pair.ExportPkcs8PrivateKeyPem()); File.WriteAllText(cert, made.ExportCertificatePem());
    }
    public void Start(string name, string folder, string? dataRoot = null, bool loopback = false, int port = ReceiverPorts.Preferred, bool ask = false)
    {
        if (_process is not null) throw new InvalidOperationException("接收进程已启动");
        dataRoot ??= Store.Root; Directory.CreateDirectory(folder);
        var keys = Path.Combine(dataRoot, "keys"); EnsureIdentity(keys);
        var root = AppContext.BaseDirectory;
        var info = new ProcessStartInfo(Path.Combine(root, "python", "python.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
          StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = Path.Combine(root, "receiver") };
        foreach (var arg in new[] { "-B", "-u", Path.Combine(root, "receiver", "engine.py"), "--name=" + name, "--outdir=" + folder, "--keys", keys, "--iface", "awdl0", "--port", port.ToString() }) info.ArgumentList.Add(arg);
        info.ArgumentList.Add(ask ? "--ask-offers" : "--auto-accept-offers");
        if (loopback) info.ArgumentList.Add("--loopback");
        info.Environment["PYTHONUTF8"] = "1";
        _stopping = false;
        _process = Process.Start(info) ?? throw new IOException("无法启动接收服务");
        _reader = ReadAsync(_process, dataRoot);
    }
    private async Task ReadAsync(Process process, string dataRoot)
    {
        var errors = Task.Run(async () =>
        {
            using var log = new RollingLog(Path.Combine(dataRoot, "receiver.log"), 1_000_000,
                () => Event?.Invoke(JsonSerializer.SerializeToElement(new { @event = "log_unavailable" })));
            await DrainErrorsAsync(process.StandardError, log);
        });
        try
        {
            while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length > 1048576) throw new IOException("接收服务消息过大");
                using var doc = JsonDocument.Parse(line);
                var message = doc.RootElement.Clone();
                if (message.TryGetProperty("event", out var kind) && kind.GetString() == "settings" &&
                    message.TryGetProperty("id", out var id) && id.GetString() is { } key &&
                    _pendingSettings.TryRemove(key, out var reply))
                    reply.TrySetResult(message);
                else Event?.Invoke(message);
            }
            await process.WaitForExitAsync().ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            if (!_stopping) Failed?.Invoke("接收服务意外停止，请重新打开 AirDrop");
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException) { if (!_stopping) Failed?.Invoke(e.Message); }
        finally
        {
            foreach (var key in _pendingSettings.Keys)
                if (_pendingSettings.TryRemove(key, out var reply)) reply.TrySetException(new IOException("接收服务已停止"));
        }
    }
    internal static async Task DrainErrorsAsync(TextReader input, RollingLog log)
    {
        while (await input.ReadLineAsync() is { } line)
        {
            // Only the engine's structured records are safe to persist. Tracebacks may carry user paths.
            if (line.StartsWith("XAT ", StringComparison.Ordinal)) log.WriteLine(line[4..]);
        }
    }
    internal Task<JsonElement> ChangeAsync(string field, string value) => ChangeSettingAsync(field, value);
    internal Task<JsonElement> ChangeAskAsync(bool ask) => ChangeSettingAsync("ask", ask);
    private async Task<JsonElement> ChangeSettingAsync(string field, object value)
    {
        var key = Guid.NewGuid().ToString("N");
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingSettings[key] = reply;
        try
        {
            Send(new Dictionary<string,object> { ["do"] = "set", ["id"] = key, [field] = value });
            return await reply.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        finally { _pendingSettings.TryRemove(key, out _); }
    }
    public void Send(object command)
    {
        lock (_write)
        {
            if (_process is null || _process.HasExited) throw new IOException("接收服务已停止");
            _process.StandardInput.WriteLine(JsonSerializer.Serialize(command)); _process.StandardInput.Flush();
        }
    }
    public async Task StopAsync()
    {
        _stopping = true; var process = _process; if (process is null) return;
        try
        {
            if (!process.HasExited)
            {
                // A failed write or a closed control pipe does not prove that
                // the engine has released its listener. Always wait for exit.
                try { Send(new { @do = "quit" }); }
                catch (Exception error) when (error is IOException or InvalidOperationException) { }
                try { process.StandardInput.Close(); }
                catch (Exception error) when (error is IOException or InvalidOperationException) { }
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
            }
            if (_reader is not null) await _reader.ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            if (!process.HasExited) throw new IOException("接收服务未确认退出", e);
        }
        finally { process.Dispose(); _process = null; _reader = null; }
    }
    public void Dispose() { _stopping = true; try { _process?.StandardInput.Close(); } catch (IOException) { } }
}
