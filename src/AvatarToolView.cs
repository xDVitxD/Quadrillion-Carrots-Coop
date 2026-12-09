extern alias UnityCore;

using QuadrillionCarrots;
using UnityEngine;
using UnityCore::UnityEngine;
using Object = UnityCore::UnityEngine.Object;

namespace QuadrillionCarrotsCoop;

internal sealed class AvatarToolView : IDisposable
{
    private readonly Transform model;
    private readonly Grip grip;

    // Grip points are in the original tool prefab's space. The right grip is the pivot of the whole pose.
    private readonly record struct Grip(Vector3 Right, Vector3? Left, Vector3 At, float Scale, float Yaw,
        float UseTilt, Vector3 UseOffset);

    private AvatarToolView(Transform model, Grip grip)
    {
        this.model = model;
        this.grip = grip;
    }

    public static AvatarToolView? Create(Transform parent, AvatarTool kind)
    {
        if (kind == AvatarTool.Hands || Game.Config.GetToolInfo((ToolType)kind)?.Prefab is not { } tool || tool == null ||
            GripFor(kind, tool) is not { } grip)
            return null;

        var model = new GameObject($"Held {kind}").transform;
        model.SetParent(parent, false);
        var source = tool.transform;
        var visible = tool.TryCast<Boomerang>()?._heldModel ?? source;
        var toSource = source.worldToLocalMatrix;
        // Copy only the meshes, with native materials, into the ordinary world rendering layer.
        foreach (var renderer in visible.GetComponentsInChildren<Renderer>(true))
        {
            if (!renderer.enabled || !IsVisiblePart(renderer.transform, visible))
                continue;
            var mesh = renderer.TryCast<MeshRenderer>() != null ? renderer.GetComponent<MeshFilter>()?.sharedMesh
                : renderer.TryCast<SkinnedMeshRenderer>()?.sharedMesh;
            if (mesh == null)
                continue;

            var part = new GameObject(mesh.name);
            var relative = toSource * renderer.transform.localToWorldMatrix;
            part.transform.SetParent(model, false);
            part.transform.SetLocalPositionAndRotation((relative.GetPosition() - grip.Right) * grip.Scale, relative.rotation);
            part.transform.localScale = relative.lossyScale * grip.Scale;
            part.AddComponent<MeshFilter>().sharedMesh = mesh;
            part.AddComponent<MeshRenderer>().sharedMaterials = renderer.sharedMaterials;
        }
        if (model.childCount != 0)
            return new AvatarToolView(model, grip);
        Object.Destroy(model.gameObject);
        return null;
    }

    private static bool IsVisiblePart(Transform part, Transform root)
    {
        // Prefab roots are inactive, including the separately toggled held boomerang model.
        for (var node = part; node != root; node = node.parent)
            if (!node.gameObject.activeSelf)
                return false;
        return true;
    }

    private static Grip? GripFor(AvatarTool kind, Tool tool) => kind switch
    {
        AvatarTool.Fork => new Grip(new(0f, .108f, -.406f), new Vector3(0f, -.081f, .299f), new(.34f, -.014f, .41f),
            .64f, -46f, 17f, new(0f, -.043f, .16f)),
        AvatarTool.Rake => new Grip(new(0f, .127f, -.474f), new Vector3(0f, -.068f, .251f), new(.33f, -.024f, .45f),
            .64f, -47f, 16f, new(0f, -.035f, -.12f)),
        AvatarTool.Vacuum => new Grip(new(-.045f, .181f, -.21f), new Vector3(-.179f, .084f, .237f), new(.255f, -.088f, .43f),
            .86f, -29f, 6f, new(0f, -.028f, .058f)),
        AvatarTool.GrenadeLauncher => new Grip(new(.465f, -.55f, .223f), new Vector3(.358f, -.539f, .818f), new(.28f, .077f, .46f),
            .64f, -30f, -15f, new(0f, .04f, -.14f)),
        AvatarTool.AirStrike => new Grip(new(.466f, -.367f, .683f), null, new(.37f, -.048f, .353f),
            .83f, -21f, -15f, new(-.074f, .153f, .07f)),
        // Set the mitten on the blade itself; the first-person aim offset sits outside the mesh.
        AvatarTool.Boomerang when tool.TryCast<Boomerang>() is { } boomerang && boomerang._heldModel != null =>
            new Grip(tool.transform.InverseTransformPoint(boomerang._heldModel.TransformPoint(new Vector3(.36f, -.25f, 0f))),
                null, new(.409f, -.039f, .31f), .85f, -13f, 18f, new(.075f, .13f, .27f)),
        AvatarTool.Beacon => new Grip(new(.467f, -.396f, .735f), null, new(.378f, -.067f, .393f),
            .86f, -13f, 20f, new(-.055f, -.09f, .17f)),
        _ => null
    };

    public void Animate(Transform leftHand, Transform rightHand, float pitch, float step, float action)
    {
        var tilt = Mathf.Clamp(pitch * .48f, -39f, 18f);
        var rotation = Quaternion.Euler(tilt + action * grip.UseTilt, grip.Yaw + 3f * step, 2f * step);
        var position = grip.At + new Vector3(0f, Mathf.Abs(step) * .035f, step * .043f) + action * grip.UseOffset;
        model.SetLocalPositionAndRotation(position, rotation);
        rightHand.SetLocalPositionAndRotation(position, rotation);
        if (grip.Left is { } support)
            leftHand.SetLocalPositionAndRotation(position + rotation * ((support - grip.Right) * grip.Scale), rotation);
    }

    public void Dispose()
    {
        if (model == null)
            return;
        model.gameObject.SetActive(false);
        Object.Destroy(model.gameObject);
    }
}
