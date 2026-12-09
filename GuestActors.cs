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
    private readonly Dictionary<int, Replica> replicas = new();
    private readonly Dictionary<IntPtr, int> ids = new();

    private sealed class Replica
    {
        public Replica(Component item, FarmActor state)
        {
            Item = item;
            Pointer = item.Pointer;
            State = state;
        }

        public Component Item { get; }
        public IntPtr Pointer { get; }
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
        foreach (var box in world.CarrotBoxes.ToArray())
        {
            if (box != null && !ids.ContainsKey(box.Pointer) && box.gameObject.activeSelf)
                box.gameObject.SetActive(false);
        }
        foreach (var robot in world.Robots.ToArray())
        {
            if (robot != null && !ids.ContainsKey(robot.Pointer) && robot.gameObject.activeSelf)
                robot.gameObject.SetActive(false);
        }
        foreach (var key in world.Keys.ToArray())
        {
            if (key != null && !ids.ContainsKey(key.Pointer) && key.gameObject.activeSelf)
                key.gameObject.SetActive(false);
        }
        foreach (var mandragora in world._mandragoras.Values)
        {
            if (mandragora != null && !ids.ContainsKey(mandragora.Pointer) && mandragora.gameObject.activeSelf)
                mandragora.gameObject.SetActive(false);
        }

        var now = Environment.TickCount64;
        var inventory = world.Inventory;
        var seen = new HashSet<int>(snapshots.Length);
        var carriedBox = 0;
        var carriedRobot = 0;
        foreach (var state in snapshots)
        {
            var created = false;
            if (!replicas.TryGetValue(state.Id, out var replica) || replica.Item == null)
            {
                if (replica != null)
                {
                    ids.Remove(replica.Pointer);
                    replicas.Remove(state.Id);
                }
                var item = Create(state);
                if (item == null)
                    continue;
                replica = new Replica(item, state);
                ids.Add(replica.Pointer, state.Id);
                replicas[state.Id] = replica;
                created = true;
            }

            var local = player > 0 && state.Owner == player;
            var anchor = group.transform;
            if (local && replica.Item.TryCast<CarrotBox>() is { } box)
            {
                carriedBox = state.Id;
                if (CarriedBox != carriedBox || inventory._carriedBox != box)
                    inventory._carriedBox = box;
                anchor = inventory.CarryPoint;
            }
            else if (local && replica.Item.TryCast<Robot>() is { } robot)
            {
                carriedRobot = state.Id;
                if (CarriedRobot != carriedRobot || inventory.CarriedRobot != robot)
                    inventory.CarriedRobot = robot;
                anchor = inventory.RobotPoint;
            }
            if (created || replica.State != state)
                Apply(replica, state, anchor, local, created, now);
            seen.Add(state.Id);
        }
        if (CarriedBox != 0 && carriedBox == 0)
            inventory._carriedBox = null;
        if (CarriedRobot != 0 && carriedRobot == 0)
            inventory.CarriedRobot = null;
        CarriedBox = carriedBox;
        CarriedRobot = carriedRobot;
        foreach (var (id, replica) in replicas)
        {
            if (seen.Contains(id))
                continue;
            ids.Remove(replica.Pointer);
            if (replica.Item != null)
                UnityObject.Destroy(replica.Item.gameObject);
            replicas.Remove(id);
        }
    }

    private Component? Create(FarmActor state)
    {
        if (state.Kind == FarmActorKind.Beacon)
        {
            var beacon = world.Tools.GetTool(ToolType.Beacon)?.TryCast<Beacon>()?._beaconPrefab;
            return beacon != null ? UnityObject.Instantiate(beacon, group.transform).transform : null;
        }
        if (state.Kind is FarmActorKind.Grenade or FarmActorKind.Boomerang or FarmActorKind.Plane)
            return CreateToolVisual(state);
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
        var item = UnityObject.Instantiate(prefab, group.transform);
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
            if (robot.Animator != null && robot.Animator.applyRootMotion)
                robot.Animator.applyRootMotion = false;
        }
        if (item.TryCast<Key>() is { } key && key._rigidbody != null)
            key._rigidbody.isKinematic = true;
        if (item.TryCast<Mandragora>() is { } mandragora && mandragora.Agent != null)
            mandragora.Agent.enabled = false;
        item.gameObject.SetActive(true);
        return item;
    }

    private Transform? CreateToolVisual(FarmActor state)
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

        // Use the game's models without starting a local projectile or applying its damage.
        var replica = new GameObject($"Team {state.Kind}").transform;
        replica.SetParent(group.transform, false);
        var source = prefab.transform;
        foreach (var model in prefab.GetComponentsInChildren<MeshRenderer>(true))
        {
            if (!model.enabled || model.GetComponent<MeshFilter>() is not { } mesh || mesh.sharedMesh == null)
                continue;
            var child = new GameObject(model.name);
            child.transform.SetParent(replica, false);
            child.transform.localPosition = source.InverseTransformPoint(model.transform.position);
            child.transform.localRotation = Quaternion.Inverse(source.rotation) * model.transform.rotation;
            child.transform.localScale = model.transform.lossyScale;
            child.AddComponent<MeshFilter>().sharedMesh = mesh.sharedMesh;
            child.AddComponent<MeshRenderer>().sharedMaterials = model.sharedMaterials;
        }
        return replica;
    }

    private static void Apply(Replica replica, FarmActor state, Transform anchor, bool local, bool created, long now)
    {
        var item = replica.Item;
        var transform = item.transform;
        var changedParent = transform.parent != anchor;
        var carried = state.State.HasFlag(FarmActorState.Carried);
        if (item.TryCast<CarrotBox>() is { } box)
        {
            if (box.Amount != state.Quantity)
                box.SetCarrots(state.Quantity);
            box.IsCarried = carried;
            if (box.PhysicsCollider != null && box.PhysicsCollider.enabled == carried)
                box.PhysicsCollider.enabled = !carried;
        }
        else if (item.TryCast<Robot>() is { } robot)
        {
            var purchased = state.State.HasFlag(FarmActorState.Purchased);
            var sleeping = state.State.HasFlag(FarmActorState.Sleeping);
            if (robot.IsPurchased != purchased || robot.IsSleeping != sleeping)
            {
                robot.IsPurchased = purchased;
                robot.IsSleeping = sleeping;
                robot.SetExpression(purchased && !sleeping ? RobotFaceExpression.Normal : RobotFaceExpression.PowerOff);
            }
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
        else if (item.TryCast<Mandragora>() is { } mandragora)
        {
            mandragora.IsDead = state.State.HasFlag(FarmActorState.Dead);
            mandragora.IsSleeping = state.State.HasFlag(FarmActorState.Sleeping);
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
                transform.SetPositionAndRotation(target, Rotation(state));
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
        foreach (var replica in replicas.Values)
        {
            if (replica.Item == null)
                continue;
            if (replica.ChangedAt != 0)
            {
                var fraction = Math.Clamp((now - replica.ChangedAt) / (float)MotionIntervalMs, 0f, 1f);
                replica.Item.transform.SetPositionAndRotation(Vector3.Lerp(replica.From, Position(replica.State), fraction),
                    Quaternion.Slerp(replica.FromRotation, Rotation(replica.State), fraction));
                if (fraction >= 1f)
                    replica.ChangedAt = 0;
            }
            if (replica.PurchaseUntil != 0 && now >= replica.PurchaseUntil && replica.Item.TryCast<Robot>() is { } robot)
            {
                robot.SetExpression(robot.IsSleeping ? RobotFaceExpression.PowerOff : RobotFaceExpression.Normal);
                replica.PurchaseUntil = 0;
            }
        }
    }

    private static Vector3 Position(FarmActor state) => new(state.Position.X, state.Position.Y, state.Position.Z);
    private static Quaternion Rotation(FarmActor state) => new(state.Rotation.X, state.Rotation.Y, state.Rotation.Z, state.Rotation.W);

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
        if (group != null)
            UnityObject.Destroy(group);
        replicas.Clear();
        ids.Clear();
    }
}
