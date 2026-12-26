using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// B-lite semantic adapter for the part of creature AI that survives an
    /// owner handoff: target, lock, aggression, coarse current action and
    /// leash/home point. It intentionally does not serialize the full brain.
    /// </summary>
    internal static class UnityCreatureSemantics
    {
        private static readonly FieldInfo LastActionField =
            AccessTools.Field(typeof(Creature), "lastAction");
        private static readonly FieldInfo LeashPositionField =
            AccessTools.Field(typeof(Creature), "leashPosition");
        private static readonly FieldInfo AggressionValueField =
            AccessTools.Field(typeof(AggressionCreatureTrait), "value");
        private static readonly FieldInfo LastTargetField =
            AccessTools.Field(typeof(LastTarget), "<target>k__BackingField");
        private static readonly FieldInfo LastTargetLockedField =
            AccessTools.Field(typeof(LastTarget), "<targetLocked>k__BackingField");

        public static void Capture(
            Plugin plugin, Creature creature, DurableEntityObservation entity)
        {
            Vector3 home;
            if (TryGetLeashPosition(creature, out home))
            {
                entity.Fields["home_x"] = F(home.x);
                entity.Fields["home_y"] = F(home.y);
                entity.Fields["home_z"] = F(home.z);
            }

            string action = ActionCode(GetLastAction(creature));
            if (!string.IsNullOrEmpty(action))
                entity.Fields["action"] = action;

            AggressiveWhenSeeTarget[] behaviours =
                creature.GetComponents<AggressiveWhenSeeTarget>();
            if (behaviours == null || behaviours.Length == 0) return;
            AggressiveWhenSeeTarget selected = SelectBehaviour(behaviours);
            if (selected == null) return;

            LastTarget last = selected.lastTarget;
            bool targetMissing = false;
            if (last != null)
            {
                string kind;
                string uid;
                if (plugin.TryIdentifySimulationTarget(
                    last.target, out kind, out uid))
                {
                    entity.Fields["target_kind"] = kind;
                    entity.Fields["target_uid"] = uid;
                    entity.Fields["target_locked"] = last.targetLocked ? "1" : "0";
                }
                else if (last.target == null)
                {
                    entity.Fields["target_kind"] = "none";
                    entity.Fields["target_uid"] = "";
                    entity.Fields["target_locked"] = "0";
                    targetMissing = true;
                }
                else
                {
                    // The object can still exist locally while its player or
                    // creature identity is outside this client's loaded set.
                    // Never persist a stale target the new owner cannot bind.
                    entity.Fields["target_kind"] = "none";
                    entity.Fields["target_uid"] = "";
                    entity.Fields["target_locked"] = "0";
                    targetMissing = true;
                }
            }

            float aggression;
            if (TryGetAggression(creature, out aggression))
                entity.Fields["aggression"] = F(
                    targetMissing ? 0f : Mathf.Max(0f, aggression));
        }

        public static void Apply(
            Plugin plugin, Creature creature,
            IDictionary<string, string> fields)
        {
            if (fields.ContainsKey("home_x"))
            {
                string rawX, rawY, rawZ;
                float x, y, z;
                if (fields.TryGetValue("home_x", out rawX)
                    && fields.TryGetValue("home_y", out rawY)
                    && fields.TryGetValue("home_z", out rawZ)
                    && float.TryParse(rawX, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out x)
                    && float.TryParse(rawY, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out y)
                    && float.TryParse(rawZ, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out z))
                    SetLeashPosition(creature, new Vector3(x, y, z));
            }

            AggressiveWhenSeeTarget[] behaviours =
                creature.GetComponents<AggressiveWhenSeeTarget>();
            if (behaviours == null || behaviours.Length == 0) return;
            AggressiveWhenSeeTarget selected = SelectBehaviour(behaviours);
            if (selected == null) return;
            LastTarget last = selected.lastTarget;
            string targetKind;
            if (last != null
                && fields.TryGetValue("target_kind", out targetKind))
            {
                GameObject target = null;
                bool resolved = targetKind != "none"
                    && plugin.TryResolveSimulationTarget(
                        targetKind, fields.TryGetValue("target_uid", out string raw)
                            ? raw : "", out target);
                if (LastTargetField != null)
                    LastTargetField.SetValue(last, resolved ? target : null);
                bool locked = resolved
                    && fields.TryGetValue("target_locked", out string rawLocked)
                    && rawLocked == "1";
                if (LastTargetLockedField != null)
                    LastTargetLockedField.SetValue(last, locked);
            }

            string rawAggression;
            float aggression;
            if (fields.TryGetValue("aggression", out rawAggression)
                && float.TryParse(rawAggression, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out aggression))
            {
                string kind;
                if (fields.TryGetValue("target_kind", out kind) && kind != "none")
                {
                    GameObject ignored;
                    if (!plugin.TryResolveSimulationTarget(
                        kind, fields.TryGetValue("target_uid", out string uid)
                            ? uid : "", out ignored))
                        aggression = 0f; // explicit safe degradation
                }
                SetAggression(creature, Mathf.Max(0f, aggression));
            }

            // action is persisted as a coarse observational state. Followers
            // do not start attack components, which would apply damage twice.
        }

        private static AggressiveWhenSeeTarget SelectBehaviour(
            AggressiveWhenSeeTarget[] behaviours)
        {
            AggressiveWhenSeeTarget fallback = null;
            for (int i = 0; i < behaviours.Length; i++)
            {
                AggressiveWhenSeeTarget current = behaviours[i];
                if (current == null) continue;
                if (fallback == null) fallback = current;
                if (current.lastTarget != null
                    && current.lastTarget.target != null)
                    return current;
            }
            return fallback;
        }

        private static string ActionCode(CreatureAction action)
        {
            if (action == null) return "none";
            string name = action.GetType().Name;
            if (name.EndsWith("AttackLastTarget", StringComparison.Ordinal))
                return "attack";
            if (name == "SnowStalkerHunt" || name == "RockPuncherHunt")
                return "hunt";
            if (name.IndexOf("Flee", StringComparison.Ordinal) >= 0)
                return "flee";
            if (name == "FollowPatrolPath") return "patrol";
            if (name == "StayAtLeashPosition"
                || name == "TreaderStayAtLeashPosition") return "leash";
            if (name == "SwimRandom" || name == "SwimFigureEight"
                || name == "SwimInSchool" || name == "SwimInGroup"
                || name == "SwimCloseToTarget") return "idle";
            if (name == "ProtectFriendlyPlayer"
                || name == "ProtectCrashHome"
                || name == "SwimToFriend"
                || name == "TrivalveFollowPlayerAboveWater") return "follow";
            return "";
        }

        private static CreatureAction GetLastAction(Creature creature)
        {
            if (creature == null || LastActionField == null) return null;
            return LastActionField.GetValue(creature) as CreatureAction;
        }

        private static bool TryGetLeashPosition(Creature creature, out Vector3 value)
        {
            value = default(Vector3);
            if (creature == null || LeashPositionField == null) return false;
            object raw = LeashPositionField.GetValue(creature);
            if (!(raw is Vector3)) return false;
            value = (Vector3)raw;
            return !float.IsNaN(value.x) && !float.IsInfinity(value.x)
                && !float.IsNaN(value.y) && !float.IsInfinity(value.y)
                && !float.IsNaN(value.z) && !float.IsInfinity(value.z);
        }

        private static void SetLeashPosition(Creature creature, Vector3 value)
        {
            if (creature == null || LeashPositionField == null) return;
            LeashPositionField.SetValue(creature, value);
        }

        private static bool TryGetAggression(Creature creature, out float value)
        {
            value = 0f;
            if (creature == null || creature.Aggression == null
                || AggressionValueField == null) return false;
            object raw = AggressionValueField.GetValue(creature.Aggression);
            if (!(raw is float)) return false;
            value = (float)raw;
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private static void SetAggression(Creature creature, float value)
        {
            if (creature == null || creature.Aggression == null
                || AggressionValueField == null) return;
            AggressionValueField.SetValue(creature.Aggression, value);
        }

        private static string F(float value)
        {
            return value.ToString("R", CultureInfo.InvariantCulture);
        }
    }
}
