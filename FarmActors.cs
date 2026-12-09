extern alias UnityCore;

using QuadrillionCarrots;
using QuadrillionCarrots.AI;
using HarmonyLib;
using UnityEngine;
using UnityCore::UnityEngine;
using Rotation = System.Numerics.Quaternion;
using UnityObject = UnityCore::UnityEngine.Object;

namespace QuadrillionCarrotsCoop;

internal sealed class FarmActors : IDisposable
{
    private readonly WorldService world;
    private readonly Func<int> nextId;
    private readonly Dictionary<int, (int Id, Component Item)> actorsByInstance = new();
    private readonly Dictionary<int, Component> actorsById = new();
    private readonly Dictionary<int, Carry> carried = new();
    private readonly Dictionary<IntPtr, (Component Item, FarmActorKind Kind, byte Type)> effects = new();
    private FarmActor[] snapshots = Array.Empty<FarmActor>();
    private long nextCapture;

    private sealed record Carry(int Actor, Component Item, Transform Anchor)
    {
        public PlayerPose Pose { get; set; }
        public bool Placing { get; set; }
    }

    public FarmActors(WorldService world, Func<int> nextId)
    {
        this.world = world;
        this.nextId = nextId;
    }

    public static void Install()
    {
        var harmony = new Harmony("quadrillioncarrots.coop.effects");
        Track<GrenadeProjectile>(nameof(GrenadeProjectile.Launch), nameof(GrenadeLaunched));
        Track<BoomerangProjectile>(nameof(BoomerangProjectile.Launch), nameof(BoomerangLaunched));
        Track<AirStrikeRun>("SpawnPlane", nameof(PlaneSpawned));
        Track<Robot>(nameof(Robot.TryCarry), nameof(TrackRobotMotion));
        Track<Robot>(nameof(Robot.TryPlace), nameof(TrackRobotMotion));
        Track<Robot>(nameof(Robot.Interact), nameof(TrackInteraction));
        Track<CarrotBox>(nameof(CarrotBox.Interact), nameof(TrackInteraction));
        Track<SellPoint>(nameof(SellPoint.Interact), nameof(TrackInteraction));
        Track<Gate>(nameof(Gate.Interact), nameof(TrackInteraction));
        Track<ToolPickup>(nameof(ToolPickup.Interact), nameof(TrackInteraction));
        Track<ToolPurchaseSlot>(nameof(ToolPurchaseSlot.Interact), nameof(TrackInteraction));
        Track<Key>(nameof(Key.Interact), nameof(TrackInteraction));
        Track<FieldKeyPillar>(nameof(FieldKeyPillar.Interact), nameof(TrackInteraction));
        Track<TeleportStone>(nameof(TeleportStone.Interact), nameof(TrackInteraction));
        Track<ChainStone>(nameof(ChainStone.Interact), nameof(TrackInteraction));
        Track<TeleportPurchasable>(nameof(TeleportPurchasable.Interact), nameof(TrackInteraction));
        Track<Mandragora>(nameof(Mandragora.Interact), nameof(TrackInteraction));

        void Track<T>(string method, string callback) => harmony.Patch(AccessTools.Method(typeof(T), method),
            postfix: new HarmonyMethod(typeof(FarmActors), callback));
    }

    private static void TrackInteraction() => CoopBehaviour.Active?.TrackHostAction();

    private static void TrackRobotMotion(bool __result)
    {
        if (__result)
            TrackInteraction();
    }

    private static void GrenadeLaunched(GrenadeProjectile __instance, Tool __1) =>
        CoopBehaviour.Active?.HostActors?.TrackEffect(__instance, FarmActorKind.Grenade, (byte)(__1?.Type == ToolType.AirStrike ? 1 : 0));

    private static void BoomerangLaunched(BoomerangProjectile __instance) =>
        CoopBehaviour.Active?.HostActors?.TrackEffect(__instance._visual != null ? __instance._visual : __instance.transform, FarmActorKind.Boomerang);

    private static void PlaneSpawned(AirStrikeRun __instance)
    {
        var children = __instance.transform;
        if (children.childCount > 0)
            CoopBehaviour.Active?.HostActors?.TrackEffect(children.GetChild(0), FarmActorKind.Plane);
    }

    private void TrackEffect(Component item, FarmActorKind kind, byte type = 0)
    {
        if (actorsByInstance.Remove(item.GetInstanceID(), out var previous))
            actorsById.Remove(previous.Id);
        effects[item.Pointer] = (item, kind, type);
        nextCapture = 0;
    }

