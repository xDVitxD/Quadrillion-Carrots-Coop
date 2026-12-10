extern alias UnityCore;

using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using QuadrillionCarrots;
using UnityCore::UnityEngine;

namespace QuadrillionCarrotsCoop;

internal sealed class TeamFarm : IHostFarm, IDisposable
{
    private const int PlotRefreshMs = 800;
    private const float RecenterDistance = 4.5f;
    private const float MoveToNextCropDistance = 1.5f;
    private readonly WorldService world;
    private readonly Func<int> nextWorldId;
    private readonly Action<int> recordPickup;
    private readonly Action<int, int> creditGuest;
    private readonly Action recordSale;
    private readonly SellPoint[] stations;
    private readonly NativeFarmUpgrades? upgrades;
    private readonly NativeWorldCatalog? catalog;
    private readonly WorldExtrasSync? extras;
    private readonly FarmActors actors;
    private readonly FarmRoots roots;
    private readonly FarmTools tools;
    private readonly Dictionary<int, PlayerPlot> plots = new();
    private readonly Dictionary<int, Backpack> backpacks = new();
    private static int activeGuestScopes;
    internal static bool IsInGuestScope => activeGuestScopes > 0;

    private sealed class Backpack
    {
        public Backpack(int fields) => Fields = new Il2CppStructArray<int>(fields);

        public readonly StatIntMax Carrots = new();
        public Il2CppStructArray<int> Fields;
        public PlayerPose LastPose;
    }

    // Native harvesting reads the world's inventory directly. Bind only the carrot slots for this synchronous action.
    private sealed class BackpackScope : IDisposable
    {
        private readonly Inventory inventory;
        private readonly Backpack backpack;
        private readonly FarmRoots roots;
        private readonly StatIntMax hostCarrots;
        private readonly Il2CppStructArray<int> hostFields;
        private readonly Transform hostSpawn;
        private readonly double hostWarning;

        public BackpackScope(Inventory inventory, Backpack backpack, FarmRoots roots, Transform aim)
        {
            this.inventory = inventory;
            this.backpack = backpack;
            this.roots = roots;
            hostCarrots = inventory.Carrots;
            hostFields = inventory.CarrotsByField;
            hostSpawn = inventory.SpawnPoint;
            hostWarning = inventory._nextFullInventoryWarningTime;

            backpack.Carrots.Max = hostCarrots.Max;
            inventory.Carrots = backpack.Carrots;
            inventory.CarrotsByField = backpack.Fields;
            inventory.SpawnPoint = aim;
            roots.PickupTarget = aim;
            activeGuestScopes++;
        }

        public void Dispose()
        {
            backpack.Fields = inventory.CarrotsByField;
            inventory.CarrotsByField = hostFields;
            inventory.Carrots = hostCarrots;
            inventory.SpawnPoint = hostSpawn;
            inventory._nextFullInventoryWarningTime = hostWarning;
            roots.PickupTarget = null;
            activeGuestScopes = Math.Max(0, activeGuestScopes - 1);
        }
    }

    private sealed class PlayerPlot
    {
        public BedPosition Center;
        public long NextSearch;
        public NativePlot? Native;
        public SharedBed? Bed;
    }

    public TeamFarm(WorldService world, Func<int> nextWorldId, Action<int> recordPickup, Action<int, int> creditGuest, Action recordSale)
    {
        this.world = world;
        this.nextWorldId = nextWorldId;
        this.recordPickup = recordPickup;
        this.creditGuest = creditGuest;
        this.recordSale = recordSale;
        Id = nextWorldId();
        Scene = world.GameplaySceneIndex;
        stations = world.SellPoints.ToArray();
        upgrades = NativeFarmUpgrades.Create(world);
        catalog = NativeWorldCatalog.Create(world);
        extras = WorldExtrasSync.Create(world);
        actors = new FarmActors(world, nextWorldId);
        var managers = catalog?.Managers ?? Array.Empty<CarrotManagerBurst>();
        Streaming = new FarmStreaming(managers);
        roots = new FarmRoots(world, managers, nextWorldId);
        tools = new FarmTools(world, this);
    }

