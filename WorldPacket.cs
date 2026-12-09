using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace QuadrillionCarrotsCoop;

internal readonly record struct FieldStatus(int Total, int Pulled, int Sold, bool IsOpen, int? PreviousRunSold = null);
internal sealed record FieldSnapshot(int Scene, Guid Catalog, FieldStatus[] Fields);
internal readonly record struct RoomPing(int Player, int Scene, BedPosition Position);
internal readonly record struct SaleRequest(int Sequence, int FarmId, int StationId);
internal readonly record struct SaleReceipt(int Sequence, int Quantity);
internal readonly record struct SaleStation(int Id, BedPosition Position)
{
    private const float Reach = 3f;

    public bool IsNear(PlayerPose pose) => Position.DistanceSquared(pose) <= Reach * Reach;
}

internal readonly record struct FarmStatus(int Id, int Scene, int Carrots, int Capacity, float Coins, bool Ready, SaleStation? Station)
{
    public bool CanSell(PlayerPose pose) => Ready && Carrots > 0 && Scene == pose.Scene && Station?.IsNear(pose) == true;
}

internal readonly record struct RoomWorld(SharedBed? NativeBed, bool CanPickNative, FieldSnapshot? Fields, RoomPing? Ping,
    FarmStatus? Farm = null);

internal static class WorldPacket
{
    public const int MaxFields = 96;
    private const int HeaderSize = sizeof(ushort) + sizeof(byte);
    private const byte NativeBedFlag = 1;
    private const byte FieldsFlag = 2;
    private const byte PingFlag = 4;
    private const byte FarmFlag = 8;
    private const byte UpgradesFlag = 16;
    private const byte FieldHistoryFlag = 32;
    private const int NativeBedHeaderSize = 2;
    private const int FieldCountOffset = sizeof(int) + 16;
    private const int FieldHeaderSize = FieldCountOffset + sizeof(byte);
    private const int FieldEntrySize = 3 * sizeof(int) + sizeof(byte);
    private const int PingSize = 2 * sizeof(int) + PresencePacket.PositionSize;
    private const int ReceiptSize = 2 * sizeof(int) + sizeof(byte);
    private const int FarmSize = 4 * sizeof(int) + sizeof(float) + sizeof(byte);
    private const int StationSize = sizeof(int) + PresencePacket.PositionSize;
    private const byte FarmReady = 1;
    private const byte FarmHasStation = 2;

    public static byte[] Encode(byte[] baseRoster, RoomWorld world, SaleReceipt receipt = default, UpgradeView upgrades = default,
        bool fieldHistory = false)
    {
        var nativeSize = world.NativeBed == null ? 0 : NativeBedHeaderSize + PresencePacket.BedHeaderSize +
            world.NativeBed.Positions.Length * PresencePacket.PositionSize;
        var fieldEntrySize = FieldEntrySize + (fieldHistory ? sizeof(int) : 0);
        var fieldsSize = world.Fields == null ? 0 : FieldHeaderSize + world.Fields.Fields.Length * fieldEntrySize;
        var hasFarm = world.Farm != null || receipt.Sequence != 0;
        var farmSize = (hasFarm ? ReceiptSize : 0) + (world.Farm != null ? FarmSize : 0) +
            (world.Farm?.Station != null ? StationSize : 0);
        var upgradeSize = upgrades != default ? FarmUpgradePacket.ViewSize : 0;
        var packet = new byte[HeaderSize + baseRoster.Length + nativeSize + fieldsSize +
            (world.Ping == null ? 0 : PingSize) + farmSize + upgradeSize];
        BinaryPrimitives.WriteUInt16LittleEndian(packet, (ushort)baseRoster.Length);
        baseRoster.CopyTo(packet, HeaderSize);
        var data = packet.AsSpan(HeaderSize + baseRoster.Length);
        if (world.NativeBed is { } bed)
        {
            packet[sizeof(ushort)] |= NativeBedFlag;
            data[0] = (byte)bed.Positions.Length;
            data[1] = world.CanPickNative ? (byte)1 : (byte)0;
            PresencePacket.WriteBed(data[NativeBedHeaderSize..], bed);
            data = data[nativeSize..];
        }
        if (world.Fields is { } fields)
        {
            packet[sizeof(ushort)] |= FieldsFlag;
            if (fieldHistory)
                packet[sizeof(ushort)] |= FieldHistoryFlag;
            WriteFields(data, fields, fieldEntrySize, fieldHistory);
            data = data[fieldsSize..];
        }
        if (world.Ping is { } ping)
        {
            packet[sizeof(ushort)] |= PingFlag;
            BinaryPrimitives.WriteInt32LittleEndian(data, ping.Player);
            BinaryPrimitives.WriteInt32LittleEndian(data[sizeof(int)..], ping.Scene);
            PresencePacket.WritePosition(data[(2 * sizeof(int))..], ping.Position);
            data = data[PingSize..];
        }
        if (hasFarm)
        {
            packet[sizeof(ushort)] |= FarmFlag;
            WriteFarm(data, world.Farm, receipt);
            data = data[farmSize..];
        }
        if (upgradeSize != 0)
        {
            packet[sizeof(ushort)] |= UpgradesFlag;
            FarmUpgradePacket.WriteView(data, upgrades);
        }
        return packet;
    }

