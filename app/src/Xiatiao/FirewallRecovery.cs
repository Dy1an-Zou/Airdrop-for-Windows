// SPDX-License-Identifier: MIT
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace Winawdl.Xiatiao;

internal static class FirewallRecovery
{
    internal static async Task<int> RecoverAsync()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(
            "Winawdl.Xiatiao.FirewallRecovery.ps1")
            ?? throw new IOException("缺少旧连接清理组件");
        using var reader = new StreamReader(stream);
        using var result = JsonDocument.Parse(await SystemCommand.PowerShellAsync(await reader.ReadToEndAsync()));
        var removed = result.RootElement.GetProperty("removed").GetInt32();
        if (removed is < 0 or > 2) throw new IOException("旧连接清理结果无效");
        return removed;
    }
}
