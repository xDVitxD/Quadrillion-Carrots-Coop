extern alias UnityCore;

using QuadrillionCarrots;
using QuadrillionCarrots.AI;
using UnityEngine;
using UnityCore::UnityEngine;
using UnityCore::UnityEngine.SceneManagement;
using UnityObject = UnityCore::UnityEngine.Object;

namespace QuadrillionCarrotsCoop;

internal sealed class GuestActors : IDisposable
{
    private const int MotionIntervalMs = 100;
    private const float SnapDistanceSquared = 12f * 12f;
    private readonly WorldService world;
    private readonly GameObject group;
    private readonly Transform groupTransform;
    private readonly Dictionary<int, Replica> replicas = new();
    private readonly Dictionary<IntPtr, int> ids = new();
    private readonly HashSet<RobotType> purchasedRobotTypes = new();
    private readonly HashSet<int> seenIds = new();
    private readonly List<int> removedIds = new();
    private readonly Dictionary<(FarmActorKind Kind, byte Type), Stack<Transform>> toolVisualPool = new();
    private readonly Dictionary<(FarmActorKind Kind, byte Type), ToolMeshPart[]> toolMeshCache = new();
    private long nextLocalHide;
    private long nextSceneSweep;

    private readonly record struct ToolMeshPart(string Name, Vector3 LocalPosition, Quaternion LocalRotation, Vector3 LocalScale,
        Mesh Mesh, Material[] Materials);

    private sealed class Replica
    {
        public Replica(Component item, FarmActor state, bool isPooledTool)
        {
            Item = item;
            Transform = item.transform;
            Pointer = item.Pointer;
            State = state;
            IsPooledTool = isPooledTool;
            Box = state.Kind == FarmActorKind.Box ? item.TryCast<CarrotBox>() : null;
            Robot = state.Kind == FarmActorKind.Robot ? item.TryCast<Robot>() : null;
            Mandragora = state.Kind == FarmActorKind.Mandragora ? item.TryCast<Mandragora>() : null;
            MandragoraAnimator = Mandragora?.Animator;
            RobotPropellerBlade = Robot?._propellerBlade;
        }

        public Component Item { get; }
        public Transform Transform { get; }
        public IntPtr Pointer { get; }
        public bool IsPooledTool { get; }
        public CarrotBox? Box { get; }
        public Robot? Robot { get; }
        public Mandragora? Mandragora { get; }
        public Animator? MandragoraAnimator { get; }
        public Transform? RobotPropellerBlade { get; }
        public FarmActor State { get; set; }
        public Collider[]? DisabledColliders { get; set; }
        public Vector3 From { get; set; }
        public Quaternion FromRotation { get; set; }
        public long ChangedAt { get; set; }
        public long PurchaseUntil { get; set; }
    }

    public GuestActors(WorldService world)
    {
        this.world = world;
        group = new GameObject("Team farm actors");
        groupTransform = group.transform;
        SceneManager.MoveGameObjectToScene(group, world.Player.gameObject.scene);
    }

    public int CarriedBox { get; private set; }
    public int CarriedRobot { get; private set; }

    public int IdOf(Component actor) => ids.GetValueOrDefault(actor.Pointer);

    public bool CanInteract(Component actor)
    {
        var id = IdOf(actor);
        return id != 0 && replicas.TryGetValue(id, out var replica) && replica.State.Kind switch
        {
            FarmActorKind.Mandragora => replica.State.State.HasFlag(FarmActorState.Dead),
            FarmActorKind.Key => true,
            FarmActorKind.Box or FarmActorKind.Robot => !replica.State.State.HasFlag(FarmActorState.Carried) && CarriedBox == 0 && CarriedRobot == 0,
            _ => false
        };
    }

