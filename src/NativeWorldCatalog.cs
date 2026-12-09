extern alias UnityCore;

using System.Security.Cryptography;
using QuadrillionCarrots;
using UnityEngine;
using UnityCore::UnityEngine;
using UnityCore::UnityEngine.SceneManagement;
using UnityObject = UnityCore::UnityEngine.Object;

namespace QuadrillionCarrotsCoop;

internal sealed class NativeWorldCatalog
{
    private readonly WorldService world;
    private readonly Gate[] gates;
    private readonly SellPoint[] stations;
    private readonly Teleport[] teleports;
    private readonly TeleportStone[] stones;
    private readonly TeleportPurchasable[] teleportPurchases;
    private readonly GreatGate[] greatGates;
    private readonly Zone[] specialZones;
    private readonly ChainStone[] chainStones;
    private readonly FieldKeyPillar[] fieldKeys;
    private readonly ZoneUnlockTrigger[] zoneTriggers;
    private readonly GreatGateTrigger[] gateTriggers;
    private readonly ToolPickup[] toolPickups;
    private readonly ToolPurchaseSlot[] toolPurchases;
    private readonly CarrotManagerBurst[] managers;
    private readonly ToolType[] tools = Enum.GetValues<ToolType>();
    private long cachedAt;
    private ulong cachedGates;
    private ulong cachedStations;
    private ulong cachedTools;
    private ulong cachedTeleports;
    private SpecialProgress cachedSpecial;
    private TeleportOffering[] cachedOfferings = Array.Empty<TeleportOffering>();

    private NativeWorldCatalog(WorldService world, Guid id, Gate[] gates, SellPoint[] stations, Teleport[] teleports,
        CarrotManagerBurst[] managers, TeleportStone[] stones, TeleportPurchasable[] teleportPurchases,
        GreatGate[] greatGates, Zone[] specialZones, ToolPickup[] toolPickups, ToolPurchaseSlot[] toolPurchases,
        ChainStone[] chainStones, FieldKeyPillar[] fieldKeys, ZoneUnlockTrigger[] zoneTriggers, GreatGateTrigger[] gateTriggers)
    {
        this.world = world;
        Id = id;
        Scene = world.GameplaySceneIndex;
        this.gates = gates;
        this.stations = stations;
        this.teleports = teleports;
        this.managers = managers;
        this.stones = stones;
        this.teleportPurchases = teleportPurchases;
        this.greatGates = greatGates;
        this.specialZones = specialZones;
        this.toolPickups = toolPickups;
        this.toolPurchases = toolPurchases;
        this.chainStones = chainStones;
        this.fieldKeys = fieldKeys;
        this.zoneTriggers = zoneTriggers;
        this.gateTriggers = gateTriggers;
    }

    public Guid Id { get; }
    public int Scene { get; }
    public IReadOnlyList<CarrotManagerBurst> Managers => managers;
    public bool IsCurrent(WorldService? current) => current?.Pointer == world.Pointer && current.GameplaySceneIndex == Scene &&
        (managers.Length == 0 || managers[0] != null);

    public static NativeWorldCatalog? Create(WorldService world)
    {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        writer.Write(world.GameplaySceneIndex);
        var scene = SceneManager.GetSceneByName(world.GetGameplaySceneName());
        if (!scene.IsValid())
            return null;
        var gates = new List<Gate>();
        var specialZones = new List<Zone>();
        foreach (var zone in world.Zones)
        {
            if (zone == null)
                continue;
            if (zone._gates is { Length: > 0 } nativeGates)
            {
                foreach (var gate in nativeGates)
                    gates.Add(gate);
            }
            else
                specialZones.Add(zone);
        }
        var managers = new List<CarrotManagerBurst>();
        foreach (var manager in world.Carrots._items)
            managers.Add(manager);
        var orderedGates = Order(gates, writer, SharedWorldPacket.MaxTargets);
        var orderedStations = Order(world.SellPoints.ToArray(), writer, SharedWorldPacket.MaxTargets);
        var orderedPortals = SceneObjects<Teleport>(scene, writer);
        var orderedStones = SceneObjects<TeleportStone>(scene, writer);
        var orderedPortalPurchases = SceneObjects<TeleportPurchasable>(scene, writer);
        var orderedGreatGates = SceneObjects<GreatGate>(scene, writer);
        var orderedSpecialZones = Order(specialZones, writer, SharedWorldPacket.MaxTargets);
        var orderedPickups = SceneObjects<ToolPickup>(scene, writer);
        var orderedToolPurchases = SceneObjects<ToolPurchaseSlot>(scene, writer);
        var orderedChainStones = SceneObjects<ChainStone>(scene, writer);
        var orderedKeys = Order(world.Fields.ToArray().Where(field => field != null).Select(field => field.Key), writer, SharedWorldPacket.MaxTargets);
        var orderedManagers = Order(managers, writer, SharedWorldPacket.MaxManagers);
        if (orderedGates == null || orderedStations == null || orderedPortals == null || orderedManagers == null ||
            orderedStones == null || orderedPortalPurchases == null || orderedGreatGates == null || orderedSpecialZones == null ||
            orderedPickups == null || orderedToolPurchases == null || orderedChainStones == null || orderedKeys == null)
            return null;

        writer.Flush();
        var id = new Guid(SHA256.HashData(data.ToArray()).AsSpan(0, 16));
        return new NativeWorldCatalog(world, id, orderedGates, orderedStations, orderedPortals, orderedManagers,
            orderedStones, orderedPortalPurchases, orderedGreatGates, orderedSpecialZones, orderedPickups, orderedToolPurchases,
            orderedChainStones, orderedKeys, InScene<ZoneUnlockTrigger>(scene).ToArray(), InScene<GreatGateTrigger>(scene).ToArray());
    }

