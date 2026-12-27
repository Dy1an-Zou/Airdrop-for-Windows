// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Winawdl.Xiatiao;

// Legacy receipts have no pairing information. Only trust the designated
// Apple identifier fields, never another UUID or a string found in media data.
internal static class LivePhotoMetadata
{
    internal static Guid? Read(Stream stream, string extension)
    {
        if (!stream.CanRead || !stream.CanSeek || string.IsNullOrEmpty(extension)) return null;
        try
        {
            long start = stream.Position;
            try
            {
                var reader = new Reader(stream);
                return extension.ToLowerInvariant() switch
                {
                    ".jpg" or ".jpeg" => reader.Jpeg(),
                    ".mov" => reader.Movie(),
                    ".heic" or ".heif" => reader.Heif(),
                    _ => null
                };
            }
            finally { stream.Position = start; }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or
            OverflowException or NotSupportedException or ObjectDisposedException or IndexOutOfRangeException)
        { return null; }
    }

    private static Guid? Identifier(ReadOnlySpan<byte> text)
    {
        if (text.Length == 37 && text[36] == 0) text = text[..36];
        return text.Length == 36 && Guid.TryParseExact(Encoding.ASCII.GetString(text), "D", out var id)
            && id != Guid.Empty ? id : null;
    }

    private static int U16(ReadOnlySpan<byte> b, bool little = false) =>
        little ? BinaryPrimitives.ReadUInt16LittleEndian(b) : BinaryPrimitives.ReadUInt16BigEndian(b);
    private static int U32(ReadOnlySpan<byte> b, bool little = false) =>
        checked((int)(little ? BinaryPrimitives.ReadUInt32LittleEndian(b) : BinaryPrimitives.ReadUInt32BigEndian(b)));

    private static (int Offset, int Count) Tag(ReadOnlySpan<byte> bytes, int at, bool little, int tag, int type)
    {
        int n = U16(bytes[at..], little);
        if (n > 512) throw new InvalidDataException();
        var tags = bytes.Slice(checked(at + 2), n * 12);
        (int Offset, int Count)? match = null;
        for (; !tags.IsEmpty; tags = tags[12..])
        {
            if (U16(tags, little) != tag) continue;
            if (match != null || U16(tags[2..], little) != type) throw new InvalidDataException();
            match = (U32(tags[8..], little), U32(tags[4..], little));
        }
        return match ?? default;
    }

    private static Guid? Exif(ReadOnlySpan<byte> tiff)
    {
        bool little = tiff.StartsWith("II"u8);
        if ((!little && !tiff.StartsWith("MM"u8)) || U16(tiff[2..], little) != 42) return null;
        var exif = Tag(tiff, U32(tiff[4..], little), little, 0x8769, 4);
        if (exif.Count != 1) return null;
        var maker = Tag(tiff, exif.Offset, little, 0x927C, 7);
        var note = tiff.Slice(maker.Offset, maker.Count);
        if (!note.StartsWith("Apple iOS\0\0\u0001"u8)) return null;
        // MakerNote offsets and byte order are relative to the Apple header.
        little = note[12..].StartsWith("II"u8);
        if (!little && !note[12..].StartsWith("MM"u8)) return null;
        var id = Tag(note, 14, little, 17, 2);
        return Identifier(note.Slice(id.Offset, id.Count));
    }

    private readonly record struct Part(long Start, long End)
    {
        internal Part Skip(int n) => new(checked(Start + n), End);
    }

    // Seek across mdat, thumbnails and other payloads. Budgets are per file,
    // including nested boxes, regardless of the declared sizes or counts.
    private sealed class Reader(Stream stream)
    {
        private int bytes = 512 * 1024, reads = 1024;
        private readonly Part file = new(0, stream.Length);

        private ReadOnlySpan<byte> Get(Part part, int? length = null)
        {
            int n = length ?? checked((int)(part.End - part.Start));
            if (--reads < 0 || n < 0 || n > bytes || part.Start < 0 || part.End > file.End ||
                n > part.End - part.Start) throw new InvalidDataException();
            bytes -= n;
            stream.Position = part.Start;
            var data = new byte[n];
            stream.ReadExactly(data);
            return data;
        }

        internal Guid? Jpeg()
        {
            if (U16(Get(file, 2)) != 0xFFD8) return null;
            var rest = file.Skip(2);
            for (int i = 0; i < 128; i++)
            {
                var header = Get(rest, 4);
                if (header[0] != 0xFF || header[1] is 0 or 0xDA or 0xD9) break;
                if (header[1] == 0xFF) { rest = rest.Skip(1); continue; }
                int n = U16(header[2..]);
                if (n < 2) return null;
                if (header[1] == 0xE1 && n >= 8 && Get(rest.Skip(4), 6).SequenceEqual("Exif\0\0"u8))
                    return Exif(Get(rest.Skip(10), n - 8));
                rest = rest.Skip(2 + n);
            }
            return null;
        }

