// SPDX-License-Identifier: MIT
using System;
using System.Linq;

namespace Winawdl.Xiatiao;

internal static class RealtekRadioChecks
{
    internal static void Run()
    {
        const string pci = @"PCI\VEN_10EC&DEV_B852";
        const string suffix = "&SUBSYS_B85210EC&REV_01";
        Check(pci + suffix, "RTL8852BE", []);
        Check(@"PCI\VEN_10EC&DEV_B85B&SUBSYS_12345678&REV_AF", "RTL8852BE", []);
        Check(@"PCI\VEN_10EC&DEV_C852&SUBSYS_C85210EC&REV_00", "RTL8852CE", []);

        const string tplink = @"USB\VID_2357&PID_0150";
        const string single = @"USB\VID_0BDA&PID_C811";
        const string combo = @"USB\VID_0BDA&PID_C820";
        foreach (var revision in new[] { "", "&REV_0210" })
        {
            Check(tplink + revision, "RTL8832CU", ["--usb", "2357:0150"]);
            Check(single + revision, "RTL8811CU", ["--usb", "0bda:c811", "--retries", "62"], ["-s", "1"]);
            Check(combo + revision + "&MI_02", "RTL8821CU", ["--usb", "0bda:c820", "--retries", "62"], ["-s", "1"]);
        }

        foreach (var bad in new[]
        {
            null!, "", pci, pci + "&REV_01", pci + "&SUBSYS_B85210EC",
            pci + "&SUBSYS_B85210EX&REV_01", pci + "&SUBSYS_B85210EC&REV_001",
            pci.Replace("10EC", "8086") + suffix, pci.Replace("B852", "A852") + suffix,
            pci.Replace("B852", "B851") + suffix, pci.Replace("PCI", "USB") + suffix,
            pci + suffix + @"\4&1", pci + suffix + "\n", pci + suffix + "&DEV_C852",
            combo, combo + "&REV_0210", combo + "&MI_00", combo + "&REV_0210&MI_01",
            combo + "&MI_02&REV_0210", combo + "&MI_02&MI_02", combo + "&MI_02\0",
            tplink + "&MI_02", single + "&MI_02", single + "&REV_00", single + "&REV_A00G",
            single + "&REV_0210&REV_0210", "X" + single, single + @"\123", tplink + "\n",
            tplink + "0", tplink.Replace("USB", "PCI"), tplink.Replace("2357", "0BDA"),
            single.Replace("C811", "B851") + "&MI_02", combo.Replace("0BDA", "2357") + "&MI_02",
        })
            if (RealtekRadios.Match(bad) is not null)
                throw new InvalidOperationException($"Unexpected Realtek radio match: {bad}");
    }

    private static void Check(string hardware, string model, string[] options, string[]? awdl = null)
    {
        var plan = RealtekRadios.Match(hardware);
        if (plan is null || plan.Model != model || plan.Executable != "nekodrop-radio-rtl.exe" ||
            plan.Channel != 6 || plan.Ready != "radio: ready on channel 6, waiting for a client" ||
            !plan.Arguments.SequenceEqual(["6", "--width", "20", .. options]) ||
            plan.Firmware.Length != 0 || !(plan.AwdlExtra ?? []).SequenceEqual(awdl ?? []))
            throw new InvalidOperationException($"Incorrect Realtek radio plan: {hardware}");
    }
}