    public int Id { get; }
    public int Scene { get; }
    public FarmStreaming Streaming { get; }
    public FarmRoots Roots => roots;
    public FarmTools Tools => tools;
    public TeamWorld Team => catalog != null && upgrades != null
        ? new TeamWorld(TeamWorldMode.Active, catalog.Id, upgrades.Id) : new TeamWorld(TeamWorldMode.Unavailable);

    public static void Install()
    {
        new Harmony("quadrillioncarrots.coop.backpacks").Patch(AccessTools.Method(typeof(WorldService), "CaptureCarrotBoxes"),
            postfix: new HarmonyMethod(typeof(TeamFarm), nameof(SaveBackpacks)));
    }

    private static void SaveBackpacks(WorldService __instance, WorldSave __0) => CoopBehaviour.Active?.HostFarm?.CaptureBackpacks(__instance, __0);

    public bool IsCurrent(WorldService? current) => current != null && current.Pointer == world.Pointer && current.GameplaySceneIndex == Scene;

    public FarmView Read(int player, PlayerPose? pose, long now, bool includePlot = true)
    {
        if (player == SessionTransport.HostId && IsReady)
        {
            Streaming.LoadNearby(now);
            tools.Update();
        }
        SharedBed? bed = null;
        SaleStation? station = null;
        var canHarvest = false;
        var inventory = world.Inventory;
        var carrots = player == SessionTransport.HostId ? inventory.Carrots.Value : backpacks.GetValueOrDefault(player)?.Carrots.Value ?? 0;
        var capacity = inventory.Carrots.Max;
        if (pose is { } position && position.Scene == Scene)
        {
            if (includePlot)
            {
                var plot = ReadPlot(player, position, now);
                bed = plot.Bed;
                canHarvest = plot.Native?.CanHarvestWithSpace(inventory.SpawnBox || carrots < capacity) == true;
            }
            station = FindStation(position);
        }
        else
            RemovePlayer(player);

        var coins = inventory.Coins.Value;
        var status = new FarmStatus(Id, Scene, Math.Max(0, carrots), Math.Max(0, capacity),
            float.IsFinite(coins) ? Math.Max(0, coins) : 0, IsReady, station);
        return new FarmView(status, bed, canHarvest);
    }

    public bool TryHarvest(int player, int plotId, int index, PlayerPose pose)
    {
        if (!plots.TryGetValue(player, out var plot) || plot.Bed is not { } bed || bed.Id != plotId || !bed.CanHarvest(index, pose))
            return false;
        using var scope = UseBackpack(player, pose);
        if (plot.Native?.TryHarvest(index, pose) != true)
            return false;

        plot.Bed = bed with { Harvested = (ushort)(bed.Harvested | (1 << index)) };
        recordPickup(1);
        return true;
    }

    public bool CollectRakedRoot(int player, PlayerPose pose, CarrotManagerBurst manager, CarrotManagerBurst.DynamicCarrot root, Tool tool)
    {
        if (!IsReady)
            return false;
        using var scope = UseBackpack(player, pose);
        if (!world.Inventory.CanCollectCarrots())
            return false;
        var before = world.Statistics.CarrotsCollected;
        manager.HarvestCarrot(root, false, tool);
        if (world.Statistics.CarrotsCollected <= before)
            return false;
        recordPickup(1);
        creditGuest(player, 1);
        return true;
    }

    public int Sell(int player, int stationId, PlayerPose pose)
    {
        if (!IsReady || pose.Scene != Scene || GetOpenStation(stationId) is not { } station || !station.IsNear(pose))
            return 0;

        if (player != SessionTransport.HostId && backpacks.GetValueOrDefault(player)?.Carrots.Value is not > 0)
            return 0;
        using var scope = UseBackpack(player, pose);
        var inventory = world.Inventory;
        if (inventory.Carrots.Value <= 0)
            return 0;

        // Sell the backpack through the native inventory API, with its original field attribution.
        var quantity = inventory.RemoveAllCarrots(out var byField);
        if (quantity > 0)
        {
            inventory.SellCarrots(quantity, byField);
            recordSale();
        }
        return quantity;
    }

    public void RemovePlayer(int player)
    {
        plots.Remove(player);
        tools.RemovePlayer(player);
        actors.RemovePlayer(player);
        Streaming.Remove(player);
        roots.ResetGuestDelta(player);
    }

