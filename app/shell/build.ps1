#Requires -Version 7.4
# SPDX-License-Identifier: MIT
# Run as part of the app build. Nothing here registers a package or edits the user's shell.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $OutputDir,
    [string] $ChecksDir,
    [switch] $CheckMutations
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (![Environment]::Is64BitProcess) { throw 'Use x64 PowerShell.' }
$publish = (Get-Item -LiteralPath $OutputDir).FullName
if (!(Test-Path -LiteralPath "$publish\XiatiaoAirDrop.exe" -PathType Leaf)) { throw 'Build the desktop application first.' }
if (!$ChecksDir) { $ChecksDir = Join-Path ([IO.Directory]::GetParent($publish).FullName) 'shell-checks' }
$checks = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($ChecksDir)).FullName
if ($checks -ieq $publish -or $checks.StartsWith("$publish\", [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Keep test executables outside the application payload.'
}
$shell = [IO.Directory]::CreateDirectory("$publish\shell").FullName
$assets = [IO.Directory]::CreateDirectory("$shell\assets").FullName
$compilerLocator = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $compilerLocator -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs -or $LASTEXITCODE) { throw 'MSVC x64 build tools required.' }
$tools = Get-ChildItem -LiteralPath "$vs\VC\Tools\MSVC" -Directory |
    Where-Object { Test-Path -LiteralPath "$($_.FullName)\bin\Hostx64\x64\cl.exe" } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1 -ExpandProperty FullName
$kits = (Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots').KitsRoot10
$sdk = Get-ChildItem -LiteralPath "$kits\Lib" -Directory |
    Where-Object { $_.Name -match '^10\.\d+\.\d+\.\d+$' -and (Test-Path -LiteralPath "$($_.FullName)\um\x64\shell32.lib") -and
        (Test-Path -LiteralPath "$kits\Include\$($_.Name)\um\ShObjIdl.h") } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1 -ExpandProperty Name
if (!$tools -or !$sdk) { throw 'MSVC x64 and Windows SDK required.' }
$compiler = "$tools\bin\Hostx64\x64\cl.exe"
$linker = "$tools\bin\Hostx64\x64\link.exe"
$include = "$kits\Include\$sdk"
$lib = "$kits\Lib\$sdk"
$headers = @("$tools\include", "$include\um", "$include\shared", "$include\ucrt", "$include\winrt")
$cc = @('/nologo', '/std:c++17', '/utf-8', '/permissive-', '/EHsc', '/W4', '/WX', '/O2', '/MT', '/guard:cf',
        '/DUNICODE', '/D_UNICODE', '/DNOMINMAX', '/DWIN32_LEAN_AND_MEAN', '/D_WIN32_WINNT=0x0A00',
        '/DWINVER=0x0A00', '/X', '/external:W0', '/c') + @($headers | ForEach-Object { "/external:I$_" })
$ld = @('/nologo', '/machine:x64', '/incremental:no', '/opt:ref', '/opt:icf', '/dynamicbase', '/nxcompat',
        '/guard:cf', '/brepro', "/libpath:$tools\lib\x64", "/libpath:$lib\um\x64", "/libpath:$lib\ucrt\x64",
        'kernel32.lib', 'ole32.lib', 'shell32.lib', 'shlwapi.lib', 'uuid.lib', 'user32.lib')
function Build-ExplorerBinary([string]$Source, [string]$Destination, [string]$Intermediate, [switch]$Dll) {
    $obj = "$Intermediate.obj"
    & $compiler @cc "/Fo$obj" $Source
    if ($LASTEXITCODE) { throw "MSVC compile failed: $Source" }
    [string[]]$kind = if ($Dll) { @('/dll', "/def:$PSScriptRoot\XiatiaoExplorer.def", "/implib:$Intermediate.lib") }
            else { @('/subsystem:console') }
    & $linker @ld @kind "/out:$Destination" $obj
    if ($LASTEXITCODE) { throw "MSVC link failed: $Destination" }
}

# Prevent project-local object files or library lookups in the source tree.
Push-Location -LiteralPath $checks
try {
    $dll = "$shell\XiatiaoExplorer.dll"
    $probe = "$checks\VerifyExplorer.exe"
    Build-ExplorerBinary "$PSScriptRoot\ExplorerCommand.cpp" $dll "$checks\ExplorerCommand" -Dll
    Build-ExplorerBinary "$PSScriptRoot\VerifyExplorer.cpp" $probe "$checks\VerifyExplorer"
    Copy-Item -LiteralPath "$PSScriptRoot\AppxManifest.xml", "$PSScriptRoot\Register-Explorer.ps1" -Destination $shell
    # Package logos are derived only from the app's own icon.
    Add-Type -AssemblyName System.Drawing
    $source = [Drawing.Image]::FromFile("$publish\assets\xiatiao-airdrop.png")
    try {
        foreach ($size in 44, 50, 150) {
            $file = if ($size -eq 50) { 'StoreLogo.png' } else { "Square$($size)x$($size)Logo.png" }
            $image = [Drawing.Bitmap]::new($size, $size)
            try {
                $g = [Drawing.Graphics]::FromImage($image)
                try {
                    $g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                    $g.DrawImage($source, 0, 0, $size, $size)
                } finally { $g.Dispose() }
                $image.Save("$assets\$file", [Drawing.Imaging.ImageFormat]::Png)
            } finally { $image.Dispose() }
        }
    } finally { $source.Dispose() }
    & $probe --isolated $dll
    if ($LASTEXITCODE) { throw 'Isolated shell activation failed.' }
    if ($CheckMutations) {
        $original = [IO.File]::ReadAllText("$PSScriptRoot\ExplorerCommand.cpp")
        $cases = @(
            @('directory', 'if (state != ECS_ENABLED) return E_INVALIDARG;', 'if (!items) return E_INVALIDARG;', 'folder invocation'),
            @('wrong-file', 'hr = AppendFile(line, path);', 'hr = AppendFile(line, i ? exe.c_str() : path);', 'exact selected file arguments')
        )
        $results = foreach ($case in $cases) {
            $dir = [IO.Directory]::CreateDirectory("$checks\fault-$($case[0])").FullName
            Copy-Item -LiteralPath "$PSScriptRoot\ExplorerCommand.h" -Destination $dir
            $changed = $original.Replace($case[1], $case[2])
            if ($changed -ceq $original) { throw "Unknown guard anchor: $($case[0])" }
            [IO.File]::WriteAllText("$dir\ExplorerCommand.cpp", $changed)
            Build-ExplorerBinary "$dir\ExplorerCommand.cpp" "$dir\XiatiaoExplorer.dll" "$dir\ExplorerCommand" -Dll | Out-Host
            $output = & $probe --isolated "$dir\XiatiaoExplorer.dll" 2>&1 | Out-String
            $rc = $LASTEXITCODE
            $outcome = if (!$rc) { 'missed' } elseif ($rc -eq 1 -and $output.Contains("FAIL: $($case[3])")) { 'caught' } else { 'unviable' }
            [pscustomobject]@{ case=$case[0]; outcome=$outcome; diagnostic=$output.Trim() }
        }
        $results | ConvertTo-Json | Set-Content -LiteralPath "$checks\mutations.json" -Encoding utf8NoBOM
        if (@($results | Where-Object outcome -ne 'caught').Count) { throw 'Check isolated shell fault results.' }
        Write-Output "PASS: $($results.Count) targeted shell faults caught by the expected checks"
    }
} finally { Pop-Location }
