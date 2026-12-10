extern alias UnityCore;

using System.Globalization;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using Il2CppInterop.Runtime.Attributes;
using QuadrillionCarrots;
using QuadrillionCarrots.AI;
using QuadrillionCarrots.Upgrades;
using UnityEngine;
using UnityCore::UnityEngine;
using BitOperations = System.Numerics.BitOperations;

namespace QuadrillionCarrotsCoop;

public sealed class CoopBehaviour : MonoBehaviour
{
    private enum RoomField { None, Address, Port, Invite, ShareAddress, Nickname }
    private enum RoomPage { Main, Fields, Upgrades }
    private enum GuestReload { None, Requested, Menu, Gameplay }

    private const int SnapshotIntervalMs = 100;
    private const int PickupQueueTimeoutMs = 1500;
    private const int FieldSnapshotIntervalMs = 1000;
    private const int LegacyRejoinAttempts = 2;
    private const int RejoinDelayMs = 1000;
    private const int HarvestRowHeight = 20;
    private const int FieldsPerPage = 7;
    private readonly Dictionary<int, RemoteAvatar> avatars = new();
    private readonly bool loopbackOnly = Environment.GetCommandLineArgs().Contains("-qc-coop-loopback");
    private readonly Func<int, PlayerPose, bool> harvestNative;
    private FirstPersonHands? firstPersonHands;
    private PresenceSession? session;
    private PresenceSession? suspendedRoom;
    private NatMapper? natMapper;
    private string? lastNatStatus;
    private bool shareAddressEdited;
    internal static CoopBehaviour? Active { get; private set; }
    private RoomInvite? joinedRoom;
    private RoomInvite? pendingGuestJoin;
    private GuestReload guestReload;
    private long guestReloadDeadline;
    private int rejoinAttempt;
    private long nextRejoin;
    private long rejoinDeadline;
    private SharedBedView? bedView;
    private NativePlot? nativePlot;
    private TeamFarm? teamFarm;
    private ZoneCatalog? zoneCatalog;
    private FieldCatalog? fieldCatalog;
    private FieldSnapshot? fieldSnapshot;
    private NativeWorldCatalog? guestWorld;
    private NativeFarmUpgrades? guestUpgrades;
    private GuestRoots? guestRoots;
    private GuestActors? guestActors;
    private WorldExtrasSync? guestExtras;
    private SocialOverlay? socialOverlay;
    private CoopStats? coopStats;
    private (WorldAction Action, int Target, BedPosition Point, int Level, int Farm, long Expires, bool Priority)? queuedPickup;
    private int lastHandActionFrame = -1;
    private int lastFeedback;
    private int lastInteractionAudio;
    private readonly List<Vector3> tickExplosions = new();
    private readonly List<int> scratchHarvestIds = new();
    private bool usedSharedWorld;
    private bool followHostZones;
    private bool teamFarmEnabled;
    private bool teamFarmUnavailable;
    private string? lastSharedWorldStatus;
    private int targetCarrot = -1;
    private int targetNative = -1;
    private long? lastCarrotsCollected;
    private long nextSnapshot;
    private long nextFieldSnapshot;
    private long leaveDeadline;
    private long harvestNoticeUntil;
    private bool wasHarvestPending;
    private long saleNoticeUntil;
    private bool wasSalePending;
    private bool panelOpen;
    private bool forcedCursorUnlock;
    private RoomPage roomPage;
    private int fieldPage;
    private bool showOpenFieldsOnly;
    private (FieldCatalog Catalog, int Index, BedPosition Position)? fieldWaypoint;
    private bool previousRunInBackground;
    private bool quitting;
    private RoomField focusedField;
    private bool selectAll;
    private int sessionPort;
    private string address = "127.0.0.1";
    private string portText = "27021";
    private string inviteCode = "";
    private string shareAddress = "";
    private string notice = "";

    public CoopBehaviour(IntPtr pointer) : base(pointer) => harvestNative = HarvestNative;

    private void Start()
    {
        Active = this;
        if (CoopProfile.Name == null)
            return;

        if (SteamRelay.PreferSteamMode)
            SteamRelay.EnsureInitialized();
        var startupInvite = Environment.GetEnvironmentVariable("QC_COOP_INVITE");
        if (!string.IsNullOrWhiteSpace(startupInvite))
            Environment.SetEnvironmentVariable("QC_COOP_INVITE", null);
        else if (SteamRelay.TryReadLaunchInvite(out var steamLaunchInvite))
            startupInvite = steamLaunchInvite;
        if (!string.IsNullOrWhiteSpace(startupInvite))
        {
            panelOpen = true;
            if (FillInvite(startupInvite))
                JoinFromMenu();
            return;
        }

        var args = Environment.GetCommandLineArgs();
        var host = Array.IndexOf(args, "-qc-coop-host");
        if (host >= 0 && host + 1 < args.Length)
        {
            panelOpen = true;
            portText = args[host + 1];
            StartSession(true);
        }
    }

    private void Update()
    {
        var now = Environment.TickCount64;
        socialOverlay ??= new SocialOverlay();
        coopStats ??= new CoopStats();
        SteamRelay.Tick();
        if (SteamRelay.TryConsumeRichPresenceInvite(out var rpInvite))
        {
            if (session != null)
                StopSession("Joining Steam invite...");
            panelOpen = true;
            if (FillInvite(rpInvite))
                JoinFromMenu();
            return;
        }
        if (session == null)
            SteamRelay.ScanHostingFriends(now);
        NoPause.Tick(Game.World, IsConnectedWithPeers);
        if (session != null)
        {
            session.LocalPreferredColor = socialOverlay.PreferredColor;
            session.LocalPreferredSkin = socialOverlay.PreferredSkin;
            session.LocalDisplayName = socialOverlay.EffectiveName;
        }
        var activeWorld = PlayableWorld();
        var needCursor = activeWorld != null && activeWorld.IsLoaded && !activeWorld.IsPaused && (panelOpen || socialOverlay.IsChatOpen);
        var blockMove = activeWorld != null && activeWorld.IsLoaded && !activeWorld.IsPaused && (socialOverlay.IsChatOpen || (panelOpen && focusedField != RoomField.None));
        NoPause.SetUiInputLock(activeWorld, blockMove);
        if (needCursor)
        {
            if (Cursor.lockState != CursorLockMode.None || !Cursor.visible)
            {
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
                forcedCursorUnlock = true;
            }
        }
        else if (forcedCursorUnlock)
        {
            forcedCursorUnlock = false;
            if (activeWorld != null && activeWorld.IsLoaded && !activeWorld.IsPaused && !NoPause.IsMenuOpen)
            {
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
            }
        }
        socialOverlay.Tick(session, activeWorld, activeWorld != null ? ReadLocalPose(activeWorld) : null, now);
        coopStats.Tick(session, now);
        if (session == null)
        {
            if (pendingGuestJoin is { } pending)
                ReloadGuestWorld(pending, now);
            else if (nextRejoin != 0 && now >= nextRejoin && joinedRoom is { } invite)
            {
                nextRejoin = 0;
                if (suspendedRoom is { } room)
                {
                    room.Rejoin(invite);
                    suspendedRoom = null;
                    BeginSession(room, invite.Port);
                }
                else
                    BeginSession(PresenceSession.Join(invite.Address, invite.Port, invite.Code), invite.Port);
            }
            return;
        }

        if (session.Failure is { } failure)
        {
            CoopPlugin.Logger.LogWarning(failure);
            var canResume = session.CanRejoin;
            var canRetry = canResume ? rejoinDeadline == 0 || now < rejoinDeadline : rejoinAttempt < LegacyRejoinAttempts;
            if (leaveDeadline == 0 && joinedRoom != null && session.IsTransportFailure && canRetry &&
                (rejoinAttempt > 0 || session.Players.Count > 0))
            {
                if (canResume && rejoinDeadline == 0)
                    rejoinDeadline = now + SessionTransport.ResumeWindowMs;
                suspendedRoom = canResume ? session : null;
                ClearRoom();
                rejoinAttempt++;
                nextRejoin = now + Math.Min(rejoinAttempt, 5) * RejoinDelayMs;
            }
            else
                StopSession(failure);
            return;
        }

        var world = PlayableWorld();
        if (teamFarm is { } farm && !farm.IsCurrent(Game.World is { IsLoaded: true } loaded ? loaded : null))
            StopTeamFarm("Team farm waiting for the host to load a world.");
        var zoneWorld = CoopProfile.Name != null ? world : null;
        if (zoneWorld == null)
            zoneCatalog = null;
        if (world == null)
        {
            fieldCatalog = null;
            fieldSnapshot = null;
            fieldWaypoint = null;
            teamFarmUnavailable = false;
        }
        session.KeepBedInScene(world?.GameplaySceneIndex);
        var collected = world?.Statistics?.CarrotsCollected;
        if (collected is { } current && lastCarrotsCollected is { } previous && previous >= 0 && current > previous)
            session.AddLocalCarrots(current - previous);
        lastCarrotsCollected = collected;

        if (now >= nextSnapshot)
        {
            nextSnapshot = now + SnapshotIntervalMs;
            var pose = world != null ? ReadLocalPose(world) : null;
            if (zoneWorld != null && zoneCatalog?.IsCurrent(zoneWorld) != true)
                zoneCatalog = ZoneCatalog.Create(zoneWorld);
            if (world != null && session.SupportsWorld)
                ReadFields(world, now);
            if (teamFarmEnabled && !teamFarmUnavailable && teamFarm == null && pose != null)
                StartTeamFarm();
            if (session.IsHost)
                session.HostTeamMode = !teamFarmEnabled ? TeamWorldMode.Compatibility :
                    teamFarmUnavailable ? TeamWorldMode.Unavailable : TeamWorldMode.Loading;
            UpdateNativePlot(world, pose);
            try
            {
                PrepareGuestWorld(world, pose, now);
                session.Tick(pose, session.IsHost ? zoneCatalog?.Capture() : null, fieldSnapshot, harvestNative,
                    pose != null ? ReadEquipment(world!) : default);
                ApplyGuestWorld();
                if (!session.IsHost && CoopProfile.IsGuest && session.Players.Count > 0)
                    LogSharedWorldStatus(world);
            }
            catch (Il2CppInterop.Runtime.Il2CppException error) when (teamFarm != null)
            {
                StopTeamFarmAfterError(error);
            }
            catch (Exception error) when (CoopProfile.IsGuest && error is Il2CppInterop.Runtime.Il2CppException or InvalidDataException)
            {
                CoopPlugin.Logger.LogWarning($"Shared world: {error}");
                StopSession("The guest world could not apply the host's state.");
                return;
            }
            if (rejoinAttempt != 0 && session.Players.Count > 0 && !session.IsRestoring && session.Failure == null)
            {
                rejoinAttempt = 0;
                rejoinDeadline = 0;
                notice = session.RestoreNotice ?? "Rejoined the room.";
            }
            if (followHostZones && leaveDeadline == 0 && session.Failure == null && session.HostZones is { } hostZones)
                zoneCatalog?.OpenHostZones(hostZones);
            SyncAvatars(pose?.Scene);
            PlayFeedback(world, pose?.Scene);
            SyncBed(pose);
            if (wasHarvestPending && !session.IsHarvestPending)
            {
                harvestNoticeUntil = now + 1800;
                if (!session.IsHost && !session.IsRestoring && session.LastHarvestAccepted == true)
                    FarmAudio.PlayGuestPickup();
            }
            wasHarvestPending = session.IsHarvestPending;
            if (wasSalePending && !session.IsSalePending)
            {
                saleNoticeUntil = now + 2500;
                if (!session.IsHost && !session.IsRestoring && session.LastSaleQuantity is > 0)
                    FarmAudio.PlayGuestCoins();
            }
            wasSalePending = session.IsSalePending;
            if (!session.IsHost && !session.IsRestoring && session.LastInteraction is { Sequence: > 0 } receipt &&
                receipt.Sequence != lastInteractionAudio)
            {
                lastInteractionAudio = receipt.Sequence;
                if (receipt.Accepted)
                    FarmAudio.PlayGuestInteraction(session.LastWorldAction, receipt.Quantity, world?.Player?.transform.position ?? default);
            }
            SendQueuedPickup(world, now);
        }

        if (leaveDeadline != 0 && (!(session.HasUnconfirmedHarvest || session.IsSalePending || session.IsInteractionPending) || now >= leaveDeadline))
        {
            StopSession("Room closed.");
            return;
        }

        if (natMapper != null && session.IsHost)
        {
            var natStatus = natMapper.Status;
            if (natStatus != lastNatStatus)
            {
                lastNatStatus = natStatus;
                if (string.IsNullOrEmpty(notice) || notice.StartsWith("NAT:", StringComparison.Ordinal))
                    notice = natStatus;
            }
            if (!shareAddressEdited && natMapper.ExternalAddress is { Length: > 0 } mapped && shareAddress != mapped)
                shareAddress = mapped;
        }
        foreach (var avatar in avatars.Values)
            avatar.Move(Time.unscaledDeltaTime);
        guestRoots?.Animate(now);
        guestActors?.Animate(now);
    }

