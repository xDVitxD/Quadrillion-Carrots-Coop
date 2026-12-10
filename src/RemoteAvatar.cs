extern alias UnityCore;

using QuadrillionCarrots.UI;
using UnityEngine;
using UnityCore::UnityEngine;
using Object = UnityCore::UnityEngine.Object;

namespace QuadrillionCarrotsCoop;

internal sealed class RemoteAvatar : IDisposable
{
    private const float BodyHeight = 0.75f;
    private const float SnapDistance = 12f;
    private const float ActionDuration = 0.32f;
    public const int SkinCount = 6;

    private static readonly Color32[] Palette =
    {
        new(40, 175, 168, 255), new(241, 121, 43, 255), new(118, 87, 208, 255), new(239, 199, 58, 255),
        new(196, 57, 100, 255), new(57, 103, 203, 255), new(148, 191, 62, 255), new(106, 199, 244, 255),
        new(226, 76, 59, 255), new(100, 126, 52, 255), new(179, 147, 231, 255), new(54, 128, 87, 255),
        new(135, 53, 79, 255), new(161, 109, 65, 255), new(100, 117, 143, 255), new(238, 132, 185, 255)
    };

    private static Mesh? hatMesh;
    private static Mesh? coneMesh;
    private static readonly Dictionary<int, Material> SharedSkinMaterials = new();

    private readonly GameObject body;
    private readonly Transform transform;
    private readonly Material material;
    private WorldMapMarker? mapMarker;
    private readonly Material hatMaterial = WorldMarker.CreateMaterial(new Color32(244, 190, 96, 255), lit: true);
    private readonly Material handMaterial = AvatarGlove.CreateMaterial();
    private readonly Material shoeMaterial = WorldMarker.CreateMaterial(new Color32(39, 38, 46, 255), lit: true);
    private readonly Transform leftEye;
    private readonly Transform rightEye;
    private readonly Transform leftHand;
    private readonly Transform rightHand;
    private readonly Transform leftShoe;
    private readonly Transform rightShoe;
    private readonly List<Material> skinMaterials = new();
    private GameObject? skinRoot;
    private Material? gnomeHatMaterial;
    private AvatarToolView? toolView;
    private AvatarEquipment equipment;
    private byte colorSlot;
    private byte skinSlot = byte.MaxValue;
    private Vector3 targetPosition;
    private Quaternion targetRotation;
    private float lookPitch;
    private float stride;
    private float walk;
    private float actionTime;

    public RemoteAvatar(int id, PlayerPose pose, AvatarEquipment equipment, byte color, byte skin = 0)
    {
        body = new GameObject(id == SessionTransport.HostId ? "Coop Host" : $"Coop Player {id}");
        transform = body.transform;

        colorSlot = color;
        material = WorldMarker.CreateMaterial(BodyColor(color), lit: true);
        WorldMarker.CreatePart(transform, "Body", PrimitiveType.Capsule, material, Vector3.zero, new Vector3(.68f, BodyHeight, .68f));
        leftEye = WorldMarker.CreatePart(transform, "Left eye", PrimitiveType.Sphere, shoeMaterial, new Vector3(-.09f, .423f, .326f), new Vector3(.048f, .061f, .036f));
        rightEye = WorldMarker.CreatePart(transform, "Right eye", PrimitiveType.Sphere, shoeMaterial, new Vector3(.09f, .423f, .326f), new Vector3(.048f, .061f, .036f));

        leftHand = AvatarGlove.Create(transform, "Left hand sphere", handMaterial);
        rightHand = AvatarGlove.Create(transform, "Right hand sphere", handMaterial);
        leftShoe = WorldMarker.CreatePart(transform, "Left boot", PrimitiveType.Sphere, shoeMaterial, Vector3.zero, new Vector3(.22f, .16f, .32f));
        rightShoe = WorldMarker.CreatePart(transform, "Right boot", PrimitiveType.Sphere, shoeMaterial, Vector3.zero, new Vector3(.22f, .16f, .32f));
        try
        {
            mapMarker = body.AddComponent<WorldMapMarker>();
            mapMarker._color = BodyColor(color);
        }
        catch { }
        ApplySkin(skin);
        SetTarget(pose, equipment, color, skin);
        transform.SetPositionAndRotation(targetPosition, targetRotation);
        lookPitch = equipment.Pitch;
        AnimateLimbs(0f, 0f);
    }

