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
            var pending = new PendingValue(domain, key, value, exists);
            if (TryApply(pending)) _pending.Remove(composite);
            else _pending[composite] = pending;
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
                if (TryApply(pending)) _pending.Remove(ready[i]);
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
            if (pending.Domain == StoryGoalDomain && StoryGoalManager.main == null) return false;
            if (pending.Domain == PdaLogDomain && !PDALog.initialized) return false;
            // A snapshot describes membership. Replaying native completion
            // events can grant rewards even for already-completed goals.
            RunApplying(delegate
            {
                switch (pending.Domain)
                {
                    case KnownTechDomain:
                        int rawTech;
                        if (!int.TryParse(pending.Key, NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out rawTech)) return;
                        TechType tech = (TechType)rawTech;
                        if (KnownTech.Contains(tech) == pending.Exists) return;
                        if (pending.Exists) KnownTech.Add(tech, false, false);
                        else KnownTech.Remove(tech);
                        break;
                    case StoryGoalDomain:
                        StoryGoalManager goals = StoryGoalManager.main;
                        if (goals.IsGoalComplete(pending.Key) == pending.Exists) return;
                        if (pending.Exists) goals.OnGoalComplete(pending.Key);
                        else goals.OnGoalReset(pending.Key);
                        break;
                    case PdaLogDomain:
                        if (PDALog.Contains(pending.Key) == pending.Exists) return;
                        if (pending.Exists) PDALog.Add(pending.Key, false);
                        else PDALog.Remove(pending.Key);
                        break;
                    case EncyclopediaDomain:
                        if (PDAEncyclopedia.ContainsEntry(pending.Key) == pending.Exists) return;
                        if (pending.Exists) PDAEncyclopedia.Add(pending.Key, false, false);
                        else PDAEncyclopedia.Remove(pending.Key);
                        break;
                }
            });
            return true;
        }

        private bool TryApply(PendingValue pending)
        {
            if (pending.Domain == TimeDomain) return ApplyTime(pending);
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
