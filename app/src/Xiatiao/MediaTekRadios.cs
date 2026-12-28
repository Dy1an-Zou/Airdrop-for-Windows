// SPDX-License-Identifier: MIT
using System.Text.RegularExpressions;

namespace Winawdl.Xiatiao;

internal static class MediaTekRadios
{
    // NekoDrop v3.6.5 mtkradio/radio.json and mtkradio/src/mtk_dev.cpp.
    // Only a complete PCI hardware ID can select a firmware pair. In particular,
    // MT7921 identifies as 7961, while 7920 requires a different "1a" image.
    internal static RadioPlan? Match(string hardware)
    {
        if (hardware is null) return null;
        var match = Regex.Match(hardware,
            @"\APCI\\VEN_([0-9A-F]{4}&DEV_[0-9A-F]{4})&SUBSYS_[0-9A-F]{8}&REV_[0-9A-F]{2}\z",
            RegexOptions.CultureInvariant);
        if (!match.Success) return null;
        return match.Groups[1].Value switch
        {
            "14C3&DEV_7961" => Plan("MT7921", mt7921: true),
            "14C3&DEV_0608" => Plan("MT7921 (RZ608)", mt7921: true),
            "14C3&DEV_7922" or "0B48&DEV_7922" => Plan("MT7922", mt7921: false),
            "14C3&DEV_0616" => Plan("MT7922 (RZ616)", mt7921: false),
            _ => null,
        };
    }

    private static RadioPlan Plan(string model, bool mt7921) => new(
        model, "nekodrop-radio-mtk.exe",
        ["6", "--width", "20", "--firmware", "@firmware"],
        "mtkradio: ready on channel 6, waiting for a client",
        mt7921
            ? ["WIFI_MT7961_patch_mcu_1_2_hdr.bin", "WIFI_RAM_CODE_MT7961_1.bin"]
            : ["WIFI_MT7922_patch_mcu_1_1_hdr.bin", "WIFI_RAM_CODE_MT7922_1.bin"]);
}
