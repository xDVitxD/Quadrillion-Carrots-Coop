extern alias UnityCore;

using System.Reflection;
using HarmonyLib;
using QuadrillionCarrots;
using QuadrillionCarrots.AI;
using UnityCore::UnityEngine;
using UnityCore::UnityEngine.SceneManagement;
using UnityObject = UnityCore::UnityEngine.Object;

namespace QuadrillionCarrotsCoop;

// Full-game world extras sync approach adapted in part from CarrotCoop (MIT).
internal sealed class WorldExtrasSync
{
    private readonly WorldService world;
    private readonly Door[] doors;
    private readonly DoorHinge[] doorHinges;
    private readonly ElevatorHatch[] elevatorHatches;
    private readonly ElevatorPlatform[] elevators;
    private readonly Safe[] safes;
    private readonly ShatterableTarget[] targets;
    private readonly CoinPile[] coinPiles;
    private readonly Fountain[] fountains;
    private readonly CatCompanion[] cats;
    private readonly Chest[] chests;
    private readonly Collectable[] collectables;
    private readonly PullableProp[] pullableProps;
    private readonly PropellerBox[] propellerBoxes;
    private readonly EnergyBall[] energyBalls;

    private long cachedAt;
    private WorldExtrasSnapshot? cached;
    private int appliedReplantGeneration;
    private bool unlockedGoldenSkin;
    private string appliedSafeCode = "";
    private PropertyInfo? cachedSafeCodeProp;
    private bool safeCodePropResolved;
    private readonly Dictionary<byte, float> appliedBonusExpiry = new();
    private readonly List<TimedBonusInfo> scratchBonuses = new();
    private readonly byte[] scratchElevTargets;

    public static int HostReplantGeneration { get; private set; }
    private static long lastReplantTick;

    private WorldExtrasSync(WorldService world, Door[] doors, DoorHinge[] doorHinges,
        ElevatorHatch[] elevatorHatches, ElevatorPlatform[] elevators, Safe[] safes,
        ShatterableTarget[] targets, CoinPile[] coinPiles, Fountain[] fountains,
        CatCompanion[] cats, Chest[] chests, Collectable[] collectables,
        PullableProp[] pullableProps, PropellerBox[] propellerBoxes, EnergyBall[] energyBalls)
    {
        this.world = world;
        this.doors = doors;
        this.doorHinges = doorHinges;
        this.elevatorHatches = elevatorHatches;
        this.elevators = elevators;
        this.safes = safes;
        this.targets = targets;
        this.coinPiles = coinPiles;
        this.fountains = fountains;
        this.cats = cats;
        this.chests = chests;
        this.collectables = collectables;
        this.pullableProps = pullableProps;
        this.propellerBoxes = propellerBoxes;
        this.energyBalls = energyBalls;
        scratchElevTargets = elevators.Length == 0 ? Array.Empty<byte>() : new byte[elevators.Length];
    }

    public static void InstallHost()
    {
        var harmony = new Harmony("quadrillioncarrots.coop.extras");
        var replant = AccessTools.Method(typeof(WorldService), nameof(WorldService.ReplantLostCarrots));
        if (replant != null)
            harmony.Patch(replant, postfix: new HarmonyMethod(typeof(WorldExtrasSync), nameof(AfterHostReplant)));
    }

    private static void AfterHostReplant(int __result)
    {
        if (__result <= 0)
            return;
        var now = Environment.TickCount64;
        if (now - lastReplantTick < 250)
            return;
        lastReplantTick = now;
        HostReplantGeneration++;
        CoopBehaviour.Active?.OnHostReplanted();
    }

