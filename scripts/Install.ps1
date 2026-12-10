[CmdletBinding()]
param(
    [string] $GameDir,
    [string] $BepInExArchive,
    [string] $UnityLibrariesArchive,
    [switch] $Rollback,
    [switch] $AllowHostingOnPrivateNetwork,
    [ValidateRange(1, 65535)]
    [int] $RoomPort = 27021
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$ModDir = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$SrcDir = Join-Path $ModDir 'src'
if (!$GameDir) { $GameDir = Join-Path $ModDir '..' }
$GameDir = (Resolve-Path -LiteralPath $GameDir).Path
$gameExe = Join-Path $GameDir 'Quadrillion_Carrots.exe'
$gameAssembly = Join-Path $GameDir 'GameAssembly.dll'
$metadata = Join-Path $GameDir 'Quadrillion_Carrots_Data\il2cpp_data\Metadata\global-metadata.dat'
$unityPlayer = Join-Path $GameDir 'UnityPlayer.dll'

foreach ($file in @($gameExe, $gameAssembly, $metadata, $unityPlayer)) {
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) {
        throw "Game file not found: $file"
    }
}
if ((Get-Item -LiteralPath $unityPlayer).VersionInfo.FileVersion -notlike '6000.6.7.*') {
    throw 'This installer is for the Windows x64 release built with Unity 6000.6.7f1.'
}
if (Get-Process Quadrillion_Carrots -ErrorAction SilentlyContinue | Where-Object Path -eq $gameExe) {
    throw 'Close the game before installing the mod.'
}
if ($AllowHostingOnPrivateNetwork) {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run Install.ps1 with -AllowHostingOnPrivateNetwork in an already elevated PowerShell to create the LAN rule.'
    }
}

function Enable-LanHosting {
    if (!$AllowHostingOnPrivateNetwork) { return }

    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $exeHash = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($gameExe.ToUpperInvariant()))).Replace('-', '')
    } finally {
        $sha.Dispose()
    }
    $displayName = "Quadrillion Carrots Coop (private LAN, TCP $RoomPort)"
    $rule = @{
        Name = "QuadrillionCarrotsCoop-$exeHash-$RoomPort"
        PolicyStore = 'PersistentStore'
        Enabled = 'True'
        Direction = 'Inbound'
        Action = 'Allow'
        Profile = 'Private'
        Program = $gameExe
        Protocol = 'TCP'
        LocalPort = $RoomPort
        RemoteAddress = 'LocalSubnet'
        EdgeTraversalPolicy = 'Block'
    }
    if (Get-NetFirewallRule -Name $rule.Name -PolicyStore $rule.PolicyStore -ErrorAction SilentlyContinue) {
        Set-NetFirewallRule @rule -NewDisplayName $displayName -Confirm:$false
    } else {
        New-NetFirewallRule @rule -DisplayName $displayName -Confirm:$false | Out-Null
    }
    Write-Host "Allowed TCP $RoomPort from the local subnet for $gameExe on private networks."
}

