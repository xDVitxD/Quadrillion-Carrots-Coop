namespace QuadrillionCarrotsCoop;

internal readonly record struct FarmView(FarmStatus Status, SharedBed? Plot, bool CanHarvest);

internal interface IHostFarm
{
    int Id { get; }
    int Scene { get; }
    FarmView Read(int player, PlayerPose? pose, long now, bool includePlot = true);
    bool TryHarvest(int player, int plotId, int index, PlayerPose pose);
    int Sell(int player, int stationId, PlayerPose pose);
    void RemovePlayer(int player);
    void ForgetPlayer(int player) { }
    UpgradeOffers? ReadUpgrades() => null;
    bool TryPurchaseUpgrade(UpgradeRequest request) => false;
    TeamWorld Team => default;
    TeamProgress? CaptureProgress() => null;
    string? CaptureTutorial() => null;
    WorldExtrasSnapshot? CaptureWorldExtras(long now) => null;
    RootPickup[] CapturePickups(PlayerPose pose, long now) => Array.Empty<RootPickup>();
    RootHealth[] CaptureRootHealth(int player, WorldQuery query, PlayerPose pose, long now) => Array.Empty<RootHealth>();
    WorldProjection? ProjectWorld(WorldQuery query, int player, PlayerPose pose, long now, bool includeLoose = true) => null;
    void AcknowledgeLooseDelta(int player, int ackedRevision) { }
    LooseRootDelta? CaptureLooseDelta(int player, PlayerPose pose, long now, bool reliableAck = true) => null;
    void MovePlayer(int player, PlayerPose? pose, Guid? catalog) { }
    bool TryInteract(int player, WorldOrder order, PlayerPose pose, Guid catalog, out int quantity)
    {
        quantity = 0;
        return false;
    }
}

internal sealed class PresenceSession : IDisposable
{
    private enum ActionKind { None, Harvest, Sale, Upgrade, Interaction }
    private const int FeedbackLifetimeMs = 750;
    private const float FeedbackRange = 256f;

    private SessionTransport transport;
    private readonly Guid playerKey;
    private readonly Dictionary<int, SessionTransport.Peer> connections = new();
    private readonly Dictionary<int, PlayerSnapshot> away = new();
    private readonly Dictionary<int, int> lastPingByPlayer = new();
    private readonly Dictionary<int, string> playerNames = new();
    private readonly Dictionary<int, ushort> playerPingsMs = new();
    private readonly Dictionary<int, byte> playerPreferredColors = new();
    private readonly Dictionary<int, byte> playerSkins = new();
    private readonly Dictionary<int, long> guestLastPingStamp = new();
    private readonly Dictionary<int, int> guestLastChatSeq = new();
    private readonly Dictionary<int, int> guestLastMarkerSeq = new();
    private readonly List<SocialChatMessage> chatLog = new();
    private readonly Dictionary<int, (SocialMarker Marker, long Expires)> socialMarkers = new();
    private readonly List<int> scratchMarkerRemove = new();
    private readonly Dictionary<int, SessionTransport.Peer> scratchOnline = new();
    private SocialMarker[] cachedSocialMarkers = Array.Empty<SocialMarker>();
    private SocialChatMessage[] cachedSocialChats = Array.Empty<SocialChatMessage>();
    private int nextChatSeq = 1;
    private int nextMarkerId = 1;
    private int localChatSeq;
    private string localChatText = "";
    private long localChatUntil;
    private int localMarkerSeq;
    private byte localMarkerKind;
    private BedPosition localMarkerPos;
    private long localMarkerUntil;
    private readonly Dictionary<int, SaleReceipt> saleReceipts = new();
    private readonly Dictionary<int, WorldReceipt> worldReceipts = new();
    private readonly Dictionary<int, WorldQuery> worldQueries = new();
    private readonly Dictionary<int, (UpgradeRequest Request, UpgradeOutcome Outcome)> upgradeOrders = new();
    private readonly Queue<(FarmFeedback Effect, long Expires)> feedback = new();
    private readonly List<FarmFeedback> scratchFeedback = new();
    private Dictionary<int, PlayerSnapshot> players = new();
    private RoomWorld roomWorld;
    private IHostFarm? farm;
    private FarmView? localFarm;
    private bool supportsWorld;
    private int resumeId;
    private bool restoring;
    private long localCarrotsCollected;
    private int lastWorldId;
    private int harvestSequence;
    private HarvestRequest pendingHarvest;
    private int saleSequence;
    private SaleRequest pendingSale;
    private int upgradeSequence;
    private UpgradeRequest pendingUpgrade;
    private int worldSequence;
    private WorldOrder pendingWorldOrder;
    private WorldAction lastWorldAction;
    private ActionKind lastAction;
    private int pingSequence;
    private int pingScene;
    private long pingRequestUntil;
    private long pingExpires;
    private long nextPingAllowed;
    private long nextHostAction;
    private string? failure;

    private PresenceSession(SessionTransport transport, Guid playerKey = default)
    {
        this.transport = transport;
        this.playerKey = playerKey;
    }

    public bool IsHost => transport.IsHost;
    public int LocalId => transport.LocalId;
    public string? InviteCode => transport.InviteCode;
    public string? Failure => failure ?? transport.Failure;
    public bool IsTransportFailure => failure == null && transport.Failure != null;
    public bool CanRejoin => resumeId > 0;
    public bool IsRestoring => restoring;
    public bool SupportsSharedWorld { get; private set; }
    public bool SupportsPersonalWorld { get; private set; }
    public bool SupportsTutorial { get; private set; }
    public bool SupportsLooseDelta { get; private set; }
    public bool SupportsLooseDeltaAck { get; private set; }
    public bool SupportsWorldExtras { get; private set; }
    public bool SupportsSocial { get; private set; }
    public int AppliedLooseRevision { get; set; }
    public byte LocalPreferredColor { get; set; }
    public byte LocalPreferredSkin { get; set; }
    public string LocalDisplayName { get; set; } = "";
    public WorldExtrasSnapshot? WorldExtras { get; private set; }
    public IReadOnlyList<SocialChatMessage> ChatMessages => chatLog;
    public IReadOnlyList<SocialMarker> SocialMarkers => cachedSocialMarkers;

    public string GetDisplayName(int id)
    {
        if (playerNames.TryGetValue(id, out var name) && !string.IsNullOrWhiteSpace(name))
            return name;
        return id == SessionTransport.HostId ? "Host" : $"Player {id}";
    }

    public int GetPingMs(int id) => playerPingsMs.GetValueOrDefault(id);

