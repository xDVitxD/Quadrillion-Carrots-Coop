extern alias UnityCore;

using QuadrillionCarrots;
using UnityCore::UnityEngine;
using UnityCore::UnityEngine.SceneManagement;
using UnityObject = UnityCore::UnityEngine.Object;

namespace QuadrillionCarrotsCoop;

internal sealed class GuestRoots : IDisposable
{
    private const int ScanIntervalMs = 400;
    private const int ViewDistance = 48;
    private const int MotionIntervalMs = 100;
    private const int PullDurationMs = 120;
    private readonly Dictionary<(byte Manager, Vector2Int Coordinate), ChunkState> changedChunks = new();
    private readonly Dictionary<(byte Manager, int Id), PlantedMotion> lifts = new();
    private readonly NativeWorldCatalog catalog;
    private readonly GameObject looseGroup;
    private readonly Dictionary<int, LooseMotion> loose = new();
    private readonly Dictionary<int, PickupMotion> pickups = new();
    private readonly Stack<RootModel> availableModels = new();
    private long scanAt;
    private WorldQuery query;

    public GuestRoots(NativeWorldCatalog catalog, Scene scene)
    {
        this.catalog = catalog;
        query = new WorldQuery(catalog.Id, Array.Empty<RootPageId>());
        looseGroup = new GameObject("Co-op loose carrots");
        SceneManager.MoveGameObjectToScene(looseGroup, scene);
    }

    private sealed class ChunkState
    {
        public ChunkState(IntPtr pointer) => Pointer = pointer;
        public IntPtr Pointer { get; }
        public Dictionary<int, float> Scales { get; } = new();
        public Dictionary<int, float> Health { get; } = new();
    }

    private readonly record struct PlantedMotion(Vector2Int Coordinate, IntPtr Chunk, int Slot, float From, float Target, long Started);
    private sealed record RootModel(MeshFilter Filter, MeshRenderer Renderer);

    private sealed class LooseMotion
    {
        public LooseMotion(RootModel model, LooseRoot target)
        {
            Model = model;
            Target = target;
        }

        public RootModel Model { get; }
        public LooseRoot Target { get; set; }
        public Vector3 From { get; set; }
        public Quaternion FromRotation { get; set; }
        public long UpdatedAt { get; set; }
    }

    private sealed class PickupMotion
    {
        public PickupMotion(RootPickup pickup, long started, RootModel model)
        {
            Pickup = pickup;
            Started = LastSeen = started;
            Model = model;
        }

        public RootPickup Pickup { get; }
        public long Started { get; }
        public long LastSeen { get; set; }
        public RootModel? Model { get; set; }
    }

    public WorldQuery ReadQuery(PlayerPose pose, long now)
    {
        if (now < scanAt)
            return query;
        scanAt = now + ScanIntervalMs;
        var nearby = new List<(byte Manager, CarrotManagerBurst.Chunk Chunk, float Distance)>();
        for (byte index = 0; index < catalog.Managers.Count; index++)
        {
            var manager = catalog.Managers[index];
            if (manager == null || !manager._isReady)
                continue;
            foreach (var entry in manager._chunks)
            {
                var chunk = entry.Value;
                if (chunk == null)
                    continue;
                var center = chunk.Bounds.center;
                var x = center.x - pose.X;
                var z = center.z - pose.Z;
                var distance = x * x + z * z;
                if (distance <= ViewDistance * ViewDistance)
                    nearby.Add((index, chunk, distance));
            }
        }

        var pages = new HashSet<RootPageId>();
        foreach (var (manager, chunk, _) in nearby.OrderBy(entry => entry.Distance))
        {
            foreach (var id in FarmRoots.ReadSlots(chunk.PersistentId))
            {
                if (id >= 0)
                    pages.Add(new RootPageId(manager, id / RootPageId.Bits));
                if (pages.Count == SharedWorldPacket.MaxPages)
                    break;
            }
            if (pages.Count == SharedWorldPacket.MaxPages)
                break;
        }
        query = new WorldQuery(catalog.Id, pages.ToArray());
        return query;
    }