    public FarmActor[] Capture(int player, PlayerPose pose, long now)
    {
        if (now >= nextCapture)
        {
            nextCapture = now + 75;
            foreach (var (id, carry) in carried)
            {
                if (carry.Item == null || (carry.Placing && carry.Item is Robot { IsCarried: false }))
                    Release(id, carry);
            }
            var items = new List<FarmActor>();
            var seen = new HashSet<int>();
            foreach (var box in world.CarrotBoxes)
            {
                if (box != null && box.gameObject.activeInHierarchy)
                    Add(box, FarmActorKind.Box, 0, box.IsCarried ? FarmActorState.Carried : 0, box.Amount);
            }
            foreach (var robot in world.Robots)
            {
                if (robot == null || !robot.gameObject.activeInHierarchy)
                    continue;
                var state = (robot.IsCarried ? FarmActorState.Carried : 0) | (robot.IsPurchased ? FarmActorState.Purchased : 0) |
                    (robot.IsSleeping ? FarmActorState.Sleeping : 0);
                Add(robot, FarmActorKind.Robot, (byte)robot.Type, state, robot.CarriedBoxCount);
            }
            foreach (var key in world.Keys)
            {
                if (key != null && !key._collected && key.gameObject.activeInHierarchy)
                    Add(key, FarmActorKind.Key, 0, 0, 0);
            }
            foreach (var mandragora in world._mandragoras.Values)
            {
                if (mandragora != null && !mandragora.IsCollected && mandragora.gameObject.activeInHierarchy)
                {
                    var state = mandragora.IsDead ? FarmActorState.Dead : mandragora.IsSleeping ? FarmActorState.Sleeping : 0;
                    Add(mandragora, FarmActorKind.Mandragora, 0, state, 0);
                }
            }
            if (world.Tools.GetTool(ToolType.Beacon)?.TryCast<Beacon>() is { IsPlaced: true } beacon && beacon._placedBeacon != null)
                Add(beacon._placedBeacon.transform, FarmActorKind.Beacon, 0, 0, 0);
            foreach (var (pointer, effect) in effects)
            {
                if (effect.Item == null || !effect.Item.gameObject.activeInHierarchy)
                    effects.Remove(pointer);
                else
                    Add(effect.Item, effect.Kind, effect.Type, 0, 0);
            }
            foreach (var (instance, entry) in actorsByInstance)
            {
                if (!seen.Contains(instance))
                {
                    actorsByInstance.Remove(instance);
                    actorsById.Remove(entry.Id);
                }
            }
            snapshots = items.ToArray();

            void Add(Component actor, FarmActorKind kind, byte type, FarmActorState state, int quantity)
            {
                var instance = actor.GetInstanceID();
                if (!seen.Add(instance))
                    return;
                if (!actorsByInstance.TryGetValue(instance, out var entry))
                {
                    entry = (nextId(), actor);
                    actorsByInstance.Add(instance, entry);
                    actorsById.Add(entry.Id, actor);
                }
                var owner = carried.FirstOrDefault(pair => pair.Value.Actor == entry.Id && !pair.Value.Placing).Key;
                var position = actor.transform.position;
                var rotation = actor.transform.rotation;
                var snapshot = new FarmActor(entry.Id, kind, type, state, owner, quantity,
                    new BedPosition(position.x, position.y, position.z), new Rotation(rotation.x, rotation.y, rotation.z, rotation.w));
                if (snapshot.IsValid)
                    items.Add(snapshot);
            }
        }

        return snapshots.Where(item => item.Owner == player || item.Position.DistanceSquared(pose) <= 96 * 96)
            .OrderBy(item => item.Owner == player ? 0 : item.Position.DistanceSquared(pose))
            .Take(SharedWorldPacket.MaxActors).ToArray();
    }

    public void Move(int player, PlayerPose pose)
    {
        if (!carried.TryGetValue(player, out var carry))
            return;
        carry.Pose = pose;
        if (!carry.Placing)
        {
            var rotation = Quaternion.Euler(0, pose.Yaw, 0);
            carry.Anchor.SetPositionAndRotation(Position(pose) + Vector3.up * 1.05f + rotation * Vector3.forward * 0.75f, rotation);
        }
    }