    public byte GetAvatarSkin(int id) => playerSkins.GetValueOrDefault(id);

    public bool KickPlayer(int id)
    {
        if (!IsHost || id == SessionTransport.HostId)
            return false;
        if (connections.TryGetValue(id, out var peer))
        {
            peer.Close();
            Depart(id);
            away.Remove(id);
            return true;
        }
        return false;
    }

    public void SendChat(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return;
        if (trimmed.Length > 120) trimmed = trimmed[..120];
        if (IsHost)
        {
            AddChatMessage(SessionTransport.HostId, trimmed);
            return;
        }
        localChatSeq++;
        localChatText = trimmed;
        localChatUntil = Environment.TickCount64 + 2500;
    }

    public void SendSocialMarker(byte kind, BedPosition pos)
    {
        if (IsHost)
        {
            SetSocialMarker(SessionTransport.HostId, kind, pos, Environment.TickCount64);
            return;
        }
        localMarkerSeq++;
        localMarkerKind = kind;
        localMarkerPos = pos;
        localMarkerUntil = Environment.TickCount64 + 2500;
    }

    public void ClearWaypoint() => SendSocialMarker(3, default);

    private void RefreshSocialMarkersCache()
    {
        if (socialMarkers.Count == 0)
        {
            cachedSocialMarkers = Array.Empty<SocialMarker>();
            return;
        }
        var arr = new SocialMarker[socialMarkers.Count];
        var idx = 0;
        foreach (var entry in socialMarkers.Values)
            arr[idx++] = entry.Marker;
        cachedSocialMarkers = arr;
    }

    private void AddChatMessage(int senderId, string text)
    {
        chatLog.Add(new SocialChatMessage(nextChatSeq++, senderId, text));
        if (chatLog.Count > 12)
            chatLog.RemoveAt(0);
        cachedSocialChats = chatLog.ToArray();
    }

    private void SetSocialMarker(int senderId, byte kind, BedPosition pos, long now)
    {
        scratchMarkerRemove.Clear();
        if (kind == 3)
        {
            foreach (var (k, v) in socialMarkers)
                if (v.Marker.SenderId == senderId && v.Marker.Kind == 2) scratchMarkerRemove.Add(k);
            if (scratchMarkerRemove.Count > 0)
            {
                for (var i = 0; i < scratchMarkerRemove.Count; i++) socialMarkers.Remove(scratchMarkerRemove[i]);
                RefreshSocialMarkersCache();
            }
            return;
        }
        if (kind is not (1 or 2) || !pos.IsValid)
            return;
        foreach (var (k, v) in socialMarkers)
            if (v.Marker.SenderId == senderId && v.Marker.Kind == kind) scratchMarkerRemove.Add(k);
        for (var i = 0; i < scratchMarkerRemove.Count; i++) socialMarkers.Remove(scratchMarkerRemove[i]);
        var id = nextMarkerId++;
        var expires = kind == 2 ? long.MaxValue : now + 8000;
        socialMarkers[id] = (new SocialMarker(id, senderId, kind, pos), expires);
        RefreshSocialMarkersCache();
    }
    public string? TutorialObjective { get; private set; }
    public LooseRootDelta? LooseDelta { get; private set; }
    public TeamWorldMode HostTeamMode { get; set; }
    public TeamWorld HostTeam { get; private set; }
    public TeamProgress? Progress { get; private set; }
    public RootPickup[] Pickups { get; private set; } = Array.Empty<RootPickup>();
    public FarmFeedback[] Feedback { get; private set; } = Array.Empty<FarmFeedback>();
    public int ActingGuest { get; private set; }
    public string? RestoreNotice { get; private set; }
    public WorldProjection? Projection { get; private set; }
    public WorldQuery? Query { get; set; }
    public bool IsInteractionPending => pendingWorldOrder.Sequence != 0;
    public WorldReceipt? LastInteraction { get; private set; }
    public WorldAction LastWorldAction => lastWorldAction;
    public bool? LastInteractionAccepted => LastInteraction?.Accepted;
    public string? LastInteractionMessage => LastInteraction is not { } receipt ? null : !receipt.Accepted
        ? "The host could not complete that action." : lastWorldAction switch
        {
            WorldAction.Station or WorldAction.SellBox when receipt.Quantity > 0 => $"Sold {receipt.Quantity:N0} carrots for the team.",
            WorldAction.UseTool or WorldAction.TakeLooseRoot when receipt.Quantity > 0 => $"Harvested {receipt.Quantity:N0} carrots for the team.",
            WorldAction.BuyUpgrade => "Team upgrade purchased.",
            _ => "Team action confirmed."
        };
    public IReadOnlyDictionary<int, PlayerSnapshot> Players => players;
    public long RoomCarrotsCollected { get; private set; }
    public SharedBed? Bed { get; private set; }
    public ZoneSnapshot? HostZones { get; private set; }
    public bool SupportsWorld => IsHost || supportsWorld;
    public SharedBed? NativeBed => farm == null ? roomWorld.NativeBed : localFarm?.Plot;
    public bool CanPickNative => farm == null ? roomWorld.CanPickNative : localFarm?.CanHarvest == true;
    public FieldSnapshot? HostFields => roomWorld.Fields;
    public RoomPing? Ping => roomWorld.Ping;
    public FarmStatus? Farm => IsHost ? localFarm?.Status : roomWorld.Farm;
    public int? LastSaleQuantity { get; private set; }
    public bool IsSalePending => pendingSale.Sequence != 0;
    public UpgradeOffers? Upgrades { get; private set; }
    public UpgradeOutcome LastUpgradeOutcome { get; private set; }
    public bool IsUpgradePending => pendingUpgrade.Sequence != 0;
    public bool? LastHarvestAccepted { get; private set; }
    public bool CanPlantBed => IsHost && (Bed == null || Bed.Remaining == 0);
    public bool IsHarvestPending => pendingHarvest.Sequence != 0;
    public bool HasUnconfirmedHarvest => IsHarvestPending || localCarrotsCollected > players.GetValueOrDefault(LocalId).CarrotsCollected;

    public static PresenceSession Host(int port, bool loopbackOnly = false) =>
        new(SessionTransport.Host(port, snapshotsOnly: true, loopbackOnly: loopbackOnly, social: true));

    public static PresenceSession Join(string address, int port, string code)
    {
        var key = Guid.NewGuid();
        return new PresenceSession(SessionTransport.Join(address, port, code, snapshotsOnly: true, playerKey: key, social: true), key);
    }

