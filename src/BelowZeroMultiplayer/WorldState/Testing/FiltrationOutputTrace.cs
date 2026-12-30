#if BZM_E2E
using System.Collections.Generic;
using HarmonyLib;

namespace BelowZeroMultiplayer.WorldState
{
    // Record actual new UIDs, not inferred production from elapsed time.
    [HarmonyPatch(typeof(FiltrationMachine), "Spawn")]
    internal static class FiltrationOutputTrace
    {
        private static readonly PluginWorldSyncLog Log =
            new PluginWorldSyncLog("BZM-FILTER", "filter");

        internal static void MarkSnapshot() => Log.Info("container-snapshot");

        private static void Prefix(FiltrationMachine __instance, out HashSet<string> __state)
        {
            __state = new HashSet<string>();
            foreach (InventoryItem item in __instance.storageContainer.container)
                __state.Add(UnityContainerWorld.ItemUid(item.item));
        }

        private static void Postfix(FiltrationMachine __instance, bool __result, HashSet<string> __state)
        {
            if (!__result) return;
            var box = __instance.storageContainer.container;
            foreach (InventoryItem item in box)
            {
                string uid = UnityContainerWorld.ItemUid(item.item);
                if (string.IsNullOrEmpty(uid) || __state.Contains(uid)) continue;
                TechType type = item.item.GetTechType();
                if (type == TechType.Salt || type == TechType.BigFilteredWater)
                    Log.Info($"spawn box={UnityContainerWorld.ContainerUid(box)} uid={uid} tech={(int)type}");
            }
        }
    }
}
#endif