    public void Apply(FarmActor[] snapshots, int player)
    {
        var now = Environment.TickCount64;
        if (now >= nextLocalHide)
        {
            nextLocalHide = now + 500;
            foreach (var box in world.CarrotBoxes)
            {
                if (box != null && !ids.ContainsKey(box.Pointer) && box.gameObject.activeSelf)
                    box.gameObject.SetActive(false);
            }
            foreach (var robot in world.Robots)
            {
                if (robot != null && !ids.ContainsKey(robot.Pointer) && robot.gameObject.activeSelf)
                    robot.gameObject.SetActive(false);
            }
            foreach (var key in world.Keys)
            {
                if (key != null && !ids.ContainsKey(key.Pointer) && key.gameObject.activeSelf)
                    key.gameObject.SetActive(false);
            }
            foreach (var mandragora in world._mandragoras.Values)
            {
                if (mandragora != null && !ids.ContainsKey(mandragora.Pointer) && mandragora.gameObject.activeSelf)
                    mandragora.gameObject.SetActive(false);
            }
        }
        if (now >= nextSceneSweep)
        {
            nextSceneSweep = now + 3000;
            foreach (var mandragora in UnityObject.FindObjectsOfType<Mandragora>(false))
            {
                if (mandragora != null && !ids.ContainsKey(mandragora.Pointer) && mandragora.gameObject.activeSelf)
                    mandragora.gameObject.SetActive(false);
            }
        }

        var inventory = world.Inventory;
        seenIds.Clear();
        var carriedBox = 0;
        var carriedRobot = 0;
        for (var i = 0; i < snapshots.Length; i++)
        {
            var state = snapshots[i];
            var created = false;
            if (!replicas.TryGetValue(state.Id, out var replica) || replica.Item == null)
            {
                if (replica != null)
                {
                    ids.Remove(replica.Pointer);
                    replicas.Remove(state.Id);
                }
                var isTool = state.Kind is FarmActorKind.Grenade or FarmActorKind.Boomerang or FarmActorKind.Plane;
                var item = Create(state);
                if (item == null)
                    continue;
                replica = new Replica(item, state, isTool);
                ids.Add(replica.Pointer, state.Id);
                replicas[state.Id] = replica;
                created = true;
            }

            var local = player > 0 && state.Owner == player;
            var anchor = groupTransform;
            if (local && replica.Box is { } box)
            {
                carriedBox = state.Id;
                if (CarriedBox != carriedBox || inventory._carriedBox != box)
                    inventory._carriedBox = box;
                anchor = inventory.CarryPoint;
            }
            else if (local && replica.Robot is { } robot)
            {
                carriedRobot = state.Id;
                if (CarriedRobot != carriedRobot || inventory.CarriedRobot != robot)
                    inventory.CarriedRobot = robot;
                anchor = inventory.RobotPoint;
            }
            if (created || replica.State != state)
            {
                Apply(replica, state, anchor, local, created, now);
                if (state.Kind == FarmActorKind.Robot && state.State.HasFlag(FarmActorState.Purchased))
                    SyncPurchasedRobotType((RobotType)state.Type);
            }
            seenIds.Add(state.Id);
        }
        if (CarriedBox != 0 && carriedBox == 0)
            inventory._carriedBox = null;
        if (CarriedRobot != 0 && carriedRobot == 0)
            inventory.CarriedRobot = null;
        CarriedBox = carriedBox;
        CarriedRobot = carriedRobot;

        if (replicas.Count > seenIds.Count)
        {
            removedIds.Clear();
            foreach (var id in replicas.Keys)
            {
                if (!seenIds.Contains(id))
                    removedIds.Add(id);
            }
            for (var i = 0; i < removedIds.Count; i++)
            {
                var id = removedIds[i];
                if (!replicas.Remove(id, out var replica))
                    continue;
                ids.Remove(replica.Pointer);
                if (replica.Item != null)
                {
                    if (replica.IsPooledTool)
                        ReleaseToolVisual(replica);
                    else
                        UnityObject.Destroy(replica.Item.gameObject);
                }
            }
        }
    }