    private void LateUpdate()
    {
        var world = PlayableWorld();
        var rig = world?.Tools?._toolRoot;
        if (rig == null)
        {
            firstPersonHands?.Dispose();
            firstPersonHands = null;
            return;
        }
        if (firstPersonHands?.IsAttachedTo(rig) != true)
        {
            firstPersonHands?.Dispose();
            firstPersonHands = FirstPersonHands.Create(rig);
        }
        firstPersonHands?.Animate(world!);
    }

    private void OnGUI()
    {
        var input = Event.current;
        if (input.type == EventType.KeyUp && input.keyCode == KeyCode.F8)
        {
            panelOpen = !panelOpen;
            focusedField = RoomField.None;
            input.Use();
        }

        var world = Game.World;
        var canManageRoom = world == null || !world.IsLoaded || world.IsPaused || panelOpen;
        if (session == null && SteamRelay.ActiveFriendHost is { } friendHost)
        {
            GUI.Box(new Rect(14, 14, 420, 28), $"{friendHost.FriendName} is hosting Coop — press F7 to join!");
            if (input.type == EventType.KeyUp && input.keyCode == KeyCode.F7)
            {
                input.Use();
                if (FillInvite(friendHost.InviteLink))
                    JoinFromMenu();
                return;
            }
        }
        socialOverlay?.DrawHud(input, session, world, avatars, coopStats ??= new CoopStats(), Environment.TickCount64, blockHotkeys: panelOpen || focusedField != RoomField.None);
        if (rejoinAttempt != 0)
        {
            var status = rejoinDeadline != 0 ? "Rejoining room..." : $"Rejoining room ({rejoinAttempt}/{LegacyRejoinAttempts})...";
            if (panelOpen)
            {
                var rejoinX = Screen.width - 266;
                GUI.Box(new Rect(rejoinX, 12, 254, 74), status);
                if (GUI.Button(new Rect(rejoinX + 12, 46, 128, 26), "Cancel rejoin"))
                    StopSession("Rejoin cancelled.");
            }
            else
                GUI.Box(new Rect(Screen.width - 266, 12, 254, 25), status);
            return;
        }
        if (!panelOpen)
        {
            if (!canManageRoom)
            {
                DrawPlayHud(input, world);
                return;
            }
            if (!GUI.Button(new Rect(Screen.width - 140, 12, 128, 25), "Online (F8)"))
                return;
            panelOpen = true;
        }

        var width = Math.Min(496, Screen.width - 24);
        var left = Screen.width - width - 12;
        var x = left + 12;
        var contentWidth = width - 24;

        if (!canManageRoom)
        {
            var result = session?.RestoreNotice;
            var heightInGame = result == null ? 100 : 124;
            GUI.Box(new Rect(left, 12, width, heightInGame), "Quadrillion Carrots - Online (F8)");
            GUI.Label(new Rect(x, 44, contentWidth, 24), "Pause the game to manage the room.");
            if (session != null)
                GUI.Label(new Rect(x, 72, contentWidth, 24), RoomStatus());
            if (result != null)
                GUI.Label(new Rect(x, 98, contentWidth, 24), result);
            return;
        }

        if (session == null)
        {
            GUI.Box(new Rect(left, 12, width, 304), "Quadrillion Carrots - Online (F8)");
            DrawConnectionForm(x, contentWidth);
            DrawNicknameRow(x, 168, contentWidth);
            DrawAvatarSkinPicker(x, 196, contentWidth);
            DrawAvatarColorPicker(x, 224, contentWidth);
            GUI.Label(new Rect(x, 252, contentWidth, 24), notice);
            DrawProfile(x, 290, contentWidth);
            return;
        }

        if (roomPage == RoomPage.Fields)
        {
            DrawFieldReport(left, width);
            return;
        }
        if (roomPage == RoomPage.Upgrades)
        {
            DrawTeamUpgrades(left, width, world);
            return;
        }

        var harvestRows = session.Players.Count;
        var hasUpdate = UpdateChecker.AvailableVersion != null;
        var nickRowY = session.Bed != null ? 264f : 240f;
        var skinRowY = nickRowY + 28f;
        var colorRowY = skinRowY + 28f;
        var playerTop = colorRowY + 30f + (hasUpdate ? 22f : 0f);
        var height = harvestRows > 0 ? playerTop + 26f + harvestRows * HarvestRowHeight : colorRowY + 56f;
        GUI.Box(new Rect(left, 12, width, height), "Quadrillion Carrots - Online (F8)");
        DrawRoomControls(x, contentWidth);
        GUI.Label(new Rect(x, 190, contentWidth, 24), notice);
        DrawNicknameRow(x, nickRowY, contentWidth);
        DrawAvatarSkinPicker(x, skinRowY, contentWidth);
        DrawAvatarColorPicker(x, colorRowY, contentWidth);
        if (hasUpdate)
            GUI.Label(new Rect(x, colorRowY + 28f, contentWidth, 22f), $"Update available: v{UpdateChecker.AvailableVersion} — run Update.bat");
        if (session is { Players.Count: > 0 } room)
            DrawHarvest(room, x, contentWidth, playerTop);
        DrawProfile(x, height - 12, contentWidth);
    }

    private void DrawRoomControls(float x, float width)
    {
        GUI.Label(new Rect(x, 44, width, 24), RoomStatus());
        if (session!.IsHost)
            DrawHostControls(x, width);
        else
            DrawGuestControls(x, width);

        if (session?.SupportsWorld != true || leaveDeadline != 0)
            return;
        if (GUI.Button(new Rect(x, 162, 148, 24), "Field progress"))
            roomPage = RoomPage.Fields;
        if (session.Upgrades is { } upgrades)
        {
            var waiting = (upgrades.Backpack.Requester > 0 ? 1 : 0) + (upgrades.CarrotPrice.Requester > 0 ? 1 : 0);
            var label = waiting == 0 ? "Team upgrades" : $"Team upgrades ({waiting})";
            if (GUI.Button(new Rect(x + 156, 162, 148, 24), label))
                roomPage = RoomPage.Upgrades;
        }
        else if (session.Farm == null)
            GUI.Label(new Rect(x + 156, 162, width - 156, 24), "F10: Mark your position in the world");
    }

