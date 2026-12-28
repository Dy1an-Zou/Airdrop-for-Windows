// SPDX-License-Identifier: MIT
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Winawdl.Xiatiao;

// Ask the shell for a still frame, never a player. Like Live Photo playback,
// path-based providers only see a local verified original held against replacement.
public static class GalleryVideo
{
    public static readonly DependencyProperty DurationProperty = DependencyProperty.RegisterAttached(
        "Duration", typeof(string), typeof(GalleryVideo), new PropertyMetadata(""));
    public static string GetDuration(DependencyObject source) => (string)source.GetValue(DurationProperty);

    internal static bool CanPreview(ReceivedItem row)
    {
        if (row.UnverifiedReceipt || string.IsNullOrEmpty(row.Identity)) return false;
        var extension = Path.GetExtension(row.FullPath.AsSpan());
        return extension.Equals(".mov", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".m4v", StringComparison.OrdinalIgnoreCase);
    }

    internal static ImageSource? Decode(string path, string? identity, int pixels)
    {
        try
        {
            using var file = FileIdentity.Open(LivePhotoSource.LocalPath(path), identity);
            Span<byte> prefix = stackalloc byte[12];
            if (file.Read(prefix) != prefix.Length || !prefix[4..8].SequenceEqual("ftyp"u8)) return null;
            var iid = typeof(IShellItemImageFactory).GUID;
            if (SHCreateItemFromParsingName(file.Name, 0, ref iid, out var factory) < 0) return null;
            nint bitmap = 0;
            try
            {
                const int thumbnailOnly = 0x8;
                if (factory.GetImage(new NativeSize { Width = pixels, Height = pixels }, thumbnailOnly, out bitmap) < 0 ||
                    bitmap == 0) return null;
                var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, 0, Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                if (source.IsFrozen) source = source.Clone();
                if (Duration(file.Name) is { } time) source.SetValue(DurationProperty, time);
                source.Freeze();
                return source;
            }
            finally
            {
                if (bitmap != 0) DeleteObject(bitmap);
                Marshal.ReleaseComObject(factory);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or
            NotSupportedException or COMException or FormatException or ArgumentException or OverflowException or
            System.Security.SecurityException or System.ComponentModel.Win32Exception or InvalidCastException)
        { return null; }
    }

    private static string? Duration(string path)
    {
        var iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreFromParsingName(path, 0, 0, ref iid, out var store) < 0) return null;
        var key = new PropertyKey { Format = new Guid("64440490-4C8B-11D1-8B70-080036B11A03"), Id = 3 };
        PropVariant value = default;
        try
        {
            // PKEY_Media_Duration is VT_UI8 in 100-nanosecond units.
            if (store.GetValue(ref key, out value) < 0 || value.Type != 21 || value.Ticks == 0) return null;
            var total = value.Ticks / (ulong)TimeSpan.TicksPerSecond;
            return total < 3600 ? $"{total / 60}:{total % 60:00}" : $"{total / 3600}:{total / 60 % 60:00}:{total % 60:00}";
        }
        finally { PropVariantClear(ref value); Marshal.ReleaseComObject(store); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize { public int Width, Height; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid Format; public uint Id; }
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] internal ushort Type;
        [FieldOffset(8)] internal ulong Ticks;
    }

    [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(NativeSize size, int flags, out nint bitmap);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint context, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory factory);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetPropertyStoreFromParsingName(string path, nint context, uint flags, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);
    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint bitmap);
}
