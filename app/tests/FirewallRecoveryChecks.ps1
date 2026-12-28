# SPDX-License-Identifier: MIT
# Runs the production script against an in-memory OS boundary. No real firewall,
# adapter, process, driver or network API is invoked by this check.
[CmdletBinding()]
param([string]$ScriptPath = (Join-Path $PSScriptRoot '../src/Xiatiao/FirewallRecovery.ps1'))
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$recoveryScript = [scriptblock]::Create([IO.File]::ReadAllText((Resolve-Path -LiteralPath $ScriptPath).Path))
$script:checks = 0
function New-Rule([string]$name = 'XiatiaoAirDrop-TCP') {
    $tcp = $name -eq 'XiatiaoAirDrop-TCP'
    [pscustomobject]@{
        Name=$name; DisplayName=$(if($tcp){'虾条 AirDrop TCP'}else{'虾条 AirDrop UDP'})
        Enabled='True'; Direction='Inbound'; Action='Allow'; Profile='Any'
        EdgeTraversalPolicy='Block'; PolicyStoreSourceType='Local'
        Program=(Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'XiatiaoAirDrop\python\python.exe')
        InterfaceAlias=@('14918723588587520'); LocalAddress=@('Any'); RemoteAddress=@('fe80::/64')
        Protocol=$(if($tcp){'TCP'}else{'UDP'}); LocalPort=@($(if($tcp){'8771'}else{'5353'})); RemotePort=@('Any')
    }
}
function Reset-Fixture {
    $script:store = @(New-Rule; New-Rule 'XiatiaoAirDrop-mDNS'; New-Rule 'Other-App')
    $script:processes = @(); $script:adapters = @(); $script:listeners = @()
    $script:deleted = @(); $script:reads = 0; $script:changeOnRead = 0
    $script:queryFails = $false; $script:removeFails = $false; $script:removeNoOp = $false
    $script:created = @(); $script:onCreate = {}; $script:duplicateRead = $false
}
function Get-NetFirewallRule {
    [CmdletBinding()]param($PolicyStore, $Name)
    if($PolicyStore -ne 'PersistentStore'){throw 'unexpected policy store'}
    if($script:queryFails){throw 'fixture query failure'}
    $script:reads++
    if($script:changeOnRead -eq $script:reads){$script:store[0].Program='C:\Other\python.exe'}
    if ($Name) {
        $script:store | Where-Object { $_.Name -eq $Name }
        if ($script:duplicateRead) { $script:store | Where-Object { $_.Name -eq $Name } }
    } else { $script:store }
}
function New-NetFirewallRule {
    [CmdletBinding()]param($Name,$DisplayName,$Direction,$Action,$PolicyStore,$Enabled,$Profile,
        $InterfaceAlias,$Program,$RemoteAddress,$Protocol,$LocalPort,$EdgeTraversalPolicy)
    if($PolicyStore -ne 'PersistentStore'){throw 'unexpected policy store'}
    if(@($script:store | Where-Object {$_.Name -eq $Name}).Count){throw 'rule name collision'}
    $rule = New-Rule $Name
    foreach ($field in @('DisplayName','Direction','Action','Enabled','Profile','InterfaceAlias','Program',
                          'RemoteAddress','Protocol','LocalPort','EdgeTraversalPolicy')) {
        $rule.$field = $PSBoundParameters[$field]
    }
    & $script:onCreate $rule
    $script:created += $Name
    $script:store += $rule
}
function Get-NetFirewallApplicationFilter { [CmdletBinding()]param([Parameter(ValueFromPipeline)]$InputObject) process { [pscustomobject]@{Program=$InputObject.Program} } }
function Get-NetFirewallInterfaceFilter { [CmdletBinding()]param([Parameter(ValueFromPipeline)]$InputObject) process { [pscustomobject]@{InterfaceAlias=$InputObject.InterfaceAlias} } }
function Get-NetFirewallAddressFilter { [CmdletBinding()]param([Parameter(ValueFromPipeline)]$InputObject) process { [pscustomobject]@{LocalAddress=$InputObject.LocalAddress;RemoteAddress=$InputObject.RemoteAddress} } }
function Get-NetFirewallPortFilter { [CmdletBinding()]param([Parameter(ValueFromPipeline)]$InputObject) process { [pscustomobject]@{Protocol=$InputObject.Protocol;LocalPort=$InputObject.LocalPort;RemotePort=$InputObject.RemotePort} } }
function Get-Process { [CmdletBinding()]param() $script:processes }
function Get-NetAdapter { [CmdletBinding()]param([switch]$IncludeHidden) $script:adapters }
function Get-NetTCPConnection { [CmdletBinding()]param($State) $script:listeners }
function Remove-NetFirewallRule {
    [CmdletBinding()]param([Parameter(ValueFromPipeline)]$InputObject)
    process {
        if($script:removeFails){throw 'fixture removal failure'}
        if(-not $script:removeNoOp){
            $script:deleted += $InputObject.Name
            $script:store = @($script:store | Where-Object { -not [object]::ReferenceEquals($_,$InputObject) })
        }
    }
}
function Require($condition,[string]$message) { if(-not $condition){throw ('FAIL: '+$message)} }
function Run-Case([string]$name,[scriptblock]$setup,[int]$expected,[bool]$reject=$false) {
    Reset-Fixture
    & $setup
    $before = ConvertTo-Json -InputObject $script:store -Depth 5 -Compress
    $errorText=$null; $result=$null
    try { $result = & $recoveryScript | ConvertFrom-Json } catch { $errorText=$_.Exception.Message }
    if($reject){
        Require ($null -ne $errorText) "$name must refuse"
        Require ($script:deleted.Count -eq 0) "$name must preserve every rule"
        if($script:changeOnRead -eq 0){
            Require ((ConvertTo-Json -InputObject $script:store -Depth 5 -Compress) -ceq $before) "$name must preserve the store"
        }
    } else {
        Require ($null -eq $errorText) "$name unexpected error: $errorText"
        Require ($result.removed -eq $expected -and $script:deleted.Count -eq $expected) "$name incorrect removal count"
        Require (@($script:store | Where-Object {$_.Name -eq 'Other-App'}).Count -eq 1) "$name removed another app's rule"
        Require (@($script:store | Where-Object {$_.Name -in @('XiatiaoAirDrop-TCP','XiatiaoAirDrop-mDNS')}).Count -eq 0) "$name retained stale rules"
        $again = & $recoveryScript | ConvertFrom-Json
        Require ($again.removed -eq 0) "$name repeat must be a no-op"
    }
    $script:checks++
    Write-Output "PASS: $name"
}
Run-Case 'Reboot leftovers with unresolved LUID are reclaimed' {} 2
Run-Case 'Removed interface still named awdl0 is reclaimed' {foreach($r in $script:store){$r.InterfaceAlias=@('awdl0')}} 2
Run-Case 'Only one rule survived shutdown' {$script:store=@($script:store[0],$script:store[2])} 1
foreach ($aliasText in @('2be941ea-a750-450a-ba41-fdd8df0870b6','{2BE941EA-A750-450A-BA41-FDD8DF0870B6}')) {
    Run-Case "Removed AWDL GUID $aliasText is reclaimed" {
        $script:store=@($script:store[1],$script:store[2])
        $script:store[0].InterfaceAlias=@($aliasText)
    } 1
}
Run-Case 'Other orphan interface GUID is preserved' {
    $script:store[1].InterfaceAlias=@('ef741bfa-5caa-40e5-837f-f3eac1657738')
} 0 $true
Run-Case 'AWDL GUID still present under another name is preserved' {
    $script:store[1].InterfaceAlias=@('2be941ea-a750-450a-ba41-fdd8df0870b6')
    $script:adapters=@([pscustomobject]@{Name='renamed';InterfaceGuid='2be941ea-a750-450a-ba41-fdd8df0870b6';NetLuid=123})
} 0 $true
Run-Case 'No leftover rules' {$script:store=@($script:store[2])} 0
Run-Case 'Current product labels are recognized' {
    $script:store[0].DisplayName='Airdrop for Windows TCP'
    $script:store[1].DisplayName='Airdrop for Windows UDP'
} 2
Run-Case 'Swapping port labels must not allow cleanup' {$script:store[0].DisplayName='Airdrop for Windows UDP'} 0 $true
Run-Case 'Equivalent expanded IPv6 subnet' {foreach($r in $script:store){$r.RemoteAddress=@('fe80::/255.255.255.255.255.255.255.255.0.0.0.0.0.0.0.0')}} 2
foreach($process in @('winawdl_mt7925','winawdl_radio','awdld','nekodrop-radio','nekodrop-radio-rtl','nekodrop-radio-mtk','nekodrop-radio-qca')) {
    Run-Case "Live process $process blocks recovery" {$script:processes=@([pscustomobject]@{ProcessName=$process})} 0 $true
}
Run-Case 'Live awdl0 blocks recovery' {$script:adapters=@([pscustomobject]@{Name='awdl0';InterfaceGuid='other';NetLuid=123})} 0 $true
Run-Case 'Renamed AWDL adapter blocks recovery' {$script:adapters=@([pscustomobject]@{Name='renamed';InterfaceGuid='{2BE941EA-A750-450A-BA41-FDD8DF0870B6}';NetLuid=123})} 0 $true
Run-Case 'LUID belongs to another live adapter' {$script:adapters=@([pscustomobject]@{Name='Ethernet';InterfaceGuid='other';NetLuid=14918723588587520})} 0 $true
Run-Case 'First single alternate is reclaimed' {$script:store[0].LocalPort=@('18771')} 2
Run-Case 'Second single alternate is reclaimed' {$script:store[0].LocalPort=@('28771')} 2
Run-Case 'Multiple ports never match the program rule' {$script:store[0].LocalPort=@('8771','18771')} 0 $true
Run-Case 'Unexpected TCP port is preserved' {$script:store[0].LocalPort=@('37000')} 0 $true
Run-Case 'mDNS may not use an alternate TCP port' {$script:store[1].LocalPort=@('18771')} 0 $true
Run-Case 'Busy alternate stays protected' {$script:store[0].LocalPort=@('18771'); $script:listeners=@([pscustomobject]@{LocalPort=18771})} 0 $true
Run-Case 'Other ports do not block cleanup' {$script:store[0].LocalPort=@('18771'); $script:listeners=@([pscustomobject]@{LocalPort=8771})} 2
Run-Case 'Receiver still listening' {$script:listeners=@([pscustomobject]@{LocalPort=8771})} 0 $true
foreach($field in @('Program','DisplayName','Direction','Action','Enabled','Profile','EdgeTraversalPolicy','PolicyStoreSourceType','Protocol','LocalPort','RemotePort','LocalAddress','RemoteAddress','InterfaceAlias')) {
    Run-Case "Conflicting second rule $field is preserved atomically" {$script:store[1].$field='unexpected'} 0 $true
}
Run-Case 'Additional remote subnet is not accepted' {$script:store[1].RemoteAddress=@('fe80::/64','Any')} 0 $true
Run-Case 'Additional interface is not accepted' {$script:store[1].InterfaceAlias=@('awdl0','Ethernet')} 0 $true
Run-Case 'Duplicate rule identity' {$script:store+=New-Rule} 0 $true
Run-Case 'Rule changed between discovery and removal' {$script:changeOnRead=2} 0 $true
Run-Case 'Firewall query failure is not absence' {$script:queryFails=$true} 0 $true
Run-Case 'Removal failure cannot report success' {$script:removeFails=$true} 0 $true
Run-Case 'Removal silently did nothing' {$script:removeNoOp=$true} 0 $true

