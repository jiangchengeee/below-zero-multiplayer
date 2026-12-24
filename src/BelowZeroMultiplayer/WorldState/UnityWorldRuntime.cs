using System;
using System.Collections.Generic;
using System.Globalization;
using BelowZeroMultiplayer.WorldSync.Core;
using Story;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Reads game-specific runtime/progress state into map domains and applies
    /// host values. No ordering or networking decisions live here.
    /// </summary>
    internal sealed class UnityWorldRuntime : IReplicatedMapWorld
    {
        internal const string TimeDomain = "runtime.time";
        internal const string BaseDomain = "runtime.base";
        internal const string FireDomain = "runtime.fire";
        internal const string CreatureDomain = "runtime.creature";
        internal const string KnownTechDomain = "progress.known-tech";
        internal const string StoryGoalDomain = "progress.story-goal";
        internal const string PdaLogDomain = "progress.pda-log";
        internal const string EncyclopediaDomain = "progress.encyclopedia";

        private readonly Dictionary<string, PendingValue> _pending =
            new Dictionary<string, PendingValue>(StringComparer.Ordinal);
        private int _applying;

        public Dictionary<string, string> ReadDomain(string domain)
        {
            try
            {
                switch (domain)
                {
                    case TimeDomain: return ReadTime();
                    case BaseDomain: return ReadBases();
                    case FireDomain: return ReadFires();
                    case CreatureDomain: return ReadCreatures();
                    case KnownTechDomain: return ReadKnownTech();
                    case StoryGoalDomain: return ReadStoryGoals();
                    case PdaLogDomain: return ReadPdaLog();
                    case EncyclopediaDomain: return ReadEncyclopedia();
                    default: return new Dictionary<string, string>();
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-RUNTIME 读取 " + domain + " 失败: " + e.Message);
                return new Dictionary<string, string>();
            }
        }

        public void Apply(string domain, string key, string value, bool exists)
        {
            string composite = domain + "|" + key;
            _pending[composite] = new PendingValue(domain, key, value, exists);
            TryApply(composite, _pending[composite]);
        }

        public void FlushPending()
        {
            if (_pending.Count == 0) return;
            List<string> ready = null;
            foreach (string key in _pending.Keys)
            {
                if (ready == null) ready = new List<string>();
                ready.Add(key);
            }
            for (int i = 0; i < ready.Count; i++)
            {
                PendingValue pending;
                if (!_pending.TryGetValue(ready[i], out pending)) continue;
                if (TryApply(ready[i], pending)) _pending.Remove(ready[i]);
            }
        }

        public void ResetSession()
        {
            _pending.Clear();
        }

        // ------------------------------------------------------------------
        // Time
        // ------------------------------------------------------------------

        private Dictionary<string, string> ReadTime()
        {
            Dictionary<string, string> result = new Dictionary<string, string>();
            DayNightCycle cycle = DayNightCycle.main;
            if (cycle == null) return result;
            result["world"] = F(cycle.timePassedAsDouble) + "|" + F(cycle.dayNightSpeed);
            return result;
        }

        private bool ApplyTime(PendingValue pending)
        {
            if (!pending.Exists) return true;
            DayNightCycle cycle = DayNightCycle.main;
            if (cycle == null) return false;
            string[] p = pending.Value.Split('|');
            double time;
            if (p.Length != 2 || !double.TryParse(p[0], NumberStyles.Float,
                CultureInfo.InvariantCulture, out time)) return true;
            RunApplying(delegate { cycle.timePassedAsDouble = time; });
            return true;
        }

        // ------------------------------------------------------------------
        // Base runtime: power, structural health, hull strength, flooding
        // ------------------------------------------------------------------

        private Dictionary<string, string> ReadBases()
        {
            Dictionary<string, string> result = new Dictionary<string, string>();
            Base[] bases = Resources.FindObjectsOfTypeAll<Base>();
            for (int i = 0; i < bases.Length; i++)
            {
                Base b = bases[i];
                if (b == null || !b.gameObject.scene.IsValid()) continue;
                UniqueIdentifier ui = b.GetComponent<UniqueIdentifier>();
                if (ui == null) ui = b.GetComponentInParent<UniqueIdentifier>();
                if (ui == null || string.IsNullOrEmpty(ui.Id)) continue;

                BasePowerRelay relay = b.GetComponent<BasePowerRelay>();
                LiveMixin live = b.GetComponent<LiveMixin>();
                BaseHullStrength hull = b.GetComponent<BaseHullStrength>();
                BaseFloodSim flood = b.GetComponent<BaseFloodSim>();
                string value = F(relay != null ? relay.GetPower() : 0f) + "|"
                    + F(relay != null ? relay.GetMaxPower() : 0f) + "|"
                    + F(live != null ? live.GetHealthFraction() : 1f) + "|"
                    + F(hull != null ? hull.GetTotalStrength() : 0f) + "|"
                    + (flood != null && flood.tIsLeaking() ? "1" : "0");
                result[ui.Id] = value;
            }
            return result;
        }

        private bool ApplyBase(PendingValue pending)
        {
            Base b = ResolveBase(pending.Key);
            if (b == null) return false;
            if (!pending.Exists) return true;
            string[] p = pending.Value.Split('|');
            if (p.Length < 5) return true;
            float power, maxPower, healthFraction, hull;
            if (!float.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out power)
                || !float.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out maxPower)
                || !float.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out healthFraction)
                || !float.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out hull))
                return true;

            RunApplying(delegate
            {
                BasePowerRelay relay = b.GetComponent<BasePowerRelay>();
                if (relay != null && maxPower > 0f)
                {
                    float modified;
                    relay.ModifyPower(power - relay.GetPower(), out modified);
                }

                LiveMixin live = b.GetComponent<LiveMixin>();
                if (live != null && live.maxHealth > 0f)
                {
                    float target = Mathf.Clamp01(healthFraction) * live.maxHealth;
                    float current = live.health;
                    if (target < current - 0.01f)
                        live.TakeDamage(current - target, b.transform.position, DamageType.Normal);
                    else if (target > current + 0.01f)
                        live.AddHealth(target - current);
                    if (Mathf.Abs(live.health - target) > 0.001f) live.health = target;
                    if (target > current)
                        b.gameObject.SendMessage("OnRepair", live.GetHealthFraction(),
                            SendMessageOptions.DontRequireReceiver);
                }
            });
            return true;
        }

        private static Base ResolveBase(string uid)
        {
            UniqueIdentifier ui;
            if (!UniqueIdentifier.TryGetIdentifier(uid, out ui) || ui == null) return null;
            Base b = ui.GetComponent<Base>();
            if (b == null) b = ui.GetComponentInParent<Base>();
            if (b == null) b = ui.GetComponentInChildren<Base>(true);
            return b;
        }

        // ------------------------------------------------------------------
        // Fires: stable hierarchy key under the nearest persistent owner
        // ------------------------------------------------------------------

        private static Dictionary<string, string> ReadFires()
        {
            Dictionary<string, string> result = new Dictionary<string, string>();
            Fire[] fires = Resources.FindObjectsOfTypeAll<Fire>();
            for (int i = 0; i < fires.Length; i++)
            {
                Fire fire = fires[i];
                if (fire == null || fire.livemixin == null
                    || !fire.gameObject.scene.IsValid()) continue;
                string key = FireKey(fire);
                if (string.IsNullOrEmpty(key)) continue;
                result[key] = F(fire.livemixin.GetHealthFraction()) + "|"
                    + (fire.IsExtinguished() ? "0" : "1");
            }
            return result;
        }

        private static string FireKey(Fire fire)
        {
            UniqueIdentifier owner = fire.GetComponentInParent<UniqueIdentifier>();
            if (owner == null || string.IsNullOrEmpty(owner.Id)) return "";
            System.Text.StringBuilder path = new System.Text.StringBuilder();
            Transform current = fire.transform;
            Transform root = owner.transform;
            while (current != null && current != root)
            {
                if (path.Length > 0) path.Insert(0, '.');
                path.Insert(0, current.GetSiblingIndex().ToString(
                    CultureInfo.InvariantCulture));
                current = current.parent;
            }
            return "fire:" + owner.Id + ":" + path;
        }

        private bool ApplyFire(PendingValue pending)
        {
            Dictionary<string, Fire> fires = new Dictionary<string, Fire>(StringComparer.Ordinal);
            Fire[] all = Resources.FindObjectsOfTypeAll<Fire>();
            for (int i = 0; i < all.Length; i++)
            {
                string key = FireKey(all[i]);
                if (!string.IsNullOrEmpty(key)) fires[key] = all[i];
            }
            Fire fire;
            if (!fires.TryGetValue(pending.Key, out fire) || fire == null) return false;
            RunApplying(delegate
            {
                if (!pending.Exists)
                {
                    if (!fire.IsExtinguished())
                        fire.Douse(fire.livemixin.health + 1f);
                    return;
                }
                string[] p = pending.Value.Split('|');
                float fraction;
                if (p.Length < 2 || !float.TryParse(p[0], NumberStyles.Float,
                    CultureInfo.InvariantCulture, out fraction)) return;
                bool alive = p[1] == "1";
                float target = alive
                    ? Mathf.Clamp01(fraction) * fire.livemixin.maxHealth : 0f;
                float current = fire.livemixin.health;
                if (target < current)
                {
                    fire.Douse(current - target);
                }
                else if (target > current)
                {
                    fire.livemixin.health = target;
                    fire.Douse(0f);
                }
            });
            return true;
        }

        // ------------------------------------------------------------------
        // Persistent known tech / story goals / PDA collections
        // ------------------------------------------------------------------

        private static Dictionary<string, string> ReadKnownTech()
        {
            Dictionary<string, string> result = new Dictionary<string, string>();
            foreach (TechType tech in KnownTech.GetTech())
                result[((int)tech).ToString(CultureInfo.InvariantCulture)] = "1";
            return result;
        }

        private static Dictionary<string, string> ReadStoryGoals()
        {
            Dictionary<string, string> result = new Dictionary<string, string>();
            StoryGoalManager manager = StoryGoalManager.main;
            if (manager == null) return result;
            foreach (string goal in manager.completedGoals) result[goal] = "1";
            return result;
        }

        private static Dictionary<string, string> ReadPdaLog()
        {
            Dictionary<string, string> result = new Dictionary<string, string>();
            if (!PDALog.initialized) return result;
            foreach (KeyValuePair<string, PDALog.Entry> pair in PDALog.GetEntries(true))
                result[pair.Key] = "1";
            return result;
        }

        private static Dictionary<string, string> ReadEncyclopedia()
        {
            Dictionary<string, string> result = new Dictionary<string, string>();
            Dictionary<string, PDAEncyclopedia.Entry>.Enumerator entries =
                PDAEncyclopedia.GetEntries();
            while (entries.MoveNext()) result[entries.Current.Key] = "1";
            return result;
        }

        private bool ApplyProgress(PendingValue pending)
        {
            RunApplying(delegate
            {
                switch (pending.Domain)
                {
                    case KnownTechDomain:
                        int rawTech;
                        if (!int.TryParse(pending.Key, NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out rawTech)) return;
                        TechType tech = (TechType)rawTech;
                        if (pending.Exists) KnownTech.Add(tech, false, false);
                        else KnownTech.Remove(tech);
                        break;
                    case StoryGoalDomain:
                        StoryGoalManager goals = StoryGoalManager.main;
                        if (goals == null) return;
                        if (pending.Exists) goals.OnGoalComplete(pending.Key);
                        else goals.OnGoalReset(pending.Key);
                        break;
                    case PdaLogDomain:
                        if (pending.Exists) PDALog.Add(pending.Key, false);
                        else PDALog.Remove(pending.Key);
                        break;
                    case EncyclopediaDomain:
                        if (pending.Exists) PDAEncyclopedia.Add(pending.Key, false, false);
                        else PDAEncyclopedia.Remove(pending.Key);
                        break;
                }
            });
            return true;
        }

        // ------------------------------------------------------------------
        // Living creature health / death
        // ------------------------------------------------------------------

        private static Dictionary<string, string> ReadCreatures()
        {
            Dictionary<string, string> result = new Dictionary<string, string>();
            Creature[] creatures = Resources.FindObjectsOfTypeAll<Creature>();
            for (int i = 0; i < creatures.Length; i++)
            {
                Creature creature = creatures[i];
                if (creature == null || !creature.gameObject.scene.IsValid()
                    || creature.GetComponentInParent<Player>() != null) continue;
                UniqueIdentifier ui = creature.GetComponent<UniqueIdentifier>();
                LiveMixin live = creature.GetComponent<LiveMixin>();
                if (ui == null || string.IsNullOrEmpty(ui.Id) || live == null) continue;
                result[ui.Id] = F(live.health) + "|" + F(live.maxHealth) + "|"
                    + (live.IsAlive() ? "1" : "0");
            }
            return result;
        }

        private bool ApplyCreature(PendingValue pending)
        {
            UniqueIdentifier ui;
            if (!UniqueIdentifier.TryGetIdentifier(pending.Key, out ui) || ui == null) return false;
            LiveMixin live = ui.GetComponent<LiveMixin>();
            if (live == null) live = ui.GetComponentInChildren<LiveMixin>(true);
            if (live == null) return false;
            if (!pending.Exists) return true;
            string[] p = pending.Value.Split('|');
            float health, maxHealth;
            if (p.Length < 3
                || !float.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out health)
                || !float.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out maxHealth))
                return true;

            RunApplying(delegate
            {
                bool alive = p[2] == "1";
                if (!alive)
                {
                    if (live.IsAlive()) live.Kill();
                    return;
                }
                if (health > live.health + 0.01f) live.AddHealth(health - live.health);
                else if (health < live.health - 0.01f)
                    live.TakeDamage(live.health - health, live.transform.position, DamageType.Normal);
                if (Mathf.Abs(live.health - health) > 0.001f) live.health = health;
            });
            return true;
        }

        private bool TryApply(string composite, PendingValue pending)
        {
            if (pending.Domain == TimeDomain) return ApplyTime(pending);
            if (pending.Domain == BaseDomain) return ApplyBase(pending);
            if (pending.Domain == FireDomain) return ApplyFire(pending);
            if (pending.Domain == CreatureDomain) return ApplyCreature(pending);
            return ApplyProgress(pending);
        }

        private void RunApplying(Action action)
        {
            _applying++;
            try { action(); }
            finally { _applying--; }
        }

        private static string F(double value)
        {
            return value.ToString("R", CultureInfo.InvariantCulture);
        }

        private sealed class PendingValue
        {
            public readonly string Domain;
            public readonly string Key;
            public readonly string Value;
            public readonly bool Exists;
            public PendingValue(string domain, string key, string value, bool exists)
            {
                Domain = domain; Key = key; Value = value ?? ""; Exists = exists;
            }
        }
    }
}
