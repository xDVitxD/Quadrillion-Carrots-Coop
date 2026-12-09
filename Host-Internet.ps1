[CmdletBinding()]
param(
    [ValidatePattern('\A[a-zA-Z0-9][a-zA-Z0-9-]{0,31}\z')]
    [string] $Profile = 'default',
    [ValidateRange(1, 65535)]
    [int] $RoomPort = 27021
)

$ErrorActionPreference = 'Stop'
$powerShellArgs = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass')

& powershell.exe @powerShellArgs -File (Join-Path $PSScriptRoot 'Install.ps1')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Internet host: make TCP $RoomPort reachable through port forwarding or a shared VPN."
Write-Host 'Enter your public or VPN address in F8 > Invite address, then select Copy invite link.'
& powershell.exe @powerShellArgs -File (Join-Path $PSScriptRoot 'Launch-Coop.ps1') -HostRoom -Profile $Profile -RoomPort $RoomPort
exit $LASTEXITCODE
