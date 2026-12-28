# SPDX-License-Identifier: MIT
# Embedded in the protected helper; never accepts rule names or paths from IPC.
param([ValidateSet('8771', '18771', '28771')][int]$ReceiverPort)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$names = @('XiatiaoAirDrop-TCP', 'XiatiaoAirDrop-mDNS')
$program = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'XiatiaoAirDrop\python\python.exe'
$awdlInterfaceIds = @('2be941ea-a750-450a-ba41-fdd8df0870b6', '{2be941ea-a750-450a-ba41-fdd8df0870b6}')

function Read-OwnedNames {
    # Query failures must not be mistaken for an empty store.
    @(Get-NetFirewallRule -PolicyStore PersistentStore -ErrorAction Stop |
        Where-Object { $_.Name -in $names })
}
function Assert-Idle($rules) {
    if (@(Get-Process -ErrorAction Stop | Where-Object {
        $_.ProcessName -in @('winawdl_mt7925', 'winawdl_radio', 'awdld') -or
            $_.ProcessName -match '^nekodrop-radio(?:-[a-z0-9]+)?$'
    }).Count) { throw '无线进程仍在运行，未清理旧规则' }
    $adapters = @(Get-NetAdapter -IncludeHidden -ErrorAction Stop)
    if (@($adapters | Where-Object {
        $_.Name -eq 'awdl0' -or [string]$_.InterfaceGuid -in $awdlInterfaceIds
    }).Count) { throw 'AirDrop 网络接口仍在使用，未清理旧规则' }
    # A listener on another application's port does not own the stale rule.
    $boundPorts = @($rules | Where-Object { $_.Name -eq 'XiatiaoAirDrop-TCP' } |
        Get-NetFirewallPortFilter -ErrorAction Stop | ForEach-Object { $_.LocalPort })
    if (@(Get-NetTCPConnection -State Listen -ErrorAction Stop | Where-Object {
        [string]$_.LocalPort -in $boundPorts
    }).Count) { throw 'AirDrop 接收端口仍在使用，未清理旧规则' }
}
function Is-OneOf($value, [string[]]$allowed) {
    $items = @($value)
    return $items.Count -eq 1 -and [string]$items[0] -in $allowed
}
function Assert-Rule($rule, [int]$ExpectedPort = 0) {
    $tcp = $rule.Name -eq 'XiatiaoAirDrop-TCP'
    $protocol = if ($tcp) { 'TCP' } else { 'UDP' }
    $allowedPorts = if ($tcp) { @('8771', '18771', '28771') } else { @('5353') }
    $app = @($rule | Get-NetFirewallApplicationFilter -ErrorAction Stop)
    $iface = @($rule | Get-NetFirewallInterfaceFilter -ErrorAction Stop)
    $address = @($rule | Get-NetFirewallAddressFilter -ErrorAction Stop)
    $ports = @($rule | Get-NetFirewallPortFilter -ErrorAction Stop)
    if ($app.Count -ne 1 -or $iface.Count -ne 1 -or $address.Count -ne 1 -or $ports.Count -ne 1) {
        throw '同名防火墙规则的筛选条件不明确，已保留'
    }
    # Only the product label changed. Preserve recognition of previously installed rules for recovery.
    if ($rule.Name -notin $names -or $rule.DisplayName -notin @("Airdrop for Windows $protocol","虾条 AirDrop $protocol") -or
        $rule.Enabled -ne 'True' -or $rule.Direction -ne 'Inbound' -or $rule.Action -ne 'Allow' -or
        $rule.Profile -ne 'Any' -or $rule.EdgeTraversalPolicy -ne 'Block' -or
        $rule.PolicyStoreSourceType -ne 'Local' -or $app[0].Program -ine $program -or
        -not (Is-OneOf $ports[0].Protocol @($protocol)) -or
        -not (Is-OneOf $ports[0].LocalPort @($allowedPorts)) -or
        -not (Is-OneOf $ports[0].RemotePort @('Any')) -or
        -not (Is-OneOf $address[0].LocalAddress @('Any')) -or
        -not (Is-OneOf $address[0].RemoteAddress @('fe80::/64', 'fe80::/255.255.255.255.255.255.255.255.0.0.0.0.0.0.0.0'))) {
        throw ('同名防火墙规则不属于已确认的 AirDrop 配置，已保留：' + $rule.Name)
    }
    $aliases = @($iface[0].InterfaceAlias)
    if ($aliases.Count -ne 1) { throw '旧规则的网络接口范围不明确，已保留' }
    $alias = [string]$aliases[0]
    if ($ExpectedPort) {
        if ($alias -ine 'awdl0' -or -not (Is-OneOf $ports[0].LocalPort @([string]$ExpectedPort))) {
            throw '防火墙规则的网络接口或端口不匹配'
        }
        return
    }
    # Windows may retain the fixed Wintun GUID as the alias after removal.
    # Assert-Idle rejects that GUID (even on a renamed interface) before removal.
    if ($alias -ieq 'awdl0' -or $alias -in $awdlInterfaceIds) { return }
    # Windows exposes a removed Wintun interface as its unresolved numeric LUID.
    # A numeric identity that now belongs to any live adapter is not an orphan.
    [UInt64]$luid = 0
    if ($alias -notmatch '^[0-9]+$' -or -not [UInt64]::TryParse($alias, [ref]$luid) -or $luid -eq 0 -or
        @(Get-NetAdapter -IncludeHidden -ErrorAction Stop | Where-Object { $_.NetLuid -eq $luid }).Count) {
        throw '旧规则绑定的网络接口无法确认已释放，已保留'
    }
}
function Assert-Rules($rules) {
    foreach ($name in $names) {
        if (@($rules | Where-Object { $_.Name -eq $name }).Count -gt 1) {
            throw '存在重复的 AirDrop 防火墙规则，已保留'
        }
    }
    foreach ($rule in $rules) { Assert-Rule $rule }
}

