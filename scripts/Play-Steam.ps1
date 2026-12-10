[CmdletBinding()]
param(
    [ValidatePattern('\A[a-zA-Z0-9][a-zA-Z0-9-]{0,31}\z')]
    [string] $Profile = 'default'
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$powerShellArgs = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass')

& powershell.exe @powerShellArgs -File (Join-Path $PSScriptRoot 'Install.ps1')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host '=== Quadrillion Carrots Coop: Steam P2P (Spacewar AppID 480) ===' -ForegroundColor Cyan
Write-Host 'Убедитесь, что клиент Steam запущен.' -ForegroundColor White
Write-Host ' - Хост: загрузите мир, нажмите F8 -> Host room -> Invite Steam / Copy invite link.' -ForegroundColor Gray
Write-Host ' - Друг: нажмите F7 при появлении баннера друга, примите приглашение в Steam (Rich Presence) или вставьте ссылку в F8.' -ForegroundColor Gray

& powershell.exe @powerShellArgs -File (Join-Path $PSScriptRoot 'Launch-Coop.ps1') -SteamSpacewar -Profile $Profile
exit $LASTEXITCODE
