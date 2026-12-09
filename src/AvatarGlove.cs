extern alias UnityCore;

using UnityEngine;
using UnityCore::UnityEngine;

namespace QuadrillionCarrotsCoop;

internal static class AvatarGlove
{
    private const float SphereDiameter = .18f;

    public static Material CreateMaterial() => WorldMarker.CreateMaterial(new Color32(250, 248, 241, 255), lit: true);

    public static Transform Create(Transform parent, string name, Material material, int layer = 0, float scale = 1f) =>
        WorldMarker.CreatePart(parent, name, PrimitiveType.Sphere, material, Vector3.zero,
            Vector3.one * (SphereDiameter * scale), layer);
}