function Expand-VerifiedArchive($Archive, $Url, $Hash, $Destination) {
    if (!$Archive) {
        $Archive = Join-Path $stage ([IO.Path]::GetFileName($Destination) + '.zip')
        Invoke-WebRequest -Uri $Url -OutFile $Archive -UseBasicParsing -TimeoutSec 90
    }
    if ((Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash -ne $Hash) {
        throw "Unexpected SHA-256 for $Archive"
    }
    Expand-Archive -LiteralPath $Archive -DestinationPath $Destination
}

function Set-Plugin($Target, $Binary, [switch] $KeepPrevious) {
    $plugins = Join-Path $Target 'BepInEx\plugins'
    $destination = Join-Path $plugins 'QuadrillionCarrotsCoop.dll'
    if ([IO.File]::Exists($destination) -and
        (Get-FileHash -LiteralPath $Binary).Hash -eq (Get-FileHash -LiteralPath $destination).Hash) { return }
    $temporary = Join-Path $plugins ('.qc-coop-' + [guid]::NewGuid().ToString('N') + '.tmp')
    [IO.Directory]::CreateDirectory($plugins) | Out-Null
    try {
        [IO.File]::Copy($Binary, $temporary)
        if ([IO.File]::Exists($destination)) {
            if ($KeepPrevious) {
                [IO.File]::Replace($temporary, $destination, (Join-Path $Target 'BepInEx\QuadrillionCarrotsCoop.previous'))
            } else {
                [IO.File]::Replace($temporary, $destination, [NullString]::Value)
            }
        } else {
            [IO.File]::Move($temporary, $destination)
        }
    } finally {
        [IO.File]::Delete($temporary)
    }
}

function Install-Plugin($Target) {
    $prebuilt = Join-Path $ModDir 'prebuilt\QuadrillionCarrotsCoop.dll'
    $hasDotnet = $null -ne (Get-Command dotnet -ErrorAction SilentlyContinue)
    if ((Test-Path -LiteralPath $prebuilt -PathType Leaf) -and !$hasDotnet) {
        Write-Host 'Using prebuilt QuadrillionCarrotsCoop.dll (no .NET SDK required).' -ForegroundColor Cyan
        Set-Plugin $Target $prebuilt -KeepPrevious
        return
    }
    if (!$hasDotnet) {
        throw 'No prebuilt DLL found and .NET SDK is not installed. Install .NET 6+ SDK or download a release with prebuilt DLL.'
    }
    dotnet build (Join-Path $SrcDir 'QuadrillionCarrotsCoop.csproj') -c Release "-p:GameDir=$Target" --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Could not build Quadrillion Carrots Coop.' }
    Set-Plugin $Target (Join-Path $SrcDir 'bin\Release\net6.0\QuadrillionCarrotsCoop.dll') -KeepPrevious
}

$stamp = (Get-FileHash -LiteralPath $gameAssembly).Hash + ':' + (Get-FileHash -LiteralPath $metadata).Hash
$stampPath = 'BepInEx\quadrillioncarrots-coop-game.txt'
$existingStamp = Join-Path $GameDir $stampPath
if (Test-Path -LiteralPath $existingStamp -PathType Leaf) {
    if ([IO.File]::ReadAllText($existingStamp) -ne $stamp) {
        throw 'The game build changed. Install in a clean copy of the supported game release.'
    }
    if ($Rollback) {
        $previous = Join-Path $GameDir 'BepInEx\QuadrillionCarrotsCoop.previous'
        if (!(Test-Path -LiteralPath $previous -PathType Leaf) -or
            [Diagnostics.FileVersionInfo]::GetVersionInfo($previous).ProductName -ne 'Quadrillion Carrots Coop') {
            throw 'No previous Quadrillion Carrots Coop build is available.'
        }
        Set-Plugin $GameDir $previous
        Write-Host 'Restored the previous Quadrillion Carrots Coop build.'
        return
    }
    Install-Plugin $GameDir
    Enable-LanHosting
    Write-Host 'Updated Quadrillion Carrots Coop. Press F8 in the game.'
    return
}
if ($Rollback) { throw 'Rollback requires an existing Quadrillion Carrots Coop installation.' }

$loaderEntries = @('BepInEx', 'dotnet', 'doorstop_config.ini', '.doorstop_version', 'winhttp.dll')
foreach ($name in $loaderEntries) {
    if (Test-Path -LiteralPath (Join-Path $GameDir $name)) {
        throw "An existing loader file would be overwritten: $name. Use a clean game directory."
    }
}

# Prepare and build beside the game so activation can move the completed files on the same volume.
$stage = Join-Path $GameDir ('.qc-coop-install-' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($stage) | Out-Null
$payload = Join-Path $stage 'loader'
$unityLibs = Join-Path $stage 'unity-libs'
try {
    Expand-VerifiedArchive $BepInExArchive `
        'https://builds.bepinex.dev/projects/bepinex_be/793/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793%2Bdbc82f0.zip' `
        '5B63D7D0E92A2448CCD13B738FF95FF1CC1026C6D718555D4DF8E6C824953AC4' $payload
    Expand-VerifiedArchive $UnityLibrariesArchive 'https://unity.bepinex.dev/libraries/6000.6.7.zip' `
        '5F0C118A7130567BD531F7E444E7C068DD6923F3712FB0E9DB76D75867BCCA1A' $unityLibs

    $toolProject = Join-Path $ModDir 'tools\PrepareBepInEx\PrepareBepInEx.csproj'
    dotnet run --project $toolProject -c Release -- (Join-Path $payload 'BepInEx\core') $GameDir $unityLibs
    if ($LASTEXITCODE -ne 0) {
        throw 'Could not prepare the BepInEx loader and game interop assemblies.'
    }

    $config = Join-Path $payload 'BepInEx\config'
    [IO.Directory]::CreateDirectory($config) | Out-Null
    @'
[IL2CPP]
UpdateInteropAssemblies = false
PreloadIL2CPPInteropAssemblies = false

[Logging]
UnityLogListening = false

[Logging.Console]
Enabled = false
'@ | Set-Content -LiteralPath (Join-Path $config 'BepInEx.cfg') -Encoding Ascii
    [IO.File]::WriteAllText((Join-Path $payload $stampPath), $stamp)
    Install-Plugin $payload

    $moved = [System.Collections.Generic.List[string]]::new()
    try {
        foreach ($name in $loaderEntries) {
            $source = Join-Path $payload $name
            $destination = Join-Path $GameDir $name
            if ([IO.Directory]::Exists($source)) {
                [IO.Directory]::Move($source, $destination)
            } else {
                [IO.File]::Move($source, $destination)
            }
            $moved.Add($name)
        }
    } catch {
        $moved.Reverse()
        foreach ($name in $moved) {
            Move-Item -LiteralPath (Join-Path $GameDir $name) -Destination (Join-Path $payload $name)
        }
        throw
    }
} finally {
    Remove-Item -LiteralPath $stage -Recurse -Force
}

Enable-LanHosting
Write-Host 'Installed Quadrillion Carrots Coop. Launch the game and press F8.'