    public static bool TryDecode(ReadOnlySpan<byte> packet, out ReadOnlySpan<byte> baseRoster, out RoomWorld world) =>
        TryDecode(packet, false, out baseRoster, out world, out _);

    public static bool TryDecode(ReadOnlySpan<byte> packet, bool allowFarm, out ReadOnlySpan<byte> baseRoster,
        out RoomWorld world, out SaleReceipt receipt) =>
        TryDecode(packet, allowFarm, false, out baseRoster, out world, out receipt, out _);

    public static bool TryDecode(ReadOnlySpan<byte> packet, bool allowFarm, bool allowUpgrades, out ReadOnlySpan<byte> baseRoster,
        out RoomWorld world, out SaleReceipt receipt, out UpgradeView upgrades, bool allowFieldHistory = false)
    {
        baseRoster = default;
        world = default;
        receipt = default;
        upgrades = default;
        if (packet.Length < HeaderSize)
            return false;

        var length = BinaryPrimitives.ReadUInt16LittleEndian(packet);
        var flags = packet[sizeof(ushort)];
        var allowed = NativeBedFlag | FieldsFlag | PingFlag | (allowFarm ? FarmFlag : 0) | (allowUpgrades ? UpgradesFlag : 0) |
            (allowFieldHistory ? FieldHistoryFlag : 0);
        var hasFieldHistory = (flags & FieldHistoryFlag) != 0;
        if (length == 0 || packet.Length < HeaderSize + length || (flags & ~allowed) != 0 ||
            (hasFieldHistory && (flags & FieldsFlag) == 0))
            return false;

        var data = packet[(HeaderSize + length)..];
        if ((flags & UpgradesFlag) != 0)
        {
            if (data.Length < FarmUpgradePacket.ViewSize || !FarmUpgradePacket.TryReadView(data[^FarmUpgradePacket.ViewSize..], out upgrades))
                return false;
            data = data[..^FarmUpgradePacket.ViewSize];
        }
        SharedBed? native = null;
        var canPick = false;
        if ((flags & NativeBedFlag) != 0 && !TryReadNativeBed(ref data, out native, out canPick))
            return false;
        FieldSnapshot? fields = null;
        if ((flags & FieldsFlag) != 0 && !TryReadFields(ref data, hasFieldHistory, out fields))
            return false;
        RoomPing? ping = null;
        if ((flags & PingFlag) != 0)
        {
            if (data.Length < PingSize)
                return false;
            var player = BinaryPrimitives.ReadInt32LittleEndian(data);
            var scene = BinaryPrimitives.ReadInt32LittleEndian(data[sizeof(int)..]);
            var position = PresencePacket.ReadPosition(data[(2 * sizeof(int))..]);
            if (player < 0 || scene < 0 || !position.IsValid)
                return false;
            ping = new RoomPing(player, scene, position);
            data = data[PingSize..];
        }

        FarmStatus? farm = null;
        if ((flags & FarmFlag) != 0)
        {
            if (!TryReadFarm(data, out farm, out receipt))
                return false;
        }
        else if (!data.IsEmpty)
            return false;
        if (upgrades.Offers != null && farm == null)
            return false;
        baseRoster = packet.Slice(HeaderSize, length);
        world = new RoomWorld(native, canPick, fields, ping, farm);
        return true;
    }

