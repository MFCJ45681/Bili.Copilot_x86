# pack_0.0.10.0.ps1 - package the libVLC-based x86 build of Bili.Copilot.
# ASCII only: Windows PowerShell 5.1 decodes BOM-less script files as GBK, so any
# non-ASCII character would corrupt the parser. Keep every string plain ASCII.
$ErrorActionPreference = 'Stop'

$Repo = 'F:\Users\Administrator\Desktop\WorkBuddy\Bili.Copilot'
$OutRoot = 'F:\Users\Administrator\Desktop\WorkBuddy\msix-output\BiliCopilot.UI_0.0.10.0_x86_Publish_Test'
$Msix = Join-Path $OutRoot 'BiliCopilot.UI_0.0.10.0_x86_Publish.msix'
$Mapping = Join-Path $OutRoot 'BiliCopilot.UI_0.0.10.0_x86.mapping.txt'
$Recipe = Join-Path $Repo '_build\x86\Release\BiliCopilot.UI\bin\BiliCopilot.UI.build.appxrecipe'
$PublishExe = Join-Path $Repo 'src\Desktop\BiliCopilot.UI\bin\x86\Release\net9.0-windows10.0.22621.0\win-x86\publish\BiliCopilot.UI.exe'
$MakeAppx = 'C:\Program Files (x86)\Windows Kits\10\bin\10.0.22621.0\x64\makeappx.exe'
$SignTool = 'C:\Program Files (x86)\Windows Kits\10\bin\10.0.22621.0\x64\signtool.exe'
$SevenZip = 'C:\Program Files\7-Zip\7z.exe'
$Iscc = 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'
$Thumb = '7BD543C2CE5081B838D82C44A757C51D8AB12D2E'
$Setup = 'F:\Users\Administrator\Desktop\WorkBuddy\installer-output\BiliCopilot_x86_Setup.exe'

Write-Host '=== [1/6] sanity checks ==='
if (-not (Test-Path -LiteralPath $PublishExe)) { throw "publish exe missing: $PublishExe" }
$exeInfo = Get-Item -LiteralPath $PublishExe
$exeAge = ((Get-Date) - $exeInfo.LastWriteTime).TotalMinutes
Write-Host ("publish exe: {0:N0} bytes, {1}, age {2:N1} min" -f $exeInfo.Length, $exeInfo.LastWriteTime, $exeAge)
if ($exeAge -gt 180) { throw 'publish exe is stale (older than 180 minutes)' }
if (-not (Test-Path -LiteralPath $Recipe)) { throw "appxrecipe missing: $Recipe" }
$recipeInfo = Get-Item -LiteralPath $Recipe
Write-Host ("appxrecipe: {0}, {1:N0} bytes" -f $recipeInfo.LastWriteTime, $recipeInfo.Length)
$recipeAge = ((Get-Date) - $recipeInfo.LastWriteTime).TotalMinutes
if ($recipeAge -gt 180) { throw 'appxrecipe is stale (older than 180 minutes)' }
# The recipe is emitted during the build phase, before ilc links the AOT exe, so it is
# normally a few minutes OLDER than the publish exe. Freshness of the exe itself is what
# matters (checked above and via the sha256 comparison after packing).
if ($recipeInfo.LastWriteTime -lt $exeInfo.LastWriteTime) {
    Write-Host 'note: appxrecipe predates the AOT exe by design (build phase runs before ilc)'
}
New-Item -ItemType Directory -Force -Path $OutRoot | Out-Null