    public void Rejoin(RoomInvite invite)
    {
        transport.Dispose();
        transport = SessionTransport.Join(invite.Address, invite.Port, invite.Code, snapshotsOnly: true, playerKey: playerKey, resumeId: resumeId,
            social: true);
        AppliedLooseRevision = 0;
        restoring = true;
        RestoreNotice = null;
        pingRequestUntil = 0;
    }

    public void AddLocalCarrots(long count) => localCarrotsCollected = PresencePacket.AddCounts(localCarrotsCollected, count);

    public bool TryPlantBed(int scene, BedPosition[] positions)
    {
        if (!CanPlantBed || scene < 0 || positions.Length != SharedBed.Size || positions.Any(point => !point.IsValid))
            return false;

        Bed = new SharedBed(NextWorldId(), scene, positions);
        return true;
    }

    public void KeepBedInScene(int? hostScene)
    {
        if (IsHost && Bed?.Scene != hostScene)
            Bed = null;
    }

    public bool TryShareNativeBed(int scene, BedPosition[] positions)
    {
        if (!IsHost || farm != null || scene < 0 || positions.Length is 0 or > SharedBed.Size || positions.Any(point => !point.IsValid))
            return false;

        roomWorld = roomWorld with { NativeBed = new SharedBed(NextWorldId(), scene, positions), CanPickNative = false };
        return true;
    }

    public void UpdateNativeBed(ushort unavailable, bool ready)
    {
        if (IsHost && roomWorld.NativeBed is { } bed)
            roomWorld = roomWorld with { NativeBed = bed with { Harvested = (ushort)(bed.Harvested | unavailable) }, CanPickNative = ready };
    }

    public void ClearNativeBed()
    {
        if (IsHost)
            roomWorld = roomWorld with { NativeBed = null, CanPickNative = false };
    }

    public int NextWorldId() => ++lastWorldId;

    public void RecordHostAction(PlayerPose pose)
    {
        var now = Environment.TickCount64;
        if (ActingGuest != 0 || now < nextHostAction)
            return;
        nextHostAction = now + 80;
        RecordAction(SessionTransport.HostId, pose);
    }

    private void RecordAction(int player, PlayerPose pose) =>
        RecordFeedback(player, pose.Scene, FeedbackKind.Action, new BedPosition(pose.X, pose.Y, pose.Z));

    public void RecordFeedback(int player, int scene, FeedbackKind kind, BedPosition position)
    {
        var effect = new FarmFeedback(NextWorldId(), player, scene, kind, position);
        if (!effect.IsValid)
            return;
        if (feedback.Count == 2 * SharedWorldPacket.MaxFeedback)
            feedback.Dequeue();
        feedback.Enqueue((effect, Environment.TickCount64 + FeedbackLifetimeMs));
    }

    private FarmFeedback[] FeedbackNear(PlayerPose? pose)
    {
        if (pose is not { } viewer || feedback.Count == 0)
            return Array.Empty<FarmFeedback>();
        scratchFeedback.Clear();
        const float rangeSq = FeedbackRange * FeedbackRange;
        foreach (var entry in feedback)
        {
            var effect = entry.Effect;
            if (effect.Scene == viewer.Scene && effect.Position.DistanceSquared(viewer) <= rangeSq)
                scratchFeedback.Add(effect);
        }
        if (scratchFeedback.Count == 0)
            return Array.Empty<FarmFeedback>();
        var start = Math.Max(0, scratchFeedback.Count - SharedWorldPacket.MaxFeedback);
        var count = scratchFeedback.Count - start;
        var result = new FarmFeedback[count];
        for (var i = 0; i < count; i++)
            result[i] = scratchFeedback[start + i];
        return result;
    }

    public void SetFarm(IHostFarm? hostFarm)
    {
        if (!IsHost)
            return;

        farm = hostFarm;
        localFarm = null;
        RefreshUpgradeView(null, null);
        if (hostFarm != null)
            ClearNativeBed();
    }

    public bool TryHarvest(int bedId, int carrotIndex, PlayerPose pose, Func<int, PlayerPose, bool>? harvestNative = null)
    {
        var bed = Bed?.Id == bedId ? Bed : NativeBed?.Id == bedId && CanPickNative ? NativeBed : null;
        if (bed == null || !bed.CanHarvest(carrotIndex, pose) || IsHarvestPending || IsInteractionPending || restoring)
            return false;

        if (IsHost)
            return ApplyHarvest(SessionTransport.HostId, bedId, carrotIndex, pose, harvestNative, farm);

        pendingHarvest = new HarvestRequest(++harvestSequence, bedId, carrotIndex);
        LastHarvestAccepted = null;
        lastAction = ActionKind.Harvest;
        return true;
    }

    public bool TrySell(PlayerPose pose)
    {
        if (Farm is not { Station: { } station } status || !status.CanSell(pose) || IsSalePending)
            return false;

        if (IsHost)
            LastSaleQuantity = farm!.Sell(LocalId, station.Id, pose);
        else
        {
            LastSaleQuantity = null;
            pendingSale = new SaleRequest(++saleSequence, status.Id, station.Id);
            lastAction = ActionKind.Sale;
        }
        return true;
    }

    public bool TryRequestUpgrade(FarmUpgradeKind kind, int scene)
    {
        if (IsHost || IsUpgradePending || Farm is not { } active || active.Scene != scene ||
            Upgrades?.Get(kind) is not { Available: true, Requester: 0 } offer)
            return false;

        pendingUpgrade = new UpgradeRequest(++upgradeSequence, active.Id, kind, offer.Level, offer.Price);
        LastUpgradeOutcome = UpgradeOutcome.None;
        lastAction = ActionKind.Upgrade;
        return true;
    }

    internal bool CanQueuePickup(WorldAction action, int target) => IsInteractionPending && !restoring &&
        (action != WorldAction.TakeLooseRoot || pendingWorldOrder.Action != action || pendingWorldOrder.Target != target);

    public bool TryInteract(WorldAction action, int target, PlayerPose pose, BedPosition point = default, int level = 0)
    {
        if (IsHost || IsInteractionPending || IsHarvestPending || IsSalePending || restoring || Farm is not { } active || active.Scene != pose.Scene ||
            Query == null || Projection?.Catalog != Query.Catalog ||
            (action == WorldAction.BuyUpgrade ? !SupportsPersonalWorld || Progress == null : !active.Ready))
            return false;
        var order = new WorldOrder(worldSequence + 1, active.Id, action, target, point, level);
        if (!order.IsValid)
            return false;
        worldSequence = order.Sequence;
        pendingWorldOrder = order;
        LastInteraction = null;
        lastWorldAction = action;
        lastAction = ActionKind.Interaction;
        return true;
    }

