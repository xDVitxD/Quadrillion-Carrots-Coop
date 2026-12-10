# Quadrillion Carrots Coop

**Language:** English | [Русский](README.ru.md)

> **⚠️ Disclaimer:** This is an **unofficial fan-made mod** created by the community for online co-op play. It is not affiliated with the game's developers (**OWN IT SOLUTIONS**) and is provided "as is."
>
> Built and tested for game **Build 27146853** (Windows x64, Unity `6000.6.7f1`).

**Quadrillion Carrots Coop** adds full co-op multiplayer for up to **16 players** (1 host and up to 15 guests) to *Quadrillion Carrots* via **Steam P2P (Spacewar AppID 480)** or direct TLS/TCP over LAN and the Internet (completely without Steam).

## Screenshots

### Friend at Spawn
![Friend at Spawn](docs/screenshots/FridendAtSpawn.png)

### Friend at the Field
![Friend at the Field](docs/screenshots/FriendAtField.png)

### Friend Working
![Friend Working](docs/screenshots/FriendWorking.png)

## Key Features

* **Rooms for up to 16 players (`QCC 18`):** End-to-end encrypted TLS/TCP networking (default port `27021`) with optional **Steam Networking P2P relay** via Spacewar (`AppID 480`), **F7** one-click friend join, and live **Steam Rich Presence** invites — or completely offline LAN / UPnP / VPN play without Steam.
* **6 Character Skins & 16 Colors:** Live in-game character switching in **F8** between **Farmer**, **Gnome**, **Scarecrow**, **Mini-Bot**, **Sprout**, and **Beekeeper** in any of 16 colors (+ Auto), with matching first-person white hand spheres and equipped tools.
* **Full-Game World & Robot Sync:** Full synchronization of fields, planted and loose carrots (ACK-delta), all tools, gates, sell points, carrot boxes, mandragoras, explosive carrots, elevators & hatches, doors, safes (+ code), fountains (+ timed buffs), shooting targets (+ golden grenade launcher unlock), coin piles, cats, chests, collectables, pullable props, propeller boxes, energy balls, replant lever, teleports, upgrades, and full robot visuals/audio/petting/propellers.
* **Social Overlay, Chat & Map:** Text chat (**Enter**), quick chat (**F6**, keys `1–6`) with overhead bubbles, 50m overhead nicknames (automatic Steam name or custom name in **F8**) and live ping (`ms`), host **Kick**, teammates & waypoints on the game map, **Middle Click** pings / **Shift + Middle Click** waypoints, and **F10** team statistics (session & all-time).
* **Anti-Pause & Co-op Physics:** Opening the pause menu or Alt-Tabbing does not freeze the world for teammates while connected; player controls automatically lock while typing in chat or **F8**. Includes guest explosion knockback, physical box pushing, synced sale VFX, and shared hand-pull progress.
* **Isolated Saves, Reconnect & Auto-Updates:** Co-op profiles are stored separately from single-player saves; guests join in a clean temporary world with a 2-minute reconnect lease. Includes in-game GitHub update check, `Update.bat`, prebuilt DLL support, and `Collect-Logs.bat`.

## Requirements

* **Quadrillion Carrots** version **Build 27146853** (Windows x64, Unity `6000.6.7f1`).
* **.NET SDK 8** or newer (required for first-time interop setup and building from source; releases containing `prebuilt\QuadrillionCarrotsCoop.dll` can install/update the plugin without SDK).
* Matching game build and compatible mod version for the host and all guests.

## Installation

