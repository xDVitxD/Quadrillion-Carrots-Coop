extern alias UnityCore;

using QuadrillionCarrots;
using UnityCore::UnityEngine;
using UnityCore::UnityEngine.SceneManagement;
using UnityObject = UnityCore::UnityEngine.Object;

namespace QuadrillionCarrotsCoop;

internal sealed class GuestRoots : IDisposable
{
    private const int ScanIntervalMs = 500;
    private const int ViewDistance = 256;
    private const int MotionIntervalMs = 100;
    private const int PullDurationMs = 120;
    private const int PoolPrewarmTarget = 192;
    private const int PoolPrewarmPerFrame = 8;
    private const int MaxBlastAnimatedPerExplosion = 96;

    private readonly Dictionary<(byte Manager, Vector2Int Coordinate), ChunkState> changedChunks = new();
    private readonly Dictionary<RootPageId, ulong[]> appliedPages = new();
    private readonly Dictionary<RootPageId, Dictionary<int, float>> appliedDamage = new();
    private readonly Dictionary<(byte Manager, IntPtr Pointer), HashSet<RootPageId>> chunkPages = new();
    private readonly Dictionary<(byte Manager, int Id), PlantedMotion> lifts = new();
    private readonly NativeWorldCatalog catalog;
    private readonly GameObject looseGroup;
    private readonly Transform looseGroupTransform;
    private readonly Dictionary<int, LooseMotion> loose = new();
    private readonly HashSet<int> activeLoose = new();
    private readonly List<int> finishedLoose = new();
    private readonly Dictionary<int, PickupMotion> pickups = new();
    private readonly Stack<RootModel> availableModels = new();
    private readonly (Mesh? Mesh, Material? Material)[] managerVisuals;

    // Reusable scratch collections to avoid GC spikes every 100ms.
    private readonly Dictionary<RootPageId, ulong[]> scratchPages = new();
    private readonly HashSet<RootPageId> scratchDirtyPages = new();
    private readonly List<(byte Manager, CarrotManagerBurst.Chunk Chunk, float Distance)> scratchNearby = new();
    private readonly HashSet<RootPageId> scratchQueryPages = new();
    private readonly HashSet<(byte Manager, IntPtr Pointer)> scratchActiveChunks = new();
    private readonly List<(byte Manager, IntPtr Pointer)> scratchStaleChunks = new();
    private readonly List<(byte Manager, Vector2Int Coordinate)> scratchStaleChanged = new();
    private readonly List<(byte Manager, int Id)> scratchFinishedLifts = new();
    private readonly List<int> scratchFinishedPickups = new();

    private long scanAt;
    private WorldQuery query;
    private int totalCreatedModels;
    public int AppliedLooseRevision { get; private set; }

    public GuestRoots(NativeWorldCatalog catalog, Scene scene)
    {
        this.catalog = catalog;
        query = new WorldQuery(catalog.Id, Array.Empty<RootPageId>());
        looseGroup = new GameObject("Co-op loose carrots");
        looseGroupTransform = looseGroup.transform;
        SceneManager.MoveGameObjectToScene(looseGroup, scene);
        managerVisuals = new (Mesh?, Material?)[catalog.Managers.Count];
    }

    private sealed class ChunkState
    {
        public ChunkState(IntPtr pointer) => Pointer = pointer;
        public IntPtr Pointer { get; }
        public Dictionary<int, float> Scales { get; } = new();
        public Dictionary<int, float> Health { get; } = new();
    }

    private readonly record struct PlantedMotion(Vector2Int Coordinate, IntPtr Chunk, int Slot, float From, float Target, long Started);

    private sealed class RootModel
    {
        public RootModel(Transform transform, MeshFilter filter, MeshRenderer renderer)
        {
            Transform = transform;
            Filter = filter;
            Renderer = renderer;
        }

        public Transform Transform { get; }
        public MeshFilter Filter { get; }
        public MeshRenderer Renderer { get; }
        public byte LastManager { get; set; } = byte.MaxValue;
    }

    private sealed class LooseMotion
    {
        public LooseMotion(RootModel model, LooseRoot target, Vector3 pos)
        {
            Model = model;
            Target = target;
            CurrentPos = pos;
        }

