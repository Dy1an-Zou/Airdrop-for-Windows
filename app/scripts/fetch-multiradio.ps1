#Requires -Version 7.0
# SPDX-License-Identifier: MIT
# Extract only. Never invoke the installer, drivers, radio daemons or upstream scripts.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDir,
    [Parameter(Mandatory)][string]$InnoExtract,
    [string]$Installer
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$setupUrl = 'https://github.com/zheznanohana/nekodrop/releases/download/v3.6.5/nekodrop-3.6.5-setup.exe'
$setupHash = 'ef189addc16479a93e9b767980e9f7a6f593d9e406b2db5f3537a0ec423ee942'
# Mirrors the original URLs in v3.6.5/rust/crates/nekodrop-core/src/firmware.rs.
$linux = 'https://gitlab.com/kernel-firmware/linux-firmware/-/raw/a1ebb5ad7eae3caca60b8b3db5792cf43339ba58'
$intel = 'https://raw.githubusercontent.com/retropineaple/ForbiddenItlwm/96ff71e0211789239f6fbf6b64ac8e7fd22b41aa/itlwm/firmware'
$archive = [ordered]@{
    'driver\nekodrop_winusb.cat'       = '32c6669f4f7d6d31dda1f9486f7a4cfc3cfb9c184c54c2d377818a6bbefd58a5'
    'driver\nekodrop_winusb.inf'       = '4096533467ff7cef4599de21725b5ae508394e7842dea97fdb282b2315c0c234'
    'driver\winawdl_regproxy.cat'      = '75059d9db15839d0201dda3f47bced43961658cd244ad790d0a15e77b0cb965e'
    'driver\winawdl_regproxy.dll'      = '085a3f2af9fd72bc4df340a4597de2d2aac8437fa3d6dd19fa7ba88aa278cd7f'
    'driver\winawdl_regproxy.inf'      = '8cb0db988d5e4daf025699f3aee76fd44e727bf541b329d1f26f4092bdd4fd99'
    'licenses\awdld-GPL-3.0.txt'       = '3972dc9744f6499f0f9b2dbf76696f2ae7ad8af9b23dde66d6af86c9dfb36986'
    'licenses\devourer-GPL-2.0.txt'    = '189b1af95d661151e054cea10c91b3d754e4de4d3fecfb074c1fb29476f7167b'
    'licenses\ForbiddenItlwm-GPL-2.0.txt' = '189b1af95d661151e054cea10c91b3d754e4de4d3fecfb074c1fb29476f7167b'
    'licenses\iwlwifi-firmware.txt'    = 'edee3b7b1da4332761a237562a85dcbbbd9b54d55fd715739119037751734a21'
    'licenses\mediatek-firmware.txt'   = 'a90d3f66704d85889945fec5525ea77622549da83aced1aac99828383f8f1805'
    'licenses\mt76-BSD-3-Clause.txt'   = 'af582ffa2743b107ad1ab90aa2ca52f77914d1dba6f436cac3879302c663af02'
    'licenses\nekodrop-GPL-2.0.txt'    = '189b1af95d661151e054cea10c91b3d754e4de4d3fecfb074c1fb29476f7167b'
    'licenses\qca-wcn7850-firmware.txt' = '515bf4c9d620a87458e4447fe01a0e9bc384d1c3e0037cc4c3d2037b1ff25525'
    'licenses\rtlwifi-firmware.txt'    = 'a61351665b4f264f6c631364f85b907d8f8f41f8b369533ef4021765f9f3b62e'
    'licenses\wcn7850-core-ISC.txt'    = '1451789567a1ee0428b46a7e3ac03e276a17e07c610209c4ac55b0f82a24d056'
    'licenses\winawdl-MIT.txt'         = 'f5127694688cdcbd343a711a7628ce77a731de60800e2f5b8ec2ff8269cd4a12'
    'licenses\wintun.txt'             = '183adac21e7d96c508c8fd34d394b7b6708bc81564ad1bad61ab66143a008cd2'
}

