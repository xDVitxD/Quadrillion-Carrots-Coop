using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace QuadrillionCarrotsCoop;

internal readonly record struct PlayerPose(int Scene, float X, float Y, float Z, float Yaw);
internal readonly record struct ZoneSnapshot(int Scene, Guid Catalog, ulong Unlocked);
// Values match the game's ToolType, without making the wire format depend on the game assemblies.
internal enum AvatarTool : byte { Hands, Fork, Vacuum, GrenadeLauncher, AirStrike, DroneSwarm, Rake, Boomerang, Beacon }
internal readonly record struct AvatarEquipment(AvatarTool Tool, sbyte Pitch)
{
    public bool IsValid => (byte)Tool <= (byte)AvatarTool.Beacon && Pitch is >= -90 and <= 90 &&
        (Tool != AvatarTool.Hands || Pitch == 0);
}

internal readonly record struct PlayerSnapshot(PlayerPose? Pose, long CarrotsCollected,
    long SharedCarrotsCollected = 0, int LastHarvestRequest = 0, AvatarEquipment Equipment = default, byte AvatarColor = 0)
{
    public long TotalCarrotsCollected => PresencePacket.AddCounts(CarrotsCollected, SharedCarrotsCollected);
}

internal static class PresencePacket
{
    private const int PoseSize = sizeof(int) + 4 * sizeof(float);
    private const int PlayerSize = PoseSize + sizeof(long);
    private const int EquipmentSize = sizeof(byte) + sizeof(sbyte);
    internal const int AvatarRosterSize = EquipmentSize + sizeof(byte);
    private const int RequestSize = 2 * sizeof(int) + sizeof(byte);
    private const int SaleSize = 3 * sizeof(int);
    private const int RosterHeaderSize = sizeof(byte) + sizeof(long);
    private const int RosterEntryOverhead = sizeof(int) + sizeof(long) + sizeof(int);
    internal const int BedHeaderSize = 2 * sizeof(int) + sizeof(ushort);
    internal const int PositionSize = 3 * sizeof(float);
    private const int BedSize = BedHeaderSize + SharedBed.Size * PositionSize;
    private const int ZoneMaskOffset = sizeof(int) + 16;
    private const int ZoneSize = ZoneMaskOffset + sizeof(ulong);

    public static byte[] EncodePlayer(PlayerSnapshot player, HarvestRequest request = default)
        => EncodePlayer(player, request, null);

    public static byte[] EncodePlayer(PlayerSnapshot player, HarvestRequest request, int? ping, SaleRequest? sale = null,
        UpgradeRequest? upgrade = null, bool equipment = false)
    {
        var playerSize = PlayerSize + (equipment ? EquipmentSize : 0);
        var packet = new byte[playerSize + RequestSize + (ping.HasValue ? sizeof(int) : 0) + (sale.HasValue ? SaleSize : 0) +
            (upgrade.HasValue ? FarmUpgradePacket.RequestSize : 0)];
        WritePlayer(packet, player, equipment);
        var harvest = packet.AsSpan(playerSize);
        BinaryPrimitives.WriteInt32LittleEndian(harvest, request.Sequence);
        BinaryPrimitives.WriteInt32LittleEndian(harvest[sizeof(int)..], request.BedId);
        harvest[2 * sizeof(int)] = (byte)request.CarrotIndex;
        var data = harvest[RequestSize..];
        if (ping is { } sequence)
        {
            BinaryPrimitives.WriteInt32LittleEndian(data, sequence);
            data = data[sizeof(int)..];
        }
        if (sale is { } order)
        {
            BinaryPrimitives.WriteInt32LittleEndian(data, order.Sequence);
            BinaryPrimitives.WriteInt32LittleEndian(data[sizeof(int)..], order.FarmId);
            BinaryPrimitives.WriteInt32LittleEndian(data[(2 * sizeof(int))..], order.StationId);
            data = data[SaleSize..];
        }
        if (upgrade is { } purchase)
            FarmUpgradePacket.WriteRequest(data, purchase);
        return packet;
    }

