using System.Collections.Generic;
using HarmonyLib;

namespace BelowZeroMultiplayer.WorldState.Patches
{
    internal static class BaseMachineActivity
    {
        private static readonly HashSet<CrafterLogic> LocalCrafters =
            new HashSet<CrafterLogic>();
#if BZM_E2E
        private static int _blockedLocalUpdates;
#endif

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
#if BZM_E2E
            _blockedLocalUpdates = 0;
#endif
        }

#if BZM_E2E
        internal static void NoteBlockedLocalUpdate()
        {
            _blockedLocalUpdates++;
        }

        internal static int BlockedLocalUpdateCountForTest
        {
            get { return _blockedLocalUpdates; }
        }
#endif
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
            string entity = "basemachine:" + uid;
            if (BaseMachineActivity.IsLocal(__instance)
                && Plugin.AllowLocalMachineCraft(entity)) return true;
#if BZM_E2E
            if (BaseMachineActivity.IsLocal(__instance))
                BaseMachineActivity.NoteBlockedLocalUpdate();
#endif
            return Plugin.CanRunNativeMachineAI(entity);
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
