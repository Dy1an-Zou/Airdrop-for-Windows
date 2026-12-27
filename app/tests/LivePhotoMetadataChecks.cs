// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.IO;
using System.Text;
using Winawdl.Xiatiao;

internal static class LivePhotoMetadataChecks
{
    private static byte[] Big(uint number)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, number);
        return bytes;
    }

    private static byte[] Box(string type, byte[] payload) =>
        [.. Big((uint)payload.Length + 8), .. Encoding.ASCII.GetBytes(type), .. payload];

    internal static int Run()
    {
        int checks = 0;
        void Check(byte[] bytes, string suffix, Guid? expected, string condition)
        {
            using var stream = new MemoryStream(bytes) { Position = 1 };
            if (LivePhotoMetadata.Read(stream, suffix) != expected || stream.Position != 1)
                throw new InvalidDataException("Live Photo metadata: " + condition);
            checks++;
        }

        var id = Guid.NewGuid();
        var ascii = Encoding.ASCII.GetBytes(id.ToString("D"));
        var other = Encoding.ASCII.GetBytes(Guid.NewGuid().ToString("D"));
        byte[] Tiff(int tag = 17) =>
        [
            .. "MM"u8, 0,42, .. Big(8),
            0,1, 0x87,0x69, 0,4, .. Big(1), .. Big(26), .. Big(0),
            0,1, 0x92,0x7c, 0,7, .. Big(69), .. Big(44), .. Big(0),
            .. "Apple iOS\0\0\u0001MM"u8, 0,1, 0,(byte)tag, 0,2, .. Big(37), .. Big(32), .. Big(0),
            .. ascii, 0
        ];
        static byte[] Jpeg(byte[] tiff) =>
            [0xff,0xd8, 0xff,0xe1, 0, (byte)(tiff.Length + 8), .. "Exif\0\0"u8, .. tiff, 0xff,0xd9];
        byte[] Heif(uint method = 0)
        {
            var ftyp = Box("ftyp", "heic\0\0\0\0heic"u8.ToArray());
            byte[] exif = [.. Big(6), .. "Exif\0\0"u8, .. Tiff()];
            var item = Box("infe", [2,0,0,0, 0,3, 0,0, .. "Exif\0"u8]);
            var info = Box("iinf", [.. Big(0), 0,1, .. item]);
            var loc = Box("iloc", [1,0,0,0, 0x44,0, 0,1, 0,3, 0,(byte)method, 0,0, 0,1,
                .. Big((uint)ftyp.Length + 8), .. Big((uint)exif.Length)]);
            return [.. ftyp, .. Box("mdat", exif), .. Box("meta", [.. Big(0), .. info, .. loc])];
        }
        byte[] Movie(string key, bool iso = false, uint type = 1)
        {
            var handler = Box("hdlr", [.. Big(0), .. Big(0), .. "mdta"u8]);
            var keys = Box("keys", [.. Big(0), .. Big(2), .. Box("mdta", "other"u8.ToArray()),
                .. Box("mdta", Encoding.ASCII.GetBytes(key))]);
            var list = Box("ilst", [.. Box("\0\0\0\u0001", Box("data", [.. Big(1), .. Big(0), .. other])),
                .. Box("\0\0\0\u0002", Box("data", [.. Big(type), .. Big(0), .. ascii]))]);
            var meta = Box("meta", [.. (iso ? Big(0) : Array.Empty<byte>()), .. handler, .. keys, .. list]);
            return [.. Box("mdat", other), .. Box("moov", iso ? Box("udta", meta) : meta)];
        }

        const string key = "com.apple.quicktime.content.identifier";
        var jpeg = Jpeg(Tiff());
        var movie = Movie(key);
        Check(jpeg, ".JpEg", id, "Apple MakerNote tag 17");
        Check(movie, ".MOV", id, "one-based keys index, skip unrelated UUID");
        Check(Movie(key, true), ".mov", id, "ISO meta under udta");
        Check(Heif(), ".heic", id, "Exif item with TIFF offset");
        Check(Heif(1), ".heif", null, "non-file HEIF extents rejected");
        Check(Jpeg(Tiff(18)), ".jpg", null, "unrelated Apple tag");
        Check(Movie(key + "2"), ".mov", null, "other mdta key");
        Check(Movie(key, type: 21), ".mov", null, "non-text value");
        Check(Box("mdat", movie), ".mov", null, "nested movie in media bytes");
        Check(jpeg, ".mov", null, "mismatched container");
        Check(movie[..^1], ".mov", null, "truncated movie");
        Check(jpeg[..^4], ".jpg", null, "truncated photo");
        Check([.. Big(1), .. "moov"u8, .. Big(uint.MaxValue), .. Big(uint.MaxValue)], ".mov", null, "size overflow");
        var invalid = Tiff();
        Big(uint.MaxValue).CopyTo(invalid, 44 + 24);
        Check(Jpeg(invalid), ".jpg", null, "offset overflow");
        Check([.. Enumerable.Repeat(Box("free", []), 1025).SelectMany(x => x), .. movie], ".mov", null,
            "bounded header reads");
        return checks;
    }
}
