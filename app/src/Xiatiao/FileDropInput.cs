// SPDX-License-Identifier: MIT
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace Winawdl.Xiatiao;

/// <summary>Explorer-compatible file drops share the file picker's validation.</summary>
internal static class FileDropInput
{
    internal static void Attach(Window window, SenderController sender)
    {
        window.AllowDrop = true;
        window.PreviewDragEnter += (_, e) => Over(sender, e, false);
        window.PreviewDragOver += (_, e) => Over(sender, e, false);
        window.PreviewDrop += (_, e) =>
        {
            if (!ContainsFiles(e.Data)) return;
            e.Handled = true;
            e.Effects = Receive(sender, e.Data, e.AllowedEffects);
        };
    }

    internal static bool Over(SenderController sender, DragEventArgs e, bool mainWindow)
    {
        if (!ContainsFiles(e.Data)) return false;
        e.Handled = true;
        var accepted = Accepts(sender, e.Data, e.AllowedEffects, mainWindow);
        e.Effects = accepted ? DragDropEffects.Copy : DragDropEffects.None;
        return accepted;
    }

    internal static DragDropEffects Receive(SenderController sender, IDataObject data, DragDropEffects allowed,
        Action? showSender = null, ApplePeer? directTarget = null)
    {
        if (!Accepts(sender, data, allowed, showSender is not null || directTarget is not null)) return DragDropEffects.None;
        if (directTarget is not null && (!sender.IsReady || !sender.Peers.Contains(directTarget))) return DragDropEffects.None;
        string[] paths;
        try
        {
            if (data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files) return DragDropEffects.None;
            paths = files;
        }
        catch (Exception error) when (MalformedData(error)) { return DragDropEffects.None; }

        // An open editor accepts additional files. Starting a new session from the
        // main window must never pull in files left over from a previous transfer.
        var accepted = sender.TryAddFiles(paths, replace: showSender is not null || directTarget is not null || sender.Target is not null);
        showSender?.Invoke();  // Show validation feedback here as well.
        if (!accepted) return DragDropEffects.None;
        if (directTarget is not null && !sender.SendTo(directTarget)) return DragDropEffects.None;
        return DragDropEffects.Copy;
    }

    internal static bool Accepts(SenderController sender, IDataObject data, DragDropEffects allowed, bool mainWindow)
    {
        if (!sender.CanEditFiles || (allowed & DragDropEffects.Copy) == 0) return false;
        try
        {
            // Dragging across our own received shelf must not send or reopen the editor.
            return data.GetDataPresent(DataFormats.FileDrop) &&
                !(mainWindow && data.GetDataPresent(ReceivedFileDrag.SourceFormat));
        }
        catch (Exception error) when (MalformedData(error)) { return false; }
    }

    internal static bool ContainsFiles(IDataObject data)
    {
        try { return data.GetDataPresent(DataFormats.FileDrop); }
        catch (Exception error) when (MalformedData(error)) { return false; }
    }

    private static bool MalformedData(Exception error) =>
        error is COMException or IOException or ArgumentException or InvalidOperationException or NotSupportedException;
}