    private Component? Create(FarmActor state)
    {
        if (state.Kind == FarmActorKind.Beacon)
        {
            var beacon = world.Tools.GetTool(ToolType.Beacon)?.TryCast<Beacon>()?._beaconPrefab;
            return beacon != null ? UnityObject.Instantiate(beacon, groupTransform).transform : null;
        }
        if (state.Kind is FarmActorKind.Grenade or FarmActorKind.Boomerang or FarmActorKind.Plane)
            return AcquireToolVisual(state);
        Behaviour? prefab = state.Kind switch
        {
            FarmActorKind.Box => Game.Config.BoxPrefab,
            FarmActorKind.Robot => Game.Config.GetRobotPrefab((RobotType)state.Type),
            FarmActorKind.Key => Game.Config.KeyPrefab,
            FarmActorKind.Mandragora => Game.Config.MandragoraPrefab,
            _ => null
        };
        if (prefab == null)
            return null;
        var item = UnityObject.Instantiate(prefab, groupTransform);
        item.enabled = false;
        if (item.TryCast<CarrotBox>() is { } box && box.Rigidbody != null)
        {
            box.Rigidbody.isKinematic = true;
            box.Rigidbody.useGravity = false;
        }
        if (item.TryCast<Robot>() is { } robot)
        {
            if (robot.Agent != null)
                robot.Agent.enabled = false;
            if (robot._lod != null)
                robot._lod.enabled = false;
            foreach (var align in robot.GetComponentsInChildren<NavMeshGroundAlignment>(true))
                align.enabled = false;
            if (robot.Animator != null)
            {
                if (robot.Animator.applyRootMotion)
                    robot.Animator.applyRootMotion = false;
                robot.Animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            }
            foreach (var renderer in robot.GetComponentsInChildren<Renderer>(true))
                renderer.enabled = true;
        }
        if (item.TryCast<Key>() is { } key && key._rigidbody != null)
            key._rigidbody.isKinematic = true;
        if (item.TryCast<Mandragora>() is { } mandragora)
        {
            if (mandragora.Agent != null)
                mandragora.Agent.enabled = false;
            if (mandragora._lod != null)
                mandragora._lod.enabled = false;
            if (mandragora.Animator != null)
            {
                if (mandragora.Animator.applyRootMotion)
                    mandragora.Animator.applyRootMotion = false;
                mandragora.Animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                mandragora.Animator.enabled = true;
            }
            foreach (var renderer in mandragora.GetComponentsInChildren<Renderer>(true))
                renderer.enabled = true;
        }
        item.gameObject.SetActive(true);
        return item;
    }

