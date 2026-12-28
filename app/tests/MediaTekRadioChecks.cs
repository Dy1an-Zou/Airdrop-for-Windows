// SPDX-License-Identifier: MIT
using System;
using System.Linq;

namespace Winawdl.Xiatiao;

internal static class MediaTekRadioChecks
{
    internal static void Run()
    {
        string[] mt7921 = ["WIFI_MT7961_patch_mcu_1_2_hdr.bin", "WIFI_RAM_CODE_MT7961_1.bin"];
        string[] mt7922 = ["WIFI_MT7922_patch_mcu_1_1_hdr.bin", "WIFI_RAM_CODE_MT7922_1.bin"];
        Check(@"PCI\VEN_14C3&DEV_7961&SUBSYS_46801A3B&REV_00", "MT7921", mt7921);
        Check(@"PCI\VEN_14C3&DEV_0608&SUBSYS_E0BC105B&REV_01", "MT7921 (RZ608)", mt7921);
        Check(@"PCI\VEN_14C3&DEV_7922&SUBSYS_792214C3&REV_10", "MT7922", mt7922);
        Check(@"PCI\VEN_0B48&DEV_7922&SUBSYS_12345678&REV_AF", "MT7922", mt7922);
        Check(@"PCI\VEN_14C3&DEV_0616&SUBSYS_12345678&REV_01", "MT7922 (RZ616)", mt7922);

        const string prefix = @"PCI\VEN_14C3&DEV_7922";
        const string suffix = "&SUBSYS_792214C3&REV_10";
        const string full = prefix + suffix;
        foreach (var bad in new[]
        {
            null!, "", prefix, prefix + "&REV_10", prefix + "&SUBSYS_792214C3",
            "X" + full, full + "\n", full + @"\4&1&0&00", full + "&DEV_0616",
            full.Replace("PCI", "USB"), full.Replace("14C3", "8086"),
            full.Replace("DEV_7922", "DEV_7921"), full.Replace("DEV_7922", "DEV_7920"),
            full.Replace("DEV_7922", "DEV_7925"), full.Replace("DEV_7922", "DEV_79220"),
            full.Replace("SUBSYS_7", "SUBSYS_G"), full.Replace("REV_10", "REV_1Z"),
            @"PCI\VEN_0B48&DEV_0616" + suffix, @"PCI\VEN_0B48&DEV_7961" + suffix,
            @"PCI\VEN_14C3&DEV_7925&SUBSYS_60001A3B&REV_00",
        })
            if (MediaTekRadios.Match(bad) is not null)
                throw new InvalidOperationException($"Unexpected MT7921/2 match: {bad}");
    }

    private static void Check(string hardware, string model, string[] firmware)
    {
        var plan = MediaTekRadios.Match(hardware);
        if (plan is null || plan.Model != model || plan.Executable != "nekodrop-radio-mtk.exe" ||
            plan.Channel != 6 || plan.Ready != "mtkradio: ready on channel 6, waiting for a client" ||
            !plan.Arguments.SequenceEqual(["6", "--width", "20", "--firmware", "@firmware"]) ||
            !plan.Firmware.SequenceEqual(firmware) || plan.AwdlExtra is { Length: > 0 })
            throw new InvalidOperationException($"Incorrect MT7921/2 startup plan: {hardware}");
    }
}