function Assert-OrdinaryPath([string]$Path) {
    $item = [IO.FileInfo]::new($Path)
    while ($null -ne $item) {
        $attributes = [int]$item.Attributes
        if ($attributes -ne -1 -and ($attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Refusing linked path: $($item.FullName)"
        }
        $item = [IO.Directory]::GetParent($item.FullName)
    }
}

function Test-PinnedFile([string]$Path, [string]$Hash) {
    Assert-OrdinaryPath $Path
    if ($Hash -notmatch '\A[0-9a-f]{64}\z') { throw "Invalid SHA-256 for $Path" }
    if (-not (Test-Path -LiteralPath $Path)) { return $false }
    if (-not [IO.File]::Exists($Path) -or (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ine $Hash) {
        throw "SHA-256 mismatch, refusing to overwrite: $Path"
    }
    return $true
}

function Publish-PinnedFile([string]$Source, [string]$Destination, [string]$Hash) {
    if (-not (Test-PinnedFile $Source $Hash)) { throw "Missing file: $Source" }
    Assert-OrdinaryPath $Destination
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Destination)) | Out-Null
    [IO.File]::Move($Source, $Destination) # No replacement, including files created after preflight.
}

function Get-VerifiedInputs([string]$Work, [string[]]$Names) {
    # Run only UserUnknownFactor/innoextract_win 670, isolated with its pinned dependency.
    $tool = Join-Path $Work 'innoextract.exe'
    $dll = Join-Path $Work 'libbz2-1.dll'
    $sourceDll = Join-Path ([IO.Path]::GetDirectoryName($InnoExtract)) 'libbz2-1.dll'
    Assert-OrdinaryPath $InnoExtract
    Assert-OrdinaryPath $sourceDll
    [IO.File]::Copy($InnoExtract, $tool)
    [IO.File]::Copy($sourceDll, $dll)
    if (-not (Test-PinnedFile $tool '0dab51583e403970065db49f87a6a2bf683ab6ebfdf27bede2bf633dd232a1a2') -or
        -not (Test-PinnedFile $dll 'b79cd3a7102e359ef6324e98966a67939e58ec2b651ae2847cae84a4dfa453f7')) {
        throw 'Missing innoextract 670 or libbz2-1.dll'
    }
    $setup = Join-Path $Work 'nekodrop-3.6.5-setup.exe'
    if ($Installer) { [IO.File]::Copy($Installer, $setup) }
    else { Invoke-WebRequest -Uri $setupUrl -OutFile $setup -TimeoutSec 180 -MaximumRetryCount 2 }
    if (-not (Test-PinnedFile $setup $setupHash)) { throw 'Missing setup archive' }
    $start = [Diagnostics.ProcessStartInfo]::new($tool)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WorkingDirectory = $Work
    foreach ($option in @('--silent', '--extract', '--output-dir', $Work)) { $start.ArgumentList.Add($option) }
    foreach ($name in $Names) {
        $start.ArgumentList.Add('--include')
        $start.ArgumentList.Add("tmp\nekodrop-stage\$name")
    }
    $start.ArgumentList.Add($setup)
    $process = [Diagnostics.Process]::Start($start)
    try {
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) { throw "innoextract failed ($($process.ExitCode))" }
    } finally { $process.Dispose() }
}

if (-not [IO.Path]::IsPathFullyQualified($InnoExtract)) { throw '-InnoExtract must be an absolute path.' }
if ($Installer) {
    $Installer = [IO.Path]::GetFullPath($Installer, $PWD.ProviderPath)
    if (-not (Test-PinnedFile $Installer $setupHash)) { throw "Missing installer: $Installer" }
}
$root = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($OutputDir, $PWD.ProviderPath))
Assert-OrdinaryPath $root
$bundle = Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\src\Xiatiao\RadioBundle.json') -Raw -Encoding utf8 |
    ConvertFrom-Json -AsHashtable
if ($bundle.version -cne 'nekodrop-v3.6.5' -or !$bundle.files.Count -or !$bundle.firmware.Count) {
    throw 'Expected NekoDrop v3.6.5 radio bundle.'
}
foreach ($name in $bundle.files.Keys) {
    if ($name -cmatch '\A(?:awdld\.exe|wintun\.dll)\z') { $archive["awdl\$name"] = $bundle.files[$name] }
    elseif ($name -cmatch '\Anekodrop-radio(?:-[a-z0-9]+)?\.exe\z') { $archive["radio\$name"] = $bundle.files[$name] }
    else { throw "Unexpected native file: $name" }
}

