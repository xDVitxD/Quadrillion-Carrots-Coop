extern alias UnityCore;

using UnityEngine;
using UnityCore::UnityEngine;
using Object = UnityCore::UnityEngine.Object;

namespace QuadrillionCarrotsCoop;

internal sealed class RemoteAvatar : IDisposable
{
    private const float BodyHeight = 0.75f;
    private const float SnapDistance = 12f;
    private const float ActionDuration = 0.32f;
    private static readonly Color32[] Palette =
    {
        new(40, 175, 168, 255), new(241, 121, 43, 255), new(118, 87, 208, 255), new(239, 199, 58, 255),
        new(196, 57, 100, 255), new(57, 103, 203, 255), new(148, 191, 62, 255), new(106, 199, 244, 255),
        new(226, 76, 59, 255), new(100, 126, 52, 255), new(179, 147, 231, 255), new(54, 128, 87, 255),
        new(135, 53, 79, 255), new(161, 109, 65, 255), new(100, 117, 143, 255), new(238, 132, 185, 255)
    };
    private static Mesh? hatMesh;
    private readonly GameObject body;
    private readonly Transform transform;
    private readonly Material material;
    private readonly Material hatMaterial = WorldMarker.CreateMaterial(new Color32(244, 190, 96, 255), lit: true);
    private readonly Material handMaterial = AvatarGlove.CreateMaterial();
    private readonly Material shoeMaterial = WorldMarker.CreateMaterial(new Color32(39, 38, 46, 255), lit: true);
    private readonly Transform leftHand;
    private readonly Transform rightHand;
    private readonly Transform leftShoe;
    private readonly Transform rightShoe;
    private AvatarToolView? toolView;
    private AvatarEquipment equipment;
    private byte colorSlot;
    private Vector3 targetPosition;
    private Quaternion targetRotation;
    private float lookPitch;
    private float stride;
    private float walk;
    private float actionTime;

    public RemoteAvatar(int id, PlayerPose pose, AvatarEquipment equipment, byte color)
    {
        body = new GameObject(id == SessionTransport.HostId ? "Coop Host" : $"Coop Player {id}");
        transform = body.transform;

        colorSlot = color;
        material = WorldMarker.CreateMaterial(BodyColor(color), lit: true);
        WorldMarker.CreatePart(transform, "Body", PrimitiveType.Capsule, material, Vector3.zero, new Vector3(.68f, BodyHeight, .68f));
        WorldMarker.CreatePart(transform, "Left eye", PrimitiveType.Sphere, shoeMaterial, new Vector3(-.09f, .423f, .326f), new Vector3(.048f, .061f, .036f));
        WorldMarker.CreatePart(transform, "Right eye", PrimitiveType.Sphere, shoeMaterial, new Vector3(.09f, .423f, .326f), new Vector3(.048f, .061f, .036f));

        var hat = new GameObject("Panama hat");
        hat.transform.SetParent(transform, false);
        hat.transform.SetLocalPositionAndRotation(new Vector3(0f, .596f, 0f), Quaternion.Euler(-4f, 0f, -11f));
        hat.transform.localScale = new Vector3(1f, 1f, .86f);
        if (hatMesh == null)
            hatMesh = CreateHatMesh();
        hat.AddComponent<MeshFilter>().sharedMesh = hatMesh;
        hat.AddComponent<MeshRenderer>().sharedMaterial = hatMaterial;

        leftHand = AvatarGlove.Create(transform, "Left hand sphere", handMaterial);
        rightHand = AvatarGlove.Create(transform, "Right hand sphere", handMaterial);
        leftShoe = WorldMarker.CreatePart(transform, "Left boot", PrimitiveType.Sphere, shoeMaterial, Vector3.zero, new Vector3(.22f, .16f, .32f));
        rightShoe = WorldMarker.CreatePart(transform, "Right boot", PrimitiveType.Sphere, shoeMaterial, Vector3.zero, new Vector3(.22f, .16f, .32f));
        SetTarget(pose, equipment, color);
        transform.SetPositionAndRotation(targetPosition, targetRotation);
        lookPitch = equipment.Pitch;
        AnimateLimbs(0f, 0f);
    }

    public bool Exists => body != null;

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
        if (slot <= Palette.Length)
            return Palette[slot - 1];

        // During heavy turnover the first 16 colors can all be in use or reserved for reconnects.
        var extra = slot - Palette.Length - 1;
        return Color.HSVToRGB(Mathf.Repeat(extra * .618034f, 1f), .52f + .14f * (extra % 3), .80f + .12f * (extra % 2));
    }

    public void SetTarget(PlayerPose pose, AvatarEquipment equipment, byte color)
    {
        targetPosition = new Vector3(pose.X, pose.Y + BodyHeight, pose.Z);
        targetRotation = Quaternion.Euler(0f, pose.Yaw, 0f);
        if (colorSlot != color)
        {
            colorSlot = color;
            material.SetColor("_BaseColor", BodyColor(color));
        }
        if (this.equipment.Tool != equipment.Tool)
        {
            toolView?.Dispose();
            toolView = AvatarToolView.Create(transform, equipment.Tool);
        }
        this.equipment = equipment;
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
        Object.Destroy(body);
        Object.Destroy(material);
        Object.Destroy(hatMaterial);
        Object.Destroy(handMaterial);
        Object.Destroy(shoeMaterial);
    }
}