    public static WorldExtrasSync? Create(WorldService world)
    {
        var scene = SceneManager.GetSceneByName(world.GetGameplaySceneName());
        if (!scene.IsValid())
            return null;
        return new WorldExtrasSync(
            world,
            Order(InScene<Door>(scene), SharedWorldPacket.MaxTargets),
            Order(InScene<DoorHinge>(scene), SharedWorldPacket.MaxTargets),
            Order(InScene<ElevatorHatch>(scene), SharedWorldPacket.MaxTargets),
            Order(InScene<ElevatorPlatform>(scene), SharedWorldPacket.MaxElevators),
            Order(InScene<Safe>(scene), SharedWorldPacket.MaxTargets),
            Order(InScene<ShatterableTarget>(scene), SharedWorldPacket.MaxTargets),
            Order(InScene<CoinPile>(scene), SharedWorldPacket.MaxTargets),
            Order(InScene<Fountain>(scene), SharedWorldPacket.MaxTargets),
            Order(InScene<CatCompanion>(scene), SharedWorldPacket.MaxTargets),
            Order(InScene<Chest>(scene), SharedWorldPacket.MaxTargets),
            Order(InScene<Collectable>(scene), SharedWorldPacket.MaxTargets),
            Order(InScene<PullableProp>(scene), SharedWorldPacket.MaxTargets),
            Order(InScene<PropellerBox>(scene), SharedWorldPacket.MaxTargets),
            Order(InScene<EnergyBall>(scene), SharedWorldPacket.MaxTargets));
    }

    public void Invalidate() => cachedAt = 0;

    public WorldExtrasSnapshot Capture(long now, RobotLook[] robotLooks)
    {
        if (cached != null && now < cachedAt)
            return cached with { RobotLooks = robotLooks };

        cachedAt = now + 100;
        for (var i = 0; i < elevators.Length; i++)
        {
            var e = elevators[i];
            scratchElevTargets[i] = e != null ? (byte)Math.Clamp(e._targetIndex, 0, 255) : (byte)0;
        }
        var elevTargets = scratchElevTargets;

        var timeNow = Time.time;
        var bonuses = CaptureTimedBonuses();
        var safeCode = ReadSafeCode();

        cached = new WorldExtrasSnapshot(
            Mask(doors, d => d != null && d._isOpen),
            Mask(doorHinges, d => d != null && d._isOpen),
            Mask(elevatorHatches, h => h != null && h.IsOpen),
            elevTargets,
            Mask(safes, s => s != null && s.IsOpen),
            Mask(targets, t => t != null && t.IsShattered),
            Mask(coinPiles, c => c != null && c.IsCollected),
            HostReplantGeneration,
            robotLooks,
            Mask(fountains, f => f != null && f._refillAt > timeNow),
            Mask(cats, c => c != null && c.IsBefriended),
            Mask(chests, c => c != null && c._isOpen),
            Mask(collectables, c => c != null && c.IsCollected),
            Mask(pullableProps, p => p != null && p.IsHarvested),
            Mask(propellerBoxes, p => p != null && p.IsCollected),
            Mask(energyBalls, e => e != null && IsEnergyBallDelivered(e)),
            safeCode,
            bonuses);
        return cached;
    }

