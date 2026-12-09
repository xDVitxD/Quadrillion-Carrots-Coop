extern alias UnityCore;

using System.Security.Cryptography;
using QuadrillionCarrots;

namespace QuadrillionCarrotsCoop;

internal sealed class FieldCatalog
{
    private readonly int scene;
    private readonly Guid id;
    private readonly Field[] fields;
    private readonly string[] labels;
    private FieldSave? progress;

    private FieldCatalog(int scene, Guid id, Field[] fields)
    {
        this.scene = scene;
        this.id = id;
        this.fields = fields;
        var zoneNames = fields.Select(field => field.Zone?.name ?? "Other").ToArray();
        labels = fields.Select((field, index) => $"{zoneNames[index]} / {field.Number}").ToArray();
        DisplayOrder = Enumerable.Range(0, fields.Length).OrderBy(index => zoneNames[index], StringComparer.Ordinal)
            .ThenBy(index => fields[index].Number).ToArray();
    }

    public int[] DisplayOrder { get; }
    public string Label(int index) => labels[index];

    public BedPosition Center(int index)
    {
        var center = fields[index].GetWorldCenter();
        return new BedPosition(center.x, center.y, center.z);
    }

    public int FindNearestUnfinished(FieldSnapshot snapshot, PlayerPose player)
    {
        var nearest = -1;
        var distance = float.PositiveInfinity;
        foreach (var index in DisplayOrder)
        {
            var field = snapshot.Fields[index];
            if (!field.IsOpen || field.Pulled >= field.Total)
                continue;

            var center = Center(index);
            if (!center.IsValid)
                continue;
            var next = center.DistanceSquared(player);
            if (next < distance)
            {
                nearest = index;
                distance = next;
            }
        }
        return nearest;
    }

    public static FieldCatalog? Create(WorldService world)
    {
        var ordered = new SortedDictionary<string, Field>(StringComparer.Ordinal);
        var nativeFields = world.Fields;
        var scene = world.GameplaySceneIndex;
        if (scene < 0 || nativeFields.Count is 0 or > WorldPacket.MaxFields)
            return null;

        foreach (var field in nativeFields)
        {
            if (field == null || WorldSaveId.For(field) is not { Length: > 0 } saveId || !ordered.TryAdd(saveId, field))
                return null;
        }

        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        foreach (var saveId in ordered.Keys)
            writer.Write(saveId);
        writer.Flush();
        var digest = SHA256.HashData(data.ToArray());
        return new FieldCatalog(scene, new Guid(digest.AsSpan(0, 16)), ordered.Values.ToArray());
    }

    public bool IsCurrent(WorldService world) => scene == world.GameplaySceneIndex &&
        fields.Length == world.Fields.Count && fields[0] != null;

    public bool Matches(FieldSnapshot? snapshot) => snapshot != null &&
        snapshot.Scene == scene && snapshot.Catalog == id && snapshot.Fields.Length == fields.Length;

    public void ApplyHostFields(FieldSnapshot snapshot)
    {
        if (!Matches(snapshot))
            return;
        for (var index = 0; index < fields.Length; index++)
        {
            var field = fields[index];
            var state = snapshot.Fields[index];
            if (field == null || field.IsDemoLocked)
                continue;
            if (state.IsOpen && !field.IsUnlocked && field.Zone is { IsUnlocked: true })
                field.Unlock();

            var totalChanged = state.Total > 0 && field.Total != state.Total;
            if (totalChanged)
                field.SetTotal(state.Total);

            var sold = Math.Min(state.Sold, field.Total);
            var pulled = Math.Min(state.Pulled, field.Total);
            var previous = state.PreviousRunSold ?? field._previousRunSold;
            if (!totalChanged && field.Pulled == pulled && field.SoldCount == sold && field.Collected == sold &&
                field._previousRunSold == previous)
                continue;

            // Restore updates the map and applies earned field bonuses without making a local sale.
            progress ??= new FieldSave();
            progress.Sold = sold;
            progress.Pulled = pulled;
            progress.PreviousRunSold = previous;
            progress.HasCollectionStarted = field.HasCollectionStarted || pulled > 0 || sold > 0;
            progress.HasPullTiming = field.HasPullTiming || pulled > 0;
            progress.CollectionSeconds = field.CollectionSeconds;
            progress.PullSeconds = field.PullSeconds;
            // Native Restore also accounts for previously loaded chunks by keeping the higher pull count.
            if (field.Pulled > pulled)
                field.Pulled = pulled;
            field.Restore(progress);
        }
    }

    public FieldSnapshot Capture()
    {
        var stats = new FieldStatus[fields.Length];
        for (var index = 0; index < fields.Length; index++)
        {
            var field = fields[index];
            stats[index] = new FieldStatus(Math.Max(0, field.Total), Math.Max(0, field.Pulled),
                Math.Max(0, field.SoldCount), field.IsUnlocked, Math.Max(0, field._previousRunSold));
        }
        return new FieldSnapshot(scene, id, stats);
    }
}
