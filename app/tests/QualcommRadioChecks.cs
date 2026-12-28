// SPDX-License-Identifier: MIT
using System;
using System.Linq;

namespace Winawdl.Xiatiao;

internal static class QualcommRadioChecks
{
    internal static void Run()
    {
        const string board = @"PCI\VEN_17CB&DEV_1107&SUBSYS_E0F7105B&REV_01";
        var plan = QualcommRadios.Match(board);
        if (plan is null || plan.Model != "WCN7850 (FastConnect 7800)" ||
            plan.Executable != "nekodrop-radio-qca.exe" ||
            plan.Channel != 149 || plan.Ready != "radio: ready on channel 149, waiting for a client" ||
            !plan.Arguments.SequenceEqual(["149", "--width", "80", "--fw-dir", "@firmware", "--instance", "@instance"]) ||
            !plan.Firmware.SequenceEqual(["amss.bin", "m3.bin", "board-2.bin"]) ||
            plan.AwdlExtra is { Length: > 0 })
            throw new InvalidOperationException("Incorrect WCN7850 launch plan");

        foreach (var bad in new[]
        {
            null!, "", @"PCI\VEN_17CB&DEV_1107", board.Replace("&REV_01", ""),
            board.Replace("REV_01", "REV_02"), board.Replace("E0F7105B", "E0F8105B"),
            board.Replace("E0F7105B", "E0F7105C"), board.Replace("17CB", "14C3"),
            board.Replace("DEV_1107", "DEV_1103"), board.Replace("PCI", "USB"),
            "X" + board, board + "\n", board + @"\4&123&0&00",
        })
            if (QualcommRadios.Match(bad) is not null)
                throw new InvalidOperationException($"Unexpected WCN7850 match: {bad}");
    }
}
