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
        private readonly SimulationOwnershipReplication _simulations;
        private readonly UnityBaseMachineWorld _baseMachines;

        public UnityDurableEntityWorld(
            Plugin plugin, SimulationOwnershipReplication simulations)
        {
            _plugin = plugin;
            _simulations = simulations;
            _baseMachines = new UnityBaseMachineWorld(simulations);
        }

        public List<DurableEntityObservation> CaptureAll()
        {
            return CaptureAll(true);
        }

        public List<DurableEntityObservation> CaptureForReplication()
        {
            return CaptureAll(false);
        }

        private List<DurableEntityObservation> CaptureAll(bool forReplication)
        {
            List<DurableEntityObservation> result = new List<DurableEntityObservation>();
            CaptureBaseRuntime(result);
            CaptureBaseModules(result);
            _baseMachines.Capture(result, forReplication);
            CaptureFires(result);
            CaptureCreatures(result);
            CaptureVehicles(result);
            return result;
        }

        public bool Apply(
            string kind, string uid, IDictionary<string, string> fields, bool present)
        {
            try
            {
                switch (kind)
                {
                    case "baseruntime": return ApplyBaseRuntime(uid, fields, present);
                    case "basemodule": return ApplyBaseModule(uid, fields, present);
                    case "basemachine":
                        return _baseMachines.Apply(uid, fields, present);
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

        private static void CaptureBaseModules(List<DurableEntityObservation> result)
        {
            Component[] components = Resources.FindObjectsOfTypeAll<Component>();
            for (int i = 0; i < components.Length; i++)
            {
                Component component = components[i];
                if (component == null) continue;
                string type = component.GetType().Name;
                if (type == "BaseHatch") AddBaseModule(result, component, "hatch");
                else if (type == "BaseDoor") AddBaseModule(result, component, "door");
                else if (type == "BaseWindow") AddBaseModule(result, component, "window");
            }
        }

        private static void AddBaseModule(
            List<DurableEntityObservation> result, Component component, string type)
        {
            if (component == null || !component.gameObject.scene.IsValid()
                || !component.gameObject.activeInHierarchy) return;
            string uid = BaseModuleKey(component, type);
            if (string.IsNullOrEmpty(uid)) return;
            DurableEntityObservation entity = New(
                "basemodule", uid, component.transform.position);
            bool value;
            if (TryReadBool(component, out value, "isOpen", "open", "opened"))
                entity.Fields["open"] = value ? "1" : "0";
            if (TryReadBool(component, out value, "isSealed", "sealed"))
                entity.Fields["sealed"] = value ? "1" : "0";
            if (entity.Fields.Count > 0) result.Add(entity);
        }

        private static bool ApplyBaseModule(
            string uid, IDictionary<string, string> fields, bool present)
        {
            if (!present || fields == null) return true;
            Component module = FindBaseModule(uid);
            if (module == null) return false;
            string raw;
            if (fields.TryGetValue("open", out raw))
                SetModuleBool(module, raw == "1", "SetOpen",
                    "isOpen", "open", "opened");
            if (fields.TryGetValue("sealed", out raw))
                SetModuleBool(module, raw == "1", "SetSealed",
                    "isSealed", "sealed");
            return true;
        }

        private static string BaseModuleKey(Component component, string type)
        {
            return BaseComponentKey(component, "basemodule", type);
        }

        internal static string BaseComponentKey(
            Component component, string prefix, string type)
        {
            Base root = component.GetComponentInParent<Base>();
            if (root == null) return "";
            string baseKey = UnityBaseWorld.BaseKey(root);
            if (string.IsNullOrEmpty(baseKey)) return "";
            System.Text.StringBuilder path = new System.Text.StringBuilder();
            Transform current = component.transform;
            Transform rootTransform = root.transform;
            while (current != null && current != rootTransform)
            {
                if (path.Length > 0) path.Insert(0, '.');
                path.Insert(0, current.GetSiblingIndex().ToString(
                    CultureInfo.InvariantCulture));
                current = current.parent;
            }
            return prefix + ":" + type + ":" + baseKey + ":" + path;
        }

        private static Component FindBaseModule(string uid)
        {
            Component[] modules = Resources.FindObjectsOfTypeAll<Component>();
            for (int i = 0; i < modules.Length; i++)
            {
                Component module = modules[i];
                string moduleType = module.GetType().Name;
                string type = moduleType == "BaseHatch" ? "hatch"
                    : moduleType == "BaseDoor" ? "door"
                    : moduleType == "BaseWindow" ? "window" : "";
                if (type.Length == 0) continue;
                if (BaseModuleKey(module, type) == uid) return module;
            }
            return null;
        }

        private static bool TryReadBool(
            object target, out bool value, params string[] names)
        {
            Type type = target.GetType();
            while (type != null)
            {
                for (int i = 0; i < names.Length; i++)
                {
                    System.Reflection.FieldInfo field = type.GetField(names[i],
                        System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.NonPublic
                        | System.Reflection.BindingFlags.DeclaredOnly);
                    if (field != null && field.FieldType == typeof(bool))
                    {
                        value = (bool)field.GetValue(target);
                        return true;
                    }
                    System.Reflection.PropertyInfo property = type.GetProperty(names[i],
                        System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.NonPublic
                        | System.Reflection.BindingFlags.DeclaredOnly);
                    if (property != null && property.CanRead
                        && property.PropertyType == typeof(bool)
                        && property.GetIndexParameters().Length == 0)
                    {
                        value = (bool)property.GetValue(target, null);
                        return true;
                    }
                }
                type = type.BaseType;
            }
            value = false;
            return false;
        }

        private static void SetModuleBool(
            Component module, bool value, string methodName, params string[] names)
        {
            System.Reflection.MethodInfo method = module.GetType().GetMethod(
                methodName,
                System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.NonPublic);
            if (method != null)
            {
                try { method.Invoke(module, new object[] { value }); return; }
                catch { }
            }
            Type type = module.GetType();
            while (type != null)
            {
                for (int i = 0; i < names.Length; i++)
                {
                    System.Reflection.FieldInfo field = type.GetField(names[i],
                        System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.NonPublic
                        | System.Reflection.BindingFlags.DeclaredOnly);
                    if (field == null || field.FieldType != typeof(bool)) continue;
                    try { field.SetValue(module, value); return; }
                    catch { }
                }
                type = type.BaseType;
            }
        }

        private void CaptureCreatures(List<DurableEntityObservation> result)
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
                if (live.IsAlive()
                    && _simulations.CanAuthor("creature:" + ui.Id))
                {
                    Vector3 position = creature.transform.position;
                    Quaternion rotation = creature.transform.rotation;
                    entity.Fields["x"] = F(position.x);
                    entity.Fields["y"] = F(position.y);
                    entity.Fields["z"] = F(position.z);
                    entity.Fields["qx"] = F(rotation.x);
                    entity.Fields["qy"] = F(rotation.y);
                    entity.Fields["qz"] = F(rotation.z);
                    entity.Fields["qw"] = F(rotation.w);
                    Rigidbody body = creature.GetComponent<Rigidbody>();
                    Vector3 velocity = body != null ? body.velocity : Vector3.zero;
                    entity.Fields["vx"] = F(velocity.x);
                    entity.Fields["vy"] = F(velocity.y);
                    entity.Fields["vz"] = F(velocity.z);
                    UnityCreatureSemantics.Capture(_plugin, creature, entity);
                }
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
                Dockable dock = FindOwnedDockable(ui);
                entity.Fields["health"] = F(health);
                entity.Fields["power"] = F(power);
                SeaTruckSegment truck = ui.GetComponent<SeaTruckSegment>();
                Exosuit exo = ui.GetComponent<Exosuit>();
                Hoverbike bike = ui.GetComponent<Hoverbike>();
                if (truck != null)
                {
                    entity.Fields["class"] = "seatruck";
                    PowerRelay relay = truck.motor != null && truck.motor.relay != null
                        ? truck.motor.relay : truck.relay;
                    if (relay != null && relay.GetMaxPower() > 0f)
                        entity.Fields["maxpower"] = F(relay.GetMaxPower());
                }
                else if (exo != null) entity.Fields["class"] = "exosuit";
                else if (bike != null) entity.Fields["class"] = "hoverbike";
                // 停靠权威只归实际载具：海蛟号主舱或海虾号。车厢和模块
                // 通过连接关系跟随，不各自伪造 docked 状态。
                bool docked = dock != null && dock.isDocked
                    && (truck == null || truck.isMainCab);
                bool attachedSeatruckModule =
                    truck != null && Plugin.IsSeaTruckModuleAttachedToMainCab(truck);
                entity.Fields["docked"] = docked ? "1" : "0";
                if (docked)
                {
                    string bayUid = DockingBayUid(dock);
                    if (!string.IsNullOrEmpty(bayUid))
                    {
                        entity.Fields["dock_bay"] = bayUid;
                        // 原版 DockType：Base=1、Seatruck=3。
                        entity.Fields["dock_type"] = (exo != null ? 3 : 1)
                            .ToString(CultureInfo.InvariantCulture);
                    }
                }
                if (!docked && !attachedSeatruckModule
                    && !_plugin.IsVehicleBeingDrivenForDurable(pair.Key)
                    && _simulations.CanAuthor("vehicle:" + pair.Key))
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
                    entity.Fields["pose_rev"] = "2";
                }
                result.Add(entity);
            }
        }

        private static Dockable FindOwnedDockable(UniqueIdentifier ui)
        {
            if (ui == null) return null;
            Dockable dock = ui.GetComponent<Dockable>();
            if (dock == null) dock = ui.GetComponentInChildren<Dockable>(true);
            if (dock == null)
            {
                Dockable parent = ui.GetComponentInParent<Dockable>();
                UniqueIdentifier owner = parent != null
                    ? parent.GetComponentInParent<UniqueIdentifier>() : null;
                if (owner != null && owner.Id == ui.Id) dock = parent;
            }
            return dock;
        }

        private static string DockingBayUid(Dockable dock)
        {
            if (dock == null) return "";
            try
            {
                System.Reflection.FieldInfo field = typeof(Dockable).GetField(
                    "bay",
                    System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.NonPublic);
                Component component = field != null
                    ? field.GetValue(dock) as Component : null;
                return component != null
                    ? Plugin.UidOf(component.transform) : "";
            }
            catch
            {
                return "";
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
            float hull;
            if (fields.TryGetValue("hull", out raw)
                && float.TryParse(raw, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out hull))
            {
                BaseHullStrength strength = b.GetComponent<BaseHullStrength>();
                if (strength != null)
                {
                    System.Reflection.FieldInfo total = typeof(BaseHullStrength).GetField(
                        "totalStrength",
                        System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.NonPublic);
                    if (total != null && total.FieldType == typeof(float))
                    {
                        try { total.SetValue(strength, hull); }
                        catch { }
                    }
                }
            }
            if (fields.TryGetValue("leaking", out raw))
            {
                BaseFloodSim flood = b.GetComponent<BaseFloodSim>();
                if (flood != null)
                {
                    System.Reflection.MethodInfo setter = typeof(BaseFloodSim).GetMethod(
                        "SetLeaking",
                        System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.NonPublic);
                    if (setter != null)
                    {
                        try { setter.Invoke(flood, new object[] { raw == "1" }); }
                        catch { }
                    }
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

        private bool ApplyCreature(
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
            float x, y, z, qx, qy, qz, qw, vx, vy, vz;
            if (fields.TryGetValue("x", out raw)
                && fields.TryGetValue("y", out string rawY)
                && fields.TryGetValue("z", out string rawZ)
                && fields.TryGetValue("qx", out string rawQx)
                && fields.TryGetValue("qy", out string rawQy)
                && fields.TryGetValue("qz", out string rawQz)
                && fields.TryGetValue("qw", out string rawQw)
                && float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out x)
                && float.TryParse(rawY, NumberStyles.Float, CultureInfo.InvariantCulture, out y)
                && float.TryParse(rawZ, NumberStyles.Float, CultureInfo.InvariantCulture, out z)
                && float.TryParse(rawQx, NumberStyles.Float, CultureInfo.InvariantCulture, out qx)
                && float.TryParse(rawQy, NumberStyles.Float, CultureInfo.InvariantCulture, out qy)
                && float.TryParse(rawQz, NumberStyles.Float, CultureInfo.InvariantCulture, out qz)
                && float.TryParse(rawQw, NumberStyles.Float, CultureInfo.InvariantCulture, out qw))
            {
                Vector3 position = new Vector3(x, y, z);
                Quaternion rotation = new Quaternion(qx, qy, qz, qw);
                Rigidbody body = ui.GetComponent<Rigidbody>();
                if (body == null) body = ui.GetComponentInParent<Rigidbody>();
                if (body != null)
                {
                    body.position = position;
                    body.rotation = rotation;
                    if (fields.TryGetValue("vx", out raw)
                        && fields.TryGetValue("vy", out rawY)
                        && fields.TryGetValue("vz", out rawZ)
                        && float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out vx)
                        && float.TryParse(rawY, NumberStyles.Float, CultureInfo.InvariantCulture, out vy)
                        && float.TryParse(rawZ, NumberStyles.Float, CultureInfo.InvariantCulture, out vz))
                        body.velocity = new Vector3(vx, vy, vz);
                }
                else
                {
                    ui.transform.position = position;
                    ui.transform.rotation = rotation;
                }
            }
            Creature creature = ui.GetComponent<Creature>();
            if (creature == null) creature = ui.GetComponentInParent<Creature>();
            if (creature != null)
                UnityCreatureSemantics.Apply(_plugin, creature, fields);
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
