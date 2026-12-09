extern alias UnityCore;

using HarmonyLib;
using QuadrillionCarrots;
using Unity.Collections;
using UnityEngine;
using UnityCore::UnityEngine;
using Rotation = System.Numerics.Quaternion;
using UnityObject = UnityCore::UnityEngine.Object;

namespace QuadrillionCarrotsCoop;

internal sealed class FarmRoots : IDisposable
{
    internal const float ViewRadius = 32f;
    private const int RetainIdsMs = 3000;
    private readonly WorldService world;
    private readonly IReadOnlyList<CarrotManagerBurst> managers;
    private readonly Func<int> nextId;
    private readonly List<CarrotManagerBurst.CarrotId> nearby = new();
    private readonly Dictionary<RootKey, (int Id, long Expires)> visible = new();
    private readonly Dictionary<int, RootKey> byId = new();
    private readonly Dictionary<int, Transform> pickupTargets = new();
    private readonly Queue<(long Time, RootPickup Pickup)> pickups = new();
    private long sweepAt;

    private readonly record struct RootKey(byte Manager, int PersistentId, IntPtr Instance, BedPosition DroppedAt);

    public FarmRoots(WorldService world, IReadOnlyList<CarrotManagerBurst> managers, Func<int> nextId)
    {
        this.world = world;
        this.managers = managers;
        this.nextId = nextId;
    }

    public Transform? PickupTarget { get; set; }

    public static void Install()
    {
        var overload = new[] { typeof(CarrotLodProfile), typeof(Terrain), typeof(Vector3), typeof(Quaternion), typeof(Vector3),
            typeof(int), typeof(Transform), typeof(CarrotCollectionAnimationSettings), typeof(Vector3) };
        var harmony = new Harmony("quadrillioncarrots.coop.pickups");
        harmony.Patch(AccessTools.Method(typeof(CarrotPickupBatch), nameof(CarrotPickupBatch.Add), overload),
            prefix: new HarmonyMethod(typeof(FarmRoots), nameof(TrackPickup)));
        harmony.Patch(AccessTools.Method(typeof(PlayerCharacter), nameof(PlayerCharacter.TryProcLuck)),
            prefix: new HarmonyMethod(typeof(FarmRoots), nameof(BeforeLuck)),
            postfix: new HarmonyMethod(typeof(FarmRoots), nameof(AfterLuck)));
    }

    private static void BeforeLuck(out float __state) => __state = CoopBehaviour.Active?.HostFarm != null
        ? Game.World.Inventory.Coins.Value : float.NaN;

    private static void AfterLuck(Vector3 __0, float __state)
    {
        if (float.IsFinite(__state) && Game.World.Inventory.Coins.Value > __state)
            CoopBehaviour.Active?.TrackLuck(__0);
    }

    private static void TrackPickup(CarrotPickupBatch __instance, Vector3 __2, Quaternion __3, Vector3 __4, ref Transform __6,
        CarrotCollectionAnimationSettings __7)
    {
        CoopBehaviour.Active?.HostFarm?.Roots.RecordPickup(__instance, __2, __3, __4.x, ref __6, __7);
    }

    private void RecordPickup(CarrotPickupBatch batch, Vector3 start, Quaternion rotation, float scale, ref Transform target,
        CarrotCollectionAnimationSettings animation)
    {
        var manager = 0;
        while (manager < managers.Count && (managers[manager] == null || managers[manager]._pickups?.Pointer != batch.Pointer))
            manager++;
        if (manager == managers.Count)
            return;
        if (PickupTarget != null)
            target = PickupTarget;
        if (target == null || animation == null)
            return;
        var destination = target.position;
        var duration = Mathf.Clamp(Vector3.Distance(start, destination) / Math.Max(animation.Speed, 0.01f),
            animation.MinimumDuration, animation.MaximumDuration);
        var pickup = new RootPickup(new LooseRoot(nextId(), (byte)manager, ToBedPosition(start),
            new Rotation(rotation.x, rotation.y, rotation.z, rotation.w), scale), ToBedPosition(destination), Math.Clamp(duration, 0.2f, 1.5f));
        if (!pickup.IsValid)
            return;
        if (pickups.Count >= 2 * SharedWorldPacket.MaxPickups)
            pickups.Dequeue();
        pickups.Enqueue((Environment.TickCount64, pickup));
    }

    public RootPickup[] CapturePickups(PlayerPose pose, long now)
    {
        while (pickups.TryPeek(out var entry) && now - entry.Time > 650)
            pickups.Dequeue();
        return pickups.Select(item => item.Pickup).Where(pickup => pickup.Root.Position.DistanceSquared(pose) <= ViewRadius * ViewRadius)
            .TakeLast(SharedWorldPacket.MaxPickups).ToArray();
    }