    private static T[]? SceneObjects<T>(Scene scene, BinaryWriter writer) where T : Component =>
        Order(InScene<T>(scene), writer, SharedWorldPacket.MaxTargets);

    private static IEnumerable<T> InScene<T>(Scene scene) where T : Component =>
        UnityObject.FindObjectsOfType<T>(true).Where(item => item != null && item.gameObject.scene.handle == scene.handle);

    private static T[]? Order<T>(IEnumerable<T> source, BinaryWriter writer, int limit) where T : Component
    {
        var entries = new SortedDictionary<string, T>(StringComparer.Ordinal);
        foreach (var item in source)
        {
            if (item == null)
                continue;
            var key = item.GetComponent<WorldSaveIdentity>() != null ? WorldSaveId.For(item) : ScenePath(item.transform);
            if (string.IsNullOrEmpty(key) || (entries.TryGetValue(key, out var other) && other.Pointer != item.Pointer))
                return null;
            entries[key] = item;
            if (entries.Count > limit)
                return null;
        }
        writer.Write(entries.Count);
        foreach (var key in entries.Keys)
            writer.Write(key);
        return entries.Values.ToArray();
    }

    private static string ScenePath(Transform transform)
    {
        var names = new Stack<string>();
        for (var node = transform; node != null; node = node.parent)
            names.Push($"{node.name}[{node.GetSiblingIndex()}]");
        return "/" + string.Join('/', names);
    }

    public WorldProjection? Capture(WorldQuery query, long now = 0)
    {
        if (query.Catalog != Id)
            return null;
        if (now == 0)
            now = Environment.TickCount64;
        if (now >= cachedAt)
        {
            cachedAt = now + 75;
            cachedSpecial = new SpecialProgress(Mask(stones, stone => stone != null && stone.IsActivated),
                Mask(teleportPurchases, purchase => purchase != null && purchase._isPurchased),
                Mask(greatGates, gate => gate != null && gate.IsOpen), Mask(specialZones, zone => zone != null && zone.IsUnlocked),
                Mask(fieldKeys, key => key != null && key.IsCollected), Mask(fieldKeys, key => key != null && key._isUnlocked),
                Mask(chainStones, stone => stone != null && stone.IsActivated));
            var offerings = new List<TeleportOffering>();
            for (var index = 0; index < teleportPurchases.Length; index++)
            {
                var purchase = teleportPurchases[index];
                if (purchase != null && !purchase._isPurchased && purchase._mandragoraCount > 0)
                    offerings.Add(new TeleportOffering((byte)index, purchase._mandragoraCount));
            }
            cachedOfferings = offerings.ToArray();
            cachedGates = Mask(gates, gate => gate != null && gate.IsUnlocked);
            cachedStations = Mask(stations, station => station != null && station.IsUnlocked);
            cachedTools = Mask(tools, tool => world.Tools.IsUnlocked(tool));
            cachedTeleports = Mask(teleports, tele => tele != null && tele._isUnlocked);
        }
        var pages = new List<RootPage>(query.Pages.Length);
        foreach (var id in query.Pages)
        {
            if (id.Manager >= managers.Length || managers[id.Manager] is not { } manager || manager == null || !manager._isReady)
                continue;
            var words = manager._collectedCarrots._chunks.TryGetValue(id.Index, out var native) && native.Length == RootPageId.Words
                ? native.ToArray() : Array.Empty<ulong>();
            pages.Add(new RootPage(id, words));
        }
        return new WorldProjection(Id, cachedGates, cachedStations, cachedTools, cachedTeleports,
            pages.ToArray(), cachedSpecial, Offerings: cachedOfferings);
    }