1. Make sure you have launched the game at least once with its normal settings, then close it.
2. Download the latest release archive and extract the `QuadrillionCarrotsCoop` folder directly inside your game directory (next to `Quadrillion_Carrots.exe`).
3. Double-click **`Install.bat`** (or run the following in PowerShell from the game folder):
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\QuadrillionCarrotsCoop\scripts\Install.ps1
   ```
4. The installer automatically sets up BepInEx, generates interop assemblies from your local game files, and installs `BepInEx\plugins\QuadrillionCarrotsCoop.dll`.

> Running `Install.bat` again updates the plugin and backs up the previous version to `BepInEx\QuadrillionCarrotsCoop.previous`. To roll back an update, run:
> ```powershell
> powershell -NoProfile -ExecutionPolicy Bypass -File .\QuadrillionCarrotsCoop\scripts\Install.ps1 -Rollback
> ```

## Launching & Connecting

All launchers are located inside the `QuadrillionCarrotsCoop` folder and can be started with a double-click:

| File | Description |
| :--- | :--- |
| **`Install.bat`** | Install or rebuild the mod |
| **`Update.bat`** | Auto-update to the latest GitHub Release |
| **`Play-Steam.bat`** | Unified Steam P2P launcher (Spacewar AppID `480`) for both Host and Guest (F8, F7, Rich Presence) |
| **`Launch-Coop.bat`** | Standard launch with the co-op profile (`default`) |
| **`Host-LAN.bat`** | Launch a host room for a local network (LAN) |
| **`Guest-LAN.bat`** | Launch a temporary guest world to join a LAN room |
| **`Host-Internet.bat`** | Launch a host room with automatic UPnP port forwarding (`TCP 27021`) and public IP display |
| **`Guest-Internet.bat`** | Launch a temporary guest world to join an Internet room |
| **`Collect-Logs.bat`** | Pack BepInEx & co-op logs to a Desktop zip for troubleshooting |

### How to Play Together

* **Via Steam P2P (recommended, no VPN/ports needed):**
  1. Make sure Steam is running and both players launch **`Play-Steam.bat`**.
  2. **Host:** Load your world, press **F8 → Host room → Invite Steam** (or **Copy invite link**).
  3. **Friend:** Press **F7** when the host banner appears, accept the Steam Rich Presence invite / click *Join Game* in Steam, or paste the link in **F8 → Join room**.
* **Without Steam (LAN / Internet / VPN):**
  1. **Host:** Run `Host-LAN.bat` (LAN/offline) or `Host-Internet.bat` (Internet/UPnP), load your world, press **F8 → Copy invite link**.
  2. **Guest:** Run `Guest-LAN.bat`, `Guest-Internet.bat`, or `Launch-Coop.bat`, press **F8 → Paste invite link → Join room**.

### Network Setup (Direct Host Only)

* **Local Network (LAN):** Run once in an elevated (Administrator) PowerShell:
  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File .\QuadrillionCarrotsCoop\scripts\Install.ps1 -AllowHostingOnPrivateNetwork
  ```
* **Internet:** Allow inbound `TCP 27021` connections in Windows Firewall (run as Administrator and adjust the path to `Quadrillion_Carrots.exe` if needed):
  ```powershell
  New-NetFirewallRule -DisplayName "Quadrillion Carrots Coop (Internet, TCP 27021)" -Direction Inbound -Action Allow -Protocol TCP -LocalPort 27021 -Program "D:\Games\Quadrillion Carrots\Quadrillion_Carrots.exe"
  ```
  If your router does not support UPnP, forward `TCP 27021` manually. Behind CGNAT, use **`Play-Steam.bat`** or a shared VPN (ZeroTier, Tailscale, Radmin VPN).

## In-Game Controls

| Key | Action |
| :---: | :--- |
| **F8** | Open / close the co-op panel (room management, character skin, avatar color, nickname, players & Kick) |
| **F7** | One-click join a Steam friend hosting a room |
| **Enter** | Open text chat (Enter sends, Esc cancels) |
| **F6** | Open quick chat menu (keys `1–6` send phrases with overhead bubbles) |
| **Middle Click** | Drop a ping marker where you are looking (`Shift + Middle Click` sets a persistent map waypoint) |
| **F10** | Toggle Team Statistics overlay (This Session → All Time → Hide) |
| **F9** | Harvest the highlighted carrot from a shared bed or manually shared crop plot |

## Development & Credits

This project is an experiment in building an online co-op mod for an IL2CPP Unity game using AI:

* **ChatGPT 6.2 Astra** — developed the core mod foundation: TLS/TCP network transport, room & reconnect system, and core synchronization of the team farm, tools, carrots, actors, base avatar, and UI.
* **Gemini 4 Neon** — expanded and polished the mod through `v1.0.15` (`QCC 16–18`, ACK-delta loose carrots, explosion pooling & FPS optimizations, Steam P2P via Spacewar `480` & Rich Presence, anti-pause, full world & robot sync, 6 character skins & color picker, chat/map/pings/stats/kick/nicknames, `.bat` launchers, `Update.bat`, `Collect-Logs.bat`, and the GitHub Pages site).

Mod log file: `BepInEx\LogOutput.log`.

## License

Distributed under the [MIT](LICENSE) License.