    public static byte[] EncodeRoster(IReadOnlyDictionary<int, PlayerSnapshot> players, long roomCarrotsCollected,
        SharedBed? bed = null, ZoneSnapshot? zones = null, bool equipment = false)
    {
        var playerSize = PlayerSize + (equipment ? EquipmentSize : 0);
        var entrySize = RosterEntryOverhead + PlayerSize + (equipment ? AvatarRosterSize : 0);
        var packet = new byte[RosterHeaderSize + players.Count * entrySize +
            (bed == null ? 0 : BedSize) + (zones == null ? 0 : ZoneSize)];
        packet[0] = (byte)players.Count;
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(1), roomCarrotsCollected);
        var entries = packet.AsSpan(RosterHeaderSize);
        foreach (var (id, player) in players)
        {
            BinaryPrimitives.WriteInt32LittleEndian(entries, id);
            WritePlayer(entries[sizeof(int)..], player, equipment);
            BinaryPrimitives.WriteInt64LittleEndian(entries[(sizeof(int) + playerSize)..], player.SharedCarrotsCollected);
            BinaryPrimitives.WriteInt32LittleEndian(entries[(sizeof(int) + playerSize + sizeof(long))..], player.LastHarvestRequest);
            if (equipment)
                entries[entrySize - 1] = player.AvatarColor;
            entries = entries[entrySize..];
        }
        if (bed != null)
        {
            WriteBed(entries, bed);
            entries = entries[BedSize..];
        }
        if (zones is { } snapshot)
        {
            BinaryPrimitives.WriteInt32LittleEndian(entries, snapshot.Scene);
            snapshot.Catalog.TryWriteBytes(entries[sizeof(int)..ZoneMaskOffset]);
            BinaryPrimitives.WriteUInt64LittleEndian(entries[ZoneMaskOffset..], snapshot.Unlocked);
        }
        return packet;
    }

    public static bool TryDecodePlayer(ReadOnlySpan<byte> packet, out PlayerSnapshot player, out HarvestRequest request)
        => TryDecodePlayer(packet, false, out player, out request, out _);

    public static bool TryDecodePlayer(ReadOnlySpan<byte> packet, bool allowPing, out PlayerSnapshot player,
        out HarvestRequest request, out int ping) => TryDecodePlayer(packet, allowPing, false, out player, out request, out ping, out _);

    public static bool TryDecodePlayer(ReadOnlySpan<byte> packet, bool allowPing, bool allowSale, out PlayerSnapshot player,
        out HarvestRequest request, out int ping, out SaleRequest sale) =>
        TryDecodePlayer(packet, allowPing, allowSale, false, out player, out request, out ping, out sale, out _);

    public static bool TryDecodePlayer(ReadOnlySpan<byte> packet, bool allowPing, bool allowSale, bool allowUpgrade,
        out PlayerSnapshot player, out HarvestRequest request, out int ping, out SaleRequest sale, out UpgradeRequest upgrade,
        bool allowEquipment = false)
    {
        player = default;
        request = default;
        ping = 0;
        sale = default;
        upgrade = default;
        if (allowUpgrade)
        {
            if (packet.Length < FarmUpgradePacket.RequestSize || !FarmUpgradePacket.TryReadRequest(packet[^FarmUpgradePacket.RequestSize..], out upgrade))
                return false;
            packet = packet[..^FarmUpgradePacket.RequestSize];
        }
        if (allowSale)
        {
            if (packet.Length < SaleSize)
                return false;
            var data = packet[^SaleSize..];
            sale = new SaleRequest(BinaryPrimitives.ReadInt32LittleEndian(data),
                BinaryPrimitives.ReadInt32LittleEndian(data[sizeof(int)..]), BinaryPrimitives.ReadInt32LittleEndian(data[(2 * sizeof(int))..]));
            if (sale != default && (sale.Sequence <= 0 || sale.FarmId <= 0 || sale.StationId <= 0))
                return false;
            packet = packet[..^SaleSize];
        }
        var playerSize = PlayerSize + (allowEquipment ? EquipmentSize : 0);
        if (packet.Length != playerSize + RequestSize + (allowPing ? sizeof(int) : 0) || !TryReadPlayer(packet, allowEquipment, out player))
            return false;

        var harvest = packet[playerSize..];
        var candidate = new HarvestRequest(BinaryPrimitives.ReadInt32LittleEndian(harvest),
            BinaryPrimitives.ReadInt32LittleEndian(harvest[sizeof(int)..]), harvest[2 * sizeof(int)]);
        if (candidate != default && (candidate.Sequence <= 0 || candidate.BedId <= 0 || candidate.CarrotIndex >= SharedBed.Size))
            return false;

        request = candidate;
        if (allowPing)
            ping = BinaryPrimitives.ReadInt32LittleEndian(harvest[RequestSize..]);
        return ping >= 0 && (ping == 0 || player.Pose != null);
    }

    private static bool TryReadPlayer(ReadOnlySpan<byte> packet, bool allowEquipment, out PlayerSnapshot player)
    {
        player = default;
        if (!TryDecodePose(packet, out var pose))
            return false;

        var carrotsCollected = BinaryPrimitives.ReadInt64LittleEndian(packet[PoseSize..]);
        var equipment = allowEquipment ? new AvatarEquipment((AvatarTool)packet[PlayerSize], unchecked((sbyte)packet[PlayerSize + 1])) : default;
        if (carrotsCollected < 0 || !equipment.IsValid || (pose == null && equipment != default))
            return false;

        player = new PlayerSnapshot(pose, carrotsCollected, Equipment: equipment);
        return true;
    }

    private static bool TryDecodePose(ReadOnlySpan<byte> packet, out PlayerPose? pose)
    {
        pose = null;
        var scene = BinaryPrimitives.ReadInt32LittleEndian(packet);
        if (scene == -1)
            return true;

        var candidate = new PlayerPose(scene,
            BinaryPrimitives.ReadSingleLittleEndian(packet[4..]),
            BinaryPrimitives.ReadSingleLittleEndian(packet[8..]),
            BinaryPrimitives.ReadSingleLittleEndian(packet[12..]),
            BinaryPrimitives.ReadSingleLittleEndian(packet[16..]));
        if (!IsValid(candidate))
            return false;

        pose = candidate;
        return true;
    }

    public static bool TryDecodeRoster(ReadOnlySpan<byte> packet,
        [NotNullWhen(true)] out Dictionary<int, PlayerSnapshot>? roster, out long roomCarrotsCollected, out SharedBed? bed) =>
        TryDecodeRoster(packet, false, out roster, out roomCarrotsCollected, out bed, out _);

    public static bool TryDecodeRoster(ReadOnlySpan<byte> packet, bool allowZones,
        [NotNullWhen(true)] out Dictionary<int, PlayerSnapshot>? roster, out long roomCarrotsCollected,
        out SharedBed? bed, out ZoneSnapshot? zones, bool allowEquipment = false)
    {
        roster = null;
        roomCarrotsCollected = 0;
        bed = null;
        zones = null;
        if (packet.IsEmpty)
            return false;

        var count = packet[0];
        var playerSize = PlayerSize + (allowEquipment ? EquipmentSize : 0);
        var entrySize = RosterEntryOverhead + PlayerSize + (allowEquipment ? AvatarRosterSize : 0);
        var rosterEnd = RosterHeaderSize + count * entrySize;
        if (count is 0 or > SessionTransport.MaxPlayers || packet.Length < rosterEnd)
            return false;

        var extras = packet[rosterEnd..];
        var hasZones = allowZones && (extras.Length == ZoneSize || extras.Length == BedSize + ZoneSize);
        var bedLength = extras.Length - (hasZones ? ZoneSize : 0);
        if (bedLength is not (0 or BedSize))
            return false;

        var players = new Dictionary<int, PlayerSnapshot>(count);
        Span<bool> colors = stackalloc bool[byte.MaxValue + 1];
        if (allowEquipment)
        {
            colors.Clear();
            colors[0] = true;
        }
        var activeCarrots = 0L;
        for (var entries = packet[RosterHeaderSize..rosterEnd]; !entries.IsEmpty; entries = entries[entrySize..])
        {
            var id = BinaryPrimitives.ReadInt32LittleEndian(entries);
            var shared = BinaryPrimitives.ReadInt64LittleEndian(entries[(sizeof(int) + playerSize)..]);
            var lastRequest = BinaryPrimitives.ReadInt32LittleEndian(entries[(sizeof(int) + playerSize + sizeof(long))..]);
            if (id < 0 || shared < 0 || lastRequest < 0 || !TryReadPlayer(entries[sizeof(int)..], allowEquipment, out var player))
                return false;
            var color = allowEquipment ? entries[entrySize - 1] : (byte)0;
            if (allowEquipment)
            {
                if (colors[color])
                    return false;
                colors[color] = true;
            }
            player = player with { SharedCarrotsCollected = shared, LastHarvestRequest = lastRequest, AvatarColor = color };
            if (!players.TryAdd(id, player))
                return false;
            activeCarrots = AddCounts(activeCarrots, player.TotalCarrotsCollected);
        }

        var total = BinaryPrimitives.ReadInt64LittleEndian(packet[1..]);
        if (total < activeCarrots || !players.ContainsKey(SessionTransport.HostId))
            return false;

        SharedBed? decodedBed = null;
        if (bedLength != 0 && !TryReadBed(extras[..bedLength], SharedBed.Size, out decodedBed))
            return false;
        if (hasZones)
        {
            var section = extras[bedLength..];
            var scene = BinaryPrimitives.ReadInt32LittleEndian(section);
            var catalog = new Guid(section[sizeof(int)..ZoneMaskOffset]);
            if (scene < 0 || catalog == Guid.Empty)
                return false;
            zones = new ZoneSnapshot(scene, catalog, BinaryPrimitives.ReadUInt64LittleEndian(section[ZoneMaskOffset..]));
        }

        roster = players;
        roomCarrotsCollected = total;
        bed = decodedBed;
        return true;
    }

    public static long AddCounts(long first, long second) =>
        first > long.MaxValue - second ? long.MaxValue : first + second;

    public static bool IsValid(PlayerPose pose) => pose.Scene >= 0 &&
        IsPosition(pose.X) && IsPosition(pose.Y) && IsPosition(pose.Z) && pose.Yaw is >= 0f and <= 360f;

    internal static bool IsPosition(float value) => value is >= -100_000f and <= 100_000f;

    private static void WritePlayer(Span<byte> packet, PlayerSnapshot player, bool equipment)
    {
        BinaryPrimitives.WriteInt64LittleEndian(packet[PoseSize..], player.CarrotsCollected);
        BinaryPrimitives.WriteInt32LittleEndian(packet, player.Pose?.Scene ?? -1);
        if (player.Pose is not { } value)
            return;

        BinaryPrimitives.WriteSingleLittleEndian(packet[4..], value.X);
        BinaryPrimitives.WriteSingleLittleEndian(packet[8..], value.Y);
        BinaryPrimitives.WriteSingleLittleEndian(packet[12..], value.Z);
        BinaryPrimitives.WriteSingleLittleEndian(packet[16..], value.Yaw);
        if (equipment)
        {
            packet[PlayerSize] = (byte)player.Equipment.Tool;
            packet[PlayerSize + 1] = unchecked((byte)player.Equipment.Pitch);
        }
    }

    internal static void WriteBed(Span<byte> packet, SharedBed bed)
    {
        BinaryPrimitives.WriteInt32LittleEndian(packet, bed.Id);
        BinaryPrimitives.WriteInt32LittleEndian(packet[sizeof(int)..], bed.Scene);
        BinaryPrimitives.WriteUInt16LittleEndian(packet[(2 * sizeof(int))..], bed.Harvested);
        var points = packet[BedHeaderSize..];
        foreach (var point in bed.Positions)
        {
            WritePosition(points, point);
            points = points[PositionSize..];
        }
    }

    internal static bool TryReadBed(ReadOnlySpan<byte> packet, int count, [NotNullWhen(true)] out SharedBed? bed)
    {
        bed = null;
        var id = BinaryPrimitives.ReadInt32LittleEndian(packet);
        var scene = BinaryPrimitives.ReadInt32LittleEndian(packet[sizeof(int)..]);
        var harvested = BinaryPrimitives.ReadUInt16LittleEndian(packet[(2 * sizeof(int))..]);
        if (id <= 0 || scene < 0 || harvested >= (1 << count))
            return false;

        var positions = new BedPosition[count];
        var points = packet[BedHeaderSize..];
        for (var index = 0; index < positions.Length; index++)
        {
            var point = ReadPosition(points);
            if (!point.IsValid)
                return false;
            positions[index] = point;
            points = points[PositionSize..];
        }
        bed = new SharedBed(id, scene, positions, harvested);
        return true;
    }

    internal static void WritePosition(Span<byte> packet, BedPosition point)
    {
        BinaryPrimitives.WriteSingleLittleEndian(packet, point.X);
        BinaryPrimitives.WriteSingleLittleEndian(packet[sizeof(float)..], point.Y);
        BinaryPrimitives.WriteSingleLittleEndian(packet[(2 * sizeof(float))..], point.Z);
    }

    internal static BedPosition ReadPosition(ReadOnlySpan<byte> packet) => new(
        BinaryPrimitives.ReadSingleLittleEndian(packet), BinaryPrimitives.ReadSingleLittleEndian(packet[sizeof(float)..]),
        BinaryPrimitives.ReadSingleLittleEndian(packet[(2 * sizeof(float))..]));
}
