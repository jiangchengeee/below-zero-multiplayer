using HarmonyLib;

namespace BelowZeroMultiplayer.WorldState
{
    [HarmonyPatch(typeof(EnergyMixin), "OnAddItem")]
    internal static class EnergyMixinAddedPatch
    {
        private static void Postfix(EnergyMixin __instance, InventoryItem item)
        {
            Plugin.EnergyAdded(__instance, item);
        }
    }

    [HarmonyPatch(typeof(EnergyMixin), "OnRemoveItem")]
    internal static class EnergyMixinRemovedPatch
    {
        private static void Postfix(EnergyMixin __instance, InventoryItem item)
        {
            Plugin.EnergyRemoved(__instance, item);
        }
    }

    [HarmonyPatch(typeof(Battery), "set_charge")]
    internal static class BatteryChargePatch
    {
        private static void Prefix(Battery __instance, float value)
        {
            Plugin.BatteryChargeChanged(__instance, value);
        }
    }
}