    public UpgradeOutcome ResolveUpgrade(FarmUpgradeKind kind, UpgradeOffer shown, bool approve)
    {
        if (!IsHost || farm is not { } active || shown.Requester <= 0 || Upgrades?.Get(kind) != shown ||
            !upgradeOrders.TryGetValue(shown.Requester, out var order) || order.Outcome != UpgradeOutcome.Waiting ||
            order.Request.Kind != kind || order.Request.FarmId != active.Id || !shown.Matches(order.Request))
            return UpgradeOutcome.None;

        // A repeated click cannot charge again, even if the native purchase throws.
        var outcome = approve ? UpgradeOutcome.Unavailable : UpgradeOutcome.Declined;
        upgradeOrders[shown.Requester] = (order.Request, outcome);
        if (approve && connections.TryGetValue(shown.Requester, out var peer) && peer.IsOpen && active.TryPurchaseUpgrade(order.Request))
        {
            outcome = UpgradeOutcome.Purchased;
            upgradeOrders[shown.Requester] = (order.Request, outcome);
        }
        return outcome;
    }

    public bool TryPing(PlayerPose pose)
    {
        var now = Environment.TickCount64;
        if (!SupportsWorld || !PresencePacket.IsValid(pose))
            return false;
        if (IsHost)
            return SetPing(SessionTransport.HostId, pose, now);
        if (players.GetValueOrDefault(SessionTransport.HostId).Pose?.Scene != pose.Scene)
            return false;

        pingSequence++;
        pingScene = pose.Scene;
        pingRequestUntil = now + 3000;
        return true;
    }

    public void Tick(PlayerPose? localPose, ZoneSnapshot? hostZones = null, FieldSnapshot? hostFields = null,
        Func<int, PlayerPose, bool>? harvestNative = null, AvatarEquipment equipment = default)
    {
        var local = new PlayerSnapshot(localPose, localCarrotsCollected, Equipment: localPose != null ? equipment : default);
        var peers = transport.Peers;
        if (IsHost)
        {
            TickHost(peers, local, hostZones, hostFields, harvestNative);
            return;
        }

        foreach (var host in peers)
        {
            if (!host.IsOpen)
                continue;

            supportsWorld = host.WorldSnapshots;
            SupportsSharedWorld = host.SharedWorldSnapshots;
            SupportsPersonalWorld = host.PersonalWorldSnapshots;
            SupportsTutorial = host.TutorialSnapshots;
            SupportsLooseDelta = host.LooseDeltaSnapshots;
            SupportsLooseDeltaAck = host.LooseDeltaAckSnapshots;
            SupportsWorldExtras = host.WorldExtrasSnapshots;
            SupportsSocial = host.SocialSnapshots;
            if (host.TryRead(out var packet) && !ReadHostSnapshot(packet, host))
            {
                failure = "Invalid room data from host.";
                host.Close();
                return;
            }
            // Repeat a request until it is acknowledged, since newer snapshots can replace older ones.
            var ping = localPose?.Scene == pingScene && Environment.TickCount64 < pingRequestUntil ? pingSequence : 0;
            var upgrade = LastUpgradeOutcome == UpgradeOutcome.Waiting ? default : pendingUpgrade;
            var presence = PresencePacket.EncodePlayer(local, restoring ? default : pendingHarvest, supportsWorld ? ping : null,
                host.FarmSnapshots ? (restoring ? default(SaleRequest) : pendingSale) : null,
                host.UpgradeSnapshots ? (restoring ? default(UpgradeRequest) : upgrade) : null, equipment: host.EquipmentSnapshots);
            var guestPayload = host.SharedWorldSnapshots ? SharedWorldPacket.WriteGuest(presence, Query, restoring ? default : pendingWorldOrder) : presence;
            if (host.LooseDeltaAckSnapshots)
                guestPayload = SharedWorldPacket.WriteLooseAck(guestPayload, restoring ? 0 : AppliedLooseRevision);
            if (host.SocialSnapshots)
            {
                var tickNow = Environment.TickCount64;
                var sendChat = tickNow < localChatUntil ? localChatSeq : 0;
                var sendMarker = tickNow < localMarkerUntil ? localMarkerSeq : 0;
                var social = new SocialGuestPacket(LocalPreferredColor, playerPingsMs.GetValueOrDefault(LocalId), tickNow, LocalDisplayName,
                    sendChat, sendChat > 0 ? localChatText : "", sendMarker, sendMarker > 0 ? localMarkerKind : (byte)0, localMarkerPos, LocalPreferredSkin);
                guestPayload = SharedWorldPacket.WriteSocialGuest(guestPayload, social);
            }
            host.Send(guestPayload);
        }
    }

