#Requires -Version 7.0
# SPDX-License-Identifier: MIT
# Read-only inventory. No elevation, device binding, network traffic or radio start.
[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$dotnet = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'dotnet\dotnet.exe'
$entry = Join-Path $PSScriptRoot '..\XiatiaoAirDrop.dll'
if (!(Test-Path -LiteralPath $dotnet) -or !(Test-Path -LiteralPath $entry)) {
    throw '请在解压后的完整多网卡包内运行，并安装 .NET Desktop Runtime 10 x64。'
}
$data = & $dotnet $entry --xiatiao-adapters
if ($LASTEXITCODE) { throw '无法读取本机设备。' }
$report = $data | ConvertFrom-Json
if ($report.adapters.Count -eq 0) { Write-Output '未发现候选无线网卡。'; return }
foreach ($card in $report.adapters) {
    $message = if ($card.backend -eq 'mt7925') { '请使用原有 MT7925 专用版' }
        elseif (!$card.backend) { '该设备编号未适配' }
        elseif (!$card.dedicated) { '型号已列入，尚未绑定专用驱动' }
        else { '检测到专用接口，安装前仍需核对驱动版本' }
    [pscustomobject]@{ '型号' = $card.model; '硬件编号' = $card.hardware; '检查结果' = $message }
}