        private Part Find(Part parent, ReadOnlySpan<byte> type) =>
            Find(parent, BinaryPrimitives.ReadUInt32BigEndian(type));

        private Part Find(Part parent, uint type)
        {
            Part? found = null;
            while (parent.Start < parent.End)
            {
                var header = Get(parent, 8);
                long size = BinaryPrimitives.ReadUInt32BigEndian(header);
                int prefix = size == 1 ? 16 : 8;
                if (size == 1) size = checked((long)BinaryPrimitives.ReadUInt64BigEndian(Get(parent.Skip(8), 8)));
                else if (size == 0) size = parent.End - parent.Start;
                if (size < prefix || size > parent.End - parent.Start) throw new InvalidDataException();
                long next = parent.Start + size;
                if (BinaryPrimitives.ReadUInt32BigEndian(header[4..]) == type)
                {
                    if (found != null) throw new InvalidDataException();
                    found = new(parent.Start + prefix, next);
                }
                parent = new(next, parent.End);
            }
            return found ?? default;
        }

        internal Guid? Movie()
        {
            var moov = Find(file, "moov"u8);
            var meta = Find(moov, "meta"u8);
            if (meta == default) meta = Find(Find(moov, "udta"u8), "meta"u8);
            if (meta == default) return null;
            // QuickTime omits the version/flags field present in ISO FullBox.
            if (U32(Get(meta, 4)) == 0) meta = meta.Skip(4);
            if (!Get(Find(meta, "hdlr"u8), 12)[8..].SequenceEqual("mdta"u8)) return null;
            var keys = Get(Find(meta, "keys"u8));
            int count = U32(keys[4..]);
            if (count > 512) return null;
            keys = keys[8..];
            uint index = 0;
            for (uint i = 1; i <= count; i++)
            {
                int n = U32(keys);
                if (n < 8) return null;
                if (keys[4..n].SequenceEqual("mdtacom.apple.quicktime.content.identifier"u8))
                {
                    if (index != 0) return null;
                    index = i;
                }
                keys = keys[n..];
            }
            if (index == 0) return null;
            var item = Find(Find(meta, "ilst"u8), index);
            var data = Get(Find(item, "data"u8));
            return U32(data) == 1 ? Identifier(data[8..]) : null;
        }

        internal Guid? Heif()
        {
            // Only an explicitly declared, single, contiguous Exif item in
            // this file is eligible. Ignore derived items and external data.
            var meta = Find(file, "meta"u8).Skip(4);
            var info = Get(Find(meta, "iinf"u8));
            var entries = info[(info[0] == 0 ? 6 : 8)..];
            int id = 0;
            for (int i = 0; !entries.IsEmpty; i++)
            {
                if (i >= 512) return null;
                int n = U32(entries);
                if (n < 12) return null;
                var entry = entries[4..n];
                entries = entries[n..];
                if (!entry.StartsWith("infe"u8) || entry[4] is not (2 or 3)) continue;
                int width = entry[4] == 2 ? 2 : 4;
                if (!entry[(10 + width)..].StartsWith("Exif"u8)) continue;
                if (id != 0) return null;
                id = width == 2 ? U16(entry[8..]) : U32(entry[8..]);
            }
            if (id == 0) return null;
            var locations = Get(Find(meta, "iloc"u8));
            int version = locations[0], offset = locations[4] >> 4, length = locations[4] & 15;
            int baseSize = locations[5] >> 4, indexSize = version == 0 ? 0 : locations[5] & 15;
            if (version > 2) return null;
            locations = locations[6..];
            int idSize = version == 2 ? 4 : 2;
            long items = Take(ref locations, idSize);
            if (items > 512) return null;
            for (int i = 0; i < items; i++)
            {
                long item = Take(ref locations, idSize);
                long method = version == 0 ? 0 : Take(ref locations, 2);
                long reference = Take(ref locations, 2), start = Take(ref locations, baseSize);
                int extents = (int)Take(ref locations, 2);
                if (item != id) { locations = locations[(extents * (indexSize + offset + length))..]; continue; }
                if (method != 0 || reference != 0 || extents != 1) return null;
                Take(ref locations, indexSize);
                start = checked(start + Take(ref locations, offset));
                var exif = Get(new Part(start, checked(start + Take(ref locations, length))));
                return Exif(exif[checked(4 + U32(exif))..]);
            }
            return null;
        }

        private static long Take(ref ReadOnlySpan<byte> data, int n)
        {
            long value = n switch
            {
                0 => 0, 2 => U16(data), 4 => BinaryPrimitives.ReadUInt32BigEndian(data),
                8 => checked((long)BinaryPrimitives.ReadUInt64BigEndian(data)),
                _ => throw new InvalidDataException()
            };
            data = data[n..];
            return value;
        }
    }
}