    private bool ReadHostSnapshot(ReadOnlySpan<byte> packet, SessionTransport.Peer host)
    {
        var world = default(RoomWorld);
        var receipt = default(SaleReceipt);
        var upgrades = default(UpgradeView);
        var interaction = default(WorldReceipt);
        var team = default(TeamWorld);
        TeamProgress? progress = null;
        var pickups = Array.Empty<RootPickup>();
        var effects = Array.Empty<FarmFeedback>();
        string? tutorialObjective = null;
        LooseRootDelta? looseDelta = null;
        WorldExtrasSnapshot? worldExtras = null;
        SocialHostPacket? socialHost = null;
        WorldProjection? projection = null;
        if (host.SocialSnapshots && !SharedWorldPacket.ReadSocialHost(ref packet, out socialHost))
            return false;
        if (host.WorldExtrasSnapshots && !SharedWorldPacket.ReadWorldExtras(ref packet, out worldExtras))
            return false;
        if (host.LooseDeltaSnapshots && !SharedWorldPacket.ReadLooseDelta(ref packet, out looseDelta, host.LooseDeltaAckSnapshots))
            return false;
        if (host.TutorialSnapshots && !SharedWorldPacket.ReadTutorial(ref packet, out tutorialObjective))
            return false;
        if (host.FeedbackSnapshots && !SharedWorldPacket.ReadFeedback(ref packet, out effects))
            return false;
        if (host.PersonalWorldSnapshots && !SharedWorldPacket.ReadTeam(packet, out packet, out team, out progress, out pickups))
            return false;
        if (host.SharedWorldSnapshots && !SharedWorldPacket.ReadHost(packet, out packet, out projection, out interaction, host.RootHealthSnapshots))
            return false;
        if (host.WorldSnapshots && !WorldPacket.TryDecode(packet, host.FarmSnapshots, host.UpgradeSnapshots,
            out packet, out world, out receipt, out upgrades, allowFieldHistory: host.FeedbackSnapshots))
            return false;

        if (!PresencePacket.TryDecodeRoster(packet, host.ZoneSnapshots, out var roster, out var total, out var bed, out var zones,
            allowEquipment: host.EquipmentSnapshots) ||
            !roster.TryGetValue(LocalId, out var self) || self.CarrotsCollected > localCarrotsCollected ||
            self.LastHarvestRequest > harvestSequence || (!host.SharedWorldSnapshots && self.SharedCarrotsCollected > self.LastHarvestRequest) ||
            total < RoomCarrotsCollected || (bed != null && bed.Id == world.NativeBed?.Id) || receipt.Sequence > saleSequence ||
            upgrades.Receipt.Sequence > upgradeSequence || interaction.Sequence > worldSequence || (projection != null && world.Farm == null))
            return false;
        if (world.Farm is { } status && (roster[SessionTransport.HostId].Pose?.Scene != status.Scene ||
             (world.NativeBed is { } plot && plot.Scene != status.Scene)))
            return false;
        if (host.PersonalWorldSnapshots && ((team.Mode == TeamWorldMode.Active && world.Farm == null) ||
            (projection != null ? projection.Catalog != team.Catalog || progress == null : progress != null)))
            return false;
        if (upgrades.Offers is { } offers && (!roster.ContainsKey(offers.Backpack.Requester) || !roster.ContainsKey(offers.CarrotPrice.Requester) ||
            (offers.Backpack.Requester != 0 && offers.Backpack.Requester == offers.CarrotPrice.Requester) ||
            (upgrades.Receipt.Outcome == UpgradeOutcome.Waiting) != (offers.Backpack.Requester == LocalId || offers.CarrotPrice.Requester == LocalId)))
            return false;

        if (pendingHarvest.Sequence != 0 && self.LastHarvestRequest >= pendingHarvest.Sequence)
        {
            LastHarvestAccepted = self.SharedCarrotsCollected > players.GetValueOrDefault(LocalId).SharedCarrotsCollected;
            pendingHarvest = default;
        }
        if (pendingSale.Sequence != 0 && receipt.Sequence == pendingSale.Sequence)
        {
            LastSaleQuantity = receipt.Quantity;
            pendingSale = default;
        }
        if (IsUpgradePending && upgrades.Receipt.Sequence == pendingUpgrade.Sequence)
        {
            LastUpgradeOutcome = upgrades.Receipt.Outcome;
            if (LastUpgradeOutcome != UpgradeOutcome.Waiting)
                pendingUpgrade = default;
        }
        if (IsInteractionPending && interaction.Sequence == pendingWorldOrder.Sequence)
        {
            LastInteraction = interaction;
            pendingWorldOrder = default;
        }
        if (restoring)
        {
            RestoreNotice = lastAction switch
            {
                ActionKind.Harvest => LastHarvestAccepted switch { true => "Rejoined. Harvest confirmed.", false => "Rejoined. Harvest was declined.", _ => "Rejoined. Harvest was not confirmed." },
                ActionKind.Sale => LastSaleQuantity switch { > 0 => $"Rejoined. Sale confirmed: {LastSaleQuantity:N0}.", 0 => "Rejoined. Sale was declined.", _ => "Rejoined. Sale was not confirmed." },
                ActionKind.Upgrade => LastUpgradeOutcome == UpgradeOutcome.Purchased ? "Rejoined. Upgrade confirmed." : "Rejoined. Upgrade was not purchased.",
                ActionKind.Interaction => LastInteractionMessage is { } message ? $"Rejoined. {message}" : "Rejoined. Action was not confirmed.",
                _ => "Rejoined with your team score."
            };
            pendingHarvest = default;
            pendingSale = default;
            pendingUpgrade = default;
            pendingWorldOrder = default;
            restoring = false;
        }
        if (host.SharedWorldSnapshots)
            resumeId = LocalId;
        players = roster;
        RoomCarrotsCollected = total;
        Bed = bed;
        HostZones = zones;
        roomWorld = world;
        Upgrades = upgrades.Offers;
        Projection = projection;
        HostTeam = team;
        Progress = progress;
        Pickups = pickups;
        TutorialObjective = tutorialObjective;
        LooseDelta = looseDelta;
        WorldExtras = worldExtras;
        Feedback = effects;
        if (socialHost != null)
        {
            var nowMs = Environment.TickCount64;
            if (socialHost.EchoPingStamp > 0 && nowMs >= socialHost.EchoPingStamp)
                playerPingsMs[LocalId] = (ushort)Math.Clamp(nowMs - socialHost.EchoPingStamp, 0, 9999);
            foreach (var pm in socialHost.Players)
            {
                if (!string.IsNullOrWhiteSpace(pm.Name)) playerNames[pm.Id] = pm.Name;
                if (pm.Id != LocalId || socialHost.EchoPingStamp == 0) playerPingsMs[pm.Id] = pm.PingMs;
                playerSkins[pm.Id] = pm.Skin;
            }
            chatLog.Clear();
            chatLog.AddRange(socialHost.Chats);
            socialMarkers.Clear();
            foreach (var mk in socialHost.Markers)
                socialMarkers[mk.Id] = (mk, long.MaxValue);
            cachedSocialMarkers = socialHost.Markers;
            cachedSocialChats = socialHost.Chats;
        }
        return true;
    }

