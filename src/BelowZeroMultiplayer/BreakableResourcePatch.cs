using HarmonyLib;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// Breakable outcrops are not picked through Inventory.Pickup. Persist the
    /// source tombstone and publish newly spawned resource Pickupables.
    /// </summary>
    [HarmonyPatch(typeof(BreakableResource), "BreakIntoResources")]
    public static class BreakableResourcePatch
    {
        static void Postfix(BreakableResource __instance)
        {
            Plugin.NotifyLocalBreakableBroken(__instance);
        }
    }
}