    private Transform? AcquireToolVisual(FarmActor state)
    {
        var key = (state.Kind, state.Type);
        if (toolVisualPool.TryGetValue(key, out var pool))
        {
            while (pool.TryPop(out var cached))
            {
                if (cached == null)
                    continue;
                cached.gameObject.SetActive(true);
                return cached;
            }
        }

        if (!toolMeshCache.TryGetValue(key, out var parts))
        {
            var tools = world.Tools;
            var prefab = state.Kind switch
            {
                FarmActorKind.Grenade when state.Type == 0 => tools.GetTool(ToolType.GrenadeLauncher)?.TryCast<GrenadeLauncher>()?._projectilePrefab?.gameObject,
                FarmActorKind.Grenade => tools.GetTool(ToolType.AirStrike)?.TryCast<AirStrike>()?._bombPrefab?.gameObject,
                FarmActorKind.Boomerang => tools.GetTool(ToolType.Boomerang)?.TryCast<Boomerang>()?._projectilePrefab?._visual?.gameObject,
                FarmActorKind.Plane => tools.GetTool(ToolType.AirStrike)?.TryCast<AirStrike>()?._planePrefab,
                _ => null
            };
            if (prefab == null)
                return null;
            var list = new List<ToolMeshPart>();
            var source = prefab.transform;
            foreach (var model in prefab.GetComponentsInChildren<MeshRenderer>(true))
            {
                if (!model.enabled || model.GetComponent<MeshFilter>() is not { } mesh || mesh.sharedMesh == null)
                    continue;
                list.Add(new ToolMeshPart(model.name, source.InverseTransformPoint(model.transform.position),
                    Quaternion.Inverse(source.rotation) * model.transform.rotation, model.transform.lossyScale,
                    mesh.sharedMesh, model.sharedMaterials));
            }
            parts = list.ToArray();
            toolMeshCache[key] = parts;
        }

        var replica = new GameObject($"Team {state.Kind}").transform;
        replica.SetParent(groupTransform, false);
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var child = new GameObject(part.Name);
            child.transform.SetParent(replica, false);
            child.transform.localPosition = part.LocalPosition;
            child.transform.localRotation = part.LocalRotation;
            child.transform.localScale = part.LocalScale;
            child.AddComponent<MeshFilter>().sharedMesh = part.Mesh;
            child.AddComponent<MeshRenderer>().sharedMaterials = part.Materials;
        }
        return replica;
    }

    private void ReleaseToolVisual(Replica replica)
    {
        var key = (replica.State.Kind, replica.State.Type);
        replica.Transform.gameObject.SetActive(false);
        if (!toolVisualPool.TryGetValue(key, out var pool))
            toolVisualPool[key] = pool = new Stack<Transform>();
        if (pool.Count < 64)
            pool.Push(replica.Transform);
        else
            UnityObject.Destroy(replica.Transform.gameObject);
    }

    private static void Apply(Replica replica, FarmActor state, Transform anchor, bool local, bool created, long now)
    {
        var transform = replica.Transform;
        var changedParent = transform.parent != anchor;
        var carried = state.State.HasFlag(FarmActorState.Carried);
        if (replica.Box is { } box)
        {
            if (box.Amount != state.Quantity)
                box.SetCarrots(state.Quantity);
            box.IsCarried = carried;
            if (box.PhysicsCollider != null && box.PhysicsCollider.enabled == carried)
                box.PhysicsCollider.enabled = !carried;
        }
        else if (replica.Robot is { } robot)
        {
            var purchased = state.State.HasFlag(FarmActorState.Purchased);
            var sleeping = state.State.HasFlag(FarmActorState.Sleeping);
            var hasPropeller = state.State.HasFlag(FarmActorState.HasPropeller);
            var flying = state.State.HasFlag(FarmActorState.Flying);
            if (created || robot.IsPurchased != purchased || robot.IsSleeping != sleeping)
            {
                robot.IsPurchased = purchased;
                robot.IsSleeping = sleeping;
                robot.SetExpression(purchased && !sleeping ? RobotFaceExpression.Normal : RobotFaceExpression.PowerOff);
                if (robot.Animator != null)
                    robot.Animator.SetBool(RobotAnimId.IS_FIXED, purchased);
            }
            robot._hasPropeller = hasPropeller;
            robot._propellerFlying = flying;
            if (robot._mountedPropeller != null && robot._mountedPropeller.activeSelf != hasPropeller)
                robot._mountedPropeller.SetActive(hasPropeller);
            robot.IsCarried = carried;
            if (carried && replica.DisabledColliders == null)
            {
                replica.DisabledColliders = robot.GetComponentsInChildren<Collider>(true).Where(collider => collider.enabled).ToArray();
                foreach (var collider in replica.DisabledColliders)
                    collider.enabled = false;
            }
            else if (!carried && replica.DisabledColliders is { } colliders)
            {
                foreach (var collider in colliders)
                    collider.enabled = true;
                replica.DisabledColliders = null;
            }
            if (changedParent)
            {
                if (local)
                    robot.ApplyCarriedRendering();
                else
                    robot.RestoreCarriedRendering();
            }
            if (!created && purchased && !replica.State.State.HasFlag(FarmActorState.Purchased))
            {
                robot.PlayHappyAnimation();
                robot.SetExpression(RobotFaceExpression.Happy);
                replica.PurchaseUntil = now + 1100;
            }
        }
        else if (replica.Mandragora is { } mandragora)
        {
            var dead = state.State.HasFlag(FarmActorState.Dead);
            var sleeping = state.State.HasFlag(FarmActorState.Sleeping);
            mandragora.IsDead = dead;
            mandragora.IsSleeping = sleeping;
            if (replica.MandragoraAnimator is { } animator)
            {
                animator.SetBool(MandragoraAnimId.SLEEP, sleeping);
                animator.SetBool(MandragoraAnimId.IS_DEAD, dead);
                if (dead || sleeping)
                    animator.SetFloat(MandragoraAnimId.SPEED, 0f);
            }
        }

        if (changedParent)
            transform.SetParent(anchor, !local);
        if (local)
        {
            if (created || changedParent)
            {
                transform.localPosition = Vector3.zero;
                transform.localRotation = Quaternion.identity;
            }
            replica.ChangedAt = 0;
        }
        else if (created || changedParent || replica.State.Position != state.Position || replica.State.Rotation != state.Rotation)
        {
            var target = Position(state);
            var position = transform.position;
            if (created || (position - target).sqrMagnitude > SnapDistanceSquared)
            {
                transform.SetPositionAndRotation(target, TargetRotation(state));
                replica.ChangedAt = 0;
            }
            else
            {
                replica.From = position;
                replica.FromRotation = transform.rotation;
                replica.ChangedAt = now;
            }
        }
        replica.State = state;
    }

    public void Animate(long now)
    {
        var dt = Time.unscaledDeltaTime;
        foreach (var replica in replicas.Values)
        {
            if (replica.Item == null)
                continue;
            if (replica.ChangedAt != 0)
            {
                var target = Position(replica.State);
                var fraction = Math.Clamp((now - replica.ChangedAt) / (float)MotionIntervalMs, 0f, 1f);
                replica.Transform.SetPositionAndRotation(Vector3.Lerp(replica.From, target, fraction),
                    Quaternion.Slerp(replica.FromRotation, TargetRotation(replica.State), fraction));
                if (replica.MandragoraAnimator is { } animator)
                {
                    var active = !replica.State.State.HasFlag(FarmActorState.Dead) && !replica.State.State.HasFlag(FarmActorState.Sleeping);
                    var dx = target.x - replica.From.x;
                    var dz = target.z - replica.From.z;
                    var speed = active && fraction < 1f ? Mathf.Sqrt(dx * dx + dz * dz) / (MotionIntervalMs / 1000f) : 0f;
                    animator.SetFloat(MandragoraAnimId.SPEED, speed);
                }
                if (fraction >= 1f)
                    replica.ChangedAt = 0;
            }
            if (replica.Robot is { } robot)
            {
                if (replica.State.State.HasFlag(FarmActorState.HasPropeller) && replica.RobotPropellerBlade is { } blade)
                {
                    var spin = replica.State.State.HasFlag(FarmActorState.Flying) ? 1440f : 360f;
                    blade.Rotate(0f, spin * dt, 0f, Space.Self);
                }
                if (replica.PurchaseUntil != 0 && now >= replica.PurchaseUntil)
                {
                    robot.SetExpression(robot.IsSleeping ? RobotFaceExpression.PowerOff : RobotFaceExpression.Normal);
                    replica.PurchaseUntil = 0;
                }
            }
        }
    }

    private void SyncPurchasedRobotType(RobotType type)
    {
        if (!purchasedRobotTypes.Add(type))
            return;
        foreach (var localRobot in world.Robots)
        {
            if (localRobot != null && localRobot.Type == type && !localRobot.IsPurchased)
                localRobot.IsPurchased = true;
        }
        world.NotifyRobotPurchased();
    }

    private static Vector3 Position(FarmActor state) => new(state.Position.X, state.Position.Y, state.Position.Z);
    private static Quaternion Rotation(FarmActor state) => new(state.Rotation.X, state.Rotation.Y, state.Rotation.Z, state.Rotation.W);
    private static Quaternion TargetRotation(FarmActor state)
    {
        var rotation = Rotation(state);
        if (state.Kind == FarmActorKind.Robot && !state.State.HasFlag(FarmActorState.Flying) && !state.State.HasFlag(FarmActorState.Carried))
            return Quaternion.Euler(0f, rotation.eulerAngles.y, 0f);
        return rotation;
    }

    private void ClearHands()
    {
        if (world.Inventory != null)
        {
            if (CarriedBox != 0)
                world.Inventory._carriedBox = null;
            if (CarriedRobot != 0)
                world.Inventory.CarriedRobot = null;
        }
        CarriedBox = CarriedRobot = 0;
    }

    public void Dispose()
    {
        ClearHands();
        foreach (var replica in replicas.Values)
        {
            if (replica.Item != null)
                UnityObject.Destroy(replica.Item.gameObject);
        }
        foreach (var pool in toolVisualPool.Values)
        {
            while (pool.TryPop(out var item))
            {
                if (item != null)
                    UnityObject.Destroy(item.gameObject);
            }
        }
        if (group != null)
            UnityObject.Destroy(group);
        replicas.Clear();
        ids.Clear();
        toolVisualPool.Clear();
        toolMeshCache.Clear();
    }
}