        public RootModel Model { get; }
        public LooseRoot Target { get; set; }
        public Vector3 CurrentPos { get; set; }
        public Vector3 From { get; set; }
        public Quaternion FromRotation { get; set; }
        public long UpdatedAt { get; set; }
        public Vector3 BlastVelocity { get; set; }
        public float BlastUntil { get; set; }
        public float BlastFloorY { get; set; }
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
        scratchNearby.Clear();
        var maxDistSq = (float)ViewDistance * ViewDistance;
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
                if (distance <= maxDistSq)
                    scratchNearby.Add((index, chunk, distance));
            }
        }

        scratchNearby.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        scratchQueryPages.Clear();
        for (var i = 0; i < scratchNearby.Count && scratchQueryPages.Count < SharedWorldPacket.MaxPages; i++)
        {
            var (manager, chunk, _) = scratchNearby[i];
            var ids = FarmRoots.ReadSlots(chunk.PersistentId);
            for (var s = 0; s < ids.Length; s++)
            {
                var id = ids[s];
                if (id >= 0)
                    scratchQueryPages.Add(new RootPageId(manager, id / RootPageId.Bits));
                if (scratchQueryPages.Count == SharedWorldPacket.MaxPages)
                    break;
            }
        }
        var pageArr = scratchQueryPages.Count == 0 ? Array.Empty<RootPageId>() : scratchQueryPages.ToArray();
        query = new WorldQuery(catalog.Id, pageArr);
        return query;
    }

    public void Apply(WorldProjection projection)
    {
        var now = Environment.TickCount64;
        scratchPages.Clear();
        var managersWithPages = 0;
        foreach (var page in projection.Pages)
        {
            scratchPages[page.Id] = page.Words;
            managersWithPages |= 1 << page.Id.Manager;
        }

        Dictionary<RootPageId, Dictionary<int, float>>? damage = null;
        if (projection.RootHealth is { Length: > 0 } damagedRoots)
        {
            damage = new Dictionary<RootPageId, Dictionary<int, float>>();
            for (var i = 0; i < damagedRoots.Length; i++)
            {
                var root = damagedRoots[i];
                var pageId = new RootPageId(root.Manager, root.Id / RootPageId.Bits);
                if (!damage.TryGetValue(pageId, out var map))
                    damage[pageId] = map = new Dictionary<int, float>();
                map[root.Id] = root.Fraction;
            }
        }

        scratchDirtyPages.Clear();
        foreach (var (pageId, words) in scratchPages)
        {
            var wordsChanged = !appliedPages.TryGetValue(pageId, out var prevWords) || !WordsEqual(prevWords, words);
            Dictionary<int, float>? curDmg = null;
            damage?.TryGetValue(pageId, out curDmg);
            appliedDamage.TryGetValue(pageId, out var prevDmg);
            var dmgChanged = !DamageEqual(prevDmg, curDmg);
            if (wordsChanged || dmgChanged)
            {
                scratchDirtyPages.Add(pageId);
                appliedPages[pageId] = words;
                if (curDmg != null)
                    appliedDamage[pageId] = curDmg;
                else
                    appliedDamage.Remove(pageId);
            }
        }

        scratchActiveChunks.Clear();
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
                if (chunk == null)
                    continue;
                var ptrKey = (index, chunk.Pointer);
                scratchActiveChunks.Add(ptrKey);
                if (chunkPages.TryGetValue(ptrKey, out var knownPages))
                {
                    if (scratchDirtyPages.Count == 0 || !knownPages.Overlaps(scratchDirtyPages))
                        continue;
                }
                else
                {
                    chunkPages[ptrKey] = knownPages = new HashSet<RootPageId>();
                }
                ApplyChunk(index, chunk, scratchPages, damage, knownPages, now);
            }
        }

        if (chunkPages.Count > scratchActiveChunks.Count)
        {
            scratchStaleChunks.Clear();
            foreach (var ptrKey in chunkPages.Keys)
            {
                if (!scratchActiveChunks.Contains(ptrKey))
                    scratchStaleChunks.Add(ptrKey);
            }
            for (var i = 0; i < scratchStaleChunks.Count; i++)
                chunkPages.Remove(scratchStaleChunks[i]);
        }

        if (changedChunks.Count > 0)
        {
            scratchStaleChanged.Clear();
            foreach (var (key, entry) in changedChunks)
            {
                var manager = catalog.Managers[key.Manager];
                if (manager == null || !manager._isReady || !manager._chunks.TryGetValue(key.Coordinate, out var chunk) ||
                    chunk == null || chunk.Pointer != entry.Pointer)
                    scratchStaleChanged.Add(key);
            }
            for (var i = 0; i < scratchStaleChanged.Count; i++)
                changedChunks.Remove(scratchStaleChanged[i]);
        }

        if (projection.LooseRoots is { Length: > 0 } legacyLoose)
            ApplyLoose(legacyLoose, now);
    }

    public void ApplyDelta(LooseRootDelta? delta, long now, bool reliableAck = true)
    {
        if (delta == null)
            return;
        if (reliableAck && delta.Revision > 0)
        {
            if (!delta.FullReset && delta.BaseRevision != AppliedLooseRevision)
                return;
        }
        if (delta.FullReset)
        {
            foreach (var motion in loose.Values)
                Release(motion.Model);
            loose.Clear();
            activeLoose.Clear();
        }
        for (var i = 0; i < delta.Removals.Length; i++)
        {
            var id = delta.Removals[i];
            if (loose.Remove(id, out var motion))
            {
                activeLoose.Remove(id);
                Release(motion.Model);
            }
        }
        var allCreated = true;
        for (var i = 0; i < delta.Upserts.Length; i++)
        {
            var root = delta.Upserts[i];
            if (!loose.TryGetValue(root.Id, out var motion))
            {
                var pos = Position(root);
                if (CreateModel(root, pos) is { } model)
                    loose.Add(root.Id, new LooseMotion(model, root, pos));
                else
                    allCreated = false;
                continue;
            }
            var targetPos = Position(root);
            if (motion.Target == root && motion.BlastUntil <= 0f &&
                (motion.CurrentPos - targetPos).sqrMagnitude < 0.0004f)
                continue;
            var prevScale = motion.Target.Scale;
            var transform = motion.Model.Transform;
            motion.From = motion.CurrentPos;
            motion.FromRotation = transform.rotation;
            motion.Target = root;
            motion.UpdatedAt = now;
            motion.BlastUntil = 0f;
            if (Math.Abs(prevScale - root.Scale) > 0.001f)
                transform.localScale = Vector3.one * root.Scale;
            activeLoose.Add(root.Id);
        }
        if (allCreated && reliableAck && delta.Revision > 0)
            AppliedLooseRevision = delta.Revision;
    }

    public void ApplyExplosionVisual(Vector3 center, float radius)
    {
        if (loose.Count == 0)
            return;
        var effectiveRadius = radius + 2.5f;
        var r2 = effectiveRadius * effectiveRadius;
        var until = Time.unscaledTime + 0.45f;
        var affected = 0;
        foreach (var (id, motion) in loose)
        {
            var pos = motion.CurrentPos;
            var dx = pos.x - center.x;
            var dy = pos.y - center.y;
            var dz = pos.z - center.z;
            var dist2 = dx * dx + dy * dy + dz * dz;
            if (dist2 > r2)
                continue;
            var dist = Mathf.Sqrt(dist2);
            var dir = dist > 0.1f ? new Vector3(dx / dist, dy / dist, dz / dist) : Vector3.up;
            var strength = Math.Clamp(1f - dist / effectiveRadius, 0.2f, 1f);
            motion.BlastVelocity = dir * (4.5f * strength) + Vector3.up * (4.0f * strength);
            motion.BlastFloorY = Math.Min(pos.y, motion.Target.Position.Y);
            motion.BlastUntil = until;
            motion.UpdatedAt = 0;
            activeLoose.Add(id);
            if (++affected >= MaxBlastAnimatedPerExplosion)
                break;
        }
    }

    private void ApplyLoose(LooseRoot[] roots, long now)
    {
        var ids = new HashSet<int>(roots.Length);
        for (var i = 0; i < roots.Length; i++)
            ids.Add(roots[i].Id);
        finishedLoose.Clear();
        foreach (var id in loose.Keys)
        {
            if (!ids.Contains(id))
                finishedLoose.Add(id);
        }
        for (var i = 0; i < finishedLoose.Count; i++)
        {
            var id = finishedLoose[i];
            if (loose.Remove(id, out var motion))
            {
                activeLoose.Remove(id);
                Release(motion.Model);
            }
        }

        for (var i = 0; i < roots.Length; i++)
        {
            var root = roots[i];
            if (!loose.TryGetValue(root.Id, out var motion))
            {
                var pos = Position(root);
                if (CreateModel(root, pos) is { } model)
                    loose.Add(root.Id, new LooseMotion(model, root, pos));
                continue;
            }
            if (motion.Target == root)
                continue;
            var transform = motion.Model.Transform;
            motion.From = motion.CurrentPos;
            motion.FromRotation = transform.rotation;
            motion.Target = root;
            motion.UpdatedAt = now;
            transform.localScale = Vector3.one * root.Scale;
            activeLoose.Add(root.Id);
        }
    }

    public void ApplyPickups(RootPickup[] events, long now)
    {
        for (var i = 0; i < events.Length; i++)
        {
            var pickup = events[i];
            var id = pickup.Root.Id;
            if (pickups.TryGetValue(id, out var motion))
                motion.LastSeen = now;
            else if (CreateModel(pickup.Root, Position(pickup.Root)) is { } model)
                pickups.Add(id, new PickupMotion(pickup, now, model));
        }
    }

    public void Animate(long now)
    {
        // Lazily pre-warm the model pool during calm frames so grenade explosions allocate 0 GameObjects.
        if (totalCreatedModels < PoolPrewarmTarget && availableModels.Count < PoolPrewarmTarget)
            PrewarmPool();

        if (lifts.Count > 0)
        {
            scratchFinishedLifts.Clear();
            foreach (var (key, lift) in lifts)
            {
                var manager = catalog.Managers[key.Manager];
                if (manager == null || !manager._isReady || !manager._chunks.TryGetValue(lift.Coordinate, out var chunk) ||
                    chunk == null || chunk.Pointer != lift.Chunk || lift.Slot >= chunk.PersistentId.Length || chunk.PersistentId[lift.Slot] != key.Id)
                {
                    scratchFinishedLifts.Add(key);
                    continue;
                }

                var elapsed = now - lift.Started;
                if (elapsed >= PullDurationMs)
                {
                    SetHealth(chunk, lift.Slot, lift.Target);
                    scratchFinishedLifts.Add(key);
                }
                else
                    SetHealth(chunk, lift.Slot, Mathf.Lerp(lift.From, lift.Target, elapsed / (float)PullDurationMs));
            }
            for (var i = 0; i < scratchFinishedLifts.Count; i++)
                lifts.Remove(scratchFinishedLifts[i]);
        }

        if (activeLoose.Count > 0)
        {
            var dt = Time.unscaledDeltaTime;
            var unscaledNow = Time.unscaledTime;
            finishedLoose.Clear();
            foreach (var id in activeLoose)
            {
                if (!loose.TryGetValue(id, out var motion))
                {
                    finishedLoose.Add(id);
                    continue;
                }
                var tf = motion.Model.Transform;
                if (motion.BlastUntil > 0f)
                {
                    if (motion.BlastUntil > unscaledNow)
                    {
                        motion.BlastVelocity += Vector3.down * (16f * dt);
                        var nextPos = motion.CurrentPos + motion.BlastVelocity * dt;
                        if (nextPos.y < motion.BlastFloorY)
                        {
                            nextPos.y = motion.BlastFloorY;
                            motion.BlastVelocity = new Vector3(motion.BlastVelocity.x * 0.5f, 0f, motion.BlastVelocity.z * 0.5f);
                        }
                        motion.CurrentPos = nextPos;
                        tf.position = nextPos;
                        tf.Rotate(240f * dt, 180f * dt, 120f * dt, Space.Self);
                        continue;
                    }
                    motion.BlastUntil = 0f;
                    motion.From = motion.CurrentPos;
                    motion.FromRotation = tf.rotation;
                    motion.UpdatedAt = now;
                }
                if (motion.UpdatedAt == 0)
                {
                    finishedLoose.Add(id);
                    continue;
                }
                var blend = Math.Clamp((now - motion.UpdatedAt) / (float)MotionIntervalMs, 0f, 1f);
                var targetPos = Position(motion.Target);
                var pos = Vector3.Lerp(motion.From, targetPos, blend);
                motion.CurrentPos = pos;
                tf.SetPositionAndRotation(pos, Quaternion.Slerp(motion.FromRotation, Rotation(motion.Target), blend));
                if (blend >= 1f)
                {
                    motion.UpdatedAt = 0;
                    finishedLoose.Add(id);
                }
            }
            for (var i = 0; i < finishedLoose.Count; i++)
                activeLoose.Remove(finishedLoose[i]);
        }

        if (pickups.Count > 0)
        {
            scratchFinishedPickups.Clear();
            foreach (var (id, motion) in pickups)
            {
                if (motion.Model is not { } model)
                {
                    if (now - motion.LastSeen > 1500)
                        scratchFinishedPickups.Add(id);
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
                model.Transform.SetPositionAndRotation(position, Rotation(pickup.Root) * Quaternion.Euler(0, 180f * fraction, 0));
                model.Transform.localScale = Vector3.one * (pickup.Root.Scale * (1f - 0.85f * fraction));
            }
            for (var i = 0; i < scratchFinishedPickups.Count; i++)
                pickups.Remove(scratchFinishedPickups[i]);
        }
    }

    private void PrewarmPool()
    {
        var count = Math.Min(PoolPrewarmPerFrame, PoolPrewarmTarget - totalCreatedModels);
        for (var i = 0; i < count; i++)
        {
            var model = AllocateModel();
            model.Renderer.enabled = false;
            availableModels.Push(model);
        }
    }

    private RootModel AllocateModel()
    {
        totalCreatedModels++;
        var node = new GameObject("Carrot");
        var transform = node.transform;
        transform.SetParent(looseGroupTransform, false);
        var filter = node.AddComponent<MeshFilter>();
        var renderer = node.AddComponent<MeshRenderer>();
        return new RootModel(transform, filter, renderer);
    }

    private (Mesh? Mesh, Material? Material) GetManagerVisual(byte managerIndex)
    {
        if (managerIndex >= managerVisuals.Length)
            return default;
        var cached = managerVisuals[managerIndex];
        if (cached.Mesh != null)
            return cached;
        var manager = catalog.Managers[managerIndex];
        if (manager == null || manager.RenderProfile?.LevelsOfDetail is not { Length: > 0 } levels)
            return default;
        var level = levels[0];
        cached = (level.Mesh, level.Material);
        managerVisuals[managerIndex] = cached;
        return cached;
    }

    private RootModel? CreateModel(LooseRoot root, Vector3 pos)
    {
        var (mesh, material) = GetManagerVisual(root.Manager);
        if (mesh == null)
            return null;
        if (!availableModels.TryPop(out var model))
            model = AllocateModel();
        if (model.LastManager != root.Manager)
        {
            model.Filter.sharedMesh = mesh;
            model.Renderer.sharedMaterial = material;
            model.LastManager = root.Manager;
        }
        model.Transform.SetPositionAndRotation(pos, Rotation(root));
        model.Transform.localScale = Vector3.one * root.Scale;
        model.Renderer.enabled = true;
        return model;
    }

    private void Release(RootModel model)
    {
        model.Renderer.enabled = false;
        availableModels.Push(model);
    }

    public void ResetForReplant()
    {
        appliedPages.Clear();
        appliedDamage.Clear();
        chunkPages.Clear();
        lifts.Clear();
        foreach (var (key, entry) in changedChunks)
        {
            var manager = catalog.Managers[key.Manager];
            if (manager == null || !manager._isReady || !manager._chunks.TryGetValue(key.Coordinate, out var chunk) ||
                chunk == null || chunk.Pointer != entry.Pointer)
                continue;
            var ids = FarmRoots.ReadSlots(chunk.PersistentId);
            var dirty = false;
            for (var slot = 0; slot < ids.Length; slot++)
            {
                if (entry.Health.TryGetValue(ids[slot], out var health))
                    SetHealth(chunk, slot, health);
                if (entry.Scales.TryGetValue(ids[slot], out var scale))
                {
                    SetScaleFast(chunk, slot, scale);
                    dirty = true;
                }
            }
            if (dirty)
                chunk.RenderCacheDirty = true;
        }
        changedChunks.Clear();
    }

    public int LooseIdAt(Vector3 point)
    {
        foreach (var (id, motion) in loose)
        {
            if ((motion.CurrentPos - point).sqrMagnitude < 0.0001f)
                return id;
        }
        return 0;
    }

    public bool TryRaycastLoose(Ray ray, float maxDistance, out Vector3 position, out float distance)
    {
        position = default;
        distance = maxDistance;
        if (loose.Count == 0)
            return false;
        var found = false;
        var origin = ray.origin;
        var direction = ray.direction;
        var maxDistBound = maxDistance + 0.7f;
        var maxDistBoundSq = maxDistBound * maxDistBound;
        foreach (var motion in loose.Values)
        {
            var center = motion.CurrentPos;
            var ox = center.x - origin.x;
            var oy = center.y - origin.y;
            var oz = center.z - origin.z;
            var distSq = ox * ox + oy * oy + oz * oz;
            if (distSq > maxDistBoundSq)
                continue;
            var alongRay = ox * direction.x + oy * direction.y + oz * direction.z;
            if (alongRay <= 0f || alongRay >= distance)
                continue;
            var px = origin.x + direction.x * alongRay - center.x;
            var py = origin.y + direction.y * alongRay - center.y;
            var pz = origin.z + direction.z * alongRay - center.z;
            var radius = Math.Clamp(motion.Target.Scale * 0.25f, 0.12f, 0.6f);
            if (px * px + py * py + pz * pz > radius * radius)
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
            var scaleDirty = false;
            for (var slot = 0; slot < ids.Length; slot++)
            {
                if (entry.Health.TryGetValue(ids[slot], out var health))
                    SetHealth(chunk, slot, health);
                if (entry.Scales.TryGetValue(ids[slot], out var scale))
                {
                    SetScaleFast(chunk, slot, scale);
                    scaleDirty = true;
                }
            }
            if (scaleDirty)
                chunk.RenderCacheDirty = true;
        }
        if (looseGroup != null)
            UnityObject.Destroy(looseGroup);
    }

    private static Vector3 Position(LooseRoot root) => new(root.Position.X, root.Position.Y, root.Position.Z);
    private static Quaternion Rotation(LooseRoot root) => new(root.Rotation.X, root.Rotation.Y, root.Rotation.Z, root.Rotation.W);

    private static bool WordsEqual(ulong[] a, ulong[] b)
    {
        if (a.Length != b.Length)
            return false;
        for (var i = 0; i < a.Length; i++)
            if (a[i] != b[i])
                return false;
        return true;
    }

    private static bool DamageEqual(Dictionary<int, float>? a, Dictionary<int, float>? b)
    {
        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA != countB)
            return false;
        if (countA == 0)
            return true;
        foreach (var (id, val) in a!)
            if (!b!.TryGetValue(id, out var other) || other != val)
                return false;
        return true;
    }

    private void ApplyChunk(byte manager, CarrotManagerBurst.Chunk chunk, Dictionary<RootPageId, ulong[]> pages,
        Dictionary<RootPageId, Dictionary<int, float>>? damage, HashSet<RootPageId> trackedPages, long now)
    {
        var key = (manager, chunk.Coordinate);
        if (!changedChunks.TryGetValue(key, out var state) || state.Pointer != chunk.Pointer)
            state = null;
        var ids = FarmRoots.ReadSlots(chunk.PersistentId);
        var scalesSpan = FarmRoots.ReadSlots(chunk.Scale);
        var healthSpan = damage != null ? FarmRoots.ReadSlots(chunk.Health) : ReadOnlySpan<float>.Empty;
        var maxHealthSpan = damage != null ? FarmRoots.ReadSlots(chunk.MaxHealth) : ReadOnlySpan<float>.Empty;
        var previousPage = -1;
        ulong[]? words = null;
        Dictionary<int, float>? pageDamage = null;
        var scaleDirty = false;
        for (var slot = 0; slot < ids.Length; slot++)
        {
            var id = ids[slot];
            if (id < 0)
                continue;
            var page = id / RootPageId.Bits;
            if (page != previousPage)
            {
                var pageId = new RootPageId(manager, page);
                trackedPages.Add(pageId);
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
                    state.Scales.Add(id, scalesSpan[slot]);
                    SetScaleFast(chunk, slot, 0f);
                    scaleDirty = true;
                }
            }
            else if (state != null && state.Scales.Remove(id, out var scale))
            {
                SetScaleFast(chunk, slot, scale);
                scaleDirty = true;
            }

            if (!removed && pageDamage?.TryGetValue(id, out var fraction) == true)
            {
                var health = healthSpan[slot];
                var maximum = maxHealthSpan[slot];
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
        if (scaleDirty)
            chunk.RenderCacheDirty = true;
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

    private static void SetScaleFast(CarrotManagerBurst.Chunk chunk, int slot, float value)
    {
        chunk.Scale[slot] = value;
        chunk.UpdateMatrix(slot);
    }
}
