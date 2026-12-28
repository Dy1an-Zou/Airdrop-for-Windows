// SPDX-License-Identifier: MIT
using System.Text.RegularExpressions;

namespace Winawdl.Xiatiao;

internal static class IntelRadios
{
    // v3.6.5 winawdl_regproxy.inf, iwxradio/src/cards.h and radio_backends.rs.
    // CNVi's PCI device ID identifies the platform. Check the module's Intel
    // subsystem as well: a 7AF0 may have an AX201, AX211, AX411 or AC radio.
    internal static RadioPlan? Match(string hardware)
    {
        if (hardware is null) return null;
        var id = Regex.Match(hardware,
            @"\APCI\\VEN_8086&DEV_([0-9A-F]{4})&SUBSYS_([0-9A-F]{4})8086&REV_[0-9A-F]{2}\z",
            RegexOptions.CultureInvariant);
        if (!id.Success) return null;
        var module = id.Groups[2].Value;
        bool ax201 = module is "0070" or "0074" or "0078" or "007C" or "4070";
        bool ax211 = module is "0090" or "0094" or "0098" or "009C";
        return id.Groups[1].Value switch
        {
            "2723" when module is "0080" or "0084" or "0088" or "008C" or "2080" or "4080" or "4088" =>
                Plan("AX200", ["iwlwifi-cc-a0-68.ucode"]),

            // The radio reads the MAC stepping at startup to select Qu or QuZ.
            "02F0" or "06F0" or "34F0" or "3DF0" or "4DF0" or "43F0" or "A0F0" when ax201 =>
                Plan("AX201", ["iwlwifi-Qu-b0-hr-b0-68.ucode", "iwlwifi-Qu-c0-hr-b0-68.ucode",
                    "iwlwifi-QuZ-a0-hr-b0-68.ucode"]),
            "7A70" or "7AF0" or "51F0" or "51F1" or "54F0" or "7F70" when ax201 =>
                Plan("AX201", ["iwlwifi-so-a0-hr-b0-68.ucode"]),
            "7E40" when ax201 => Plan("AX201", ["iwlwifi-ma-b0-hr-b0-89.ucode"]),

            // 2725 can report a Ty or So MAC. Keep each GF image with its PNVM.
            "2725" when module is "0020" or "0024" or "2020" or "4020" or "6020" or "6024" or "E020" or "E024" =>
                Plan("AX210", ["iwlwifi-ty-a0-gf-a0-68.ucode", "iwlwifi-ty-a0-gf-a0.pnvm",
                    "iwlwifi-so-a0-gf-a0-68.ucode", "iwlwifi-so-a0-gf-a0.pnvm"]),
            "7A70" or "7AF0" or "51F0" or "51F1" or "54F0" or "7F70" when ax211 || module == "4090" =>
                Plan("AX211", ["iwlwifi-so-a0-gf-a0-68.ucode", "iwlwifi-so-a0-gf-a0.pnvm"]),
            "7E40" when ax211 || module == "4090" =>
                Plan("AX211", ["iwlwifi-ma-b0-gf-a0-89.ucode", "iwlwifi-ma-b0-gf-a0.pnvm"]),
            "7740" or "A840" when ax211 =>
                Plan("AX211", ["iwlwifi-bz-b0-gf-a0-100.ucode", "iwlwifi-bz-b0-gf-a0.pnvm"]),
            "E440" when module == "0094" => Plan("AX211", ["iwlwifi-sc-a0-gf-a0-100.ucode"]),

            // Reject BE202 (02F4/42F4) on the same 272B device.
            "272B" when module is "00F0" or "00F4" or "40F0" or "E0F4" =>
                Plan("BE200", ["iwlwifi-gl-c0-fm-c0-100.ucode"]),
            "7740" or "A840" when module is "00E0" or "00E4" or "00E8" or "00EC" =>
                Plan("BE201", ["iwlwifi-bz-b0-fm-c0-c107.ucode"]),
            _ => null,
        };
    }

    private static RadioPlan Plan(string model, string[] firmware)
    {
        string[] options = model switch
        {
            "BE200" => ["--tx-window", "64", "--bz-block-ack", "--family", "be200"],
            "BE201" => ["--bz-block-ack"],
            _ => ["--tx-window", "64"],
        };
        return new(model, "nekodrop-radio.exe",
            ["6", "--width", "20", "--firmware", "@firmware", .. options],
            "radio: ready on channel 6, waiting for a client", firmware);
    }
}
