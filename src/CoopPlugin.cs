using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;

namespace QuadrillionCarrotsCoop;

[BepInPlugin("quadrillioncarrots.coop", "Quadrillion Carrots Coop", "1.0.10")]
[BepInProcess("Quadrillion_Carrots.exe")]
public sealed class CoopPlugin : BasePlugin
{
    internal static ManualLogSource Logger { get; private set; } = null!;

    public override void Load()
    {
        Logger = Log;
        CoopProfile.Configure();
        if (CoopProfile.IsGuest)
            GuestInteractions.Install();
        else if (CoopProfile.Name != null)
        {
            FarmStreaming.Install();
            FarmActors.Install();
            FarmRoots.Install();
            FarmTools.Install();
            FarmAudio.Install();
            TeamFarm.Install();
        }
        AddComponent<CoopBehaviour>();
        Log.LogInfo("Online rooms ready. Press F8 to open the room panel.");
    }
}