    private void TickHost(ICollection<SessionTransport.Peer> peers, PlayerSnapshot local, ZoneSnapshot? zones,
        FieldSnapshot? fields, Func<int, PlayerPose, bool>? harvestNative)
    {
        scratchOnline.Clear();
        var online = scratchOnline;
        AcceptPlayer(SessionTransport.HostId, local);
        var now = Environment.TickCount64;
        if (!string.IsNullOrWhiteSpace(LocalDisplayName))
            playerNames[SessionTransport.HostId] = LocalDisplayName;
        playerPreferredColors[SessionTransport.HostId] = LocalPreferredColor;
        playerSkins[SessionTransport.HostId] = LocalPreferredSkin;
        if (socialMarkers.Count > 0)
        {
            scratchMarkerRemove.Clear();
            foreach (var (k, v) in socialMarkers)
                if (now >= v.Expires) scratchMarkerRemove.Add(k);
            if (scratchMarkerRemove.Count > 0)
            {
                for (var i = 0; i < scratchMarkerRemove.Count; i++) socialMarkers.Remove(scratchMarkerRemove[i]);
                RefreshSocialMarkersCache();
            }
        }
        while (feedback.TryPeek(out var effect) && now >= effect.Expires)
            feedback.Dequeue();
        var activeFarm = farm != null && local.Pose?.Scene == farm.Scene ? farm : null;
        var offers = activeFarm?.ReadUpgrades();
        if (Ping is { } current && (now >= pingExpires || current.Scene != local.Pose?.Scene))
            roomWorld = roomWorld with { Ping = null };
        roomWorld = roomWorld with { Fields = fields };
        foreach (var guest in peers)
        {
            if (!guest.IsOpen)
                continue;

            if (connections.TryGetValue(guest.Id, out var previous) && previous != guest)
                Depart(guest.Id);
            if (away.Remove(guest.Id, out var returned))
                players[guest.Id] = returned;
            if (guest.TryRead(out var packet))
            {
                ReadOnlySpan<byte> data = packet;
                WorldQuery? query = null;
                var worldOrder = default(WorldOrder);
                var looseAck = 0;
                SocialGuestPacket? socialGuest = null;
                if ((guest.SocialSnapshots && !SharedWorldPacket.ReadSocialGuest(ref data, out socialGuest)) ||
                    (guest.LooseDeltaAckSnapshots && !SharedWorldPacket.ReadLooseAck(ref data, out looseAck)) ||
                    (guest.SharedWorldSnapshots && !SharedWorldPacket.ReadGuest(data, out data, out query, out worldOrder, guest.PersonalWorldSnapshots)) ||
                    !PresencePacket.TryDecodePlayer(data, guest.WorldSnapshots, guest.FarmSnapshots, guest.UpgradeSnapshots,
                    out var player, out var request, out var ping, out var sale, out var upgrade, allowEquipment: guest.EquipmentSnapshots))
                {
                    guest.Close();
                    continue;
                }
                AcceptPlayer(guest.Id, player);
                if (socialGuest != null)
                {
                    if (!string.IsNullOrWhiteSpace(socialGuest.DisplayName))
                        playerNames[guest.Id] = socialGuest.DisplayName;
                    playerPreferredColors[guest.Id] = socialGuest.PreferredColor;
                    playerSkins[guest.Id] = socialGuest.PreferredSkin;
                    if (socialGuest.ReportedPingMs > 0)
                        playerPingsMs[guest.Id] = socialGuest.ReportedPingMs;
                    guestLastPingStamp[guest.Id] = socialGuest.PingStamp;
                    if (socialGuest.ChatSeq > guestLastChatSeq.GetValueOrDefault(guest.Id) && !string.IsNullOrWhiteSpace(socialGuest.ChatText))
                    {
                        guestLastChatSeq[guest.Id] = socialGuest.ChatSeq;
                        AddChatMessage(guest.Id, socialGuest.ChatText);
                    }
                    if (socialGuest.MarkerSeq > guestLastMarkerSeq.GetValueOrDefault(guest.Id) && socialGuest.MarkerKind != 0)
                    {
                        guestLastMarkerSeq[guest.Id] = socialGuest.MarkerSeq;
                        SetSocialMarker(guest.Id, socialGuest.MarkerKind, socialGuest.MarkerPos, now);
                    }
                }
                if (guest.SharedWorldSnapshots)
                    activeFarm?.MovePlayer(guest.Id, player.Pose, query?.Catalog);
                AcceptHarvest(guest.Id, request, guest.WorldSnapshots ? harvestNative : null, guest.FarmSnapshots ? activeFarm : null);
                AcceptSale(guest.Id, sale, player.Pose, activeFarm);
                AcceptUpgrade(guest.Id, upgrade, player.Pose, activeFarm, offers);
                if (query != null && activeFarm != null && activeFarm.Scene == player.Pose?.Scene)
                    worldQueries[guest.Id] = query;
                else
                    worldQueries.Remove(guest.Id);
                if (guest.LooseDeltaAckSnapshots && activeFarm != null && looseAck > 0)
                    activeFarm.AcknowledgeLooseDelta(guest.Id, looseAck);
                AcceptInteraction(guest.Id, worldOrder, player.Pose, activeFarm, query);
                if (ping > lastPingByPlayer.GetValueOrDefault(guest.Id) && player.Pose is { } pose)
                {
                    lastPingByPlayer[guest.Id] = ping;
                    if (pose.Scene == local.Pose?.Scene)
                        SetPing(guest.Id, pose, now);
                }
            }
            else
            {
                players.TryAdd(guest.Id, default);
            }
            online.Add(guest.Id, guest);
        }

        foreach (var id in players.Keys)
        {
            if (id != SessionTransport.HostId && !online.ContainsKey(id))
                Depart(id);
        }
        foreach (var id in away.Keys)
        {
            if (!transport.HasResumeLease(id))
                Forget(id);
        }
        connections.Clear();
        foreach (var (id, guest) in online)
            connections.Add(id, guest);
        AssignAvatarColors();

        localFarm = activeFarm?.Read(SessionTransport.HostId, local.Pose, now, includePlot: false);
        Feedback = FeedbackNear(local.Pose);
        RefreshUpgradeView(activeFarm, offers);
        if (online.Count == 0)
            return;

        byte[]? roster = null;
        byte[]? rosterWithZones = null;
        byte[]? rosterWithEquipment = null;
        byte[]? worldRoster = null;
        byte[]? worldRosterWithHistory = null;
        byte[]? worldRosterWithEquipment = null;
        var cachedProgress = activeFarm?.CaptureProgress();
        var cachedTutorial = activeFarm?.CaptureTutorial();
        var cachedExtras = activeFarm?.CaptureWorldExtras(now);
        SocialPlayerMeta[]? cachedSocialPlayers = null;
        if (online.Count > 0)
        {
            cachedSocialPlayers = new SocialPlayerMeta[players.Count];
            var pi = 0;
            foreach (var pid in players.Keys)
                cachedSocialPlayers[pi++] = new SocialPlayerMeta(pid, playerPingsMs.GetValueOrDefault(pid), GetDisplayName(pid), playerSkins.GetValueOrDefault(pid));
        }
        foreach (var guest in online.Values)
        {
            var presence = guest.EquipmentSnapshots ? (rosterWithEquipment ??= PresencePacket.EncodeRoster(players, RoomCarrotsCollected, Bed, zones, equipment: true))
                : guest.ZoneSnapshots && zones != null ? (rosterWithZones ??= PresencePacket.EncodeRoster(players, RoomCarrotsCollected, Bed, zones))
                : (roster ??= PresencePacket.EncodeRoster(players, RoomCarrotsCollected, Bed));
            var receipt = saleReceipts.GetValueOrDefault(guest.Id);
            var order = upgradeOrders.GetValueOrDefault(guest.Id);
            var upgrades = guest.UpgradeSnapshots ? new UpgradeView(Upgrades, new UpgradeReceipt(order.Request.Sequence, order.Outcome)) : default;
            if (guest.FarmSnapshots && (activeFarm != null || receipt.Sequence != 0 || upgrades != default))
            {
                var world = roomWorld;
                if (activeFarm != null)
                {
                    var view = activeFarm.Read(guest.Id, players[guest.Id].Pose, now, includePlot: !guest.SharedWorldSnapshots);
                    world = world with { NativeBed = view.Plot, CanPickNative = view.CanHarvest, Farm = view.Status };
                }
                SendWorld(guest, activeFarm, WorldPacket.Encode(presence, world, receipt, upgrades,
                    fieldHistory: guest.FeedbackSnapshots), now, cachedProgress, cachedTutorial, cachedExtras, cachedSocialPlayers);
            }
            else if (guest.WorldSnapshots)
            {
                var packet = guest.EquipmentSnapshots ? (worldRosterWithEquipment ??= WorldPacket.Encode(presence, roomWorld, fieldHistory: true))
                    : guest.FeedbackSnapshots ? (worldRosterWithHistory ??= WorldPacket.Encode(presence, roomWorld, fieldHistory: true))
                    : (worldRoster ??= WorldPacket.Encode(presence, roomWorld));
                SendWorld(guest, null, packet, now, null, null, null, cachedSocialPlayers);
            }
            else
                guest.Send(presence);
        }
    }