Write-Host '=== [2/6] gen_mapping ==='
Push-Location $Repo
$mappingOut = & python 'scripts\gen_mapping.py' $Recipe $Mapping 2>&1
Pop-Location
$mappingOut | ForEach-Object { Write-Host $_ }
$txt = ($mappingOut | Out-String)
if ($txt -notmatch 'main exe ->') { throw 'gen_mapping did not print the main exe line' }
if ($txt -notmatch 'wrote (\d+) file entries') { throw 'gen_mapping did not print the entry count' }
$entryCount = [int]$Matches[1]
Write-Host ("mapping entry count reported by gen_mapping: {0}" -f $entryCount)
if ($entryCount -lt 950) { throw "mapping entry count too low: $entryCount" }
if ($txt -match 'main exe -> ([^\r\n]+)') {
    $reportedExe = $Matches[1].Trim()
    $expectedExe = $PublishExe.Replace('\', '/')
    if ($reportedExe -ne $expectedExe) { throw "main exe mismatch: reported=$reportedExe expected=$expectedExe" }
    Write-Host "main exe points to the fresh publish output: $reportedExe"
}

$lines = Get-Content -LiteralPath $Mapping | Where-Object { $_ -match '^\s*"' }
$missing = 0
foreach ($line in $lines) {
    $parts = $line.Split('"')
    $src = $parts[1]
    if (-not (Test-Path -LiteralPath $src)) {
        $missing++
        Write-Host "MISSING SOURCE: $src"
    }
}
if ($missing -gt 0) { throw "$missing mapping source files are missing" }
if (-not (Select-String -LiteralPath $Mapping -Pattern 'Assets\\libvlc\\x86\\libvlc.dll' -Quiet)) { throw 'libvlc.dll is not in the mapping' }
if (-not (Select-String -LiteralPath $Mapping -Pattern 'Assets\\libvlc\\x86\\plugins\\' -Quiet)) { throw 'libvlc plugins are not in the mapping' }
if (-not (Select-String -LiteralPath $Mapping -Pattern 'LibVLCSharp.dll' -Quiet)) { throw 'LibVLCSharp.dll is not in the mapping' }
Write-Host ("mapping ok: {0} file entries; main exe, libvlc.dll, plugins and LibVLCSharp.dll present" -f $lines.Count)

Write-Host '=== [3/6] makeappx ==='
if (Test-Path -LiteralPath $Msix) { Remove-Item -LiteralPath $Msix -Force }
& $MakeAppx pack /f $Mapping /p $Msix /o
if ($LASTEXITCODE -ne 0) { throw "makeappx failed with exit code $LASTEXITCODE" }
$msixInfo = Get-Item -LiteralPath $Msix
Write-Host ("msix: {0:N0} bytes ({1:N1} MB)" -f $msixInfo.Length, ($msixInfo.Length / 1MB))

Write-Host '=== [4/6] verify package payload ==='
$tmp = Join-Path $env:TEMP ('msixverify_' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
    & $SevenZip e $Msix "-o$tmp" 'BiliCopilot.UI.exe' -y | Out-Null
    $packed = Join-Path $tmp 'BiliCopilot.UI.exe'
    if (-not (Test-Path -LiteralPath $packed)) { throw 'could not extract BiliCopilot.UI.exe from the msix' }
    $srcHash = (Get-FileHash -LiteralPath $PublishExe -Algorithm SHA256).Hash
    $pkgHash = (Get-FileHash -LiteralPath $packed -Algorithm SHA256).Hash
    Write-Host ("publish exe sha256: {0}" -f $srcHash)
    Write-Host ("packed  exe sha256: {0}" -f $pkgHash)
    if ($srcHash -ne $pkgHash) { throw 'packed exe does not match the publish exe' }
    Write-Host 'OK: package contains the freshly built exe (sha256 match)'
} finally {
    if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force }
}
& $SevenZip l $Msix | Select-String -Pattern 'libvlc.dll|libvlccore.dll|libgnutls_plugin|LibVLCSharp' | ForEach-Object { Write-Host $_.Line }

Write-Host '=== [5/6] sign msix ==='
& $SignTool sign /fd SHA256 /sha1 $Thumb /tr http://timestamp.digicert.com /td SHA256 $Msix
if ($LASTEXITCODE -ne 0) { throw "signtool failed with exit code $LASTEXITCODE" }
$sig = Get-AuthenticodeSignature -LiteralPath $Msix
Write-Host ("signature: {0} / {1}" -f $sig.Status, $sig.SignerCertificate.Subject)

Write-Host '=== [6/6] Inno Setup installer ==='
Push-Location $Repo
& $Iscc 'scripts\BiliCopilot-x86.iss'
$isccExit = $LASTEXITCODE
Pop-Location
if ($isccExit -ne 0) { throw "ISCC failed with exit code $isccExit" }
$setupInfo = Get-Item -LiteralPath $Setup
Write-Host ("installer: {0:N0} bytes ({1:N1} MB), {2}" -f $setupInfo.Length, ($setupInfo.Length / 1MB), $setupInfo.LastWriteTime)
Write-Host 'DONE'
