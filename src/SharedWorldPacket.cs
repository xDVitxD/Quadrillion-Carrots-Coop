using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Text;

namespace QuadrillionCarrotsCoop;

internal enum WorldAction : byte
{
    None, Gate, Station, BuyStation, UseTool, TakeTool, BuyTool, ActivateStone, BuyTeleport,
    TakeBox, DropBox, SellBox, BuyRobot, CarryRobot, PlaceRobot, TakeKey, ClaimFieldKey, ActivateChainStone, TakeLooseRoot, TakeMandragora,
    BuyUpgrade, ToggleDoor, ToggleDoorHinge, UseElevator, TakeCoinPile, ShatterTarget, ReplantCarrots, OpenSafe, PetRobot, InstallPropeller,
    UseFountain, BefriendCat, OpenChest, TakeCollectable, PullProp, OpenPropellerBox, PushBox
}

internal readonly record struct WorldOrder(int Sequence, int Farm, WorldAction Action, int Target, BedPosition Point = default, int Level = 0)
{
    public bool IsValid => Sequence > 0 && Farm > 0 && (Action == WorldAction.BuyUpgrade
        ? Target is >= 0 and < SharedWorldPacket.MaxUpgrades && Level is >= 0 and < ushort.MaxValue && Point == default
        : Level == 0 && Action is (>= WorldAction.Gate and <= WorldAction.TakeMandragora) or (>= WorldAction.ToggleDoor and <= WorldAction.PushBox) &&
        (Action is WorldAction.TakeBox or WorldAction.DropBox or WorldAction.BuyRobot or WorldAction.CarryRobot or WorldAction.PlaceRobot or
              WorldAction.TakeKey or WorldAction.TakeLooseRoot or WorldAction.TakeMandragora or WorldAction.PetRobot or WorldAction.InstallPropeller or WorldAction.PushBox
             ? Target > 0 : Target is >= 0 and < SharedWorldPacket.MaxTargets) &&
        (Action is WorldAction.UseTool or WorldAction.PlaceRobot or WorldAction.PushBox ? Point.IsValid : Point == default));
}

internal readonly record struct WorldReceipt(int Sequence, bool Accepted, int Quantity = 0);
internal readonly record struct RootPageId(byte Manager, int Index)
{
    public const int Bits = 4096;
    public const int Words = Bits / 64;
    public bool IsValid => Manager < SharedWorldPacket.MaxManagers && Index is >= 0 and <= int.MaxValue / Bits;
}
internal sealed record RootPage(RootPageId Id, ulong[] Words);
internal sealed record WorldQuery(Guid Catalog, RootPageId[] Pages);
internal readonly record struct SpecialProgress(ulong Stones, ulong TeleportPurchases, ulong GreatGates, ulong Zones,
    ulong FieldKeys = 0, ulong AvailableFieldKeys = 0, ulong ChainStones = 0);
internal readonly record struct TeleportOffering(byte Target, int Count);
internal enum FarmActorKind : byte { Box = 1, Robot, Key, Beacon, Mandragora, Grenade, Boomerang, Plane, ExplosiveCarrot }
[Flags]
internal enum FarmActorState : byte { Carried = 1, Purchased = 2, Sleeping = 4, Dead = 8, HasPropeller = 16, Flying = 32, Armed = 64 }
internal readonly record struct FarmActor(int Id, FarmActorKind Kind, byte Type, FarmActorState State, int Owner, int Quantity,
    BedPosition Position, Quaternion Rotation)
{
    public bool IsValid => Id > 0 && Owner >= 0 && Quantity >= 0 && Position.IsValid && Rotation.LengthSquared() is >= 0.98f and <= 1.02f &&
        (Owner == 0 || State.HasFlag(FarmActorState.Carried)) && Kind switch
        {
            FarmActorKind.Box => Type == 0 && (State & ~FarmActorState.Carried) == 0,
            FarmActorKind.Robot => Type <= 2 && (State & ~(FarmActorState.Carried | FarmActorState.Purchased | FarmActorState.Sleeping | FarmActorState.HasPropeller | FarmActorState.Flying)) == 0,
            FarmActorKind.Key or FarmActorKind.Beacon or FarmActorKind.Boomerang or FarmActorKind.Plane =>
                Type == 0 && State == 0 && Owner == 0 && Quantity == 0,
            FarmActorKind.Grenade => Type <= 1 && State == 0 && Owner == 0 && Quantity == 0,
            FarmActorKind.Mandragora => Type == 0 && (State & ~(FarmActorState.Sleeping | FarmActorState.Dead)) == 0 && Owner == 0 && Quantity == 0,
            FarmActorKind.ExplosiveCarrot => Type == 0 && (State & ~(FarmActorState.Sleeping | FarmActorState.Dead | FarmActorState.Armed)) == 0 && Owner == 0,
            _ => false
        };
}

internal readonly record struct LooseRoot(int Id, byte Manager, BedPosition Position, Quaternion Rotation, float Scale)
{
    public bool IsValid => Id > 0 && Manager < SharedWorldPacket.MaxManagers && Position.IsValid &&
        Rotation.LengthSquared() is >= 0.98f and <= 1.02f && Scale is > 0 and <= 16;
}

internal readonly record struct RootHealth(byte Manager, int Id, float Fraction)
{
    public bool IsValid => Manager < SharedWorldPacket.MaxManagers && Id >= 0 && Fraction is > 0f and < 1f;
}

internal sealed record WorldProjection(Guid Catalog, ulong Gates, ulong Stations, ulong Tools, ulong Teleports, RootPage[] Pages,
    SpecialProgress Special = default, FarmActor[]? Actors = null, LooseRoot[]? LooseRoots = null, TeleportOffering[]? Offerings = null)
{
    public RootHealth[]? RootHealth { get; init; }
}

internal enum TeamWorldMode : byte { Compatibility, Loading, Unavailable, Active }
internal readonly record struct TeamWorld(TeamWorldMode Mode, Guid Catalog = default, Guid Upgrades = default)
{
    public bool IsValid => Mode is >= TeamWorldMode.Compatibility and <= TeamWorldMode.Active && (Mode == TeamWorldMode.Active
        ? Catalog != Guid.Empty && Upgrades != Guid.Empty : Catalog == Guid.Empty && Upgrades == Guid.Empty);
}
internal sealed record TeamProgress(int Keys, int Mandragoras, int UltimatePoints, byte UpgradeRequirements, ushort[] Levels);
internal readonly record struct RootPickup(LooseRoot Root, BedPosition Destination, float Duration)
{
    public bool IsValid => Root.IsValid && Destination.IsValid && Duration is >= 0.2f and <= 1.5f;
}

internal enum FeedbackKind : byte { Action = 1, Coins, Explosion, Sale }
internal readonly record struct FarmFeedback(int Id, int Player, int Scene, FeedbackKind Kind, BedPosition Position)
{
    public bool IsValid => Id > 0 && Player >= 0 && Scene >= 0 && Kind is FeedbackKind.Action or FeedbackKind.Coins or FeedbackKind.Explosion or FeedbackKind.Sale && Position.IsValid;
}
internal sealed record LooseRootDelta(bool FullReset, LooseRoot[] Upserts, int[] Removals, int Revision = 0, int BaseRevision = 0);
internal readonly record struct RobotLook(int Id, byte Expression, byte Flags, byte FakeBoxCount, int CollectedCarrots, float DigSpeed, float LoadingSpeed);
internal readonly record struct TimedBonusInfo(byte Type, float Value, float Remaining);
internal readonly record struct SocialPlayerMeta(int Id, ushort PingMs, string Name, byte Skin = 0);
internal readonly record struct SocialChatMessage(int Sequence, int SenderId, string Text);
internal readonly record struct SocialMarker(int Id, int SenderId, byte Kind, BedPosition Position);
internal sealed record SocialGuestPacket(byte PreferredColor, ushort ReportedPingMs, long PingStamp, string DisplayName,
    int ChatSeq, string ChatText, int MarkerSeq, byte MarkerKind, BedPosition MarkerPos, byte PreferredSkin = 0);
