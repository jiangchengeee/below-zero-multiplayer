#if BZM_E2E
using System;
using System.Globalization;
using System.Reflection;
using BelowZeroMultiplayer.WorldState.Patches;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    internal static class CreatureAttackTestHarness
    {
        internal static string PickOwnedCandidate(Plugin plugin)
        {
            Creature[] creatures = Resources.FindObjectsOfTypeAll<Creature>();
            Creature best = null;
            float bestSize = -1f;
            for (int i = 0; i < creatures.Length; i++)
            {
                Creature creature = creatures[i];
                if (creature == null || !creature.gameObject.scene.IsValid()
                    || !creature.gameObject.activeInHierarchy
                    || creature.GetComponentInParent<Player>() != null
                    || creature.GetComponents<AttackLastTarget>().Length == 0)
                    continue;
                string uid = CreatureSimulationIdentity.Uid(creature);
                if (string.IsNullOrEmpty(uid)
                    || !plugin.IsLocalSimulationOwnerForTest("creature:" + uid))
                    continue;
                float size = 0f;
                try { size = creature.GetSize(); } catch { }
                if (best == null || size > bestSize)
                {
                    best = creature;
                    bestSize = size;
                }
            }
            if (best == null) return "";
            Vector3 p = best.transform.position;
            return CreatureSimulationIdentity.Uid(best) + "|" + best.name + "|"
                + R(bestSize) + "|" + R(p.x) + "|" + R(p.y) + "|" + R(p.z);
        }

        internal static string Prepare(
            string uid, string rawX, string rawY, string rawZ, bool force)
        {
            Creature creature = Find(uid);
            if (creature == null || Player.main == null) return "";
            float x, y, z;
            if (!float.TryParse(rawX, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out x)
                || !float.TryParse(rawY, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out y)
                || !float.TryParse(rawZ, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out z)) return "";
            Vector3 position = new Vector3(x, y, z);
            Vector3 near = position + Vector3.up * 0.5f
                - creature.transform.forward * 2.5f;
            Player.main.SetPosition(near, Player.main.transform.rotation);
            if (Player.main.liveMixin != null)
                Player.main.liveMixin.health = Player.main.liveMixin.maxHealth;
            CreatureAttackDiagnostics.Configure(uid);
            AttackLastTarget action = null;
            AttackLastTarget[] actions = creature.GetComponents<AttackLastTarget>();
            for (int i = 0; i < actions.Length; i++)
                if (actions[i] != null && actions[i].enabled) { action = actions[i]; break; }
            if (action == null) return "";
            bool started = action.ForceAttackTarget(Player.main.gameObject);
            if (!force)
            {
                return started ? "follower_started" : "follower_blocked";
            }
            return started ? "owner_started" : "owner_failed";
        }

        internal static string ProbeDamage(string uid)
        {
            Creature creature = Find(uid);
            if (creature == null || Player.main == null
                || Player.main.liveMixin == null) return "";
            float before = Player.main.liveMixin.health;
            Player.main.liveMixin.TakeDamage(
                1f, Player.main.transform.position, DamageType.Normal,
                creature.gameObject);
            return before.ToString("R", CultureInfo.InvariantCulture) + "|"
                + Player.main.liveMixin.health.ToString(
                    "R", CultureInfo.InvariantCulture);
        }

        internal static string Capture(Plugin plugin, string uid)
        {
            Creature creature = Find(uid);
            float health = -1f, maxHealth = -1f, creatureHealth = -1f;
            bool owner = plugin.IsLocalSimulationOwnerForTest("creature:" + uid);
            string action = "";
            if (Player.main != null && Player.main.liveMixin != null)
            {
                health = Player.main.liveMixin.health;
                maxHealth = Player.main.liveMixin.maxHealth;
            }
            if (creature != null)
            {
                LiveMixin live = creature.GetComponent<LiveMixin>();
                if (live != null) creatureHealth = live.health;
                FieldInfo field = typeof(Creature).GetField("lastAction",
                    BindingFlags.Instance | BindingFlags.Public
                    | BindingFlags.NonPublic);
                CreatureAction current = field != null
                    ? field.GetValue(creature) as CreatureAction : null;
                if (current != null) action = current.GetType().Name;
            }
            return "health=" + R(health) + ";max_health=" + R(maxHealth)
                + ";creature_health=" + R(creatureHealth)
                + ";local_owner=" + (owner ? "1" : "0")
                + ";action=" + action + ";"
                + CreatureAttackDiagnostics.Snapshot();
        }

        internal static string InjectMissingTarget(string uid)
        {
            Creature creature = Find(uid);
            if (creature == null) return "";
            AggressiveWhenSeeTarget[] behaviours =
                creature.GetComponents<AggressiveWhenSeeTarget>();
            for (int i = 0; i < behaviours.Length; i++)
            {
                AggressiveWhenSeeTarget behaviour = behaviours[i];
                if (behaviour == null || behaviour.lastTarget == null) continue;
                FieldInfo targetField = typeof(LastTarget).GetField(
                    "<target>k__BackingField",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo lockedField = typeof(LastTarget).GetField(
                    "<targetLocked>k__BackingField",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo aggressionField =
                    typeof(AggressionCreatureTrait).GetField(
                        "value", BindingFlags.Instance | BindingFlags.NonPublic);
                if (targetField == null || lockedField == null) continue;
                GameObject missing = new GameObject("BZM missing target");
                targetField.SetValue(behaviour.lastTarget, missing);
                lockedField.SetValue(behaviour.lastTarget, true);
                if (aggressionField != null && creature.Aggression != null)
                    aggressionField.SetValue(creature.Aggression, 0.9f);
                behaviour.enabled = false;
                UnityEngine.Object.Destroy(missing);
                AttackLastTarget[] attacks =
                    creature.GetComponents<AttackLastTarget>();
                for (int j = 0; j < attacks.Length; j++)
                    if (attacks[j] != null) attacks[j].enabled = false;
                return uid;
            }
            return "";
        }

        private static Creature Find(string uid)
        {
            UniqueIdentifier identifier;
            if (string.IsNullOrEmpty(uid)
                || !UniqueIdentifier.TryGetIdentifier(uid, out identifier)
                || identifier == null) return null;
            Creature creature = identifier.GetComponent<Creature>();
            return creature != null
                ? creature : identifier.GetComponentInParent<Creature>();
        }

        private static string R(float value)
        {
            return value.ToString("R", CultureInfo.InvariantCulture);
        }
    }
}
#endif
