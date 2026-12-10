$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

$ModDir = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$GameDir = (Resolve-Path -LiteralPath (Join-Path $ModDir '..')).Path
$bep = Join-Path $GameDir 'BepInEx'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$desktop = [Environment]::GetFolderPath('Desktop')
$outZip = Join-Path $desktop "QuadrillionCarrotsCoop-logs-$stamp.zip"

$files = [System.Collections.Generic.List[string]]::new()
foreach ($rel in @('LogOutput.log', 'config\BepInEx.cfg', 'config\QuadrillionCarrotsCoop-stats.txt')) {
    $p = Join-Path $bep $rel
    if (Test-Path -LiteralPath $p -PathType Leaf) { $files.Add($p) }
}
Get-ChildItem -LiteralPath $bep -Filter 'Unity-coop-*.log' -File -ErrorAction SilentlyContinue | ForEach-Object {
    $files.Add($_.FullName)
}

if ($files.Count -eq 0) {
    throw "Логи BepInEx не найдены в $bep."
}

$stage = Join-Path ([IO.Path]::GetTempPath()) ('qc-logs-' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($stage) | Out-Null
try {
    foreach ($f in $files) {
        Copy-Item -LiteralPath $f -Destination (Join-Path $stage ([IO.Path]::GetFileName($f))) -Force
    }
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $outZip -Force
    Write-Host "[OK] Логи сохранены на рабочий стол: $outZip" -ForegroundColor Green
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue }
}
