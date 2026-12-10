extern alias UnityCore;

using HarmonyLib;
using QuadrillionCarrots;
using UnityEngine;
using UnityCore::UnityEngine;
using Random = UnityCore::UnityEngine.Random;
using UnityObject = UnityCore::UnityEngine.Object;

namespace QuadrillionCarrotsCoop;

internal sealed class FarmTools : IDisposable
{
    private readonly WorldService world;
    private readonly TeamFarm farm;
    private readonly Dictionary<(int Player, ToolType Tool), long> nextUse = new();
    private readonly Dictionary<int, long> lastVacuumUse = new();
    private readonly Dictionary<int, GrenadeBurst> bursts = new();
    private readonly Dictionary<int, RemoteThrows> throws = new();
    private readonly Dictionary<int, RakeTarget> rakeTargets = new();
    private readonly Dictionary<IntPtr, (CarrotManagerBurst.DynamicCarrot Root, int Player)> rakedRoots = new();
    private readonly List<(CarrotManagerBurst.DynamicCarrot Root, int Player)> reachedRoots = new();
    private readonly Transform aim;
    private int rakingPlayer;

    private sealed record RakeTarget(CapsuleCollider Collider, PlayerPose Pose);

    private sealed record GrenadeBurst(GrenadeLauncher Tool, Vector3 Eye, Vector3 Direction)
    {
        public int Remaining { get; set; }
        public double NextShot { get; set; }
    }

    private sealed record RemoteThrows(Transform Anchor, List<BoomerangProjectile> Projectiles)
    {
        public bool TurnLeft { get; set; }
    }

    public FarmTools(WorldService world, TeamFarm farm)
    {
        this.world = world;
        this.farm = farm;
        aim = new GameObject("Co-op tool aim").transform;
    }

    public static void Install()
    {
        var harmony = new Harmony("quadrillioncarrots.coop.rake");
        harmony.Patch(AccessTools.Method(typeof(CarrotManagerBurst), "BeginRake"),
            prefix: new HarmonyMethod(typeof(FarmTools), nameof(AimRake)));
        harmony.Patch(AccessTools.Method(typeof(CarrotManagerBurst), "RakeTouchesPlayer"),
            prefix: new HarmonyMethod(typeof(FarmTools), nameof(TestRakeTarget)),
            postfix: new HarmonyMethod(typeof(FarmTools), nameof(DeferRakePickup)));
        harmony.Patch(AccessTools.Method(typeof(CarrotManagerBurst), "CollectRakedCarrots"),
            postfix: new HarmonyMethod(typeof(FarmTools), nameof(FinishRakePickups)));
        TrackTool<Tool>("PlayUseAnimation");
        TrackTool<Tool>("DealDamage");
        TrackTool<CarrotManagerCollection>(nameof(CarrotManagerCollection.Interact));
        TrackTool<CarrotManagerCollection>(nameof(CarrotManagerCollection.InteractTimed));
        TrackTool<CarrotManagerCollection>(nameof(CarrotManagerCollection.Rake));
        TrackTool<GrenadeLauncher>("FireBurstShot");
        TrackTool<Boomerang>("Launch");
        TrackTool<AirStrikeRun>(nameof(AirStrikeRun.Initialize));
        TrackTool<Beacon>("Place");

        void TrackTool<T>(string method) => harmony.Patch(AccessTools.Method(typeof(T), method),
            postfix: new HarmonyMethod(typeof(FarmTools), nameof(TrackToolAction)));
    }

    private static void TrackToolAction() => CoopBehaviour.Active?.TrackHostAction();

    private static void AimRake(CarrotManagerBurst.DynamicCarrot __0, ref Vector3 __2)
    {
        if (CoopBehaviour.Active?.HostFarm?.Tools is not { } tools)
            return;
        if (tools.rakeTargets.TryGetValue(tools.rakingPlayer, out var target))
        {
            tools.rakedRoots[__0.Pointer] = (__0, tools.rakingPlayer);
            __2 = target.Collider.transform.position;
        }
        else
            tools.rakedRoots.Remove(__0.Pointer);
    }

