// SPDX-License-Identifier: MIT
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Winawdl.Xiatiao;

/// <summary>Release-pinned radio profiles. A package selects one backend; IPC cannot select an executable.</summary>
internal sealed record RadioBackend(string Id, string Name, string Hardware, string Executable,
    string ReadyMarker, string Channel, string SourceRuntime, IReadOnlyDictionary<string, string> Pins)
{
    internal bool IsRealtek => Id == "rtl8852ce";
    internal bool IsMulti => Id == "multi";
    internal bool UsesMt7925Driver => Id == "mt7925";
    internal RadioPlan? Plan { get; private init; }
    internal bool ChinaIndoor { get; private init; }
    private RadioPlan DevicePlan => Plan ?? throw new InvalidOperationException("尚未匹配专用网卡");
    // No executable is selected until the protected helper validates the device.
    internal static readonly RadioBackend Multi = new("multi", "PCIe / USB", "", "", "", "",
        RadioBundle.Source, RadioBundle.Pins);
    internal RadioBackend Bind(RadioPlan plan, string hardware)
    {
        if (!IsMulti) throw new InvalidOperationException("安装包没有启用多网卡后端");
        RadioBundle.RequirePlan(plan);
        return this with { Name = plan.Model, Hardware = hardware, Executable = plan.Executable,
            ReadyMarker = plan.Ready, Channel = plan.Channel.ToString(System.Globalization.CultureInfo.InvariantCulture), Plan = plan };
    }
    internal const string RealtekDriverSha = "ed0bc40efe1fa5d069ec9c42ab5f8181de9981b986aed710c92ebb5d615c23d7";
    internal const string RealtekClass = "{42c93386-3172-4834-9a73-d5dbe38443f8}";
    internal static readonly RadioBackend MediaTek = new("mt7925", "MT7925", RadioHost.SupportedHardware,
        "winawdl_mt7925.exe", "Local radio initialized;", "6", "mt7925-transfer-runtime-local-0.2.14",
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["runtime/awdld.exe"] = "7b4470c3445a589291ba0170d1d68024f866753640816dfbd2a1893dc60a18da",
            ["runtime/winawdl_mt7925.exe"] = "4a19b7ae6818438f0f5e8e587b3a73cc5fc95241f3402eaa174a6dad2095cbe3",
            ["runtime/wintun.dll"] = "e5da8447dc2c320edc0fc52fa01885c103de8c118481f683643cacc3220dafce",
            ["firmware/WIFI_MT7925_PATCH_MCU_1_1_hdr.bin"] = "8eb46014d2a6b4124472eee7476d995008a6f40b1daffef87eb42f30d98699e1",
            ["firmware/WIFI_RAM_CODE_MT7925_1_1.bin"] = "23ff53b4bb639b30481e2e06bb1688569ad1ba971b897936db539882abfbd120",
        });
    internal static readonly RadioBackend Realtek = new("rtl8852ce", "RTL8852CE", @"PCI\VEN_10EC&DEV_C852",
        "winawdl_radio.exe", "radio: ready on channel 149, waiting for a client", "149", "rtl8852ce-winawdl-v0.3.0",
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["runtime/awdld.exe"] = "ae9c4ba3eb8583e3792b4d6c10cd40191c44ed8440d1bc942cbafeb99cd91af9",
            ["runtime/winawdl_radio.exe"] = "55ec78b2a3e632f4b022c444085660a9915286b2ce9d7549d68dbd69c1bdfb77",
            ["runtime/wintun.dll"] = "e5da8447dc2c320edc0fc52fa01885c103de8c118481f683643cacc3220dafce",
        });

    internal static RadioBackend FromManifest(JsonElement manifest)
    {
        if (manifest.GetProperty("schema").GetString() != "xiatiao.runtime.v1")
            throw new InvalidDataException("无线助手安装清单版本不匹配");
        var id = manifest.TryGetProperty("radioBackend", out var backend) ? backend.GetString() : "mt7925";
        var selected = id switch
        {
            "mt7925" => MediaTek,
            "rtl8852ce" => Realtek,
            "multi" => Multi,
            _ => throw new InvalidDataException("未知的无线后端；没有启动网卡"),
        };
        if (manifest.GetProperty("sourceRuntime").GetString() != selected.SourceRuntime)
            throw new InvalidDataException("无线后端与运行文件来源不一致");
        if (selected.IsMulti && manifest.TryGetProperty("chinaIndoor", out var indoor))
            selected = selected with { ChinaIndoor = indoor.GetBoolean() };
        return selected;
    }

    internal string[] RadioArguments(string installFolder) => IsMulti ? DevicePlan.LaunchArguments(installFolder, ChinaIndoor) :
        IsRealtek ? ["149", "--width", "80"] :
        ["--run", "--firmware", Path.Combine(installFolder, "firmware"), "--country", "00", "--channel", "6",
         "--power-half-dbm", "44", "--fixed-channel"];
    // MT7925: announce awdld's defaults (two spatial streams, short guard interval) so
    // iPhones send faster, and send unicast data at 54 Mbit/s (the rebuilt awdld r40 -t).
    // To go back to the r39 behaviour: ["-c", Channel, "-r", "-s", "1", "-l", "-t", "12"].
    // The Realtek preview keeps its pinned winawdl 0.3.0 awdld, which has no -t.
    internal string[] AwdlArguments => IsMulti ? ["-c", Channel, "-r", "-R", .. DevicePlan.AwdlExtra ?? []] :
        IsRealtek ? ["-c", Channel, "-r", "-s", "1", "-l"] :
        ["-c", Channel, "-r", "-t", "54"];

    internal static bool IndoorChannelsEnabled()
    {
        // Retain the protected local indoor/region opt-in from 0.2.12.
        // The legacy peer value is no longer passed to the radio process.
        var path = Path.Combine(RadioHost.LogsFolder, "indoor-cn-peer.txt");
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > 64) return false;
        ProtectedFiles.CheckChain(path, RadioHost.LogsFolder);
        var target = File.ReadAllText(path).Trim();
        return Regex.IsMatch(target, @"\A[0-9a-f][02468ace](?::[0-9a-f]{2}){5}\z",
            RegexOptions.CultureInvariant);
    }

    internal string[] ChannelArguments(string install, bool automatic) => automatic && UsesMt7925Driver
        ? ["--run", "--firmware", Path.Combine(install, "firmware"), "--country", "CN",
           "--environment", "1", "--channel", "6", "--power-half-dbm", "44", "--auto-channel"]
        : RadioArguments(install);

    internal string[] SessionArguments(bool automatic) => automatic && UsesMt7925Driver
        ? [.. AwdlArguments, "-A"] : AwdlArguments;

    internal static string ValidateRealtekInstance(string? value)
    {
        if (value is null || value.Length > 240 || !Regex.IsMatch(value,
            @"\APCI\\VEN_10EC&DEV_C852(?:&SUBSYS_[0-9A-F]{8})?(?:&REV_[0-9A-F]{2})?\\[A-Z0-9&_]+\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new InvalidDataException("RTL8852CE 网卡标识无效");
        return value;
    }

    internal static string ValidateRealtekDevice(JsonElement device)
    {
        var instance = ValidateRealtekInstance(device.GetProperty("instance").GetString());
        if (device.GetProperty("status").GetString() != "OK" || device.GetProperty("problem").GetInt32() != 0 ||
            !string.Equals(device.GetProperty("service").GetString(), "WUDFRd", StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParse(device.GetProperty("classGuid").GetString(), out var classId) || classId != Guid.Parse(RealtekClass) ||
            !device.GetProperty("hardwareIds").EnumerateArray().Any(id => id.GetString() is { } text && Regex.IsMatch(text,
                @"\APCI\\VEN_10EC&DEV_C852(?:&SUBSYS_[0-9A-F]{8}(?:&REV_[0-9A-F]{2})?|&REV_[0-9A-F]{2}|&CC_[0-9A-F]{4}(?:[0-9A-F]{2})?)?\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
            throw new IOException("RTL8852CE 的 winawdl_regproxy 实验驱动未就绪；没有修改网卡驱动");
        return instance;
    }

    internal static string RealtekDriverPath(string windows, string? inf)
    {
        var store = Path.GetFullPath(Path.Combine(windows, "System32", "DriverStore", "FileRepository")) + Path.DirectorySeparatorChar;
        if (inf is null || !Path.IsPathFullyQualified(inf) || !string.Equals(Path.GetFileName(inf), "winawdl_regproxy.inf", StringComparison.OrdinalIgnoreCase))
            throw new IOException("RTL8852CE 驱动来源不符合固定版本");
        var full = Path.GetFullPath(inf);
        if (!full.StartsWith(store, StringComparison.OrdinalIgnoreCase)) throw new IOException("RTL8852CE 驱动路径越界");
        return Path.Combine(Path.GetDirectoryName(full)!, "winawdl_regproxy.dll");
    }

    internal static string RealtekDriverImageHash(byte[] image) => ProxyImageHash(image, 264);

    internal static string ProxyImageHash(byte[] image, int peHeader)
    {
        // Upstream signs this DLL on each user's PC. Its code must match the
        // pinned unsigned image; only the PE checksum/certificate fields and
        // appended Authenticode certificate may differ. Not a generic PE parser.
        const int size = 110592;
        int checksum = peHeader + 88, certificate = peHeader + 168;
        if (peHeader is not (264 or 280) || image.Length < size || image.Length > size + 1024 * 1024 ||
            BitConverter.ToInt32(image, 60) != peHeader || BitConverter.ToUInt32(image, peHeader) != 0x4550 ||
            BitConverter.ToUInt16(image, peHeader + 24) != 0x20b)
            throw new InvalidDataException("网卡驱动映像格式不符合固定版本");
        var offset = BitConverter.ToUInt32(image, certificate);
        var bytes = BitConverter.ToUInt32(image, certificate + 4);
        if (offset == 0 ? bytes != 0 || image.Length != size :
            offset != size || bytes < 8 || (ulong)offset + bytes != (ulong)image.Length)
            throw new InvalidDataException("网卡驱动签名区域无效");
        var normalized = image[..size];
        Array.Clear(normalized, checksum, 4);
        Array.Clear(normalized, certificate, 8);
        return Convert.ToHexStringLower(SHA256.HashData(normalized));
    }

    // RTL's upstream radio stops DMA during normal exit but exposes no MT7925-style
    // STOP IOCTL. Require a fully initialized session, normal zero exit, unchanged
    // driver identity, and cleanup. Do not invent an independent DMA-quiescence claim.
    internal bool StopConfirmed(bool processes, bool ready, bool marker, bool driver, bool adapters, bool rules) =>
        processes && (UsesMt7925Driver ? marker : ready) && driver && adapters && rules;
}
