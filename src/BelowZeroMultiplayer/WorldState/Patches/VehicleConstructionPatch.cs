using BelowZeroMultiplayer.WorldState;
using HarmonyLib;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    public partial class Plugin
    {
        // One native event, independent durable and visual consumers. Replica
        // creation deliberately never calls NotifyCraftEnd.
        [HarmonyPatch(typeof(CrafterLogic), nameof(CrafterLogic.NotifyCraftEnd))]
        private static class VehicleConstructionPatch
        {
            private static void Postfix(GameObject __0, TechType __1)
            {
                var plugin = _instance;
                if (plugin == null || __0 == null || !VehicleConstruction.Supports(__1)) return;
                string uid = UidOf(__0.transform);
                if (string.IsNullOrEmpty(uid)) return;
                var fx = __0.GetComponentInChildren<VFXConstructing>();
                if (plugin.IsWorldGameplayReady) plugin.Vehicles.Begin(__0, __1, uid, fx);
                if (plugin.CanShowPlayers && fx != null) plugin.ShowAssembly(uid, __1, fx, __0.transform);
            }
        }
    }
}
