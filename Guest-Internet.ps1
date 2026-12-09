$ErrorActionPreference = 'Stop'
$powerShellArgs = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass')

& powershell.exe @powerShellArgs -File (Join-Path $PSScriptRoot 'Install.ps1')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host 'Internet guest: use F8 > Paste invite link > Join room with the invite containing the host public or VPN address.'
& powershell.exe @powerShellArgs -File (Join-Path $PSScriptRoot 'Launch-Coop.ps1') -Guest
exit $LASTEXITCODE