    public bool Exists => body != null;
    public Vector3 HeadWorldPosition => Exists ? transform.position + Vector3.up * 0.9f : Vector3.zero;
    public static int PaletteCount => Palette.Length;

    public static string ColorName(byte slot) => slot switch
    {
        0 => "Auto", 1 => "Teal", 2 => "Orange", 3 => "Purple", 4 => "Yellow",
        5 => "Crimson", 6 => "Blue", 7 => "Lime", 8 => "Sky", 9 => "Red",
        10 => "Olive", 11 => "Lavender", 12 => "Forest", 13 => "Burgundy", 14 => "Bronze",
        15 => "Slate", 16 => "Pink", _ => $"Color {slot}"
    };

    public static string SkinName(byte skin) => skin switch
    {
        0 => "Farmer",
        1 => "Gnome",
        2 => "Scarecrow",
        3 => "Mini-Bot",
        4 => "Sprout",
        5 => "Beekeeper",
        _ => "Farmer"
    };

    public void PlayAction() => actionTime = ActionDuration;

    public static byte ReserveLegacyColor(int id, ref uint used)
    {
        int slot = id % Palette.Length;
        while ((used & (1u << slot)) != 0)
            slot = (slot + 1) % Palette.Length;
        used |= 1u << slot;
        return (byte)(slot + 1);
    }

    private static Color BodyColor(byte slot)
    {
        if (slot == 0)
            slot = 1;
        if (slot <= Palette.Length)
            return Palette[slot - 1];

        // During heavy turnover the first 16 colors can all be in use or reserved for reconnects.
        var extra = slot - Palette.Length - 1;
        return Color.HSVToRGB(Mathf.Repeat(extra * .618034f, 1f), .52f + .14f * (extra % 3), .80f + .12f * (extra % 2));
    }

    public void SetTarget(PlayerPose pose, AvatarEquipment equipment, byte color, byte skin = 0)
    {
        targetPosition = new Vector3(pose.X, pose.Y + BodyHeight, pose.Z);
        targetRotation = Quaternion.Euler(0f, pose.Yaw, 0f);
        if (colorSlot != color)
        {
            colorSlot = color;
            var c = BodyColor(color);
            material.SetColor("_BaseColor", c);
            if (gnomeHatMaterial != null)
                gnomeHatMaterial.SetColor("_BaseColor", DarkenColor(c, 0.78f));
            if (mapMarker != null)
                try { mapMarker._color = c; } catch { }
        }
        var normalizedSkin = skin < SkinCount ? skin : (byte)0;
        if (skinSlot != normalizedSkin)
            ApplySkin(normalizedSkin);
        if (this.equipment.Tool != equipment.Tool)
        {
            toolView?.Dispose();
            toolView = AvatarToolView.Create(transform, equipment.Tool);
        }
        this.equipment = equipment;
    }

    private void ApplySkin(byte skin)
    {
        skinSlot = skin < SkinCount ? skin : (byte)0;
        ClearSkinParts();

        skinRoot = new GameObject($"Skin_{SkinName(skinSlot)}");
        var root = skinRoot.transform;
        root.SetParent(transform, false);

        // Reset shared body finish & eye defaults
        var isBot = skinSlot == 3;
        if (material.HasProperty("_Metallic"))
            material.SetFloat("_Metallic", isBot ? 0.65f : 0f);
        if (material.HasProperty("_Smoothness"))
            material.SetFloat("_Smoothness", isBot ? 0.55f : 0.22f);

        var showDefaultEyes = !isBot;
        leftEye.gameObject.SetActive(showDefaultEyes);
        rightEye.gameObject.SetActive(showDefaultEyes);
        var eyeScale = skinSlot == 2 ? new Vector3(0.068f, 0.068f, 0.042f) : new Vector3(0.048f, 0.061f, 0.036f);
        leftEye.localScale = eyeScale;
        rightEye.localScale = eyeScale;

        switch (skinSlot)
        {
            case 1:
                BuildGnome(root);
                break;
            case 2:
                BuildScarecrow(root);
                break;
            case 3:
                BuildMiniBot(root);
                break;
            case 4:
                BuildSprout(root);
                break;
            case 5:
                BuildBeekeeper(root);
                break;
            default:
                BuildFarmer(root);
                break;
        }
    }

