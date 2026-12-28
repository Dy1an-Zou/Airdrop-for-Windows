#Requires -Version 5.1
# SPDX-License-Identifier: MIT
# Run in the installing user's x64 Windows PowerShell. No system settings, certificate or other verbs are changed.
[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('Install','Verify','Uninstall')][string]$Action)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (![Environment]::Is64BitProcess) { throw 'Use 64-bit Windows PowerShell.' }
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'XiatiaoAirDrop'
if ($PSScriptRoot -ine "$root\shell") { throw 'Run the copy installed in Program Files.' }
$exe = "$root\XiatiaoAirDrop.exe"
$manifest = "$PSScriptRoot\AppxManifest.xml"
$packageName = 'XiatiaoAirDrop.Explorer'
$publisher = 'CN=XiatiaoAirDrop'
$classId = [guid]'BEE0F6E5-4E1B-4E01-8849-96220A022F5A'
$verbKey = 'Software\Classes\*\shell\XiatiaoAirDrop.Send'
$title = '隔空投送'
$prefs = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'XiatiaoAirDrop\settings.json'
if (Test-Path -LiteralPath $prefs -PathType Leaf) {
    try {
        $profileSettings = Get-Content -LiteralPath $prefs -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($profileSettings.Language -cin 'en','en-US') { $title = 'AirDrop' }
    } catch { Write-Verbose 'Using the default menu language.' }
}
$icon = '"' + $exe + '",0'
$command = '"' + $exe + '" --send-files "%1"'
$cu = [Microsoft.Win32.Registry]::CurrentUser

