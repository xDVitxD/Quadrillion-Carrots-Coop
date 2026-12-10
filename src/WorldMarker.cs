extern alias UnityCore;

using UnityEngine;
using UnityCore::UnityEngine;
using Object = UnityCore::UnityEngine.Object;

namespace QuadrillionCarrotsCoop;

internal static class WorldMarker
{
    private static Shader? cachedLitShader;
    private static Shader? cachedUnlitShader;
    public static GameObject Create(PrimitiveType type)
    {
        var marker = GameObject.CreatePrimitive(type);
        var collider = marker.GetComponent<Collider>();
        if (collider != null)
        {
            collider.enabled = false;
            Object.Destroy(collider);
        }
        return marker;
    }

    public static Transform CreatePart(Transform parent, string name, PrimitiveType type, Material material,
        Vector3 position, Vector3 scale, int layer = 0) =>
        CreatePart(parent, name, type, material, position, scale, Quaternion.identity, layer);

    public static Transform CreatePart(Transform parent, string name, PrimitiveType type, Material material,
        Vector3 position, Vector3 scale, Quaternion rotation, int layer = 0)
    {
        var part = Create(type);
        part.name = name;
        part.layer = layer;
        part.GetComponent<Renderer>().sharedMaterial = material;
        var node = part.transform;
        node.SetParent(parent, false);
        node.localPosition = position;
        node.localRotation = rotation;
        node.localScale = scale;
        return node;
    }

    public static Material CreateMaterial(Color color, bool lit = false)
    {
        // The primitives' built-in material does not render in this game's URP build.
        var shader = lit ? GetLitShader() : GetUnlitShader();
        if (shader == null || !shader.isSupported)
            shader = lit ? GetUnlitShader() : GetLitShader();
        var material = new Material(shader);
        material.SetColor("_BaseColor", color);
        if (lit && material.HasProperty("_Smoothness"))
            material.SetFloat("_Smoothness", 0.22f);
        return material;
    }

    private static Shader? GetLitShader()
    {
        if (cachedLitShader == null)
            cachedLitShader = Shader.Find("Universal Render Pipeline/Lit");
        return cachedLitShader;
    }

    private static Shader? GetUnlitShader()
    {
        if (cachedUnlitShader == null)
            cachedUnlitShader = Shader.Find("Universal Render Pipeline/Unlit");
        return cachedUnlitShader;
    }

    public static Material CreateTransparentMaterial(Color color)
    {
        var material = CreateMaterial(color, lit: false);
        if (material.HasProperty("_Surface")) material.SetFloat("_Surface", 1f);
        if (material.HasProperty("_Blend")) material.SetFloat("_Blend", 0f);
        if (material.HasProperty("_SrcBlend")) material.SetFloat("_SrcBlend", 5f);
        if (material.HasProperty("_DstBlend")) material.SetFloat("_DstBlend", 10f);
        if (material.HasProperty("_ZWrite")) material.SetFloat("_ZWrite", 0f);
        material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        material.renderQueue = 3000;
        return material;
    }
}
