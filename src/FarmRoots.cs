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
    internal const float ViewRadius = 64f;
    private const int RetainIdsMs = 3000;
    private readonly WorldService world;
    private readonly IReadOnlyList<CarrotManagerBurst> managers;
    private readonly Func<int> nextId;
    private readonly List<CarrotManagerBurst.CarrotId> nearby = new();
    private readonly Dictionary<RootKey, (int Id, long Expires)> visible = new();
    private readonly Dictionary<int, RootKey> byId = new();
    private readonly Dictionary<int, Transform> pickupTargets = new();
    private readonly Queue<(long Time, RootPickup Pickup)> pickups = new();
    private const int MaxPendingDeltas = 8;
    private const int DeltaRetryMs = 220;
    private const int ImmediateResendLimit = 64;
    private readonly List<LooseRoot> scratchUpserts = new();
    private readonly List<int> scratchRemovals = new();
    private readonly HashSet<RootPageId> scratchHealthPages = new();
    private readonly List<(RootHealth Root, float Distance)> scratchDamaged = new();
    private long sweepAt;
    private long globalLooseAt;
    private readonly Dictionary<int, LooseRoot> globalLoose = new();
    private readonly HashSet<int> dynamicLooseIds = new();
    private readonly Dictionary<int, GuestLooseState> guestLooseStates = new();
    private readonly Dictionary<int, (long Expires, RootHealth[] Health)> healthCache = new();

    private sealed record PendingDelta(int Revision, int BaseRevision, bool FullReset, LooseRoot[] Upserts, int[] Removals);
    private sealed class GuestLooseState
    {
        public Dictionary<int, LooseRoot> Acked { get; } = new();
        public Queue<PendingDelta> Pending { get; } = new();
        public int AckedRevision { get; set; }
        public int NextRevision { get; set; } = 1;
        public long WaitAckUntil { get; set; }
        public LooseRootDelta? LastSent { get; set; }
        public bool NeedsFullReset { get; set; } = true;
    }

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
        healthCache.Remove(player);
        guestLooseStates.Remove(player);
        if (pickupTargets.Remove(player, out var target) && target != null)
            UnityObject.Destroy(target.gameObject);
    }

    public void ResetGuestDelta(int player) => guestLooseStates.Remove(player);

    public void InvalidateHealthCache() => healthCache.Clear();

    public void AcknowledgeDelta(int player, int ackedRevision)
    {
        if (ackedRevision <= 0 || !guestLooseStates.TryGetValue(player, out var state))
            return;
        if (ackedRevision <= state.AckedRevision)
            return;
        PendingDelta? matched = null;
        while (state.Pending.TryPeek(out var peeked))
        {
            if (peeked.Revision > ackedRevision)
                break;
            var entry = state.Pending.Dequeue();
            if (entry.Revision == ackedRevision)
            {
                matched = entry;
                break;
            }
        }
        if (matched == null)
        {
            // Client ACKed a revision evicted during a long stall — re-sync cleanly.
            state.Acked.Clear();
            state.Pending.Clear();
            state.LastSent = null;
            state.AckedRevision = 0;
            state.WaitAckUntil = 0;
            state.NeedsFullReset = true;
            return;
        }
        if (matched.FullReset)
            state.Acked.Clear();
        foreach (var id in matched.Removals)
            state.Acked.Remove(id);
        foreach (var item in matched.Upserts)
            state.Acked[item.Id] = item;
        state.AckedRevision = matched.Revision;
        state.LastSent = null;
        state.WaitAckUntil = 0;
        state.NeedsFullReset = false;
    }

    public void Dispose()
    {
        foreach (var player in pickupTargets.Keys)
            ForgetPlayer(player);
    }

    private void RefreshGlobalLoose(long now)
    {
        if (now < globalLooseAt)
            return;
        globalLooseAt = now + 120;
        globalLoose.Clear();
        dynamicLooseIds.Clear();
        for (byte index = 0; index < managers.Count; index++)
        {
            var manager = managers[index];
            if (manager == null || !manager._isReady)
                continue;
            foreach (var root in manager._interactableCarrots)
            {
                if (root is not { Active: true, IsCollected: false })
                    continue;
                var key = Key(index, root);
                var pos = root.Position;
                var item = new LooseRoot(1, index, ToBedPosition(pos),
                    NormalizeRotation(root.Rotation), Math.Clamp(root.Scale.x, 0.05f, 16f));
                if (!item.IsValid)
                    continue;
                var id = GetOrCreateId(key, now);
                globalLoose[id] = item with { Id = id };
                dynamicLooseIds.Add(id);
            }
            foreach (var entry in manager._chunks)
            {
                var chunk = entry.Value;
                if (chunk == null || chunk.LooseCount == 0 || chunk._settledSlots == null)
                    continue;
                var persistentIds = ReadSlots(chunk.PersistentId);
                var matrices = ReadSlots(chunk.Matrices);
                var rotations = ReadSlots(chunk.Rotation);
                var scales = ReadSlots(chunk.Scale);
                foreach (var slot in chunk._settledSlots.Keys)
                {
                    if (slot < 0 || slot >= persistentIds.Length)
                        continue;
                    Vector3 pos = matrices[slot].GetColumn(3);
                    var persistentId = persistentIds[slot];
                    var key = new RootKey(index, persistentId, IntPtr.Zero, persistentId >= 0 ? default : ToBedPosition(pos));
                    var item = new LooseRoot(1, index, ToBedPosition(pos),
                        NormalizeRotation(rotations[slot]), Math.Clamp(scales[slot], 0.05f, 16f));
                    if (!item.IsValid)
                        continue;
                    var id = GetOrCreateId(key, now);
                    globalLoose.TryAdd(id, item with { Id = id });
                }
            }
        }
        if (now >= sweepAt)
        {
            sweepAt = now + 2000;
            foreach (var (key, entry) in visible)
            {
                if (entry.Expires < now)
                {
                    visible.Remove(key);
                    byId.Remove(entry.Id);
                }
            }
        }
    }

    private int GetOrCreateId(RootKey key, long now)
    {
        if (!visible.TryGetValue(key, out var previous))
            byId.Add(previous.Id = nextId(), key);
        visible[key] = (previous.Id, now + RetainIdsMs);
        return previous.Id;
    }

    public LooseRoot[] Capture(PlayerPose pose, long now)
    {
        RefreshGlobalLoose(now);
        var radiusSquared = ViewRadius * ViewRadius;
        return globalLoose.Values.Where(root => root.Position.DistanceSquared(pose) <= radiusSquared)
            .OrderBy(root => root.Position.DistanceSquared(pose))
            .Take(SharedWorldPacket.MaxLooseRoots).ToArray();
    }

    public LooseRootDelta CaptureDelta(int player, PlayerPose pose, long now, bool reliableAck = true)
    {
        RefreshGlobalLoose(now);
        if (!guestLooseStates.TryGetValue(player, out var state))
            guestLooseStates[player] = state = new GuestLooseState();

        if (reliableAck && state.WaitAckUntil > now)
        {
            if (state.LastSent is { } pending && pending.Upserts.Length + pending.Removals.Length <= ImmediateResendLimit)
                return pending;
            return new LooseRootDelta(false, Array.Empty<LooseRoot>(), Array.Empty<int>(), state.AckedRevision, state.AckedRevision);
        }

        var isFullReset = state.NeedsFullReset;
        var acked = state.Acked;
        scratchUpserts.Clear();
        scratchRemovals.Clear();

        foreach (var (id, current) in globalLoose)
        {
            if (isFullReset || !acked.TryGetValue(id, out var prev) || HasMoved(prev, current, dynamicLooseIds.Contains(id)))
                scratchUpserts.Add(current);
        }
        if (scratchUpserts.Count > SharedWorldPacket.MaxLooseDeltaUpserts)
        {
            scratchUpserts.Sort((a, b) => a.Position.DistanceSquared(pose).CompareTo(b.Position.DistanceSquared(pose)));
            scratchUpserts.RemoveRange(SharedWorldPacket.MaxLooseDeltaUpserts, scratchUpserts.Count - SharedWorldPacket.MaxLooseDeltaUpserts);
        }

        if (!isFullReset)
        {
            foreach (var id in acked.Keys)
            {
                if (!globalLoose.ContainsKey(id))
                {
                    scratchRemovals.Add(id);
                    if (scratchRemovals.Count >= SharedWorldPacket.MaxLooseDeltaRemovals)
                        break;
                }
            }
        }

        if (!isFullReset && scratchUpserts.Count == 0 && scratchRemovals.Count == 0)
            return new LooseRootDelta(false, Array.Empty<LooseRoot>(), Array.Empty<int>(), state.AckedRevision, state.AckedRevision);

        var upsertArray = scratchUpserts.Count == 0 ? Array.Empty<LooseRoot>() : scratchUpserts.ToArray();
        var removalArray = scratchRemovals.Count == 0 ? Array.Empty<int>() : scratchRemovals.ToArray();
        var revision = state.NextRevision++;
        if (state.NextRevision <= 0)
            state.NextRevision = 1;
        var baseRevision = isFullReset ? 0 : state.AckedRevision;

        var delta = new LooseRootDelta(isFullReset, upsertArray, removalArray, revision, baseRevision);
        if (reliableAck)
        {
            while (state.Pending.Count >= MaxPendingDeltas)
                state.Pending.Dequeue();
            state.Pending.Enqueue(new PendingDelta(revision, baseRevision, isFullReset, upsertArray, removalArray));
            state.LastSent = delta;
            state.WaitAckUntil = now + DeltaRetryMs;
        }
        else
        {
            if (isFullReset)
                acked.Clear();
            foreach (var id in removalArray)
                acked.Remove(id);
            foreach (var item in upsertArray)
                acked[item.Id] = item;
            state.AckedRevision = revision;
            state.NeedsFullReset = false;
        }
        return delta;
    }

    private static bool HasMoved(LooseRoot a, LooseRoot b, bool isDynamic)
    {
        var dx = a.Position.X - b.Position.X;
        var dy = a.Position.Y - b.Position.Y;
        var dz = a.Position.Z - b.Position.Z;
        var threshold = isDynamic ? 0.04f : 0.0025f;
        if (dx * dx + dy * dy + dz * dz > threshold || Math.Abs(a.Scale - b.Scale) > 0.02f)
            return true;
        if (!isDynamic)
        {
            var dot = Math.Abs(a.Rotation.X * b.Rotation.X + a.Rotation.Y * b.Rotation.Y +
                a.Rotation.Z * b.Rotation.Z + a.Rotation.W * b.Rotation.W);
            if (dot < 0.985f)
                return true;
        }
        return false;
    }

    public RootHealth[] CaptureHealth(int player, WorldQuery query, PlayerPose pose, long now)
    {
        if (query.Pages.Length == 0)
            return Array.Empty<RootHealth>();
        if (healthCache.TryGetValue(player, out var cached) && now < cached.Expires)
            return cached.Health;

        scratchHealthPages.Clear();
        var activeManagers = 0;
        for (var i = 0; i < query.Pages.Length; i++)
        {
            var page = query.Pages[i];
            scratchHealthPages.Add(page);
            activeManagers |= 1 << page.Manager;
        }
        var center = new Vector3(pose.X, pose.Y, pose.Z);
        var radiusSquared = ViewRadius * ViewRadius;
        scratchDamaged.Clear();
        for (byte manager = 0; manager < managers.Count; manager++)
        {
            if ((activeManagers & (1 << manager)) == 0)
                continue;
            var source = managers[manager];
            if (source == null || !source._isReady)
                continue;
            foreach (var chunk in NearbyChunks(source, center, ViewRadius))
            {
                var ids = ReadSlots(chunk.PersistentId);
                var health = ReadSlots(chunk.Health);
                var maxima = ReadSlots(chunk.MaxHealth);
                var positions = ReadSlots(chunk.QueryPositions);
                for (var slot = 0; slot < ids.Length; slot++)
                {
                    var hp = health[slot];
                    var maxHp = maxima[slot];
                    if (hp <= 0f || hp >= maxHp)
                        continue;
                    var id = ids[slot];
                    if (id < 0 || !scratchHealthPages.Contains(new RootPageId(manager, id / RootPageId.Bits)))
                        continue;

                    var point = positions[slot];
                    var dx = point.x - center.x;
                    var dy = point.y - center.y;
                    var dz = point.z - center.z;
                    var distance = dx * dx + dy * dy + dz * dz;
                    if (distance > radiusSquared)
                        continue;
                    var root = new RootHealth(manager, id, hp / maxHp);
                    if (root.IsValid)
                        scratchDamaged.Add((root, distance));
                }
            }
        }
        RootHealth[] result;
        if (scratchDamaged.Count == 0)
            result = Array.Empty<RootHealth>();
        else
        {
            if (scratchDamaged.Count > SharedWorldPacket.MaxDamagedRoots)
                scratchDamaged.Sort((a, b) => a.Distance.CompareTo(b.Distance));
            var take = Math.Min(scratchDamaged.Count, SharedWorldPacket.MaxDamagedRoots);
            result = new RootHealth[take];
            for (var i = 0; i < take; i++)
                result[i] = scratchDamaged[i].Root;
        }
        healthCache[player] = (now + 250, result);
        return result;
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
            globalLoose.Remove(id);
            globalLooseAt = 0;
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

    private static Rotation NormalizeRotation(Quaternion rot)
    {
        var q = new Rotation(rot.x, rot.y, rot.z, rot.w);
        var lenSq = q.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq < 1e-4f)
            return Rotation.Identity;
        return lenSq is >= 0.99f and <= 1.01f ? q : Rotation.Normalize(q);
    }

    private static Vector3 Eye(PlayerPose pose) => new(pose.X, pose.Y + 1.3f, pose.Z);

    private static float Reach(Tool hands) => Math.Clamp(hands.Stats.Reach + hands.Stats.Radius + 0.5f, 2f, 5f);
}