    private void DrawHostControls(float x, float width)
    {
        GUI.Label(new Rect(x, 72, 104, 24), "Invite address");
        if (loopbackOnly)
            GUI.Label(new Rect(x + 104, 72, width - 104, 24), shareAddress);
        else
        {
            var steamReady = SteamRelay.IsAvailable;
            var steamBtnWidth = steamReady ? 92f : 0f;
            var tunnelWidth = natMapper != null && !natMapper.IsTunnelActive ? 104f : 0f;
            var extraWidth = (tunnelWidth > 0 ? tunnelWidth + 6f : 0f) + (steamBtnWidth > 0 ? steamBtnWidth + 6f : 0f);
            var fieldWidth = width - 104 - extraWidth;
            var updated = DrawField(new Rect(x + 104, 73, fieldWidth, 22), RoomField.ShareAddress, shareAddress, 253);
            if (updated != shareAddress)
            {
                shareAddress = updated;
                shareAddressEdited = true;
            }
            var btnX = x + 104 + fieldWidth + 6f;
            if (steamBtnWidth > 0)
            {
                var isSteamAddr = SteamRelay.TryParseHost(shareAddress, out _);
                var btnLabel = isSteamAddr ? "Invite Steam" : $"Steam ({SteamRelay.AppId})";
                if (GUI.Button(new Rect(btnX, 72, steamBtnWidth, 24), btnLabel))
                {
                    var steamAddr = SteamRelay.FormatHostAddress(SteamRelay.MySteamId);
                    shareAddress = steamAddr;
                    shareAddressEdited = true;
                    if (RoomInvite.TryCreateFromEndpoint(steamAddr, sessionPort, session!.InviteCode!, out var steamInvite))
                    {
                        if (isSteamAddr && SteamRelay.OpenInviteOverlay(steamInvite.ToString()))
                            notice = "Steam invite overlay opened.";
                        else
                        {
                            SteamRelay.SetHostInvite(steamInvite.ToString());
                            GUIUtility.systemCopyBuffer = steamInvite.ToString();
                            notice = $"Steam ({SteamRelay.AppId}) invite link copied!";
                        }
                    }
                }
                btnX += steamBtnWidth + 6f;
            }
            if (tunnelWidth > 0 && GUI.Button(new Rect(btnX, 72, tunnelWidth, 24), "Internet tunnel"))
            {
                shareAddressEdited = false;
                natMapper!.RequestTunnel();
            }
        }

        var buttonWidth = (width - 16) / 3f;
        if (GUI.Button(new Rect(x, 100, buttonWidth, 26), "Copy invite link"))
        {
            if (RoomInvite.TryCreateFromEndpoint(shareAddress, sessionPort, session!.InviteCode!, out var invite))
            {
                GUIUtility.systemCopyBuffer = invite.ToString();
                notice = "Invite link copied.";
            }
            else
                notice = "Enter a LAN, VPN or public address for the invite.";
        }
        if (GUI.Button(new Rect(x + buttonWidth + 8, 100, buttonWidth, 26), "Copy invite code"))
        {
            GUIUtility.systemCopyBuffer = session!.InviteCode;
            notice = "Invite code copied. Share it with your IP and port.";
        }
        if (GUI.Button(new Rect(x + 2 * (buttonWidth + 8), 100, buttonWidth, 26), "Close room"))
        {
            StopSession("Room closed.");
            return;
        }

        var inWorld = PlayableWorld() != null;
        if (inWorld && session!.CanPlantBed && GUI.Button(new Rect(x, 132, buttonWidth, 26), "Plant shared bed"))
            PlantSharedBed();
        if (CoopProfile.Name == null)
            return;
        if (GUI.Button(new Rect(x + 2 * (buttonWidth + 8), 132, buttonWidth, 26),
            teamFarmEnabled ? "Stop team farm" : "Start team farm"))
        {
            if (teamFarmEnabled)
            {
                teamFarmEnabled = false;
                teamFarmUnavailable = false;
                StopTeamFarm("Team farm stopped.");
            }
            else
            {
                teamFarmEnabled = true;
                StartTeamFarm();
            }
        }
        if (!inWorld || teamFarmEnabled)
            return;
        var shareBounds = new Rect(x + buttonWidth + 8, 132, buttonWidth, 26);
        if (session!.NativeBed is { Remaining: > 0 })
        {
            if (GUI.Button(shareBounds, "Stop sharing crops"))
                StopSharingCrops("Stopped sharing native crops.");
        }
        else if (GUI.Button(shareBounds, "Share nearby crops"))
            ShareNearbyCrops();
    }

    private void DrawGuestControls(float x, float width)
    {
        if (leaveDeadline != 0)
        {
            GUI.Label(new Rect(x, 76, width, 26), "Waiting for the host to confirm your last actions...");
            return;
        }

        var connected = session!.Players.Count != 0;
        if (GUI.Button(new Rect(x, 76, 148, 26), connected ? "Leave room" : "Cancel"))
        {
            if (connected && (session.HasUnconfirmedHarvest || session.IsSalePending || session.IsInteractionPending))
            {
                leaveDeadline = Environment.TickCount64 + 1500;
                nextSnapshot = 0;
            }
            else
                StopSession("Room closed.");
            return;
        }

        if (!connected || CoopProfile.IsGuest || CoopProfile.Name == null)
            return;
        ZoneSnapshot? matchingZones = session.HostZones is { } zones && zoneCatalog?.Matches(zones) == true ? zones : null;
        if ((matchingZones != null || followHostZones) && GUI.Button(new Rect(x + 164, 115, 232, 26),
            followHostZones ? "Stop following host zones" : "Follow host zones (save here)"))
        {
            followHostZones = !followHostZones;
            notice = followHostZones ? "Opened zones will be saved to this profile." : "Stopped following. Opened zones stay open.";
        }
        var zoneStatus = matchingZones is { } currentZones
            ? $"Host zones open: {BitOperations.PopCount(currentZones.Unlocked)} | Following: {(followHostZones ? "on" : "off")}"
            : "Host zones: waiting for a matching 0.5+ co-op world.";
        GUI.Label(new Rect(x, 139, width, 24), zoneStatus);
    }

    private static void DrawProfile(float x, float y, float width)
    {
        var profile = CoopProfile.IsGuest ? "Temporary guest world" :
            CoopProfile.Name is { } name ? $"Co-op save profile: {name}" : "Solo save profile";
        GUI.Label(new Rect(x, y, width, 24), profile);
    }

    private void DrawFieldReport(float left, float width)
    {
        GUI.Box(new Rect(left, 12, width, 351), "Host field progress");
        var x = left + 12;
        var contentWidth = width - 24;
        if (GUI.Button(new Rect(x, 43, 76, 25), "Room"))
        {
            roomPage = RoomPage.Main;
            return;
        }

        var snapshot = session!.HostFields;
        if (fieldCatalog is not { } catalog || !catalog.Matches(snapshot))
        {
            GUI.Label(new Rect(x, 80, contentWidth, 24), "Waiting for matching worlds and the host's field report.");
            return;
        }

        var fields = snapshot!.Fields;
        if (GUI.Button(new Rect(x + 84, 43, 96, 25), showOpenFieldsOnly ? "Show all" : "Open only"))
        {
            showOpenFieldsOnly = !showOpenFieldsOnly;
            fieldPage = 0;
        }
        var openCount = 0;
        var remaining = 0L;
        foreach (var field in fields)
        {
            if (!field.IsOpen)
                continue;
            openCount++;
            remaining += Math.Max(0L, (long)field.Total - field.Pulled);
        }
        var order = showOpenFieldsOnly ? catalog.DisplayOrder.Where(index => fields[index].IsOpen) : catalog.DisplayOrder;
        var count = showOpenFieldsOnly ? openCount : fields.Length;
        var pages = Math.Max(1, (count + FieldsPerPage - 1) / FieldsPerPage);
        fieldPage = Math.Min(fieldPage, pages - 1);
        if (fieldPage > 0 && GUI.Button(new Rect(left + width - 148, 43, 64, 25), "Prev"))
            fieldPage--;
        if (fieldPage + 1 < pages && GUI.Button(new Rect(left + width - 76, 43, 64, 25), "Next"))
            fieldPage++;
        GUI.Label(new Rect(x + 188, 43, 110, 25), $"Page {fieldPage + 1}/{pages}");
        GUI.Label(new Rect(x, 76, contentWidth, 22), $"Open fields: {openCount}/{fields.Length} | Unpulled: {remaining:N0}");
        var columnWidth = (contentWidth - 66) / 2;
        var countsX = x + columnWidth;
        var soldX = countsX + columnWidth * 0.62f;
        var markX = x + contentWidth - 60;
        GUI.Label(new Rect(x, 101, columnWidth, 22), "Zone / field");
        GUI.Label(new Rect(countsX, 101, soldX - countsX, 22), "Pulled / total");
        GUI.Label(new Rect(soldX, 101, markX - soldX, 22), "Sold");
        var y = 124;
        foreach (var index in order.Skip(fieldPage * FieldsPerPage).Take(FieldsPerPage))
        {
            var field = fields[index];
            GUI.Label(new Rect(x, y, columnWidth, 24), catalog.Label(index));
            if (field.IsOpen)
            {
                GUI.Label(new Rect(countsX, y, soldX - countsX, 24), $"{field.Pulled:N0} / {field.Total:N0}");
                GUI.Label(new Rect(soldX, y, markX - soldX, 24), $"{field.Sold:N0}");
                var marked = fieldWaypoint is { } current && current.Catalog == catalog && current.Index == index;
                if (GUI.Button(new Rect(markX, y, 60, 23), marked ? "Clear" : "Mark"))
                {
                    if (marked)
                        fieldWaypoint = null;
                    else
                        MarkField(catalog, index);
                }
            }
            else
                GUI.Label(new Rect(countsX, y, columnWidth, 24), "Locked");
            y += 25;
        }

        if (remaining > 0 && GUI.Button(new Rect(x, 307, 174, 25), "Nearest unpulled field") &&
            PlayableWorld() is { } world && ReadLocalPose(world) is { } player)
            MarkField(catalog, catalog.FindNearestUnfinished(snapshot, player));
        if (fieldWaypoint is { } waypoint && waypoint.Catalog == catalog)
            GUI.Label(new Rect(x, 334, contentWidth, 24), $"Marked: {catalog.Label(waypoint.Index)}");
    }

    [HideFromIl2Cpp]
    private void MarkField(FieldCatalog catalog, int index)
    {
        if (index < 0)
            return;

        var center = catalog.Center(index);
        if (center.IsValid)
            fieldWaypoint = (catalog, index, center);
    }

    [HideFromIl2Cpp]
    private void DrawTeamUpgrades(float left, float width, WorldService? world)
    {
        GUI.Box(new Rect(left, 12, width, 248), "Team upgrades");
        var x = left + 12;
        var contentWidth = width - 24;
        if (GUI.Button(new Rect(x, 43, 76, 25), "Room"))
        {
            roomPage = RoomPage.Main;
            return;
        }

        var room = session!;
        if (room.Farm is not { } farm || room.Upgrades is not { } offers || world?.GameplaySceneIndex != farm.Scene ||
            (!room.IsHost && fieldCatalog?.Matches(room.HostFields) != true))
        {
            var message = UpgradeMessage(room.LastUpgradeOutcome) ?? "Waiting for a matching team farm.";
            GUI.Label(new Rect(x, 84, contentWidth, 24), message);
            return;
        }
        DrawUpgradeOffer(room, farm, FarmUpgradeKind.Backpack, offers.Backpack, "Backpack capacity", x, 80, contentWidth);
        DrawUpgradeOffer(room, farm, FarmUpgradeKind.CarrotPrice, offers.CarrotPrice, "Carrot sale price", x, 148, contentWidth);
        var status = room.IsHost ? notice : UpgradeMessage(room.LastUpgradeOutcome) ??
            (room.IsUpgradePending ? "Sending your request..." : "The host approves each purchase.");
        GUI.Label(new Rect(x, 224, contentWidth, 24), status);
    }

