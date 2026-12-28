# SPDX-License-Identifier: MIT
# Run the embedded inventory source against a fake PnP/DISM surface. No driver is loaded.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
# Run as an embedded script block like the application. A nested -File
# would give the mock functions a different script scope in Windows PowerShell.
$source = Join-Path $PSScriptRoot '..\src\Xiatiao\RadioInventory.ps1'
$probe = [scriptblock]::Create((Get-Content -LiteralPath $source -Raw -Encoding UTF8))
$inf = 'C:\Windows\System32\DriverStore\FileRepository\fixture_amd64_test\nekodrop_winusb.inf'
$script:paths = @($inf, $inf.ToUpperInvariant(), $inf)
$script:card = [pscustomobject]@{
    PNPDeviceID = 'USB\VID_0BDA&PID_C820&MI_02\CANDIDATE'
    HardwareID = @('USB\VID_0BDA&PID_C820&REV_0200&MI_02', 'USB\VID_0BDA&PID_C820&MI_02')
    Service = 'WinUSB'; Status = 'OK'; ConfigManagerErrorCode = 0; PNPClass = 'USBDevice'
    ClassGuid = '{88BAE032-5A81-49F0-BC3D-A4FF138216D6}'
}
$script:parent = $script:card.PSObject.Copy()
$script:parent.PNPDeviceID = 'USB\VID_0BDA&PID_C820\PHYSICAL'
$script:parent.Service = 'usbccgp'
$script:bt = $script:card.PSObject.Copy()
$script:bt.PNPDeviceID = 'USB\VID_0BDA&PID_C820&MI_00\BLUETOOTH'
$script:bt.Service = 'BTHUSB'
$script:bt.ConfigManagerErrorCode = 22
$script:devices = @($script:card, $script:bt, $script:parent)
$script:busy = $false
$script:infQueries = 0
function Get-CimInstance {
    [CmdletBinding()]param([Parameter(Position=0)]$ClassName, $Filter)
    if ($ClassName -eq 'Win32_PnPEntity' -and $Filter -eq 'Present=TRUE') { $script:devices; return }
    if ($ClassName -eq 'Win32_Service' -and $Filter -eq "Name='NekoDropService'") {
        if ($script:busy) { [pscustomobject]@{State='Running'} }
        return
    }
    throw 'Unexpected CIM request'
}
function Get-PnpDeviceProperty {
    [CmdletBinding()]param($InstanceId, $KeyName)
    if ($InstanceId -ne $script:card.PNPDeviceID -or $KeyName -ne 'DEVPKEY_Device_DriverInfPath') {
        throw 'Wrong interface queried'
    }
    [pscustomobject]@{ Data = 'oem42.inf' }
}
function Get-WindowsDriver {
    [CmdletBinding()]param([switch]$Online, $Driver)
    if (-not $Online -or $Driver -ne 'oem42.inf') { throw 'Wrong INF queried' }
    $script:infQueries++
    foreach ($path in $script:paths) { [pscustomobject]@{ OriginalFileName = $path } }
}
function Get-ItemProperty {
    [CmdletBinding()]param($LiteralPath, $Name)
    if ($Name -ne 'DeviceInterfaceGUIDs' -or $LiteralPath -notlike '*&MI_02\CANDIDATE\Device Parameters') {
        throw 'Wrong USB registry path'
    }
    [pscustomobject]@{ DeviceInterfaceGUIDs = @('{F1524FB8-F010-49B1-908D-EAAEF1A5261C}') }
}
$seen = & $probe | ConvertFrom-Json
if ($seen.Devices.Count -ne 1 -or $script:infQueries -ne 0) { throw 'Inventory should be passive' }
$got = & $probe -Verify | ConvertFrom-Json
if ($got.Devices.Count -ne 1 -or $got.Devices[0].Inf -ine $inf -or $got.Devices[0].Hardware.Count -ne 2 -or
    $got.Devices[0].Interfaces.Count -ne 1 -or $got.C820Parents -ne 1 -or $got.C820Bluetooth -ne 0 -or $got.Busy) {
    throw 'Composite USB inventory or DISM detail aggregation failed'
}
$script:bt.ConfigManagerErrorCode = 0
$script:busy = $true
$got = & $probe -Verify | ConvertFrom-Json
if ($got.C820Bluetooth -ne 1 -or !$got.Busy) { throw 'Occupancy not reported' }
$script:paths = @($inf, $inf.Replace('fixture','another'))
try { & $probe -Verify | Out-Null; throw 'Accepted two driver locations' }
catch { if ($_.Exception.Message -notmatch 'Ambiguous driver package') { throw } }
$wired = $script:card.PSObject.Copy()
$wired.ClassGuid = '{4D36E972-E325-11CE-BFC1-08002BE10318}'
$wired.Service = 'e2fnexpress'
$wired.PNPClass = 'Net'
$wired.PNPDeviceID = 'PCI\VEN_8086&DEV_125C&SUBSYS_88671043&REV_04\ETHERNET'
$wired | Add-Member NoteProperty CompatibleID @('PCI\CC_020000', 'PCI\CC_0200')
$wireless = $wired.PSObject.Copy()
$wireless.Service = 'Netwtw10'
$wireless.PNPDeviceID = 'PCI\VEN_8086&DEV_2725&SUBSYS_00248086&REV_1A\WIRELESS'
$wireless.CompatibleID = @('PCI\CC_028000', 'PCI\CC_0280')
$script:devices = @($wired, $wireless)
$filtered = & $probe | ConvertFrom-Json
if ($filtered.Devices.Count -ne 1 -or $filtered.Devices[0].Instance -ne $wireless.PNPDeviceID) {
    throw 'Must display the wireless adapter and ignore wired Ethernet'
}
$script:devices = @()
$empty = & $probe | ConvertFrom-Json
if ($empty.Devices.Count -ne 0) { throw 'Empty list was not preserved' }
Write-Output 'PASS: inventory, unique registry interface, duplicate DISM rows, conflicts and missing devices'
