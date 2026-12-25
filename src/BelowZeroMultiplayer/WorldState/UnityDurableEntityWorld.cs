using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>Unity capture/apply adapter for durable field entities.</summary>
    internal sealed class UnityDurableEntityWorld
    {
        private readonly Plugin _plugin;

        public UnityDurableEntityWorld(Plugin plugin)
        {
            _plugin = plugin;
        }

        public List<DurableEntityObservation> CaptureAll()
        {
            List<DurableEntityObservation> result = new List<DurableEntityObservation>();
            CaptureBaseRuntime(result);
            CaptureFires(result);
            CaptureCreatures(result);
            CaptureVehicles(result);
            return result;
        }

        public DurableEntityObservation CaptureOne(string kind, string uid)
        {
            List<DurableEntityObservation> all = CaptureAll();
            for (int i = 0; i < all.Count; i++)
                if (all[i].Kind == kind && all[i].Uid == uid) return all[i];
            return null;
        }

        public bool Apply(
            string kind, string uid, IDictionary<string, string> fields, bool present)
        {
            try
            {
                switch (kind)
                {
                    case "baseruntime": return ApplyBaseRuntime(uid, fields, present);
                    case "fire": return ApplyFire(uid, fields, present);
                    case "creature": return ApplyCreature(uid, fields, present);
                    case "vehicle":
                        return present && _plugin.ApplyDurableVehicleState(uid, fields);
                    case "worlditem":
                        return _plugin.ApplyDurableWorldItem(uid, present, fields);
                    default:
                        return true;
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-ENTITY 应用失败 " + kind + "/" + uid
                    + ": " + e.Message);
                return false;
            }
        }

        private static void CaptureBaseRuntime(List<DurableEntityObservation> result)
        {
            Base[] bases = UnityEngine.Object.FindObjectsOfType<Base>();
            for (int i = 0; i < bases.Length; i++)
            {
                Base b = bases[i];
                if (b == null || b.isGhost || !b.gameObject.activeInHierarchy) continue;
                string uid = UnityBaseWorld.BaseKey(b);
                if (string.IsNullOrEmpty(uid)) continue;
                BasePowerRelay relay = b.GetComponent<BasePowerRelay>();
                LiveMixin live = b.GetComponent<LiveMixin>();
                BaseHullStrength hull = b.GetComponent<BaseHullStrength>();
                BaseFloodSim flood = b.GetComponent<BaseFloodSim>();
                DurableEntityObservation entity = New("baseruntime", uid, b.transform.position);
                entity.Fields["power"] = F(relay != null ? relay.GetPower() : 0f);
                entity.Fields["maxpower"] = F(relay != null ? relay.GetMaxPower() : 0f);
                entity.Fields["health"] = F(live != null && live.maxHealth > 0f
                    ? live.health / live.maxHealth : 1f);
                entity.Fields["hull"] = F(hull != null ? hull.GetTotalStrength() : 0f);
                entity.Fields["leaking"] = flood != null && flood.tIsLeaking() ? "1" : "0";
                result.Add(entity);
            }
        }

        private static void CaptureFires(List<DurableEntityObservation> result)
        {
            Fire[] fires = Resources.FindObjectsOfTypeAll<Fire>();
            for (int i = 0; i < fires.Length; i++)
            {
                Fire fire = fires[i];
                if (fire == null || fire.livemixin == null || !fire.gameObject.scene.IsValid()
                    || !fire.gameObject.activeInHierarchy) continue;
                string uid = FireKey(fire);
                if (string.IsNullOrEmpty(uid)) continue;
                DurableEntityObservation entity = New("fire", uid, fire.transform.position);
                float health = fire.livemixin.maxHealth > 0f
                    ? fire.livemixin.health / fire.livemixin.maxHealth : 0f;
                entity.Fields["health"] = F(Mathf.Clamp01(health));
                entity.Fields["active"] = fire.IsExtinguished() ? "0" : "1";
                result.Add(entity);
            }
        }

        private static void CaptureCreatures(List<DurableEntityObservation> result)
        {
            Creature[] creatures = Resources.FindObjectsOfTypeAll<Creature>();
            for (int i = 0; i < creatures.Length; i++)
            {
                Creature creature = creatures[i];
                if (creature == null || !creature.gameObject.scene.IsValid()
                    || !creature.gameObject.activeInHierarchy
                    || creature.GetComponentInParent<Player>() != null) continue;
                UniqueIdentifier ui = creature.GetComponent<UniqueIdentifier>();
                LiveMixin live = creature.GetComponent<LiveMixin>();
                if (ui == null || string.IsNullOrEmpty(ui.Id) || live == null) continue;
                DurableEntityObservation entity = New(
                    "creature", ui.Id, creature.transform.position);
                entity.Fields["health"] = F(live.maxHealth > 0f
                    ? Mathf.Clamp01(live.health / live.maxHealth) : 0f);
                entity.Fields["maxhealth"] = F(Math.Max(1f, live.maxHealth));
                entity.Fields["dead"] = live.IsAlive() ? "0" : "1";
                result.Add(entity);
            }
        }

        private void CaptureVehicles(List<DurableEntityObservation> result)
        {
            Dictionary<string, UniqueIdentifier> vehicles =
                new Dictionary<string, UniqueIdentifier>(StringComparer.Ordinal);
            SeaTruckSegment[] trucks = UnityEngine.Object.FindObjectsOfType<SeaTruckSegment>();
            for (int i = 0; i < trucks.Length; i++)
                AddVehicle(vehicles, trucks[i] != null ? trucks[i].transform : null);
            Exosuit[] exos = UnityEngine.Object.FindObjectsOfType<Exosuit>();
            for (int i = 0; i < exos.Length; i++)
                AddVehicle(vehicles, exos[i] != null ? exos[i].transform : null);
            Hoverbike[] bikes = UnityEngine.Object.FindObjectsOfType<Hoverbike>();
            for (int i = 0; i < bikes.Length; i++)
                AddVehicle(vehicles, bikes[i] != null ? bikes[i].transform : null);

            foreach (KeyValuePair<string, UniqueIdentifier> pair in vehicles)
            {
                UniqueIdentifier ui = pair.Value;
                if (ui == null || string.IsNullOrEmpty(pair.Key)) continue;
                DurableEntityObservation entity = New(
                    "vehicle", pair.Key, ui.transform.position);
                LiveMixin live = ui.GetComponent<LiveMixin>();
                if (live == null) live = ui.GetComponentInParent<LiveMixin>();
                float health = live != null && live.maxHealth > 0f
                    ? Mathf.Clamp01(live.health / live.maxHealth) : 1f;
                float power = VehiclePowerFraction(ui);
                Dockable dock = ui.GetComponent<Dockable>();
                if (dock == null) dock = ui.GetComponentInParent<Dockable>();
                entity.Fields["health"] = F(health);
                entity.Fields["power"] = F(power);
                entity.Fields["docked"] = dock != null && dock.isDocked ? "1" : "0";
                if (!_plugin.IsVehicleBeingDrivenForDurable(pair.Key))
                {
                    Vector3 p = ui.transform.position;
                    Quaternion q = ui.transform.rotation;
                    entity.Fields["x"] = F(p.x);
                    entity.Fields["y"] = F(p.y);
                    entity.Fields["z"] = F(p.z);
                    entity.Fields["qx"] = F(q.x);
                    entity.Fields["qy"] = F(q.y);
                    entity.Fields["qz"] = F(q.z);
                    entity.Fields["qw"] = F(q.w);
                }
                result.Add(entity);
            }
        }

        private static void AddVehicle(
            Dictionary<string, UniqueIdentifier> vehicles, Transform transform)
        {
            if (transform == null) return;
            UniqueIdentifier ui = transform.GetComponent<UniqueIdentifier>();
            if (ui == null) ui = transform.GetComponentInParent<UniqueIdentifier>();
            if (ui != null && !string.IsNullOrEmpty(ui.Id)) vehicles[ui.Id] = ui;
        }

        private static float VehiclePowerFraction(UniqueIdentifier ui)
        {
            try
            {
                Exosuit exo = ui.GetComponent<Exosuit>();
                if (exo != null)
                {
                    float h, p, t;
                    exo.GetHUDValues(out h, out p, out t);
                    return Mathf.Clamp01(p);
                }
                Hoverbike hb = ui.GetComponent<Hoverbike>();
                if (hb != null)
                {
                    float h, p;
                    hb.GetHUDValues(out h, out p);
                    return Mathf.Clamp01(p);
                }
                SeaTruckSegment sg = ui.GetComponent<SeaTruckSegment>();
                if (sg != null)
                {
                    PowerRelay relay = sg.motor != null && sg.motor.relay != null
                        ? sg.motor.relay : sg.relay;
                    if (relay != null && relay.GetMaxPower() > 0.001f)
                        return Mathf.Clamp01(relay.GetPower() / relay.GetMaxPower());
                }
            }
            catch { }
            return 1f;
        }

        private static bool ApplyBaseRuntime(
            string uid, IDictionary<string, string> fields, bool present)
        {
            Base b = UnityBaseWorld.FindBase(uid);
            if (b == null) return false;
            if (!present) return true;
            float power, health;
            if (fields.TryGetValue("power", out string raw)
                && float.TryParse(raw, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out power))
            {
                BasePowerRelay relay = b.GetComponent<BasePowerRelay>();
                if (relay != null)
                {
                    float modified;
                    relay.ModifyPower(power - relay.GetPower(), out modified);
                }
            }
            if (fields.TryGetValue("health", out raw)
                && float.TryParse(raw, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out health))
            {
                LiveMixin live = b.GetComponent<LiveMixin>();
                if (live != null && live.maxHealth > 0f)
                {
                    float target = Mathf.Clamp01(health) * live.maxHealth;
                    if (target < live.health - 0.01f)
                        live.TakeDamage(live.health - target, b.transform.position, DamageType.Normal);
                    else if (target > live.health + 0.01f)
                        live.AddHealth(target - live.health);
                    live.health = target;
                }
            }
            return true;
        }

        private static bool ApplyFire(
            string uid, IDictionary<string, string> fields, bool present)
        {
            Fire[] all = Resources.FindObjectsOfTypeAll<Fire>();
            Fire fire = null;
            for (int i = 0; i < all.Length; i++)
                if (all[i] != null && FireKey(all[i]) == uid) { fire = all[i]; break; }
            if (fire == null || fire.livemixin == null) return false;
            if (!present || (fields.TryGetValue("active", out string active) && active == "0"))
            {
                if (!fire.IsExtinguished()) fire.Douse(fire.livemixin.health + 1f);
                return true;
            }
            float fraction;
            if (fields.TryGetValue("health", out string raw)
                && float.TryParse(raw, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out fraction))
            {
                float target = Mathf.Clamp01(fraction) * fire.livemixin.maxHealth;
                fire.livemixin.health = target;
            }
            return true;
        }

        private static bool ApplyCreature(
            string uid, IDictionary<string, string> fields, bool present)
        {
            UniqueIdentifier ui;
            if (!UniqueIdentifier.TryGetIdentifier(uid, out ui) || ui == null)
                return false;
            LiveMixin live = ui.GetComponent<LiveMixin>();
            if (live == null) live = ui.GetComponentInChildren<LiveMixin>(true);
            if (live == null) return false;
            if (!present || (fields.TryGetValue("dead", out string dead) && dead == "1"))
            {
                if (live.IsAlive()) live.Kill();
                return true;
            }
            float fraction;
            if (fields.TryGetValue("health", out string raw)
                && float.TryParse(raw, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out fraction))
            {
                float target = Mathf.Clamp01(fraction) * live.maxHealth;
                if (target < live.health)
                    live.TakeDamage(live.health - target, live.transform.position, DamageType.Normal);
                else if (target > live.health)
                    live.AddHealth(target - live.health);
                live.health = target;
            }
            return true;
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

        private static DurableEntityObservation New(
            string kind, string uid, Vector3 position)
        {
            return new DurableEntityObservation
            {
                Kind = kind,
                Uid = uid,
                Position = position,
                Active = true,
                Present = true,
            };
        }

        private static string F(float value)
        {
            return value.ToString("R", CultureInfo.InvariantCulture);
        }
    }
}
