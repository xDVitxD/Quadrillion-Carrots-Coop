[CmdletBinding()]
param(
    [ValidatePattern('\A[a-zA-Z0-9][a-zA-Z0-9-]{0,31}\z')]
    [string] $Profile = 'default',
    [ValidateRange(1, 65535)]
    [int] $RoomPort = 27021
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

$ModDir = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$GameDir = (Resolve-Path -LiteralPath (Join-Path $ModDir '..')).Path
$plugin = Join-Path $GameDir 'BepInEx\plugins\QuadrillionCarrotsCoop.dll'

if (!(Test-Path -LiteralPath $plugin -PathType Leaf)) {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'Install.ps1')
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Write-Host '=== Quadrillion Carrots Coop: Internet Host ===' -ForegroundColor Cyan
Write-Host 'Проверка прямого подключения (UPnP) или запуск автоматического TCP-туннеля (без проброса портов)...'

$ssh = Get-Command ssh.exe -ErrorAction SilentlyContinue
$tunnelProc = $null
$tunnelOut = $null
$tunnelErr = $null
$endpoint = $null

if ($ssh -and $env:QC_COOP_SSH_HOST) {
    $vpsHost = $env:QC_COOP_SSH_HOST.Trim()
    $vpsAddr = ($vpsHost -split '@')[-1]
    Write-Host "[Туннель] Подключение к вашему серверу $vpsHost (порт $RoomPort)..." -ForegroundColor Yellow
    $tunnelProc = Start-Process -FilePath $ssh.Source -ArgumentList @('-N', '-o', 'ExitOnForwardFailure=yes', '-o', 'ServerAliveInterval=30', '-R', "0.0.0.0:${RoomPort}:127.0.0.1:${RoomPort}", $vpsHost) -NoNewWindow -PassThru
    Start-Sleep -Seconds 2
    if (-not $tunnelProc.HasExited) {
        $endpoint = "${vpsAddr}:${RoomPort}"
        Write-Host "[OK] Туннель открыт: $endpoint" -ForegroundColor Green
    }
} elseif ($ssh) {
    Write-Host '[Туннель] Запуск автоматического TCP-туннеля (работает даже за серым IP / CGNAT, без проброса портов)...' -ForegroundColor Yellow
    $tunnelOut = Join-Path ([IO.Path]::GetTempPath()) ('qc-tunnel-out-' + [guid]::NewGuid().ToString('N') + '.txt')
    $tunnelErr = Join-Path ([IO.Path]::GetTempPath()) ('qc-tunnel-err-' + [guid]::NewGuid().ToString('N') + '.txt')
    $sshArgs = @('-p', '443', '-o', 'StrictHostKeyChecking=no', '-o', 'UserKnownHostsFile=NUL', '-o', 'ServerAliveInterval=30', '-R0:127.0.0.1:' + $RoomPort, 'tcp@a.pinggy.io')
    $tunnelProc = Start-Process -FilePath $ssh.Source -ArgumentList $sshArgs -RedirectStandardOutput $tunnelOut -RedirectStandardError $tunnelErr -WindowStyle Hidden -PassThru

    $deadline = (Get-Date).AddSeconds(12)
    while ((Get-Date) -lt $deadline -and -not $tunnelProc.HasExited) {
        Start-Sleep -Milliseconds 350
        foreach ($logFile in @($tunnelOut, $tunnelErr)) {
            if (Test-Path -LiteralPath $logFile) {
                $raw = [IO.File]::ReadAllText($logFile)
                if ($raw -match 'tcp://([a-zA-Z0-9.-]+):(\d+)') {
                    $endpoint = "$($Matches[1]):$($Matches[2])"
                    break
                }
            }
        }
        if ($endpoint) { break }
    }

    if ($endpoint) {
        Write-Host "[OK] Интернет-туннель готов: $endpoint" -ForegroundColor Green
        Write-Host 'Адрес автоматически подставится в F8 -> Invite address. Просто нажмите Copy invite link!' -ForegroundColor Cyan
        Write-Host '(Бесплатный туннель Pinggy активен 60 минут; при обрыве просто перезапустите Host-Internet.bat)' -ForegroundColor DarkGray
    } else {
        Write-Host '[!] Не удалось открыть автоматический туннель — мод попробует встроенный UPnP/NAT-PMP.' -ForegroundColor Yellow
        if ($tunnelProc -and -not $tunnelProc.HasExited) { Stop-Process -Id $tunnelProc.Id -Force -ErrorAction SilentlyContinue }
        $tunnelProc = $null
    }
} else {
    Write-Host '[!] ssh.exe не найден — мод попробует встроенный UPnP/NAT-PMP.' -ForegroundColor Yellow
}

$exitCode = 0
try {
    if ($endpoint) { $env:QC_COOP_PUBLIC_ENDPOINT = $endpoint }
    else { Remove-Item Env:QC_COOP_PUBLIC_ENDPOINT -ErrorAction SilentlyContinue }
    & (Join-Path $PSScriptRoot 'Launch-Coop.ps1') -HostRoom -Profile $Profile -RoomPort $RoomPort
    $exitCode = $LASTEXITCODE
} finally {
    Remove-Item Env:QC_COOP_PUBLIC_ENDPOINT -ErrorAction SilentlyContinue
    if ($tunnelProc -and -not $tunnelProc.HasExited) {
        Stop-Process -Id $tunnelProc.Id -Force -ErrorAction SilentlyContinue
        Write-Host '[OK] Туннель закрыт.' -ForegroundColor DarkGray
    }
    foreach ($f in @($tunnelOut, $tunnelErr)) {
        if ($f -and (Test-Path -LiteralPath $f)) { Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue }
    }
}
exit $exitCode