    public void Apply(WorldExtrasSnapshot snapshot, GuestRoots? guestRoots)
    {
        for (var i = 0; i < doors.Length; i++)
        {
            var door = doors[i];
            if (door == null) continue;
            var open = (snapshot.Doors & (1UL << i)) != 0;
            if (door._isOpen != open)
            {
                try { var save = door.Capture(); if (save != null) { save.IsOpen = open; door.Restore(save); } } catch { }
            }
        }

        for (var i = 0; i < doorHinges.Length; i++)
        {
            var hinge = doorHinges[i];
            if (hinge == null) continue;
            var open = (snapshot.DoorHinges & (1UL << i)) != 0;
            if (hinge._isOpen != open)
            {
                try { var save = hinge.Capture(); if (save != null) { save.IsOpen = open; hinge.Restore(save); } } catch { }
            }
        }

        for (var i = 0; i < elevatorHatches.Length; i++)
        {
            var hatch = elevatorHatches[i];
            if (hatch != null && !hatch.IsOpen && (snapshot.ElevatorHatches & (1UL << i)) != 0)
                try { hatch.RestoreOpen(); } catch { }
        }

        var elevCount = Math.Min(elevators.Length, snapshot.ElevatorTargets.Length);
        for (var i = 0; i < elevCount; i++)
        {
            var elevator = elevators[i];
            var targetIdx = (int)snapshot.ElevatorTargets[i];
            if (elevator != null && elevator._targetIndex != targetIdx)
                try { elevator.SetTargetIndex(targetIdx); } catch { }
        }

        for (var i = 0; i < safes.Length; i++)
        {
            var safe = safes[i];
            if (safe != null && !safe.IsOpen && (snapshot.Safes & (1UL << i)) != 0)
                TryForceOpenSafe(safe);
        }

        if (!string.IsNullOrEmpty(snapshot.SafeCode) && snapshot.SafeCode != appliedSafeCode)
        {
            appliedSafeCode = snapshot.SafeCode;
            ApplySafeCode(snapshot.SafeCode);
        }

        for (var i = 0; i < targets.Length; i++)
        {
            var target = targets[i];
            if (target != null && !target.IsShattered && (snapshot.ShatteredTargets & (1UL << i)) != 0)
                try { target.RestoreShattered(); } catch { }
        }
        if (!unlockedGoldenSkin && world.AllTargetsShattered)
        {
            unlockedGoldenSkin = true;
            try { world.TryUnlockGoldenGrenadeLauncher(); } catch { }
        }

        for (var i = 0; i < coinPiles.Length; i++)
        {
            var pile = coinPiles[i];
            if (pile != null && !pile.IsCollected && (snapshot.CoinPiles & (1UL << i)) != 0)
                try { pile.RestoreCoinPickup(true, 0); } catch { }
        }

        var timeNow = Time.time;
        for (var i = 0; i < fountains.Length; i++)
        {
            var f = fountains[i];
            if (f == null) continue;
            var empty = (snapshot.Fountains & (1UL << i)) != 0;
            if (empty && f._refillAt <= timeNow)
            {
                try { f._refillAt = timeNow + 60f; f.RefreshVisuals(); } catch { }
            }
            else if (!empty && f._refillAt > timeNow)
            {
                try { f._refillAt = 0f; f.RefreshVisuals(); } catch { }
            }
        }

        if (snapshot.Bonuses is { Length: > 0 } bonuses && world.Bonus != null)
        {
            foreach (var b in bonuses)
            {
                if (b.Remaining <= 0.5f) continue;
                var prevExp = appliedBonusExpiry.GetValueOrDefault(b.Type);
                if (timeNow + b.Remaining > prevExp + 3f)
                {
                    appliedBonusExpiry[b.Type] = timeNow + b.Remaining;
                    try { world.Bonus.AddTimedBonus((BonusType)b.Type, b.Value, b.Remaining); } catch { }
                }
            }
        }

        for (var i = 0; i < cats.Length; i++)
        {
            var cat = cats[i];
            if (cat != null && !cat.IsBefriended && (snapshot.Cats & (1UL << i)) != 0)
                TryCallAny(cat, new[] { "RestoreBefriended", "Befriend", "SetBefriended" });
        }

        for (var i = 0; i < chests.Length; i++)
        {
            var chest = chests[i];
            if (chest != null && !chest._isOpen && (snapshot.Chests & (1UL << i)) != 0)
                try { chest.RestoreOpen(); } catch { }
        }

        for (var i = 0; i < collectables.Length; i++)
        {
            var col = collectables[i];
            if (col != null && !col.IsCollected && (snapshot.Collectables & (1UL << i)) != 0)
            {
                try
                {
                    col.IsCollected = true;
                    col.gameObject.SetActive(false);
                    world.NotifyCollectableCollected();
                }
                catch { }
            }
        }

        for (var i = 0; i < pullableProps.Length; i++)
        {
            var prop = pullableProps[i];
            if (prop != null && !prop.IsHarvested && (snapshot.PullableProps & (1UL << i)) != 0)
            {
                try { prop.gameObject.SetActive(false); } catch { }
            }
        }

        for (var i = 0; i < propellerBoxes.Length; i++)
        {
            var pb = propellerBoxes[i];
            if (pb != null && !pb.IsCollected && (snapshot.PropellerBoxes & (1UL << i)) != 0)
            {
                try
                {
                    pb.MarkCollected();
                    pb._isOpen = true;
                    if (pb._propeller != null)
                        pb._propeller.gameObject.SetActive(false);
                }
                catch { }
            }
        }

        for (var i = 0; i < energyBalls.Length; i++)
        {
            var ball = energyBalls[i];
            if (ball != null && !IsEnergyBallDelivered(ball) && (snapshot.EnergyBalls & (1UL << i)) != 0)
            {
                try { ball.gameObject.SetActive(false); } catch { }
            }
        }

        if (snapshot.ReplantGeneration > appliedReplantGeneration)
        {
            var firstSync = appliedReplantGeneration == 0;
            appliedReplantGeneration = snapshot.ReplantGeneration;
            if (!firstSync)
            {
                try { world.ReplantLostCarrots(); } catch { }
                guestRoots?.ResetForReplant();
            }
        }
    }