    public void Apply(WorldProjection projection)
    {
        var now = Environment.TickCount64;
        var pages = new Dictionary<RootPageId, ulong[]>(projection.Pages.Length);
        var managersWithPages = 0;
        foreach (var page in projection.Pages)
        {
            pages.Add(page.Id, page.Words);
            managersWithPages |= 1 << page.Id.Manager;
        }
        var damage = projection.RootHealth is { Length: > 0 } damagedRoots ? damagedRoots
            .GroupBy(root => new RootPageId(root.Manager, root.Id / RootPageId.Bits))
            .ToDictionary(page => page.Key, page => page.ToDictionary(root => root.Id, root => root.Fraction)) : null;
        for (byte index = 0; index < catalog.Managers.Count; index++)
        {
            if ((managersWithPages & (1 << index)) == 0)
                continue;
            var manager = catalog.Managers[index];
            if (manager == null || !manager._isReady)
                continue;
            foreach (var entry in manager._chunks)
            {
                var chunk = entry.Value;
                if (chunk != null)
                    ApplyChunk(index, chunk, pages, damage, now);
            }
        }
        foreach (var (key, entry) in changedChunks)
        {
            var manager = catalog.Managers[key.Manager];
            if (manager == null || !manager._isReady || !manager._chunks.TryGetValue(key.Coordinate, out var chunk) ||
                chunk == null || chunk.Pointer != entry.Pointer)
                changedChunks.Remove(key);
        }
        ApplyLoose(projection.LooseRoots ?? Array.Empty<LooseRoot>(), now);
    }

    private void ApplyLoose(LooseRoot[] roots, long now)
    {
        var ids = roots.Select(root => root.Id).ToHashSet();
        foreach (var (id, motion) in loose)
        {
            if (ids.Contains(id))
                continue;
            Release(motion.Model);
            loose.Remove(id);
        }

        foreach (var root in roots)
        {
            if (!loose.TryGetValue(root.Id, out var motion))
            {
                if (CreateModel(root) is { } model)
                    loose.Add(root.Id, new LooseMotion(model, root));
                continue;
            }
            if (motion.Target == root)
                continue;
            var transform = motion.Model.Filter.transform;
            motion.From = transform.position;
            motion.FromRotation = transform.rotation;
            motion.Target = root;
            motion.UpdatedAt = now;
            transform.localScale = Vector3.one * root.Scale;
        }
    }

    public void ApplyPickups(RootPickup[] events, long now)
    {
        foreach (var pickup in events)
        {
            var id = pickup.Root.Id;
            if (pickups.TryGetValue(id, out var motion))
                motion.LastSeen = now;
            else if (CreateModel(pickup.Root) is { } model)
                pickups.Add(id, new PickupMotion(pickup, now, model));
        }
    }

