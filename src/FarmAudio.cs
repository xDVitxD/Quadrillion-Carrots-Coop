extern alias UnityCore;

using HarmonyLib;
using QuadrillionCarrots;
using UnityCore::UnityEngine;

namespace QuadrillionCarrotsCoop;

internal static class FarmAudio
{
    private static readonly HashSet<string> SuppressedMethods = new(StringComparer.Ordinal)
    {
        "PlayCarrotCollection",
        "QueueCarrotPull",
        "PlaySfx",
        "PlaySfxAt",
        "Play",
        "PlayAt",
        "PlayAttached",
        "PlayUi",
        "PlaySource"
    };

    public static void Install()
    {
        var harmony = new Harmony("quadrillioncarrots.coop.audio");
        var prefix = new HarmonyMethod(typeof(FarmAudio), nameof(AllowHostAudio));
        foreach (var method in AccessTools.GetDeclaredMethods(typeof(AudioService)))
        {
            if (!SuppressedMethods.Contains(method.Name))
                continue;
            try { harmony.Patch(method, prefix: prefix); }
            catch (Exception error) { CoopPlugin.Logger.LogWarning($"Audio hook {method.Name}: {error.Message}"); }
        }
    }

    private static bool AllowHostAudio() => CoopBehaviour.Active?.SuppressHostAudio != true;

    public static void PlayGuestPickup() => Game.Audio?.PlayCarrotCollection();

    public static void PlayGuestCoins() => Game.Audio?.PlaySfx(SfxId.COINS_INCREMENT, false);

    public static void PlayGuestInteraction(WorldAction action, int quantity, Vector3 position)
    {
        var audio = Game.Audio;
        if (audio == null)
            return;

        switch (action)
        {
            case WorldAction.UseTool:
            case WorldAction.TakeLooseRoot:
                audio.QueueCarrotPull(position, true);
                break;
            case WorldAction.Station:
            case WorldAction.SellBox:
                if (quantity > 0)
                    audio.PlaySfx(SfxId.COINS_INCREMENT, false);
                break;
            case WorldAction.BuyUpgrade:
            case WorldAction.BuyStation:
            case WorldAction.BuyTool:
            case WorldAction.BuyRobot:
            case WorldAction.BuyTeleport:
                audio.PlaySfx(SfxId.PURCHASE, false);
                break;
            case WorldAction.Gate:
                audio.PlaySfx(SfxId.ZONE_UNLOCK, false);
                break;
            case WorldAction.TakeTool:
            case WorldAction.TakeKey:
            case WorldAction.ClaimFieldKey:
            case WorldAction.TakeMandragora:
            case WorldAction.ActivateStone:
            case WorldAction.ActivateChainStone:
                audio.PlaySfx(SfxId.CARROT_COLLECT, false);
                break;
        }
    }
}
