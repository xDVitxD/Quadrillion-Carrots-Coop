extern alias UnityCore;

using QuadrillionCarrots;
using UnityEngine;
using UnityCore::UnityEngine;

namespace QuadrillionCarrotsCoop;

internal sealed class NativePlot
{
    private const float ShareRadius = 7f;
    private const float HostRadius = 32f;
    private readonly WorldService world;
    private readonly PlayerPose origin;
    private readonly Carrot[] carrots;

    private readonly record struct Carrot(CarrotManagerBurst Manager, Vector2Int Chunk, int PersistentId,
        int FieldId, BedPosition Position, int Slot);

    private NativePlot(WorldService world, PlayerPose origin, Carrot[] carrots)
    {
        this.world = world;
        this.origin = origin;
        this.carrots = carrots;
        Positions = carrots.Select(carrot => carrot.Position).ToArray();
    }

    public BedPosition[] Positions { get; }

    public static NativePlot? Create(WorldService world, PlayerPose pose, bool singleField = true)
    {
        var candidates = new Il2CppSystem.Collections.Generic.List<CarrotManagerBurst.CarrotId>();
        var found = new List<Carrot>();
        var center = new Vector3(pose.X, pose.Y, pose.Z);
        foreach (var manager in world.Carrots._items)
        {
            if (manager == null || !manager._isReady)
                continue;

            candidates.Clear();
            manager.CollectCarrotsInRadius(center, ShareRadius, ShareRadius * ShareRadius, candidates, useHeight: true);
            foreach (var candidate in candidates)
            {
                var chunk = candidate.Chunk;
                var slot = candidate.Index;
                var field = chunk.FieldId[slot];
                if (chunk.Health[slot] <= 0 || !IsOpenField(world, field))
                    continue;

                var position = ReadPosition(chunk, slot);
                var id = chunk.PersistentId[slot];
                if (id >= 0 && !manager._collectedCarrots.Contains(id) && position.IsValid &&
                    position.DistanceSquared(pose) <= ShareRadius * ShareRadius)
                    found.Add(new Carrot(manager, chunk.Coordinate, id, field, position, slot));
            }
        }

        if (found.Count == 0)
            return null;
        var ordered = found.OrderBy(carrot => carrot.Position.DistanceSquared(pose)).ToArray();
        var nearestField = ordered[0].FieldId;
        var selected = ordered.Where(carrot => !singleField || carrot.FieldId == nearestField)
            .DistinctBy(carrot => (carrot.Manager.Pointer, carrot.PersistentId)).Take(SharedBed.Size).ToArray();
        return new NativePlot(world, pose, selected);
    }

    public bool IsLocal(WorldService? activeWorld, PlayerPose? host) => activeWorld?.Pointer == world.Pointer &&
        host is { } pose && pose.Scene == origin.Scene && new BedPosition(origin.X, origin.Y, origin.Z).DistanceSquared(pose) <= HostRadius * HostRadius;

    public bool CanHarvest => CanHarvestWithSpace(world.Inventory.CanCollectCarrots());

    public bool CanHarvestWithSpace(bool hasSpace) => hasSpace && ReadHands(world) != null;

    public ushort FindUnavailable(SharedBed bed)
    {
        var mask = 0;
        for (var index = 0; index < carrots.Length; index++)
        {
            if (bed.IsAvailable(index) && !TryLocate(index, out _, out _))
                mask |= 1 << index;
        }
        return (ushort)mask;
    }

    public bool TryHarvest(int index, PlayerPose pose)
    {
        var hands = ReadHands(world);
        if (hands == null || !world.Inventory.CanCollectCarrots() || !TryLocate(index, out var chunk, out var slot))
            return false;

        var carrot = carrots[index];
        var field = world.Fields[carrot.FieldId];
        if (field.RequiresCollectionLineOfSight && CarrotManagerBurst.IsCollectionBlocked(
            new Vector3(pose.X, pose.Y + 1.3f, pose.Z), new Vector3(carrot.Position.X, carrot.Position.Y, carrot.Position.Z),
            carrot.FieldId, false, world.Fields, new Il2CppSystem.Nullable<Vector3>()))
            return false;

        var count = world.Statistics.CarrotsCollected;
        var inventory = world.Inventory.Carrots.Value;
        // The normal pickup path removes this one persistent root and records it in the host save.
        carrot.Manager.RemoveCarrotAt(chunk, slot, addForce: false, hands);
        return carrot.Manager._collectedCarrots.Contains(carrot.PersistentId) && world.Statistics.CarrotsCollected == count + 1 &&
            (world.Inventory.SpawnBox || world.Inventory.Carrots.Value == inventory + 1);
    }

    private static Tool? ReadHands(WorldService world)
    {
        if (!world.IsLoaded || world.IsLoading || world.IsPaused || Game.State?.IsTransitioning != false)
            return null;

        var hands = world.Tools.GetTool(ToolType.Hands);
        return hands != null && hands.IsUnlocked && hands.Stats.CanPickup ? hands : null;
    }

    private bool TryLocate(int index, out CarrotManagerBurst.Chunk chunk, out int slot)
    {
        var carrot = carrots[index];
        chunk = null!;
        slot = -1;
        if (carrot.Manager == null || !carrot.Manager._isReady || !IsOpenField(world, carrot.FieldId) ||
            carrot.Manager._collectedCarrots.Contains(carrot.PersistentId) ||
            !carrot.Manager._chunks.TryGetValue(carrot.Chunk, out chunk) || chunk == null)
            return false;

        // Chunks can move a different carrot into a removed slot. Follow the save ID, never the old index.
        var ids = chunk.PersistentId;
        var length = ids.Length;
        slot = carrot.Slot;
        if (slot >= length || ids[slot] != carrot.PersistentId)
        {
            for (slot = 0; slot < length && ids[slot] != carrot.PersistentId; slot++) { }
            if (slot == length)
                return false;
            carrots[index] = carrot with { Slot = slot };
        }
        return chunk.Health[slot] > 0f && chunk.FieldId[slot] == carrot.FieldId && ReadPosition(chunk, slot) == carrot.Position;
    }

    private static BedPosition ReadPosition(CarrotManagerBurst.Chunk chunk, int slot)
    {
        var position = chunk.QueryPositions[slot];
        return new BedPosition(position.x, position.y, position.z);
    }

    private static bool IsOpenField(WorldService world, int id) => id >= 0 && id < world.Fields.Count &&
        world.Fields[id] is { IsUnlocked: true, IsDemoLocked: false };
}