    private static bool TestRakeTarget(ref Collider __0, ref Bounds __1, CarrotManagerBurst.DynamicCarrot __2, out int __state)
    {
        __state = 0;
        if (CoopBehaviour.Active?.HostFarm?.Tools is not { } tools || !tools.rakedRoots.TryGetValue(__2.Pointer, out var root))
            return true;
        __state = root.Player;
        if (!tools.rakeTargets.TryGetValue(root.Player, out var target))
            return false;
        __0 = target.Collider;
        __1 = target.Collider.bounds;
        return true;
    }

    private static void DeferRakePickup(CarrotManagerBurst.DynamicCarrot __2, int __state, ref bool __result)
    {
        if (__state == 0)
            return;
        if (__result)
            CoopBehaviour.Active?.HostFarm?.Tools.reachedRoots.Add((__2, __state));
        // The native loop would collect into the host's inventory. Finish with the guest's after the loop.
        __result = false;
    }

    private static void FinishRakePickups(CarrotManagerBurst __instance)
    {
        if (CoopBehaviour.Active?.HostFarm?.Tools is not { } tools || tools.reachedRoots.Count == 0)
            return;
        try
        {
            foreach (var (root, player) in tools.reachedRoots)
            {
                if (root is { Active: true, IsCollected: false } && root.RakeTool is { } tool && tool != null &&
                    tools.rakeTargets.TryGetValue(player, out var target) &&
                    tools.farm.CollectRakedRoot(player, target.Pose, __instance, root, tool))
                    tools.rakedRoots.Remove(root.Pointer);
            }
        }
        finally
        {
            tools.reachedRoots.Clear();
        }
    }

    public bool TryUse(int player, WorldOrder order, PlayerPose pose, out int quantity)
    {
        quantity = 0;
        var kind = (ToolType)order.Target;
        var now = Environment.TickCount64;
        var key = (player, kind);
        if (kind is not (ToolType.Hands or ToolType.Fork or ToolType.Vacuum or ToolType.Rake or ToolType.Beacon or ToolType.GrenadeLauncher or
            ToolType.Boomerang or ToolType.AirStrike) || now < nextUse.GetValueOrDefault(key) ||
            world.Tools.GetTool(kind) is not { } tool || tool == null || !tool.IsUnlocked)
            return false;

        var stats = tool.Stats;
        var eye = Eye(pose);
        var point = new Vector3(order.Point.X, order.Point.Y, order.Point.Z);
        var rate = tool.GetHarvestRate();
        var minInterval = kind == ToolType.Vacuum ? 25f : 50f;
        var interval = rate > 0 ? Math.Clamp(1000f / rate, minInterval, 5000f) : 250f;
        nextUse[key] = now + (long)Math.Max(interval, tool.Cooldown * 1000f);
        if (kind is ToolType.GrenadeLauncher or ToolType.Boomerang or ToolType.AirStrike)
            return point.sqrMagnitude is >= 0.98f and <= 1.02f && TryLaunch(player, tool, eye, point.normalized);

        var offset = point - eye;
        var reach = Math.Clamp(stats.Reach + stats.Radius + 0.5f, 2f, kind == ToolType.Hands ? 5f : 40f);
        if (offset.sqrMagnitude > reach * reach ||
            Physics.Linecast(eye, Vector3.MoveTowards(point, eye, 0.15f), (int)tool._castMask, QueryTriggerInteraction.Ignore))
        {
            nextUse.Remove(key);
            return false;
        }

        if (tool.TryCast<Beacon>() is { } beacon)
            return beacon.TryPlace(point);
        if (kind == ToolType.Rake)
            return TryRake(player, tool, point, pose);

        var previous = tool._camera;
        var direction = offset.sqrMagnitude > 0.01f ? offset.normalized : Quaternion.Euler(0, pose.Yaw, 0) * Vector3.forward;
        aim.SetPositionAndRotation(eye, Quaternion.LookRotation(direction));
        var before = world.Statistics.CarrotsCollected;
        bool used;
        var ticks = 1;
        if (kind == ToolType.Vacuum && rate > 0f)
        {
            var prev = lastVacuumUse.GetValueOrDefault(player);
            lastVacuumUse[player] = now;
            if (prev > 0 && now - prev is >= 45 and <= 400)
                ticks = Math.Clamp((int)Math.Round(((now - prev) / 1000f) * rate), 1, 5);
        }
        used = false;
        try
        {
            tool._camera = aim;
            var damage = tool.GetDamage();
            for (var t = 0; t < ticks; t++)
            {
                if (!world.Carrots.Interact(point, tool.DamageQueryRadius, damage, stats.DamageCurveExponent, tool, stats.CanPickup))
                    break;
                used = true;
            }
            if (kind is ToolType.Hands or ToolType.Fork or ToolType.Vacuum or ToolType.Rake)
                used |= HitMandragoras(tool, point, eye);
        }
        finally
        {
            tool._camera = previous;
        }
        quantity = (int)Math.Clamp(world.Statistics.CarrotsCollected - before, 0L, int.MaxValue);
        if (used && kind == ToolType.Hands)
            farm.Roots.InvalidateHealthCache();
        return used || quantity > 0;
    }

