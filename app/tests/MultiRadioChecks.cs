// SPDX-License-Identifier: MIT
using System.IO;
using System.Text.Json;
using Winawdl.Xiatiao;

internal static class MultiRadioChecks
{
    private const string Ax = @"PCI\VEN_8086&DEV_2725&SUBSYS_00248086&REV_1A";
    private const string Rtl = @"PCI\VEN_10EC&DEV_B852&SUBSYS_12345678&REV_01";
    private const string Mtk = @"PCI\VEN_14C3&DEV_0616&SUBSYS_E0BC105B&REV_01";
    private const string Qca = @"PCI\VEN_17CB&DEV_1107&SUBSYS_E0F7105B&REV_01";
    private const string Usb = @"USB\VID_2357&PID_0150";
    private const string Combo = @"USB\VID_0BDA&PID_C820&MI_02";
    private static RadioDevice Pci(string id) => new(id + @"\3&12AB&0&10", [id, id[..21]],
        RadioBackend.RealtekClass, "WUDFRd", "OK", 0, null, []);
    private static RadioDevice Dongle(string id) => new(id + @"\7&AC13C4&0&0002",
        [id.Replace("&MI", "&REV_0200&MI"), id], "{88BAE032-5A81-49F0-BC3D-A4FF138216D6}",
        "WinUSB", "OK", 0, null, ["{F1524FB8-F010-49B1-908D-EAAEF1A5261C}"]);
    private static RadioInventory Snapshot(params RadioDevice[] all) => new(all, true, false, 1, 0);

    internal static void VerifyPinnedInputs(string root)
    {
        foreach (var (path, digest) in RadioBundle.Pins)
            if (ProtectedFiles.Hash(ProtectedFiles.MemberPath(root, path)) != digest)
                throw new InvalidDataException("Pinned component mismatch: " + path);
        var image = File.ReadAllBytes(Path.Combine(root, "driver", "winawdl_regproxy.dll"));
        if (RadioBackend.ProxyImageHash(image, 280) != RadioInventory.ProxyHash)
            throw new InvalidDataException("Pinned driver mismatch");
        var signed = new byte[image.Length + 32];
        image.CopyTo(signed, 0);
        BitConverter.GetBytes(1234).CopyTo(signed, 368);
        BitConverter.GetBytes(image.Length).CopyTo(signed, 448);
        BitConverter.GetBytes(32).CopyTo(signed, 452);
        if (RadioBackend.ProxyImageHash(signed, 280) != RadioInventory.ProxyHash)
            throw new InvalidDataException("Signature-only change rejected");
        signed[9300] ^= 1;
        if (RadioBackend.ProxyImageHash(signed, 280) == RadioInventory.ProxyHash)
            throw new InvalidDataException("Modified driver accepted");
        BitConverter.GetBytes(image.Length - 1).CopyTo(signed, 448);
        try { RadioBackend.ProxyImageHash(signed, 280); }
        catch (InvalidDataException)
        {
            Console.WriteLine("PASS: 30 pinned inputs, real UMDF image and signature/tamper checks (read as data)");
            return;
        }
        throw new InvalidDataException("Overlapping certificate accepted");
    }

