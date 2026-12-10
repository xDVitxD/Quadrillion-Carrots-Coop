# Quadrillion Carrots Coop

**Language:** English | [Русский](README.ru.md)

> **⚠️ Disclaimer:** This is an **unofficial fan-made mod** created by the community for online co-op play. It is not affiliated with the game's developers (**OWN IT SOLUTIONS**) and is provided "as is."
>
> Built and tested for game **Build 27146853** (Windows x64, Unity `6000.6.7f1`).

**Quadrillion Carrots Coop** adds full co-op multiplayer for up to **16 players** (1 host and up to 15 guests) to *Quadrillion Carrots* over LAN or the Internet.

## Screenshots

### Friend at Spawn
![Friend at Spawn](docs/screenshots/FridendAtSpawn.png)

### Friend at the Field
![Friend at the Field](docs/screenshots/FriendAtField.png)

### Friend Working
![Friend Working](docs/screenshots/FriendWorking.png)

## Key Features

* **Rooms for up to 16 players** over an encrypted TLS/TCP connection (default port `27021`).

* **Avatars & First-Person View:** Other players appear as farmers in bucket hats with unique colors, black boots, white spheres for hands, and their currently equipped tool. In first-person view, the same white spheres are rendered and move with your tools and harvesting animations.

* **Team Farm:** Full synchronization of fields, planted and dug-up carrots, tool damage (hands, fork, rake, vacuum, grenade launcher, boomerang, air strike, beacon), gates, sell points, carrot boxes, robots, mandragoras, keys, teleports, and team upgrades.

* **Private Backpacks & Shared Coins:** Each player carries harvested carrots in their own backpack and sells them at any unlocked sell point—earned coins go into the shared team balance.

* **Isolated Co-op Saves:** Co-op profiles are stored separately in `%USERPROFILE%\AppData\LocalLow\OWN IT SOLUTIONS\Quadrillion Carrots Coop\profile-<name>` and do not affect your single-player saves.

* **Seamless Reconnect:** If disconnected, guests automatically attempt to rejoin the room. The host keeps their slot, score, and backpack for up to 2 minutes (if the player doesn't return, their carrots remain on the ground in a box).

* **Navigation & Team Tools:** Position ping with **F10** (lasts 20 seconds), field progress report with waypoints (**F8 → Field progress**), manual crop sharing, and a shared carrot bed.

## Requirements

* **Quadrillion Carrots** version **Build 27146853** (Windows x64, Unity `6000.6.7f1`).

* **.NET SDK 8** or newer installed (required to automatically build the plugin and generate interop assemblies during installation).

* Matching game build and compatible mod version for the host and all guests.

## Installation

1. Make sure you have launched the game at least once with its normal settings, then close it.

2. Download the repository and place the `QuadrillionCarrotsCoop` folder directly inside your game directory (next to `Quadrillion_Carrots.exe`).

3. Double-click **`Install.bat`** (or run the following in PowerShell from the game folder):

   ```
   powershell -NoProfile -ExecutionPolicy Bypass -File .\QuadrillionCarrotsCoop\scripts\Install.ps1
   
   ```

4. The installer will automatically download BepInEx and Unity libraries, generate interop assemblies from your local game files, and compile `BepInEx\plugins\QuadrillionCarrotsCoop.dll`.

> Running `Install.bat` again updates the plugin and backs up the previous version to `BepInEx\QuadrillionCarrotsCoop.previous`. To roll back an update, run:
>
> ```
> powershell -NoProfile -ExecutionPolicy Bypass -File .\QuadrillionCarrotsCoop\scripts\Install.ps1 -Rollback
> 
> ```

## Launching & Connecting

All launchers are located inside the `QuadrillionCarrotsCoop` folder and can be started with a double-click:

| File | Description | 
| ----- | ----- | 
| **`Install.bat`** | Install or rebuild the mod |
| **`Update.bat`** | Auto-update to the latest GitHub Release | 
| **`Launch-Coop.bat`** | Standard launch with the co-op profile (`default`) | 
| **`Host-LAN.bat`** | Launch a host room for a local network (LAN) | 
| **`Guest-LAN.bat`** | Launch a temporary guest world to join a LAN room | 
| **`Host-Internet.bat`** | Launch a host room with automatic UPnP port forwarding (`TCP 27021`) and public IP display | 
| **`Guest-Internet.bat`** | Launch a temporary guest world to join an Internet room |
| **`Play-Steam.bat`** | Unified Steam P2P launcher (Spacewar AppID `480`) for both Host and Guest (F8, F7, Rich Presence) |
| **`Collect-Logs.bat`** | Pack BepInEx & co-op logs to a Desktop zip for troubleshooting | 

### How to Play Together

1. **Host:** Run `Host-LAN.bat` (for LAN) or `Host-Internet.bat` (for Internet), load your co-op world, press **F8**, verify the **Invite address**, and click **Copy invite link** (`qccoop://...`).

2. **Guest:** Run `Guest-LAN.bat`, `Guest-Internet.bat`, or `Launch-Coop.bat`, press **F8**, click **Paste invite link** → **Join room** (the game will automatically open a synchronized temporary guest world), then load the same gameplay scene.

### Network Setup (Host Only)

* **Local Network (LAN):** Run once in an elevated (Administrator) PowerShell:

  ```
  powershell -NoProfile -ExecutionPolicy Bypass -File .\QuadrillionCarrotsCoop\scripts\Install.ps1 -AllowHostingOnPrivateNetwork
  
  ```

* **Internet:** Allow inbound `TCP 27021` connections in Windows Firewall (run as Administrator and adjust the path to `Quadrillion_Carrots.exe` if needed):

  ```
  New-NetFirewallRule -DisplayName "Quadrillion Carrots Coop (Internet, TCP 27021)" -Direction Inbound -Action Allow -Protocol TCP -LocalPort 27021 -Program "D:\Games\Quadrillion Carrots\Quadrillion_Carrots.exe"
  
  ```

  If your router does not support UPnP, forward `TCP 27021` manually in your router settings. If you are behind CGNAT (no public IP), use a shared VPN (ZeroTier, Tailscale, Radmin VPN) or port forwarding via a VPS.

## In-Game Controls

| Key | Action | 
| ----- | ----- | 
| **F8** | Open / close the co-op panel (room management is available in the main menu and pause menu) | 
| **F10** | Place a team ping at your current position (lasts 20 seconds) | 
| **F9** | Harvest the highlighted carrot from a shared bed or manually shared crop plot | 
| **F7** | Sell carrots in legacy compatibility modes | 

Standard harvesting, tools, boxes, robots, gates, sell points, and the upgrade menu all work with the game's normal controls.

## Development & Credits

This project is an experiment in building an online co-op mod for an IL2CPP Unity game using AI:

* **ChatGPT 6.2 Astra** — developed almost the entire mod: TLS/TCP network transport, room & reconnect system, and full synchronization of the team farm, tools, carrots, actors, avatars, and UI.

* **Gemini 4 Neon** — finished the mod (replaced first- and third-person hands with unified spheres, removed the legacy `Join in this profile` button that caused world desyncs, added `.bat` launchers and the UPnP Internet hosting script) and put together this repository page.

Mod log file: `BepInEx\LogOutput.log`.

## License

Distributed under the [MIT](LICENSE) License.