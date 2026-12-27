// SPDX-License-Identifier: MIT
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace Winawdl.Xiatiao;

internal static class FirewallRecovery
{
    private static readonly Lazy<string> Script = new(() =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(
            "Winawdl.Xiatiao.FirewallRecovery.ps1")
            ?? throw new IOException("缺少旧连接清理组件");
        using var reader = new StreamReader(stream);
        return "& {\n" + reader.ReadToEnd() + "\n}";
    });

    internal static async Task<int> RecoverAsync()
    {
        using var result = JsonDocument.Parse(await SystemCommand.PowerShellAsync(Script.Value));
        var removed = result.RootElement.GetProperty("removed").GetInt32();
        if (removed is < 0 or > 2) throw new IOException("旧连接清理结果无效");
        return removed;
    }

    internal static async Task ConfigureAsync(int port, Func<string, Task> authorize)
    {
        if (!ReceiverPorts.Allowed(port)) throw new InvalidDataException("接收端口不受支持");
        var command = Script.Value + " -ReceiverPort " + port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var configured = false;
        var output = await SystemCommand.PowerShellAsync(command, async (from, to) =>
        {
            configured = await AuthorizeRulesAsync(from, to, authorize);
        });
        using var result = JsonDocument.Parse(output);
        if (!configured || result.RootElement.GetProperty("configured").GetInt32() != port)
            throw new IOException("防火墙规则未完整确认");
    }

    // Keep the STOP checkpoint between rules. The child cannot mutate either rule
    // before its corresponding gate has armed cleanup and confirmed user intent.
    internal static async Task<bool> AuthorizeRulesAsync(StreamReader from, StreamWriter to, Func<string, Task> authorize)
    {
        foreach (var required in new[] { "TCP", "UDP" })
        {
            var protocol = await from.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(35));
            if (protocol is null) return false; // Let the child report the underlying OS error.
            if (protocol != required) throw new InvalidDataException("防火墙规则核验顺序无效");
            await authorize(protocol);
            await to.WriteLineAsync("continue");
            await to.FlushAsync();
        }
        return true;
    }
}