    public int IndexOf(WorldAction action, Component target) => Array.FindIndex(Targets(action),
        item => item != null && item.Pointer == target.Pointer);

    private Component[] Targets(WorldAction action) => action switch
    {
        WorldAction.ToggleDoor => doors,
        WorldAction.ToggleDoorHinge => doorHinges,
        WorldAction.UseElevator => elevators,
        WorldAction.TakeCoinPile => coinPiles,
        WorldAction.ShatterTarget => targets,
        WorldAction.OpenSafe => safes,
        WorldAction.UseFountain => fountains,
        WorldAction.BefriendCat => cats,
        WorldAction.OpenChest => chests,
        WorldAction.TakeCollectable => collectables,
        WorldAction.PullProp => pullableProps,
        WorldAction.OpenPropellerBox => propellerBoxes,
        _ => Array.Empty<Component>()
    };

    public bool TryInteract(WorldOrder order, PlayerPose pose)
    {
        if (order.Action == WorldAction.ReplantCarrots)
        {
            var count = world.ReplantLostCarrots();
            if (count > 0) Invalidate();
            return count >= 0;
        }

        var list = Targets(order.Action);
        if (order.Target < 0 || order.Target >= list.Length || list[order.Target] is not Behaviour item || item == null || !item.isActiveAndEnabled)
            return false;

        var ok = false;
        switch (item)
        {
            case Door door:
                if (NativeWorldCatalog.IsNear(pose, door.transform.position) && world.Player != null)
                { InvokeInteract(door, world.Player.gameObject); ok = true; }
                break;
            case DoorHinge hinge:
                if (NativeWorldCatalog.IsNear(pose, hinge.transform.position) && world.Player != null)
                { InvokeInteract(hinge, world.Player.gameObject); ok = true; }
                break;
            case ElevatorPlatform elevator:
                if (elevator._targets is { Count: > 0 } stops)
                { elevator.SetTargetIndex((elevator._targetIndex + 1) % stops.Count); ok = true; }
                break;
            case CoinPile pile when !pile.IsCollected:
                if (NativeWorldCatalog.IsNear(pose, pile.transform.position) && world.Player != null)
                { InvokeInteract(pile, world.Player.gameObject); ok = pile.IsCollected; }
                break;
            case ShatterableTarget target when !target.IsShattered:
                target.SetShattered(true);
                if (world.AllTargetsShattered) try { world.TryUnlockGoldenGrenadeLauncher(); } catch { }
                ok = target.IsShattered;
                break;
            case Safe safe when !safe.IsOpen:
                if (NativeWorldCatalog.IsNear(pose, safe.transform.position) && world.Player != null)
                { TryForceOpenSafe(safe); ok = safe.IsOpen; }
                break;
            case Fountain fountain:
                if (NativeWorldCatalog.IsNear(pose, fountain.transform.position) && world.Player != null)
                { InvokeInteract(fountain, world.Player.gameObject); ok = true; }
                break;
            case CatCompanion cat when !cat.IsBefriended:
                if (NativeWorldCatalog.IsNear(pose, cat.transform.position) && world.Player != null)
                { InvokeInteract(cat, world.Player.gameObject); ok = cat.IsBefriended; }
                break;
            case Chest chest when !chest._isOpen:
                if (NativeWorldCatalog.IsNear(pose, chest.transform.position) && world.Player != null)
                { InvokeInteract(chest, world.Player.gameObject); ok = chest._isOpen; }
                break;
            case Collectable collectable when !collectable.IsCollected:
                if (NativeWorldCatalog.IsNear(pose, collectable.transform.position) && world.Player != null)
                { InvokeInteract(collectable, world.Player.gameObject); ok = collectable.IsCollected; }
                break;
            case PullableProp prop when !prop.IsHarvested:
                if (NativeWorldCatalog.IsNear(pose, prop.transform.position) && world.Player != null)
                { InvokeInteract(prop, world.Player.gameObject); ok = prop.IsHarvested; }
                break;
            case PropellerBox propBox when !propBox.IsCollected:
                if (NativeWorldCatalog.IsNear(pose, propBox.transform.position) && world.Player != null)
                { InvokeInteract(propBox, world.Player.gameObject); ok = propBox.IsCollected; }
                break;
        }

        if (ok) Invalidate();
        return ok;
    }

