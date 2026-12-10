[CmdletBinding()]
param(
    [string] $GameDir,
    [ValidatePattern('\A[a-zA-Z0-9][a-zA-Z0-9-]{0,31}\z')]
    [string] $Profile = 'default',
    [switch] $LocalOnly,
    [ValidateLength(1, 340)]
    [string] $Join,
    [switch] $Guest,
    [switch] $HostRoom,
    [switch] $TeamFarm,
    [ValidateRange(1, 65535)]
    [int] $RoomPort = 27021,
    [switch] $SteamSpacewar
)

$ErrorActionPreference = 'Stop'
if (($Join -or $Guest) -and ($HostRoom -or $TeamFarm)) { throw 'Guest options cannot be combined with -HostRoom or -TeamFarm.' }
if ($TeamFarm) { $HostRoom = $true }
if (!$HostRoom -and $PSBoundParameters.ContainsKey('RoomPort')) { throw '-RoomPort requires -HostRoom or -TeamFarm.' }
$ModDir = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
if (!$GameDir) { $GameDir = Join-Path $ModDir '..' }
$GameDir = (Resolve-Path -LiteralPath $GameDir).Path
$gameExe = Join-Path $GameDir 'Quadrillion_Carrots.exe'
$plugin = Join-Path $GameDir 'BepInEx\plugins\QuadrillionCarrotsCoop.dll'
$config = Join-Path $GameDir 'doorstop_config.ini'
foreach ($file in @($gameExe, $plugin, $config, (Join-Path $GameDir 'winhttp.dll'),
    (Join-Path $GameDir 'BepInEx\core\BepInEx.Unity.IL2CPP.dll'))) {
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) {
        throw "Game or mod file not found: $file. Run Install.ps1 first."
    }
}

$version = [Diagnostics.FileVersionInfo]::GetVersionInfo($plugin)
if ($version.ProductName -ne 'Quadrillion Carrots Coop' -or
    ($version.FileMajorPart -eq 0 -and $version.FileMinorPart -lt 4)) {
    throw 'Update the mod with Install.ps1 before launching an isolated co-op profile.'
}
if ($Join -and $version.FileMajorPart -eq 0 -and $version.FileMinorPart -lt 6) {
    throw 'Update the mod with Install.ps1 before joining with an invite link.'
}
if ($HostRoom -and $version.FileMajorPart -eq 0 -and $version.FileMinorPart -lt 7) {
    throw 'Update the mod with Install.ps1 before starting a room from the launcher.'
}
if ($TeamFarm -and $version.FileMajorPart -eq 0 -and $version.FileMinorPart -lt 8) {
    throw 'Update the mod with Install.ps1 before starting a team farm from the launcher.'
}
$canUseTemporaryWorld = $version.FileMajorPart -gt 0 -or $version.FileMinorPart -ge 10
if ($Guest -and !$canUseTemporaryWorld) { throw 'Update the mod with Install.ps1 to launch with -Guest.' }
if ($env:DOORSTOP_DISABLE -or !(Select-String -LiteralPath $config -Pattern '^\s*enabled\s*=\s*true\s*$' -Quiet)) {
    throw 'BepInEx must be enabled to launch an isolated co-op profile.'
}

$unityLog = "BepInEx\Unity-coop-$($Profile.ToLowerInvariant()).log"
$baseArguments = @('-qc-coop-profile', $Profile)
if ($LocalOnly) {
    $baseArguments += '-qc-coop-loopback'
}
if ($SteamSpacewar) {
    $baseArguments += '-qc-coop-steam'
}
$gameArguments = $baseArguments + @('-logFile', $unityLog)
if ($HostRoom) {
    $gameArguments += @('-qc-coop-host', $RoomPort)
}
if ($TeamFarm) {
    $gameArguments += '-qc-coop-team-farm'
}