internal sealed record SocialHostPacket(long EchoPingStamp, SocialPlayerMeta[] Players,
    SocialChatMessage[] Chats, SocialMarker[] Markers);
internal sealed record WorldExtrasSnapshot(ulong Doors, ulong DoorHinges, ulong ElevatorHatches, byte[] ElevatorTargets,
    ulong Safes, ulong ShatteredTargets, ulong CoinPiles, int ReplantGeneration, RobotLook[] RobotLooks,
    ulong Fountains = 0, ulong Cats = 0, ulong Chests = 0, ulong Collectables = 0, ulong PullableProps = 0,
    ulong PropellerBoxes = 0, ulong EnergyBalls = 0, string SafeCode = "", TimedBonusInfo[]? Bonuses = null);

internal static class SharedWorldPacket
{
    public const int MaxManagers = 16;
    public const int MaxPages = 64;
    public const int MaxTargets = 64;
    public const int MaxActors = 128;
    public const int MaxLooseRoots = 224;
    public const int MaxLooseDeltaUpserts = 512;
    public const int MaxLooseDeltaRemovals = 512;
    public const int MaxUpgrades = 256;
    public const int MaxPickups = 96;
    public const int MaxFeedback = 48;
    public const int MaxDamagedRoots = 250;
    public const int MaxTutorialBytes = 256;
    public const int MaxTutorialSize = sizeof(ushort) + MaxTutorialBytes;
    public const int MaxLooseDeltaSize = 1 + 2 * sizeof(int) + 2 * sizeof(ushort) + MaxLooseDeltaUpserts * LooseRootSize + MaxLooseDeltaRemovals * sizeof(int);
    public const int LooseAckSize = sizeof(int);
    public const int MaxElevators = 32;
    public const int MaxRobotLooks = 32;
    private const int RobotLookSize = 2 * sizeof(int) + 3 + 2 * sizeof(float);
    public const int MaxBonuses = 16;
    public const int MaxWorldExtrasSize = 1 + 13 * sizeof(ulong) + sizeof(int) + 6 + 64 + MaxElevators + MaxRobotLooks * RobotLookSize + MaxBonuses * 9;
    public const int MaxSocialHostSize = 8 + 1 + 16 * 40 + 1 + 12 * 140 + 1 + 32 * 21;
    public const int MaxSocialGuestSize = 256;
    private const int LegacySize = sizeof(ushort);
    private const int OrderSize = 3 * sizeof(int) + 1 + PresencePacket.PositionSize;
    private const int ReceiptSize = 2 * sizeof(int) + 1;
    private const int OrderTargetOffset = 2 * sizeof(int) + 1;
    private const int PageIdSize = 1 + sizeof(int);
    private const int QuerySize = 16 + 1;
    private const int ProjectionSize = 16 + 11 * sizeof(ulong) + 4;
    private const int PageHeaderSize = PageIdSize + sizeof(ulong);
    private const int RotationSize = 4 * sizeof(float);
    private const int ActorSize = 3 + 3 * sizeof(int) + PresencePacket.PositionSize + RotationSize;
    private const int LooseRootHeaderSize = sizeof(int) + 1;
    private const int LooseRootSize = LooseRootHeaderSize + PresencePacket.PositionSize + RotationSize + sizeof(float);
    private const int OfferingSize = 1 + sizeof(int);
    private const int TeamHeaderSize = sizeof(ushort) + 1 + 16 + 16;
    private const int ProgressSize = 3 * sizeof(int) + 2 + sizeof(ushort);
    private const int PickupSize = LooseRootSize + PresencePacket.PositionSize + sizeof(float);
    private const int FeedbackSize = 3 * sizeof(int) + sizeof(byte) + PresencePacket.PositionSize;
    private const int RootHealthSize = sizeof(byte) + sizeof(int) + sizeof(float);
    public const int MaxProjectionSize = ProjectionSize + MaxPages * (PageHeaderSize + RootPageId.Bits / 8) +
        MaxActors * ActorSize + MaxLooseRoots * LooseRootSize + MaxTargets * OfferingSize;
    public const int HostEnvelopeSize = LegacySize + ReceiptSize;
    public const int MaxTeamSize = TeamHeaderSize + ProgressSize + MaxUpgrades * sizeof(ushort) + MaxPickups * PickupSize;
    public const int MaxFeedbackSize = 1 + MaxFeedback * FeedbackSize;
    public const int MaxRootHealthSize = 1 + MaxDamagedRoots * RootHealthSize;

    public static byte[] WriteFeedback(byte[] snapshot, FarmFeedback[] events)
    {
        var offset = 1 + events.Length * FeedbackSize;
        var packet = new byte[offset + snapshot.Length];
        packet[0] = (byte)events.Length;
        var data = packet.AsSpan(1, offset - 1);
        foreach (var effect in events)
        {
            BinaryPrimitives.WriteInt32LittleEndian(data, effect.Id);
            BinaryPrimitives.WriteInt32LittleEndian(data[sizeof(int)..], effect.Player);
            BinaryPrimitives.WriteInt32LittleEndian(data[(2 * sizeof(int))..], effect.Scene);
            data[3 * sizeof(int)] = (byte)effect.Kind;
            PresencePacket.WritePosition(data[(3 * sizeof(int) + 1)..], effect.Position);
            data = data[FeedbackSize..];
        }
        snapshot.CopyTo(packet, offset);
        return packet;
    }

    public static bool ReadFeedback(ref ReadOnlySpan<byte> packet, out FarmFeedback[] events)
    {
        events = Array.Empty<FarmFeedback>();
        if (packet.IsEmpty || packet[0] > MaxFeedback || packet.Length < 1 + packet[0] * FeedbackSize)
            return false;

        var count = packet[0];
        if (count > 0)
            events = new FarmFeedback[count];
        packet = packet[1..];
        var previousId = 0;
        for (var index = 0; index < count; index++)
        {
            var effect = new FarmFeedback(BinaryPrimitives.ReadInt32LittleEndian(packet),
                BinaryPrimitives.ReadInt32LittleEndian(packet[sizeof(int)..]), BinaryPrimitives.ReadInt32LittleEndian(packet[(2 * sizeof(int))..]),
                (FeedbackKind)packet[3 * sizeof(int)], PresencePacket.ReadPosition(packet[(3 * sizeof(int) + 1)..]));
            if (!effect.IsValid || effect.Id <= previousId)
                return false;
            events[index] = effect;
            previousId = effect.Id;
            packet = packet[FeedbackSize..];
        }
        return true;
    }

