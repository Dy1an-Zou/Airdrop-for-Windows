# SPDX-License-Identifier: MIT
# Embedded, read-only. Return IDs (not display names) and driver metadata.
param([switch]$Verify)
$ErrorActionPreference = 'Stop'
$proxy = '{42C93386-3172-4834-9A73-D5DBE38443F8}'
$usbClass = '{88BAE032-5A81-49F0-BC3D-A4FF138216D6}'
$devices = @(Get-CimInstance Win32_PnPEntity -Filter 'Present=TRUE' -ErrorAction Stop)
$entries = @(foreach ($d in $devices) {
    $id = [string]$d.PNPDeviceID
    $pci = $d.ClassGuid -eq $proxy
    $usb = $id -match '^USB\\VID_(2357&PID_0150|0BDA&PID_C811|0BDA&PID_C820&MI_02)\\'
    if (-not ($pci -or $usb -or $d.Service -eq 'mt7925_bringup' -or
        ($id -match '^PCI\\VEN_(8086|10EC|14C3|0B48|17CB)&DEV_' -and $d.PNPClass -eq 'Net' -and
            $d.CompatibleID -contains 'PCI\CC_0280'))) { continue }
    $bound = $pci -or ($usb -and ($d.Service -eq 'WinUSB' -or $d.ClassGuid -eq $usbClass))
    $inf = $null
    $interfaces = @()
    if ($Verify -and $bound) {
        $oem = (Get-PnpDeviceProperty -InstanceId $id -KeyName DEVPKEY_Device_DriverInfPath -ErrorAction Stop).Data
        if ($oem -notmatch '^oem[0-9]+\.inf$') { throw 'Missing dedicated driver package.' }
        # DISM may emit a detail row per supported device for the same INF.
        $paths = @(Get-WindowsDriver -Online -Driver $oem -ErrorAction Stop |
            ForEach-Object { [string]$_.OriginalFileName } | Sort-Object -Unique)
        if ($paths.Count -ne 1 -or [string]::IsNullOrWhiteSpace($paths[0])) { throw 'Ambiguous driver package.' }
        $inf = $paths[0]
        if ($usb) {
            $key = 'HKLM:\SYSTEM\CurrentControlSet\Enum\' + $id + '\Device Parameters'
            $interfaces = @((Get-ItemProperty -LiteralPath $key -Name DeviceInterfaceGUIDs -ErrorAction Stop).DeviceInterfaceGUIDs)
        }
    }
    [ordered]@{
        Instance = $id
        Hardware = @($d.HardwareID)
        ClassGuid = [string]$d.ClassGuid
        Service = [string]$d.Service
        Status = [string]$d.Status
        Problem = $d.ConfigManagerErrorCode
        Inf = $inf
        Interfaces = $interfaces
    }
})
$canLock = $false
$busy = $false
if ($Verify) {
    $priv = & (Join-Path ([Environment]::SystemDirectory) 'whoami.exe') /priv /fo csv /nh
    if ($LASTEXITCODE -ne 0) { throw 'Cannot read account privileges.' }
    $canLock = [bool]($priv -match 'SeLockMemoryPrivilege')
    $busy = @(Get-CimInstance Win32_Service -Filter "Name='NekoDropService'" -ErrorAction Stop |
        Where-Object { $_.State -ne 'Stopped' }).Count -gt 0
}
# libusb opens by VID:PID. Count physical C820 parents separately from MI_02.
$parents = @($devices | Where-Object { $_.PNPDeviceID -match '^USB\\VID_0BDA&PID_C820\\' }).Count
$bt = @($devices | Where-Object { $_.PNPDeviceID -match '^USB\\VID_0BDA&PID_C820&MI_00\\' -and $_.ConfigManagerErrorCode -ne 22 }).Count
@{ Devices = $entries; LockMemory = $canLock; Busy = $busy; C820Parents = $parents; C820Bluetooth = $bt } |
    ConvertTo-Json -Depth 5 -Compress
