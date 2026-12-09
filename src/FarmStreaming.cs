extern alias UnityCore;

using HarmonyLib;
using QuadrillionCarrots;
using UnityCore::UnityEngine;
using Chunk = QuadrillionCarrots.CarrotManagerBurst.Chunk;
using ChunkQueue = Il2CppSystem.Collections.Generic.List<UnityCore::UnityEngine.Vector2Int>;

namespace QuadrillionCarrotsCoop;

internal sealed class FarmStreaming
{
    private const int ChunksPerSnapshot = 4;
    private const int LoadIntervalMs = 200;
    private const int RestoreIntervalMs = 500;
    private long nextRestore;
    private readonly IReadOnlyList<CarrotManagerBurst> managers;
    private readonly Dictionary<int, Vector3> players = new();
    private readonly Dictionary<IntPtr, HashSet<Vector2Int>> needed = new();
    private readonly ChunkQueue pending = new();
    private readonly Il2CppSystem.Collections.Generic.ICollection<Vector2Int> pendingCollection;
    private long nextLoad;

    public FarmStreaming(IReadOnlyList<CarrotManagerBurst> managers)
    {
        this.managers = managers;
        pendingCollection = pending.Cast<Il2CppSystem.Collections.Generic.ICollection<Vector2Int>>();
    }

    public static void Install()
    {
        var harmony = new Harmony("quadrillioncarrots.coop.streaming");
        harmony.Patch(AccessTools.Method(typeof(CarrotManagerBurst), "UnloadDistantChunks"),
            prefix: new HarmonyMethod(typeof(FarmStreaming), nameof(BeforeUnload)),
            finalizer: new HarmonyMethod(typeof(FarmStreaming), nameof(AfterUnload)));
    }

    public void Move(int player, PlayerPose pose) => players[player] = new Vector3(pose.X, pose.Y, pose.Z);

    public void Remove(int player) => players.Remove(player);

    public void LoadNearby(long now)
    {
        if (now < nextLoad)
            return;
        nextLoad = now + LoadIntervalMs;
        var shouldRestore = now >= nextRestore;
        if (shouldRestore)
            nextRestore = now + RestoreIntervalMs;
        foreach (var manager in managers)
        {
            if (manager == null || !manager._isReady || manager._config is not { StreamChunks: true } config)
                continue;
            if (!needed.TryGetValue(manager.Pointer, out var keep))
                needed.Add(manager.Pointer, keep = new HashSet<Vector2Int>());
            keep.Clear();
            pending.Clear();
            var radius = Mathf.Clamp(Mathf.CeilToInt(FarmRoots.ViewRadius / config.ChunkSize), 2, 5);
            var centers = players.Values.Select(manager.WorldToChunk).Distinct().ToArray();
            for (var ring = 0; ring <= radius; ring++)
            {
                foreach (var center in centers)
                {
                    for (var x = -ring; x <= ring; x++)
                    {
                        for (var z = -ring; z <= ring; z++)
                        {
                            if (Math.Max(Math.Abs(x), Math.Abs(z)) != ring)
                                continue;
                            var coordinate = new Vector2Int(center.x + x, center.y + z);
                            if (keep.Add(coordinate) && pending.Count < ChunksPerSnapshot)
                                manager.TryCollectStreamChunk(coordinate, pending);
                        }
                    }
                }
            }
            if (pending.Count > 0)
                manager.GenerateChunksParallel(pendingCollection);
            if ((pending.Count > 0 || shouldRestore) && (manager._savedDugUpCarrotsByChunk.Count != 0 || manager._savedDroppedCarrotsByChunk.Count != 0))
            {
                foreach (var coordinate in keep)
                {
                    if (manager._savedDugUpCarrotsByChunk.ContainsKey(coordinate) || manager._savedDroppedCarrotsByChunk.ContainsKey(coordinate))
                        manager.RestoreDugUpCarrots(coordinate);
                }
            }
        }
    }

    private static void BeforeUnload(CarrotManagerBurst __instance, out List<Chunk>? __state)
    {
        __state = null;
        var streaming = CoopBehaviour.Active?.HostStreaming;
        if (streaming == null || !streaming.needed.TryGetValue(__instance.Pointer, out var keep) || keep.Count == 0)
            return;

        // Preserve guest chunks during the native eviction pass; the game still unloads everything else.
        var center = __instance._targetChunk;
        var distance = __instance.GetStreamRadius() + Math.Max(1, __instance._config.UnloadHysteresis);
        var chunks = __instance._chunkList;
        for (var index = chunks.Count - 1; index >= 0; index--)
        {
            var chunk = chunks[index];
            var coordinate = chunk.Coordinate;
            if (Math.Max(Math.Abs(coordinate.x - center.x), Math.Abs(coordinate.y - center.y)) <= distance || !keep.Contains(coordinate))
                continue;
            (__state ??= new List<Chunk>()).Add(chunk);
            chunks.RemoveAt(index);
        }
    }

    private static void AfterUnload(CarrotManagerBurst __instance, List<Chunk>? __state)
    {
        if (__state == null)
            return;
        foreach (var chunk in __state)
            __instance._chunkList.Add(chunk);
    }
}
