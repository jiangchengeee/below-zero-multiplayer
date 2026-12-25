using System.Collections.Generic;
using HarmonyLib;

namespace BelowZeroMultiplayer.WorldState.Patches
{
    internal static class BaseMachineActivity
    {
        private static readonly HashSet<CrafterLogic> LocalCrafters =
            new HashSet<CrafterLogic>();

        public static void MarkLocal(CrafterLogic logic)
        {
            if (logic != null) LocalCrafters.Add(logic);
        }

        public static bool IsLocal(CrafterLogic logic)
        {
            return logic != null && LocalCrafters.Contains(logic);
        }

        public static void ForgetIfIdle(CrafterLogic logic)
        {
            if (logic != null && !logic.inProgress) LocalCrafters.Remove(logic);
        }

        public static void ResetSession()
        {
            LocalCrafters.Clear();
        }
    }

    /// <summary>
    /// Only the simulation owner advances a fabricator. The player who starts
    /// a craft is allowed to run it immediately and asks the server for an
    /// exclusive takeover; followers display restored progress but cannot
    /// complete/spawn a second item.
    /// </summary>
    [HarmonyPatch(typeof(CrafterLogic), "Update")]
    internal static class CrafterLogicSimulationPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(CrafterLogic __instance)
        {
            BaseMachineActivity.ForgetIfIdle(__instance);
            if (__instance == null || !__instance.inProgress) return true;
            string uid = UnityBaseMachineWorld.CrafterUid(__instance);
            if (string.IsNullOrEmpty(uid)) return true;
            if (BaseMachineActivity.IsLocal(__instance)) return true;
            return Plugin.CanRunNativeMachineAI("basemachine:" + uid);
        }
    }

    [HarmonyPatch(typeof(CrafterLogic), "Craft")]
    internal static class CrafterLogicCraftPatch
    {
        [HarmonyPostfix]
        private static void Postfix(CrafterLogic __instance, bool __result)
        {
            if (!__result || __instance == null) return;
            string uid = UnityBaseMachineWorld.CrafterUid(__instance);
            if (string.IsNullOrEmpty(uid)) return;
            BaseMachineActivity.MarkLocal(__instance);
            Plugin.ClaimMachineSimulation("basemachine:" + uid);
        }
    }

    [HarmonyPatch(typeof(FiltrationMachine), "UpdateFiltering")]
    internal static class FiltrationMachineSimulationPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(FiltrationMachine __instance)
        {
            string uid = UnityBaseMachineWorld.FiltrationUid(__instance);
            return string.IsNullOrEmpty(uid)
                || Plugin.CanRunNativeMachineAI("basemachine:" + uid);
        }
    }

    [HarmonyPatch(typeof(BaseBioReactor), "Update")]
    internal static class BioReactorSimulationPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(BaseBioReactor __instance)
        {
            string uid = UnityBaseMachineWorld.ReactorUid(__instance);
            return string.IsNullOrEmpty(uid)
                || Plugin.CanRunNativeMachineAI("basemachine:" + uid);
        }
    }

    [HarmonyPatch(typeof(BaseNuclearReactor), "Update")]
    internal static class NuclearReactorSimulationPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(BaseNuclearReactor __instance)
        {
            string uid = UnityBaseMachineWorld.ReactorUid(__instance);
            return string.IsNullOrEmpty(uid)
                || Plugin.CanRunNativeMachineAI("basemachine:" + uid);
        }
    }
}