function Run-Configure([string]$name, [scriptblock]$setup, [int]$port = 8771, [int]$writes = 2,
                       [bool]$reject = $false, [int]$permits = 2) {
    Reset-Fixture
    $script:store = @($script:store[2])
    $script:adapters = @([pscustomobject]@{Name='awdl0'; InterfaceGuid='2be941ea-a750-450a-ba41-fdd8df0870b6'; NetLuid=123})
    & $setup
    $inputBefore = [Console]::In
    $outputBefore = [Console]::Out
    $ack = [IO.StringReader]::new(("continue" + [Environment]::NewLine) * $permits)
    $prompts = [IO.StringWriter]::new()
    $errorText = $null
    $result = $null
    try {
        [Console]::SetIn($ack)
        [Console]::SetOut($prompts)
        try { $result = & $recoveryScript -ReceiverPort $port | ConvertFrom-Json } catch { $errorText = $_.Exception.Message }
    } finally {
        [Console]::SetIn($inputBefore)
        [Console]::SetOut($outputBefore)
        $ack.Dispose()
        $prompts.Dispose()
    }
    Require ($script:created.Count -eq $writes) "$name writes $($script:created.Count) expected $writes ($errorText)"
    Require ($script:deleted.Count -eq 0) "$name configure may not delete"
    Require (@($script:store | Where-Object {$_.Name -eq 'Other-App'}).Count -eq 1) "$name must preserve other apps"
    if ($reject) {
        Require ($null -ne $errorText -and $null -eq $result) "$name must not acknowledge startup"
    } else {
        Require ($null -eq $errorText -and $result.configured -eq $port) "$name wrong reply ($errorText)"
        Require ((($prompts.ToString().Trim() -split '\s+') -join ',') -ceq 'TCP,UDP') "$name missing ordered permission gates"
        Require (($script:created -join ',') -ceq 'XiatiaoAirDrop-TCP,XiatiaoAirDrop-mDNS') "$name wrong rules"
        Require ($script:store[1].DisplayName -ceq 'Airdrop for Windows TCP' -and $script:store[2].DisplayName -ceq 'Airdrop for Windows UDP') "$name wrong product labels"
        Require ($script:store[1].LocalPort -eq $port -and $script:store[2].LocalPort -eq 5353) "$name incorrect ports"
    }
    if (-not $reject -or $permits -eq 1) {
        $script:adapters = @()
        $cleanup = & $recoveryScript | ConvertFrom-Json
        Require ($cleanup.removed -eq $writes) "$name rollback must reclaim all authorized writes"
    }
    $script:checks++
    Write-Output "PASS: $name"
}
foreach ($port in @(8771,18771,28771)) { Run-Configure "Configure and recover port $port" {} $port }
Run-Configure 'Reject unsupported port' {} 8772 0 $true
Run-Configure 'Require exactly one active interface' {$script:adapters=@()} 8771 0 $true
Run-Configure 'Duplicate active interface' {$script:adapters+=$script:adapters[0]} 8771 0 $true
Run-Configure 'Renamed active interface lacks awdl0' {$script:adapters[0].Name='other'} 8771 0 $true
Run-Configure 'Conflicting TCP name' {$script:store+=New-Rule} 8771 0 $true
Run-Configure 'Conflicting mDNS name before either write' {$script:store+=New-Rule 'XiatiaoAirDrop-mDNS'} 8771 0 $true
Run-Configure 'Store query failure before write' {$script:queryFails=$true} 8771 0 $true
Run-Configure 'Revoke before first write' {} 8771 0 $true 0
Run-Configure 'Revoke after first write then roll back' {} 8771 1 $true 1
Run-Configure 'Ambiguous rule readback' {$script:duplicateRead=$true} 8771 1 $true
Run-Configure 'Wrong allowed port on active rule' {$script:onCreate={param($r) $r.LocalPort = 18771}} 8771 1 $true
Run-Configure 'Stale LUID cannot verify active rule' {$script:onCreate={param($r) $r.InterfaceAlias='14918723588587520'}} 8771 1 $true
Run-Configure 'Incorrect adapter binding on active rule' {$script:onCreate={param($r) $r.InterfaceAlias='Ethernet'}} 8771 1 $true
Run-Configure 'mDNS creation failure' {$script:onCreate={param($r) if ($r.Protocol -eq 'UDP'){throw 'creation failed'}}} 8771 1 $true
Run-Configure 'mDNS scope differs on readback' {$script:onCreate={param($r) if ($r.Protocol -eq 'UDP'){$r.RemoteAddress='Any'}}} 8771 2 $true
Write-Output "PASS: $script:checks cases; real system changes: 0"