    [HideFromIl2Cpp]
    private void DrawUpgradeOffer(PresenceSession room, FarmStatus farm, FarmUpgradeKind kind, UpgradeOffer offer,
        string label, float x, float y, float width)
    {
        var progress = offer.MaxLevel > 0 ? $"{offer.Level}/{offer.MaxLevel}" : "Unavailable";
        var title = $"{label}: {progress}";
        if (offer.Requester > 0)
            title += $" | Player {offer.Requester} requested";
        GUI.Label(new Rect(x, y, width, 24), title);
        if (!offer.Available)
        {
            if (offer.Level < offer.MaxLevel)
                GUI.Label(new Rect(x, y + 24, width, 24), "Locked by game progression.");
            return;
        }

        var affordable = farm.Coins >= offer.Price;
        var cost = $"Next level: {offer.Price:G8} coins";
        if (!affordable)
            cost += " (not enough coins)";
        GUI.Label(new Rect(x, y + 24, width - 163, 24), cost);
        if (room.IsHost && offer.Requester > 0)
        {
            var wasEnabled = GUI.enabled;
            GUI.enabled = wasEnabled && affordable;
            var approved = GUI.Button(new Rect(x + width - 152, y + 24, 72, 24), "Approve");
            GUI.enabled = wasEnabled;
            if (approved)
                ResolveUpgrade(kind, offer, true);
            if (GUI.Button(new Rect(x + width - 72, y + 24, 72, 24), "Decline"))
                ResolveUpgrade(kind, offer, false);
        }
        else if (!room.IsHost && offer.Requester == 0 && !room.IsUpgradePending &&
            GUI.Button(new Rect(x + width - 93, y + 24, 93, 24), "Request") && room.TryRequestUpgrade(kind, farm.Scene))
            nextSnapshot = 0;
    }

    [HideFromIl2Cpp]
    private void ResolveUpgrade(FarmUpgradeKind kind, UpgradeOffer offer, bool approve)
    {
        try
        {
            var outcome = session!.ResolveUpgrade(kind, offer, approve);
            notice = UpgradeMessage(outcome) ?? "The request is no longer available.";
            nextSnapshot = 0;
        }
        catch (Il2CppInterop.Runtime.Il2CppException error)
        {
            StopTeamFarmAfterError(error);
        }
    }

    [HideFromIl2Cpp]
    private static string? UpgradeMessage(UpgradeOutcome outcome) => outcome switch
    {
        UpgradeOutcome.Waiting => "Waiting for the host to approve your request.",
        UpgradeOutcome.Purchased => "Team upgrade purchased.",
        UpgradeOutcome.Declined => "The host declined the request.",
        UpgradeOutcome.Unavailable => "The upgrade request is no longer available.",
        _ => null
    };

    private void DrawNicknameRow(float x, float y, float width)
    {
        if (socialOverlay == null)
            return;
        if (socialOverlay.UsingSteamName)
        {
            GUI.Label(new Rect(x, y, width, 24), $"Nickname: {socialOverlay.EffectiveName} (Steam)");
            return;
        }
        GUI.Label(new Rect(x, y, 100, 24), "Nickname");
        var edited = DrawField(new Rect(x + 102, y + 1, width - 102, 22), RoomField.Nickname, socialOverlay.CustomName, 24);
        if (edited != socialOverlay.CustomName)
            socialOverlay.SetCustomName(edited);
    }

    private void DrawAvatarSkinPicker(float x, float y, float width)
    {
        var current = socialOverlay?.PreferredSkin ?? 0;
        GUI.Label(new Rect(x, y, 128, 24), $"Character: {RemoteAvatar.SkinName(current)}");
        if (GUI.Button(new Rect(x + 132, y, 52, 22), "Prev"))
            socialOverlay?.SetPreferredSkin((byte)(current == 0 ? RemoteAvatar.SkinCount - 1 : current - 1));
        if (GUI.Button(new Rect(x + 188, y, 52, 22), "Next"))
            socialOverlay?.SetPreferredSkin((byte)((current + 1) % RemoteAvatar.SkinCount));
        GUI.Label(new Rect(x + 248, y, width - 248, 22), $"({current + 1}/{RemoteAvatar.SkinCount}) live switch");
    }

    private void DrawAvatarColorPicker(float x, float y, float width)
    {
        var current = socialOverlay?.PreferredColor ?? 0;
        GUI.Label(new Rect(x, y, 128, 24), $"Avatar color: {RemoteAvatar.ColorName(current)}");
        if (GUI.Button(new Rect(x + 132, y, 52, 22), "Prev"))
            socialOverlay?.SetPreferredColor((byte)(current == 0 ? RemoteAvatar.PaletteCount : current - 1));
        if (GUI.Button(new Rect(x + 188, y, 52, 22), "Next"))
            socialOverlay?.SetPreferredColor((byte)(current >= RemoteAvatar.PaletteCount ? 0 : current + 1));
        if (GUI.Button(new Rect(x + 244, y, 52, 22), "Auto"))
            socialOverlay?.SetPreferredColor(0);
        if (session != null)
            GUI.Label(new Rect(x + 300, y, width - 300, 22), "Enter:Chat F6:Quick F10");
    }

    [HideFromIl2Cpp]
    private void DrawHarvest(PresenceSession room, float x, float width, float playerTop)
    {
        GUI.Label(new Rect(x, 216, width, 24), $"Team harvest: {room.RoomCarrotsCollected:N0}  |  MMB: Ping  |  Shift+MMB: Waypoint");
        if (room.Bed is { } bed)
            GUI.Label(new Rect(x, 240, width, 24), $"Shared bed: {bed.Remaining}/{SharedBed.Size} carrots left");
        scratchHarvestIds.Clear();
        foreach (var pid in room.Players.Keys)
            scratchHarvestIds.Add(pid);
        scratchHarvestIds.Sort();
        for (var row = 0; row < scratchHarvestIds.Count; row++)
        {
            var id = scratchHarvestIds[row];
            var player = room.Players[id];
            var name = room.GetDisplayName(id);
            if (id == room.LocalId)
                name += " (you)";
            var ping = room.GetPingMs(id);
            var pingText = ping > 0 ? $" [{ping}ms]" : "";
            var canKick = room.IsHost && id != SessionTransport.HostId;
            var labelW = canKick ? width - 64f : width;
            var rowY = playerTop + row * HarvestRowHeight;
            GUI.Label(new Rect(x, rowY, labelW, HarvestRowHeight),
                $"{name}{pingText}: {player.TotalCarrotsCollected:N0}");
            if (canKick && GUI.Button(new Rect(x + width - 58f, rowY, 54f, 20f), "Kick"))
            {
                if (room.KickPlayer(id))
                    notice = $"Kicked {name}.";
            }
        }
    }

    private void PlantSharedBed()
    {
        var world = PlayableWorld();
        if (world == null || ReadLocalPose(world) is not { } player)
            return;

        var positions = SharedBedView.FindPlantPositions(player);
        if (positions == null || !session!.TryPlantBed(player.Scene, positions))
        {
            notice = "Face a flat, open patch of ground and try again.";
            return;
        }

        nextSnapshot = 0;
        notice = "Bed planted ahead. Resume and press F9 near a carrot.";
    }

    private void ShareNearbyCrops()
    {
        var world = PlayableWorld();
        if (CoopProfile.Name == null || world == null || ReadLocalPose(world) is not { } pose)
            return;

        try
        {
            if (fieldCatalog == null || NativePlot.Create(world, pose) is not { } plot ||
                !session!.TryShareNativeBed(pose.Scene, plot.Positions))
            {
                notice = "Stand by unpulled carrots in an open field and try again.";
                return;
            }
            nativePlot = plot;
            nextSnapshot = 0;
            notice = "Crops shared. Resume and press F9 near the shared carrots.";
        }
        catch (Il2CppInterop.Runtime.Il2CppException error)
        {
            StopSharingAfterError(error);
        }
    }

    private void StartTeamFarm()
    {
        var world = PlayableWorld();
        if (CoopProfile.Name == null || session?.IsHost != true || world == null)
        {
            notice = "Load a co-op world to start the team farm.";
            return;
        }

        try
        {
            if (fieldCatalog?.IsCurrent(world) != true)
                fieldCatalog = FieldCatalog.Create(world);
            teamFarm = new TeamFarm(world, session.NextWorldId, RecordNativePickup, session.CreditHarvest, RecordNativeSale);
            if (fieldCatalog == null || teamFarm.Team.Mode != TeamWorldMode.Active)
            {
                teamFarmUnavailable = true;
                StopTeamFarm("This game world has an unsupported co-op catalog.");
                CoopPlugin.Logger.LogWarning(notice);
                return;
            }
            nativePlot = null;
            session.SetFarm(teamFarm);
            teamFarmEnabled = true;
            teamFarmUnavailable = false;
            nextSnapshot = 0;
            notice = "Team farm open to this room. Use the game's harvest and sale controls.";
            CoopPlugin.Logger.LogInfo($"Team farm ready: scene {teamFarm.Scene}, world {teamFarm.Team.Catalog}, upgrades {teamFarm.Team.Upgrades}.");
        }
        catch (Il2CppInterop.Runtime.Il2CppException error)
        {
            StopTeamFarmAfterError(error);
        }
    }

    private void StopTeamFarm(string message)
    {
        teamFarm?.Dispose();
        teamFarm = null;
        session?.SetFarm(null);
        nextSnapshot = 0;
        notice = message;
    }

    [HideFromIl2Cpp]
    private void StopTeamFarmAfterError(Exception error)
    {
        CoopPlugin.Logger.LogWarning($"Team farm: {error}");
        teamFarmUnavailable = true;
        StopTeamFarm("The game could not continue the team farm.");
    }

    [HideFromIl2Cpp]
    private void UpdateNativePlot(WorldService? world, PlayerPose? pose)
    {
        if (nativePlot == null || session?.NativeBed is not { } bed || !session.IsHost)
            return;
        if (!nativePlot.IsLocal(world, pose))
        {
            StopSharingCrops("The host left the shared crop area.");
            return;
        }

        try
        {
            session.UpdateNativeBed(nativePlot.FindUnavailable(bed), nativePlot.CanHarvest);
        }
        catch (Il2CppInterop.Runtime.Il2CppException error)
        {
            StopSharingAfterError(error);
        }
    }

