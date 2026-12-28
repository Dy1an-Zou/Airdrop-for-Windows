// SPDX-License-Identifier: MIT
using System;

namespace Winawdl.Xiatiao;

internal static class QualcommRadios
{
    // NekoDrop v3.6.5 docs/WCN7850.md and qcaradio/README.md identify this
    // specific NCM865 board and revision. Other 1107 boards need their own BDF.
    private const string VerifiedBoard = @"PCI\VEN_17CB&DEV_1107&SUBSYS_E0F7105B&REV_01";

    internal static RadioPlan? Match(string hardware)
    {
        if (!string.Equals(hardware, VerifiedBoard, StringComparison.Ordinal)) return null;
        return new RadioPlan("WCN7850 (FastConnect 7800)", "nekodrop-radio-qca.exe",
            ["149", "--width", "80", "--fw-dir", "@firmware", "--instance", "@instance"],
            "radio: ready on channel 149, waiting for a client",
            ["amss.bin", "m3.bin", "board-2.bin"], 149);
    }
}