    public void Animate(long now)
    {
        foreach (var (key, lift) in lifts)
        {
            var manager = catalog.Managers[key.Manager];
            if (manager == null || !manager._isReady || !manager._chunks.TryGetValue(lift.Coordinate, out var chunk) ||
                chunk == null || chunk.Pointer != lift.Chunk || lift.Slot >= chunk.PersistentId.Length || chunk.PersistentId[lift.Slot] != key.Id)
            {
                lifts.Remove(key);
                continue;
            }

            var elapsed = now - lift.Started;
            if (elapsed >= PullDurationMs)
            {
                SetHealth(chunk, lift.Slot, lift.Target);
                lifts.Remove(key);
            }
            else
                SetHealth(chunk, lift.Slot, Mathf.Lerp(lift.From, lift.Target, elapsed / (float)PullDurationMs));
        }
        foreach (var motion in loose.Values)
        {
            if (motion.UpdatedAt == 0)
                continue;
            var blend = Math.Clamp((now - motion.UpdatedAt) / (float)MotionIntervalMs, 0f, 1f);
            motion.Model.Filter.transform.SetPositionAndRotation(Vector3.Lerp(motion.From, Position(motion.Target), blend),
                Quaternion.Slerp(motion.FromRotation, Rotation(motion.Target), blend));
            if (blend == 1f)
                motion.UpdatedAt = 0;
        }
        foreach (var (id, motion) in pickups)
        {
            if (motion.Model is not { } model)
            {
                if (now - motion.LastSeen > 1500)
                    pickups.Remove(id);
                continue;
            }
            var pickup = motion.Pickup;
            var fraction = Math.Clamp((now - motion.Started) / (1000f * pickup.Duration), 0f, 1f);
            if (fraction >= 1f)
            {
                Release(model);
                motion.Model = null;
                continue;
            }
            var end = new Vector3(pickup.Destination.X, pickup.Destination.Y, pickup.Destination.Z);
            var position = Vector3.Lerp(Position(pickup.Root), end, fraction);
            position.y += 0.65f * Mathf.Sin(fraction * Mathf.PI);
            model.Filter.transform.SetPositionAndRotation(position, Rotation(pickup.Root) * Quaternion.Euler(0, 180f * fraction, 0));
            model.Filter.transform.localScale = Vector3.one * (pickup.Root.Scale * (1f - 0.85f * fraction));
        }
    }

    private RootModel? CreateModel(LooseRoot root)
    {
        var manager = root.Manager < catalog.Managers.Count ? catalog.Managers[root.Manager] : null;
        if (manager == null || manager.RenderProfile?.LevelsOfDetail is not { Length: > 0 } levels)
            return null;
        if (!availableModels.TryPop(out var model))
        {
            var node = new GameObject("Carrot");
            node.transform.SetParent(looseGroup.transform, false);
            model = new RootModel(node.AddComponent<MeshFilter>(), node.AddComponent<MeshRenderer>());
        }
        var level = levels[0];
        model.Filter.sharedMesh = level.Mesh;
        model.Renderer.sharedMaterial = level.Material;
        model.Filter.transform.SetPositionAndRotation(Position(root), Rotation(root));
        model.Filter.transform.localScale = Vector3.one * root.Scale;
        model.Renderer.enabled = true;
        return model;
    }

    private void Release(RootModel model)
    {
        model.Renderer.enabled = false;
        availableModels.Push(model);
    }

    public int LooseIdAt(Vector3 point)
    {
        foreach (var (id, motion) in loose)
        {
            if (motion.Model.Filter.transform.position == point)
                return id;
        }
        return 0;
    }

    public bool TryRaycastLoose(Ray ray, float maxDistance, out Vector3 position, out float distance)
    {
        position = default;
        distance = maxDistance;
        var found = false;
        foreach (var motion in loose.Values)
        {
            var center = motion.Model.Filter.transform.position;
            var alongRay = Vector3.Dot(center - ray.origin, ray.direction);
            var radius = Math.Clamp(motion.Target.Scale * 0.25f, 0.12f, 0.6f);
            if (alongRay <= 0 || alongRay >= distance || (ray.GetPoint(alongRay) - center).sqrMagnitude > radius * radius)
                continue;
            position = center;
            distance = alongRay;
            found = true;
        }
        return found;
    }

    public void Dispose()
    {
        foreach (var (key, entry) in changedChunks)
        {
            var manager = catalog.Managers[key.Manager];
            if (manager == null || !manager._isReady || !manager._chunks.TryGetValue(key.Coordinate, out var chunk) ||
                chunk == null || chunk.Pointer != entry.Pointer)
                continue;
            var ids = FarmRoots.ReadSlots(chunk.PersistentId);
            for (var slot = 0; slot < ids.Length; slot++)
            {
                if (entry.Health.TryGetValue(ids[slot], out var health))
                    SetHealth(chunk, slot, health);
                if (entry.Scales.TryGetValue(ids[slot], out var scale))
                    SetScale(chunk, slot, scale);
            }
        }
        if (looseGroup != null)
            UnityObject.Destroy(looseGroup);
    }

