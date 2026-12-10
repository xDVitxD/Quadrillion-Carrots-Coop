# Packs a clean Release zip (including compiled prebuilt\QuadrillionCarrotsCoop.dll so friends don't need .NET SDK!)
$ErrorActionPreference = 'Stop'
$ModDir = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$GameDir = (Resolve-Path -LiteralPath (Join-Path $ModDir '..')).Path

& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'Install.ps1') -GameDir $GameDir
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }

$dll = Join-Path $ModDir 'src\bin\Release\net6.0\QuadrillionCarrotsCoop.dll'
if (!(Test-Path -LiteralPath $dll -PathType Leaf)) { throw "Built DLL not found: $dll" }
$ver = [Diagnostics.FileVersionInfo]::GetVersionInfo($dll).FileVersion
$stage = Join-Path ([IO.Path]::GetTempPath()) ('qc-pack-' + [guid]::NewGuid().ToString('N'))
$pkg = Join-Path $stage 'QuadrillionCarrotsCoop'
[IO.Directory]::CreateDirectory($pkg) | Out-Null
try {
    foreach ($sub in @('src', 'scripts', 'tools')) {
        Copy-Item -LiteralPath (Join-Path $ModDir $sub) -Destination (Join-Path $pkg $sub) -Recurse -Force
    }
    foreach ($junk in @('src\bin', 'src\obj', 'tools\PrepareBepInEx\bin', 'tools\PrepareBepInEx\obj')) {
        $jp = Join-Path $pkg $junk
        if (Test-Path -LiteralPath $jp) { Remove-Item -LiteralPath $jp -Recurse -Force }
    }
    Get-ChildItem -LiteralPath $ModDir -File -Filter '*.bat' | Copy-Item -Destination $pkg -Force
    $prebuiltDir = Join-Path $pkg 'prebuilt'
    [IO.Directory]::CreateDirectory($prebuiltDir) | Out-Null
    Copy-Item -LiteralPath $dll -Destination (Join-Path $prebuiltDir 'QuadrillionCarrotsCoop.dll') -Force

    $desktop = [Environment]::GetFolderPath('Desktop')
    $outZip = Join-Path $desktop "QuadrillionCarrotsCoop-$ver-Release.zip"
    if (Test-Path -LiteralPath $outZip) { Remove-Item -LiteralPath $outZip -Force }
    Compress-Archive -Path $pkg -DestinationPath $outZip -Force
    Write-Host "[OK] Релиз с готовой DLL создан: $outZip" -ForegroundColor Green
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue }
}