    public static byte[] WriteGuest(byte[] presence, WorldQuery? query, WorldOrder order)
    {
        var count = query?.Pages.Length ?? 0;
        var packet = new byte[LegacySize + presence.Length + OrderSize + (query == null ? 0 : QuerySize + count * PageIdSize)];
        var data = WriteLegacy(packet, presence);
        BinaryPrimitives.WriteInt32LittleEndian(data, order.Sequence);
        BinaryPrimitives.WriteInt32LittleEndian(data[sizeof(int)..], order.Farm);
        data[2 * sizeof(int)] = (byte)order.Action;
        BinaryPrimitives.WriteInt32LittleEndian(data[OrderTargetOffset..], order.Target);
        var point = data[(OrderTargetOffset + sizeof(int))..];
        if (order.Action == WorldAction.BuyUpgrade)
            BinaryPrimitives.WriteInt32LittleEndian(point, order.Level);
        else
            PresencePacket.WritePosition(point, order.Point);
        if (query != null)
        {
            data = data[OrderSize..];
            query.Catalog.TryWriteBytes(data);
            data[16] = (byte)count;
            data = data[QuerySize..];
            foreach (var page in query.Pages)
            {
                WritePageId(data, page);
                data = data[PageIdSize..];
            }
        }
        return packet;
    }

    public static bool ReadGuest(ReadOnlySpan<byte> packet, out ReadOnlySpan<byte> presence, out WorldQuery? query, out WorldOrder order,
        bool personalWorld = false)
    {
        query = null;
        order = default;
        if (!ReadLegacy(ref packet, out presence) || packet.Length < OrderSize)
            return false;
        var action = (WorldAction)packet[2 * sizeof(int)];
        var point = packet[(OrderTargetOffset + sizeof(int))..OrderSize];
        if (action == WorldAction.BuyUpgrade && (!personalWorld || BinaryPrimitives.ReadInt64LittleEndian(point[sizeof(int)..]) != 0))
            return false;
        order = new WorldOrder(BinaryPrimitives.ReadInt32LittleEndian(packet), BinaryPrimitives.ReadInt32LittleEndian(packet[sizeof(int)..]),
            action, BinaryPrimitives.ReadInt32LittleEndian(packet[OrderTargetOffset..]),
            action == WorldAction.BuyUpgrade ? default : PresencePacket.ReadPosition(point),
            action == WorldAction.BuyUpgrade ? BinaryPrimitives.ReadInt32LittleEndian(point) : 0);
        if (order != default && !order.IsValid)
            return false;

        packet = packet[OrderSize..];
        if (packet.IsEmpty)
            return true;
        if (packet.Length < QuerySize)
            return false;
        var catalog = new Guid(packet[..16]);
        var count = packet[16];
        packet = packet[QuerySize..];
        if (catalog == Guid.Empty || count > MaxPages || packet.Length != count * PageIdSize)
            return false;
        var pages = new RootPageId[count];
        for (var index = 0; index < pages.Length; index++, packet = packet[PageIdSize..])
        {
            var id = ReadPageId(packet);
            if (!id.IsValid || Array.IndexOf(pages, id, 0, index) >= 0)
                return false;
            pages[index] = id;
        }
        query = new WorldQuery(catalog, pages);
        return true;
    }

    public static byte[] WriteHost(byte[] presence, WorldProjection? projection, WorldReceipt receipt)
    {
        var health = projection?.RootHealth;
        var size = projection == null ? 0 : ProjectionSize + projection.Pages.Sum(page =>
            PageHeaderSize + sizeof(ulong) * page.Words.Count(word => word != 0)) + (projection.Actors?.Length ?? 0) * ActorSize +
            (projection.LooseRoots?.Length ?? 0) * LooseRootSize + (projection.Offerings?.Length ?? 0) * OfferingSize +
            (health == null ? 0 : 1 + health.Length * RootHealthSize);
        var packet = new byte[LegacySize + presence.Length + ReceiptSize + size];
        var data = WriteLegacy(packet, presence);
        BinaryPrimitives.WriteInt32LittleEndian(data, receipt.Sequence);
        data[sizeof(int)] = receipt.Accepted ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(data[(sizeof(int) + 1)..], receipt.Quantity);
        if (projection == null)
            return packet;

        data = data[ReceiptSize..];
        projection.Catalog.TryWriteBytes(data);
        BinaryPrimitives.WriteUInt64LittleEndian(data[16..], projection.Gates);
        BinaryPrimitives.WriteUInt64LittleEndian(data[24..], projection.Stations);
        BinaryPrimitives.WriteUInt64LittleEndian(data[32..], projection.Tools);
        BinaryPrimitives.WriteUInt64LittleEndian(data[40..], projection.Teleports);
        BinaryPrimitives.WriteUInt64LittleEndian(data[48..], projection.Special.Stones);
        BinaryPrimitives.WriteUInt64LittleEndian(data[56..], projection.Special.TeleportPurchases);
        BinaryPrimitives.WriteUInt64LittleEndian(data[64..], projection.Special.GreatGates);
        BinaryPrimitives.WriteUInt64LittleEndian(data[72..], projection.Special.Zones);
        BinaryPrimitives.WriteUInt64LittleEndian(data[80..], projection.Special.FieldKeys);
        BinaryPrimitives.WriteUInt64LittleEndian(data[88..], projection.Special.AvailableFieldKeys);
        BinaryPrimitives.WriteUInt64LittleEndian(data[96..], projection.Special.ChainStones);
        data[ProjectionSize - 4] = (byte)projection.Pages.Length;
        data[ProjectionSize - 3] = (byte)(projection.Actors?.Length ?? 0);
        data[ProjectionSize - 2] = (byte)(projection.LooseRoots?.Length ?? 0);
        data[ProjectionSize - 1] = (byte)(projection.Offerings?.Length ?? 0);
        data = data[ProjectionSize..];
        foreach (var page in projection.Pages)
        {
            WritePageId(data, page.Id);
            ulong mask = 0;
            var words = data[PageHeaderSize..];
            for (var index = 0; index < page.Words.Length; index++)
            {
                if (page.Words[index] == 0)
                    continue;
                mask |= 1UL << index;
                BinaryPrimitives.WriteUInt64LittleEndian(words, page.Words[index]);
                words = words[sizeof(ulong)..];
            }
            BinaryPrimitives.WriteUInt64LittleEndian(data[PageIdSize..], mask);
            data = words;
        }
        if (projection.Actors is { } actors)
        {
            foreach (var actor in actors)
            {
                WriteActor(data, actor);
                data = data[ActorSize..];
            }
        }
        if (projection.LooseRoots is { } roots)
        {
            foreach (var root in roots)
            {
                WriteRoot(data, root);
                data = data[LooseRootSize..];
            }
        }
        if (projection.Offerings is { } offerings)
        {
            foreach (var offering in offerings)
            {
                data[0] = offering.Target;
                BinaryPrimitives.WriteInt32LittleEndian(data[1..], offering.Count);
                data = data[OfferingSize..];
            }
        }
        if (health != null)
        {
            data[0] = (byte)health.Length;
            data = data[1..];
            foreach (var root in health)
            {
                data[0] = root.Manager;
                BinaryPrimitives.WriteInt32LittleEndian(data[1..], root.Id);
                BinaryPrimitives.WriteSingleLittleEndian(data[(1 + sizeof(int))..], root.Fraction);
                data = data[RootHealthSize..];
            }
        }
        return packet;
    }

