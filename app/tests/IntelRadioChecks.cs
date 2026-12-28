// SPDX-License-Identifier: MIT
using System;
using System.Linq;

namespace Winawdl.Xiatiao;

internal static class IntelRadioChecks
{
    private static string Id(string device, string module) =>
        $@"PCI\VEN_8086&DEV_{device}&SUBSYS_{module}8086&REV_1A";

    internal static void Run()
    {
        string[] window = ["--tx-window", "64"];
        foreach (var module in new[] { "0080", "0084", "0088", "008C", "2080", "4080", "4088" })
            Check("2723", module, "AX200", window, ["iwlwifi-cc-a0-68.ucode"]);
        foreach (var module in new[] { "0020", "0024", "2020", "4020", "6020", "6024", "E020", "E024" })
            Check("2725", module, "AX210", window, ["iwlwifi-ty-a0-gf-a0-68.ucode",
                "iwlwifi-ty-a0-gf-a0.pnvm", "iwlwifi-so-a0-gf-a0-68.ucode", "iwlwifi-so-a0-gf-a0.pnvm"]);

        // Different modules on a shared platform must never inherit each other's firmware.
        string[] so = ["51F0", "51F1", "54F0", "7A70", "7AF0", "7F70"];
        foreach (var module in new[] { "0070", "0074", "0078", "007C", "4070" })
        {
            foreach (var device in new[] { "02F0", "06F0", "34F0", "3DF0", "43F0", "4DF0", "A0F0" })
                Check(device, module, "AX201", window, ["iwlwifi-Qu-b0-hr-b0-68.ucode",
                    "iwlwifi-Qu-c0-hr-b0-68.ucode", "iwlwifi-QuZ-a0-hr-b0-68.ucode"]);
            foreach (var device in so)
                Check(device, module, "AX201", window, ["iwlwifi-so-a0-hr-b0-68.ucode"]);
            Check("7E40", module, "AX201", window, ["iwlwifi-ma-b0-hr-b0-89.ucode"]);
        }
        foreach (var module in new[] { "0090", "0094", "0098", "009C", "4090" })
        {
            foreach (var device in so)
                Check(device, module, "AX211", window, ["iwlwifi-so-a0-gf-a0-68.ucode", "iwlwifi-so-a0-gf-a0.pnvm"]);
            Check("7E40", module, "AX211", window, ["iwlwifi-ma-b0-gf-a0-89.ucode", "iwlwifi-ma-b0-gf-a0.pnvm"]);
        }
        Check("E440", "0094", "AX211", window, ["iwlwifi-sc-a0-gf-a0-100.ucode"]);
        foreach (var device in new[] { "7740", "A840" })
        {
            foreach (var module in new[] { "0090", "0094", "0098", "009C" })
                Check(device, module, "AX211", window, ["iwlwifi-bz-b0-gf-a0-100.ucode", "iwlwifi-bz-b0-gf-a0.pnvm"]);
            foreach (var module in new[] { "00E0", "00E4", "00E8", "00EC" })
                Check(device, module, "BE201", ["--bz-block-ack"], ["iwlwifi-bz-b0-fm-c0-c107.ucode"]);
        }
        foreach (var module in new[] { "00F0", "00F4", "40F0", "E0F4" })
            Check("272B", module, "BE200", ["--tx-window", "64", "--bz-block-ack", "--family", "be200"],
                ["iwlwifi-gl-c0-fm-c0-100.ucode"]);

        var id = Id("2725", "0024");
        foreach (var bad in new[]
        {
            null!, "", id.ToLowerInvariant(), "x" + id, id + "\n", id + @"\3&0", id + "&DEV_2723",
            id.Replace("PCI", "USB"), id.Replace("VEN_8086", "VEN_8087"), id.Replace("00248086", "00248087"),
            id.Replace("&SUBSYS_00248086", ""), id.Replace("&REV_1A", ""), id.Replace("1A", "1G"),
            id.Replace("1A", "１A"), id + "0", id + "\0", Id("2723", "0024"), Id("2725", "0084"),
            Id("43F0", "0034"), Id("7AF0", "0274"), Id("51F1", "00B4"), Id("51F0", "00B4"),
            Id("7E40", "00E4"), Id("7A70", "0000"), Id("A840", "0074"), Id("7740", "0274"),
            Id("A840", "00F4"), Id("7740", "4090"), Id("E440", "0090"), Id("E440", "0114"),
            Id("272B", "02F4"), Id("272B", "42F4"), Id("272B", "00E4"), Id("A370", "0074"),
        })
            if (IntelRadios.Match(bad) is not null)
                throw new InvalidOperationException($"Unexpected Intel radio match: {bad}");
    }

    private static void Check(string device, string module, string model, string[] options, string[] files)
    {
        var plan = IntelRadios.Match(Id(device, module));
        if (plan is null || plan.Model != model || plan.Executable != "nekodrop-radio.exe" ||
            plan.Channel != 6 || plan.Ready != "radio: ready on channel 6, waiting for a client" ||
            !plan.Arguments.SequenceEqual(["6", "--width", "20", "--firmware", "@firmware", .. options]) ||
            !plan.Firmware.SequenceEqual(files) || plan.AwdlExtra is { Length: > 0 })
            throw new InvalidOperationException($"Incorrect Intel radio plan: {device}/{module}");
    }
}
