extern alias UnityCore;

using QuadrillionCarrots;
using UnityEngine;
using UnityCore::UnityEngine;
using Object = UnityCore::UnityEngine.Object;

namespace QuadrillionCarrotsCoop;

internal sealed class SharedBedView : IDisposable
{
    private readonly GameObject root;
    private readonly Renderer[] soil;
    private readonly GameObject[] carrots;
    private readonly Material soilMaterial;
    private readonly Material targetMaterial;
    private readonly Material carrotMaterial;
    private readonly Material leafMaterial;
    private ushort? harvested;
    private int selected = -1;

    public SharedBedView(SharedBed bed)
    {
        Id = bed.Id;
        root = new GameObject("Coop Shared Bed");
        soil = new Renderer[bed.Positions.Length];
        carrots = new GameObject[bed.Positions.Length];
        soilMaterial = WorldMarker.CreateMaterial(new Color(0.32f, 0.17f, 0.08f));
        targetMaterial = WorldMarker.CreateMaterial(new Color(0.80f, 0.57f, 0.25f));
        carrotMaterial = WorldMarker.CreateMaterial(new Color(1f, 0.40f, 0.06f));
        leafMaterial = WorldMarker.CreateMaterial(new Color(0.20f, 0.65f, 0.19f));
        for (var index = 0; index < carrots.Length; index++)
        {
            var point = bed.Positions[index];
            var mound = CreatePiece(root.transform, PrimitiveType.Sphere, soilMaterial,
                new Vector3(point.X, point.Y + 0.025f, point.Z), new Vector3(0.94f, 0.23f, 0.94f));
            soil[index] = mound.GetComponent<Renderer>();

            var carrot = new GameObject($"Carrot {index + 1}");
            carrot.transform.SetParent(root.transform, false);
            carrot.transform.localPosition = new Vector3(point.X, point.Y, point.Z);
            carrots[index] = carrot;
            CreatePiece(carrot.transform, PrimitiveType.Sphere, carrotMaterial,
                new Vector3(0f, 0.25f, 0f), new Vector3(0.31f, 0.46f, 0.31f));
            CreatePiece(carrot.transform, PrimitiveType.Sphere, leafMaterial,
                new Vector3(-0.075f, 0.54f, 0f), new Vector3(0.12f, 0.33f, 0.10f)).localRotation = Quaternion.Euler(0f, 0f, 32f);
            CreatePiece(carrot.transform, PrimitiveType.Sphere, leafMaterial,
                new Vector3(0.080f, 0.56f, 0f), new Vector3(0.12f, 0.36f, 0.10f)).localRotation = Quaternion.Euler(-14f, 0f, -30f);
        }
    }

    public int Id { get; }
    public bool Exists => root != null;

    public void Sync(SharedBed bed, int target)
    {
        if (harvested != bed.Harvested)
        {
            for (var index = 0; index < carrots.Length; index++)
                carrots[index].SetActive(bed.IsAvailable(index));
            harvested = bed.Harvested;
        }

        if (selected == target)
            return;
        if (selected >= 0)
            soil[selected].sharedMaterial = soilMaterial;
        if (target >= 0)
            soil[target].sharedMaterial = targetMaterial;
        selected = target;
    }

    public static BedPosition[]? FindPlantPositions(PlayerPose player)
    {
        var origin = new Vector3(player.X, player.Y, player.Z);
        var angle = Quaternion.Euler(0f, player.Yaw, 0f);
        var positions = new BedPosition[SharedBed.Size];
        for (var row = 0; row < SharedBed.Rows; row++)
        for (var column = 0; column < SharedBed.Columns; column++)
        {
            var x = (column - (SharedBed.Columns - 1) / 2f) * 1.02f;
            var z = 2.75f + row * 1.02f;
            var site = origin + angle * new Vector3(x, 0f, z);
            if (!WorldService.TryGetTerrainHeight(site, out var terrainHeight) || Math.Abs(terrainHeight - origin.y) > 2f)
                return null;

            site.y = terrainHeight + 1.25f;
            if (!Physics.Raycast(site, Vector3.down, out RaycastHit hit, 1.55f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore) ||
                Math.Abs(hit.point.y - terrainHeight) > 0.15f || hit.normal.y < 0.85f)
                return null;

            positions[row * SharedBed.Columns + column] = new BedPosition(site.x, hit.point.y, site.z);
        }
        return positions;
    }

    private static Transform CreatePiece(Transform parent, PrimitiveType shape, Material material, Vector3 offset, Vector3 scale)
    {
        var piece = WorldMarker.Create(shape);
        piece.GetComponent<Renderer>().sharedMaterial = material;
        var transform = piece.transform;
        transform.SetParent(parent, false);
        transform.localPosition = offset;
        transform.localScale = scale;
        return transform;
    }

    public void Dispose()
    {
        if (Exists)
        {
            root.SetActive(false);
            Object.Destroy(root);
        }
        Object.Destroy(soilMaterial);
        Object.Destroy(targetMaterial);
        Object.Destroy(carrotMaterial);
        Object.Destroy(leafMaterial);
    }
}
