using System.Numerics;

namespace QuadrillionCarrotsCoop;

internal readonly record struct BedPosition(float X, float Y, float Z)
{
    public bool IsValid => PresencePacket.IsPosition(X) && PresencePacket.IsPosition(Y) && PresencePacket.IsPosition(Z);

    public float DistanceSquared(PlayerPose pose)
    {
        var x = X - pose.X;
        var y = Y - pose.Y;
        var z = Z - pose.Z;
        return x * x + y * y + z * z;
    }
}

internal readonly record struct HarvestRequest(int Sequence, int BedId, int CarrotIndex);

internal sealed record SharedBed(int Id, int Scene, BedPosition[] Positions, ushort Harvested = 0)
{
    public const int Columns = 4;
    public const int Rows = 3;
    public const int Size = Columns * Rows;
    private const float Reach = 2.25f;

    public int Remaining => Positions.Length - BitOperations.PopCount((uint)Harvested);

    public bool IsAvailable(int index) => index >= 0 && index < Positions.Length && (Harvested & (1 << index)) == 0;

    public bool CanHarvest(int index, PlayerPose pose) => Scene == pose.Scene && IsAvailable(index) &&
        Positions[index].DistanceSquared(pose) <= Reach * Reach;

    public int FindNearest(PlayerPose pose)
    {
        if (pose.Scene != Scene)
            return -1;

        var nearest = -1;
        var bestDistance = Reach * Reach;
        for (var index = 0; index < Positions.Length; index++)
        {
            if (!IsAvailable(index))
                continue;
            var distance = Positions[index].DistanceSquared(pose);
            if (distance > bestDistance)
                continue;
            bestDistance = distance;
            nearest = index;
        }
        return nearest;
    }
}