    private bool TryRake(int player, Tool tool, Vector3 point, PlayerPose pose)
    {
        if (!rakeTargets.ContainsKey(player))
        {
            var body = world.Player.Collider.TryCast<CapsuleCollider>();
            var node = new GameObject("Co-op rake target") { layer = 2 };
            var collider = node.AddComponent<CapsuleCollider>();
            collider.center = body != null ? body.transform.TransformPoint(body.center) - world.Player.transform.position : Vector3.up * 0.9f;
            collider.height = body != null ? body.height : 1.8f;
            collider.radius = body != null ? body.radius : 0.35f;
            collider.isTrigger = true;
            collider.excludeLayers = ~0;
            collider.transform.position = new Vector3(pose.X, pose.Y, pose.Z);
            rakeTargets.Add(player, new RakeTarget(collider, pose));
        }
        Move(player, pose);
        rakingPlayer = player;
        try
        {
            return world.Carrots.Rake(point, tool.DamageQueryRadius, tool);
        }
        finally
        {
            rakingPlayer = 0;
        }
    }

    private bool HitMandragoras(Tool tool, Vector3 point, Vector3 eye)
    {
        var hit = false;
        var radius = Math.Max(tool.DamageQueryRadius + 0.65f, 1.5f);
        var damage = tool.GetDamage();
        if (damage <= 0)
            return false;
        foreach (var mandragora in world._mandragoras.Values)
        {
            if (mandragora == null || !mandragora.isActiveAndEnabled || mandragora.IsDead || mandragora.IsCollected ||
                mandragora.SpawnField is { IsUnlocked: false } or { IsDemoLocked: true })
                continue;
            var location = mandragora.InteractPosition;
            if ((location - point).sqrMagnitude > radius * radius ||
                Physics.Linecast(eye, Vector3.MoveTowards(location, eye, 0.15f), (int)tool._castMask, QueryTriggerInteraction.Ignore))
                continue;
            var wasSleeping = mandragora.IsSleeping;
            if (mandragora.ReceiveDamage(damage) > 0 || (wasSleeping && !mandragora.IsSleeping))
            {
                hit = true;
                farm.Actors.RefreshNow();
            }
        }
        return hit;
    }

    public void Move(int player, PlayerPose pose)
    {
        if (throws.TryGetValue(player, out var flight))
            flight.Anchor.position = Eye(pose);
        if (rakeTargets.TryGetValue(player, out var rake) && rake.Pose != pose && rake.Collider != null)
        {
            rakeTargets[player] = rake with { Pose = pose };
            rake.Collider.transform.position = new Vector3(pose.X, pose.Y, pose.Z);
        }
    }

    public void Update()
    {
        foreach (var (pointer, entry) in rakedRoots)
        {
            if (!entry.Root.Active || entry.Root.IsCollected || entry.Root.RakeTool == null)
                rakedRoots.Remove(pointer);
        }
        foreach (var (player, burst) in bursts)
        {
            if (Time.timeAsDouble < burst.NextShot)
                continue;
            if (!FireGrenade(burst.Tool, burst.Eye, burst.Direction) || --burst.Remaining == 0)
                bursts.Remove(player);
            else
                burst.NextShot = Time.timeAsDouble + burst.Tool._burstShotInterval;
        }
    }

    private bool TryLaunch(int player, Tool tool, Vector3 eye, Vector3 direction)
    {
        if (tool.TryCast<GrenadeLauncher>() is { } launcher)
        {
            if (bursts.ContainsKey(player) || !FireGrenade(launcher, eye, direction))
                return false;
            if (launcher.Stats.BurstShotCount > 1)
                bursts.Add(player, new GrenadeBurst(launcher, eye, direction)
                {
                    Remaining = launcher.Stats.BurstShotCount - 1,
                    NextShot = Time.timeAsDouble + launcher._burstShotInterval
                });
            return true;
        }
        if (tool.TryCast<Boomerang>() is { } boomerang)
            return ThrowBoomerang(player, boomerang, eye, direction);
        return tool.TryCast<AirStrike>() is { } airStrike && CallAirStrike(airStrike, eye, direction);
    }

