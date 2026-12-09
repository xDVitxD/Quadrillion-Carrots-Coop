using System.Security.Cryptography;
using QuadrillionCarrots;

namespace QuadrillionCarrotsCoop;

internal sealed class ZoneCatalog
{
    private const int MaxZones = 64;
    private readonly int scene;
    private readonly int worldZoneCount;
    private readonly Guid id;
    private readonly Zone[] zones;

    private ZoneCatalog(int scene, int worldZoneCount, Guid id, Zone[] zones)
    {
        this.scene = scene;
        this.worldZoneCount = worldZoneCount;
        this.id = id;
        this.zones = zones;
    }

    public static ZoneCatalog? Create(WorldService world)
    {
        var ordered = new SortedDictionary<string, Zone>(StringComparer.Ordinal);
        var worldZones = world.Zones;
        foreach (var zone in worldZones)
        {
            // Zones without ordinary gates are controlled by other game mechanics.
            if (zone == null || zone._gates is not { Length: > 0 })
                continue;

            var saveId = WorldSaveId.For(zone);
            if (string.IsNullOrEmpty(saveId) || !ordered.TryAdd(saveId, zone) || ordered.Count > MaxZones)
                return null;
        }
        var scene = world.GameplaySceneIndex;
        if (ordered.Count == 0 || scene < 0)
            return null;

        // The same bits refer to the same native save IDs only when both worlds have this catalog.
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        foreach (var saveId in ordered.Keys)
            writer.Write(saveId);
        writer.Flush();
        var digest = SHA256.HashData(data.ToArray());
        return new ZoneCatalog(scene, worldZones.Count, new Guid(digest.AsSpan(0, 16)), ordered.Values.ToArray());
    }

    public bool IsCurrent(WorldService world) => scene == world.GameplaySceneIndex &&
        worldZoneCount == world.Zones.Count && zones.All(zone => zone != null);

    public ZoneSnapshot Capture()
    {
        var unlocked = 0UL;
        for (var index = 0; index < zones.Length; index++)
        {
            if (zones[index].IsUnlocked)
                unlocked |= 1UL << index;
        }
        return new ZoneSnapshot(scene, id, unlocked);
    }

    public bool Matches(ZoneSnapshot snapshot) => snapshot.Scene == scene && snapshot.Catalog == id &&
        (zones.Length == MaxZones || snapshot.Unlocked >> zones.Length == 0);

    public void OpenHostZones(ZoneSnapshot snapshot)
    {
        if (!Matches(snapshot))
            return;

        bool progressed;
        do
        {
            progressed = false;
            for (var index = 0; index < zones.Length; index++)
            {
                var zone = zones[index];
                if (zone.IsUnlocked || (snapshot.Unlocked & (1UL << index)) == 0)
                    continue;

                foreach (var gate in zone._gates)
                {
                    if (gate == null || gate.IsDemoLocked || !gate.HasUnlockedZone)
                        continue;

                    zone.Unlock(0f);
                    progressed = true;
                    break;
                }
            }
        } while (progressed);
    }
}