    public Transform TargetFor(int player, PlayerPose pose)
    {
        if (!pickupTargets.TryGetValue(player, out var target))
        {
            target = new GameObject("Co-op backpack position").transform;
            pickupTargets.Add(player, target);
        }
        MovePlayer(player, pose);
        return target;
    }

    public void MovePlayer(int player, PlayerPose pose)
    {
        if (pickupTargets.TryGetValue(player, out var target))
        {
            var rotation = Quaternion.Euler(0, pose.Yaw, 0);
            target.SetPositionAndRotation(new Vector3(pose.X, pose.Y + 1.1f, pose.Z) + rotation * Vector3.forward * 0.45f, rotation);
        }
    }

    public void ForgetPlayer(int player)
    {
        if (pickupTargets.Remove(player, out var target) && target != null)
            UnityObject.Destroy(target.gameObject);
    }

    public void Dispose()
    {
        foreach (var player in pickupTargets.Keys)
            ForgetPlayer(player);
    }

    public LooseRoot[] Capture(PlayerPose pose, long now)
    {
        if (now >= sweepAt)
        {
            sweepAt = now + 1000;
            foreach (var (key, entry) in visible)
            {
                if (entry.Expires < now)
                {
                    visible.Remove(key);
                    byId.Remove(entry.Id);
                }
            }
        }
        var center = new Vector3(pose.X, pose.Y, pose.Z);
        var roots = new List<(RootKey Key, LooseRoot Root)>();
        for (byte index = 0; index < managers.Count; index++)
        {
            var manager = managers[index];
            if (manager == null || !manager._isReady)
                continue;
            foreach (var root in manager._interactableCarrots)
            {
                if (root is { Active: true, IsCollected: false } && (root.Position - center).sqrMagnitude <= ViewRadius * ViewRadius)
                    Add(Key(index, root), root.Position, root.Rotation, root.Scale.x);
            }
            FindSettled(manager, center, ViewRadius);
            foreach (var root in nearby)
                Add(Key(index, root), Position(root), root.Chunk.Rotation[root.Index], root.Chunk.Scale[root.Index]);
        }
        return roots.OrderBy(entry => entry.Root.Position.DistanceSquared(pose)).DistinctBy(entry => entry.Key)
            .Take(SharedWorldPacket.MaxLooseRoots).Select(entry =>
            {
                if (!visible.TryGetValue(entry.Key, out var previous))
                    byId.Add(previous.Id = nextId(), entry.Key);
                visible[entry.Key] = (previous.Id, now + RetainIdsMs);
                return entry.Root with { Id = previous.Id };
            }).ToArray();

        void Add(RootKey key, Vector3 position, Quaternion rotation, float scale)
        {
            var root = new LooseRoot(1, key.Manager, ToBedPosition(position),
                new Rotation(rotation.x, rotation.y, rotation.z, rotation.w), scale);
            if (root.IsValid)
                roots.Add((key, root));
        }
    }

    public RootHealth[] CaptureHealth(WorldQuery query, PlayerPose pose)
    {
        if (query.Pages.Length == 0)
            return Array.Empty<RootHealth>();

        var pages = query.Pages.ToHashSet();
        var center = new Vector3(pose.X, pose.Y, pose.Z);
        var damaged = new List<(RootHealth Root, float Distance)>();
        for (byte manager = 0; manager < managers.Count; manager++)
        {
            var source = managers[manager];
            if (source == null || !source._isReady || !query.Pages.Any(page => page.Manager == manager))
                continue;
            foreach (var chunk in NearbyChunks(source, center, ViewRadius))
            {
                var ids = ReadSlots(chunk.PersistentId);
                var health = ReadSlots(chunk.Health);
                var maxima = ReadSlots(chunk.MaxHealth);
                var positions = ReadSlots(chunk.QueryPositions);
                for (var slot = 0; slot < ids.Length; slot++)
                {
                    var id = ids[slot];
                    if (!(health[slot] > 0f && health[slot] < maxima[slot]) || id < 0 ||
                        !pages.Contains(new RootPageId(manager, id / RootPageId.Bits)))
                        continue;

                    var point = positions[slot];
                    var distance = (new Vector3(point.x, point.y, point.z) - center).sqrMagnitude;
                    var root = new RootHealth(manager, id, health[slot] / maxima[slot]);
                    if (distance <= ViewRadius * ViewRadius && root.IsValid)
                        damaged.Add((root, distance));
                }
            }
        }
        return damaged.OrderBy(entry => entry.Distance).Take(SharedWorldPacket.MaxDamagedRoots).Select(entry => entry.Root).ToArray();
    }