    public static bool ReadHost(ReadOnlySpan<byte> packet, out ReadOnlySpan<byte> presence, out WorldProjection? projection, out WorldReceipt receipt,
        bool rootHealth = false)
    {
        projection = null;
        receipt = default;
        if (!ReadLegacy(ref packet, out presence) || packet.Length < ReceiptSize)
            return false;
        var sequence = BinaryPrimitives.ReadInt32LittleEndian(packet);
        var accepted = packet[sizeof(int)];
        var quantity = BinaryPrimitives.ReadInt32LittleEndian(packet[(sizeof(int) + 1)..]);
        if (sequence < 0 || accepted > 1 || (sequence == 0 && accepted != 0) || quantity < 0 || (accepted == 0 && quantity != 0))
            return false;
        receipt = new WorldReceipt(sequence, accepted == 1, quantity);
        packet = packet[ReceiptSize..];
        if (packet.IsEmpty)
            return true;
        if (packet.Length < ProjectionSize || packet.Length > MaxProjectionSize + (rootHealth ? MaxRootHealthSize : 0))
            return false;
        var catalog = new Guid(packet[..16]);
        var count = packet[ProjectionSize - 4];
        var actorCount = packet[ProjectionSize - 3];
        var looseCount = packet[ProjectionSize - 2];
        var offeringCount = packet[ProjectionSize - 1];
        if (catalog == Guid.Empty || count > MaxPages || actorCount > MaxActors || looseCount > MaxLooseRoots || offeringCount > MaxTargets)
            return false;
        var data = packet[ProjectionSize..];
        var pages = new RootPage[count];
        for (var index = 0; index < pages.Length; index++)
        {
            if (!ReadPage(ref data, out var page) || pages.Take(index).Any(previous => previous.Id == page.Id))
                return false;
            pages[index] = page;
        }
        var size = actorCount * ActorSize + looseCount * LooseRootSize + offeringCount * OfferingSize;
        if (data.Length < size || (!rootHealth && data.Length != size))
            return false;
        var actors = new FarmActor[actorCount];
        var actorIds = new HashSet<int>();
        for (var index = 0; index < actors.Length; index++, data = data[ActorSize..])
        {
            var actor = ReadActor(data);
            if (!actor.IsValid || !actorIds.Add(actor.Id))
                return false;
            actors[index] = actor;
        }
        var roots = new LooseRoot[looseCount];
        var rootIds = new HashSet<int>();
        for (var index = 0; index < roots.Length; index++, data = data[LooseRootSize..])
        {
            var root = ReadRoot(data);
            if (!root.IsValid || !rootIds.Add(root.Id))
                return false;
            roots[index] = root;
        }
        var special = new SpecialProgress(BinaryPrimitives.ReadUInt64LittleEndian(packet[48..]), BinaryPrimitives.ReadUInt64LittleEndian(packet[56..]),
            BinaryPrimitives.ReadUInt64LittleEndian(packet[64..]), BinaryPrimitives.ReadUInt64LittleEndian(packet[72..]),
            BinaryPrimitives.ReadUInt64LittleEndian(packet[80..]), BinaryPrimitives.ReadUInt64LittleEndian(packet[88..]),
            BinaryPrimitives.ReadUInt64LittleEndian(packet[96..]));
        var offerings = new TeleportOffering[offeringCount];
        var usedTargets = special.TeleportPurchases;
        for (var index = 0; index < offerings.Length; index++, data = data[OfferingSize..])
        {
            var target = data[0];
            var paid = BinaryPrimitives.ReadInt32LittleEndian(data[1..]);
            var bit = 1UL << target;
            if (target >= MaxTargets || paid <= 0 || (usedTargets & bit) != 0)
                return false;
            usedTargets |= bit;
            offerings[index] = new TeleportOffering(target, paid);
        }
        RootHealth[]? health = null;
        if (rootHealth && !ReadRootHealth(data, out health))
            return false;

        projection = new WorldProjection(catalog, BinaryPrimitives.ReadUInt64LittleEndian(packet[16..]),
            BinaryPrimitives.ReadUInt64LittleEndian(packet[24..]), BinaryPrimitives.ReadUInt64LittleEndian(packet[32..]),
            BinaryPrimitives.ReadUInt64LittleEndian(packet[40..]), pages, special, actors, roots, offerings) { RootHealth = health };
        return true;
    }

    private static bool ReadRootHealth(ReadOnlySpan<byte> data, out RootHealth[] health)
    {
        health = Array.Empty<RootHealth>();
        if (data.IsEmpty || data[0] > MaxDamagedRoots || data.Length != 1 + data[0] * RootHealthSize)
            return false;
        if (data[0] == 0)
            return true;

        health = new RootHealth[data[0]];
        data = data[1..];
        var ids = new HashSet<(byte Manager, int Id)>();
        for (var index = 0; index < health.Length; index++, data = data[RootHealthSize..])
        {
            var root = new RootHealth(data[0], BinaryPrimitives.ReadInt32LittleEndian(data[1..]),
                BinaryPrimitives.ReadSingleLittleEndian(data[(1 + sizeof(int))..]));
            if (!root.IsValid || !ids.Add((root.Manager, root.Id)))
                return false;
            health[index] = root;
        }
        return true;
    }

