using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;

namespace QuadrillionCarrotsCoop;

[BepInPlugin("quadrillioncarrots.coop", "Quadrillion Carrots Coop", "1.0.15")]
[BepInProcess("Quadrillion_Carrots.exe")]
public sealed class CoopPlugin : BasePlugin
{
    internal static ManualLogSource Logger { get; private set; } = null!;

    public override void Load()
    {
        Logger = Log;
        CoopProfile.Configure();
        SteamRelay.PreferSteamMode = Array.IndexOf(Environment.GetCommandLineArgs(), "-qc-coop-steam") >= 0;
        NoPause.Install();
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
            WorldExtrasSync.InstallHost();
        }
        UpdateChecker.StartCheck("1.0.15");
        AddComponent<CoopBehaviour>();
        Log.LogInfo("Online rooms ready. Press F8 to open the room panel.");
    }
}