    private static ulong Mask<T>(T[] items, Func<T, bool> unlocked)
    {
        ulong mask = 0;
        for (var index = 0; index < items.Length; index++)
        {
            if (unlocked(items[index]))
                mask |= 1UL << index;
        }
        return mask;
    }

    public void Apply(WorldProjection state)
    {
        Open(fieldKeys, state.Special.FieldKeys, key => !key.IsCollected, key => key.Restore(true));
        Open(fieldKeys, state.Special.AvailableFieldKeys, key => !key.IsCollected && !key._isUnlocked, key =>
        {
            key._isUnlocked = true;
            key.SetActiveVisuals(true);
        });
        Open(chainStones, state.Special.ChainStones, stone => !stone.IsActivated, stone => stone.ApplyState(true));
        Open(stones, state.Special.Stones, stone => !stone.IsActivated, stone => stone.ApplyState(true));
        foreach (var entry in state.Offerings ?? Array.Empty<TeleportOffering>())
        {
            if (entry.Target < teleportPurchases.Length && teleportPurchases[entry.Target] is { } purchase && purchase != null &&
                !purchase._isPurchased && purchase._activations != null && entry.Count < purchase._activations.Length)
                ApplyOfferings(purchase, entry.Count);
        }
        Open(teleportPurchases, state.Special.TeleportPurchases, purchase => !purchase._isPurchased, ApplyTeleportPurchase);
        Open(greatGates, state.Special.GreatGates, gate => !gate.IsOpen, gate => gate.RestoreOpen());
        Open(specialZones, state.Special.Zones, zone => !zone.IsUnlocked, zone => zone.Unlock(0f));
        Open(gates, state.Gates, gate => !gate.IsUnlocked && !gate.IsDemoLocked, gate => gate.UnlockInstantly());
        Open(stations, state.Stations, station => !station.IsUnlocked && station.Zone is not { IsUnlocked: false }, station => station.UnlockInstantly());
        Open(teleports, state.Teleports, tele => !tele._isUnlocked, tele => tele.CompleteUnlock());
        for (var index = 0; index < tools.Length; index++)
        {
            if ((state.Tools & (1UL << index)) != 0 && !world.Tools.IsUnlocked(tools[index]))
                world.Tools.GetTool(tools[index])?.Unlock();
        }
        foreach (var pickup in toolPickups)
        {
            if (pickup != null && !pickup._isCollected && world.Tools.IsUnlocked(pickup.Tool))
                pickup.SetCollected();
        }
        foreach (var purchase in toolPurchases)
        {
            if (purchase != null && !purchase._isPurchased && world.Tools.IsUnlocked(purchase.Tool))
                purchase.SetPurchased();
        }
    }

    private static void ApplyTeleportPurchase(TeleportPurchasable purchase)
    {
        ApplyOfferings(purchase, purchase._activations?.Length ?? 0);
        purchase._isPurchased = true;
        purchase._onPurchase?.Invoke();
    }

    private static void ApplyOfferings(TeleportPurchasable purchase, int count)
    {
        for (var index = purchase._mandragoraCount; index < count; index++)
        {
            var item = purchase._activations[index];
            if (item != null)
                item.SetActive(true);
        }
        purchase._mandragoraCount = Math.Max(purchase._mandragoraCount, count);
    }

    private static void Open<T>(T[] items, ulong mask, Func<T, bool> canOpen, Action<T> open) where T : Component
    {
        for (var index = 0; index < items.Length; index++)
        {
            var item = items[index];
            if ((mask & (1UL << index)) != 0 && item != null && canOpen(item))
                open(item);
        }
    }

    public int IndexOf(WorldAction action, Component target) => Array.FindIndex(Targets(action),
        item => item != null && item.Pointer == target.Pointer);

    public SellPoint? Station(int index) => index >= 0 && index < stations.Length ? stations[index] : null;

    private Component[] Targets(WorldAction action) => action switch
    {
        WorldAction.Gate => gates,
        WorldAction.Station or WorldAction.BuyStation or WorldAction.SellBox => stations,
        WorldAction.TakeTool => toolPickups,
        WorldAction.BuyTool => toolPurchases,
        WorldAction.ActivateStone => stones,
        WorldAction.ActivateChainStone => chainStones,
        WorldAction.BuyTeleport => teleportPurchases,
        WorldAction.ClaimFieldKey => fieldKeys,
        _ => Array.Empty<Component>()
    };

