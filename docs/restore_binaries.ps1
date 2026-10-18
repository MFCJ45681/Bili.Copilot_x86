# Restore x86 native binaries into the source tree.
#
# Usage (from this package root, PowerShell):
#   .\restore_binaries.ps1 -TargetPath "F:\path\to\Bili.Copilot"
#
# NOTE: This file is intentionally ASCII-only. Windows PowerShell 5.1 reads
#       .ps1 as ANSI (GBK on zh-CN) when there is no BOM, which corrupts
#       non-ASCII comments and breaks parsing.

param(
    [Parameter(Mandatory = $true)]
    [string]$TargetPath,

    [string]$BinRoot = $PSScriptRoot
)

$ErrorActionPreference = 'Stop'

$assetsDir = Join-Path $TargetPath 'src\Desktop\BiliCopilot.UI\Assets'
if (-not (Test-Path $assetsDir)) {
    throw "Assets dir not found: $assetsDir"
}

foreach ($name in @('libmpv', 'libvlc', 'ffmpeg')) {
    $src = Join-Path $BinRoot $name
    if (-not (Test-Path $src)) {
        Write-Warning "skip $name (not in package)"
        continue
    }

    $dst = Join-Path $assetsDir $name
    New-Item -ItemType Directory -Force -Path $dst | Out-Null
    Copy-Item -Path (Join-Path $src '*') -Destination $dst -Recurse -Force

    $files = Get-ChildItem $dst -Recurse -File
    $mb = [math]::Round(($files | Measure-Object Length -Sum).Sum / 1MB, 1)
    Write-Host ("OK  {0} -> {1}  ({2} files, {3} MB)" -f $name, $dst, $files.Count, $mb)
}

# Verify key files
$checks = [ordered]@{
    'libmpv\x86\libmpv-2.dll'   = 'mpv engine'
    'libvlc\x86\libvlc.dll'     = 'libVLC binding'
    'libvlc\x86\libvlccore.dll' = 'libVLC core'
    'ffmpeg\x86\ffmpeg.exe'     = 'FFmpeg'
}

Write-Host ''
Write-Host 'Verify:'
$missing = 0
foreach ($rel in $checks.Keys) {
    $p = Join-Path $assetsDir $rel
    if (Test-Path $p) {
        $mb = [math]::Round((Get-Item $p).Length / 1MB, 2)
        Write-Host ("  OK   {0,-32} {1,8} MB  ({2})" -f $rel, $mb, $checks[$rel])
    }
    else {
        Write-Host ("  MISS {0,-32}          ({1})" -f $rel, $checks[$rel])
        $missing++
    }
}

Write-Host ''
Write-Host 'Build command:'
Write-Host '  dotnet publish src\Desktop\BiliCopilot.UI\BiliCopilot.UI.csproj -c Release -f net9.0-windows10.0.22621.0 -r win-x86 -p:Platform=x86'

if ($missing -gt 0) {
    exit 1
}