    private void AssignAvatarColors()
    {
        // A disconnected guest keeps their color as long as the room can restore their slot.
        Span<bool> used = stackalloc bool[byte.MaxValue + 1];
        used.Clear();
        used[0] = true;
        foreach (var player in players.Values)
            used[player.AvatarColor] = true;
        foreach (var player in away.Values)
            used[player.AvatarColor] = true;

        foreach (var (id, player) in players)
        {
            var pref = playerPreferredColors.GetValueOrDefault(id);
            if (pref is >= 1 and <= 16)
            {
                if (player.AvatarColor != pref)
                    players[id] = player with { AvatarColor = pref };
                continue;
            }
            if (player.AvatarColor != 0)
                continue;
            var color = id % SessionTransport.MaxPlayers + 1;
            if (used[color])
                color = used.IndexOf(false);
            used[color] = true;
            players[id] = player with { AvatarColor = (byte)color };
        }
    }

    private void SendWorld(SessionTransport.Peer guest, IHostFarm? activeFarm, byte[] presence, long now,
        TeamProgress? sharedProgress, string? sharedTutorial, WorldExtrasSnapshot? sharedExtras, SocialPlayerMeta[]? sharedPlayers)
    {
        if (!guest.SharedWorldSnapshots)
        {
            guest.Send(presence);
            return;
        }
        var pose = players[guest.Id].Pose;
        var projection = worldQueries.TryGetValue(guest.Id, out var query) && pose is { } player
            ? activeFarm?.ProjectWorld(query, guest.Id, player, now, includeLoose: !guest.LooseDeltaSnapshots) : null;
        var team = activeFarm?.Team ?? new TeamWorld(HostTeamMode);
        var progress = guest.PersonalWorldSnapshots && projection != null ? sharedProgress : null;
        if (guest.PersonalWorldSnapshots && progress == null)
            projection = null;
        if (guest.RootHealthSnapshots && projection != null)
            projection = projection with { RootHealth = activeFarm!.CaptureRootHealth(guest.Id, query!, pose!.Value, now) };
        var packet = SharedWorldPacket.WriteHost(presence, projection, worldReceipts.GetValueOrDefault(guest.Id));
        if (guest.PersonalWorldSnapshots)
            packet = SharedWorldPacket.WriteTeam(packet, team, progress,
                progress != null ? activeFarm!.CapturePickups(pose!.Value, now) : Array.Empty<RootPickup>());
        if (guest.FeedbackSnapshots)
            packet = SharedWorldPacket.WriteFeedback(packet, FeedbackNear(pose));
        if (guest.TutorialSnapshots)
            packet = SharedWorldPacket.WriteTutorial(packet, sharedTutorial);
        if (guest.LooseDeltaSnapshots)
            packet = SharedWorldPacket.WriteLooseDelta(packet, projection != null ? activeFarm?.CaptureLooseDelta(guest.Id, pose!.Value, now, guest.LooseDeltaAckSnapshots) : null, guest.LooseDeltaAckSnapshots);
        if (guest.WorldExtrasSnapshots)
            packet = SharedWorldPacket.WriteWorldExtras(packet, projection != null ? sharedExtras : null, extended: guest.SocialSnapshots);
        if (guest.SocialSnapshots)
        {
            var socialOut = new SocialHostPacket(guestLastPingStamp.GetValueOrDefault(guest.Id),
                sharedPlayers ?? Array.Empty<SocialPlayerMeta>(), cachedSocialChats, cachedSocialMarkers);
            packet = SharedWorldPacket.WriteSocialHost(packet, socialOut);
        }
        guest.Send(packet);
    }

    private void Depart(int id)
    {
        if (!players.Remove(id, out var player))
            return;
        farm?.RemovePlayer(id);
        if (transport.HasResumeLease(id))
        {
            away[id] = player with { Pose = null, Equipment = default };
            if (upgradeOrders.TryGetValue(id, out var order) && order.Outcome == UpgradeOutcome.Waiting)
                upgradeOrders[id] = (order.Request, UpgradeOutcome.Unavailable);
        }
        else
            Forget(id);
        worldQueries.Remove(id);
        if (Ping?.Player == id)
            roomWorld = roomWorld with { Ping = null };
        if (socialMarkers.Count > 0)
        {
            scratchMarkerRemove.Clear();
            foreach (var (k, v) in socialMarkers)
                if (v.Marker.SenderId == id) scratchMarkerRemove.Add(k);
            if (scratchMarkerRemove.Count > 0)
            {
                for (var i = 0; i < scratchMarkerRemove.Count; i++) socialMarkers.Remove(scratchMarkerRemove[i]);
                RefreshSocialMarkersCache();
            }
        }
    }

