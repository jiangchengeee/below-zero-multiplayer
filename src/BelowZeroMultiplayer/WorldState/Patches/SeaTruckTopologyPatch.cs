using HarmonyLib;

namespace BelowZeroMultiplayer.WorldState.Patches
{
    /// <summary>
    /// Native attach/detach can be undone by FixedUpdate before the next
    /// polling tick. Capture the intent synchronously after the game's own
    /// connection callback completes.
    /// </summary>
    [HarmonyPatch(typeof(SeaTruckConnection), "SetConnectedTo")]
    internal static class SeaTruckConnectionTopologyPatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            Plugin.NotifySeaTruckTopologyChanged();
        }
    }
}
