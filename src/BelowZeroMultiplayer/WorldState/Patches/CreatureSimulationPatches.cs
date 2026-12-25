using System;
using HarmonyLib;
using System.Collections.Generic;
using System.Reflection;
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

        public static string Uid(Creature creature)
        {
            if (creature == null) return "";
            UniqueIdentifier id = creature.GetComponentInParent<UniqueIdentifier>();
            if (id == null) id = creature.GetComponent<UniqueIdentifier>();
            return id != null ? id.Id : "";
        }
    }

#if BZM_E2E
    internal static class CreatureAttackDiagnostics
    {
        private static string _uid = "";

        internal static int BlockedScans;
        internal static int BlockedChoices;
        internal static int BlockedStarts;
        internal static int BlockedEntries;
        internal static int BlockedDamage;
        internal static int AllowedDamage;

        internal static void Configure(string uid)
        {
            _uid = uid ?? "";
            BlockedScans = 0;
            BlockedChoices = 0;
            BlockedStarts = 0;
            BlockedEntries = 0;
            BlockedDamage = 0;
            AllowedDamage = 0;
        }

        internal static void Record(Creature creature, string counter)
        {
            if (creature == null || string.IsNullOrEmpty(_uid)
                || !string.Equals(
                    CreatureSimulationIdentity.Uid(creature), _uid,
                    StringComparison.Ordinal)) return;
            if (counter == "scan") BlockedScans++;
            else if (counter == "choose") BlockedChoices++;
            else if (counter == "start") BlockedStarts++;
            else if (counter == "entry") BlockedEntries++;
            else if (counter == "damage") BlockedDamage++;
            else if (counter == "allowed") AllowedDamage++;
        }

        internal static string Snapshot()
        {
            return "blocked_scan=" + BlockedScans
                + ";blocked_choose=" + BlockedChoices
                + ";blocked_start=" + BlockedStarts
                + ";blocked_entry=" + BlockedEntries
                + ";blocked_damage=" + BlockedDamage
                + ";allowed_damage=" + AllowedDamage;
        }
    }
#endif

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
#if BZM_E2E
            CreatureAttackDiagnostics.Record(__instance, "choose");
