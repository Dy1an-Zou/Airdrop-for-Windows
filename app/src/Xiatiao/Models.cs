// SPDX-License-Identifier: MIT
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Winawdl.Xiatiao;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Changed([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new(property));
}
public sealed class ActionCommand(Action<object?> action) : ICommand
{
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => action(parameter);
}
public sealed class ReceivedItem : Observable
{
    public string FullPath { get; set; } = "";
    public long Bytes { get; set; }
    public string? Identity { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    // History stays flat, including each original's own identity and byte count.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? LiveGroup { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SenderName { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BatchId { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public ReceivedItem? LiveVideo { get; internal set; }
    [System.Text.Json.Serialization.JsonIgnore] public bool IsLivePhoto => LiveVideo != null;
    [System.Text.Json.Serialization.JsonIgnore] public string FileName => Path.GetFileName(FullPath);
    [System.Text.Json.Serialization.JsonIgnore] public string SizeText
    {
        get
        {
            var size = (double)Bytes + (LiveVideo?.Bytes ?? 0);
            return size >= 1048576 ? $"{size / 1048576d:0.#} MB" : $"{size / 1024d:0.#} KB";
        }
    }
    [System.Text.Json.Serialization.JsonIgnore] public string TimeText => GalleryHeaders.Timestamp(ReceivedAt);
    [System.Text.Json.Serialization.JsonIgnore] public bool Exists => File.Exists(FullPath) && (LiveVideo == null || File.Exists(LiveVideo.FullPath));
    [System.Text.Json.Serialization.JsonIgnore] public string Kind => Path.GetExtension(FullPath).TrimStart('.').ToUpperInvariant() is { Length: > 0 } ext ? ext : L.T("文件");
    [System.Text.Json.Serialization.JsonIgnore] public ImageSource? Thumbnail { get; private set; }
    internal void RefreshLanguage() { Changed(nameof(TimeText)); Changed(nameof(Kind)); }
    private bool? _available;
    // Three visuals use this property. File operations still verify the files directly.
    [System.Text.Json.Serialization.JsonIgnore] public bool Available => _available ??= Exists;
    internal void RefreshAvailability()
    {
        var current = Exists;
        if (current == _available) return;
        _available = current;
        Changed(nameof(Available)); Changed(nameof(Exists));
    }
    internal bool UnverifiedReceipt { get; init; }
    internal bool CanPreview => !UnverifiedReceipt && Path.GetExtension(FullPath).ToLowerInvariant() is
        ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".webp" or ".tif" or ".heic" or ".heif";
    internal static BitmapImage? Decode(string path, string? identity, int pixelWidth = 320)
    {
        try
        {
            using var source = FileIdentity.Open(path, identity, capture: string.IsNullOrEmpty(identity), allowDelete: true);
            var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = pixelWidth; image.StreamSource = source; image.EndInit(); image.Freeze(); return image;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or
            System.Runtime.InteropServices.COMException or InvalidOperationException or FormatException or OverflowException or
            InvalidDataException or BadImageFormatException or NotImplementedException or System.Security.SecurityException) { return null; }
    }
    internal void SetThumbnail(ImageSource? image)
    {
        if (ReferenceEquals(Thumbnail, image)) return;
        Thumbnail = image; Changed(nameof(Thumbnail));
    }
    public void LoadThumbnail() { if (CanPreview) SetThumbnail(Decode(FullPath, Identity)); }
}
public sealed partial class TransferItem : Observable
{
    public string Id { get; init; } = "";
    private string _sender = "", _description = "", _progressText = "等待发送端传输…";
    public string Sender { get => _sender.Length == 0 ? L.T("附近设备") : _sender; init => _sender = value; }
    public int? FileCount { get; init; }
    public string Description { get => LinkCount > 0 ? LinkDescription : FileCount is int count ? L.F("{0} 个文件", count) : _description.Length == 0 ? L.T("文件") : _description; init => _description = value; }
    internal string SourceDescription => FileCount is int count ? $"{count} 个文件" : _description;
    public double Progress { get; private set; }
    public string ProgressText => L.T(_progressText);
    public bool IsTransferring { get; private set; }
    public void Update(string text, bool transferring = false, double progress = 0)
    {
        progress = Math.Clamp(progress, 0, 100);
        bool label = text != _progressText, state = IsTransferring != transferring, value = Progress != progress;
        (_progressText, IsTransferring, Progress) = (text, transferring, progress);
        if (label) Changed(nameof(ProgressText));
        if (state) Changed(nameof(IsTransferring));
        if (value) Changed(nameof(Progress));
    }
    internal void RefreshLanguage() { Changed(nameof(Sender)); Changed(nameof(Description)); Changed(nameof(ProgressText)); }
}
internal sealed class Preferences
{
    public string Name { get; set; } = "Airdrop for Windows";
    public string Folder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Airdrop for Windows");
    public bool Enabled { get; set; } = true;
    public bool AskBeforeReceiving { get; set; } = true;
    public bool AutoStart { get; set; } = true;
    public string Language { get; set; } = "zh-CN";
    [System.Text.Json.Serialization.JsonConverter(typeof(AppThemeConverter))]
    public AppTheme Theme { get; set; } = AppTheme.System;
}

// Ignore an unfamiliar cosmetic preference without discarding the rest of the profile.
internal sealed class AppThemeConverter : System.Text.Json.Serialization.JsonConverter<AppTheme>
{
    public override AppTheme Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return reader.GetString() switch { "light" => AppTheme.Light, "dark" => AppTheme.Dark, _ => AppTheme.System };
        reader.Skip();
        return AppTheme.System;
    }

