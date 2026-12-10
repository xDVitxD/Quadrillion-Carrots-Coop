extern alias UnityCore;

using HarmonyLib;
using QuadrillionCarrots;
using QuadrillionCarrots.AI;
using QuadrillionCarrots.UI;
using UnityCore::UnityEngine;
using UnityObject = UnityCore::UnityEngine.Object;

namespace QuadrillionCarrotsCoop;

internal static class GuestInteractions
{
    public static void Install()
    {
        var harmony = new Harmony("quadrillioncarrots.coop.guest");
        Patch(harmony, typeof(Tool), "DealDamage", nameof(UseTool));
        Patch(harmony, typeof(CarrotManagerCollection), nameof(CarrotManagerCollection.Interact), nameof(InteractCarrots));
        Patch(harmony, typeof(CarrotManagerCollection), nameof(CarrotManagerCollection.InteractTimed), nameof(InteractCarrotsTimed));
        Patch(harmony, typeof(CarrotManagerCollection), nameof(CarrotManagerCollection.Rake), nameof(RakeCarrots));
        Patch(harmony, typeof(CarrotManagerCollection), nameof(CarrotManagerCollection.TryRaycastCarrot), nameof(RaycastCarrots), postfix: true);
        Patch(harmony, typeof(GrenadeLauncher), "FireBurstShot", nameof(FireGrenade));
        Patch(harmony, typeof(Boomerang), "Launch", nameof(ThrowBoomerang));
        Patch(harmony, typeof(AirStrikeRun), nameof(AirStrikeRun.Initialize), nameof(CallAirStrike));
        Patch(harmony, typeof(Beacon), "Place", nameof(PlaceBeacon));
        Patch(harmony, typeof(Gate), nameof(Gate.Interact), nameof(UseGate));
        Patch(harmony, typeof(SellPoint), nameof(SellPoint.Interact), nameof(UseStation));
        Patch(harmony, typeof(SellPoint), nameof(SellPoint.CanInteract), nameof(CanUseStation), postfix: true);
        Patch(harmony, typeof(ToolPickup), nameof(ToolPickup.Interact), nameof(TakeTool));
        Patch(harmony, typeof(ToolPurchaseSlot), nameof(ToolPurchaseSlot.Interact), nameof(BuyTool));
        Patch(harmony, typeof(UpgradeButton), "OnClick", nameof(BuyUpgrade));
        Patch(harmony, typeof(TeleportStone), nameof(TeleportStone.Interact), nameof(ActivateStone));
        Patch(harmony, typeof(ChainStone), nameof(ChainStone.Interact), nameof(ActivateChainStone));
        Patch(harmony, typeof(TeleportPurchasable), nameof(TeleportPurchasable.Interact), nameof(BuyTeleport));
        Patch(harmony, typeof(ZoneUnlockTrigger), "TryUnlock", nameof(KeepHostProgress));
        Patch(harmony, typeof(GreatGateTrigger), "TryOpen", nameof(KeepHostProgress));
        Patch(harmony, typeof(FieldKeyPillar), nameof(FieldKeyPillar.Interact), nameof(ClaimFieldKey));
        Patch(harmony, typeof(Key), nameof(Key.Interact), nameof(TakeKey));
        Patch(harmony, typeof(Key), nameof(Key.CanInteract), nameof(CanTakeKey));
        Patch(harmony, typeof(Mandragora), nameof(Mandragora.Interact), nameof(TakeMandragora));
        Patch(harmony, typeof(Mandragora), nameof(Mandragora.CanInteract), nameof(CanTakeMandragora), postfix: true);
        Patch(harmony, typeof(WorldService), "UpdateMandragoraPopulation", nameof(KeepHostProgress));
        Patch(harmony, typeof(WorldService), "UpdateCreaturePopulation", nameof(KeepHostProgress));
        Patch(harmony, typeof(WorldService), "SpawnMandragoras", nameof(KeepHostProgress));
        Patch(harmony, typeof(WorldService), "ActivateMandragora", nameof(KeepHostProgress));
        Patch(harmony, typeof(TutorialService), nameof(TutorialService.Tick), nameof(KeepHostProgress));
        Patch(harmony, typeof(TutorialService), nameof(TutorialService.UpdatePresentation), nameof(KeepHostProgress));
        Patch(harmony, typeof(TutorialService), nameof(TutorialService.Record), nameof(KeepHostProgress));
        Patch(harmony, typeof(TutorialService), nameof(TutorialService.KeyCollected), nameof(KeepHostProgress));
        Patch(harmony, typeof(TutorialService), nameof(TutorialService.GateUnlocked), nameof(KeepHostProgress));
        Patch(harmony, typeof(CarrotBox), nameof(CarrotBox.Interact), nameof(TakeBox));
        Patch(harmony, typeof(CarrotBox), nameof(CarrotBox.CanInteract), nameof(CanTakeBox), postfix: true);
        Patch(harmony, typeof(Robot), nameof(Robot.Interact), nameof(UseRobot));
        Patch(harmony, typeof(Robot), nameof(Robot.CanInteract), nameof(CanUseRobot), postfix: true);
        Patch(harmony, typeof(Robot), nameof(Robot.TryCarry), nameof(CarryRobot));
        Patch(harmony, typeof(Robot), nameof(Robot.TryPlace), nameof(PlaceRobot));
        Patch(harmony, typeof(Inventory), nameof(Inventory.TryDropCarriedBox), nameof(DropBox));
        PatchOptional(harmony, typeof(Door), "Interact", nameof(UseDoor));
        PatchOptional(harmony, typeof(DoorHinge), "Interact", nameof(UseDoorHinge));
        PatchOptional(harmony, typeof(CoinPile), "Interact", nameof(UseCoinPile));
        PatchOptional(harmony, typeof(ShatterableTarget), nameof(ShatterableTarget.SetShattered), nameof(UseTarget));
        PatchOptional(harmony, typeof(WorldService), nameof(WorldService.ReplantLostCarrots), nameof(UseReplant));
        PatchOptional(harmony, typeof(Robot), nameof(Robot.PlayPetAnimation), nameof(UsePetRobot));
        PatchOptional(harmony, typeof(Robot), nameof(Robot.TryInstallPropeller), nameof(UseInstallPropeller));
        PatchOptional(harmony, typeof(Fountain), "Interact", nameof(UseFountain));
        PatchOptional(harmony, typeof(CatCompanion), "Interact", nameof(UseCat));
        PatchOptional(harmony, typeof(Chest), "Interact", nameof(UseChest));
        PatchOptional(harmony, typeof(Collectable), "Interact", nameof(UseCollectable));
        PatchOptional(harmony, typeof(PullableProp), "Interact", nameof(UsePullProp));
        PatchOptional(harmony, typeof(PropellerBox), "Interact", nameof(UsePropellerBox));
    }