    public static byte[] WriteSocialGuest(byte[] inner, SocialGuestPacket social)
    {
        Span<byte> nameBuf = stackalloc byte[32];
        var nameLen = WriteUtf8Clamped(social.DisplayName, nameBuf);
        Span<byte> chatBuf = stackalloc byte[128];
        var chatLen = WriteUtf8Clamped(social.ChatText, chatBuf);
        var header = 1 + 2 + 8 + 1 + nameLen + 4 + 1 + chatLen + 4 + 1 + PresencePacket.PositionSize;
        var packet = new byte[header + inner.Length];
        var o = 0;
        packet[o++] = (byte)((social.PreferredColor & 0x1F) | ((social.PreferredSkin & 7) << 5));
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(o), social.ReportedPingMs); o += 2;
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(o), social.PingStamp); o += 8;
        packet[o++] = (byte)nameLen;
        nameBuf[..nameLen].CopyTo(packet.AsSpan(o)); o += nameLen;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(o), social.ChatSeq); o += 4;
        packet[o++] = (byte)chatLen;
        chatBuf[..chatLen].CopyTo(packet.AsSpan(o)); o += chatLen;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(o), social.MarkerSeq); o += 4;
        packet[o++] = social.MarkerKind;
        PresencePacket.WritePosition(packet.AsSpan(o), social.MarkerPos); o += PresencePacket.PositionSize;
        inner.CopyTo(packet, o);
        return packet;
    }

    public static bool ReadSocialGuest(ref ReadOnlySpan<byte> packet, out SocialGuestPacket? social)
    {
        social = null;
        if (packet.Length < 12) return false;
        var packedColorSkin = packet[0];
        var color = (byte)(packedColorSkin & 0x1F);
        var skin = (byte)((packedColorSkin >> 5) & 7);
        var reportedPing = BinaryPrimitives.ReadUInt16LittleEndian(packet[1..]);
        var stamp = BinaryPrimitives.ReadInt64LittleEndian(packet[3..]);
        var nameLen = (int)packet[11];
        if (nameLen > 32 || packet.Length < 12 + nameLen + 5) return false;
        var name = nameLen == 0 ? "" : Encoding.UTF8.GetString(packet.Slice(12, nameLen));
        var o = 12 + nameLen;
        var chatSeq = BinaryPrimitives.ReadInt32LittleEndian(packet[o..]); o += 4;
        var chatLen = (int)packet[o++];
        if (chatLen > 128 || packet.Length < o + chatLen + 5 + PresencePacket.PositionSize) return false;
        var chat = chatLen == 0 ? "" : Encoding.UTF8.GetString(packet.Slice(o, chatLen));
        o += chatLen;
        var mSeq = BinaryPrimitives.ReadInt32LittleEndian(packet[o..]); o += 4;
        var mKind = packet[o++];
        var mPos = PresencePacket.ReadPosition(packet[o..]); o += PresencePacket.PositionSize;
        packet = packet[o..];
        social = new SocialGuestPacket(color, reportedPing, stamp, name, chatSeq, chat, mSeq, mKind, mPos, skin);
        return true;
    }

    public static byte[] WriteSocialHost(byte[] inner, SocialHostPacket social)
    {
        var pCount = Math.Min(social.Players.Length, 16);
        var cCount = Math.Min(social.Chats.Length, 12);
        var mCount = Math.Min(social.Markers.Length, 32);
        var headerSize = 8 + 1 + 1 + 1 + mCount * 21;
        for (var i = 0; i < pCount; i++)
            headerSize += 7 + MeasureUtf8Clamped(social.Players[i].Name, 32);
        for (var i = 0; i < cCount; i++)
            headerSize += 9 + MeasureUtf8Clamped(social.Chats[i].Text, 128);
        var packet = new byte[headerSize + inner.Length];
        var o = 0;
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(o), social.EchoPingStamp); o += 8;
        packet[o++] = (byte)pCount;
        for (var i = 0; i < pCount; i++)
        {
            var pm = social.Players[i];
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(o), pm.Id); o += 4;
            var packedPingSkin = (ushort)((Math.Min(pm.PingMs, (ushort)8191) & 0x1FFF) | ((pm.Skin & 7) << 13));
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(o), packedPingSkin); o += 2;
            var nl = WriteUtf8Clamped(pm.Name, packet.AsSpan(o + 1, Math.Min(32, packet.Length - o - 1)));
            packet[o++] = (byte)nl;
            o += nl;
        }
        packet[o++] = (byte)cCount;
        for (var i = 0; i < cCount; i++)
        {
            var ch = social.Chats[i];
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(o), ch.Sequence); o += 4;
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(o), ch.SenderId); o += 4;
            var tl = WriteUtf8Clamped(ch.Text, packet.AsSpan(o + 1, Math.Min(128, packet.Length - o - 1)));
            packet[o++] = (byte)tl;
            o += tl;
        }
        packet[o++] = (byte)mCount;
        for (var i = 0; i < mCount; i++)
        {
            var mk = social.Markers[i];
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(o), mk.Id); o += 4;
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(o), mk.SenderId); o += 4;
            packet[o++] = mk.Kind;
            PresencePacket.WritePosition(packet.AsSpan(o), mk.Position); o += PresencePacket.PositionSize;
        }
        inner.CopyTo(packet, o);
        return packet;
    }

    private static int MeasureUtf8Clamped(string? text, int maxBytes)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var total = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var b = c < 0x80 ? 1 : c < 0x800 ? 2 : 3;
            if (total + b > maxBytes) break;
            total += b;
        }
        return total;
    }

    private static int WriteUtf8Clamped(string? text, Span<byte> dest)
    {
        if (string.IsNullOrEmpty(text) || dest.IsEmpty) return 0;
        var len = text.Length;
        var maxBytes = dest.Length;
        var total = 0;
        var chars = 0;
        for (var i = 0; i < len; i++)
        {
            var c = text[i];
            var b = c < 0x80 ? 1 : c < 0x800 ? 2 : 3;
            if (total + b > maxBytes) break;
            total += b;
            chars = i + 1;
        }
        return chars == 0 ? 0 : Encoding.UTF8.GetBytes(text.AsSpan(0, chars), dest);
    }

    public static bool ReadSocialHost(ref ReadOnlySpan<byte> packet, out SocialHostPacket? social)
    {
        social = null;
        if (packet.Length < 11) return false;
        var o = 0;
        var echo = BinaryPrimitives.ReadInt64LittleEndian(packet[o..]); o += 8;
        var pCount = (int)packet[o++];
        if (pCount > 16) return false;
        var pList = new SocialPlayerMeta[pCount];
        for (var i = 0; i < pCount; i++)
        {
            if (packet.Length < o + 7) return false;
            var id = BinaryPrimitives.ReadInt32LittleEndian(packet[o..]); o += 4;
            var packedPingSkin = BinaryPrimitives.ReadUInt16LittleEndian(packet[o..]); o += 2;
            var ping = (ushort)(packedPingSkin & 0x1FFF);
            var skin = (byte)((packedPingSkin >> 13) & 7);
            var nl = (int)packet[o++];
            if (nl > 32 || packet.Length < o + nl) return false;
            var nm = nl == 0 ? "" : Encoding.UTF8.GetString(packet.Slice(o, nl)); o += nl;
            pList[i] = new SocialPlayerMeta(id, ping, nm, skin);
        }
        if (packet.Length < o + 1) return false;
        var cCount = (int)packet[o++];
        if (cCount > 12) return false;
        var cList = new SocialChatMessage[cCount];
        for (var i = 0; i < cCount; i++)
        {
            if (packet.Length < o + 9) return false;
            var seq = BinaryPrimitives.ReadInt32LittleEndian(packet[o..]); o += 4;
            var sid = BinaryPrimitives.ReadInt32LittleEndian(packet[o..]); o += 4;
            var tl = (int)packet[o++];
            if (tl > 128 || packet.Length < o + tl) return false;
            var txt = tl == 0 ? "" : Encoding.UTF8.GetString(packet.Slice(o, tl)); o += tl;
            cList[i] = new SocialChatMessage(seq, sid, txt);
        }
        if (packet.Length < o + 1) return false;
        var mCount = (int)packet[o++];
        if (mCount > 32 || packet.Length < o + mCount * 21) return false;
        var mList = new SocialMarker[mCount];
        for (var i = 0; i < mCount; i++)
        {
            var mid = BinaryPrimitives.ReadInt32LittleEndian(packet[o..]); o += 4;
            var sid = BinaryPrimitives.ReadInt32LittleEndian(packet[o..]); o += 4;
            var kind = packet[o++];
            var pos = PresencePacket.ReadPosition(packet[o..]); o += PresencePacket.PositionSize;
            mList[i] = new SocialMarker(mid, sid, kind, pos);
        }
        packet = packet[o..];
        social = new SocialHostPacket(echo, pList, cList, mList);
        return true;
    }

    public static byte[] WriteWorldExtras(byte[] inner, WorldExtrasSnapshot? extras, bool extended = false)
    {
        if (extras == null)
        {
            var empty = new byte[1 + inner.Length];
            empty[0] = 0;
            inner.CopyTo(empty, 1);
            return empty;
        }
        var elevCount = Math.Min(extras.ElevatorTargets.Length, MaxElevators);
        var lookCount = Math.Min(extras.RobotLooks.Length, MaxRobotLooks);
        var codeBytes = extended ? Encoding.UTF8.GetBytes(extras.SafeCode ?? "") : Array.Empty<byte>();
        if (codeBytes.Length > 64) codeBytes = codeBytes[..64];
        var bonuses = extended && extras.Bonuses != null ? extras.Bonuses : Array.Empty<TimedBonusInfo>();
        var bonusCount = Math.Min(bonuses.Length, MaxBonuses);
        var extSize = extended ? 7 * sizeof(ulong) + 1 + codeBytes.Length + 1 + bonusCount * 9 : 0;
        var headerSize = 1 + 6 * sizeof(ulong) + sizeof(int) + 2 + elevCount + lookCount * RobotLookSize + extSize;
        var packet = new byte[headerSize + inner.Length];
        packet[0] = (byte)(extended ? 2 : 1);
        var data = packet.AsSpan(1);
        BinaryPrimitives.WriteUInt64LittleEndian(data, extras.Doors); data = data[8..];
        BinaryPrimitives.WriteUInt64LittleEndian(data, extras.DoorHinges); data = data[8..];
        BinaryPrimitives.WriteUInt64LittleEndian(data, extras.ElevatorHatches); data = data[8..];
        BinaryPrimitives.WriteUInt64LittleEndian(data, extras.Safes); data = data[8..];
        BinaryPrimitives.WriteUInt64LittleEndian(data, extras.ShatteredTargets); data = data[8..];
        BinaryPrimitives.WriteUInt64LittleEndian(data, extras.CoinPiles); data = data[8..];
        BinaryPrimitives.WriteInt32LittleEndian(data, extras.ReplantGeneration); data = data[4..];
        data[0] = (byte)elevCount;
        data[1] = (byte)lookCount;
        data = data[2..];
        for (var i = 0; i < elevCount; i++)
            data[i] = extras.ElevatorTargets[i];
        data = data[elevCount..];
        for (var i = 0; i < lookCount; i++, data = data[RobotLookSize..])
        {
            var look = extras.RobotLooks[i];
            BinaryPrimitives.WriteInt32LittleEndian(data, look.Id);
            data[4] = look.Expression;
            data[5] = look.Flags;
            data[6] = look.FakeBoxCount;
            BinaryPrimitives.WriteInt32LittleEndian(data[7..], look.CollectedCarrots);
            BinaryPrimitives.WriteSingleLittleEndian(data[11..], look.DigSpeed);
            BinaryPrimitives.WriteSingleLittleEndian(data[15..], look.LoadingSpeed);
        }
        if (extended)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(data, extras.Fountains); data = data[8..];
            BinaryPrimitives.WriteUInt64LittleEndian(data, extras.Cats); data = data[8..];
            BinaryPrimitives.WriteUInt64LittleEndian(data, extras.Chests); data = data[8..];
            BinaryPrimitives.WriteUInt64LittleEndian(data, extras.Collectables); data = data[8..];
            BinaryPrimitives.WriteUInt64LittleEndian(data, extras.PullableProps); data = data[8..];
            BinaryPrimitives.WriteUInt64LittleEndian(data, extras.PropellerBoxes); data = data[8..];
            BinaryPrimitives.WriteUInt64LittleEndian(data, extras.EnergyBalls); data = data[8..];
            data[0] = (byte)codeBytes.Length; data = data[1..];
            codeBytes.CopyTo(data); data = data[codeBytes.Length..];
            data[0] = (byte)bonusCount; data = data[1..];
            for (var i = 0; i < bonusCount; i++, data = data[9..])
            {
                data[0] = bonuses[i].Type;
                BinaryPrimitives.WriteSingleLittleEndian(data[1..], bonuses[i].Value);
                BinaryPrimitives.WriteSingleLittleEndian(data[5..], bonuses[i].Remaining);
            }
        }
        inner.CopyTo(packet, headerSize);
        return packet;
    }

    public static bool ReadWorldExtras(ref ReadOnlySpan<byte> packet, out WorldExtrasSnapshot? extras)
    {
        extras = null;
        if (packet.IsEmpty)
            return false;
        var present = packet[0];
        if (present == 0)
        {
            packet = packet[1..];
            return true;
        }
        const int fixedSize = 1 + 6 * sizeof(ulong) + sizeof(int) + 2;
        if ((present != 1 && present != 2) || packet.Length < fixedSize)
            return false;
        var extended = present == 2;
        var data = packet[1..];
        var doors = BinaryPrimitives.ReadUInt64LittleEndian(data); data = data[8..];
        var doorHinges = BinaryPrimitives.ReadUInt64LittleEndian(data); data = data[8..];
        var elevatorHatches = BinaryPrimitives.ReadUInt64LittleEndian(data); data = data[8..];
        var safes = BinaryPrimitives.ReadUInt64LittleEndian(data); data = data[8..];
        var shatteredTargets = BinaryPrimitives.ReadUInt64LittleEndian(data); data = data[8..];
        var coinPiles = BinaryPrimitives.ReadUInt64LittleEndian(data); data = data[8..];
        var replantGen = BinaryPrimitives.ReadInt32LittleEndian(data); data = data[4..];
        var elevCount = (int)data[0];
        var lookCount = (int)data[1];
        data = data[2..];
        var varSize = elevCount + lookCount * RobotLookSize;
        if (elevCount > MaxElevators || lookCount > MaxRobotLooks || data.Length < varSize)
            return false;
        var elevTargets = elevCount == 0 ? Array.Empty<byte>() : data[..elevCount].ToArray();
        data = data[elevCount..];
        var looks = lookCount == 0 ? Array.Empty<RobotLook>() : new RobotLook[lookCount];
        for (var i = 0; i < lookCount; i++, data = data[RobotLookSize..])
        {
            looks[i] = new RobotLook(
                BinaryPrimitives.ReadInt32LittleEndian(data),
                data[4], data[5], data[6],
                BinaryPrimitives.ReadInt32LittleEndian(data[7..]),
                BinaryPrimitives.ReadSingleLittleEndian(data[11..]),
                BinaryPrimitives.ReadSingleLittleEndian(data[15..]));
        }
        var consumed = fixedSize + varSize;
        ulong fountains = 0, cats = 0, chests = 0, collectables = 0, props = 0, propBoxes = 0, energyBalls = 0;
        var safeCode = "";
        TimedBonusInfo[]? bonuses = null;
        if (extended)
        {
            if (packet.Length < consumed + 7 * 8 + 2) return false;
            var ext = packet[consumed..];
            fountains = BinaryPrimitives.ReadUInt64LittleEndian(ext); ext = ext[8..];
            cats = BinaryPrimitives.ReadUInt64LittleEndian(ext); ext = ext[8..];
            chests = BinaryPrimitives.ReadUInt64LittleEndian(ext); ext = ext[8..];
            collectables = BinaryPrimitives.ReadUInt64LittleEndian(ext); ext = ext[8..];
            props = BinaryPrimitives.ReadUInt64LittleEndian(ext); ext = ext[8..];
            propBoxes = BinaryPrimitives.ReadUInt64LittleEndian(ext); ext = ext[8..];
            energyBalls = BinaryPrimitives.ReadUInt64LittleEndian(ext); ext = ext[8..];
            var clen = (int)ext[0]; ext = ext[1..];
            if (clen > 64 || ext.Length < clen + 1) return false;
            safeCode = clen == 0 ? "" : Encoding.UTF8.GetString(ext[..clen]); ext = ext[clen..];
            var bcnt = (int)ext[0]; ext = ext[1..];
            if (bcnt > MaxBonuses || ext.Length < bcnt * 9) return false;
            bonuses = bcnt == 0 ? Array.Empty<TimedBonusInfo>() : new TimedBonusInfo[bcnt];
            for (var i = 0; i < bcnt; i++, ext = ext[9..])
                bonuses[i] = new TimedBonusInfo(ext[0], BinaryPrimitives.ReadSingleLittleEndian(ext[1..]), BinaryPrimitives.ReadSingleLittleEndian(ext[5..]));
            consumed += 7 * 8 + 1 + clen + 1 + bcnt * 9;
        }
        packet = packet[consumed..];
        extras = new WorldExtrasSnapshot(doors, doorHinges, elevatorHatches, elevTargets, safes, shatteredTargets, coinPiles, replantGen, looks,
            fountains, cats, chests, collectables, props, propBoxes, energyBalls, safeCode, bonuses);
        return true;
    }

    public static byte[] WriteLooseAck(byte[] inner, int ackedRevision)
    {
        var packet = new byte[LooseAckSize + inner.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet, Math.Max(0, ackedRevision));
        inner.CopyTo(packet, LooseAckSize);
        return packet;
    }

    public static bool ReadLooseAck(ref ReadOnlySpan<byte> packet, out int ackedRevision)
    {
        ackedRevision = 0;
        if (packet.Length < LooseAckSize)
            return false;
        ackedRevision = BinaryPrimitives.ReadInt32LittleEndian(packet);
        if (ackedRevision < 0)
            return false;
        packet = packet[LooseAckSize..];
        return true;
    }

    public static byte[] WriteLooseDelta(byte[] inner, LooseRootDelta? delta, bool includeRevisions = false)
    {
        if (delta == null || (!delta.FullReset && delta.Upserts.Length == 0 && delta.Removals.Length == 0))
        {
            var empty = new byte[1 + inner.Length];
            empty[0] = 0;
            inner.CopyTo(empty, 1);
            return empty;
        }
        var upserts = delta.Upserts.Length > MaxLooseDeltaUpserts ? delta.Upserts.AsSpan(0, MaxLooseDeltaUpserts) : delta.Upserts.AsSpan();
        var removals = delta.Removals.Length > MaxLooseDeltaRemovals ? delta.Removals.AsSpan(0, MaxLooseDeltaRemovals) : delta.Removals.AsSpan();
        var prefixSize = includeRevisions ? 1 + 2 * sizeof(int) + 2 * sizeof(ushort) : 1 + 2 * sizeof(ushort);
        var headerSize = prefixSize + upserts.Length * LooseRootSize + removals.Length * sizeof(int);
        var packet = new byte[headerSize + inner.Length];
        packet[0] = (byte)(delta.FullReset ? 3 : 1);
        var offset = 1;
        if (includeRevisions)
        {
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(offset), delta.Revision);
            offset += sizeof(int);
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(offset), delta.BaseRevision);
            offset += sizeof(int);
        }
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(offset), (ushort)upserts.Length);
        offset += sizeof(ushort);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(offset), (ushort)removals.Length);
        offset += sizeof(ushort);
        var data = packet.AsSpan(offset);
        for (var i = 0; i < upserts.Length; i++, data = data[LooseRootSize..])
            WriteRoot(data, upserts[i]);
        for (var i = 0; i < removals.Length; i++, data = data[sizeof(int)..])
            BinaryPrimitives.WriteInt32LittleEndian(data, removals[i]);
        inner.CopyTo(packet, headerSize);
        return packet;
    }

    public static bool ReadLooseDelta(ref ReadOnlySpan<byte> packet, out LooseRootDelta? delta, bool includeRevisions = false)
    {
        delta = null;
        if (packet.IsEmpty)
            return false;
        var flags = packet[0];
        if (flags == 0)
        {
            packet = packet[1..];
            return true;
        }
        var prefixSize = includeRevisions ? 1 + 2 * sizeof(int) + 2 * sizeof(ushort) : 1 + 2 * sizeof(ushort);
        if ((flags != 1 && flags != 3) || packet.Length < prefixSize)
            return false;
        var offset = 1;
        var revision = 0;
        var baseRevision = 0;
        if (includeRevisions)
        {
            revision = BinaryPrimitives.ReadInt32LittleEndian(packet[offset..]);
            offset += sizeof(int);
            baseRevision = BinaryPrimitives.ReadInt32LittleEndian(packet[offset..]);
            offset += sizeof(int);
            if (revision <= 0 || baseRevision < 0)
                return false;
        }
        var upsertCount = BinaryPrimitives.ReadUInt16LittleEndian(packet[offset..]);
        offset += sizeof(ushort);
        var removalCount = BinaryPrimitives.ReadUInt16LittleEndian(packet[offset..]);
        offset += sizeof(ushort);
        var payloadSize = upsertCount * LooseRootSize + removalCount * sizeof(int);
        if (upsertCount > MaxLooseDeltaUpserts || removalCount > MaxLooseDeltaRemovals || packet.Length < offset + payloadSize)
            return false;
        var data = packet.Slice(offset, payloadSize);
        var upserts = upsertCount == 0 ? Array.Empty<LooseRoot>() : new LooseRoot[upsertCount];
        for (var i = 0; i < upsertCount; i++, data = data[LooseRootSize..])
        {
            var root = ReadRoot(data);
            if (!root.IsValid)
                return false;
            upserts[i] = root;
        }
        var removals = removalCount == 0 ? Array.Empty<int>() : new int[removalCount];
        for (var i = 0; i < removalCount; i++, data = data[sizeof(int)..])
        {
            var id = BinaryPrimitives.ReadInt32LittleEndian(data);
            if (id <= 0)
                return false;
            removals[i] = id;
        }
        packet = packet[(offset + payloadSize)..];
        delta = new LooseRootDelta(flags == 3, upserts, removals, revision, baseRevision);
        return true;
    }

    public static byte[] WriteTutorial(byte[] inner, string? objective)
    {
        var bytes = string.IsNullOrEmpty(objective) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(objective);
        if (bytes.Length > MaxTutorialBytes)
            bytes = bytes[..MaxTutorialBytes];
        var packet = new byte[sizeof(ushort) + bytes.Length + inner.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(packet, (ushort)bytes.Length);
        bytes.CopyTo(packet, sizeof(ushort));
        inner.CopyTo(packet, sizeof(ushort) + bytes.Length);
        return packet;
    }

    public static bool ReadTutorial(ref ReadOnlySpan<byte> packet, out string? objective)
    {
        objective = null;
        if (packet.Length < sizeof(ushort))
            return false;
        var length = BinaryPrimitives.ReadUInt16LittleEndian(packet);
        if (length > MaxTutorialBytes || packet.Length < sizeof(ushort) + length)
            return false;
        if (length > 0)
            objective = Encoding.UTF8.GetString(packet.Slice(sizeof(ushort), length));
        packet = packet[(sizeof(ushort) + length)..];
        return true;
    }

    public static byte[] WriteTeam(byte[] shared, TeamWorld world, TeamProgress? progress, RootPickup[] pickups)
    {
        var length = progress == null ? 0 : ProgressSize + progress.Levels.Length * sizeof(ushort) + pickups.Length * PickupSize;
        var packet = new byte[TeamHeaderSize + shared.Length + length];
        BinaryPrimitives.WriteUInt16LittleEndian(packet, checked((ushort)shared.Length));
        packet[2] = (byte)world.Mode;
        world.Catalog.TryWriteBytes(packet.AsSpan(3));
        world.Upgrades.TryWriteBytes(packet.AsSpan(19));
        shared.CopyTo(packet, TeamHeaderSize);
        if (progress == null)
            return packet;

        var data = packet.AsSpan(TeamHeaderSize + shared.Length);
        BinaryPrimitives.WriteInt32LittleEndian(data, progress.Keys);
        BinaryPrimitives.WriteInt32LittleEndian(data[4..], progress.Mandragoras);
        BinaryPrimitives.WriteInt32LittleEndian(data[8..], progress.UltimatePoints);
        data[12] = progress.UpgradeRequirements;
        data[13] = (byte)pickups.Length;
        BinaryPrimitives.WriteUInt16LittleEndian(data[14..], (ushort)progress.Levels.Length);
        data = data[ProgressSize..];
        foreach (var level in progress.Levels)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data, level);
            data = data[sizeof(ushort)..];
        }
        foreach (var pickup in pickups)
        {
            WriteRoot(data, pickup.Root);
            PresencePacket.WritePosition(data[LooseRootSize..], pickup.Destination);
            BinaryPrimitives.WriteSingleLittleEndian(data[(PickupSize - sizeof(float))..], pickup.Duration);
            data = data[PickupSize..];
        }
        return packet;
    }

    public static bool ReadTeam(ReadOnlySpan<byte> packet, out ReadOnlySpan<byte> shared, out TeamWorld world,
        out TeamProgress? progress, out RootPickup[] pickups)
    {
        shared = default;
        world = default;
        progress = null;
        pickups = Array.Empty<RootPickup>();
        if (packet.Length < TeamHeaderSize)
            return false;
        var length = BinaryPrimitives.ReadUInt16LittleEndian(packet);
        world = new TeamWorld((TeamWorldMode)packet[2], new Guid(packet.Slice(3, 16)), new Guid(packet.Slice(19, 16)));
        if (!world.IsValid || length == 0 || length > packet.Length - TeamHeaderSize)
            return false;
        shared = packet.Slice(TeamHeaderSize, length);
        var data = packet[(TeamHeaderSize + length)..];
        if (data.IsEmpty)
            return true;
        if (world.Mode != TeamWorldMode.Active || data.Length < ProgressSize)
            return false;
        var keys = BinaryPrimitives.ReadInt32LittleEndian(data);
        var mandragoras = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        var points = BinaryPrimitives.ReadInt32LittleEndian(data[8..]);
        var requirements = data[12];
        var pickupCount = data[13];
        var levelCount = BinaryPrimitives.ReadUInt16LittleEndian(data[14..]);
        data = data[ProgressSize..];
        if (keys < 0 || mandragoras < 0 || points < 0 || (requirements & ~0b110) != 0 || levelCount > MaxUpgrades ||
            pickupCount > MaxPickups || data.Length != levelCount * sizeof(ushort) + pickupCount * PickupSize)
            return false;

        var levels = new ushort[levelCount];
        for (var index = 0; index < levels.Length; index++, data = data[sizeof(ushort)..])
            levels[index] = BinaryPrimitives.ReadUInt16LittleEndian(data);
        pickups = new RootPickup[pickupCount];
        var ids = new HashSet<int>();
        for (var index = 0; index < pickups.Length; index++, data = data[PickupSize..])
        {
            var pickup = new RootPickup(ReadRoot(data), PresencePacket.ReadPosition(data[LooseRootSize..]),
                BinaryPrimitives.ReadSingleLittleEndian(data[(PickupSize - sizeof(float))..]));
            if (!pickup.IsValid || !ids.Add(pickup.Root.Id))
                return false;
            pickups[index] = pickup;
        }
        progress = new TeamProgress(keys, mandragoras, points, requirements, levels);
        return true;
    }

    private static void WriteRoot(Span<byte> data, LooseRoot root)
    {
        BinaryPrimitives.WriteInt32LittleEndian(data, root.Id);
        data[sizeof(int)] = root.Manager;
        PresencePacket.WritePosition(data[LooseRootHeaderSize..], root.Position);
        WriteRotation(data[(LooseRootHeaderSize + PresencePacket.PositionSize)..], root.Rotation);
        BinaryPrimitives.WriteSingleLittleEndian(data[(LooseRootSize - sizeof(float))..], root.Scale);
    }

    private static LooseRoot ReadRoot(ReadOnlySpan<byte> data) => new(BinaryPrimitives.ReadInt32LittleEndian(data), data[sizeof(int)],
        PresencePacket.ReadPosition(data[LooseRootHeaderSize..]), ReadRotation(data[(LooseRootHeaderSize + PresencePacket.PositionSize)..]),
        BinaryPrimitives.ReadSingleLittleEndian(data[(LooseRootSize - sizeof(float))..]));

    private static void WriteActor(Span<byte> data, FarmActor actor)
    {
        BinaryPrimitives.WriteInt32LittleEndian(data, actor.Id);
        data[4] = (byte)actor.Kind;
        data[5] = actor.Type;
        data[6] = (byte)actor.State;
        BinaryPrimitives.WriteInt32LittleEndian(data[7..], actor.Owner);
        BinaryPrimitives.WriteInt32LittleEndian(data[11..], actor.Quantity);
        PresencePacket.WritePosition(data[15..], actor.Position);
        WriteRotation(data[27..], actor.Rotation);
    }

    private static FarmActor ReadActor(ReadOnlySpan<byte> data) => new(BinaryPrimitives.ReadInt32LittleEndian(data),
        (FarmActorKind)data[4], data[5], (FarmActorState)data[6], BinaryPrimitives.ReadInt32LittleEndian(data[7..]),
        BinaryPrimitives.ReadInt32LittleEndian(data[11..]), PresencePacket.ReadPosition(data[15..]), ReadRotation(data[27..]));

    private static void WriteRotation(Span<byte> data, Quaternion rotation)
    {
        BinaryPrimitives.WriteSingleLittleEndian(data, rotation.X);
        BinaryPrimitives.WriteSingleLittleEndian(data[4..], rotation.Y);
        BinaryPrimitives.WriteSingleLittleEndian(data[8..], rotation.Z);
        BinaryPrimitives.WriteSingleLittleEndian(data[12..], rotation.W);
    }

    private static Quaternion ReadRotation(ReadOnlySpan<byte> data) => new(BinaryPrimitives.ReadSingleLittleEndian(data),
        BinaryPrimitives.ReadSingleLittleEndian(data[4..]), BinaryPrimitives.ReadSingleLittleEndian(data[8..]),
        BinaryPrimitives.ReadSingleLittleEndian(data[12..]));

    private static Span<byte> WriteLegacy(byte[] packet, byte[] presence)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(packet, checked((ushort)presence.Length));
        presence.CopyTo(packet, LegacySize);
        return packet.AsSpan(LegacySize + presence.Length);
    }

    private static bool ReadLegacy(ref ReadOnlySpan<byte> packet, out ReadOnlySpan<byte> presence)
    {
        presence = default;
        if (packet.Length < LegacySize)
            return false;
        var length = BinaryPrimitives.ReadUInt16LittleEndian(packet);
        if (length == 0 || length > packet.Length - LegacySize)
            return false;
        presence = packet.Slice(LegacySize, length);
        packet = packet[(LegacySize + length)..];
        return true;
    }

    private static RootPageId ReadPageId(ReadOnlySpan<byte> data) => new(data[0], BinaryPrimitives.ReadInt32LittleEndian(data[1..]));

    private static void WritePageId(Span<byte> data, RootPageId id)
    {
        data[0] = id.Manager;
        BinaryPrimitives.WriteInt32LittleEndian(data[1..], id.Index);
    }

    private static bool ReadPage(ref ReadOnlySpan<byte> data, [NotNullWhen(true)] out RootPage? page)
    {
        page = null;
        if (data.Length < PageHeaderSize)
            return false;
        var id = ReadPageId(data);
        var mask = BinaryPrimitives.ReadUInt64LittleEndian(data[PageIdSize..]);
        data = data[PageHeaderSize..];
        if (!id.IsValid || data.Length < BitOperations.PopCount(mask) * sizeof(ulong))
            return false;
        var words = mask == 0 ? Array.Empty<ulong>() : new ulong[RootPageId.Words];
        while (mask != 0)
        {
            var index = BitOperations.TrailingZeroCount(mask);
            words[index] = BinaryPrimitives.ReadUInt64LittleEndian(data);
            if (words[index] == 0)
                return false;
            data = data[sizeof(ulong)..];
            mask &= mask - 1;
        }
        page = new RootPage(id, words);
        return true;
    }
}
