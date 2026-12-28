// SPDX-License-Identifier: MIT
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Winawdl.Xiatiao;

internal sealed record RadioDevice(string Instance, string[] Hardware, string ClassGuid, string Service,
    string Status, int? Problem, string? Inf, string[] Interfaces)
{
    internal bool IsProxy => string.Equals(ClassGuid, RadioBackend.RealtekClass, StringComparison.OrdinalIgnoreCase);
    internal bool IsWinUsb => string.Equals(Service, "WinUSB", StringComparison.OrdinalIgnoreCase);
    internal bool UsbClass => string.Equals(ClassGuid, "{88bae032-5a81-49f0-bc3d-a4ff138216d6}", StringComparison.OrdinalIgnoreCase);
    internal string Id => Instance[..Instance.LastIndexOf('\\')].ToUpperInvariant();
}

internal sealed record RadioInventory(RadioDevice[] Devices, bool LockMemory, bool Busy, int C820Parents, int C820Bluetooth)
{
    private const string UsbInterface = "{F1524FB8-F010-49B1-908D-EAAEF1A5261C}";
    private const string UsbInf = "4096533467ff7cef4599de21725b5ae508394e7842dea97fdb282b2315c0c234";
    private const string PciInf = "8cb0db988d5e4daf025699f3aee76fd44e727bf541b329d1f26f4092bdd4fd99";
    internal const string ProxyHash = "085a3f2af9fd72bc4df340a4597de2d2aac8437fa3d6dd19fa7ba88aa278cd7f";

    internal static RadioPlan? Match(string hardware) => IntelRadios.Match(hardware) ??
        MediaTekRadios.Match(hardware) ?? RealtekRadios.Match(hardware) ?? QualcommRadios.Match(hardware);

    internal static async Task<RadioInventory> ReadAsync(bool verify)
    {
        using var stream = typeof(RadioInventory).Assembly.GetManifestResourceStream("Winawdl.Xiatiao.RadioInventory.ps1")
            ?? throw new InvalidDataException("缺少网卡检查组件");
        using var reader = new StreamReader(stream);
        var script = "& {\n" + reader.ReadToEnd() + "\n}" + (verify ? " -Verify" : "");
        var json = await SystemCommand.PowerShellAsync(script);
        return JsonSerializer.Deserialize<RadioInventory>(json)
            ?? throw new InvalidDataException("无法读取本机网卡");
    }