# Preflight every cached destination before fetching anything. Reuse exact matches.
$needed = [ordered]@{}
foreach ($name in $archive.Keys) {
    $target = Join-Path $root ($name -replace '^(radio|awdl)\\', 'runtime\')
    if (-not (Test-PinnedFile $target $archive[$name])) { $needed[$name] = $target }
}
$downloads = [ordered]@{}
foreach ($name in $bundle.firmware.Keys) {
    $info = $bundle.firmware[$name]
    if ($name -cnotmatch '\A[A-Za-z0-9][A-Za-z0-9_.-]*\.(bin|ucode|pnvm)\z') { throw "Invalid firmware name: $name" }
    $url = "$intel/$name"
    if ($info.Contains('linux')) {
        if ($info.linux -cnotmatch '\A(?:[A-Za-z0-9][A-Za-z0-9_.-]*/)+[A-Za-z0-9_.-]+\z' -or
            [IO.Path]::GetFileName($info.linux) -cne $name) { throw "Invalid linux-firmware path: $name" }
        $url = "$linux/$($info.linux)"
    }
    if (-not (Test-PinnedFile (Join-Path $root "runtime\firmware\$name") $info.sha256)) {
        $downloads[$name] = $url
    }
}
$sourceNote = @(
    'NekoDrop v3.6.5 native radio and AWDL components. Drivers included for reference only.'
    $setupUrl
    "SHA-256 $setupHash"
    'https://github.com/zheznanohana/nekodrop/tree/v3.6.5'
    'https://github.com/zheznanohana/nekodrop/blob/v3.6.5/scripts/fetch-deps.ps1'
    'https://github.com/zheznanohana/nekodrop/blob/v3.6.5/rust/crates/nekodrop-core/src/firmware.rs'
    $intel
    $linux
    'Extractor: https://github.com/UserUnknownFactor/innoextract_win/releases/tag/670'
) -join [char]10
$notePath = Join-Path $root 'provenance.txt'
Assert-OrdinaryPath $notePath
if ((Test-Path -LiteralPath $notePath) -and [IO.File]::ReadAllText($notePath) -cne $sourceNote) {
    throw "Different provenance, refusing to overwrite: $notePath"
}

$work = Join-Path $root ('.fetch-' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($work) | Out-Null
try {
    Assert-OrdinaryPath $work
    if ($needed.Count) {
        Get-VerifiedInputs $work $needed.Keys
        foreach ($name in $needed.Keys) {
            Publish-PinnedFile (Join-Path $work "tmp\nekodrop-stage\$name") $needed[$name] $archive[$name]
        }
    }
    foreach ($name in $downloads.Keys) {
        $part = Join-Path $work $name
        Invoke-WebRequest -Uri $downloads[$name] -OutFile $part -TimeoutSec 120 -MaximumRetryCount 2
        Publish-PinnedFile $part (Join-Path $root "runtime\firmware\$name") $bundle.firmware[$name].sha256
    }
    if (-not (Test-Path -LiteralPath $notePath)) {
        $part = Join-Path $work 'provenance.txt'
        [IO.File]::WriteAllText($part, $sourceNote)
        [IO.File]::Move($part, $notePath)
    }
} finally {
    Assert-OrdinaryPath $work
    $resolved = (Resolve-Path -LiteralPath $work).ProviderPath
    if ($resolved -ine $work -or [IO.Path]::GetDirectoryName($resolved) -ine $root -or
        [IO.Path]::GetFileName($resolved) -cnotmatch '\A\.fetch-[0-9a-f]{32}\z' -or
        (Get-ChildItem -LiteralPath $resolved -Force -Recurse -Attributes ReparsePoint)) {
        throw "Refusing unexpected scratch tree: $work"
    }
    Remove-Item -LiteralPath $resolved -Force -Recurse
}
[ordered]@{
    version = $bundle.version
    output = $root
    extracted = $needed.Count
    downloadedFirmware = $downloads.Count
    reused = $archive.Count + $bundle.firmware.Count - $needed.Count - $downloads.Count
    installed = $false
} | ConvertTo-Json