    public override void Write(Utf8JsonWriter writer, AppTheme value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value switch { AppTheme.Light => "light", AppTheme.Dark => "dark", _ => "system" });
}

internal static class Store
{
    public static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XiatiaoAirDrop");
    internal static bool ValidName(string? value) =>
        !string.IsNullOrWhiteSpace(value) && System.Text.Encoding.UTF8.GetByteCount(value) <= 63 &&
        value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        !value.Any(c => char.IsControl(c) || c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069' or >= '\u200b' and <= '\u200f' or '\ufeff');

    internal static Preferences LoadPreferences(string root, out bool damaged) => LoadPreferences(root, out damaged, out _);

    internal static Preferences LoadPreferences(string root, out bool damaged, out bool firstRun)
    {
        firstRun = false;
        damaged = false;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "settings.json")));
            var json = document.RootElement;
            if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("Enabled", out var enabled) ||
                enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !json.TryGetProperty("Name", out _) || !json.TryGetProperty("Folder", out _))
                throw new JsonException();
            var value = json.Deserialize<Preferences>();
            if (value is null || !ValidName(value.Name) || string.IsNullOrEmpty(value.Folder) ||
                !Path.IsPathFullyQualified(value.Folder) || value.Folder.Contains('\0')) throw new JsonException();
            // Older versions always accepted offers when enabled. A fresh profile
            // starts in Ask, and a disabled profile never starts a receiver.
            if (!json.TryGetProperty(nameof(Preferences.AskBeforeReceiving), out _))
                value.AskBeforeReceiving = !value.Enabled;
            return value;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // A missing setting is a first run only when there is no prior profile.
            if (!new[] { "history.json", "history.recovery.json", "settings.json.unreadable", "settings.json.tmp",
                "runtime-state.json", "receiver.log", "keys" }.Any(entry => Path.Exists(Path.Combine(root, entry))))
            {
                firstRun = true;
                return new Preferences();
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or ArgumentException) { }
        damaged = true;
        return new Preferences { Enabled = false };
    }

    internal readonly record struct HistoryTarget(string Path, bool AwaitingOriginal = false)
    {
        internal void Save(ReceivedItem[] rows)
        {
            if (string.IsNullOrEmpty(Path)) throw new IOException("接收记录和恢复副本均不可读。原件已保留，暂时无法保存新记录。");
            if (AwaitingOriginal) Write(Path, new { Pending = rows });
            else Write(Path, rows);
        }
    }

    private sealed record HistoryRead(List<ReceivedItem> Rows, bool Damaged = false,
        bool Unavailable = false, bool Pending = false, bool Missing = false);

    private static HistoryRead ReadRows(string path, bool recovery = false)
    {
        var rows = new List<ReceivedItem>();
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var array = document.RootElement;
            var pending = recovery && array.ValueKind == JsonValueKind.Object;
            if (pending) array = array.GetProperty("Pending");
            if (array.ValueKind != JsonValueKind.Array) throw new JsonException();
            var damaged = false;
            foreach (var row in array.EnumerateArray())
            {
                try
                {
                    var item = row.Deserialize<ReceivedItem>();
                    if (item is null || string.IsNullOrWhiteSpace(item.FullPath) || item.FullPath.Contains('\0') ||
                        !Path.IsPathFullyQualified(item.FullPath) || item.Bytes < 0)
                    { damaged = true; continue; }
                    rows.Add(item);
                }
                catch (Exception error) when (error is JsonException or ArgumentException) { damaged = true; }
            }
            return new(rows, Damaged: damaged, Pending: pending);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        { return new(rows, Missing: true); }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or KeyNotFoundException)
        { return new(rows, Damaged: true, Unavailable: true); }
    }

    internal static List<ReceivedItem> LoadHistory(string root, out HistoryTarget target, out bool damaged)
    {
        var original = Path.Combine(root, "history.json");
        var recovery = Path.Combine(root, "history.recovery.json");
        var source = ReadRows(original);
        var saved = ReadRows(recovery, recovery: true);
        damaged = source.Damaged || !saved.Missing;
        if (!damaged) { target = new(original); return source.Rows; }
        // A pending list only contains receipts made while the original could not
        // be read. Once readable again, merge it before saving a full snapshot.
        if (saved.Damaged)
        {
            target = new("");
            return saved.Rows.Concat(source.Rows).DistinctBy(row => (row.FullPath, row.ReceivedAt)).ToList();
        }
        if (saved.Missing || saved.Pending)
        {
            target = new(recovery, source.Unavailable || source.Missing);
            saved.Rows.AddRange(source.Rows);
            return saved.Rows;
        }
        target = new(recovery);
        return saved.Rows;
    }

    public static T Read<T>(string path, T fallback)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) ?? fallback : fallback; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return fallback; }
    }
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    public static void Write<T>(string path, T data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp"; File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(data, WriteOptions));
        File.Move(temp, path, true);
    }
    public static string ReceivedPath(string folder, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || Path.IsPathRooted(name)) throw new IOException("接收端返回了无效文件名");
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var result = Path.GetFullPath(Path.Combine(root, name));
        if (!result.StartsWith(root, StringComparison.OrdinalIgnoreCase) || name.Contains(':')) throw new IOException("接收文件路径越界");
        for (var part = new FileInfo(result) as FileSystemInfo; part is not null; part = part is FileInfo file ? file.Directory : ((DirectoryInfo)part).Parent)
        {
            if (part.Exists && part.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("接收路径不能经过符号链接");
            if (part.FullName.TrimEnd('\\').Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) break;
        }
        return result;
    }
}