    // Only pre-bound dedicated interfaces are eligible. Ordinary networking
    // adapters may coexist, but two proxies or duplicate USB IDs are ambiguous.
    internal (RadioDevice Device, RadioPlan Plan) Select(string? previous, bool indoor)
    {
        if (Busy) throw new IOException("其他无线服务正在管理网卡，未接管设备");
        var bound = Devices.Where(d => d.IsProxy || d.IsWinUsb || d.UsbClass).ToArray();
        if (bound.Length == 0) throw new IOException("未找到已配置专用驱动的网卡，已保留原有 Wi-Fi 设置");
        if (bound.Length != 1) throw new IOException("检测到多个专用网卡，无法确定要使用的设备");
        var d = bound[0];
        if (string.IsNullOrEmpty(d.Instance) || d.Instance.Length > 240 ||
            !Regex.IsMatch(d.Instance, @"\A(?:PCI|USB)\\[A-Z0-9&_]+\\[A-Z0-9&_.-]+\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
            previous is not null && !string.Equals(d.Instance, previous, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("专用网卡实例无效或已更换，请重新启动 Airdrop for Windows");
        var plan = Match(d.Id) ?? throw new IOException("此专用网卡的芯片或子系统尚未适配");
        bool usb = d.Id.StartsWith(@"USB\", StringComparison.Ordinal);
        if (d.Status != "OK" || d.Problem != 0 || d.Hardware is not { Length: > 0 } ||
            !d.Hardware.Contains(d.Id, StringComparer.OrdinalIgnoreCase))
            throw new IOException("专用网卡状态异常或硬件标识不一致");
        if (usb)
        {
            if (!d.IsWinUsb || !d.UsbClass || d.Interfaces is null ||
                !d.Interfaces.Contains(UsbInterface, StringComparer.OrdinalIgnoreCase))
                throw new IOException("USB 无线网卡没有匹配的 WinUSB 接口");
            if (Devices.Count(x => x.Instance.StartsWith(d.Id + "\\", StringComparison.OrdinalIgnoreCase)) != 1)
                throw new IOException("检测到同型号的多个 USB 设备，未启动网卡");
            if (d.Id == @"USB\VID_0BDA&PID_C820&MI_02" && (C820Parents != 1 || C820Bluetooth != 0))
                throw new IOException("RTL8821CU 需要唯一的无线接口、停用的内置蓝牙和外接 BLE");
        }
        else
        {
            if (!d.IsProxy || !string.Equals(d.Service, "WUDFRd", StringComparison.OrdinalIgnoreCase))
                throw new IOException("专用 PCIe 网卡没有匹配的用户模式驱动");
            if (!LockMemory) throw new IOException("当前账户缺少锁定内存页权限");
        }
        if (plan.Channel == 149 && !indoor)
            throw new IOException("此网卡需要在安装时明确启用中国大陆室内信道 149");
        return (d, plan with { Instance = d.Instance });
    }

    internal static string DriverInfPath(string windows, string? inf, bool usb)
    {
        var name = usb ? "nekodrop_winusb.inf" : "winawdl_regproxy.inf";
        var store = Path.GetFullPath(Path.Combine(windows, "System32", "DriverStore", "FileRepository"));
        if (string.IsNullOrWhiteSpace(inf) || !Path.IsPathFullyQualified(inf) ||
            !string.Equals(Path.GetFileName(inf), name, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(inf))), store, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("专用网卡驱动来源不符合固定版本");
        return Path.GetFullPath(inf);
    }

    internal static void VerifyDriver(RadioDevice d)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var inf = DriverInfPath(windows, d.Inf, d.IsWinUsb);
        var store = Path.Combine(windows, "System32", "DriverStore", "FileRepository");
        ProtectedFiles.CheckChain(inf, store);
        if (ProtectedFiles.Hash(inf) != (d.IsWinUsb ? UsbInf : PciInf))
            throw new IOException("专用网卡驱动 INF 与固定版本不一致");
        if (d.IsWinUsb) return;
        var dll = Path.Combine(Path.GetDirectoryName(inf)!, "winawdl_regproxy.dll");
        ProtectedFiles.CheckChain(dll, store);
        if (new FileInfo(dll).Length > 110592 + 1024 * 1024 ||
            RadioBackend.ProxyImageHash(File.ReadAllBytes(dll), 280) != ProxyHash)
            throw new IOException("专用网卡驱动与固定版本不一致");
    }

    internal static int Check(bool verify, bool indoor)
    {
        try
        {
            var inventory = ReadAsync(verify).GetAwaiter().GetResult();
            if (verify)
            {
                var (device, plan) = inventory.Select(null, indoor);
                RadioBundle.RequirePlan(plan);
                VerifyDriver(device);
                Console.WriteLine(JsonSerializer.Serialize(new { plan.Model, plan.Channel, driverChecked = true, radioStarted = false }));
            }
            else
            {
                var adapters = inventory.Devices.Select(d => new {
                    model = d.Id == RadioHost.SupportedHardware ? "MT7925" : Match(d.Id)?.Model,
                    hardware = d.Id, dedicated = d.IsProxy || d.IsWinUsb || d.Service == "mt7925_bringup",
                    backend = d.Id == RadioHost.SupportedHardware ? "mt7925" : Match(d.Id) is null ? null : "multi" });
                Console.WriteLine(JsonSerializer.Serialize(new { adapters, driverChecked = false, radioStarted = false }));
            }
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
    }
}