    private static void WriteFarm(Span<byte> data, FarmStatus? status, SaleReceipt receipt)
    {
        BinaryPrimitives.WriteInt32LittleEndian(data, receipt.Sequence);
        BinaryPrimitives.WriteInt32LittleEndian(data[sizeof(int)..], receipt.Quantity);
        if (status is not { } farm)
            return;

        data[ReceiptSize - 1] = 1;
        data = data[ReceiptSize..];
        BinaryPrimitives.WriteInt32LittleEndian(data, farm.Id);
        BinaryPrimitives.WriteInt32LittleEndian(data[sizeof(int)..], farm.Scene);
        BinaryPrimitives.WriteInt32LittleEndian(data[(2 * sizeof(int))..], farm.Carrots);
        BinaryPrimitives.WriteInt32LittleEndian(data[(3 * sizeof(int))..], farm.Capacity);
        BinaryPrimitives.WriteSingleLittleEndian(data[(4 * sizeof(int))..], farm.Coins);
        data[FarmSize - 1] = farm.Ready ? FarmReady : (byte)0;
        if (farm.Station is { } station)
        {
            data[FarmSize - 1] |= FarmHasStation;
            BinaryPrimitives.WriteInt32LittleEndian(data[FarmSize..], station.Id);
            PresencePacket.WritePosition(data[(FarmSize + sizeof(int))..], station.Position);
        }
    }

    private static bool TryReadFarm(ReadOnlySpan<byte> data, out FarmStatus? status, out SaleReceipt receipt)
    {
        status = null;
        receipt = default;
        if (data.Length < ReceiptSize)
            return false;

        var sequence = BinaryPrimitives.ReadInt32LittleEndian(data);
        var quantity = BinaryPrimitives.ReadInt32LittleEndian(data[sizeof(int)..]);
        if (sequence < 0 || quantity < 0 || (sequence == 0 && quantity != 0))
            return false;

        receipt = new SaleReceipt(sequence, quantity);
        var hasStatus = data[ReceiptSize - 1];
        data = data[ReceiptSize..];
        if (hasStatus == 0)
            return sequence > 0 && data.IsEmpty;
        if (hasStatus != 1 || data.Length < FarmSize)
            return false;

        var flags = data[FarmSize - 1];
        var hasStation = (flags & FarmHasStation) != 0;
        if ((flags & ~(FarmReady | FarmHasStation)) != 0 || data.Length != FarmSize + (hasStation ? StationSize : 0))
            return false;

        var id = BinaryPrimitives.ReadInt32LittleEndian(data);
        var scene = BinaryPrimitives.ReadInt32LittleEndian(data[sizeof(int)..]);
        var carrots = BinaryPrimitives.ReadInt32LittleEndian(data[(2 * sizeof(int))..]);
        var capacity = BinaryPrimitives.ReadInt32LittleEndian(data[(3 * sizeof(int))..]);
        var coins = BinaryPrimitives.ReadSingleLittleEndian(data[(4 * sizeof(int))..]);
        if (id <= 0 || scene < 0 || carrots < 0 || capacity < 0 || !float.IsFinite(coins) || coins < 0)
            return false;

        SaleStation? station = null;
        if (hasStation)
        {
            var stationId = BinaryPrimitives.ReadInt32LittleEndian(data[FarmSize..]);
            var position = PresencePacket.ReadPosition(data[(FarmSize + sizeof(int))..]);
            if (stationId <= 0 || !position.IsValid)
                return false;
            station = new SaleStation(stationId, position);
        }
        status = new FarmStatus(id, scene, carrots, capacity, coins, (flags & FarmReady) != 0, station);
        return true;
    }

