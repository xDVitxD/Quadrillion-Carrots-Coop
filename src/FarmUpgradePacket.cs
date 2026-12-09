using System.Buffers.Binary;

namespace QuadrillionCarrotsCoop;

internal enum FarmUpgradeKind : byte { Backpack = 1, CarrotPrice }
internal enum UpgradeOutcome : byte { None, Waiting, Purchased, Declined, Unavailable }

internal readonly record struct UpgradeRequest(int Sequence, int FarmId, FarmUpgradeKind Kind, int Level, float Price);
internal readonly record struct UpgradeReceipt(int Sequence, UpgradeOutcome Outcome);

internal readonly record struct UpgradeOffer(int Level, int MaxLevel, float Price, bool Available, int Requester = 0)
{
    public bool Matches(UpgradeRequest request) => Available && request.Level == Level && request.Price == Price;
}

internal readonly record struct UpgradeOffers(UpgradeOffer Backpack, UpgradeOffer CarrotPrice)
{
    public UpgradeOffer Get(FarmUpgradeKind kind) => kind switch
    {
        FarmUpgradeKind.Backpack => Backpack,
        FarmUpgradeKind.CarrotPrice => CarrotPrice,
        _ => default
    };
}

internal readonly record struct UpgradeView(UpgradeOffers? Offers, UpgradeReceipt Receipt);

internal static class FarmUpgradePacket
{
    private const int OfferSize = 3 * sizeof(int) + sizeof(float) + sizeof(byte);
    private const int ViewHeaderSize = sizeof(int) + 2 * sizeof(byte);
    public const int ViewSize = ViewHeaderSize + 2 * OfferSize;
    public const int RequestSize = 3 * sizeof(int) + sizeof(float) + sizeof(byte);

    public static void WriteRequest(Span<byte> data, UpgradeRequest request)
    {
        BinaryPrimitives.WriteInt32LittleEndian(data, request.Sequence);
        BinaryPrimitives.WriteInt32LittleEndian(data[4..], request.FarmId);
        BinaryPrimitives.WriteInt32LittleEndian(data[8..], request.Level);
        BinaryPrimitives.WriteSingleLittleEndian(data[12..], request.Price);
        data[16] = (byte)request.Kind;
    }

    public static bool TryReadRequest(ReadOnlySpan<byte> data, out UpgradeRequest request)
    {
        request = new UpgradeRequest(BinaryPrimitives.ReadInt32LittleEndian(data), BinaryPrimitives.ReadInt32LittleEndian(data[4..]),
            (FarmUpgradeKind)data[16], BinaryPrimitives.ReadInt32LittleEndian(data[8..]), BinaryPrimitives.ReadSingleLittleEndian(data[12..]));
        return request == default || (request.Sequence > 0 && request.FarmId > 0 && request.Level >= 0 &&
            request.Kind is FarmUpgradeKind.Backpack or FarmUpgradeKind.CarrotPrice && IsPrice(request.Price));
    }

    public static void WriteView(Span<byte> data, UpgradeView view)
    {
        BinaryPrimitives.WriteInt32LittleEndian(data, view.Receipt.Sequence);
        data[4] = (byte)view.Receipt.Outcome;
        if (view.Offers is not { } offers)
            return;

        data[5] = 1;
        WriteOffer(data[ViewHeaderSize..], offers.Backpack);
        WriteOffer(data[(ViewHeaderSize + OfferSize)..], offers.CarrotPrice);
    }

    public static bool TryReadView(ReadOnlySpan<byte> data, out UpgradeView view)
    {
        view = default;
        var sequence = BinaryPrimitives.ReadInt32LittleEndian(data);
        var outcome = (UpgradeOutcome)data[4];
        if (sequence < 0 || outcome > UpgradeOutcome.Unavailable || (sequence == 0) != (outcome == UpgradeOutcome.None) || data[5] > 1)
            return false;

        if (!TryReadOffer(data[ViewHeaderSize..], out var backpack) ||
            !TryReadOffer(data[(ViewHeaderSize + OfferSize)..], out var price))
            return false;

        var receipt = new UpgradeReceipt(sequence, outcome);
        if (data[5] == 0)
        {
            if (sequence == 0 || outcome == UpgradeOutcome.Waiting || backpack != default || price != default)
                return false;
            view = new UpgradeView(null, receipt);
        }
        else
            view = new UpgradeView(new UpgradeOffers(backpack, price), receipt);
        return true;
    }

    private static void WriteOffer(Span<byte> data, UpgradeOffer offer)
    {
        BinaryPrimitives.WriteInt32LittleEndian(data, offer.Level);
        BinaryPrimitives.WriteInt32LittleEndian(data[4..], offer.MaxLevel);
        BinaryPrimitives.WriteSingleLittleEndian(data[8..], offer.Price);
        BinaryPrimitives.WriteInt32LittleEndian(data[12..], offer.Requester);
        data[16] = offer.Available ? (byte)1 : (byte)0;
    }

    private static bool TryReadOffer(ReadOnlySpan<byte> data, out UpgradeOffer offer)
    {
        offer = new UpgradeOffer(BinaryPrimitives.ReadInt32LittleEndian(data), BinaryPrimitives.ReadInt32LittleEndian(data[4..]),
            BinaryPrimitives.ReadSingleLittleEndian(data[8..]), data[16] == 1, BinaryPrimitives.ReadInt32LittleEndian(data[12..]));
        return data[16] <= 1 && offer.Level >= 0 && offer.MaxLevel >= offer.Level && offer.Requester >= 0 &&
            (offer.Available ? offer.Level < offer.MaxLevel && IsPrice(offer.Price) : offer.Price == 0 && offer.Requester == 0);
    }

    private static bool IsPrice(float price) => float.IsFinite(price) && price >= 0;
}