    [HideFromIl2Cpp]
    private bool HarvestNative(int index, PlayerPose pose)
    {
        try
        {
            if (nativePlot is not { } plot || !plot.TryHarvest(index, pose))
                return false;

            RecordNativePickup();
            return true;
        }
        catch (Il2CppInterop.Runtime.Il2CppException error)
        {
            StopSharingAfterError(error);
            return false;
        }
    }

    private void RecordNativePickup(int quantity = 1)
    {
        // The room credits this pickup to the picker. Exclude it from the host's ordinary stats delta.
        if (lastCarrotsCollected is { } previous)
            lastCarrotsCollected = previous + quantity;
        nextFieldSnapshot = 0;
    }

    private void RecordNativeSale() => nextFieldSnapshot = 0;

    private void StopSharingCrops(string message)
    {
        nativePlot = null;
        session?.ClearNativeBed();
        nextSnapshot = 0;
        notice = message;
    }

    [HideFromIl2Cpp]
    private void StopSharingAfterError(Exception error)
    {
        CoopPlugin.Logger.LogWarning($"Native crops: {error.Message}");
        StopSharingCrops("The game could not share its crops.");
    }

    private void ReadFields(WorldService world, long now)
    {
        if (now < nextFieldSnapshot && fieldCatalog?.IsCurrent(world) == true)
            return;

        if (fieldCatalog?.IsCurrent(world) != true)
            fieldCatalog = FieldCatalog.Create(world);
        fieldSnapshot = session!.IsHost ? fieldCatalog?.Capture() : null;
        nextFieldSnapshot = now + FieldSnapshotIntervalMs;
    }

    private void DrawPlayHud(Event input, WorldService? world)
    {
        if (world == null || !world.IsLoaded || world.IsLoading || world.IsBenchmarkMode ||
            Game.State?.IsTransitioning == true || session == null || leaveDeadline != 0)
            return;
        if (session.SupportsWorld)
        {
            if (!session.SupportsSocial && input.type == EventType.KeyUp && input.keyCode == KeyCode.F10 &&
                ReadLocalPose(world) is { } pose && session.TryPing(pose))
            {
                nextSnapshot = 0;
                input.Use();
            }
            if (world.Player != null)
            {
                var player = world.Player.transform.position;
                if (session.Ping is { } ping && ping.Scene == world.GameplaySceneIndex)
                {
                    var label = ping.Player == SessionTransport.HostId ? "Host" : $"Player {ping.Player}";
                    DrawWorldLabel(ping.Position, player, $"{label} ping", 36);
                }
                if (fieldWaypoint is { } field && field.Catalog == fieldCatalog && field.Catalog.Matches(session.HostFields) &&
                    session.HostFields!.Fields[field.Index].IsOpen)
                    DrawWorldLabel(field.Position, player, $"Field {field.Catalog.Label(field.Index)}", 179, 300);
            }
            DrawLegacySalePrompt(input, world, session);
        }

        DrawBedPrompt(input, world);
    }

    [HideFromIl2Cpp]
    private void DrawLegacySalePrompt(Event input, WorldService world, PresenceSession room)
    {
        if (room.IsHost || AwaitsSharedWorld || room.Farm is not { } farm || farm.Scene != world.GameplaySceneIndex ||
            fieldCatalog?.Matches(room.HostFields) != true)
            return;

        var width = Math.Min(290, Screen.width - 24);
        var x = (Screen.width - width) / 2f;
        if (room.IsSalePending)
            GUI.Box(new Rect(x, 94, width, 24), "Waiting for the host to confirm the sale...");
        else if (Environment.TickCount64 < saleNoticeUntil && room.LastSaleQuantity is { } quantity)
            GUI.Box(new Rect(x, 94, width, 24), quantity > 0 ? $"Sold {quantity:N0} carrots for the team." : "Sale unavailable.");

        if (room.IsSalePending || farm.Station is not { } station || ReadLocalPose(world) is not { } pose || !station.IsNear(pose))
            return;

        var prompt = !farm.Ready ? "Sales paused by the host." : farm.Carrots == 0 ? "Your backpack is empty." : "F7: Sell carrots";
        GUI.Box(new Rect(x, 123, width, 24), prompt);
        if (input.type != EventType.KeyUp || input.keyCode != KeyCode.F7)
            return;

        try
        {
            if (!room.TrySell(pose))
                return;
            nextSnapshot = 0;
            wasSalePending = room.IsSalePending;
            saleNoticeUntil = Environment.TickCount64 + 2500;
            input.Use();
        }
        catch (Il2CppInterop.Runtime.Il2CppException error)
        {
            StopTeamFarmAfterError(error);
        }
    }

    [HideFromIl2Cpp]
    private static void DrawWorldLabel(BedPosition position, Vector3 player, string label, float fallbackY, float maxWidth = 182)
    {
        var point = new Vector3(position.X, position.Y, position.Z);
        var message = $"{label}: {Vector3.Distance(player, point):F0} m";
        var width = Math.Min(maxWidth, Screen.width - 24);
        var camera = Game.Camera;
        if (camera != null)
        {
            var projected = camera.WorldToScreenPoint(point + Vector3.up * 1.35f);
            if (projected.z > 0 && projected.x >= 0 && projected.x <= Screen.width && projected.y >= 30 && projected.y <= Screen.height)
            {
                var x = Math.Clamp(projected.x - width / 2f, 12f, Screen.width - width - 12f);
                GUI.Box(new Rect(x, Screen.height - projected.y, width, 24), message);
                return;
            }
            var offset = point - camera.transform.position;
            var right = Vector3.Dot(offset, camera.transform.right);
            if (right < -0.5f)
                message = "<  " + message;
            else if (right > 0.5f)
                message += "  >";
            else if (projected.z < 0)
                message += " (behind)";
        }

        GUI.Box(new Rect((Screen.width - width) / 2f, fallbackY, width, 24), message);
    }

    private void DrawBedPrompt(Event input, WorldService? world)
    {
        if (world == null || session == null)
            return;

        var width = Math.Min(390, Screen.width - 24);
        var x = (Screen.width - width) / 2f;
        var y = Screen.height * 0.68f;
        if (session.IsHarvestPending)
        {
            GUI.Box(new Rect(x, y, width, 28), "Waiting for the host to confirm the harvest...");
            return;
        }

        if (Environment.TickCount64 < harvestNoticeUntil && session.LastHarvestAccepted is { } accepted)
            GUI.Box(new Rect(x, y + 30, width, 24), accepted ? "Harvest credited." : "Harvest unavailable. Try another carrot.");

        var native = targetNative >= 0;
        var bed = native ? session.NativeBed : session.Bed;
        var index = native ? targetNative : targetCarrot;
        if (bed == null || bed.Scene != world.GameplaySceneIndex || !bed.IsAvailable(index))
            return;

        if (native && !session.CanPickNative)
        {
            var blocked = session.Farm switch
            {
                { Ready: false } => "The host paused the team farm.",
                { } farm when farm.Carrots >= farm.Capacity => "Backpack full. Go to a sale point.",
                _ => "Waiting for the host to resume or free inventory space."
            };
            GUI.Box(new Rect(x, y, width, 28), blocked);
            return;
        }

        var message = native ? $"F9: Harvest for the team   |   {bed.Remaining} nearby" :
            $"F9: Pick highlighted carrot   |   {bed.Remaining} left";
        GUI.Box(new Rect(x, y, width, 28), message);
        if (input.type != EventType.KeyUp || input.keyCode != KeyCode.F9 || ReadLocalPose(world) is not { } pose)
            return;

        try
        {
            if (!session.TryHarvest(bed.Id, index, pose, harvestNative))
                return;
            nextSnapshot = 0;
            wasHarvestPending = session.IsHarvestPending;
            input.Use();
        }
        catch (Il2CppInterop.Runtime.Il2CppException error) when (teamFarm != null)
        {
            StopTeamFarmAfterError(error);
        }
    }

    private void DrawConnectionForm(float x, float width)
    {
        GUI.Label(new Rect(x, 41, 100, 24), "Host address");
        address = DrawField(new Rect(x + 102, 42, width - 102, 22), RoomField.Address, address, 253);
        GUI.Label(new Rect(x, 71, 100, 24), "TCP port");
        portText = DrawField(new Rect(x + 102, 72, 86, 22), RoomField.Port, portText, 5);
        GUI.Label(new Rect(x, 101, 100, 24), "Invite code");
        inviteCode = DrawField(new Rect(x + 102, 102, width - 102, 22), RoomField.Invite, inviteCode, 64);
        var buttonWidth = (width - 16) / 3f;
        if (GUI.Button(new Rect(x, 134, buttonWidth, 26), CoopProfile.Name == null ? "Host presence" : "Host room"))
            StartSession(true);
        if (GUI.Button(new Rect(x + buttonWidth + 8, 134, buttonWidth, 26), "Join room"))
            JoinFromMenu();
        if (GUI.Button(new Rect(x + 2 * (buttonWidth + 8), 134, buttonWidth, 26), "Paste invite link"))
            FillInvite(GUIUtility.systemCopyBuffer);
    }

