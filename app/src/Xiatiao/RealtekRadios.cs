// SPDX-License-Identifier: MIT
using System.Text.RegularExpressions;

namespace Winawdl.Xiatiao;

internal static class RealtekRadios
{
    // NekoDrop v3.6.5: driver/{regproxy,winusb}/*.inf and radio_backends.rs.
    // The native radio embeds its firmware and selects a USB device by VID:PID.
    // Only the C820 WLAN function (MI_02) may be used on the composite adapter.
    internal static RadioPlan? Match(string hardware)
    {
        if (hardware is null) return null;
        var pci = Regex.Match(hardware,
            @"\APCI\\VEN_10EC&DEV_(B852|B85B|C852)&SUBSYS_[0-9A-F]{8}&REV_[0-9A-F]{2}\z",
            RegexOptions.CultureInvariant);
        if (pci.Success)
            return Plan(pci.Groups[1].Value == "C852" ? "RTL8852CE" : "RTL8852BE", []);

        var usb = Regex.Match(hardware,
            @"\AUSB\\VID_([0-9A-F]{4}&PID_[0-9A-F]{4})(?:&REV_[0-9A-F]{4})?(&MI_02)?\z",
            RegexOptions.CultureInvariant);
        if (!usb.Success) return null;
        return (usb.Groups[1].Value, usb.Groups[2].Success) switch
        {
            ("2357&PID_0150", false) => Plan("RTL8832CU", ["--usb", "2357:0150"]),
            ("0BDA&PID_C811", false) => SingleStream("RTL8811CU", "0bda:c811"),
            ("0BDA&PID_C820", true) => SingleStream("RTL8821CU", "0bda:c820"),
            _ => null,
        };
    }

    private static RadioPlan SingleStream(string model, string usbId) =>
        Plan(model, ["--usb", usbId, "--retries", "62"], ["-s", "1"]);

    private static RadioPlan Plan(string model, string[] options, string[]? awdl = null) => new(
        model, "nekodrop-radio-rtl.exe", ["6", "--width", "20", .. options],
        "radio: ready on channel 6, waiting for a client", [], AwdlExtra: awdl);
}