    public bool TryInteract(WorldOrder order, PlayerPose pose)
    {
        var targets = Targets(order.Action);
        if (order.Target >= targets.Length || targets[order.Target] is not Behaviour item || item == null || !item.isActiveAndEnabled)
            return false;
        var ok = item switch
        {
            Gate gate when !gate.IsUnlocked && !gate.IsDemoLocked && gate.HasUnlockedZone =>
                UseGate(gate, pose),
            SellPoint point when order.Action == WorldAction.BuyStation && !point.IsUnlocked && !point.IsPurchased && point.Zone is not { IsUnlocked: false } =>
                Use(point.InteractPosition, point.CanInteract, point.Interact, pose) && point.IsPurchased,
            ToolPickup pickup when !world.Tools.IsUnlocked(pickup.Tool) =>
                UseToolShop(pickup.InteractPosition, pickup.CanInteract, pickup.Interact, pickup.Tool, pose),
            ToolPurchaseSlot shop when !shop.IsDemoLocked && !world.Tools.IsUnlocked(shop.Tool) =>
                UseToolShop(shop.InteractPosition, shop.CanInteract, shop.Interact, shop.Tool, pose),
            TeleportStone stone when !stone.IsActivated =>
                Use(stone.InteractPosition, stone.CanInteract, stone.Interact, pose) && stone.IsActivated,
            ChainStone stone when !stone.IsActivated =>
                Use(stone.InteractPosition, stone.CanInteract, stone.Interact, pose) && stone.IsActivated,
            TeleportPurchasable purchase when !purchase._isPurchased && world.Inventory.Mandragoras.Value > 0 => OfferMandragora(purchase, pose),
            FieldKeyPillar key when !key.IsCollected => ClaimKey(key, pose),
            _ => false
        };
        if (ok)
            cachedAt = 0;
        return ok;
    }

    private bool UseGate(Gate gate, PlayerPose pose)
    {
        if (!IsNear(pose, gate.InteractPosition) || world.Player == null)
            return false;
        if (gate.CanInteract(world.Player.gameObject))
        {
            gate.Interact(new InteractionData(world.Player.gameObject, default));
            if (gate.IsUnlocked || !gate.CanInteract(world.Player.gameObject))
                return true;
        }
        return false;
    }

    public void CheckTriggers(PlayerPose pose)
    {
        if (world.Player == null || world.Player.Collider == null)
            return;
        var body = new Vector3(pose.X, pose.Y + 0.8f, pose.Z);
        var playerCollider = world.Player.Collider;
        foreach (var trigger in zoneTriggers)
        {
            if (trigger != null && trigger._zone is { IsUnlocked: false } && Contains(trigger, body))
            {
                trigger.TryUnlock(playerCollider);
                if (trigger._zone.IsUnlocked)
                    cachedAt = 0;
            }
        }
        foreach (var trigger in gateTriggers)
        {
            if (trigger != null && trigger._gate is { IsActivated: true, IsOpen: false } && Contains(trigger, body))
            {
                trigger.TryOpen(playerCollider);
                if (trigger._gate.IsOpen)
                    cachedAt = 0;
            }
        }
    }

    private static bool Contains(Behaviour trigger, Vector3 body) => trigger.isActiveAndEnabled &&
        trigger.GetComponent<BoxCollider>() is { enabled: true } volume && (volume.ClosestPoint(body) - body).sqrMagnitude < 0.04f;

    private bool UseToolShop(Vector3 position, Func<GameObject, bool> canUse, Action<InteractionData> use, ToolType type, PlayerPose pose)
    {
        if (!Use(position, canUse, use, pose))
            return false;
        world.Inventory.FinishPickupAnimations();
        return world.Tools.IsUnlocked(type);
    }

    private bool ClaimKey(FieldKeyPillar key, PlayerPose pose)
    {
        if (!key._isUnlocked || !IsNear(pose, key.InteractPosition) || world.Player == null || !key.CanInteract(world.Player.gameObject))
            return false;
        key.Collect(world.Inventory);
        return key.IsCollected;
    }

    private bool OfferMandragora(TeleportPurchasable purchase, PlayerPose pose)
    {
        var previous = purchase._mandragoraCount;
        return Use(purchase.InteractPosition, purchase.CanInteract, purchase.Interact, pose) && purchase._mandragoraCount > previous;
    }

    private bool Use(Vector3 position, Func<GameObject, bool> canUse, Action<InteractionData> use, PlayerPose pose)
    {
        if (!IsNear(pose, position) || world.Player == null || !canUse(world.Player.gameObject))
            return false;
        use(new InteractionData(world.Player.gameObject, default));
        return true;
    }

    internal static bool IsNear(PlayerPose pose, Vector3 location)
    {
        var dx = location.x - pose.X;
        var dy = location.y - (pose.Y + 1.0f);
        var dz = location.z - pose.Z;
        return dx * dx + dy * dy + dz * dz <= 20.25f;
    }
}