    private void JoinFromMenu()
    {
        if (CoopProfile.IsGuest)
        {
            StartSession(false);
            return;
        }
        if (CoopProfile.Name == null)
        {
            notice = "Start with Launch-Coop.bat (or Launch-Coop.ps1) to join a room.";
            return;
        }

        if (!int.TryParse(portText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            !RoomInvite.TryCreate(address, port, inviteCode.Trim(), out var invite))
        {
            notice = "Enter a valid address, port and invite code.";
            return;
        }

        try
        {
            notice = CoopProfile.RelaunchAsGuest(invite) ? "Opening a temporary guest world..." : "Start the game with Launch-Coop.bat first.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            notice = "Could not start a temporary guest world.";
            CoopPlugin.Logger.LogWarning(error.Message);
        }
    }

    private bool FillInvite(string? text)
    {
        if (!RoomInvite.TryParse(text, out var invite))
        {
            notice = "The invite link is invalid. Use the host's qccoop:// link.";
            return false;
        }

        address = invite.Address;
        portText = invite.Port.ToString(CultureInfo.InvariantCulture);
        inviteCode = invite.Code;
        focusedField = RoomField.None;
        notice = "Invite filled in. Press Join room.";
        return true;
    }

    // Unity's desktop TextField implementation is stripped from this IL2CPP player.
    [HideFromIl2Cpp]
    private string DrawField(Rect bounds, RoomField field, string text, int maxLength)
    {
        var input = Event.current;
        if (input.type == EventType.MouseDown && input.button == 0 && bounds.Contains(input.mousePosition))
        {
            focusedField = field;
            selectAll = true;
            input.Use();
        }

        if (focusedField == field && input.type == EventType.KeyDown)
        {
            if (input.control)
            {
                switch (input.keyCode)
                {
                    case KeyCode.A:
                        selectAll = true;
                        input.Use();
                        break;
                    case KeyCode.V:
                        var clipboard = GUIUtility.systemCopyBuffer ?? "";
                        var paste = new string(clipboard.Where(IsInputCharacter).Take(maxLength).ToArray());
                        text = AppendInput(text, paste, maxLength);
                        input.Use();
                        break;
                }
            }
            else if (input.keyCode is KeyCode.Backspace or KeyCode.Delete)
            {
                text = selectAll || text.Length == 0 ? "" : text[..^1];
                selectAll = false;
                input.Use();
            }
            else if (IsInputCharacter(input.character))
            {
                text = AppendInput(text, input.character.ToString(), maxLength);
                input.Use();
            }
        }

        var previousColor = GUI.color;
        if (focusedField == field && selectAll)
            GUI.color = new Color(0.6f, 0.83f, 1f);
        var shownText = focusedField == field && !selectAll ? text + "|" : text;
        GUI.Box(bounds, shownText, GUI.skin.textField);
        GUI.color = previousColor;
        return text;
    }

    private static bool IsInputCharacter(char character) => character is >= '!' and <= '~';

    private string AppendInput(string text, string addition, int maxLength)
    {
        if (addition.Length == 0)
            return text;

        if (selectAll)
            text = "";
        selectAll = false;
        return text + addition[..Math.Min(addition.Length, maxLength - text.Length)];
    }

    private string RoomStatus()
    {
        if (session!.IsHost)
        {
            var endpoint = loopbackOnly ? $"127.0.0.1:{sessionPort}" : $"TCP {sessionPort}";
            var mode = teamFarm != null ? "Team farm" : teamFarmUnavailable ? "Farm unavailable" : teamFarmEnabled ? "Waiting for world" : "Compatibility";
            return $"Hosting on {endpoint} - {session.Players.Count}/{SessionTransport.MaxPlayers} players | {mode}";
        }
        if (session.Players.Count == 0)
            return "Connecting to host...";
        return $"Connected as Player {session.LocalId} - {session.Players.Count}/{SessionTransport.MaxPlayers} players";
    }

    private void StartSession(bool host)
    {
        if (pendingGuestJoin != null)
            return;
        if (CoopProfile.IsGuest && host)
        {
            notice = "Use a named co-op profile to host.";
            return;
        }
        if (!int.TryParse(portText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535)
        {
            notice = "Enter a TCP port between 1 and 65535.";
            return;
        }

        if (!host && string.IsNullOrWhiteSpace(address))
        {
            notice = "Enter the host's IP address or hostname.";
            return;
        }

        var code = inviteCode.Trim();
        var room = new RoomInvite(address.Trim(), port, code);
        if (CoopProfile.IsGuest && usedSharedWorld)
        {
            if (!RoomInvite.TryCreate(address, port, code, out room))
            {
                notice = "Enter a valid address, port and invite code.";
                return;
            }
            pendingGuestJoin = room;
            guestReload = GuestReload.Requested;
            guestReloadDeadline = Environment.TickCount64 + SessionTransport.ResumeWindowMs;
            notice = "Loading a fresh temporary guest world...";
            return;
        }
        ConnectRoom(host, room);
    }

    [HideFromIl2Cpp]
    private void ConnectRoom(bool host, RoomInvite room)
    {
        try
        {
            previousRunInBackground = Application.runInBackground;
            BeginSession(host ? PresenceSession.Host(room.Port, loopbackOnly) : PresenceSession.Join(room.Address, room.Port, room.Code), room.Port);
            joinedRoom = host ? null : room;
            if (host)
            {
                var tunnelEndpoint = Environment.GetEnvironmentVariable("QC_COOP_PUBLIC_ENDPOINT")?.Trim();
                shareAddressEdited = false;
                var steamOk = !loopbackOnly && SteamRelay.EnsureInitialized();
                if (steamOk)
                    SteamRelay.StartHostBridge(room.Port);
                if (SteamRelay.PreferSteamMode && steamOk)
                {
                    shareAddress = SteamRelay.FormatHostAddress(SteamRelay.MySteamId);
                    if (RoomInvite.TryCreateFromEndpoint(shareAddress, room.Port, session!.InviteCode!, out var steamInvite))
                        SteamRelay.SetHostInvite(steamInvite.ToString());
                    notice = $"Steam P2P ready (AppID {SteamRelay.AppId}). Copy invite link or click Invite Steam.";
                }
                else if (!string.IsNullOrEmpty(tunnelEndpoint))
                {
                    shareAddress = tunnelEndpoint;
                    notice = $"Internet tunnel active: {tunnelEndpoint}";
                }
                else
                {
                    shareAddress = RoomInvite.SuggestAddress(loopbackOnly);
                    notice = SteamRelay.PreferSteamMode && !steamOk ? (SteamRelay.StatusError ?? "Steam not running.") : "";
                    if (!loopbackOnly)
                        natMapper = NatMapper.Start(room.Port);
                }
                teamFarmEnabled = CoopProfile.Name != null;
                session!.HostTeamMode = teamFarmEnabled ? TeamWorldMode.Loading : TeamWorldMode.Compatibility;
            }
            else
                notice = "";
        }
        catch (Exception error) when (error is FormatException or ArgumentException or SocketException or IOException
            or AuthenticationException or CryptographicException)
        {
            notice = error.Message;
            CoopPlugin.Logger.LogWarning(error.Message);
        }
    }

    [HideFromIl2Cpp]
    private void ReloadGuestWorld(RoomInvite invite, long now)
    {
        if (now >= guestReloadDeadline)
        {
            StopSession("Could not reload the temporary guest world. Try joining again.");
            return;
        }
        if (Game.State is not { IsTransitioning: false } state)
            return;

        try
        {
            switch (guestReload)
            {
                case GuestReload.Requested:
                    if (Game.World is { IsLoaded: true })
                        state.LoadMenu();
                    guestReload = GuestReload.Menu;
                    break;
                case GuestReload.Menu when Game.World is not { IsLoaded: true }:
                    state.LoadGameplay(loadMode: WorldLoadMode.NewGame);
                    guestReload = GuestReload.Gameplay;
                    break;
                case GuestReload.Gameplay when PlayableWorld() is { } world && ReadLocalPose(world) != null:
                    pendingGuestJoin = null;
                    guestReload = GuestReload.None;
                    usedSharedWorld = false;
                    ConnectRoom(false, invite);
                    break;
            }
        }
        catch (Il2CppInterop.Runtime.Il2CppException error)
        {
            CoopPlugin.Logger.LogWarning($"Temporary guest world: {error}");
            StopSession("Could not reload the temporary guest world. Try joining again.");
        }
    }

    [HideFromIl2Cpp]
    private void BeginSession(PresenceSession room, int port)
    {
        session = room;
        Application.runInBackground = true;
        sessionPort = port;
        lastCarrotsCollected = PlayableWorld()?.Statistics?.CarrotsCollected;
        nextSnapshot = 0;
    }

    private bool AwaitsSharedWorld => CoopProfile.IsGuest && session is { SupportsSharedWorld: true } room &&
        (room.Farm != null || room.HostTeam.Mode is TeamWorldMode.Loading or TeamWorldMode.Unavailable);
    private bool UsesSharedWorld => guestWorld != null && session?.Query?.Catalog == guestWorld.Id && session.Projection?.Catalog == guestWorld.Id;
    internal bool IsConnectedWithPeers => session != null && session.Players.Count > 1;
    internal bool BlocksLocalActions => CoopProfile.IsGuest && (usedSharedWorld || AwaitsSharedWorld || session is { Players.Count: 0 });
    internal bool SuppressHostAudio => session is { IsHost: true, ActingGuest: > 0 } || TeamFarm.IsInGuestScope;
    internal TeamFarm? HostFarm { [HideFromIl2Cpp] get => teamFarm; }
    internal FarmStreaming? HostStreaming { [HideFromIl2Cpp] get => teamFarm?.Streaming; }
    internal FarmActors? HostActors { [HideFromIl2Cpp] get => teamFarm?.Actors; }

    internal void TrackHostAction()
    {
        if (session is { IsHost: true, ActingGuest: 0 } room && PlayableWorld() is { IsPaused: false } world &&
            ReadLocalPose(world) is { } pose)
            room.RecordHostAction(pose);
    }

    [HideFromIl2Cpp]
    internal void TrackLuck(Vector3 position)
    {
        if (session is { IsHost: true } room && teamFarm is { } farm)
        {
            var actorId = room.ActingGuest;
            coopStats?.RecordSale(actorId);
            room.RecordFeedback(actorId, farm.Scene, FeedbackKind.Coins, new BedPosition(position.x, position.y, position.z));
            room.RecordFeedback(actorId, farm.Scene, FeedbackKind.Sale, new BedPosition(position.x, position.y, position.z));
        }
    }

    [HideFromIl2Cpp]
    internal void OnHostReplanted() => teamFarm?.OnHostReplanted();

    [HideFromIl2Cpp]
    internal void TrackExplosion(Vector3 position, float radius)
    {
        if (session is { IsHost: true } room && teamFarm is { } farm)
        {
            var radiusCm = Math.Clamp((int)Math.Round(radius * 100f), 100, 3000);
            room.RecordFeedback(radiusCm, farm.Scene, FeedbackKind.Explosion, new BedPosition(position.x, position.y, position.z));
        }
    }

    [HideFromIl2Cpp]
    private string SharedWorldStatus(WorldService? world)
    {
        var room = session!;
        if (room.Players.Count == 0)
            return "Connecting to host...";
        if (!room.SupportsSharedWorld)
            return "Compatibility room: host mod has no shared world.";
        if (room.SupportsPersonalWorld && room.HostTeam.Mode == TeamWorldMode.Unavailable)
            return "Host world catalog is unsupported. See the host log.";
        if (room.Farm == null)
            return room.HostTeam.Mode == TeamWorldMode.Loading ? "Waiting for the host to load a world." :
                "Team farm is off. The host can start it from F8.";
        if (world == null)
            return "Load the matching game world to join the team farm.";
        if (room.Farm.Value.Scene != world.GameplaySceneIndex)
            return $"Different scenes: host {room.Farm.Value.Scene}, guest {world.GameplaySceneIndex}.";
        if (room.HostFields == null)
            return "Waiting for the host's field list.";
        if (fieldCatalog?.Matches(room.HostFields) != true || guestWorld == null ||
            (room.SupportsPersonalWorld && guestWorld.Id != room.HostTeam.Catalog))
            return "World catalogs differ. Check the game builds.";
        if (room.SupportsPersonalWorld && guestUpgrades?.Id != room.HostTeam.Upgrades)
            return "Upgrade catalogs differ. Check the game builds.";
        if (UsesSharedWorld)
            return room.SupportsPersonalWorld ? "Using the host's world. Your backpack is private." :
                "Legacy shared world. Update the host mod for private backpacks.";
        return "Waiting for the host's world state.";
    }

    [HideFromIl2Cpp]
    private void LogSharedWorldStatus(WorldService? world)
    {
        var status = SharedWorldStatus(world);
        if (status == lastSharedWorldStatus)
            return;
        lastSharedWorldStatus = status;
        CoopPlugin.Logger.LogInfo($"{status} Host: {session!.HostTeam}; local world: {guestWorld?.Id}; local upgrades: {guestUpgrades?.Id}.");
    }

    [HideFromIl2Cpp]
    private void PrepareGuestWorld(WorldService? world, PlayerPose? pose, long now)
    {
        if (!CoopProfile.IsGuest || session == null || session.IsHost)
            return;
        session.Query = null;
        if (world == null)
        {
            ResetGuestWorld();
            return;
        }
        if (!AwaitsSharedWorld || pose is not { } player || session.Farm?.Scene != player.Scene || fieldCatalog?.Matches(session.HostFields) != true)
            return;
        if (guestWorld?.IsCurrent(world) != true)
        {
            ResetGuestWorld();
            guestWorld = NativeWorldCatalog.Create(world);
            guestUpgrades = session.SupportsPersonalWorld ? NativeFarmUpgrades.Create(world) : null;
            guestRoots = guestWorld != null ? new GuestRoots(guestWorld, world.Player.gameObject.scene) : null;
            if (guestWorld != null)
            {
                guestActors = new GuestActors(world);
                guestExtras = WorldExtrasSync.Create(world);
            }
        }
        if (session.SupportsPersonalWorld && (guestWorld?.Id != session.HostTeam.Catalog || guestUpgrades?.Id != session.HostTeam.Upgrades))
            return;
        session.Query = guestRoots?.ReadQuery(player, now);
    }

    private void ApplyGuestWorld()
    {
        if (session?.Query == null || !UsesSharedWorld || session.Projection is not { } projection ||
            session.Farm is not { } farm || PlayableWorld() is not { } world || world.GameplaySceneIndex != farm.Scene)
            return;
        if (session.SupportsPersonalWorld && (session.Progress is not { } progress || guestUpgrades?.CanApply(progress) != true))
            throw new InvalidDataException("Upgrade state does not match the guest world.");
        if (session.HostZones is { } zones)
            zoneCatalog?.OpenHostZones(zones);
        guestWorld!.Apply(projection);
        if (session.HostFields is { } fields)
            fieldCatalog?.ApplyHostFields(fields);
        var applyNow = Environment.TickCount64;
        guestRoots!.Apply(projection);
        if (session.SupportsLooseDelta)
        {
            guestRoots.ApplyDelta(session.LooseDelta, applyNow, session.SupportsLooseDeltaAck);
            session.AppliedLooseRevision = guestRoots.AppliedLooseRevision;
        }
        guestRoots.ApplyPickups(session.Pickups, applyNow);
        guestActors!.Apply(projection.Actors ?? Array.Empty<FarmActor>(), session.LocalId);
        if (session.SupportsWorldExtras && session.WorldExtras is { } extrasState)
        {
            guestExtras?.Apply(extrasState, guestRoots);
            guestActors.ApplyRobotLooks(extrasState.RobotLooks);
        }
        if (session.SupportsTutorial && world.Tutorial is { } tutorial)
        {
            var objective = session.TutorialObjective ?? "";
            if (tutorial.Objective != objective)
                tutorial.Objective = objective;
            if (string.IsNullOrEmpty(objective))
            {
                tutorial._presenting = false;
                tutorial._waitingForStep = false;
            }
        }
        if (session.Progress is { } state)
        {
            guestUpgrades!.Apply(state);
            var inventory = world.Inventory;
            if (inventory.Carrots.Max != farm.Capacity)
                inventory.Carrots.Max = farm.Capacity;
            if (inventory.Carrots.Value != farm.Carrots)
            {
                if (usedSharedWorld && farm.Carrots > inventory.Carrots.Value)
                    FarmAudio.PlayGuestPickup();
                inventory.Carrots.Value = farm.Carrots;
            }
            if (inventory.Coins.Value != farm.Coins)
                inventory.Coins.SetExact(farm.Coins);
        }
        usedSharedWorld = true;
    }

    private void ResetGuestWorld()
    {
        queuedPickup = null;
        if (session != null)
            session.AppliedLooseRevision = 0;
        guestActors?.Dispose();
        guestActors = null;
        guestRoots?.Dispose();
        guestRoots = null;
        guestWorld = null;
        guestUpgrades = null;
        guestExtras = null;
    }

    [HideFromIl2Cpp]
    internal bool RouteTool(Tool tool, Vector3 position)
    {
        if (!BlocksLocalActions)
            return false;
        var kind = tool.Type;
        if (kind == ToolType.Hands)
        {
            // The tool and collection hooks can both receive the same click.
            var frame = Time.frameCount;
            if (lastHandActionFrame == frame)
                return true;
            lastHandActionFrame = frame;
            if (UsesSharedWorld && guestRoots?.LooseIdAt(position) is > 0 and var looseId)
                return RouteInteraction(WorldAction.TakeLooseRoot, looseId, queuePickup: true);
        }

        return RouteInteraction(WorldAction.UseTool, (int)kind, new BedPosition(position.x, position.y, position.z),
            queuePickup: kind is ToolType.Hands or ToolType.Vacuum);
    }

    [HideFromIl2Cpp]
    internal void RouteDirectionalTool(Tool tool, Vector3 direction)
    {
        direction = direction.normalized;
        RouteInteraction(WorldAction.UseTool, (int)tool.Type, new BedPosition(direction.x, direction.y, direction.z));
    }

    [HideFromIl2Cpp]
    internal bool TryRaycastLoose(Ray ray, float range, out Vector3 position, out float distance)
    {
        position = default;
        distance = range;
        return UsesSharedWorld && guestRoots?.TryRaycastLoose(ray, range, out position, out distance) == true;
    }

    [HideFromIl2Cpp]
    internal bool RouteObject(WorldAction action, Component target) => RouteInteraction(action, guestWorld?.IndexOf(action, target) ?? -1, queuePickup: true, priority: true);

    [HideFromIl2Cpp]
    internal bool RouteExtra(WorldAction action, Component target) => RouteInteraction(action, guestExtras?.IndexOf(action, target) ?? -1, queuePickup: true, priority: true);

    [HideFromIl2Cpp]
    internal bool RouteReplant() => RouteInteraction(WorldAction.ReplantCarrots, 0, queuePickup: true, priority: true);

    [HideFromIl2Cpp]
    internal void RoutePushBox(int actorId, Vector3 direction) =>
        RouteInteraction(WorldAction.PushBox, actorId, new BedPosition(direction.x, 0f, direction.z));

    [HideFromIl2Cpp]
    internal bool RouteStation(SellPoint station) => RouteObject(!station.IsUnlocked ? WorldAction.BuyStation :
        guestActors?.CarriedBox > 0 ? WorldAction.SellBox : WorldAction.Station, station);

    [HideFromIl2Cpp]
    internal bool CanUseTeamStation(SellPoint station) => UsesSharedWorld && station.IsUnlocked &&
        session?.Farm is { Ready: true } farm && (farm.Carrots > 0 || guestActors?.CarriedBox > 0) &&
        guestWorld?.IndexOf(WorldAction.Station, station) >= 0;

    [HideFromIl2Cpp]
    internal bool RouteActor(WorldAction action, Component actor) => RouteInteraction(action, guestActors?.IdOf(actor) ?? 0, queuePickup: true, priority: true);

    [HideFromIl2Cpp]
    internal bool RouteUpgrade(Upgrade? upgrade) => upgrade == null ? BlocksLocalActions :
        RouteInteraction(WorldAction.BuyUpgrade, guestUpgrades?.IndexOf(upgrade) ?? -1, level: upgrade.CurrentLevel, queuePickup: true, priority: true);

    [HideFromIl2Cpp]
    internal bool CanUseActor(Component actor, bool original) => BlocksLocalActions ?
        UsesSharedWorld && session?.Farm is { Ready: true } && guestActors?.CanInteract(actor) == true : original;

    internal bool RouteDropBox() => RouteInteraction(WorldAction.DropBox, guestActors?.CarriedBox ?? 0, queuePickup: true, priority: true);

    [HideFromIl2Cpp]
    internal bool RoutePlaceRobot(Robot replica, Ray ray, float distance, LayerMask mask)
    {
        if (!BlocksLocalActions)
            return false;
        if (guestActors?.CarriedRobot is > 0 and var robot && guestActors.IdOf(replica) == robot && PlayableWorld() is { } world &&
            InteractionAim.TryFindPlacementGround(ray, distance, world.Player.transform.position, mask, out var ground))
            RouteInteraction(WorldAction.PlaceRobot, robot, new BedPosition(ground.point.x, ground.point.y, ground.point.z), queuePickup: true, priority: true);
        return true;
    }

    [HideFromIl2Cpp]
    private bool RouteInteraction(WorldAction action, int index, BedPosition point = default, int level = 0, bool queuePickup = false, bool priority = false)
    {
        if (UsesSharedWorld && index >= 0 && leaveDeadline == 0 && PlayableWorld() is { } world &&
            (action == WorldAction.BuyUpgrade || !world.IsPaused) && ReadLocalPose(world) is { } pose &&
            session is { } room)
        {
            if (room.TryInteract(action, index, pose, point, level))
                nextSnapshot = 0;
            else if (queuePickup && room.Farm is { } farm && (action == WorldAction.BuyUpgrade || farm.Ready) && farm.Scene == pose.Scene &&
                room.CanQueuePickup(action, index))
            {
                if (priority || queuedPickup == null || (!queuedPickup.Value.Priority && action == WorldAction.UseTool && index == (int)ToolType.Vacuum))
                    queuedPickup = (action, index, point, level, farm.Id, Environment.TickCount64 + PickupQueueTimeoutMs, priority);
            }
        }
        return BlocksLocalActions;
    }

    private void SendQueuedPickup(WorldService? world, long now)
    {
        if (queuedPickup is not { } pickup)
            return;
        if (now >= pickup.Expires || leaveDeadline != 0 || world == null || (pickup.Action != WorldAction.BuyUpgrade && world.IsPaused) || !UsesSharedWorld ||
            session is not { Farm: { } farm, IsRestoring: false } room || (pickup.Action != WorldAction.BuyUpgrade && !farm.Ready) ||
            farm.Id != pickup.Farm || farm.Scene != world.GameplaySceneIndex)
        {
            queuedPickup = null;
            return;
        }
        if (!room.IsInteractionPending)
        {
            queuedPickup = null;
            RouteInteraction(pickup.Action, pickup.Target, pickup.Point, pickup.Level, priority: pickup.Priority);
        }
    }

    private static WorldService? PlayableWorld()
    {
        var world = Game.World;
        return world != null && world.IsLoaded && !world.IsLoading && !world.IsBenchmarkMode &&
            Game.State?.IsTransitioning != true ? world : null;
    }

    [HideFromIl2Cpp]
    private static PlayerPose? ReadLocalPose(WorldService world)
    {
        var player = world.Player;
        if (player == null || !player.gameObject.activeInHierarchy)
            return null;

        var position = player.transform.position;
        var yaw = Mathf.Repeat(player.GetRotation().eulerAngles.y, 360f);
        var pose = new PlayerPose(world.GameplaySceneIndex, position.x, position.y, position.z, yaw);
        return PresencePacket.IsValid(pose) ? pose : null;
    }

    [HideFromIl2Cpp]
    private static AvatarEquipment ReadEquipment(WorldService world)
    {
        var tools = world.Tools;
        if (tools == null || tools._toolsHidden || world.Inventory?.HasCarriedItem == true)
            return default;
        var tool = tools.Selected;
        if (tool == null || !tool.gameObject.activeInHierarchy || tool.Type is <= ToolType.Hands or > ToolType.Beacon)
            return default;
        if (tool.TryCast<Boomerang>() is { } boomerang &&
            (boomerang._heldModel == null || !boomerang._heldModel.gameObject.activeInHierarchy))
            return default;

        var aim = tool._camera != null ? tool._camera : world.Player.CameraPivot;
        float pitch = aim != null ? Mathf.Asin(Mathf.Clamp(-aim.forward.y, -1f, 1f)) * Mathf.Rad2Deg : 0f;
        return new AvatarEquipment((AvatarTool)tool.Type, (sbyte)Mathf.Clamp(Mathf.RoundToInt(pitch), -90, 90));
    }

    [HideFromIl2Cpp]
    private void SyncAvatars(int? scene)
    {
        var players = session!.Players;
        foreach (var (id, avatar) in avatars)
        {
            if (!avatar.Exists || !players.TryGetValue(id, out var player) || player.Pose is not { } pose || pose.Scene != scene)
            {
                avatar.Dispose();
                avatars.Remove(id);
            }
        }

        if (scene == null)
            return;

        var legacyColors = 0u;
        foreach (var (id, player) in players)
        {
            var color = player.AvatarColor != 0 ? player.AvatarColor : RemoteAvatar.ReserveLegacyColor(id, ref legacyColors);
            if (id == session.LocalId || player.Pose is not { } target || target.Scene != scene.Value)
                continue;

            var skin = session.GetAvatarSkin(id);
            if (avatars.TryGetValue(id, out var avatar))
                avatar.SetTarget(target, player.Equipment, color, skin);
            else
                avatars.Add(id, new RemoteAvatar(id, target, player.Equipment, color, skin));
        }
    }

    [HideFromIl2Cpp]
    private void PlayFeedback(WorldService? world, int? scene)
    {
        var room = session!;
        if (world == null || scene == null || room.IsRestoring)
            return;
        tickExplosions.Clear();
        var viewerPos = world.Player != null ? world.Player.transform.position : Vector3.zero;
        var hasViewer = world.Player != null;
        foreach (var effect in room.Feedback)
        {
            if (effect.Id <= lastFeedback)
                continue;
            lastFeedback = effect.Id;
            if (effect.Scene != scene)
                continue;
            if (effect.Kind == FeedbackKind.Action && avatars.TryGetValue(effect.Player, out var avatar))
                avatar.PlayAction();
            else if (effect.Kind == FeedbackKind.Coins && !room.IsHost && UsesSharedWorld && world.Player is { } player &&
                player.LuckParticle != null)
            {
                var point = new Vector3(effect.Position.X, effect.Position.Y, effect.Position.Z);
                player.EmitLuckParticles(point + player.LuckParticleOffset);
                if (effect.Player == room.LocalId)
                    FarmAudio.PlayGuestCoins();
            }
            else if (effect.Kind == FeedbackKind.Explosion && !room.IsHost && UsesSharedWorld)
            {
                if (tickExplosions.Count >= 3)
                    continue;
                var point = new Vector3(effect.Position.X, effect.Position.Y, effect.Position.Z);
                if (hasViewer && (point - viewerPos).sqrMagnitude > 110f * 110f)
                    continue;
                var duplicate = false;
                for (var i = 0; i < tickExplosions.Count; i++)
                {
                    if ((tickExplosions[i] - point).sqrMagnitude <= 6.25f)
                    {
                        duplicate = true;
                        break;
                    }
                }
                if (duplicate)
                    continue;
                tickExplosions.Add(point);
                var radius = Math.Clamp(effect.Player / 100f, 1f, 30f);
                world.PlayExplosionVfx(point, radius);
                guestRoots?.ApplyExplosionVisual(point, radius);
                if (hasViewer)
                {
                    var toPlayer = viewerPos - point;
                    var blastRange = radius + 1.5f;
                    var distSq = toPlayer.sqrMagnitude;
                    if (distSq < blastRange * blastRange && world.Player != null)
                    {
                        var dir = distSq > 0.01f ? toPlayer.normalized : Vector3.up;
                        var push = (1f - Mathf.Sqrt(distSq) / blastRange) * 6.5f;
                        try { world.Player.transform.position += (dir * 0.45f + Vector3.up * 0.35f) * Math.Clamp(push * 0.15f, 0.1f, 1.2f); } catch { }
                    }
                }
            }
            else if (effect.Kind == FeedbackKind.Sale && !room.IsHost && UsesSharedWorld && world.Player is { } saleViewer && saleViewer.LuckParticle != null)
            {
                var point = new Vector3(effect.Position.X, effect.Position.Y, effect.Position.Z);
                saleViewer.EmitLuckParticles(point + Vector3.up * 0.8f);
                coopStats?.RecordSale(effect.Player);
            }
        }
    }

    [HideFromIl2Cpp]
    private void SyncBed(PlayerPose? localPose)
    {
        var bed = session!.Bed;
        var native = session.NativeBed;
        targetCarrot = -1;
        targetNative = -1;
        if (localPose is { } pose)
        {
            targetCarrot = bed?.FindNearest(pose) ?? -1;
            if (!AwaitsSharedWorld && (session.IsHost ? session.Farm == null : fieldCatalog?.Matches(session.HostFields) == true))
                targetNative = native?.FindNearest(pose) ?? -1;

            if (targetNative >= 0 && targetCarrot >= 0)
            {
                if (session.CanPickNative && native!.Positions[targetNative].DistanceSquared(pose) <= bed!.Positions[targetCarrot].DistanceSquared(pose))
                    targetCarrot = -1;
                else
                    targetNative = -1;
            }
        }
        SyncBedView(ref bedView, bed, localPose?.Scene, targetCarrot);
    }

    [HideFromIl2Cpp]
    private static void SyncBedView(ref SharedBedView? view, SharedBed? bed, int? scene, int target)
    {
        if (bed == null || bed.Scene != scene)
        {
            view?.Dispose();
            view = null;
            return;
        }
        if (view == null || !view.Exists || view.Id != bed.Id)
        {
            view?.Dispose();
            view = new SharedBedView(bed);
        }
        view.Sync(bed, target);
    }

    private void StopSession(string message)
    {
        if (session != null || rejoinAttempt != 0)
            Application.runInBackground = previousRunInBackground;
        ClearRoom();
        ResetGuestWorld();
        suspendedRoom = null;
        joinedRoom = null;
        pendingGuestJoin = null;
        guestReload = GuestReload.None;
        lastFeedback = 0;
        lastInteractionAudio = 0;
        rejoinAttempt = 0;
        nextRejoin = 0;
        rejoinDeadline = 0;
        followHostZones = false;
        notice = message;
    }

    private void ClearRoom()
    {
        queuedPickup = null;
        SteamRelay.StopHostBridge();
        natMapper?.Dispose();
        natMapper = null;
        lastNatStatus = null;
        shareAddressEdited = false;
        session?.Dispose();
        session = null;
        foreach (var avatar in avatars.Values)
            avatar.Dispose();
        avatars.Clear();
        bedView?.Dispose();
        bedView = null;
        nativePlot = null;
        teamFarm?.Dispose();
        teamFarm = null;
        teamFarmEnabled = false;
        teamFarmUnavailable = false;
        lastSharedWorldStatus = null;
        targetCarrot = -1;
        targetNative = -1;
        leaveDeadline = 0;
        lastCarrotsCollected = null;
        wasHarvestPending = false;
        harvestNoticeUntil = 0;
        wasSalePending = false;
        saleNoticeUntil = 0;
        zoneCatalog = null;
        fieldCatalog = null;
        fieldSnapshot = null;
        roomPage = RoomPage.Main;
        fieldPage = 0;
        showOpenFieldsOnly = false;
        fieldWaypoint = null;
        focusedField = RoomField.None;
    }

    private void OnApplicationQuit() => quitting = true;

    private void OnDestroy()
    {
        if (session != null)
            coopStats?.Save(session);
        socialOverlay?.Dispose();
        socialOverlay = null;
        SteamRelay.Shutdown();
        firstPersonHands?.Dispose();
        if (Active == this)
            Active = null;
        // Native saves capture guest backpacks separately. Leave scene objects to Unity during teardown.
        if (quitting)
            session?.Dispose();
        else
            StopSession("");
    }
}
