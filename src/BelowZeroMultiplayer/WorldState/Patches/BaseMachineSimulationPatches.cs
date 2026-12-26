using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState.Patches
{
    internal static class BaseMachineActivity
    {
        private static readonly HashSet<CrafterLogic> LocalCrafters =
            new HashSet<CrafterLogic>();
        private static readonly HashSet<CrafterLogic> RemoteCrafters =
            new HashSet<CrafterLogic>();
        private static readonly Dictionary<string, float> TakeoverReadyAt =
            new Dictionary<string, float>(System.StringComparer.Ordinal);
#if BZM_E2E
        private static int _blockedLocalUpdates;
        private static int _blockedFiltrationUpdates;
        private static int _blockedBioReactorUpdates;
        private static int _blockedNuclearReactorUpdates;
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
            if (logic != null && !logic.inProgress)
                LocalCrafters.Remove(logic);
            // inProgress flips false just before NotifyEnd and the native
            // pick-up callback. Remote markers must survive that final frame
            // and are cleared only by an authoritative recipe=-1 apply.
        }

        public static void MarkRemote(CrafterLogic logic)
        {
            if (logic == null || LocalCrafters.Contains(logic)) return;
            RemoteCrafters.Add(logic);
        }

        public static void ClearRemote(CrafterLogic logic)
        {
            if (logic == null || !RemoteCrafters.Remove(logic)) return;
            string uid = UnityBaseMachineWorld.CrafterUid(logic);
            RemoveTakeover("basemachine:" + uid);
        }

        public static void MarkOwnerReleased(string entity)
        {
            if (!HasRemoteCrafter(entity)) return;
            TakeoverReadyAt[entity] = Time.unscaledTime + 0.5f;
        }

        public static void MarkRemoteOwner(string entity)
        {
            RemoveTakeover(entity);
        }

        public static bool IsRemote(CrafterLogic logic)
        {
            return logic != null && RemoteCrafters.Contains(logic);
        }

        public static bool IsTakeoverReady(string entity)
        {
            float readyAt;
            return TakeoverReadyAt.TryGetValue(entity, out readyAt)
                && Time.unscaledTime >= readyAt;
        }

        private static bool HasRemoteCrafter(string entity)
        {
            foreach (CrafterLogic logic in RemoteCrafters)
            {
                if (logic == null) continue;
                string uid = UnityBaseMachineWorld.CrafterUid(logic);
                if ("basemachine:" + uid == entity) return true;
            }
            return false;
        }

        private static void RemoveTakeover(string entity)
        {
            if (!string.IsNullOrEmpty(entity)) TakeoverReadyAt.Remove(entity);
        }

        public static void ResetSession()
        {
            LocalCrafters.Clear();
            RemoteCrafters.Clear();
            TakeoverReadyAt.Clear();
#if BZM_E2E
            _blockedLocalUpdates = 0;
            _blockedFiltrationUpdates = 0;
            _blockedBioReactorUpdates = 0;
            _blockedNuclearReactorUpdates = 0;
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

        internal static void NoteBlockedFiltrationUpdate()
        {
            _blockedFiltrationUpdates++;
        }

        internal static void NoteBlockedBioReactorUpdate()
        {
            _blockedBioReactorUpdates++;
        }

        internal static void NoteBlockedNuclearReactorUpdate()
        {
            _blockedNuclearReactorUpdates++;
        }

        internal static int BlockedFiltrationUpdateCountForTest
        {
            get { return _blockedFiltrationUpdates; }
        }

        internal static int BlockedBioReactorUpdateCountForTest
        {
            get { return _blockedBioReactorUpdates; }
        }

        internal static int BlockedNuclearReactorUpdateCountForTest
        {
            get { return _blockedNuclearReactorUpdates; }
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
            if (__instance == null) return true;
            string uid = UnityBaseMachineWorld.CrafterUid(__instance);
            if (string.IsNullOrEmpty(uid)) return true;
            string entity = "basemachine:" + uid;
            if (BaseMachineActivity.IsRemote(__instance))
                return BaseMachineActivity.IsTakeoverReady(entity)
                    && Plugin.CanRunNativeMachineAI(entity);
            if (!__instance.inProgress) return true;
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
            if (string.IsNullOrEmpty(uid)) return true;
            bool allowed = Plugin.CanRunNativeMachineAI("basemachine:" + uid);
#if BZM_E2E
            if (!allowed) BaseMachineActivity.NoteBlockedFiltrationUpdate();
#endif
            return allowed;
        }
    }

    [HarmonyPatch(typeof(BaseBioReactor), "Update")]
    internal static class BioReactorSimulationPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(BaseBioReactor __instance)
        {
            string uid = UnityBaseMachineWorld.ReactorUid(__instance);
            if (string.IsNullOrEmpty(uid)) return true;
            bool allowed = Plugin.CanRunNativeMachineAI("basemachine:" + uid);
#if BZM_E2E
            if (!allowed) BaseMachineActivity.NoteBlockedBioReactorUpdate();
#endif
            return allowed;
        }
    }

    [HarmonyPatch(typeof(BaseNuclearReactor), "Update")]
    internal static class NuclearReactorSimulationPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(BaseNuclearReactor __instance)
        {
            string uid = UnityBaseMachineWorld.ReactorUid(__instance);
            if (string.IsNullOrEmpty(uid)) return true;
            bool allowed = Plugin.CanRunNativeMachineAI("basemachine:" + uid);
#if BZM_E2E
            if (!allowed) BaseMachineActivity.NoteBlockedNuclearReactorUpdate();
#endif
            return allowed;
        }
    }
}