    private bool FireGrenade(GrenadeLauncher launcher, Vector3 eye, Vector3 direction)
    {
        if (launcher == null || launcher._projectilePrefab == null ||
            !launcher.TryGetSpawnPosition(eye, eye + direction * 0.5f, out var spawn))
            return false;
        var spread = launcher.Stats.SpreadAngle * launcher.Stats.SpreadMultiplier;
        var deviation = Random.insideUnitCircle * spread;
        var rotation = Quaternion.LookRotation(direction) * Quaternion.Euler(deviation.x, deviation.y, 0);
        var projectile = world.Pool.Get(launcher._projectilePrefab);
        projectile.transform.SetPositionAndRotation(spawn, rotation);
        var velocity = rotation * Vector3.forward * launcher.Stats.GrenadeLaunchSpeed + Vector3.up * launcher._arcBoost;
        projectile.Launch(velocity, launcher);
        return true;
    }

    private bool ThrowBoomerang(int player, Boomerang tool, Vector3 eye, Vector3 direction)
    {
        var prefab = tool._projectilePrefab;
        if (prefab == null || !prefab.TryGetSpawnPosition(new Ray(eye, direction), 1f, out var spawn))
            return false;
        if (!throws.TryGetValue(player, out var flight))
        {
            flight = new RemoteThrows(new GameObject("Co-op boomerang return point").transform, new List<BoomerangProjectile>());
            throws.Add(player, flight);
        }
        flight.Projectiles.RemoveAll(item => item == null || !item.isActiveAndEnabled || item._target != flight.Anchor);
        if (flight.Projectiles.Count >= tool.Stats.BoomerangAmount)
            return false;
        flight.Anchor.position = eye;
        var projectile = world.Pool.Get(prefab);
        projectile.Launch(tool, flight.Anchor, spawn, direction, world.Pool, flight.TurnLeft);
        flight.TurnLeft = !flight.TurnLeft;
        flight.Projectiles.Add(projectile);
        return true;
    }

    private static bool CallAirStrike(AirStrike tool, Vector3 eye, Vector3 direction)
    {
        direction.y = 0;
        if (tool._planePrefab == null || tool._bombPrefab == null || direction.sqrMagnitude < 0.01f ||
            !tool.HasOpenSky(eye, tool._bombPrefab.gameObject.layer))
            return false;
        var run = new GameObject("Co-op air strike").AddComponent<AirStrikeRun>();
        run.Initialize(tool, tool._planePrefab, tool._bombPrefab, eye, direction.normalized, tool._altitude, tool._speed,
            tool._approachDistance, tool._modelRotation, tool._bombStaggerDelay, tool._bombScatter, tool._bombForwardVelocityMultiplier,
            tool._engineFadeInDuration, tool._activationDelay, tool._activationSound);
        return true;
    }

    public void RemovePlayer(int player)
    {
        foreach (var key in nextUse.Keys)
        {
            if (key.Player == player)
                nextUse.Remove(key);
        }
        lastVacuumUse.Remove(player);
        bursts.Remove(player);
        if (rakeTargets.Remove(player, out var rake) && rake.Collider != null)
            UnityObject.Destroy(rake.Collider.gameObject);
        if (throws.Remove(player, out var flight))
        {
            foreach (var projectile in flight.Projectiles)
            {
                if (projectile != null && projectile.isActiveAndEnabled && projectile._target == flight.Anchor)
                    projectile.Release();
            }
            if (flight.Anchor != null)
                UnityObject.Destroy(flight.Anchor.gameObject);
        }
    }

    public void Dispose()
    {
        foreach (var player in throws.Keys)
            RemovePlayer(player);
        foreach (var player in rakeTargets.Keys)
            RemovePlayer(player);
        if (aim != null)
            UnityObject.Destroy(aim.gameObject);
    }

    private static Vector3 Eye(PlayerPose pose) => new(pose.X, pose.Y + 1.3f, pose.Z);
}
