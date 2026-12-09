extern alias UnityCore;

using UnityEngine;
using UnityCore::UnityEngine;
using Object = UnityCore::UnityEngine.Object;

namespace QuadrillionCarrotsCoop;

internal static class WorldMarker
{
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
        Vector3 position, Vector3 scale, int layer = 0)
    {
        var part = Create(type);
        part.name = name;
        part.layer = layer;
        part.GetComponent<Renderer>().sharedMaterial = material;
        var node = part.transform;
        node.SetParent(parent, false);
        node.localPosition = position;
        node.localScale = scale;
        return node;
    }

    public static Material CreateMaterial(Color color, bool lit = false)
    {
        // The primitives' built-in material does not render in this game's URP build.
        const string unlitShader = "Universal Render Pipeline/Unlit";
        const string litShader = "Universal Render Pipeline/Lit";
        var shader = Shader.Find(lit ? litShader : unlitShader);
        if (shader == null || !shader.isSupported)
            shader = Shader.Find(lit ? unlitShader : litShader);
        var material = new Material(shader);
        material.SetColor("_BaseColor", color);
        if (lit && material.HasProperty("_Smoothness"))
            material.SetFloat("_Smoothness", 0.22f);
        return material;
    }
}
