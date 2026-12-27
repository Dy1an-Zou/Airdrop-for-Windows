// SPDX-License-Identifier: MIT
using System.IO;
using System.Text;

namespace Winawdl.Xiatiao;

// Callers serialize writes. A full or unavailable log must never stop a pipe reader.
internal sealed class RollingLog(string path, long segmentBytes, Action? unavailable = null) : IDisposable
{
    private FileStream? _stream;
    private long _retryAt;
    private bool _warned;

    public void WriteLine(string line)
    {
        if (Environment.TickCount64 < _retryAt) return;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\r\n");
            if (bytes.Length > segmentBytes) return;
            _stream ??= Open();
            if (_stream.Length + bytes.Length > segmentBytes)
            {
                Close();
                File.Move(path, path + ".previous", true);
                _stream = Open();
            }
            _stream.Write(bytes);
            _stream.Flush();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Close();
            _retryAt = Environment.TickCount64 + 30000;
            if (!_warned) { _warned = true; unavailable?.Invoke(); }
        }
    }

    private FileStream Open() => new(path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete);
    private void Close()
    {
        try { _stream?.Dispose(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        _stream = null;
    }
    public void Dispose() => Close();
}
