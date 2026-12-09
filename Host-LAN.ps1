[CmdletBinding()]
param(
    [ValidatePattern('\A[a-zA-Z0-9][a-zA-Z0-9-]{0,31}\z')]
    [string] $Profile = 'default',
    [ValidateRange(1, 65535)]
    [int] $RoomPort = 27021,
    [switch] $AllowHostingOnPrivateNetwork
)

$ErrorActionPreference = 'Stop'
$powerShellArgs = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass')
$installArgs = @()
if ($AllowHostingOnPrivateNetwork) {
    $installArgs = @('-AllowHostingOnPrivateNetwork', '-RoomPort', $RoomPort)
}

& powershell.exe @powerShellArgs -File (Join-Path $PSScriptRoot 'Install.ps1') @installArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "LAN host (TCP $RoomPort): use your local IP in F8 > Invite address, then select Copy invite link."
& powershell.exe @powerShellArgs -File (Join-Path $PSScriptRoot 'Launch-Coop.ps1') -HostRoom -Profile $Profile -RoomPort $RoomPort
exit $LASTEXITCODE