    public bool TryPickup(int id, PlayerPose pose, out int quantity)
    {
        quantity = 0;
        if (!byId.TryGetValue(id, out var key) || ReadHands() is not { } hands)
            return false;
        var manager = managers[key.Manager];
        if (manager == null || !manager._isReady)
            return false;
        var eye = Eye(pose);
        var reach = Reach(hands);
        var before = world.Statistics.CarrotsCollected;

        foreach (var root in manager._interactableCarrots)
        {
            if (root is { Active: true, IsCollected: false } && Key(key.Manager, root) == key && CanReach(hands, eye, root.Position, root.FieldId))
            {
                manager.HarvestCarrot(root, false, hands);
                return Collected(out quantity);
            }
        }
        FindSettled(manager, eye, reach);
        foreach (var root in nearby)
        {
            if (Key(key.Manager, root) == key && CanReach(hands, eye, Position(root), root.Chunk.FieldId[root.Index]))
            {
                manager.RemoveCarrotAt(root.Chunk, root.Index, false, hands);
                return Collected(out quantity);
            }
        }
        return false;

        bool Collected(out int count)
        {
            count = (int)Math.Clamp(world.Statistics.CarrotsCollected - before, 0L, 1L);
            if (count == 0)
                return false;
            visible.Remove(key);
            byId.Remove(id);
            return true;
        }

    }

    private Tool? ReadHands()
    {
        var hands = world.Tools.GetTool(ToolType.Hands);
        return hands != null && hands.IsUnlocked && hands.Stats.CanPickup && world.Inventory.CanCollectCarrots() ? hands : null;
    }

    private bool CanReach(Tool hands, Vector3 eye, Vector3 location, int fieldId)
    {
        var reach = Reach(hands);
        return (location - eye).sqrMagnitude <= reach * reach &&
            !Physics.Linecast(eye, Vector3.MoveTowards(location, eye, 0.15f), (int)hands._castMask, QueryTriggerInteraction.Ignore) &&
            fieldId >= 0 && fieldId < world.Fields.Count && world.Fields[fieldId] is { IsUnlocked: true, IsDemoLocked: false } field &&
            (!field.RequiresCollectionLineOfSight || !CarrotManagerBurst.IsCollectionBlocked(eye, location, fieldId,
                false, world.Fields, new Il2CppSystem.Nullable<Vector3>()));
    }

    private void FindSettled(CarrotManagerBurst manager, Vector3 center, float radius)
    {
        nearby.Clear();
        var radiusSquared = radius * radius;
        // The native tool query can exclude roots by elevation and by the tool's hit shape.
        foreach (var chunk in NearbyChunks(manager, center, radius))
        {
            if (chunk.LooseCount == 0 || chunk._settledSlots == null)
                continue;
            foreach (var index in chunk._settledSlots.Keys)
            {
                Vector3 position = chunk.Matrices[index].GetColumn(3);
                var distanceSquared = (position - center).sqrMagnitude;
                if (distanceSquared <= radiusSquared)
                    nearby.Add(new CarrotManagerBurst.CarrotId(chunk, index, distanceSquared));
            }
        }
    }

    private static IEnumerable<CarrotManagerBurst.Chunk> NearbyChunks(CarrotManagerBurst manager, Vector3 center, float radius)
    {
        var extent = new Vector3(radius, 0, radius);
        var min = manager.WorldToChunk(center - extent);
        var max = manager.WorldToChunk(center + extent);
        for (var x = min.x; x <= max.x; x++)
        {
            for (var z = min.y; z <= max.y; z++)
            {
                if (manager._chunks.TryGetValue(new Vector2Int(x, z), out var chunk) && chunk != null)
                    yield return chunk;
            }
        }
    }

    internal static unsafe ReadOnlySpan<T> ReadSlots<T>(NativeList<T> slots) where T : struct
    {
        // Borrow the native list only for the current main-thread scan.
        var length = slots.Length;
        return length == 0 ? ReadOnlySpan<T>.Empty : new ReadOnlySpan<T>(slots.AsArray().m_Buffer, length);
    }

    private static Vector3 Position(CarrotManagerBurst.CarrotId root) => root.Chunk.Matrices[root.Index].GetColumn(3);

    private static RootKey Key(byte manager, CarrotManagerBurst.DynamicCarrot root) => root.PersistentId >= 0
        ? new RootKey(manager, root.PersistentId, IntPtr.Zero, default) : new RootKey(manager, -1, root.Pointer, default);

    private static RootKey Key(byte manager, CarrotManagerBurst.CarrotId root)
    {
        var persistentId = root.Chunk.PersistentId[root.Index];
        return new RootKey(manager, persistentId, IntPtr.Zero, persistentId >= 0 ? default : ToBedPosition(Position(root)));
    }

    private static BedPosition ToBedPosition(Vector3 position) => new(position.x, position.y, position.z);

    private static Vector3 Eye(PlayerPose pose) => new(pose.X, pose.Y + 1.3f, pose.Z);

    private static float Reach(Tool hands) => Math.Clamp(hands.Stats.Reach + hands.Stats.Radius + 0.5f, 2f, 5f);
}