    public bool TryInteract(int player, WorldOrder order, PlayerPose pose)
    {
        if (order.Action is WorldAction.DropBox or WorldAction.PlaceRobot)
        {
            if (!carried.TryGetValue(player, out var carry) || carry.Actor != order.Target || carry.Item == null || carry.Placing)
                return false;
            if (order.Action == WorldAction.DropBox && carry.Item is CarrotBox box)
            {
                var rotation = Quaternion.Euler(0, pose.Yaw, 0);
                var destination = Position(pose) + Vector3.up * 0.5f + rotation * Vector3.forward;
                if (box.OverlapsEnvironment(destination, rotation, world.Inventory.BoxDropMask))
                    return false;
                box.Drop(destination, rotation);
            }
            else if (order.Action == WorldAction.PlaceRobot && carry.Item is Robot robot)
            {
                var point = new Vector3(order.Point.X, order.Point.Y, order.Point.Z);
                var eye = Position(pose) + Vector3.up * 1.3f;
                var mask = world.Inventory.BoxDropMask;
                var ray = new Ray(point + Vector3.up * 0.4f, Vector3.down);
                if ((point - eye).sqrMagnitude > 81f || robot.IsPickupAnimating ||
                    Physics.Linecast(eye, Vector3.MoveTowards(point, eye, 0.2f), mask, QueryTriggerInteraction.Ignore) ||
                    !Physics.Raycast(ray, out var support, 0.8f, mask, QueryTriggerInteraction.Ignore) ||
                    (support.point - point).sqrMagnitude > 0.09f || !robot.TryPlace(ray, 0.8f, mask))
                    return false;
                carry.Placing = true;
                nextCapture = 0;
                return true;
            }
            else
                return false;
            Release(player, carry);
            return true;
        }

        if (!actorsById.TryGetValue(order.Target, out var actor) || actor == null || !actor.gameObject.activeInHierarchy)
            return false;
        if (order.Action == WorldAction.TakeKey && actor is Key key && world.Keys.Contains(key) &&
            NativeWorldCatalog.IsNear(pose, key.InteractPosition) && world.Player != null && key.CanInteract(world.Player.gameObject))
        {
            var before = world.Inventory.Keys.Value;
            key.Interact(new InteractionData(world.Player.gameObject, default));
            world.Inventory.FinishPickupAnimations();
            nextCapture = 0;
            return world.Inventory.Keys.Value > before;
        }
        if (order.Action == WorldAction.TakeMandragora && actor is Mandragora mandragora && !mandragora.IsCollected &&
            NativeWorldCatalog.IsNear(pose, mandragora.InteractPosition) && world.Player != null && mandragora.CanInteract(world.Player.gameObject))
        {
            var before = world.Inventory.Mandragoras.Value;
            mandragora.Interact(new InteractionData(world.Player.gameObject, default));
            world.Inventory.FinishPickupAnimations();
            nextCapture = 0;
            return world.Inventory.Mandragoras.Value > before;
        }
        if (order.Action == WorldAction.BuyRobot && actor is Robot shop && world.Robots.Contains(shop) &&
            !shop.IsPurchased && NativeWorldCatalog.IsNear(pose, shop.InteractPosition) && world.Player != null && shop.CanInteract(world.Player.gameObject))
        {
            shop.Interact(new InteractionData(world.Player.gameObject, default));
            nextCapture = 0;
            return shop.IsPurchased;
        }
        if (carried.ContainsKey(player))
            return false;
        if (order.Action == WorldAction.TakeBox && actor is CarrotBox crate && world.CarrotBoxes.Contains(crate) &&
            !crate.IsCarried && !crate.IsBeingPickedUp && NativeWorldCatalog.IsNear(pose, crate.InteractPosition))
        {
            var holder = StartCarry(player, order.Target, crate, pose);
            crate.Carry(holder.Anchor, animate: false);
            return true;
        }
        if (order.Action == WorldAction.CarryRobot && actor is Robot worker && world.Robots.Contains(worker) && worker.IsPurchased &&
            worker.CanBeCarried && !worker.IsCarried && NativeWorldCatalog.IsNear(pose, worker.InteractPosition))
        {
            var holder = StartCarry(player, order.Target, worker, pose);
            if (worker.TryCarry(holder.Anchor))
                return true;
            Release(player, holder);
        }
        return false;
    }

    public int SellBox(int player, SellPoint station)
    {
        if (!carried.TryGetValue(player, out var carry) || carry.Item is not CarrotBox box || box == null || box.Amount <= 0)
            return 0;

        var quantity = box.Amount;
        // Native station sales take loose boxes.
        var sold = false;
        box.IsCarried = false;
        try
        {
            sold = station.TrySellBox(box);
        }
        finally
        {
            if (!sold && box != null)
                box.IsCarried = true;
        }
        if (!sold)
            return 0;

        Release(player, carry);
        actorsById.Remove(carry.Actor);
        return quantity;
    }

    public void RemovePlayer(int player)
    {
        if (!carried.TryGetValue(player, out var carry))
            return;
        if (carry.Item is CarrotBox box && box != null)
            box.Drop(Position(carry.Pose) + Vector3.up * 0.5f, Quaternion.Euler(0, carry.Pose.Yaw, 0));
        else if (carry.Item is Robot robot && robot != null && !carry.Placing)
            robot.CancelCarry();
        Release(player, carry);
    }

    public void Dispose()
    {
        foreach (var player in carried.Keys)
            RemovePlayer(player);
    }

    private Carry StartCarry(int player, int id, Component item, PlayerPose pose)
    {
        var carry = new Carry(id, item, new GameObject("Co-op carry point").transform);
        carried.Add(player, carry);
        Move(player, pose);
        nextCapture = 0;
        return carry;
    }

    private void Release(int player, Carry carry)
    {
        carried.Remove(player);
        if (carry.Anchor != null)
        {
            if (carry.Item != null && carry.Item.transform.parent == carry.Anchor)
                carry.Item.transform.SetParent(null, true);
            UnityObject.Destroy(carry.Anchor.gameObject);
        }
        nextCapture = 0;
    }

    private static Vector3 Position(PlayerPose pose) => new(pose.X, pose.Y, pose.Z);
}