function Start-Game([string[]] $Arguments, [string] $Invite, [string] $GuestRequest) {
    $start = [Diagnostics.ProcessStartInfo]::new($gameExe, ($Arguments -join ' '))
    $start.WorkingDirectory = $GameDir
    $start.UseShellExecute = $false
    $start.EnvironmentVariables.Remove('QC_COOP_INVITE')
    $start.EnvironmentVariables.Remove('QC_COOP_GUEST_REQUEST')
    if ($Invite) { $start.EnvironmentVariables['QC_COOP_INVITE'] = $Invite }
    if ($GuestRequest) { $start.EnvironmentVariables['QC_COOP_GUEST_REQUEST'] = $GuestRequest }
    if ($SteamSpacewar) {
        $start.EnvironmentVariables['SteamAppId'] = '480'
        $start.EnvironmentVariables['SteamGameId'] = '480'
    }
    $game = [Diagnostics.Process]::Start($start)
    try {
        $game.WaitForExit()
        return $game.ExitCode
    } finally {
        $game.Dispose()
    }
}

$requestDirectory = $null
$temporaryWorld = $null
$steamAppIdFile = Join-Path $GameDir 'steam_appid.txt'
$hadSteamAppId = $false
$previousSteamAppId = $null
try {
    if ($SteamSpacewar) {
        if (Test-Path -LiteralPath $steamAppIdFile -PathType Leaf) {
            $hadSteamAppId = $true
            $previousSteamAppId = [IO.File]::ReadAllText($steamAppIdFile)
        }
        [IO.File]::WriteAllText($steamAppIdFile, '480', [Text.Encoding]::ASCII)
    }
    if (!$canUseTemporaryWorld) {
        $gameExitCode = Start-Game $gameArguments $Join
    } elseif (!$Guest -and !$Join) {
        $requestDirectory = Join-Path ([IO.Path]::GetTempPath()) ('qc-coop-launch-' + [guid]::NewGuid().ToString('N'))
        [void](New-Item -ItemType Directory -Path $requestDirectory)
        $request = Join-Path $requestDirectory 'invite.txt'
        $gameExitCode = Start-Game $gameArguments '' $request
        if ($gameExitCode -eq 72 -and (Test-Path -LiteralPath $request -PathType Leaf)) {
            $Join = [IO.File]::ReadAllText($request)
            if (!$Join -or $Join.Length -gt 340) { throw 'Invalid guest launch request.' }
        }
    }
    if ($canUseTemporaryWorld -and ($Guest -or $Join)) {
        $nonce = [guid]::NewGuid().ToString('N')
        $temporaryWorld = Join-Path ([IO.Path]::GetTempPath()) "qc-coop-guest-$nonce"
        if (Test-Path -LiteralPath $temporaryWorld) { throw 'The temporary guest directory already exists.' }
        if ($requestDirectory) { $unityLog = "BepInEx\Unity-coop-$($Profile.ToLowerInvariant())-guest.log" }
        $gameExitCode = Start-Game ($baseArguments + @('-qc-coop-guest', $nonce, '-logFile', $unityLog)) $Join
    }
} finally {
    if ($SteamSpacewar) {
        try {
            if ($hadSteamAppId) { [IO.File]::WriteAllText($steamAppIdFile, $previousSteamAppId) }
            elseif (Test-Path -LiteralPath $steamAppIdFile -PathType Leaf) { Remove-Item -LiteralPath $steamAppIdFile -Force -ErrorAction SilentlyContinue }
        } catch {}
    }
    foreach ($directory in @($temporaryWorld, $requestDirectory)) {
        if ($directory -and (Test-Path -LiteralPath $directory -PathType Container)) {
            $item = Get-Item -LiteralPath $directory -Force
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) {
                [IO.Directory]::Delete($item.FullName, $true)
            }
        }
    }
}
if ($gameExitCode -ne 0) {
    Write-Error -ErrorAction Continue "The game exited with status $gameExitCode. See BepInEx\LogOutput.log and $unityLog in $GameDir."
}
exit $gameExitCode