    public void ForgetPlayer(int player)
    {
        if (backpacks.Remove(player, out var backpack) && backpack.Carrots.Value > 0 && world.IsLoaded && !world.IsLoading)
            world.SpawnCarrotBox(BoxPosition(backpack), Quaternion.identity, backpack.Carrots.Value, backpack.Fields);
        roots.ForgetPlayer(player);
    }

    private void CaptureBackpacks(WorldService current, WorldSave save)
    {
        if (current.Pointer != world.Pointer || save.CarrotBoxes == null)
            return;
        foreach (var backpack in backpacks.Values)
        {
            if (backpack.Carrots.Value <= 0)
                continue;
            save.CarrotBoxes.Add(new CarrotBoxSave
            {
                Amount = backpack.Carrots.Value,
                CarrotsByField = backpack.Fields.ToArray(),
                Position = new SerializableVector3(BoxPosition(backpack)),
                Rotation = new SerializableQuaternion(Quaternion.identity)
            });
        }
    }

    private static Vector3 BoxPosition(Backpack backpack)
    {
        var pose = backpack.LastPose;
        return new Vector3(pose.X, pose.Y + 0.6f, pose.Z);
    }

    public UpgradeOffers? ReadUpgrades() => upgrades?.Read();

    public TeamProgress? CaptureProgress() => upgrades?.Capture();

    public string? CaptureTutorial() => world.Tutorial?.Objective;

    public WorldExtrasSnapshot? CaptureWorldExtras(long now) => extras?.Capture(now, actors.CaptureRobotLooks());

    public void OnHostReplanted()
    {
        extras?.Invalidate();
        foreach (var player in backpacks.Keys)
            roots.ResetGuestDelta(player);
    }

    public RootPickup[] CapturePickups(PlayerPose pose, long now) => roots.CapturePickups(pose, now);

    public RootHealth[] CaptureRootHealth(int player, WorldQuery query, PlayerPose pose, long now) => roots.CaptureHealth(player, query, pose, now);

    public bool TryPurchaseUpgrade(UpgradeRequest request) => request.FarmId == Id && upgrades?.TryPurchase(request) == true;

    public WorldProjection? ProjectWorld(WorldQuery query, int player, PlayerPose pose, long now, bool includeLoose = true) => catalog?.Capture(query, now) is { } projection
        ? projection with { Actors = actors.Capture(player, pose, now), LooseRoots = includeLoose ? roots.Capture(pose, now) : Array.Empty<LooseRoot>() } : null;

    public void AcknowledgeLooseDelta(int player, int ackedRevision) => roots.AcknowledgeDelta(player, ackedRevision);

    public LooseRootDelta CaptureLooseDelta(int player, PlayerPose pose, long now, bool reliableAck = true) => roots.CaptureDelta(player, pose, now, reliableAck);

    public FarmActors Actors => actors;

    public void MovePlayer(int player, PlayerPose? pose, Guid? catalogId)
    {
        if (catalog != null && catalog.Id == catalogId && pose is { } location && location.Scene == Scene)
        {
            actors.Move(player, location);
            tools.Move(player, location);
            Streaming.Move(player, location);
            roots.MovePlayer(player, location);
            if (backpacks.TryGetValue(player, out var backpack))
                backpack.LastPose = location;
            if (IsReady)
                catalog.CheckTriggers(location);
        }
        else
        {
            actors.RemovePlayer(player);
            tools.RemovePlayer(player);
            Streaming.Remove(player);
        }
    }

    public void Dispose()
    {
        foreach (var player in backpacks.Keys)
            ForgetPlayer(player);
        roots.Dispose();
        tools.Dispose();
        actors.Dispose();
    }