if ($PSBoundParameters.ContainsKey('ReceiverPort')) {
    $adapters = @(Get-NetAdapter -IncludeHidden -ErrorAction Stop | Where-Object {
        $_.Name -eq 'awdl0' -or [string]$_.InterfaceGuid -in $awdlInterfaceIds
    })
    if ($adapters.Count -ne 1 -or $adapters[0].Name -ne 'awdl0') { throw '没有找到唯一的 AirDrop 网络接口' }
    if (@(Read-OwnedNames).Count) { throw '无线助手规则已被其他进程占用' }
    foreach ($name in $names) {
        $tcp = $name -eq 'XiatiaoAirDrop-TCP'
        $protocol = if ($tcp) { 'TCP' } else { 'UDP' }
        $port = if ($tcp) { $ReceiverPort } else { 5353 }
        # The protected host checks STOP and arms recovery before each write.
        [Console]::Out.WriteLine($protocol)
        if ([Console]::ReadLine() -cne 'continue') { throw '已取消防火墙配置' }
        $options = @{
            Name=$name; DisplayName=('Airdrop for Windows ' + $protocol); Direction='Inbound'; Action='Allow'
            PolicyStore='PersistentStore'; Enabled='True'; Profile='Any'; InterfaceAlias='awdl0'
            Program=$program; RemoteAddress='fe80::/64'; Protocol=$protocol; LocalPort=$port
            EdgeTraversalPolicy='Block'; ErrorAction='Stop'
        }
        New-NetFirewallRule @options | Out-Null
        $created = @(Get-NetFirewallRule -PolicyStore PersistentStore -Name $name -ErrorAction Stop)
        if ($created.Count -ne 1 -or $created[0].Name -ne $name) { throw '防火墙规则创建结果不明确' }
        Assert-Rule $created[0] $port
    }
    @{ configured = $ReceiverPort } | ConvertTo-Json -Compress
    return
}

$rules = @(Read-OwnedNames)
Assert-Idle $rules
if ($rules.Count) {
    Assert-Rules $rules
    # Re-read and validate the entire set immediately before the first removal.
    $rules = @(Read-OwnedNames)
    Assert-Idle $rules
    Assert-Rules $rules
    foreach ($rule in $rules) {
        $rule | Remove-NetFirewallRule -ErrorAction Stop
    }
    if (@(Read-OwnedNames).Count) { throw '旧 AirDrop 防火墙规则未能清理完成' }
}
@{ removed = $rules.Count } | ConvertTo-Json -Compress