    private void Forget(int id)
    {
        farm?.ForgetPlayer(id);
        away.Remove(id);
        lastPingByPlayer.Remove(id);
        saleReceipts.Remove(id);
        worldReceipts.Remove(id);
        upgradeOrders.Remove(id);
        playerNames.Remove(id);
        playerPingsMs.Remove(id);
        playerPreferredColors.Remove(id);
        playerSkins.Remove(id);
        guestLastPingStamp.Remove(id);
        guestLastChatSeq.Remove(id);
        guestLastMarkerSeq.Remove(id);
    }

    private void AcceptSale(int id, SaleRequest request, PlayerPose? pose, IHostFarm? activeFarm)
    {
        if (request.Sequence == 0 || request.Sequence <= saleReceipts.GetValueOrDefault(id).Sequence)
            return;

        saleReceipts[id] = new SaleReceipt(request.Sequence, 0);
        if (activeFarm != null && request.FarmId == activeFarm.Id && pose is { } player)
        {
            ActingGuest = id;
            try
            {
                saleReceipts[id] = new SaleReceipt(request.Sequence, activeFarm.Sell(id, request.StationId, player));
            }
            finally
            {
                ActingGuest = 0;
            }
        }
    }

    private void AcceptInteraction(int id, WorldOrder order, PlayerPose? pose, IHostFarm? activeFarm, WorldQuery? query)
    {
        if (order.Sequence <= worldReceipts.GetValueOrDefault(id).Sequence)
            return;

        worldReceipts[id] = new WorldReceipt(order.Sequence, false);
        if (query == null || activeFarm == null || order.Farm != activeFarm.Id || pose is not { } player)
            return;

        int amount;
        ActingGuest = id;
        try
        {
            if (!activeFarm.TryInteract(id, order, player, query.Catalog, out amount))
                return;
        }
        finally
        {
            ActingGuest = 0;
        }
        worldReceipts[id] = new WorldReceipt(order.Sequence, true, amount);
        RecordAction(id, player);
        if (order.Action is WorldAction.UseTool or WorldAction.TakeLooseRoot && amount > 0)
            CreditHarvest(id, amount);
    }

    private void AcceptUpgrade(int id, UpgradeRequest request, PlayerPose? pose, IHostFarm? activeFarm, UpgradeOffers? offers)
    {
        var previous = upgradeOrders.GetValueOrDefault(id);
        if (request.Sequence <= previous.Request.Sequence || previous.Outcome == UpgradeOutcome.Waiting)
            return;

        var available = activeFarm != null && request.FarmId == activeFarm.Id && pose?.Scene == activeFarm.Scene &&
            offers?.Get(request.Kind).Matches(request) == true &&
            !upgradeOrders.Values.Any(order => order.Outcome == UpgradeOutcome.Waiting && order.Request.Kind == request.Kind);
        upgradeOrders[id] = (request, available ? UpgradeOutcome.Waiting : UpgradeOutcome.Unavailable);
    }

    private void RefreshUpgradeView(IHostFarm? activeFarm, UpgradeOffers? offers)
    {
        Upgrades = offers;
        foreach (var (id, order) in upgradeOrders)
        {
            if (order.Outcome != UpgradeOutcome.Waiting)
                continue;

            if (Upgrades is not { } current || activeFarm == null || order.Request.FarmId != activeFarm.Id ||
                players.GetValueOrDefault(id).Pose?.Scene != activeFarm.Scene ||
                !current.Get(order.Request.Kind).Matches(order.Request))
            {
                upgradeOrders[id] = (order.Request, UpgradeOutcome.Unavailable);
                continue;
            }
            Upgrades = order.Request.Kind == FarmUpgradeKind.Backpack
                ? current with { Backpack = current.Backpack with { Requester = id } }
                : current with { CarrotPrice = current.CarrotPrice with { Requester = id } };
        }
    }

    private bool SetPing(int player, PlayerPose pose, long now)
    {
        if (now < nextPingAllowed)
            return false;
        nextPingAllowed = now + 1000;
        pingExpires = now + 20_000;
        roomWorld = roomWorld with { Ping = new RoomPing(player, pose.Scene, new BedPosition(pose.X, pose.Y, pose.Z)) };
        return true;
    }

    private void AcceptPlayer(int id, PlayerSnapshot snapshot)
    {
        // Snapshots repeat an absolute count. Credit only the increase, including after a skipped packet.
        var previous = players.GetValueOrDefault(id);
        var current = Math.Max(previous.CarrotsCollected, snapshot.CarrotsCollected);
        RoomCarrotsCollected = PresencePacket.AddCounts(RoomCarrotsCollected, current - previous.CarrotsCollected);
        players[id] = previous with { Pose = snapshot.Pose, CarrotsCollected = current, Equipment = snapshot.Equipment };
    }

    private void AcceptHarvest(int id, HarvestRequest request, Func<int, PlayerPose, bool>? harvestNative, IHostFarm? activeFarm)
    {
        var player = players[id];
        if (request.Sequence <= player.LastHarvestRequest)
            return;

        // Acknowledge a rejected request too, so the guest can immediately try another carrot.
        players[id] = player with { LastHarvestRequest = request.Sequence };
        if (player.Pose is { } pose)
        {
            ActingGuest = id;
            try
            {
                ApplyHarvest(id, request.BedId, request.CarrotIndex, pose, harvestNative, activeFarm);
            }
            finally
            {
                ActingGuest = 0;
            }
        }
    }

    private bool ApplyHarvest(int id, int bedId, int index, PlayerPose pose, Func<int, PlayerPose, bool>? harvestNative, IHostFarm? activeFarm)
    {
        var harvested = (ushort)(1 << index);
        if (Bed is { } bed && bed.Id == bedId && bed.CanHarvest(index, pose))
            Bed = bed with { Harvested = (ushort)(bed.Harvested | harvested) };
        else if (activeFarm != null)
        {
            if (!activeFarm.TryHarvest(id, bedId, index, pose))
                return false;
        }
        else if (roomWorld.NativeBed is { } native && native.Id == bedId && roomWorld.CanPickNative && native.CanHarvest(index, pose) &&
            harvestNative?.Invoke(index, pose) == true)
            UpdateNativeBed(harvested, roomWorld.CanPickNative);
        else
            return false;

        CreditHarvest(id, 1);
        RecordAction(id, pose);
        return true;
    }

    internal void CreditHarvest(int id, int quantity)
    {
        var player = players.GetValueOrDefault(id);
        players[id] = player with { SharedCarrotsCollected = PresencePacket.AddCounts(player.SharedCarrotsCollected, quantity) };
        RoomCarrotsCollected = PresencePacket.AddCounts(RoomCarrotsCollected, quantity);
    }

    public void Dispose() => transport.Dispose();
}
