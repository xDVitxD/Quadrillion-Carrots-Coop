@echo off
setlocal
chcp 65001 >nul
set "QC_DIR=%~dp0"
set "QC_SELF=%~f0"
powershell -NoProfile -ExecutionPolicy Bypass -Command "$code = ([IO.File]::ReadAllLines($env:QC_SELF, [Text.Encoding]::UTF8) | Select-Object -Skip 8) -join [Environment]::NewLine; & ([ScriptBlock]::Create($code))"
if errorlevel 1 pause
exit /b %errorlevel%
# --- PowerShell ---
$ErrorActionPreference = 'Stop'
$Profile = 'default'
$RoomPort = 27021

$localIp = (Get-NetIPConfiguration | Where-Object { $_.IPv4DefaultGateway -and $_.IPv4Address } | Select-Object -First 1).IPv4Address.IPAddress
if (-not $localIp) {
    $localIp = [Net.Dns]::GetHostAddresses([Net.Dns]::GetHostName()) |
        Where-Object { $_.AddressFamily -eq 'InterNetwork' -and -not [Net.IPAddress]::IsLoopback($_) } |
        Select-Object -First 1 | ForEach-Object { $_.IPAddressToString }
}

$upnpAdded = $false
$mappings = $null
try {
    $nat = New-Object -ComObject HNetCfg.NATUPnP
    $mappings = $nat.StaticPortMappingCollection
    if ($mappings -and $localIp) {
        $mappings.Add($RoomPort, 'TCP', $RoomPort, $localIp, $true, 'Quadrillion Carrots Coop') | Out-Null
        $upnpAdded = $true
        Write-Host "[OK] UPnP: проброшен TCP $RoomPort -> ${localIp}:$RoomPort" -ForegroundColor Green
    } else {
        Write-Host "[!] UPnP недоступен на роутере (пробрось TCP $RoomPort вручную или используй VPN)." -ForegroundColor Yellow
    }
} catch {
    Write-Host "[!] Ошибка UPnP: $($_.Exception.Message)" -ForegroundColor Yellow
}

try {
    $publicIp = (Invoke-RestMethod -Uri 'https://api.ipify.org' -TimeoutSec 5).Trim()
    Write-Host "[IP] Вставь в F8 -> Invite address: $publicIp (порт TCP $RoomPort)" -ForegroundColor Cyan
} catch {
    Write-Host "[!] Не удалось определить внешний IP. Введи свой публичный или VPN IP в F8 -> Invite address." -ForegroundColor Yellow
}

$exitCode = 0
try {
    & (Join-Path $env:QC_DIR 'Launch-Coop.ps1') -HostRoom -Profile $Profile -RoomPort $RoomPort
    $exitCode = $LASTEXITCODE
} finally {
    if ($upnpAdded -and $mappings) {
        try {
            $mappings.Remove($RoomPort, 'TCP')
            Write-Host "[OK] UPnP правило для TCP $RoomPort удалено." -ForegroundColor DarkGray
        } catch {}
    }
}
exit $exitCode
