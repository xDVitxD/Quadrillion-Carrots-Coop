using System.Security.Cryptography;
using QuadrillionCarrots;
using QuadrillionCarrots.Upgrades;

namespace QuadrillionCarrotsCoop;

internal sealed class NativeFarmUpgrades
{
    private readonly WorldService world;
    private readonly Upgrade[] levels;
    private readonly Upgrade? backpack;
    private readonly Upgrade? carrotPrice;
    private const byte SellPointRequirement = 1 << (int)UpgradeGroupUnlockRequirement.SellPointPurchase;
    private const byte FountainRequirement = 1 << (int)UpgradeGroupUnlockRequirement.FountainDrink;

    private NativeFarmUpgrades(WorldService world, Guid id, Upgrade[] levels)
    {
        this.world = world;
        Id = id;
        this.levels = levels;
        backpack = levels.Select(upgrade => upgrade.TryCast<InventoryUpgrade>()).FirstOrDefault(upgrade => upgrade != null);
        carrotPrice = levels.Select(upgrade => upgrade.TryCast<CarrotPriceUpgrade>()).FirstOrDefault(upgrade => upgrade != null);
    }

    public Guid Id { get; }

    public static NativeFarmUpgrades? Create(WorldService world)
    {
        if (Game.Config?.Upgrades is not { } groups)
            return null;

        var entries = new SortedDictionary<string, Upgrade>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            if (group == null)
                continue;
            var upgrades = group.Upgrades?.ToArray() ?? Array.Empty<Upgrade>();
            foreach (var upgrade in upgrades.Append(group.Ultimate))
            {
                if (upgrade == null)
                    continue;
                if (string.IsNullOrEmpty(upgrade.Id) || upgrade.MaxLevel is < 0 or >= ushort.MaxValue ||
                    (entries.TryGetValue(upgrade.Id, out var previous) && previous.Pointer != upgrade.Pointer))
                    return null;
                entries[upgrade.Id] = upgrade;
            }
        }
        if (entries.Count > SharedWorldPacket.MaxUpgrades)
            return null;

        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        foreach (var (key, upgrade) in entries)
        {
            writer.Write(key);
            writer.Write(upgrade.MaxLevel);
            writer.Write((int)upgrade.Currency);
        }
        writer.Flush();
        return new NativeFarmUpgrades(world, new Guid(SHA256.HashData(data.ToArray()).AsSpan(0, 16)), entries.Values.ToArray());
    }

    public UpgradeOffers Read() => new(ReadOffer(backpack), ReadOffer(carrotPrice));

    public TeamProgress Capture()
    {
        var inventory = world.Inventory;
        var captured = new ushort[levels.Length];
        for (var i = 0; i < levels.Length; i++)
            captured[i] = (ushort)Math.Clamp(levels[i].CurrentLevel, 0, levels[i].MaxLevel);
        return new TeamProgress(Math.Max(0, inventory.Keys.Value), Math.Max(0, inventory.Mandragoras.Value),
            Math.Max(0, inventory.UltimatePoints.Value), ReadRequirements(), captured);
    }

    public int IndexOf(Upgrade upgrade) => Array.FindIndex(levels, item => item.Pointer == upgrade.Pointer);

    public bool CanApply(TeamProgress progress) => progress.Levels.Length == levels.Length &&
        levels.Select((upgrade, index) => progress.Levels[index] <= upgrade.MaxLevel).All(valid => valid);

    public void Apply(TeamProgress progress)
    {
        var localRequirements = ReadRequirements();
        var unlocked = progress.UpgradeRequirements & ~localRequirements;
        if ((unlocked & SellPointRequirement) != 0)
            world.RecordSellPointPurchase();
        if ((unlocked & FountainRequirement) != 0)
            world.RecordFountainDrink();

        for (var index = 0; index < levels.Length; index++)
        {
            var upgrade = levels[index];
            if (upgrade.CurrentLevel > progress.Levels[index])
                upgrade.ResetLevel();
            while (upgrade.CurrentLevel < progress.Levels[index])
            {
                var before = upgrade.CurrentLevel;
                upgrade.Unlock();
                if (upgrade.CurrentLevel <= before)
                    break;
            }
        }

        var inventory = world.Inventory;
        if (inventory.Keys.Value != progress.Keys)
            inventory.Keys.Value = progress.Keys;
        if (inventory.Mandragoras.Value != progress.Mandragoras)
            inventory.Mandragoras.Value = progress.Mandragoras;
        if (inventory.UltimatePoints.Value != progress.UltimatePoints)
            inventory.UltimatePoints.Value = progress.UltimatePoints;
    }

    private byte ReadRequirements()
    {
        byte result = 0;
        foreach (var group in Game.Config.Upgrades)
        {
            if (group != null && group._unlockRequirement != UpgradeGroupUnlockRequirement.None && group.MeetsUnlockRequirement)
                result |= (byte)(1 << (int)group._unlockRequirement);
        }
        return result;
    }

    public bool TryPurchase(UpgradeRequest request)
    {
        var upgrade = request.Kind switch
        {
            FarmUpgradeKind.Backpack => backpack,
            FarmUpgradeKind.CarrotPrice => carrotPrice,
            _ => null
        };
        return world.IsPaused && upgrade != null && ReadOffer(upgrade).Matches(request) && TryPurchase(upgrade, request.Level);
    }

    public bool TryPurchase(int index, int level) => index >= 0 && index < levels.Length && TryPurchase(levels[index], level);

    private bool TryPurchase(Upgrade upgrade, int level)
    {
        if (!world.IsLoaded || world.IsLoading || Game.State?.IsTransitioning != false || upgrade.CurrentLevel != level ||
            upgrade.IsDemoLocked || upgrade.IsMaxLevel || !world.IsUpgradeAvailable(upgrade))
            return false;

        var cost = upgrade.GetNextLevelCost();
        if (!float.IsFinite(cost) || cost < 0)
            return false;
        var inventory = world.Inventory;
        var coins = inventory.Coins.Value;
        var points = inventory.UltimatePoints.Value;
        if (upgrade.Currency == ResourceType.Coins)
        {
            if (!inventory.RemoveMoney(cost))
                return false;
        }
        else if (upgrade.Currency == ResourceType.UltimatePoint && cost <= points && cost == MathF.Truncate(cost))
            inventory.UltimatePoints.Value = points - (int)cost;
        else
            return false;

        try
        {
            upgrade.Unlock();
        }
        finally
        {
            if (upgrade.CurrentLevel == level)
            {
                if (inventory.Coins.Value != coins)
                    inventory.Coins.SetExact(coins);
                if (inventory.UltimatePoints.Value != points)
                    inventory.UltimatePoints.Value = points;
            }
        }
        return upgrade.CurrentLevel > level;
    }

    private static UpgradeOffer ReadOffer(Upgrade? upgrade)
    {
        if (upgrade == null)
            return default;

        var level = Math.Max(0, upgrade.CurrentLevel);
        var maxLevel = Math.Max(level, upgrade.MaxLevel);
        if (level < maxLevel && !upgrade.IsDemoLocked && !upgrade.IsMaxLevel && upgrade.Currency == ResourceType.Coins && upgrade.IsAvailable())
        {
            var price = upgrade.GetNextLevelCost();
            if (float.IsFinite(price) && price >= 0)
                return new UpgradeOffer(level, maxLevel, price, true);
        }
        return new UpgradeOffer(level, maxLevel, 0, false);
    }
}
