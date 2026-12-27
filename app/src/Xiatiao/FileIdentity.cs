// SPDX-License-Identifier: MIT
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Winawdl.Xiatiao;

// Shared with sender.py. File index identifies a replacement, change time also
// detects edits that leave length and last-write time unchanged.
internal static class FileIdentity
{
    internal const long MaxSendBytes = (1L << 33) - 1;
    internal const string Changed = "文件已变更。请重新选择要发送的文件，或右键重新确认接收记录。";
    internal const string Unverified = "旧记录尚未核实。请在文件列表中右键选择“重新确认文件”。";
    internal const string TooLarge = "单个文件必须小于 8 GiB。请移除超限文件。";

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoNative
    {
        internal uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        internal long Created, Accessed, Written, Changed;
        internal uint Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out BasicInfo info, uint bytes);

    internal static string Read(FileStream stream)
    {
        if (!GetFileInformationByHandle(stream.SafeFileHandle, out var f) ||
            !GetFileInformationByHandleEx(stream.SafeFileHandle, 0, out var basic, (uint)Marshal.SizeOf<BasicInfo>()) ||
            (f.IndexHigh | f.IndexLow) == 0 || (f.Attributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("无法核实文件身份，请选择本机普通文件。");
        return $"{f.Volume:x8}:{f.IndexHigh:x8}{f.IndexLow:x8}:{basic.Created:x16}:{basic.Written:x16}:{basic.Changed:x16}:{stream.Length:x16}";
    }

    internal static FileStream Open(string path, string? expected, bool capture = false, bool allowDelete = false)
    {
        var full = ReceivedFileActions.RegularFile(path);
        if (!capture && string.IsNullOrEmpty(expected)) throw new IOException(Unverified);
        var stream = new FileStream(full, FileMode.Open, FileAccess.Read,
            allowDelete ? FileShare.Read | FileShare.Delete : FileShare.Read);
        try
        {
            if (!capture && !string.Equals(Read(stream), expected, StringComparison.Ordinal)) throw new IOException(Changed);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    internal static string VerifiedPath(ReceivedItem item)
    {
        using var file = Open(item.FullPath, item.Identity);
        return file.Name;
    }

    internal static ReceivedItem Capture(string path, DateTimeOffset receivedAt)
    {
        using var file = Open(path, null, capture: true);
        return new ReceivedItem { FullPath = file.Name, Bytes = file.Length, ReceivedAt = receivedAt, Identity = Read(file) };
    }
}
