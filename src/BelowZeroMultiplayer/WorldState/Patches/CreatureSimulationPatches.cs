using HarmonyLib;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState.Patches
{
    internal static class CreatureSimulationIdentity
    {
        public static bool CanRun(Creature creature)
        {
            if (creature == null) return true;
            UniqueIdentifier id = creature.GetComponentInParent<UniqueIdentifier>();
            if (id == null) id = creature.GetComponent<UniqueIdentifier>();
            string uid = id != null ? id.Id : "";
            return Plugin.CanRunNativeCreatureAI(uid);
        }
    }

    /// <summary>
    /// Only the current simulation owner chooses native AI actions. Followers
    /// keep the replicated pose/state and must not run a second brain.
    /// </summary>
    [HarmonyPatch(typeof(Creature), "ChooseBestAction")]
    internal static class CreatureChooseBestActionPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(
            Creature __instance, ref CreatureAction __result)
        {
            if (CreatureSimulationIdentity.CanRun(__instance)) return true;
            __result = null;
            return false;
        }
    }

    /// <summary>
    /// A follower may stop a stale local action, but may not start an action
    /// that would compete with the simulator's authoritative result.
    /// </summary>
    [HarmonyPatch(typeof(CreatureAction), nameof(CreatureAction.StartPerform))]
    internal static class CreatureActionStartPerformPatch
    {
        private static readonly System.Reflection.FieldInfo CreatureField =
            AccessTools.Field(typeof(CreatureAction), "creature");

        [HarmonyPrefix]
        private static bool Prefix(CreatureAction __instance)
        {
            if (__instance == null || CreatureField == null) return true;
            Creature creature = CreatureField.GetValue(__instance) as Creature;
            return CreatureSimulationIdentity.CanRun(creature);
        }
    }

    /// <summary>
    /// Aggression target scans mutate creature-local AI state before an
    /// action starts, so they must obey the same authority boundary.
    /// </summary>
    [HarmonyPatch(
        typeof(AggressiveWhenSeeTarget),
        "ScanForAggressionTarget")]
    internal static class AggressiveWhenSeeTargetScanPatch
    {
        private static readonly System.Reflection.FieldInfo CreatureField =
            AccessTools.Field(typeof(AggressiveWhenSeeTarget), "creature");

        [HarmonyPrefix]
        private static bool Prefix(AggressiveWhenSeeTarget __instance)
        {
            if (__instance == null || CreatureField == null) return true;
            Creature creature = CreatureField.GetValue(__instance) as Creature;
            return CreatureSimulationIdentity.CanRun(creature);
        }
    }
}