#endif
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
        internal static readonly System.Reflection.FieldInfo CreatureField =
            AccessTools.Field(typeof(CreatureAction), "creature");

        [HarmonyPrefix]
        private static bool Prefix(CreatureAction __instance)
        {
            if (__instance == null || CreatureField == null) return true;
            Creature creature = CreatureField.GetValue(__instance) as Creature;
            if (CreatureSimulationIdentity.CanRun(creature)) return true;
#if BZM_E2E
            CreatureAttackDiagnostics.Record(creature, "start");
#endif
            return false;
        }
    }

    /// <summary>
    /// ForceAttackTarget bypasses normal AI selection and can start an attack
    /// directly. It must enforce the same simulation-owner boundary.
    /// </summary>
    [HarmonyPatch(
        typeof(AttackLastTarget),
        nameof(AttackLastTarget.ForceAttackTarget))]
    internal static class AttackLastTargetForcePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(
            AttackLastTarget __instance, ref bool __result)
        {
            if (__instance == null
                || CreatureActionStartPerformPatch.CreatureField == null)
                return true;
            Creature creature = CreatureActionStartPerformPatch.CreatureField
                .GetValue(__instance) as Creature;
            if (CreatureSimulationIdentity.CanRun(creature)) return true;
#if BZM_E2E
            CreatureAttackDiagnostics.Record(creature, "start");
#endif
            __result = false;
            return false;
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
            if (CreatureSimulationIdentity.CanRun(creature)) return true;
#if BZM_E2E
            CreatureAttackDiagnostics.Record(creature, "scan");
#endif
            return false;
        }
    }

    /// <summary>
    /// Collision and animation callbacks can reach damage, sounds, cinematic
    /// controllers and eating without going through ChooseBestAction. Gate
    /// every real creature attack entrypoint at its earliest side effect.
    /// </summary>
    [HarmonyPatch]
    internal static class CreatureAttackEntrypointPatch
    {
        private static readonly string[,] Targets =
        {
            { "MeleeAttack", "OnTouch" },
            { "CrabsnakeMeleeAttack", "OnTouch" },
            { "JuvenileEmperorMeleeAttack", "OnTouchFront" },
            { "JuvenileEmperorMeleeAttack", "OnTouchLeft" },
            { "JuvenileEmperorMeleeAttack", "OnTouchRight" },
            { "JuvenileEmperorMeleeAttack", "OnAttackTriggerEnter" },
            { "JuvenileEmperorMeleeAttack", "OnClawTouch" },
            { "LeviathanMeleeAttack", "OnTouch" },
            { "LeviathanMeleeAttack", "GrabExosuit" },
            { "LeviathanMeleeAttack", "GrabSeatruck" },
            { "LeviathanMeleeAttack", "DamageVehicle" },
            { "RockPuncherMeleeAttack", "OnAttackTriggerEnter" },
            { "RockPuncherMeleeAttack", "OnPunchHit" },
            { "RockPuncherMeleeAttack", "OnMouthTouch" },
            { "SeaDragonMeleeAttack", "OnTouchFront" },
            { "SeaDragonMeleeAttack", "OnTouchLeft" },
            { "SeaDragonMeleeAttack", "OnTouchRight" },
            { "SeaDragonMeleeAttack", "SwatAttack" },
            { "SeaDragonMeleeAttack", "OnSwatAttackHit" },
            { "SeaDragonMeleeAttack", "OnThrowExosuit" },
            { "SeaTreaderMeleeAttack", "OnAttackTriggerEnter" },
            { "SeaTreaderMeleeAttack", "OnDownAttackTriggerEnter" },
            { "SeaTreaderMeleeAttack", "OnLegTouch" },
            { "ShockerMeleeAttack", "OnTouch" },
            { "ShockerMeleeAttack", "OnMouthTouch" },
            { "SnowStalkerMeleeAttack", "OnMouthTouch" },
            { "SnowStalkerMeleeAttack", "OnJumpAttackTriggerEnter" },
            { "SnowStalkerMeleeAttack", "OnAttackTriggerEnter" },
            { "SnowStalkerMeleeAttack", "OnLeftClawHit" },
            { "SnowStalkerMeleeAttack", "OnRightClawHit" },
            { "SnowStalkerMeleeAttack", "OnBiteAnimation" },
            { "SnowStalkerMeleeAttack", "OnCinematicAttackHit" },
            { "SnowStalkerMeleeAttack", "OnAttackHit" },
            { "SnowStalkerMeleeAttack", "Attack" },
            { "SnowStalkerMeleeAttack", "HitTarget" },
            { "SquidSharkMeleeAttack", "OnTouch" },
            { "SquidsharkElectricAttack", "OnTouch" },
            { "SquidsharkElectricAttack", "TriggerElectricAttack" },
            { "SquidsharkElectricAttack", "OnElectricBlast" },
            { "SquidsharkElectricAttack", "DealDamage" },
            { "RangeAttacker", "Update" },
        };

        private static IEnumerable<MethodBase> TargetMethods()
        {
            for (int index = 0; index < Targets.GetLength(0); index++)
            {
                string typeName = Targets[index, 0];
                string methodName = Targets[index, 1];
                System.Type type = AccessTools.TypeByName(typeName);
                MethodInfo method = type != null
                    ? AccessTools.Method(type, methodName) : null;
                if (method == null)
                    throw new MissingMemberException(typeName, methodName);
                yield return method;
            }
        }

        private static bool Prefix(Component __instance)
        {
            Creature creature = __instance != null
                ? __instance.GetComponentInParent<Creature>() : null;
            if (creature == null || CreatureSimulationIdentity.CanRun(creature))
                return true;
#if BZM_E2E
            CreatureAttackDiagnostics.Record(creature, "entry");
#endif
            return false;
        }
    }

    /// <summary>
    /// Final authority boundary for damage caused by a creature. Physics,
    /// projectile, animation and future attack components all converge here;
    /// a follower can never reduce target health or play target hit effects.
    /// </summary>
    [HarmonyPatch(typeof(LiveMixin), nameof(LiveMixin.TakeDamage))]
    internal static class CreatureDamageAuthorityPatch
    {
        private static bool Prefix(GameObject dealer, ref bool __result)
        {
            if (dealer == null) return true;
            Creature creature = dealer.GetComponentInParent<Creature>();
            if (creature == null) return true;
            if (CreatureSimulationIdentity.CanRun(creature)) {
#if BZM_E2E
                CreatureAttackDiagnostics.Record(creature, "allowed");
#endif
                return true;
            }
#if BZM_E2E
            CreatureAttackDiagnostics.Record(creature, "damage");
#endif
            __result = false;
            return false;
        }
    }
}
