using System;
using System.Collections.Generic;
using System.Globalization;
using BelowZeroMultiplayer.WorldState.Patches;
using HarmonyLib;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Runtime state for independent base machines. Moonpool docking and the
    /// control room intentionally reuse vehicle/base-runtime authority instead
    /// of publishing duplicate derived state.
    /// </summary>
    internal sealed class UnityBaseMachineWorld
    {
        private static readonly System.Reflection.FieldInfo CraftLastTime =
            AccessTools.Field(typeof(CrafterLogic), "lastTime");
        private static readonly System.Reflection.MethodInfo NotifyProgress =
            AccessTools.Method(typeof(CrafterLogic), "NotifyProgress");
        private readonly SimulationOwnershipReplication _simulations;

        public UnityBaseMachineWorld(
            SimulationOwnershipReplication simulations)
        {
            _simulations = simulations;
        }

        public void Capture(
            List<DurableEntityObservation> result, bool requireAuthority)
        {
            FiltrationMachine[] filters =
                Resources.FindObjectsOfTypeAll<FiltrationMachine>();
            for (int i = 0; i < filters.Length; i++)
                CaptureFiltration(result, filters[i], requireAuthority);

            Fabricator[] fabricators = Resources.FindObjectsOfTypeAll<Fabricator>();
            for (int i = 0; i < fabricators.Length; i++)
                CaptureFabricator(result, fabricators[i], requireAuthority);

            BaseBioReactor[] bio = Resources.FindObjectsOfTypeAll<BaseBioReactor>();
            for (int i = 0; i < bio.Length; i++)
                CaptureReactor(result, bio[i], "bioreactor", bio[i] != null
                    ? bio[i]._toConsume : 0f, requireAuthority);

            BaseNuclearReactor[] nuclear =
                Resources.FindObjectsOfTypeAll<BaseNuclearReactor>();
            for (int i = 0; i < nuclear.Length; i++)
                CaptureReactor(result, nuclear[i], "nuclearreactor",
                    nuclear[i] != null ? nuclear[i]._toConsume : 0f,
                    requireAuthority);
        }

        public bool Apply(
            string uid, IDictionary<string, string> fields, bool present)
        {
            if (!present || fields == null) return true;
            Component machine = Find(uid);
            if (machine == null) return false;
            string kind;
            fields.TryGetValue("kind", out kind);
            if (machine is FiltrationMachine)
            {
                ApplyFloat(fields, "water_time", delegate(float value)
                {
                    ((FiltrationMachine)machine).timeRemainingWater = value;
                });
                ApplyFloat(fields, "salt_time", delegate(float value)
                {
                    ((FiltrationMachine)machine).timeRemainingSalt = value;
                });
                return string.IsNullOrEmpty(kind) || kind == "filtration";
            }
            if (machine is BaseBioReactor)
            {
                ApplyFloat(fields, "consume", delegate(float value)
                {
                    ((BaseBioReactor)machine)._toConsume = value;
                });
                return string.IsNullOrEmpty(kind) || kind == "bioreactor";
            }
            if (machine is BaseNuclearReactor)
            {
                ApplyFloat(fields, "consume", delegate(float value)
                {
                    ((BaseNuclearReactor)machine)._toConsume = value;
                });
                return string.IsNullOrEmpty(kind) || kind == "nuclearreactor";
            }
            Fabricator fabricator = machine as Fabricator;
            if (fabricator != null) return ApplyFabricator(fabricator, fields);
            return false;
        }

        internal static string CrafterUid(CrafterLogic logic)
        {
            if (logic == null) return "";
            Fabricator fabricator = logic.GetComponentInParent<Fabricator>();
            if (fabricator == null) return "";
            return UnityDurableEntityWorld.BaseComponentKey(
                fabricator, "basemachine", "fabricator");
        }

        internal static string FiltrationUid(FiltrationMachine machine)
        {
            return machine == null ? ""
                : UnityDurableEntityWorld.BaseComponentKey(
                    machine, "basemachine", "filtration");
        }

        internal static string ReactorUid(Component machine)
        {
            if (machine is BaseBioReactor)
                return UnityDurableEntityWorld.BaseComponentKey(
                    machine, "basemachine", "bioreactor");
            if (machine is BaseNuclearReactor)
                return UnityDurableEntityWorld.BaseComponentKey(
                    machine, "basemachine", "nuclearreactor");
            return "";
        }

        private void CaptureFiltration(
            List<DurableEntityObservation> result, FiltrationMachine machine,
            bool requireAuthority)
        {
            if (!Active(machine)) return;
            string uid = FiltrationUid(machine);
            if (string.IsNullOrEmpty(uid)
                || (requireAuthority
                    && !_simulations.CanAuthor("basemachine:" + uid))) return;
            DurableEntityObservation entity =
                Observation("basemachine", uid, machine.transform.position);
            entity.Fields["kind"] = "filtration";
            entity.Fields["water_time"] = F(machine.timeRemainingWater);
            entity.Fields["salt_time"] = F(machine.timeRemainingSalt);
            result.Add(entity);
        }

        private void CaptureFabricator(
            List<DurableEntityObservation> result, Fabricator fabricator,
            bool requireAuthority)
        {
            if (!Active(fabricator) || fabricator.crafterLogic == null) return;
            string uid = CrafterUid(fabricator.crafterLogic);
            if (string.IsNullOrEmpty(uid)
                || (requireAuthority
                    && !_simulations.CanAuthor("basemachine:" + uid))) return;
            DurableEntityObservation entity = Observation(
                "basemachine", uid, fabricator.transform.position);
            entity.Fields["kind"] = "fabricator";
            CrafterLogic logic = fabricator.crafterLogic;
            TechType recipe = logic.currentTechType;
            if (recipe == TechType.None)
            {
                entity.Fields["recipe"] = "-1";
                entity.Fields["in_progress"] = "0";
            }
            else
            {
                entity.Fields["recipe"] = ((int)recipe).ToString(
                    CultureInfo.InvariantCulture);
                entity.Fields["in_progress"] = logic.inProgress ? "1" : "0";
                entity.Fields["progress"] = F(Mathf.Clamp01(logic.progress));
                entity.Fields["craft_duration"] = F(Mathf.Max(
                    0f, logic.timeCraftingEnd - logic.timeCraftingBegin));
                entity.Fields["num_crafted"] = logic.numCrafted.ToString(
                    CultureInfo.InvariantCulture);
            }
            result.Add(entity);
        }

        private void CaptureReactor(
            List<DurableEntityObservation> result, Component machine,
            string kind, float consume, bool requireAuthority)
        {
            if (!Active(machine)) return;
            string uid = ReactorUid(machine);
            if (string.IsNullOrEmpty(uid)
                || (requireAuthority
                    && !_simulations.CanAuthor("basemachine:" + uid))) return;
            DurableEntityObservation entity =
                Observation("basemachine", uid, machine.transform.position);
            entity.Fields["kind"] = kind;
            entity.Fields["consume"] = F(consume);
            result.Add(entity);
        }

        private static bool ApplyFabricator(
            Fabricator fabricator, IDictionary<string, string> fields)
        {
            CrafterLogic logic = fabricator.crafterLogic;
            if (logic == null) return false;
            string raw;
            int recipe;
            if (!fields.TryGetValue("recipe", out raw)
                || !int.TryParse(raw, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out recipe))
                return true;
            if (recipe < 0)
            {
                BaseMachineActivity.ClearRemote(logic);
                logic.ResetCrafter();
                return true;
            }
            BaseMachineActivity.MarkRemote(logic);
            float progress = 0f, duration = 0f;
            if (fields.TryGetValue("progress", out raw))
                float.TryParse(raw, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out progress);
            if (fields.TryGetValue("craft_duration", out raw))
                float.TryParse(raw, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out duration);
            int crafted = 0;
            if (fields.TryGetValue("num_crafted", out raw))
                int.TryParse(raw, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out crafted);
            float remaining = Mathf.Max(0f, duration * (1f - Mathf.Clamp01(progress)));
            logic.craftingTechType = (TechType)recipe;
            logic.linkedIndex = -1;
            logic.numCrafted = Mathf.Max(0, crafted);
            float worldTime = DayNightCycle.main != null
                ? DayNightCycle.main.timePassedAsFloat : Time.time;
            logic.timeCraftingBegin = worldTime
                - Mathf.Clamp01(progress) * duration;
            logic.timeCraftingEnd = worldTime + remaining;
            if (CraftLastTime != null)
                CraftLastTime.SetValue(logic,
                    DayNightCycle.main != null
                        ? DayNightCycle.main.timePassed : (double)Time.time);
            if (NotifyProgress != null)
                NotifyProgress.Invoke(logic, new object[] { Mathf.Clamp01(progress) });
            return true;
        }

        private static Component Find(string uid)
        {
            FiltrationMachine[] filters =
                Resources.FindObjectsOfTypeAll<FiltrationMachine>();
            for (int i = 0; i < filters.Length; i++)
                if (FiltrationUid(filters[i]) == uid) return filters[i];
            Fabricator[] fabricators = Resources.FindObjectsOfTypeAll<Fabricator>();
            for (int i = 0; i < fabricators.Length; i++)
                if (fabricators[i] != null
                    && CrafterUid(fabricators[i].crafterLogic) == uid)
                    return fabricators[i];
            BaseBioReactor[] bio = Resources.FindObjectsOfTypeAll<BaseBioReactor>();
            for (int i = 0; i < bio.Length; i++)
                if (ReactorUid(bio[i]) == uid) return bio[i];
            BaseNuclearReactor[] nuclear =
                Resources.FindObjectsOfTypeAll<BaseNuclearReactor>();
            for (int i = 0; i < nuclear.Length; i++)
                if (ReactorUid(nuclear[i]) == uid) return nuclear[i];
            return null;
        }

        private static void ApplyFloat(
            IDictionary<string, string> fields, string key, Action<float> setter)
        {
            string raw;
            float value;
            if (!fields.TryGetValue(key, out raw)
                || !float.TryParse(raw, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out value)
                || float.IsNaN(value) || float.IsInfinity(value)) return;
            setter(value);
        }

        private static bool Active(Component component)
        {
            return component != null && component.gameObject.scene.IsValid()
                && component.gameObject.activeInHierarchy;
        }

        private static DurableEntityObservation Observation(
            string kind, string uid, Vector3 position)
        {
            return new DurableEntityObservation
            {
                Kind = kind, Uid = uid, Position = position,
                Active = true, Present = true,
            };
        }

        private static string F(float value)
        {
            return Mathf.Max(0f, value).ToString(
                "R", CultureInfo.InvariantCulture);
        }
    }
}
