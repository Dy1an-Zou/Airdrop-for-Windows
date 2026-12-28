// SPDX-License-Identifier: MIT
using System.IO;
using System.Text.Json;

namespace Winawdl.Xiatiao;

internal static class LivePhotos
{
    private static bool Still(ReceivedItem row) =>
        Path.GetExtension(row.FullPath).ToLowerInvariant() is ".jpg" or ".jpeg" or ".heic" or ".heif";
    private static bool Movie(ReceivedItem row) =>
        Path.GetExtension(row.FullPath).Equals(".mov", StringComparison.OrdinalIgnoreCase);

    internal static IEnumerable<ReceivedItem> Expand(IEnumerable<ReceivedItem> rows, bool stillOnly = false)
    {
        foreach (var row in rows)
        {
            yield return row;
            if (!stillOnly && row.LiveVideo is { } video) yield return video;
        }
    }

    // An old shelf has no bundle identifiers. Use same-name siblings only as
    // candidates, never as proof. Do not grant trust to unstamped legacy files.
    private static bool Matches(ReceivedItem still, ReceivedItem video, bool bundle)
    {
        if (string.IsNullOrEmpty(still.Identity) || string.IsNullOrEmpty(video.Identity) ||
            !string.Equals(Path.GetDirectoryName(still.FullPath), Path.GetDirectoryName(video.FullPath),
                StringComparison.OrdinalIgnoreCase) || !Local(still.FullPath) || !Local(video.FullPath)) return false;
        try
        {
            using var photo = FileIdentity.Open(still.FullPath, still.Identity);
            using var movie = FileIdentity.Open(video.FullPath, video.Identity);
            var a = LivePhotoMetadata.Read(photo, Path.GetExtension(photo.Name));
            var b = LivePhotoMetadata.Read(movie, ".mov");
            return a.HasValue && b.HasValue ? a != Guid.Empty && a == b : bundle;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException) { return false; }
    }

    private static bool Local(string path)
    {
        try { return Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal) &&
            new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Fixed; }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return false; }
    }

    // The engine reports only the two names that actually belonged to one .pvt
    // in this archive. Never construct a new path from this untrusted hint.
    internal static List<ReceivedItem> Group(IReadOnlyList<ReceivedItem> rows, JsonElement? live = null)
    {
        var paired = new HashSet<ReceivedItem>();
        var videos = new HashSet<ReceivedItem>();
        void Pair(ReceivedItem still, ReceivedItem movie, bool bundle)
        {
            if (still.BatchId != movie.BatchId || paired.Contains(still) || paired.Contains(movie) || !Still(still) || !Movie(movie) ||
                !Matches(still, movie, bundle)) return;
            if (bundle && still.LiveGroup == null) still.LiveGroup = movie.LiveGroup = Guid.NewGuid().ToString("N");
            still.LiveVideo = movie;
            paired.Add(still); paired.Add(movie); videos.Add(movie);
        }
        if (live is { ValueKind: JsonValueKind.Array } pairs)
        {
            var names = rows.ToLookup(item => item.FileName, StringComparer.OrdinalIgnoreCase);
            var candidates = new List<(ReceivedItem Still, ReceivedItem Movie)>();
            var counts = new Dictionary<ReceivedItem, int>();
            foreach (var pair in pairs.EnumerateArray())
            {
                if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() != 2 ||
                    pair[0].ValueKind != JsonValueKind.String || pair[1].ValueKind != JsonValueKind.String) continue;
                var pictures = names[pair[0].GetString()!];
                var movies = names[pair[1].GetString()!];
                if (pictures.Count() != 1 || movies.Count() != 1) continue;
                var first = pictures.First(); var second = movies.First();
                counts[first] = counts.GetValueOrDefault(first) + 1;
                counts[second] = counts.GetValueOrDefault(second) + 1;
                candidates.Add((first, second));
            }
            foreach (var (a, b) in candidates)
                if (counts[a] == 1 && counts[b] == 1) Pair(a, b, true);
        }
        else
        {
            foreach (var group in rows.Where(r => Guid.TryParseExact(r.LiveGroup, "N", out _)).GroupBy(r => r.LiveGroup))
            {
                var siblings = group.ToArray();
                if (siblings.Length != 2) continue;
                if (Still(siblings[0])) Pair(siblings[0], siblings[1], true);
                else Pair(siblings[1], siblings[0], true);
            }
        }
        foreach (var group in rows.Where(r => r.LiveGroup == null && (Movie(r) || Still(r)))
            .GroupBy(r => Path.ChangeExtension(r.FullPath, null), StringComparer.OrdinalIgnoreCase))
        {
            var siblings = group.ToArray();
            if (siblings.Length != 2) continue;
            if (Still(siblings[0])) Pair(siblings[0], siblings[1], false);
            else Pair(siblings[1], siblings[0], false);
        }
        return rows.Where(r => !videos.Contains(r)).ToList();
    }
}