    private static bool TryReadNativeBed(ref ReadOnlySpan<byte> data, [NotNullWhen(true)] out SharedBed? bed, out bool ready)
    {
        bed = null;
        ready = false;
        if (data.Length < NativeBedHeaderSize || data[0] is 0 or > SharedBed.Size || data[1] > 1)
            return false;

        var count = data[0];
        var length = PresencePacket.BedHeaderSize + count * PresencePacket.PositionSize;
        if (data.Length < NativeBedHeaderSize + length ||
            !PresencePacket.TryReadBed(data.Slice(NativeBedHeaderSize, length), count, out bed))
            return false;

        ready = data[1] == 1;
        data = data[(NativeBedHeaderSize + length)..];
        return true;
    }

    private static void WriteFields(Span<byte> data, FieldSnapshot snapshot, int entrySize, bool fieldHistory)
    {
        BinaryPrimitives.WriteInt32LittleEndian(data, snapshot.Scene);
        snapshot.Catalog.TryWriteBytes(data[sizeof(int)..FieldCountOffset]);
        data[FieldCountOffset] = (byte)snapshot.Fields.Length;
        data = data[FieldHeaderSize..];
        foreach (var field in snapshot.Fields)
        {
            BinaryPrimitives.WriteInt32LittleEndian(data, field.Total);
            BinaryPrimitives.WriteInt32LittleEndian(data[sizeof(int)..], field.Pulled);
            BinaryPrimitives.WriteInt32LittleEndian(data[(2 * sizeof(int))..], field.Sold);
            data[3 * sizeof(int)] = field.IsOpen ? (byte)1 : (byte)0;
            if (fieldHistory)
                BinaryPrimitives.WriteInt32LittleEndian(data[FieldEntrySize..], field.PreviousRunSold ?? 0);
            data = data[entrySize..];
        }
    }

    private static bool TryReadFields(ref ReadOnlySpan<byte> data, bool fieldHistory, [NotNullWhen(true)] out FieldSnapshot? snapshot)
    {
        snapshot = null;
        if (data.Length < FieldHeaderSize)
            return false;

        var scene = BinaryPrimitives.ReadInt32LittleEndian(data);
        var catalog = new Guid(data[sizeof(int)..FieldCountOffset]);
        var count = data[FieldCountOffset];
        data = data[FieldHeaderSize..];
        var entrySize = FieldEntrySize + (fieldHistory ? sizeof(int) : 0);
        if (scene < 0 || catalog == Guid.Empty || count is 0 or > MaxFields || data.Length < count * entrySize)
            return false;

        var fields = new FieldStatus[count];
        for (var index = 0; index < count; index++, data = data[entrySize..])
        {
            var total = BinaryPrimitives.ReadInt32LittleEndian(data);
            var pulled = BinaryPrimitives.ReadInt32LittleEndian(data[sizeof(int)..]);
            var sold = BinaryPrimitives.ReadInt32LittleEndian(data[(2 * sizeof(int))..]);
            var open = data[3 * sizeof(int)];
            int? previous = fieldHistory ? BinaryPrimitives.ReadInt32LittleEndian(data[FieldEntrySize..]) : null;
            if (total < 0 || pulled < 0 || sold < 0 || open > 1 || previous is < 0)
                return false;
            fields[index] = new FieldStatus(total, pulled, sold, open == 1, previous);
        }
        snapshot = new FieldSnapshot(scene, catalog, fields);
        return true;
    }
}
