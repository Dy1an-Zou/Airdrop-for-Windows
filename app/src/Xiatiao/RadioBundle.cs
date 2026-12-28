// SPDX-License-Identifier: MIT
using System.IO;
using System.Text.Json;

namespace Winawdl.Xiatiao;

// Only the compiled device tables produce command lines. The UI, package and
// device display name cannot supply a binary, flags, firmware path or channel.
internal sealed record RadioPlan(string Model, string Executable, string[] Arguments,
    string Ready, string[] Firmware, int Channel = 6, string[]? AwdlExtra = null)
{
    internal string? Instance { get; init; }
    internal bool AcceptsQuit => Executable != "nekodrop-radio-rtl.exe";
    internal static async Task StopPairAsync(RadioPlan? plan, Func<Task> stopRadio, Func<Task> stopAwdl)
    {
        // MT7921/22 must finish their MCU reset with the AWDL pipe still connected.
        // RTL exits on pipe close. The original MT7925 and CE keep their ordering.
        if (plan?.Executable == "nekodrop-radio-mtk.exe")
        {
            await stopRadio();
            await stopAwdl();
        }
        else
        {
            await stopAwdl();
            await stopRadio();
        }
    }
    internal int ReadyTimeoutSeconds => Model is "RTL8811CU" or "RTL8821CU" ? 180 : 65;
    internal string[] LaunchArguments(string install, bool chinaIndoor)
    {
        var args = Arguments.Select(arg => arg switch
        {
            "@firmware" => Path.Combine(install, "runtime", "firmware"),
            "@instance" => Instance ?? throw new InvalidDataException("网卡实例尚未确认"),
            _ => arg
        }).ToArray();
        return chinaIndoor && Executable != "nekodrop-radio-rtl.exe" ? [.. args, "--country", "CN"] : args;
    }
}

internal static class RadioBundle
{
    internal const string Source = "nekodrop-v3.6.5";
    internal static readonly IReadOnlyDictionary<string, string> Pins = LoadPins();

    private static Dictionary<string, string> LoadPins()
    {
        using var stream = typeof(RadioBundle).Assembly.GetManifestResourceStream("Winawdl.Xiatiao.RadioBundle.json")
            ?? throw new InvalidDataException("缺少无线组件清单");
        using var bundle = JsonDocument.Parse(stream);
        var root = bundle.RootElement;
        if (root.GetProperty("version").GetString() != Source) throw new InvalidDataException("无线组件版本不一致");
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in root.GetProperty("files").EnumerateObject())
            result.Add("runtime/" + file.Name, file.Value.GetString()!);
        foreach (var file in root.GetProperty("firmware").EnumerateObject())
            result.Add("runtime/firmware/" + file.Name, file.Value.GetProperty("sha256").GetString()!);
        return result;
    }

    internal static void RequirePlan(RadioPlan plan)
    {
        if (!Pins.ContainsKey("runtime/" + plan.Executable) || string.IsNullOrWhiteSpace(plan.Ready) ||
            plan.Channel is not (6 or 149) ||
            plan.Firmware.Any(name => !Pins.ContainsKey("runtime/firmware/" + name)))
            throw new InvalidDataException("网卡所需的无线组件或固件不在固定清单内");
    }

    // Executed during local packaging and before installing a multi-card package.
    // Treat every file as data. This check does not access a device or start a daemon.
    internal static void CheckPackage(string root)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "runtime-manifest.json")));
        if (!RadioBackend.FromManifest(manifest.RootElement).IsMulti)
            throw new InvalidDataException("需要多网卡实验包");
        var members = manifest.RootElement.GetProperty("files");
        foreach (var pin in Pins)
        {
            var path = ProtectedFiles.MemberPath(root, pin.Key);
            if (!members.TryGetProperty(pin.Key, out var value) || value.GetString() != pin.Value ||
                !File.Exists(path) || ProtectedFiles.Hash(path) != pin.Value)
                throw new InvalidDataException("无线组件校验失败：" + pin.Key);
        }
        foreach (var name in Directory.EnumerateFiles(Path.Combine(root, "runtime"), "*", SearchOption.AllDirectories))
            if (!Pins.ContainsKey(Path.GetRelativePath(root, name).Replace('\\', '/')))
                throw new InvalidDataException("发现未登记的无线组件");
    }
}