    private static Vector3 Position(LooseRoot root) => new(root.Position.X, root.Position.Y, root.Position.Z);
    private static Quaternion Rotation(LooseRoot root) => new(root.Rotation.X, root.Rotation.Y, root.Rotation.Z, root.Rotation.W);

    private void ApplyChunk(byte manager, CarrotManagerBurst.Chunk chunk, Dictionary<RootPageId, ulong[]> pages,
        Dictionary<RootPageId, Dictionary<int, float>>? damage, long now)
    {
        var key = (manager, chunk.Coordinate);
        if (!changedChunks.TryGetValue(key, out var state) || state.Pointer != chunk.Pointer)
            state = null;
        var ids = FarmRoots.ReadSlots(chunk.PersistentId);
        var previousPage = -1;
        ulong[]? words = null;
        Dictionary<int, float>? pageDamage = null;
        for (var slot = 0; slot < ids.Length; slot++)
        {
            var id = ids[slot];
            if (id < 0)
                continue;
            var page = id / RootPageId.Bits;
            if (page != previousPage)
            {
                var pageId = new RootPageId(manager, page);
                pages.TryGetValue(pageId, out words);
                pageDamage = damage?.GetValueOrDefault(pageId);
                previousPage = page;
            }
            if (words == null)
                continue;
            var bit = id % RootPageId.Bits;
            var removed = words.Length != 0 && (words[bit / 64] & (1UL << (bit % 64))) != 0;
            if (removed)
            {
                if (state == null)
                    changedChunks[key] = state = new ChunkState(chunk.Pointer);
                if (!state.Scales.ContainsKey(id))
                {
                    state.Scales.Add(id, chunk.Scale[slot]);
                    SetScale(chunk, slot, 0);
                }
            }
            else if (state != null && state.Scales.Remove(id, out var scale))
                SetScale(chunk, slot, scale);

            if (!removed && pageDamage?.TryGetValue(id, out var fraction) == true)
            {
                var health = chunk.Health[slot];
                var maximum = chunk.MaxHealth[slot];
                if (health > 0f && maximum > 0f)
                {
                    if (state == null)
                        changedChunks[key] = state = new ChunkState(chunk.Pointer);
                    state.Health.TryAdd(id, health);
                    var target = fraction * maximum;
                    if (health != target && (!lifts.TryGetValue((manager, id), out var lift) ||
                        lift.Target != target || lift.Chunk != chunk.Pointer || lift.Slot != slot))
                        lifts[(manager, id)] = new PlantedMotion(key.Coordinate, chunk.Pointer, slot, health, target, now);
                }
            }
            else if (state is { Health.Count: > 0 } && state.Health.Remove(id, out var original))
            {
                lifts.Remove((manager, id));
                SetHealth(chunk, slot, original);
            }
        }
        if (state is { Scales.Count: 0, Health.Count: 0 })
            changedChunks.Remove(key);
    }

    private static void SetHealth(CarrotManagerBurst.Chunk chunk, int slot, float value)
    {
        var health = chunk.Health;
        if (health[slot] == value)
            return;
        // The native matrix update derives the planted carrot's lift from its remaining health.
        health[slot] = value;
        chunk.UpdateMatrix(slot);
        chunk.Owner.UpdateCachedRenderMatrix(chunk, slot);
    }

    private static void SetScale(CarrotManagerBurst.Chunk chunk, int slot, float value)
    {
        var scales = chunk.Scale;
        scales[slot] = value;
        chunk.UpdateMatrix(slot);
        chunk.RenderCacheDirty = true;
    }
}