$install = Get-Content -LiteralPath "$root\installation.json" -Encoding UTF8 -Raw | ConvertFrom-Json
if ($install.schema -ne 'xiatiao.install.v1' -or $install.installRoot -ine $root -or
    $install.ownerSid -ne [Security.Principal.WindowsIdentity]::GetCurrent().User.Value) {
    throw 'Shell registration belongs to the installing user.'
}
if ($Action -ne 'Uninstall') {
    $inventory = "$root\runtime-manifest.json"
    if ((Get-FileHash -LiteralPath $inventory -Algorithm SHA256).Hash -ine $install.manifestSha256) {
        throw 'Invalid installed runtime inventory.'
    }
    $files = (Get-Content -LiteralPath $inventory -Encoding UTF8 -Raw | ConvertFrom-Json).files
    foreach ($name in 'XiatiaoAirDrop.exe','shell/AppxManifest.xml','shell/Register-Explorer.ps1','shell/XiatiaoExplorer.dll',
                      'shell/assets/StoreLogo.png','shell/assets/Square44x44Logo.png','shell/assets/Square150x150Logo.png') {
        $path = Join-Path $root $name
        if (((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ine $files.$name) {
            throw "Invalid installed shell file: $name"
        }
    }
}

function Get-XiatiaoPackage {
    $packages = @(Get-AppxPackage -Name $packageName -ErrorAction Stop)
    if (!$packages.Count) { return }
    $pkg = $packages[0]
    if ($packages.Count -ne 1 -or $pkg.Name -ne $packageName -or $pkg.Publisher -ne $publisher -or
        !$pkg.IsDevelopmentMode -or $pkg.InstallLocation.TrimEnd('\') -notin @($PSScriptRoot, $root)) {
        throw 'Refusing to change an unrelated or signed package.'
    }
    return $pkg
}

function Assert-XiatiaoPackage($Package) {
    [xml]$xml = Get-AppxPackageManifest -Package $Package.PackageFullName -ErrorAction Stop
    [xml]$expected = [IO.File]::ReadAllText($manifest)
    $app = $xml.SelectSingleNode("//*[local-name()='Application' and @Id='XiatiaoAirDrop' and @Executable='XiatiaoAirDrop.exe']")
    if (!$app -or $Package.IsPartiallyStaged -or [string]$Package.Status -ne 'Ok') {
        throw 'The registered shell application is missing or incomplete.'
    }
    $server = $app.SelectSingleNode(".//*[local-name()='Extension' and @Category='windows.comServer']/*[local-name()='ComServer']/*[local-name()='SurrogateServer']/*[local-name()='Class']")
    $verb = $app.SelectSingleNode(".//*[local-name()='Extension' and @Category='windows.fileExplorerContextMenus']/*[local-name()='FileExplorerContextMenus']/*[local-name()='ItemType' and @Type='*']/*[local-name()='Verb']")
    if ([version]$Package.Version -ne [version]$expected.Package.Identity.Version -or
        !$server -or !$verb -or [guid]$server.Id -ne $classId -or $server.Path -ine 'shell\XiatiaoExplorer.dll' -or
        $verb.Id -ne 'XiatiaoAirDrop' -or [guid]$verb.Clsid -ne $classId) {
        throw 'The registered shell package does not match this version.'
    }
}

function Assert-XiatiaoCommand {
    # Only QueryInterface here. The native probe can also check title, icon and states without calling Invoke.
    $iid = [guid]'A08CE4D0-FA25-44AB-B57C-C7B1C323E0B9'
    $unknown = $iface = [IntPtr]::Zero
    $instance = [Activator]::CreateInstance([Type]::GetTypeFromCLSID($classId, $true))
    try {
        $unknown = [Runtime.InteropServices.Marshal]::GetIUnknownForObject($instance)
        $hr = [Runtime.InteropServices.Marshal]::QueryInterface($unknown, [ref]$iid, [ref]$iface)
        if ($hr -ne 0 -or $iface -eq [IntPtr]::Zero) { throw "IExplorerCommand unavailable ($hr)." }
    } finally {
        if ($iface -ne [IntPtr]::Zero) { [void][Runtime.InteropServices.Marshal]::Release($iface) }
        if ($unknown -ne [IntPtr]::Zero) { [void][Runtime.InteropServices.Marshal]::Release($unknown) }
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($instance)
    }
}

function Test-XiatiaoClassic {
    $verb = $cu.OpenSubKey($verbKey)
    if (!$verb) { return $false }
    try {
        $sub = $verb.OpenSubKey('command')
        try {
            if ($verb.GetValue('XiatiaoOwner') -ine $root -or $verb.GetValue('') -cnotin '隔空投送','AirDrop' -or
                $verb.GetValue('Icon') -ine $icon -or $verb.GetValue('MultiSelectModel') -ne 'Document' -or
                $verb.ValueCount -ne 4 -or $verb.SubKeyCount -ne 1 -or !$sub -or
                $sub.GetValue('') -ine $command -or $sub.ValueCount -ne 1 -or $sub.SubKeyCount -ne 0) {
                throw 'Refusing to change an unrelated or modified context menu.'
            }
            return $true
        } finally { if ($sub) { $sub.Dispose() } }
    } finally { $verb.Dispose() }
}

function Remove-XiatiaoClassic {
    if (Test-XiatiaoClassic) {
        $cu.DeleteSubKey("$verbKey\command")
        $cu.DeleteSubKey($verbKey)
    }
}

function Install-XiatiaoClassic {
    if (Test-XiatiaoClassic) {
        $existing = $cu.OpenSubKey($verbKey, $true)
        try { $existing.SetValue('', $title) } finally { $existing.Dispose() }
        return
    }
    $verb = $cu.CreateSubKey($verbKey)
    try {
        $verb.SetValue('XiatiaoOwner', $root)
        $verb.SetValue('', $title)
        $verb.SetValue('Icon', $icon)
        $verb.SetValue('MultiSelectModel', 'Document')
        $sub = $verb.CreateSubKey('command')
        try { $sub.SetValue('', $command) } finally { $sub.Dispose() }
    } finally { $verb.Dispose() }
}

$pkg = Get-XiatiaoPackage
$classic = Test-XiatiaoClassic
$reason = $null
if ($Action -eq 'Uninstall') {
    if ($pkg) { Remove-AppxPackage -Package $pkg.PackageFullName -ErrorAction Stop }
    if ($classic) { Remove-XiatiaoClassic }
    if ((Get-XiatiaoPackage) -or (Test-XiatiaoClassic)) { throw 'Menu removal failed.' }
    [ordered]@{ menu='none'; removed=[bool]($pkg -or $classic) } | ConvertTo-Json -Compress
    return
}

$verified = $false
if ($Action -eq 'Install') {
    if ($pkg) {
        try { Assert-XiatiaoPackage $pkg; $verified = $true }
        catch { $reason = $_.Exception.Message }
    }
    if (!$verified) {
        $developerMode = [Microsoft.Win32.Registry]::GetValue(
            'HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock','AllowDevelopmentWithoutDevLicense',0)
        if ([Environment]::OSVersion.Version.Build -ge 22000 -and $developerMode -eq 1) {
            try {
                Add-AppxPackage -Register -Path $manifest -ExternalLocation $root -ErrorAction Stop
            } catch { $reason = $_.Exception.Message }
            $pkg = Get-XiatiaoPackage
        } else { $reason = 'Windows 11 development registration unavailable.' }
    }
    if (!$pkg) { Install-XiatiaoClassic }
}
if ($pkg) {
    if (!$verified) { Assert-XiatiaoPackage $pkg }
    # The installer writes package metadata under Program Files. An elevated token
    # cannot reliably see the user's per-user COM class (REGDB_E_CLASSNOTREG).
    # Only report COM success after actual activation in Explorer's user context.
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    $elevated = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (!$elevated) { Assert-XiatiaoCommand }
    elseif ($Action -eq 'Verify') { throw 'Run Verify from a non-elevated Windows PowerShell session.' }
    if ($classic) {
        if ($Action -eq 'Verify') { throw 'Duplicate classic context menu.' }
        Remove-XiatiaoClassic
    }
    [ordered]@{ menu='modern'; package=$pkg.PackageFullName; comVerified=(!$elevated); title=$title } | ConvertTo-Json -Compress
} elseif (Test-XiatiaoClassic) {
    $registered = $cu.OpenSubKey($verbKey)
    try { if ($registered.GetValue('') -cne $title) { throw 'Classic menu language does not match the saved preference.' } }
    finally { $registered.Dispose() }
    [ordered]@{ menu='classic'; comVerified=$false; title=$title; fallbackReason=$reason } | ConvertTo-Json -Compress
} else { throw 'No installed AirDrop context menu.' }
