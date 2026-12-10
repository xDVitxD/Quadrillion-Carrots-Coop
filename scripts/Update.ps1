[CmdletBinding()]
param(
    [string] $GameDir,
    [string] $Repo = 'xDVitxD/Quadrillion-Carrots-Coop',
    [switch] $Force
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

# Ensure TLS 1.2+ for GitHub API in Windows PowerShell 5.1
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    if ([Enum]::GetNames([Net.SecurityProtocolType]) -contains 'Tls13') {
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor ([Net.SecurityProtocolType]::Tls13)
    }
} catch {}

$ModDir = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
if (!$GameDir) { $GameDir = Join-Path $ModDir '..' }
$GameDir = (Resolve-Path -LiteralPath $GameDir).Path
$gameExe = Join-Path $GameDir 'Quadrillion_Carrots.exe'
$pluginDll = Join-Path $GameDir 'BepInEx\plugins\QuadrillionCarrotsCoop.dll'

Write-Host '=== Quadrillion Carrots Coop: Автообновление ===' -ForegroundColor Cyan
Write-Host "Репозиторий: https://github.com/$Repo" -ForegroundColor DarkGray

if (Get-Process Quadrillion_Carrots -ErrorAction SilentlyContinue | Where-Object Path -eq $gameExe) {
    throw 'Сначала закройте игру Quadrillion Carrots, затем повторите обновление.'
}

function Parse-SemVersion([string] $Raw) {
    if ([string]::IsNullOrWhiteSpace($Raw)) { return $null }
    $clean = $Raw.Trim() -replace '^[vV]', ''
    if ($clean -match '^(\d+(?:\.\d+){1,3})') {
        try { return [Version]$Matches[1] } catch { return $null }
    }
    return $null
}

function Get-InstalledVersion {
    if (Test-Path -LiteralPath $pluginDll -PathType Leaf) {
        $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($pluginDll)
        $v = Parse-SemVersion $info.FileVersion
        if ($v) { return $v }
    }
    foreach ($csproj in @((Join-Path $ModDir 'src\QuadrillionCarrotsCoop.csproj'), (Join-Path $ModDir 'QuadrillionCarrotsCoop.csproj'))) {
        if (Test-Path -LiteralPath $csproj -PathType Leaf) {
            $xml = [IO.File]::ReadAllText($csproj)
            if ($xml -match '<Version>([^<]+)</Version>') {
                $v = Parse-SemVersion $Matches[1]
                if ($v) { return $v }
            }
        }
    }
    return [Version]'0.0.0'
}

$localVersion = Get-InstalledVersion
Write-Host "Текущая версия: $localVersion" -ForegroundColor White

$headers = @{
    'User-Agent' = 'QuadrillionCarrotsCoop-Updater'
    'Accept'     = 'application/vnd.github+json'
}

$release = $null
try {
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repo/releases/latest" -Headers $headers -TimeoutSec 20
} catch {
    # Fallback to most recent release (including prereleases) if /releases/latest returns 404
    try {
        $list = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repo/releases?per_page=1" -Headers $headers -TimeoutSec 20
        if ($list -and $list.Count -gt 0) {
            $release = $list[0]
        }
    } catch {
        throw "Не удалось получить список релизов с GitHub ($Repo): $($_.Exception.Message)"
    }
}

if (!$release) {
    Write-Host "На GitHub ($Repo) пока нет опубликованных релизов." -ForegroundColor Yellow
    exit 0
}

$remoteTag = [string]$release.tag_name
$remoteVersion = Parse-SemVersion $remoteTag
if (!$remoteVersion) {
    $remoteVersion = Parse-SemVersion ([string]$release.name)
}
Write-Host "Последний релиз на GitHub: $remoteTag" -ForegroundColor White

if (!$Force -and $remoteVersion -and $localVersion -ge $remoteVersion) {
    Write-Host "У вас уже установлена актуальная версия ($localVersion). Обновление не требуется." -ForegroundColor Green
    Write-Host '(Для принудительной переустановки запустите scripts\Update.ps1 -Force)' -ForegroundColor DarkGray
    exit 0
}

if ($release.body) {
    Write-Host ''
    Write-Host 'Что нового:' -ForegroundColor Cyan
    Write-Host ($release.body.Trim())
    Write-Host ''
}

# Pick best downloadable archive: prefer attached .zip asset (excluding docs/pages archives), fallback to GitHub zipball_url
$downloadUrl = $null
$assetName = $null
if ($release.assets) {
    $zipAssets = @($release.assets | Where-Object {
        $_.name -like '*.zip' -and $_.name -notlike '*Pages*' -and $_.name -notlike '*docs*'
    })
    if ($zipAssets.Count -gt 0) {
        $chosen = $zipAssets[0]
        $downloadUrl = [string]$chosen.browser_download_url
        $assetName = [string]$chosen.name
    }
}
if (!$downloadUrl) {
    $downloadUrl = [string]$release.zipball_url
    $assetName = "$remoteTag-source.zip"
}
if (!$downloadUrl) {
    throw "В релизе $remoteTag не найден архив для скачивания."
}