    private TimedBonusInfo[] CaptureTimedBonuses()
    {
        if (world.Bonus == null)
            return Array.Empty<TimedBonusInfo>();
        try
        {
            var captured = world.Bonus.CaptureTimedBonuses();
            if (captured == null || captured.Count == 0)
                return Array.Empty<TimedBonusInfo>();
            scratchBonuses.Clear();
            foreach (var item in captured)
            {
                if (item != null && item.Remaining > 0.2f)
                    scratchBonuses.Add(new TimedBonusInfo((byte)item.Type, item.Value, item.Remaining));
            }
            return scratchBonuses.Count == 0 ? Array.Empty<TimedBonusInfo>() : scratchBonuses.ToArray();
        }
        catch { return Array.Empty<TimedBonusInfo>(); }
    }

    private PropertyInfo? ResolveSafeCodeProp(object safeSvc)
    {
        if (!safeCodePropResolved)
        {
            safeCodePropResolved = true;
            var t = safeSvc.GetType();
            cachedSafeCodeProp = t.GetProperty("Code", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?? t.GetProperty("_code", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        }
        return cachedSafeCodeProp;
    }

    private string ReadSafeCode()
    {
        try
        {
            var safeSvc = world.Safe;
            if (safeSvc == null) return "";
            if (ResolveSafeCodeProp(safeSvc)?.GetValue(safeSvc) is string s && !string.IsNullOrEmpty(s))
                return s;
        }
        catch { }
        return "";
    }

    private void ApplySafeCode(string code)
    {
        try
        {
            var safeSvc = world.Safe;
            if (safeSvc == null) return;
            var prop = ResolveSafeCodeProp(safeSvc);
            if (prop != null && prop.CanWrite)
                prop.SetValue(safeSvc, code);
        }
        catch { }
    }

    private static bool IsEnergyBallDelivered(EnergyBall ball)
    {
        try
        {
            var delivery = ball.CaptureDelivery();
            return delivery != null && !ball.gameObject.activeInHierarchy;
        }
        catch { return false; }
    }

    private static void InvokeInteract(Component target, GameObject interactor)
    {
        var method = AccessTools.Method(target.GetType(), "Interact", new[] { typeof(InteractionData) });
        if (method != null)
            try { method.Invoke(target, new object[] { new InteractionData(interactor, default) }); } catch { }
    }

    private static void TryCallAny(object target, string[] names)
    {
        var type = target.GetType();
        foreach (var name in names)
        {
            var m0 = AccessTools.Method(type, name, Type.EmptyTypes);
            if (m0 != null) { try { m0.Invoke(target, null); return; } catch { } }
            var m1 = AccessTools.Method(type, name, new[] { typeof(bool) });
            if (m1 != null) { try { m1.Invoke(target, new object[] { true }); return; } catch { } }
        }
    }

    private static void TryForceOpenSafe(Safe safe) =>
        TryCallAny(safe, new[] { "RestoreOpen", "Open", "Unlock", "Restore" });

    private static ulong Mask<T>(T[] items, Func<T, bool> check)
    {
        ulong mask = 0;
        for (var i = 0; i < items.Length && i < 64; i++)
        {
            if (check(items[i]))
                mask |= 1UL << i;
        }
        return mask;
    }

    private static IEnumerable<T> InScene<T>(Scene scene) where T : Component =>
        UnityObject.FindObjectsOfType<T>(true).Where(item => item != null && item.gameObject.scene.handle == scene.handle);

    private static T[] Order<T>(IEnumerable<T> source, int limit) where T : Component
    {
        var entries = new SortedDictionary<string, T>(StringComparer.Ordinal);
        foreach (var item in source)
        {
            if (item == null) continue;
            var key = item.GetComponent<WorldSaveIdentity>() != null ? WorldSaveId.For(item) : ScenePath(item.transform);
            if (string.IsNullOrEmpty(key) || entries.ContainsKey(key)) continue;
            entries[key] = item;
            if (entries.Count >= limit) break;
        }
        return entries.Values.ToArray();
    }

    private static string ScenePath(Transform transform)
    {
        var names = new Stack<string>();
        for (var node = transform; node != null; node = node.parent)
            names.Push($"{node.name}[{node.GetSiblingIndex()}]");
        return "/" + string.Join('/', names);
    }
}
