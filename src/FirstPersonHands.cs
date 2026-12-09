extern alias UnityCore;

using QuadrillionCarrots;
using UnityEngine;
using UnityCore::UnityEngine;
using UnityCore::UnityEngine.Rendering;
using Object = UnityCore::UnityEngine.Object;

namespace QuadrillionCarrotsCoop;

internal sealed class FirstPersonHands : IDisposable
{
    private const float ReachDuration = .30f;
    private const float SphereScale = .76f;
    private static readonly int Layer = LayerMask.NameToLayer("First Person");
    private readonly Transform rig;
    private readonly GameObject root;
    private readonly Material material;
    private readonly Transform leftHand;
    private readonly Transform rightHand;
    private Tool? selected;
    private Transform? anchor;
    private Grip grip;
    private double handCooldown;
    private float reachTime;

    // These positions are on the animated models in the first-person rig.
    private readonly record struct Grip(string? Path, Vector3 Right, Vector3? Left = null);

    private FirstPersonHands(Transform rig)
    {
        this.rig = rig;
        root = new GameObject("Co-op first-person spheres") { layer = Layer };
        root.SetActive(false);
        root.transform.SetParent(rig, false);
        material = AvatarGlove.CreateMaterial();
        leftHand = CreateSphere("Left hand sphere");
        rightHand = CreateSphere("Right hand sphere");
    }

    public static FirstPersonHands? Create(Transform rig) => Layer >= 0 ? new FirstPersonHands(rig) : null;

    public bool IsAttachedTo(Transform value) => root != null && rig == value;

    public void Animate(WorldService world)
    {
        var tools = world.Tools;
        var tool = tools.Selected;
        var camera = Game.Camera;
        if (world.IsPaused || tools._suspended || tools._toolsHidden || world.Inventory?.HasCarriedItem == true ||
            camera == null || !camera.isActiveAndEnabled || tool == null || !tool.isActiveAndEnabled)
        {
            root.SetActive(false);
            selected = null;
            reachTime = 0f;
            return;
        }

        if (selected != tool)
        {
            selected = tool;
            grip = GripFor(tool.Type);
            anchor = grip.Path != null ? tool.transform.Find(grip.Path) : null;
            handCooldown = tool._cooldownEndsAt;
            reachTime = 0f;
        }

        if (tool.Type == ToolType.Hands)
        {
            // The native hand cooldown advances on a local use, including on a guest before the host replies.
            var cooldown = tool._cooldownEndsAt;
            if (cooldown > handCooldown)
                reachTime = ReachDuration;
            handCooldown = cooldown;
        }
        reachTime = Mathf.Max(0f, reachTime - Time.deltaTime);
        var reach = Mathf.Sin(Mathf.PI * reachTime / ReachDuration);

        const float depth = .66f;
        var height = depth * Mathf.Tan(camera.fieldOfView * .5f * Mathf.Deg2Rad);
        var width = height * Mathf.Min(camera.aspect, 1.9f);
        var left = new Vector3(-width * .43f, -height * .78f, depth);
        var right = new Vector3(width * .43f, -height * .78f, depth) + reach * new Vector3(-width * .32f, .085f, .23f);
        if (anchor != null && anchor.gameObject.activeInHierarchy)
        {
            right = rig.InverseTransformPoint(anchor.TransformPoint(grip.Right));
            if (grip.Left is { } support)
                left = rig.InverseTransformPoint(anchor.TransformPoint(support));
        }

        Pose(leftHand, left);
        Pose(rightHand, right);
        if (!root.activeSelf)
            root.SetActive(true);
    }

    private static Grip GripFor(ToolType kind) => kind switch
    {
        ToolType.Fork => new("Fork/Pivot", new(.018f, -.141f, .526f), new Vector3(-.014f, -.182f, .672f)),
        ToolType.Rake => new("Rake/Pivot", new(.021f, -.139f, .520f), new Vector3(-.016f, -.178f, .661f)),
        ToolType.Vacuum => new("Vacuum/Pivot", new(-.022f, .247f, -.038f), new Vector3(-.221f, .058f, .220f)),
        ToolType.GrenadeLauncher => new("GrenadeLauncher/Pivot/Recoil", new(-.28f, 1.48f, -.15f), new Vector3(.05f, .48f, -.94f)),
        ToolType.AirStrike => new("Root/WalkieTalkie", new(.012f, .213f, .043f)),
        ToolType.Boomerang => new("Held Boomerang", new(-.028f, -.192f, -.042f)),
        ToolType.Beacon => new("Root/Beacon", new(.0015f, .178f, .0005f)),
        _ => default
    };

    private Transform CreateSphere(string name)
    {
        var hand = AvatarGlove.Create(root.transform, name, material, Layer, SphereScale);
        if (hand.GetComponent<Renderer>() is { } renderer)
        {
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
        }
        return hand;
    }

    private static void Pose(Transform hand, Vector3 point) =>
        hand.SetLocalPositionAndRotation(point, Quaternion.identity);

    public void Dispose()
    {
        if (root != null)
            root.SetActive(false);
        Object.Destroy(root);
        Object.Destroy(material);
    }
}