    private static void PatchOptional(Harmony harmony, Type type, string method, string callback)
    {
        var target = AccessTools.Method(type, method);
        if (target != null)
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(GuestInteractions), callback));
    }

    private static void Patch(Harmony harmony, Type type, string method, string callback, bool postfix = false)
    {
        var patch = new HarmonyMethod(typeof(GuestInteractions), callback);
        harmony.Patch(AccessTools.Method(type, method), prefix: postfix ? null : patch, postfix: postfix ? patch : null);
    }

    private static bool UseTool(Tool __instance, Vector3 __0) => CoopBehaviour.Active?.RouteTool(__instance, __0) != true;
    private static bool InteractCarrots(Vector3 __0, Tool __4) => __4 == null || CoopBehaviour.Active?.RouteTool(__4, __0) != true;
    private static bool InteractCarrotsTimed(Vector3 __0, Tool __4) => InteractCarrots(__0, __4);
    private static bool RakeCarrots(Vector3 __0, Tool __2) => InteractCarrots(__0, __2);
    private static bool FireGrenade(GrenadeLauncher __instance)
    {
        if (!RouteLaunch(__instance))
            return true;
        __instance._burstShotsRemaining = 0;
        __instance.PlayFireAnimation();
        return false;
    }

    private static bool ThrowBoomerang(Boomerang __instance) => !RouteLaunch(__instance);

    private static bool RouteLaunch(Tool tool)
    {
        if (CoopBehaviour.Active is not { BlocksLocalActions: true } room)
            return false;
        if (tool._camera != null)
        {
            var camera = tool._camera.GetComponent<Camera>();
            room.RouteDirectionalTool(tool, camera != null ? InteractionAim.GetRay(camera).direction : tool._camera.forward);
        }
        return true;
    }

    private static bool CallAirStrike(AirStrikeRun __instance, Tool __0, Vector3 __4)
    {
        if (CoopBehaviour.Active is not { BlocksLocalActions: true } room)
            return true;
        room.RouteDirectionalTool(__0, __4);
        __instance.enabled = false;
        UnityObject.Destroy(__instance.gameObject);
        return false;
    }

    private static bool PlaceBeacon(Beacon __instance, Vector3 __0) => UseTool(__instance, __0);

    private static void RaycastCarrots(Ray __0, float __1, ref Vector3 __2, ref float __3, ref bool __result)
    {
        if (CoopBehaviour.Active?.TryRaycastLoose(__0, __result ? __3 : __1, out var point, out var distance) == true)
        {
            __2 = point;
            __3 = distance;
            __result = true;
        }
    }
    private static bool UseGate(Gate __instance) => CoopBehaviour.Active?.RouteObject(WorldAction.Gate, __instance) != true;
    private static bool UseStation(SellPoint __instance) => CoopBehaviour.Active?.RouteStation(__instance) != true;
    private static void CanUseStation(SellPoint __instance, ref bool __result) =>
        __result = __result || CoopBehaviour.Active?.CanUseTeamStation(__instance) == true;
    private static bool TakeTool(ToolPickup __instance) => CoopBehaviour.Active?.RouteObject(WorldAction.TakeTool, __instance) != true;
    private static bool BuyTool(ToolPurchaseSlot __instance) => CoopBehaviour.Active?.RouteObject(WorldAction.BuyTool, __instance) != true;
    private static bool BuyUpgrade(UpgradeButton __instance) => CoopBehaviour.Active?.RouteUpgrade(__instance.Upgrade) != true;
    private static bool ActivateStone(TeleportStone __instance) => CoopBehaviour.Active?.RouteObject(WorldAction.ActivateStone, __instance) != true;
    private static bool ActivateChainStone(ChainStone __instance) => CoopBehaviour.Active?.RouteObject(WorldAction.ActivateChainStone, __instance) != true;
    private static bool BuyTeleport(TeleportPurchasable __instance) => CoopBehaviour.Active?.RouteObject(WorldAction.BuyTeleport, __instance) != true;
    private static bool KeepHostProgress() => CoopBehaviour.Active?.BlocksLocalActions != true;
    private static bool ClaimFieldKey(FieldKeyPillar __instance) => CoopBehaviour.Active?.RouteObject(WorldAction.ClaimFieldKey, __instance) != true;
    private static bool TakeKey(Key __instance) => CoopBehaviour.Active?.RouteActor(WorldAction.TakeKey, __instance) != true;
    private static bool CanTakeKey(Key __instance, ref bool __result)
    {
        // The native method is a short tail call that cannot be replayed by the detour.
        var available = !__instance._collected && __instance.isActiveAndEnabled;
        __result = CoopBehaviour.Active?.CanUseActor(__instance, available) ?? available;
        return false;
    }
    private static bool TakeMandragora(Mandragora __instance) => CoopBehaviour.Active?.RouteActor(WorldAction.TakeMandragora, __instance) != true;
    private static void CanTakeMandragora(Mandragora __instance, ref bool __result) =>
        __result = CoopBehaviour.Active?.CanUseActor(__instance, __result) ?? __result;
    private static bool TakeBox(CarrotBox __instance) => CoopBehaviour.Active?.RouteActor(WorldAction.TakeBox, __instance) != true;
    private static bool UseRobot(Robot __instance) => CoopBehaviour.Active?.RouteActor(
        __instance.IsPurchased ? WorldAction.CarryRobot : WorldAction.BuyRobot, __instance) != true;
    private static void CanTakeBox(CarrotBox __instance, ref bool __result) =>
        __result = CoopBehaviour.Active?.CanUseActor(__instance, __result) ?? __result;
    private static void CanUseRobot(Robot __instance, ref bool __result) =>
        __result = CoopBehaviour.Active?.CanUseActor(__instance, __result) ?? __result;
    private static bool DropBox() => CoopBehaviour.Active?.RouteDropBox() != true;

    // The native interactor calls these directly on a long press or when placing a carried robot.
    private static bool CarryRobot(Robot __instance) => CoopBehaviour.Active?.RouteActor(WorldAction.CarryRobot, __instance) != true;

    private static bool PlaceRobot(Robot __instance, Ray __0, float __1, LayerMask __2) =>
        CoopBehaviour.Active?.RoutePlaceRobot(__instance, __0, __1, __2) != true;
    private static bool UseDoor(Door __instance) => CoopBehaviour.Active?.RouteExtra(WorldAction.ToggleDoor, __instance) != true;
    private static bool UseDoorHinge(DoorHinge __instance) => CoopBehaviour.Active?.RouteExtra(WorldAction.ToggleDoorHinge, __instance) != true;
    private static bool UseCoinPile(CoinPile __instance) => CoopBehaviour.Active?.RouteExtra(WorldAction.TakeCoinPile, __instance) != true;
    private static bool UseTarget(ShatterableTarget __instance, bool __0) => !__0 || CoopBehaviour.Active?.RouteExtra(WorldAction.ShatterTarget, __instance) != true;
    private static bool UseReplant(ref int __result)
    {
        if (CoopBehaviour.Active?.RouteReplant() == true)
        {
            __result = 0;
            return false;
        }
        return true;
    }
    private static bool UsePetRobot(Robot __instance) => CoopBehaviour.Active?.RouteActor(WorldAction.PetRobot, __instance) != true;
    private static bool UseInstallPropeller(Robot __instance, ref bool __result)
    {
        if (CoopBehaviour.Active?.RouteActor(WorldAction.InstallPropeller, __instance) == true)
        {
            __result = false;
            return false;
        }
        return true;
    }
    private static bool UseFountain(Fountain __instance) => CoopBehaviour.Active?.RouteExtra(WorldAction.UseFountain, __instance) != true;
    private static bool UseCat(CatCompanion __instance) => CoopBehaviour.Active?.RouteExtra(WorldAction.BefriendCat, __instance) != true;
    private static bool UseChest(Chest __instance) => CoopBehaviour.Active?.RouteExtra(WorldAction.OpenChest, __instance) != true;
    private static bool UseCollectable(Collectable __instance) => CoopBehaviour.Active?.RouteExtra(WorldAction.TakeCollectable, __instance) != true;
    private static bool UsePullProp(PullableProp __instance) => CoopBehaviour.Active?.RouteExtra(WorldAction.PullProp, __instance) != true;
    private static bool UsePropellerBox(PropellerBox __instance) => CoopBehaviour.Active?.RouteExtra(WorldAction.OpenPropellerBox, __instance) != true;
}
