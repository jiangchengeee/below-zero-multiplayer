using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BelowZeroMultiplayer.WorldSync.Core;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Unity implementation of EnergyMixin battery-slot replication.
    /// Game objects are located by a stable owner UID + component index.
    /// </summary>
    internal sealed class UnityEnergyWorld : IEnergyWorld
    {
        private readonly Plugin _plugin;
        private readonly Dictionary<string, DesiredEnergy> _desired =
            new Dictionary<string, DesiredEnergy>(StringComparer.Ordinal);
        private readonly HashSet<string> _spawning =
            new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<Pickupable> _reconstructed =
            new HashSet<Pickupable>();
        private readonly HashSet<string> _warned =
            new HashSet<string>(StringComparer.Ordinal);
        private FieldInfo _batterySlotField;
        private MethodInfo _initializeMethod;
        private int _applying;

        public UnityEnergyWorld(Plugin plugin)
        {
            _plugin = plugin;
        }

        public bool IsApplying { get { return _applying > 0; } }

        public void ResetSession()
        {
            _desired.Clear();
            _spawning.Clear();
            _reconstructed.Clear();
            _warned.Clear();
        }

        public List<SyncEnergySlot> CaptureLoadedSlots()
        {
            Dictionary<string, EnergyTarget> unique =
                new Dictionary<string, EnergyTarget>(StringComparer.Ordinal);
            EnergyMixin[] mixins = Resources.FindObjectsOfTypeAll<EnergyMixin>();
            for (int i = 0; i < mixins.Length; i++)
            {
                EnergyMixin mixin = mixins[i];
                EnergyTarget target = Describe(mixin);
                if (target != null) unique[target.Key] = target;
            }
            List<SyncEnergySlot> result = new List<SyncEnergySlot>(unique.Count);
            foreach (EnergyTarget target in unique.Values) result.Add(ReadSlot(target));
            result.Sort(delegate(SyncEnergySlot a, SyncEnergySlot b)
            {
                return string.CompareOrdinal(a.Key, b.Key);
            });
            return result;
        }

        internal List<WorldEntityPosition> CaptureEntityPositions()
        {
            Dictionary<string, EnergyTarget> unique =
                new Dictionary<string, EnergyTarget>(StringComparer.Ordinal);
            EnergyMixin[] mixins = Resources.FindObjectsOfTypeAll<EnergyMixin>();
            for (int i = 0; i < mixins.Length; i++)
            {
                EnergyTarget target = Describe(mixins[i]);
                if (target != null) unique[target.Key] = target;
            }
            List<WorldEntityPosition> result = new List<WorldEntityPosition>(unique.Count);
            foreach (EnergyTarget target in unique.Values)
            {
                result.Add(new WorldEntityPosition
                {
                    Kind = "energy",
                    Uid = target.Key,
                    Position = target.Mixin.transform.position,
                    ActiveInHierarchy = target.Mixin.gameObject.activeInHierarchy,
                    RootName = target.Mixin.transform.root.name,
                    SceneName = target.Mixin.gameObject.scene.name,
                });
            }
            return result;
        }

        internal bool TryCaptureEntityPosition(
            string ownerUid, int componentIndex, out Vector3 position)
        {
            EnergyTarget target = Resolve(ownerUid, componentIndex);
            if (target == null)
            {
                position = default(Vector3);
                return false;
            }
            position = target.Mixin.transform.position;
            return true;
        }

        public bool IsSlotLoaded(string ownerUid, int componentIndex)
        {
            return Resolve(ownerUid, componentIndex) != null;
        }

        public void ApplyDesiredSlot(string ownerUid, int componentIndex,
            SyncEnergySlot desired, long version)
        {
            DesiredEnergy state = new DesiredEnergy(desired, version);
            _desired[state.Key] = state;
            EnergyTarget target = Resolve(ownerUid, componentIndex);
            if (target == null)
            {
                Log("期望状态已保存，EnergyMixin 尚未加载: " + state.Key);
                return;
            }
            Reconcile(target, state);
        }

        private SyncEnergySlot ReadSlot(EnergyTarget target)
        {
            GameObject batteryGo = target.Mixin.GetBatteryGameObject();
            IBattery battery = target.Mixin.GetBattery();
            Pickupable pickupable = batteryGo != null
                ? batteryGo.GetComponent<Pickupable>() : null;
            string batteryUid = pickupable != null
                ? UnityContainerWorld.ItemUid(pickupable) : "";
            if (battery == null || pickupable == null || string.IsNullOrEmpty(batteryUid))
                return new SyncEnergySlot(target.OwnerUid, target.Index, "", -1, 0);

            return new SyncEnergySlot(
                target.OwnerUid,
                target.Index,
                batteryUid,
                (int)pickupable.GetTechType(),
                Clamp01(target.Mixin.GetBatteryChargeValue()));
        }

        private void Reconcile(EnergyTarget target, DesiredEnergy desired)
        {
            EnsureInitialized(target.Mixin);
            if (!desired.Slot.HasBattery)
            {
                if (target.Mixin.GetBatteryGameObject() != null)
                    RunApplying(delegate { target.Mixin.RemoveBattery(); });
                return;
            }

            Pickupable current = target.Mixin.GetBatteryGameObject() != null
                ? target.Mixin.GetBatteryGameObject().GetComponent<Pickupable>() : null;
            string currentUid = current != null ? UnityContainerWorld.ItemUid(current) : "";
            if (currentUid == desired.Slot.BatteryUid)
            {
                ApplyCharge(target.Mixin, desired.Slot.Charge);
                return;
            }
            if (current != null)
                RunApplying(delegate { target.Mixin.RemoveBattery(); });

            Pickupable pickupable = Plugin.FindPickupableByUid(desired.Slot.BatteryUid);
            if (pickupable != null)
            {
                Install(target, pickupable, desired);
                return;
            }
            SpawnMissing(target, desired);
        }

        private void Install(EnergyTarget target, Pickupable pickupable,
            DesiredEnergy desired)
        {
            EnsureInitialized(target.Mixin);
            StorageSlot slot = BatterySlot(target.Mixin);
            if (slot == null)
            {
                LogWarning("EnergyMixin.batterySlot 为空: " + desired.Key);
                return;
            }

            Pickupable current = target.Mixin.GetBatteryGameObject() != null
                ? target.Mixin.GetBatteryGameObject().GetComponent<Pickupable>() : null;
            if (current != null && current != pickupable
                && UnityContainerWorld.ItemUid(current) == desired.Slot.BatteryUid)
            {
                if (_reconstructed.Contains(current) && !_reconstructed.Contains(pickupable))
                    RunApplying(delegate { target.Mixin.RemoveBattery(); });
                else
                {
                    DiscardReconstructed(pickupable);
                    return;
                }
            }
            else if (current != null)
            {
                RunApplying(delegate { target.Mixin.RemoveBattery(); });
            }

            RunApplying(delegate
            {
                InventoryItem result = slot.AddItem(pickupable);
                if (result == null) LogWarning("电池槽 AddItem 失败: " + desired.Key);
            });
            ApplyCharge(target.Mixin, desired.Slot.Charge);
        }

        private void ApplyCharge(EnergyMixin mixin, double normalized)
        {
            IBattery battery = mixin.GetBattery();
            if (battery == null || battery.capacity <= 0f) return;
            float target = (float)Clamp01(normalized) * battery.capacity;
            if (Math.Abs(battery.charge - target) < 0.001f) return;
            RunApplying(delegate { battery.charge = target; });
        }

        private void SpawnMissing(EnergyTarget target, DesiredEnergy desired)
        {
            if (desired.Slot.TechType < 0
                || !Enum.IsDefined(typeof(TechType), desired.Slot.TechType))
            {
                LogWarning("电池 TechType 无效: " + desired.Slot.TechType);
                return;
            }
            string key = desired.Key + "|" + desired.Version + "|" + desired.Slot.BatteryUid;
            if (!_spawning.Add(key)) return;
            _plugin.StartCoroutine(SpawnBattery(target.OwnerUid, target.Index,
                desired, (TechType)desired.Slot.TechType, key));
        }

        private IEnumerator SpawnBattery(string ownerUid, int componentIndex,
            DesiredEnergy desired, TechType techType, string spawnKey)
        {
            try
            {
                TaskResult<GameObject> result = new TaskResult<GameObject>();
                yield return CraftData.InstantiateFromPrefabAsync(techType, result, false);
                GameObject go = null;
                try { go = result.Get(); }
                catch { }
                if (go == null)
                {
                    LogWarning("电池 prefab 实例化失败: " + techType);
                    yield break;
                }

                Pickupable pickupable = go.GetComponent<Pickupable>();
                IBattery battery = go.GetComponent<IBattery>();
                if (pickupable == null || battery == null
                    || !IsStillDesired(desired.Slot, desired.Version))
                {
                    UnityEngine.Object.Destroy(go);
                    yield break;
                }
                _reconstructed.Add(pickupable);

                UniqueIdentifier ui = go.GetComponent<UniqueIdentifier>();
                if (ui == null) ui = go.GetComponentInChildren<UniqueIdentifier>(true);
                if (ui == null) ui = go.AddComponent<UniqueIdentifier>();
                ui.Id = desired.Slot.BatteryUid;
                battery.charge = (float)desired.Slot.Charge * battery.capacity;

                EnergyTarget target = Resolve(ownerUid, componentIndex);
                if (target == null) DiscardReconstructed(pickupable);
                else Install(target, pickupable, desired);
                Log("重建电池 battery=" + desired.Slot.BatteryUid
                    + " owner=" + desired.Key);
            }
            finally
            {
                _spawning.Remove(spawnKey);
            }
        }

        private bool IsStillDesired(SyncEnergySlot expected, long version)
        {
            DesiredEnergy current;
            return _desired.TryGetValue(expected.Key, out current)
                && current.Version == version
                && current.Slot.BatteryUid == expected.BatteryUid
                && current.Slot.TechType == expected.TechType;
        }

        // ------------------------------------------------------------------
        // Stable owner + component index
        // ------------------------------------------------------------------

        private EnergyTarget Describe(EnergyMixin mixin)
        {
            if (mixin == null || mixin.gameObject == null
                || !mixin.gameObject.scene.IsValid()
                || mixin.GetComponentInParent<Player>() != null) return null;
            UniqueIdentifier owner = mixin.GetComponentInParent<UniqueIdentifier>();
            if (owner == null || string.IsNullOrEmpty(owner.Id)) return null;
            EnergyMixin[] components =
                owner.gameObject.GetComponentsInChildren<EnergyMixin>(true);
            for (int i = 0; i < components.Length; i++)
            {
                if (components[i] != mixin) continue;
                return new EnergyTarget(owner.Id, i, mixin);
            }
            return null;
        }

        private EnergyTarget Resolve(string ownerUid, int componentIndex)
        {
            if (string.IsNullOrEmpty(ownerUid) || componentIndex < 0) return null;
            UniqueIdentifier owner;
            if (!UniqueIdentifier.TryGetIdentifier(ownerUid, out owner) || owner == null)
                return null;
            EnergyMixin[] components =
                owner.gameObject.GetComponentsInChildren<EnergyMixin>(true);
            if (componentIndex >= components.Length) return null;
            EnergyMixin mixin = components[componentIndex];
            if (mixin == null || mixin.GetComponentInParent<Player>() != null) return null;
            return new EnergyTarget(ownerUid, componentIndex, mixin);
        }

        internal bool DescribeForNotify(EnergyMixin mixin, out string ownerUid,
            out int componentIndex)
        {
            EnergyTarget target = Describe(mixin);
            if (target == null)
            {
                ownerUid = "";
                componentIndex = -1;
                return false;
            }
            ownerUid = target.OwnerUid;
            componentIndex = target.Index;
            return true;
        }

        // ------------------------------------------------------------------
        // Reflection helpers and guards
        // ------------------------------------------------------------------

        private void EnsureInitialized(EnergyMixin mixin)
        {
            if (_batterySlotField == null)
                _batterySlotField = typeof(EnergyMixin).GetField("batterySlot",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            if (_initializeMethod == null)
                _initializeMethod = typeof(EnergyMixin).GetMethod("Initialize",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            if (BatterySlot(mixin) != null || _initializeMethod == null) return;
            RunApplying(delegate
            {
                try { _initializeMethod.Invoke(mixin, null); }
                catch (Exception e) { LogWarning("EnergyMixin.Initialize 失败: " + e.Message); }
            });
        }

        private StorageSlot BatterySlot(EnergyMixin mixin)
        {
            if (_batterySlotField == null) return null;
            try { return _batterySlotField.GetValue(mixin) as StorageSlot; }
            catch { return null; }
        }

        private void DiscardReconstructed(Pickupable pickupable)
        {
            if (pickupable == null || !_reconstructed.Remove(pickupable)) return;
            if (pickupable.gameObject != null)
                UnityEngine.Object.Destroy(pickupable.gameObject);
        }

        private void RunApplying(Action action)
        {
            _applying++;
            try { action(); }
            finally { _applying--; }
        }

        private static double Clamp01(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return 0;
            return Math.Max(0, Math.Min(1, value));
        }

        private static void Log(string message)
        {
            Plugin.Log.LogInfo("BZM-ENERGY " + message);
        }

        private static void LogWarning(string message)
        {
            Plugin.Log.LogWarning("BZM-ENERGY " + message);
        }

        private sealed class EnergyTarget
        {
            public readonly string OwnerUid;
            public readonly int Index;
            public readonly EnergyMixin Mixin;
            public string Key { get { return OwnerUid + "|" + Index; } }

            public EnergyTarget(string ownerUid, int index, EnergyMixin mixin)
            {
                OwnerUid = ownerUid;
                Index = index;
                Mixin = mixin;
            }
        }

        private sealed class DesiredEnergy
        {
            public readonly SyncEnergySlot Slot;
            public readonly long Version;
            public string Key { get { return Slot.Key; } }

            public DesiredEnergy(SyncEnergySlot slot, long version)
            {
                Slot = new SyncEnergySlot(slot.OwnerUid, slot.ComponentIndex,
                    slot.BatteryUid, slot.TechType, slot.Charge);
                Version = version;
            }
        }
    }
}
