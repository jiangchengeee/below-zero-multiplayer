using HarmonyLib;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>Thin Harmony boundary: game events are forwarded to ContainerReplication.</summary>
    [HarmonyPatch(typeof(ItemsContainer), "NotifyAddItem")]
    internal static class ItemsContainerAddedPatch
    {
        private static void Postfix(ItemsContainer __instance, InventoryItem item)
        {
            Plugin.ContainerAdded(__instance, item);
        }
    }

    [HarmonyPatch(typeof(ItemsContainer), "NotifyRemoveItem")]
    internal static class ItemsContainerRemovedPatch
    {
        private static void Postfix(ItemsContainer __instance, InventoryItem item)
        {
            Plugin.ContainerRemoved(__instance, item);
        }
    }

    [HarmonyPatch(typeof(Equipment), nameof(Equipment.AddItem),
        new[] { typeof(string), typeof(InventoryItem), typeof(bool) })]
    internal static class EquipmentAddedPatch
    {
        private static void Postfix(Equipment __instance, string slot, InventoryItem newItem, bool __result)
        {
            if (__result) Plugin.EquipmentAdded(__instance, slot, newItem);
        }
    }

    [HarmonyPatch(typeof(Equipment), nameof(Equipment.RemoveItem),
        new[] { typeof(string), typeof(bool), typeof(bool) })]
    internal static class EquipmentRemovedPatch
    {
        private static void Postfix(Equipment __instance, string slot, InventoryItem __result)
        {
            if (__result != null) Plugin.EquipmentRemoved(__instance, slot, __result);
        }
    }
}