    public bool TryInteract(int player, WorldOrder order, PlayerPose pose, Guid catalogId, out int quantity)
    {
        quantity = 0;
        if (pose.Scene != Scene || catalog == null || catalog.Id != catalogId)
            return false;
        if (order.Action == WorldAction.BuyUpgrade)
            return upgrades?.TryPurchase(order.Target, order.Level) == true;
        if (!IsReady)
            return false;
        if (order.Action is WorldAction.UseTool or WorldAction.TakeLooseRoot)
        {
            using var scope = UseBackpack(player, pose);
            var used = order.Action == WorldAction.TakeLooseRoot
                ? roots.TryPickup(order.Target, pose, out quantity)
                : tools.TryUse(player, order, pose, out quantity);
            if (quantity > 0)
                recordPickup(quantity);
            return used;
        }
        if (order.Action is WorldAction.TakeBox or WorldAction.DropBox or WorldAction.BuyRobot or WorldAction.CarryRobot or WorldAction.PlaceRobot or
            WorldAction.TakeKey or WorldAction.TakeMandragora or WorldAction.PetRobot or WorldAction.InstallPropeller or WorldAction.PushBox)
            return actors.TryInteract(player, order, pose);
        if (order.Action is (>= WorldAction.ToggleDoor and <= WorldAction.OpenSafe) or (>= WorldAction.UseFountain and <= WorldAction.OpenPropellerBox))
            return extras?.TryInteract(order, pose) == true;
        if (order.Action is not (WorldAction.Station or WorldAction.SellBox))
            return catalog.TryInteract(order, pose);
        var point = catalog.Station(order.Target);
        var stationId = point != null ? Array.FindIndex(stations, station => station == point) + 1 : 0;
        if (order.Action == WorldAction.Station)
            quantity = Sell(player, stationId, pose);
        else if (point != null && GetOpenStation(stationId)?.IsNear(pose) == true)
        {
            quantity = actors.SellBox(player, point);
            if (quantity > 0)
                recordSale();
        }
        return quantity > 0;
    }

    private BackpackScope? UseBackpack(int player, PlayerPose pose)
    {
        if (player == SessionTransport.HostId)
            return null;
        if (!backpacks.TryGetValue(player, out var backpack))
            backpacks[player] = backpack = new Backpack(world.Fields.Count);
        backpack.LastPose = pose;
        return new BackpackScope(world.Inventory, backpack, roots, roots.TargetFor(player, pose));
    }

    private bool IsReady => world.IsLoaded && !world.IsLoading && !world.IsPaused && Game.State?.IsTransitioning == false;

    private PlayerPlot ReadPlot(int player, PlayerPose pose, long now)
    {
        if (!plots.TryGetValue(player, out var plot))
            plots[player] = plot = new PlayerPlot();

        if (plot.Native is { } native && plot.Bed is { } bed)
        {
            var missing = native.FindUnavailable(bed);
            if (missing != 0)
                plot.Bed = bed = bed with { Harvested = (ushort)(bed.Harvested | missing) };

            var distance = plot.Center.DistanceSquared(pose);
            if (bed.Remaining > 0 && distance <= RecenterDistance * RecenterDistance &&
                (distance <= MoveToNextCropDistance * MoveToNextCropDistance || bed.FindNearest(pose) >= 0))
                return plot;
        }

        if (now >= plot.NextSearch)
        {
            plot.NextSearch = now + PlotRefreshMs;
            plot.Center = new BedPosition(pose.X, pose.Y, pose.Z);
            plot.Native = NativePlot.Create(world, pose, singleField: false);
            plot.Bed = plot.Native is { } found ? new SharedBed(nextWorldId(), Scene, found.Positions) : null;
        }
        return plot;
    }

    private SaleStation? FindStation(PlayerPose pose)
    {
        SaleStation? nearest = null;
        var best = float.PositiveInfinity;
        for (var id = 1; id <= stations.Length; id++)
        {
            if (GetOpenStation(id) is not { } station)
                continue;
            var distance = station.Position.DistanceSquared(pose);
            if (distance < best)
            {
                best = distance;
                nearest = station;
            }
        }
        return nearest;
    }

    private SaleStation? GetOpenStation(int id)
    {
        if (id < 1 || id > stations.Length || stations[id - 1] is not { } point || point == null ||
            !point.isActiveAndEnabled || !point.IsUnlocked || point.Zone is { IsUnlocked: false })
            return null;

        var position = point.InteractPosition;
        var site = new BedPosition(position.x, position.y, position.z);
        return site.IsValid ? new SaleStation(id, site) : null;
    }
}
