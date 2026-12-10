extern alias UnityCore;

using System.Reflection;
using HarmonyLib;
using QuadrillionCarrots;
using UnityCore::UnityEngine;

namespace QuadrillionCarrotsCoop;

// Anti-pause pattern adapted from CarrotCoop (MIT).
internal static class NoPause
{
    private static bool forcedBackground;
    private static bool menuOpen;
    private static bool inputBlockedByUi;

    private static bool reflectionResolved;
    private static PropertyInfo? actionsProp;
    private static PropertyInfo? moveProp;
    private static PropertyInfo? lookProp;
    private static PropertyInfo? enabledProp;
    private static MethodInfo? disableMethod;
    private static MethodInfo? enableMethod;

    public static bool IsMenuOpen => menuOpen;

    public static void Install()
    {
        var harmony = new Harmony("quadrillioncarrots.coop.nopause");
        var focus = AccessTools.Method(typeof(WorldService), "OnFocusChanged");
        if (focus != null)
            harmony.Patch(focus, prefix: new HarmonyMethod(typeof(NoPause), nameof(BeforeFocusChanged)));
    }

    private static bool BeforeFocusChanged() => CoopBehaviour.Active?.IsConnectedWithPeers != true;

    public static void Tick(WorldService? world, bool connected)
    {
        if (menuOpen && Cursor.lockState == CursorLockMode.Locked)
            menuOpen = false;

        if (connected)
        {
            if (!Application.runInBackground)
            {
                Application.runInBackground = true;
                forcedBackground = true;
            }
            if (world != null && world.IsLoaded && !world.IsLoading && world.IsPaused)
            {
                // Wait until the pause menu has switched player Move/Look controls off so the character stands still behind the menu.
                if (!AreMovementActionsEnabled(world))
                {
                    menuOpen = true;
                    world.Resume();
                }
            }
        }
        else
        {
            menuOpen = false;
            if (forcedBackground)
                forcedBackground = false;
        }
    }

    public static void SetUiInputLock(WorldService? world, bool locked)
    {
        if (world == null || !world.IsLoaded || world.Player == null)
        {
            inputBlockedByUi = false;
            return;
        }
        if (locked)
        {
            if (inputBlockedByUi)
                return;
            if (TryGetMoveLook(world, out var move, out var look))
            {
                try
                {
                    if (move != null) disableMethod?.Invoke(move, null);
                    if (look != null) disableMethod?.Invoke(look, null);
                    inputBlockedByUi = true;
                }
                catch { }
            }
        }
        else if (inputBlockedByUi)
        {
            inputBlockedByUi = false;
            if (!menuOpen && !world.IsPaused && TryGetMoveLook(world, out var move, out var look))
            {
                try
                {
                    if (move != null) enableMethod?.Invoke(move, null);
                    if (look != null) enableMethod?.Invoke(look, null);
                }
                catch { }
            }
        }
    }

    private static bool AreMovementActionsEnabled(WorldService world)
    {
        if (!TryGetMoveLook(world, out var move, out var look) || enabledProp == null)
            return false;
        try
        {
            var moveOn = move != null && enabledProp.GetValue(move) is true;
            var lookOn = look != null && enabledProp.GetValue(look) is true;
            return moveOn || lookOn;
        }
        catch { return false; }
    }

    private static bool TryGetMoveLook(WorldService world, out object? move, out object? look)
    {
        move = null;
        look = null;
        var player = world.Player;
        if (player == null)
            return false;
        try
        {
            if (!reflectionResolved)
            {
                reflectionResolved = true;
                const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                actionsProp = player.GetType().GetProperty("_actions", flags);
                var actionsObj = actionsProp?.GetValue(player);
                if (actionsObj != null)
                {
                    var actType = actionsObj.GetType();
                    moveProp = actType.GetProperty("Move", flags);
                    lookProp = actType.GetProperty("Look", flags);
                    var sample = moveProp?.GetValue(actionsObj) ?? lookProp?.GetValue(actionsObj);
                    if (sample != null)
                    {
                        var iaType = sample.GetType();
                        enabledProp = iaType.GetProperty("enabled", flags);
                        disableMethod = iaType.GetMethod("Disable", flags, null, Type.EmptyTypes, null);
                        enableMethod = iaType.GetMethod("Enable", flags, null, Type.EmptyTypes, null);
                    }
                }
            }
            var actions = actionsProp?.GetValue(player);
            if (actions == null)
                return false;
            move = moveProp?.GetValue(actions);
            look = lookProp?.GetValue(actions);
            return move != null || look != null;
        }
        catch { return false; }
    }
}
