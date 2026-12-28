// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace Winawdl.Xiatiao;

// Explorer can start us cold or hand files to the already running tray.
// This protocol carries only paths. A handoff never includes a recipient or
// authorizes sending, launching a file, changing settings, or stopping the app.
internal sealed class ExplorerInbox : IDisposable
{
    private const int Limit = 128 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _reader;
    internal static string SessionName(string sid) =>
        $"XiatiaoAirDrop.Files.{sid}.{Process.GetCurrentProcess().SessionId}";

    internal static void RefreshClassicTitle()
    {
        // The modern command reads settings.json itself. The classic fallback
        // uses a static label. Only update an existing verb that we own.
        try
        {
            using var verb = Registry.CurrentUser.OpenSubKey(@"Software\Classes\*\shell\XiatiaoAirDrop.Send", true);
            var root = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            if (verb is null || verb.GetValue("") is not ("隔空投送" or "AirDrop") ||
                !string.Equals(verb.GetValue("XiatiaoOwner") as string, root, StringComparison.OrdinalIgnoreCase)) return;
            using var command = verb.OpenSubKey("command");
            if (!string.Equals(command?.GetValue("") as string, $"\"{root}\\XiatiaoAirDrop.exe\" --send-files \"%1\"",
                               StringComparison.OrdinalIgnoreCase)) return;
            var title = L.IsEnglish ? "AirDrop" : "隔空投送";
            if (verb.GetValue("") as string != title) verb.SetValue("", title);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { Trace.TraceWarning("Explorer menu language: {0}", e.Message); }
    }

    internal static bool Valid(string[] paths)
    {
        if (paths.Length is < 1 or > 256) return false;
        int count = 0;
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 32760 ||
                path.IndexOfAny(['\0', '\r', '\n', '"']) >= 0 || !Path.IsPathFullyQualified(path) ||
                path.StartsWith(@"\\.\", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(@"\\?\GLOBALROOT", StringComparison.OrdinalIgnoreCase) ||
                (count += path.Length + 1) > 32767) return false;
        }
        return true;
    }

    internal ExplorerInbox(string name, Func<string[], Task<bool>> receive) =>
        _reader = Task.Run(() => ListenAsync(name, receive, _stop.Token));

    internal static async Task<bool> ForwardAsync(string name, string[] files)
    {
        if (!Valid(files)) return false;
        try
        {
            var bytes = Utf8.GetBytes(string.Join('\0', files));
            if (bytes.Length > Limit) return false;
            using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            await client.ConnectAsync(timer.Token).ConfigureAwait(false);
            var header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
            await client.WriteAsync(header, timer.Token).ConfigureAwait(false);
            await client.WriteAsync(bytes, timer.Token).ConfigureAwait(false);
            await client.ReadExactlyAsync(header.AsMemory(0, 1), timer.Token).ConfigureAwait(false);
            return header[0] == 1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException or
            OperationCanceledException or ArgumentException or InvalidOperationException) { return false; }
    }

    private static async Task ListenAsync(string name, Func<string[], Task<bool>> receive, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(stop).ConfigureAwait(false);
                using var timer = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timer.CancelAfter(TimeSpan.FromSeconds(10));
                var header = new byte[4];
                await server.ReadExactlyAsync(header, timer.Token).ConfigureAwait(false);
                var size = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (size is < 1 or > Limit) continue;
                var payload = new byte[size];
                await server.ReadExactlyAsync(payload, timer.Token).ConfigureAwait(false);
                var files = Utf8.GetString(payload).Split('\0');
                bool accepted = Valid(files) && await receive(files).WaitAsync(timer.Token).ConfigureAwait(false);
                await server.WriteAsync(new byte[] { (byte)(accepted ? 1 : 0) }, timer.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                if (!stop.IsCancellationRequested) await Task.Delay(100).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _ = _reader.ContinueWith(task => { _ = task.Exception; _stop.Dispose(); }, TaskScheduler.Default);
    }
}