    private static Color DarkenColor(Color c, float factor) => new(c.r * factor, c.g * factor, c.b * factor, 1f);

    private static Material GetSharedSkinMaterial(int key, Color color, bool lit = true, bool transparent = false, float metallic = 0f, float smoothness = 0.22f)
    {
        if (SharedSkinMaterials.TryGetValue(key, out var cached) && cached != null)
            return cached;
        var mat = transparent ? WorldMarker.CreateTransparentMaterial(color) : WorldMarker.CreateMaterial(color, lit);
        if (lit && !transparent)
        {
            if (metallic > 0f && mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", metallic);
            if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", smoothness);
        }
        SharedSkinMaterials[key] = mat;
        return mat;
    }

    private Material AddOwnedSkinMaterial(Color color)
    {
        var mat = WorldMarker.CreateMaterial(color, lit: true);
        skinMaterials.Add(mat);
        return mat;
    }

    private void ClearSkinParts()
    {
        gnomeHatMaterial = null;
        if (skinRoot != null)
        {
            Object.Destroy(skinRoot);
            skinRoot = null;
        }
        for (var i = 0; i < skinMaterials.Count; i++)
        {
            if (skinMaterials[i] != null)
                Object.Destroy(skinMaterials[i]);
        }
        skinMaterials.Clear();
    }

    private void BuildFarmer(Transform root)
    {
        var hat = new GameObject("Panama hat");
        hat.transform.SetParent(root, false);
        hat.transform.SetLocalPositionAndRotation(new Vector3(0f, .596f, 0f), Quaternion.Euler(-4f, 0f, -11f));
        hat.transform.localScale = new Vector3(1f, 1f, .86f);
        hatMesh ??= CreateHatMesh();
        hat.AddComponent<MeshFilter>().sharedMesh = hatMesh;
        hat.AddComponent<MeshRenderer>().sharedMaterial = hatMaterial;
    }

    private void BuildGnome(Transform root)
    {
        var capPivot = new GameObject("Gnome cap").transform;
        capPivot.SetParent(root, false);
        capPivot.SetLocalPositionAndRotation(new Vector3(0f, .56f, -.01f), Quaternion.Euler(-8f, 0f, -10f));
        capPivot.localScale = new Vector3(1f, 1f, .96f);

        gnomeHatMaterial = AddOwnedSkinMaterial(DarkenColor(BodyColor(colorSlot), 0.78f));
        var rimMat = GetSharedSkinMaterial(1, new Color32(236, 232, 224, 255));
        var beardMat = GetSharedSkinMaterial(2, new Color32(246, 244, 238, 255));

        WorldMarker.CreatePart(capPivot, "Cap rim", PrimitiveType.Cylinder, rimMat, new Vector3(0f, .02f, 0f), new Vector3(.64f, .045f, .64f));
        CreateMeshPart(capPivot, "Cap cone", coneMesh ??= CreateConeMesh(), gnomeHatMaterial, new Vector3(0f, .36f, 0f), new Vector3(.62f, .68f, .62f));
        WorldMarker.CreatePart(capPivot, "Cap pom", PrimitiveType.Sphere, rimMat, new Vector3(0f, .70f, 0f), new Vector3(.085f, .085f, .085f));

        WorldMarker.CreatePart(root, "Beard center", PrimitiveType.Sphere, beardMat, new Vector3(0f, .16f, .30f), new Vector3(.34f, .36f, .18f));
        WorldMarker.CreatePart(root, "Beard left", PrimitiveType.Sphere, beardMat, new Vector3(-.11f, .23f, .28f), new Vector3(.20f, .22f, .15f));
        WorldMarker.CreatePart(root, "Beard right", PrimitiveType.Sphere, beardMat, new Vector3(.11f, .23f, .28f), new Vector3(.20f, .22f, .15f));
    }

    private void BuildScarecrow(Transform root)
    {
        var hatPivot = new GameObject("Scarecrow hat").transform;
        hatPivot.SetParent(root, false);
        hatPivot.SetLocalPositionAndRotation(new Vector3(0f, .57f, 0f), Quaternion.Euler(-5f, 0f, 8f));

        var brownMat = GetSharedSkinMaterial(3, new Color32(138, 92, 54, 255));
        var bandMat = GetSharedSkinMaterial(4, new Color32(82, 54, 34, 255));
        var strawMat = GetSharedSkinMaterial(5, new Color32(236, 198, 94, 255));

        WorldMarker.CreatePart(hatPivot, "Hat brim", PrimitiveType.Cylinder, brownMat, new Vector3(0f, .015f, 0f), new Vector3(1.16f, .025f, 1.10f));
        WorldMarker.CreatePart(hatPivot, "Hat band", PrimitiveType.Cylinder, bandMat, new Vector3(0f, .075f, 0f), new Vector3(.58f, .055f, .58f));
        CreateMeshPart(hatPivot, "Hat cone", coneMesh ??= CreateConeMesh(), brownMat, new Vector3(0f, .32f, 0f), new Vector3(.58f, .50f, .58f));

        WorldMarker.CreatePart(hatPivot, "Straw L1", PrimitiveType.Capsule, strawMat, new Vector3(-.34f, -.04f, .04f), new Vector3(.055f, .13f, .055f), Quaternion.Euler(8f, 0f, 42f));
        WorldMarker.CreatePart(hatPivot, "Straw L2", PrimitiveType.Capsule, strawMat, new Vector3(-.31f, -.06f, -.05f), new Vector3(.050f, .12f, .050f), Quaternion.Euler(-12f, 0f, 52f));
        WorldMarker.CreatePart(hatPivot, "Straw R1", PrimitiveType.Capsule, strawMat, new Vector3(.34f, -.04f, .04f), new Vector3(.055f, .13f, .055f), Quaternion.Euler(8f, 0f, -42f));
        WorldMarker.CreatePart(hatPivot, "Straw R2", PrimitiveType.Capsule, strawMat, new Vector3(.31f, -.06f, -.05f), new Vector3(.050f, .12f, .050f), Quaternion.Euler(-12f, 0f, -52f));
    }

    private void BuildMiniBot(Transform root)
    {
        var visorMat = GetSharedSkinMaterial(6, new Color32(28, 30, 38, 255), lit: true, metallic: 0.35f, smoothness: 0.65f);
        var glowMat = GetSharedSkinMaterial(7, new Color32(102, 240, 255, 255), lit: false);
        var metalMat = GetSharedSkinMaterial(8, new Color32(72, 78, 92, 255), lit: true, metallic: 0.7f, smoothness: 0.55f);

        WorldMarker.CreatePart(root, "Visor", PrimitiveType.Capsule, visorMat, new Vector3(0f, .42f, .245f), new Vector3(.16f, .24f, .22f), Quaternion.Euler(0f, 0f, 90f));
        WorldMarker.CreatePart(root, "Eye glow L", PrimitiveType.Sphere, glowMat, new Vector3(-.095f, .42f, .355f), new Vector3(.055f, .055f, .032f));
        WorldMarker.CreatePart(root, "Eye glow R", PrimitiveType.Sphere, glowMat, new Vector3(.095f, .42f, .355f), new Vector3(.055f, .055f, .032f));

        WorldMarker.CreatePart(root, "Antenna base", PrimitiveType.Cylinder, metalMat, new Vector3(0f, .755f, 0f), new Vector3(.14f, .025f, .14f));
        WorldMarker.CreatePart(root, "Antenna stem", PrimitiveType.Cylinder, metalMat, new Vector3(0f, .87f, 0f), new Vector3(.032f, .11f, .032f));
        WorldMarker.CreatePart(root, "Antenna tip", PrimitiveType.Sphere, glowMat, new Vector3(0f, .99f, 0f), new Vector3(.11f, .11f, .11f));
    }

    private void BuildSprout(Transform root)
    {
        var leafMat = GetSharedSkinMaterial(9, new Color32(96, 192, 68, 255));
        var leafDarkMat = GetSharedSkinMaterial(10, new Color32(68, 156, 48, 255));
        var blushMat = GetSharedSkinMaterial(11, new Color32(246, 134, 148, 255));

        WorldMarker.CreatePart(root, "Blush L", PrimitiveType.Sphere, blushMat, new Vector3(-.155f, .355f, .302f), new Vector3(.068f, .042f, .028f));
        WorldMarker.CreatePart(root, "Blush R", PrimitiveType.Sphere, blushMat, new Vector3(.155f, .355f, .302f), new Vector3(.068f, .042f, .028f));

        WorldMarker.CreatePart(root, "Stem", PrimitiveType.Cylinder, leafDarkMat, new Vector3(0f, .77f, 0f), new Vector3(.06f, .05f, .06f));
        WorldMarker.CreatePart(root, "Leaf L", PrimitiveType.Capsule, leafMat, new Vector3(-.11f, .88f, .04f), new Vector3(.11f, .17f, .038f), Quaternion.Euler(12f, 15f, 38f));
        WorldMarker.CreatePart(root, "Leaf R", PrimitiveType.Capsule, leafMat, new Vector3(.11f, .88f, .04f), new Vector3(.11f, .17f, .038f), Quaternion.Euler(12f, -15f, -38f));
        WorldMarker.CreatePart(root, "Leaf B", PrimitiveType.Capsule, leafDarkMat, new Vector3(0f, .91f, -.09f), new Vector3(.11f, .17f, .038f), Quaternion.Euler(-34f, 0f, 0f));
        WorldMarker.CreatePart(root, "Leaf F", PrimitiveType.Capsule, leafMat, new Vector3(.01f, .93f, .08f), new Vector3(.11f, .17f, .038f), Quaternion.Euler(26f, 0f, -8f));
    }

    private void BuildBeekeeper(Transform root)
    {
        var strawMat = GetSharedSkinMaterial(12, new Color32(240, 224, 178, 255));
        var bandMat = GetSharedSkinMaterial(13, new Color32(198, 166, 104, 255));
        var veilMat = GetSharedSkinMaterial(14, new Color(0.13f, 0.14f, 0.17f, 0.42f), lit: false, transparent: true);
        var rimMat = GetSharedSkinMaterial(15, new Color(0.19f, 0.20f, 0.24f, 0.72f), lit: false, transparent: true);

        WorldMarker.CreatePart(root, "Hat brim", PrimitiveType.Cylinder, strawMat, new Vector3(0f, .635f, 0f), new Vector3(.98f, .022f, .98f));
        WorldMarker.CreatePart(root, "Hat crown", PrimitiveType.Cylinder, strawMat, new Vector3(0f, .70f, 0f), new Vector3(.58f, .065f, .58f));
        WorldMarker.CreatePart(root, "Hat band", PrimitiveType.Cylinder, bandMat, new Vector3(0f, .665f, 0f), new Vector3(.60f, .020f, .60f));
        WorldMarker.CreatePart(root, "Veil", PrimitiveType.Cylinder, veilMat, new Vector3(0f, .36f, 0f), new Vector3(.84f, .26f, .84f));
        WorldMarker.CreatePart(root, "Veil rim", PrimitiveType.Cylinder, rimMat, new Vector3(0f, .105f, 0f), new Vector3(.85f, .012f, .85f));
    }

    private static void CreateMeshPart(Transform parent, string name, Mesh mesh, Material material, Vector3 position, Vector3 scale)
    {
        var node = new GameObject(name);
        node.transform.SetParent(parent, false);
        node.transform.localPosition = position;
        node.transform.localScale = scale;
        node.AddComponent<MeshFilter>().sharedMesh = mesh;
        node.AddComponent<MeshRenderer>().sharedMaterial = material;
    }

    public void Move(float deltaTime)
    {
        if (!Exists)
            return;

        var position = transform.position;
        if ((position - targetPosition).sqrMagnitude > SnapDistance * SnapDistance)
        {
            transform.SetPositionAndRotation(targetPosition, targetRotation);
            walk = 0;
            lookPitch = equipment.Pitch;
            AnimateLimbs(0f, deltaTime);
            return;
        }

        var blend = 1f - Mathf.Exp(-16f * deltaTime);
        var next = Vector3.Lerp(position, targetPosition, blend);
        transform.SetPositionAndRotation(next,
            Quaternion.Slerp(transform.rotation, targetRotation, blend));
        lookPitch = Mathf.Lerp(lookPitch, equipment.Pitch, blend);
        var step = next - position;
        step.y = 0;
        AnimateLimbs(step.magnitude, deltaTime);
    }

    private static Mesh CreateConeMesh()
    {
        const int segments = 28;
        // Separate side and bottom-cap ring vertices so normals stay crisp at the rim.
        var vertices = new Vector3[segments * 2 + 2];
        var triangles = new int[segments * 6];
        vertices[0] = new Vector3(0f, 0.5f, 0f); // apex
        var capCenter = segments * 2 + 1;
        vertices[capCenter] = new Vector3(0f, -0.5f, 0f);
        for (var i = 0; i < segments; i++)
        {
            var angle = 2f * Mathf.PI * i / segments;
            var p = new Vector3(0.5f * Mathf.Cos(angle), -0.5f, 0.5f * Mathf.Sin(angle));
            vertices[i + 1] = p;
            vertices[segments + i + 1] = p;
        }
        var t = 0;
        for (var i = 0; i < segments; i++)
        {
            var cur = i + 1;
            var nxt = (i + 1) % segments + 1;
            triangles[t++] = 0;
            triangles[t++] = nxt;
            triangles[t++] = cur;
            var capCur = segments + cur;
            var capNxt = segments + nxt;
            triangles[t++] = capCenter;
            triangles[t++] = capCur;
            triangles[t++] = capNxt;
        }
        var mesh = new Mesh { name = "Co-op cone", vertices = vertices, triangles = triangles };
        mesh.RecalculateNormals();
        return mesh;
    }

    private static Mesh CreateHatMesh()
    {
        const int segments = 40;
        var profile = new (float Radius, float Height)[]
        {
            (0f, -.027f), (.33f, -.027f), (.50f, -.027f), (.553f, -.017f), (.566f, 0f),
            (.559f, .020f), (.532f, .035f), (.47f, .042f), (.32f, .048f), (.286f, .063f),
            (.277f, .090f), (.269f, .174f), (.251f, .212f), (.218f, .235f), (.158f, .244f), (0f, .244f)
        };
        var vertices = new Vector3[segments * profile.Length];
        var triangles = new int[6 * segments * (profile.Length - 1)];
        var index = 0;
        for (var ring = 0; ring < profile.Length; ring++)
        {
            var (radius, height) = profile[ring];
            for (var segment = 0; segment < segments; segment++)
            {
                var angle = 2f * Mathf.PI * segment / segments;
                var x = radius * Mathf.Cos(angle);
                var z = radius * Mathf.Sin(angle);
                var current = ring * segments + segment;
                vertices[current] = new Vector3(x, height - .08f * x * x, z);
                if (ring == profile.Length - 1)
                    continue;
                var next = ring * segments + (segment + 1) % segments;
                triangles[index++] = current;
                triangles[index++] = current + segments;
                triangles[index++] = next;
                triangles[index++] = next;
                triangles[index++] = current + segments;
                triangles[index++] = next + segments;
            }
        }
        var mesh = new Mesh { name = "Co-op panama", vertices = vertices, triangles = triangles };
        mesh.RecalculateNormals();
        return mesh;
    }

    private void AnimateLimbs(float distance, float deltaTime)
    {
        stride = Mathf.Repeat(stride + 4.5f * distance, 2f * Mathf.PI);
        walk = Mathf.MoveTowards(walk, Mathf.Clamp01(distance / Mathf.Max(deltaTime * 1.6f, 0.001f)), deltaTime * 9f);
        var step = Mathf.Sin(stride) * walk;
        var action = Mathf.Sin(Mathf.PI * actionTime / ActionDuration);
        leftHand.SetLocalPositionAndRotation(new Vector3(-.42f, -.13f, .08f - step * .20f), Quaternion.identity);
        if (toolView != null)
            toolView.Animate(leftHand, rightHand, lookPitch, step, action);
        else
            rightHand.SetLocalPositionAndRotation(new Vector3(.42f, -.13f - action * .16f, .08f + step * .20f + action * .36f), Quaternion.identity);
        leftShoe.localPosition = new Vector3(-0.19f, -0.67f + Mathf.Max(0, -step) * 0.11f, 0.06f + step * 0.22f);
        rightShoe.localPosition = new Vector3(0.19f, -0.67f + Mathf.Max(0, step) * 0.11f, 0.06f - step * 0.22f);
        actionTime = Mathf.Max(0f, actionTime - deltaTime);
    }

    public void Dispose()
    {
        toolView?.Dispose();
        toolView = null;
        ClearSkinParts();
        Object.Destroy(body);
        Object.Destroy(material);
        Object.Destroy(hatMaterial);
        Object.Destroy(handMaterial);
        Object.Destroy(shoeMaterial);
    }
}