$stage = Join-Path ([IO.Path]::GetTempPath()) ('qc-coop-update-' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($stage) | Out-Null
try {
    $archivePath = Join-Path $stage 'release.zip'
    $extractPath = Join-Path $stage 'extract'
    Write-Host "Скачивание $assetName..." -ForegroundColor Yellow
    Invoke-WebRequest -Uri $downloadUrl -OutFile $archivePath -Headers $headers -UseBasicParsing -TimeoutSec 120

    Write-Host 'Распаковка архива...' -ForegroundColor Yellow
    Expand-Archive -LiteralPath $archivePath -DestinationPath $extractPath -Force

    # Locate the folder containing the mod files inside the extracted archive
    $sourceRoot = $null
    $candidates = @(
        Get-ChildItem -LiteralPath $extractPath -Recurse -File -Filter 'QuadrillionCarrotsCoop.csproj' -ErrorAction SilentlyContinue
    )
    if ($candidates.Count -gt 0) {
        $csprojDir = $candidates[0].Directory
        if ($csprojDir.Name -ieq 'src') {
            $sourceRoot = $csprojDir.Parent.FullName
        } else {
            $sourceRoot = $csprojDir.FullName
        }
    } else {
        $batCandidates = @(Get-ChildItem -LiteralPath $extractPath -Recurse -File -Filter 'Install.bat' -ErrorAction SilentlyContinue)
        if ($batCandidates.Count -gt 0) {
            $sourceRoot = $batCandidates[0].Directory.FullName
        }
    }

    if (!$sourceRoot) {
        throw 'В скачанном архиве не найдена структура мода (Install.bat / QuadrillionCarrotsCoop.csproj).'
    }

    Write-Host 'Применение обновлений...' -ForegroundColor Yellow

    # If the new release uses the organized src/ and scripts/ layout, clean legacy root files so dotnet doesn't compile duplicates
    $usesSrcLayout = Test-Path -LiteralPath (Join-Path $sourceRoot 'src\QuadrillionCarrotsCoop.csproj') -PathType Leaf
    $usesScriptsLayout = Test-Path -LiteralPath (Join-Path $sourceRoot 'scripts\Install.ps1') -PathType Leaf

    if ($usesSrcLayout) {
        Get-ChildItem -LiteralPath $ModDir -File -ErrorAction SilentlyContinue | Where-Object {
            $_.Extension -in @('.cs', '.csproj')
        } | Remove-Item -Force -ErrorAction SilentlyContinue
        foreach ($oldBuild in @('bin', 'obj')) {
            $oldBuildPath = Join-Path $ModDir $oldBuild
            if (Test-Path -LiteralPath $oldBuildPath -PathType Container) {
                Remove-Item -LiteralPath $oldBuildPath -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
        # Clean old src/*.cs so removed source files don't linger
        $targetSrc = Join-Path $ModDir 'src'
        if (Test-Path -LiteralPath $targetSrc -PathType Container) {
            Get-ChildItem -LiteralPath $targetSrc -File -Filter '*.cs' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
        }
    }

    if ($usesScriptsLayout) {
        Get-ChildItem -LiteralPath $ModDir -File -Filter '*.ps1' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
        $targetScripts = Join-Path $ModDir 'scripts'
        if (Test-Path -LiteralPath $targetScripts -PathType Container) {
            Get-ChildItem -LiteralPath $targetScripts -File -Filter '*.ps1' -ErrorAction SilentlyContinue |
                Where-Object { $_.Name -ne 'Update.ps1' } | Remove-Item -Force -ErrorAction SilentlyContinue
        }
        foreach ($obsoleteBat in @('Host-Steam.bat', 'Guest-Steam.bat')) {
            $ob = Join-Path $ModDir $obsoleteBat
            if ((Test-Path -LiteralPath $ob -PathType Leaf) -and !(Test-Path -LiteralPath (Join-Path $sourceRoot $obsoleteBat) -PathType Leaf)) {
                Remove-Item -LiteralPath $ob -Force -ErrorAction SilentlyContinue
            }
        }
    }

    # Copy all files from sourceRoot to ModDir (skipping bin/obj/.git)
    $skipDirs = @('bin', 'obj', '.git', '.vs')
    Get-ChildItem -LiteralPath $sourceRoot -Force | ForEach-Object {
        if ($_.PSIsContainer -and ($skipDirs -contains $_.Name)) { return }
        $dest = Join-Path $ModDir $_.Name
        if ($_.PSIsContainer) {
            [IO.Directory]::CreateDirectory($dest) | Out-Null
            Copy-Item -LiteralPath (Join-Path $_.FullName '*') -Destination $dest -Recurse -Force
        } else {
            Copy-Item -LiteralPath $_.FullName -Destination $dest -Force
        }
    }

    Write-Host 'Пересборка и установка обновлённого мода...' -ForegroundColor Yellow
    $installScript = Join-Path $ModDir 'scripts\Install.ps1'
    if (!(Test-Path -LiteralPath $installScript -PathType Leaf)) {
        $installScript = Join-Path $ModDir 'Install.ps1'
    }
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $installScript -GameDir $GameDir
    if ($LASTEXITCODE -ne 0) {
        throw "Ошибка сборки после обновления (код $LASTEXITCODE)."
    }

    $newVersion = Get-InstalledVersion
    Write-Host ''
    Write-Host "[OK] Мод успешно обновлён: $localVersion -> $newVersion ($remoteTag)!" -ForegroundColor Green
} finally {
    if (Test-Path -LiteralPath $stage -PathType Container) {
        Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
    }
}