    internal static int Run()
    {
        IntelRadioChecks.Run();
        MediaTekRadioChecks.Run();
        RealtekRadioChecks.Run();
        QualcommRadioChecks.Run();
        int checks = 0;
        void Require(bool value, string label)
        {
            if (!value) throw new Exception("Multi-radio check failed: " + label);
            checks++;
        }
        void Reject(Action attempt, string label)
        {
            try { attempt(); }
            catch (Exception e) when (e is InvalidDataException or IOException or InvalidOperationException)
            { checks++; return; }
            throw new Exception("Multi-radio check unexpectedly accepted: " + label);
        }
        RadioBackend Read(string source, bool indoor = false) => RadioBackend.FromManifest(JsonSerializer.SerializeToElement(
            new { schema = "xiatiao.runtime.v1", sourceRuntime = source, radioBackend = "multi", chinaIndoor = indoor }));
        var backend = Read("nekodrop-v3.6.5");
        Require(backend.IsMulti && !backend.UsesMt7925Driver && !backend.ChinaIndoor && backend.Plan is null, "unbound package");
        Require(Read(RadioBundle.Source, true).ChinaIndoor, "indoor opt-in");
        Reject(() => Read(RadioBackend.MediaTek.SourceRuntime), "MT bundle");
        Reject(() => Read(RadioBackend.Realtek.SourceRuntime), "old CE bundle");
        Reject(() => backend.RadioArguments("root"), "unbound radio");
        Reject(() => _ = backend.AwdlArguments, "unbound AWDL");
        var failed = new DaemonSignals("host interface awdl0, index ", true);
        failed.Record("ERROR no host interface, AWDL data will be dropped: IPv6 failed");
        failed.Record("host interface awdl0, index 17");
        Reject(() => failed.WaitForReadyAsync("awdl", new TaskCompletionSource().Task,
            TimeSpan.FromMilliseconds(50), CancellationToken.None).GetAwaiter().GetResult(), "terminal Wintun error");
        Require(backend.Pins.Count == 30 && backend.Pins.Values.All(x => x.Length == 64 && x.All(Uri.IsHexDigit)),
            "6 native files / 24 firmware inputs");
        var stock = Pci(Ax) with { Service = "Netwtw14", ClassGuid = "{4d36e972-e325-11ce-bfc1-08002be10318}" };
        var candidates = new[] {
            Pci(Ax), Pci(Mtk), Pci(Rtl), Pci(Qca), Dongle(Usb), Dongle(Combo),
            Dongle(@"USB\VID_0BDA&PID_C811"), Pci(Rtl.Replace("B852", "C852")),
            Pci(Mtk.Replace("0616", "7961")), Pci(Ax.Replace("2725", "7AF0").Replace("0024", "0094")),
            Pci(Ax.Replace("2725", "7AF0").Replace("0024", "0074"))
        };
        foreach (var card in candidates)
        {
            var snapshot = Snapshot(card);
            var (d, plan) = snapshot.Select(card.Instance.ToLowerInvariant(), true);
            var b = Read(RadioBundle.Source, true).Bind(plan, d.Id);
            var args = b.ChannelArguments(@"C:\Program Files\XiatiaoAirDrop", true);
            var awdl = b.SessionArguments(true);
            Require(b.Executable == plan.Executable && b.ReadyMarker == plan.Ready && b.Pins.ContainsKey("runtime/" + b.Executable), plan.Model);
            Require(args[0] == b.Channel && awdl[0] == "-c" && awdl[1] == args[0] && awdl.Contains("-R") &&
                !args.Contains("--auto-channel") && !awdl.Contains("-A") && !awdl.Contains("-t"), "AWDL channel + stable address");
            Require(!args.Any(a => a.StartsWith('@')) && args.Contains(card.Instance) == (card.Id == Qca), "argument expansion");
            Require(args.TakeLast(2).SequenceEqual(["--country", "CN"]) == !plan.Model.StartsWith("RTL"), "region opt-in");
            if (card.Id != Qca)
                Require(!backend.Bind(plan, d.Id).RadioArguments("root").Contains("--country"), "no implicit country override");
            Require((args.Contains(@"C:\Program Files\XiatiaoAirDrop\runtime\firmware")) == (plan.Firmware.Length > 0),
                "pinned firmware location");
            Require(plan.AcceptsQuit == !plan.Model.StartsWith("RTL"), "native stop mode");
            string order = "";
            RadioPlan.StopPairAsync(plan, () => { order += "R"; return Task.CompletedTask; },
                () => { order += "A"; return Task.CompletedTask; }).GetAwaiter().GetResult();
            Require(order == (plan.Model.StartsWith("MT79") ? "RA" : "AR"), "reset order");
            Require(awdl.Contains("-s") == (plan.ReadyTimeoutSeconds == 180), "single stream / cold start");
            Require(b.StopConfirmed(true, true, false, true, true, true), "non-MT clean stop");
            foreach (var gate in new[]{0, 1, 3, 4, 5})
            {
                var flags = Enumerable.Repeat(true, 6).ToArray();
                flags[gate] = false;
                Require(!b.StopConfirmed(flags[0], flags[1], flags[2], flags[3], flags[4], flags[5]), "stop gate " + gate);
            }
        }
        var ax = Pci(Ax);
        var usb = Dongle(Usb);
        Require(Snapshot(stock, usb).Select(null, false).Plan.Model == "RTL8832CU", "keep ordinary Wi-Fi");
        Require((Snapshot(usb) with { LockMemory = false }).Select(null, false).Device == usb, "WinUSB has no DMA privilege");
        Reject(() => Snapshot(stock).Select(null, true), "stock driver");
        Reject(() => Snapshot().Select(null, true), "absent");
        Reject(() => Snapshot(ax, Pci(RadioHost.SupportedHardware)).Select(null, true), "unmatched second proxy");
        Reject(() => Snapshot(ax, usb).Select(null, true), "multiple eligible interfaces");
        Reject(() => Snapshot(usb, usb with { Instance = Usb + @"\OTHER", ClassGuid = stock.ClassGuid, Service = "rtwlanu" })
            .Select(null, true), "libusb first-match ambiguity");
        Reject(() => Snapshot(ax).Select(Rtl + @"\AB", true), "replaced device");
        Reject(() => (Snapshot(ax) with { LockMemory = false }).Select(null, true), "lock pages");
        Reject(() => (Snapshot(ax) with { Busy = true }).Select(null, true), "other service owns driver");
        Reject(() => Snapshot(Pci(Qca)).Select(null, false), "unapproved channel 149");
        Reject(() => (Snapshot(Dongle(Combo)) with { C820Parents = 2 }).Select(null, true), "duplicate physical parents");
        Reject(() => (Snapshot(Dongle(Combo)) with { C820Bluetooth = 1 }).Select(null, true), "composite Bluetooth conflict");
        foreach (var bad in new[]{ ax with { Status = "Error" }, ax with { Problem = 10 }, ax with { Problem = null },
            ax with { Service = "netwtw14" }, ax with { Hardware = [Rtl] }, ax with { Instance = ax.Instance + @"\bad" },
            ax with { Instance = ax.Instance + "\n" }, usb with { Interfaces = [] }, usb with { Service = "rtwlanu" },
            usb with { ClassGuid = stock.ClassGuid }, usb with { Hardware = [] }, Pci(RadioHost.SupportedHardware) })
            Reject(() => Snapshot(bad).Select(null, true), "bad identity or status");
        var intel = IntelRadios.Match(Ax)!;
        Reject(() => backend.Bind(intel with { Firmware = ["missing.bin"] }, Ax), "unknown firmware");
        Reject(() => backend.Bind(intel with { Executable = "unlisted.exe" }, Ax), "unknown binary");
        const string inf = @"C:\Windows\System32\DriverStore\FileRepository\winawdl_regproxy.inf_amd64_0123\winawdl_regproxy.inf";
        Require(RadioInventory.DriverInfPath(@"C:\Windows", inf, false) == inf, "driver store");
        Reject(() => RadioInventory.DriverInfPath(@"C:\Windows", inf, true), "wrong INF");
        Reject(() => RadioInventory.DriverInfPath(@"C:\Windows", inf.Replace("FileRepository", "FileRepository.old"), false), "different store");
        Reject(() => RadioInventory.DriverInfPath(@"C:\Windows", @"C:\Temp\winawdl_regproxy.inf", false), "unprotected INF");
        Console.WriteLine($"PASS: {checks} integrated multi-radio checks plus four vendor suites");
        return checks;
    }
}
