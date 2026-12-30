using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using BelowZeroMultiplayer.WorldSync.Core;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Unity adapter for ContainerSyncCore. It resolves game containers by UID
    /// and applies the core's desired state to ItemsContainer/Equipment.
    /// </summary>
    internal sealed class UnityContainerWorld : IContainerWorld
    {
        private readonly Plugin _plugin;
        private readonly Dictionary<Type, List<ReflectedValue>> _reflectedValues =
            new Dictionary<Type, List<ReflectedValue>>();
        private readonly Dictionary<string, DesiredState> _desired =
            new Dictionary<string, DesiredState>(StringComparer.Ordinal);
        private readonly Dictionary<string, float> _suppressComputedEcho =
            new Dictionary<string, float>(StringComparer.Ordinal);
        private readonly Dictionary<Pickupable, float> _computedEchoObjects =
            new Dictionary<Pickupable, float>();
        private readonly Dictionary<string, DetachedItem> _detachedItems =
            new Dictionary<string, DetachedItem>(StringComparer.Ordinal);
        private readonly HashSet<string> _spawning =
            new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _warnedItemUid =
            new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<Pickupable> _reconstructed =
            new HashSet<Pickupable>();
        private int _applying;

        public UnityContainerWorld(Plugin plugin)
        {
            _plugin = plugin;
        }

        public bool IsApplying { get { return _applying > 0; } }

        internal bool HasPendingRestoreWork
        {
            get { return _spawning.Count > 0 || _detachedItems.Count > 0; }
        }

        internal bool ShouldSuppressComputedEcho(
            string containerUid, string itemUid, Pickupable item, bool added)
        {
            if (IsApplying) return true;
            float objectExpiresAt;
            if (item != null
                && _computedEchoObjects.TryGetValue(item, out objectExpiresAt)
                && UnityEngine.Time.unscaledTime <= objectExpiresAt) return true;
            string key = (added ? "add|" : "remove|")
                + (containerUid ?? "") + "|" + (itemUid ?? "");
            float expiresAt;
            if (!_suppressComputedEcho.TryGetValue(key, out expiresAt)) return false;
            if (UnityEngine.Time.unscaledTime <= expiresAt) return true;
            _suppressComputedEcho.Remove(key);
            return false;
        }

        public void ResetSession()
        {
            _desired.Clear();
            _suppressComputedEcho.Clear();
            _computedEchoObjects.Clear();
            _detachedItems.Clear();
            _spawning.Clear();
            _warnedItemUid.Clear();
            _reconstructed.Clear();
        }

        internal void FlushDetachedOrphans()
        {
            if (_detachedItems.Count == 0) return;
            List<string> expired = null;
            float now = UnityEngine.Time.unscaledTime;
            foreach (KeyValuePair<string, DetachedItem> pair in _detachedItems)
            {
                if (pair.Value.ExpiresAt > now) continue;
                if (expired == null) expired = new List<string>();
                expired.Add(pair.Key);
            }
            if (expired == null) return;
            for (int i = 0; i < expired.Count; i++)
            {
                DetachedItem item = _detachedItems[expired[i]];
                _detachedItems.Remove(expired[i]);
                if (item.Pickupable == null) continue;
                _computedEchoObjects[item.Pickupable] = now + 5f;
                RunApplying(delegate
                {
                    UnityEngine.Object.Destroy(item.Pickupable.gameObject);
                });
            }
        }

        public List<SyncContainerSnapshot> CaptureLoadedContainers()
        {
            List<ContainerTarget> sorted = FindLoadedSharedTargets();
            List<SyncContainerSnapshot> result = new List<SyncContainerSnapshot>(sorted.Count);
            for (int i = 0; i < sorted.Count; i++)
                result.Add(new SyncContainerSnapshot(sorted[i].Uid, ReadItems(sorted[i])));
            return result;
        }

        internal List<WorldEntityPosition> CaptureEntityPositions()
        {
            List<ContainerTarget> targets = FindLoadedSharedTargets();
            List<WorldEntityPosition> result = new List<WorldEntityPosition>(targets.Count);
            for (int i = 0; i < targets.Count; i++)
            {
                ContainerTarget target = targets[i];
                if (target.Owner == null) continue;
                result.Add(new WorldEntityPosition
                {
                    Kind = "container",
                    Uid = target.Uid,
                    Position = target.Owner.position,
                    ActiveInHierarchy = target.Owner.gameObject.activeInHierarchy,
                    RootName = target.Owner.root.name,
                    SceneName = target.Owner.gameObject.scene.name,
                });
            }
            return result;
        }

        internal bool TryCaptureEntityPosition(string containerUid, out Vector3 position)
        {
            ContainerTarget target = ResolveContainer(containerUid);
            if (target == null || target.Owner == null)
            {
                position = default(Vector3);
                return false;
            }
            position = target.Owner.position;
            return true;
        }

        private List<ContainerTarget> FindLoadedSharedTargets()
        {
            Dictionary<string, ContainerTarget> byUid =
                new Dictionary<string, ContainerTarget>(StringComparer.Ordinal);
            UniqueIdentifier[] identifiers =
                Resources.FindObjectsOfTypeAll<UniqueIdentifier>();

            for (int i = 0; i < identifiers.Length; i++)
            {
                UniqueIdentifier ui = identifiers[i];
                if (ui == null || ui.gameObject == null || !ui.gameObject.scene.IsValid()
                    || string.IsNullOrEmpty(ui.Id) || byUid.ContainsKey(ui.Id)) continue;

                List<ContainerTarget> targets = ResolveOnIdentifier(ui, ui.Id);
                for (int k = 0; k < targets.Count; k++)
                {
                    if (targets[k].IsShared) byUid[targets[k].Uid] = targets[k];
                }
            }

            List<ContainerTarget> sorted = new List<ContainerTarget>(byUid.Values);
            sorted.Sort(delegate(ContainerTarget a, ContainerTarget b)
            {
                return string.CompareOrdinal(a.Uid, b.Uid);
            });
            return sorted;
        }

        public bool IsContainerLoaded(string containerUid)
        {
            return ResolveContainer(containerUid) != null;
        }

        public void ApplyDesiredState(string containerUid,
            IReadOnlyList<SyncContainerItem> items, long version)
        {
            DesiredState state = new DesiredState(version);
            for (int i = 0; i < items.Count; i++)
            {
                SyncContainerItem item = items[i];
                state.Items[item.ItemUid] = item.Clone();
            }
            _desired[containerUid] = state;
            // This short key guard covers synchronous/next-frame reconciliation.
            // Async prefab reconstruction has a separate object-identity guard,
            // so ordinary player actions are not blocked for several seconds.
            float expiresAt = UnityEngine.Time.unscaledTime + 0.75f;
            foreach (string itemUid in state.Items.Keys)
            {
                _suppressComputedEcho["add|" + containerUid + "|" + itemUid] = expiresAt;
                _suppressComputedEcho["remove|" + containerUid + "|" + itemUid] = expiresAt;
            }

            ContainerTarget target = ResolveContainer(containerUid);
            if (target == null)
            {
                LogInfo("期望状态已保存，容器尚未加载: " + containerUid);
                return;
            }

            if (target.Items != null) ReconcileItems(target.Items, containerUid, state);
            else if (target.Equipment != null)
                ReconcileEquipment(target.Equipment, containerUid, state);
        }

#if BZM_E2E
        /// <summary>Test driver action: move one real inventory item between two loaded storages.</summary>
        internal string MoveFirstAvailableItem()
        {
            List<ContainerTarget> targets = FindLoadedSharedTargets();
            for (int sourceIndex = 0; sourceIndex < targets.Count; sourceIndex++)
            {
                ContainerTarget source = targets[sourceIndex];
                if (source.Items == null) continue;
                foreach (InventoryItem inventoryItem in source.Items)
                {
                    if (inventoryItem == null || inventoryItem.item == null) continue;
                    Pickupable pickupable = inventoryItem.item;
                    string itemUid = ItemUid(pickupable);
                    if (string.IsNullOrEmpty(itemUid)) continue;

                    for (int destinationIndex = 0; destinationIndex < targets.Count;
                        destinationIndex++)
                    {
                        ContainerTarget destination = targets[destinationIndex];
                        if (destination.Items == null || destination.Uid == source.Uid
                            || !destination.Items.HasRoomFor(pickupable)) continue;

                        source.Items.RemoveItem(pickupable, true);
                        destination.Items.UnsafeAdd(new InventoryItem(pickupable));
                        return itemUid + "," + source.Uid + "," + destination.Uid;
                    }
                }
            }
            return "";
        }

        internal string MoveNearestAvailableItem(float radius)
        {
            UnityEngine.Vector3 playerPosition;
            if (!_plugin.TryGetLocalPlayerPositionForTest(out playerPosition))
                return "";
            float radiusSquared = radius * radius;
            List<ContainerTarget> targets = FindLoadedSharedTargets();
            targets.Sort(delegate(ContainerTarget a, ContainerTarget b)
            {
                int count = CountItems(a).CompareTo(CountItems(b));
                if (count != 0) return count;
                if (a.Owner == null) return 1;
                if (b.Owner == null) return -1;
                float da = (a.Owner.position - playerPosition).sqrMagnitude;
                float db = (b.Owner.position - playerPosition).sqrMagnitude;
                int distance = da.CompareTo(db);
                return distance != 0 ? distance : string.CompareOrdinal(a.Uid, b.Uid);
            });
            for (int sourceIndex = 0; sourceIndex < targets.Count; sourceIndex++)
            {
                ContainerTarget source = targets[sourceIndex];
                if (source.Owner == null || source.Items == null
                    || !source.Owner.gameObject.activeInHierarchy
                    || (source.Owner.position - playerPosition).sqrMagnitude
                        > radiusSquared) continue;
                foreach (InventoryItem inventoryItem in source.Items)
                {
                    if (inventoryItem == null || inventoryItem.item == null) continue;
                    Pickupable pickupable = inventoryItem.item;
                    string itemUid = ItemUid(pickupable);
                    if (string.IsNullOrEmpty(itemUid)) continue;
                    int techType = (int)pickupable.GetTechType();
                    for (int destinationIndex = 0; destinationIndex < targets.Count;
                        destinationIndex++)
                    {
                        ContainerTarget destination = targets[destinationIndex];
                        if (destination.Owner == null || destination.Items == null
                            || destination.Uid == source.Uid
                            || !destination.Owner.gameObject.activeInHierarchy
                            || (destination.Owner.position - playerPosition).sqrMagnitude
                                > radiusSquared
                            || !destination.Items.HasRoomFor(pickupable)) continue;
                        // Prefer the larger nearby storage as the destination.
                        // The server reducer accepts any item list, but Unity's
                        // real container capacity still constrains what a
                        // restored client can display.
                        for (int otherIndex = destinationIndex + 1;
                            otherIndex < targets.Count; otherIndex++)
                        {
                            ContainerTarget other = targets[otherIndex];
                            if (other.Owner == null || other.Items == null
                                || other.Uid == source.Uid
                                || !other.Owner.gameObject.activeInHierarchy
                                || (other.Owner.position - playerPosition).sqrMagnitude
                                    > radiusSquared
                                || !other.Items.HasRoomFor(pickupable)) continue;
                            if (CountItems(other) > CountItems(destination)
                                && (other.Owner.position - playerPosition).sqrMagnitude
                                    <= radiusSquared)
                                destination = other;
                        }
                        // This test action is followed by explicit source/take
                        // and destination/move messages. Unity can still emit
                        // a delayed remove for the moved object after its own
                        // echo is applied; suppress that computed callback.
                        _computedEchoObjects[pickupable] =
                            UnityEngine.Time.unscaledTime + 15f;
                        RunApplying(delegate
                        {
                            source.Items.RemoveItem(pickupable, false);
                            destination.Items.UnsafeAdd(new InventoryItem(pickupable));
                        });
                        return itemUid + "," + source.Uid + "," + destination.Uid
                            + "," + techType.ToString(CultureInfo.InvariantCulture)
                            + "," + destination.Owner.position.x.ToString("R", CultureInfo.InvariantCulture)
                            + "," + destination.Owner.position.y.ToString("R", CultureInfo.InvariantCulture)
                            + "," + destination.Owner.position.z.ToString("R", CultureInfo.InvariantCulture);
                    }
                }
            }
            return "";
        }

        private static int CountItems(ContainerTarget target)
        {
            if (target == null || target.Items == null) return 0;
            int count = 0;
            foreach (InventoryItem item in target.Items)
                if (item != null && item.item != null) count++;
            return count;
        }
#endif

        private List<SyncContainerItem> ReadItems(ContainerTarget target)
        {
            List<SyncContainerItem> items = new List<SyncContainerItem>();
            if (target.Items != null)
            {
                foreach (InventoryItem item in target.Items)
                {
                    if (item == null || item.item == null) continue;
                    string uid = ItemUid(item.item);
                    if (string.IsNullOrEmpty(uid))
                    {
                        WarnMissingItemUid(item.item, "snapshot");
                        continue;
                    }
                    items.Add(new SyncContainerItem(uid, (int)item.item.GetTechType(), ""));
                }
            }
            else if (target.Equipment != null)
            {
                Dictionary<string, InventoryItem>.Enumerator slots =
                    target.Equipment.GetEquipment();
                while (slots.MoveNext())
                {
                    InventoryItem item = slots.Current.Value;
                    if (item == null || item.item == null) continue;
                    string uid = ItemUid(item.item);
                    if (string.IsNullOrEmpty(uid))
                    {
                        WarnMissingItemUid(item.item, "equipment snapshot");
                        continue;
                    }
                    items.Add(new SyncContainerItem(
                        uid, (int)item.item.GetTechType(), slots.Current.Key));
                }
            }
            return items;
        }

        private void ReconcileItems(ItemsContainer container, string containerUid,
            DesiredState desired)
        {
            List<Pickupable> current = new List<Pickupable>();
            foreach (InventoryItem item in container)
            {
                if (item != null && item.item != null) current.Add(item.item);
            }

            RunApplying(delegate
            {
                Dictionary<string, Pickupable> kept =
                    new Dictionary<string, Pickupable>(StringComparer.Ordinal);
                for (int i = 0; i < current.Count; i++)
                {
                    Pickupable pickupable = current[i];
                    string uid = ItemUid(pickupable);
                    if (string.IsNullOrEmpty(uid)) continue;
                    if (desired.Items.ContainsKey(uid))
                    {
                        Pickupable existing;
                        if (!kept.TryGetValue(uid, out existing))
                        {
                            kept[uid] = pickupable;
                            continue;
                        }

                        // The reconstructed copy may have won the race and
                        // entered first. Prefer the save-loaded original.
                        if (_reconstructed.Contains(existing)
                            && !_reconstructed.Contains(pickupable))
                        {
                            DetachWithoutDestroy(container, existing);
                            DiscardReconstructed(existing);
                            kept[uid] = pickupable;
                            continue;
                        }
                        DetachWithoutDestroy(container, pickupable);
                        DiscardReconstructed(pickupable);
                    }
                    else
                    {
                        DetachWithoutDestroy(container, pickupable);
                    }
                }
            });

            foreach (SyncContainerItem item in desired.Items.Values)
            {
                Pickupable pickupable = WorldItems.FindPickupableByUid(item.ItemUid);
                if (pickupable != null) InstallInItemsContainer(container, pickupable);
                else SpawnMissing(containerUid, item, desired.Version, false);
            }
        }

        private void ReconcileEquipment(Equipment equipment, string containerUid,
            DesiredState desired)
        {
            Dictionary<string, string> currentSlots =
                new Dictionary<string, string>(StringComparer.Ordinal);
            Dictionary<string, InventoryItem>.Enumerator slots = equipment.GetEquipment();
            while (slots.MoveNext())
            {
                InventoryItem item = slots.Current.Value;
                if (item != null && item.item != null)
                    currentSlots[slots.Current.Key] = ItemUid(item.item);
            }

            RunApplying(delegate
            {
                foreach (KeyValuePair<string, string> slot in currentSlots)
                {
                    SyncContainerItem wanted;
                    if (!desired.Items.TryGetValue(slot.Value, out wanted)
                        || wanted.Slot != slot.Key)
                        equipment.RemoveItem(slot.Key, true, false);
                }
            });

            foreach (SyncContainerItem wanted in desired.Items.Values)
            {
                if (string.IsNullOrEmpty(wanted.Slot)) continue;
                InventoryItem occupied = equipment.GetItemInSlot(wanted.Slot);
                if (occupied != null && occupied.item != null
                    && ItemUid(occupied.item) == wanted.ItemUid) continue;

                Pickupable pickupable = WorldItems.FindPickupableByUid(wanted.ItemUid);
                if (pickupable != null) InstallInEquipment(equipment, wanted.Slot, pickupable);
                else SpawnMissing(containerUid, wanted, desired.Version, true);
            }
        }

        private void InstallInItemsContainer(ItemsContainer container, Pickupable pickupable)
        {
            if (container.Contains(pickupable)) return;
            string uid = ItemUid(pickupable);
            if (!string.IsNullOrEmpty(uid)) _detachedItems.Remove(uid);
            _computedEchoObjects[pickupable] =
                UnityEngine.Time.unscaledTime + 15f;
            Pickupable sameUid = FindInItemsContainer(container, uid);
            if (sameUid != null)
            {
                // Save loading can restore the original Pickupable while an
                // async reconstruction for the same UID is completing. Keep
                // the item already in the container and discard the duplicate.
                if (sameUid == pickupable) return;
                if (_reconstructed.Contains(sameUid) && !_reconstructed.Contains(pickupable))
                {
                    RunApplying(delegate { DetachWithoutDestroy(container, sameUid); });
                    DiscardReconstructed(sameUid);
                }
                else
                {
                    DiscardReconstructed(pickupable);
                    return;
                }
            }
            RunApplying(delegate
            {
                if (pickupable.gameObject.activeInHierarchy) pickupable.Pickup(false);
                container.UnsafeAdd(new InventoryItem(pickupable));
            });
        }

        private void InstallInEquipment(Equipment equipment, string slot, Pickupable pickupable)
        {
            string uid = ItemUid(pickupable);
            InventoryItem occupied = equipment.GetItemInSlot(slot);
            if (occupied != null && occupied.item != null
                && !string.IsNullOrEmpty(uid) && ItemUid(occupied.item) == uid)
            {
                if (occupied.item == pickupable) return;
                if (_reconstructed.Contains(occupied.item)
                    && !_reconstructed.Contains(pickupable))
                {
                    RunApplying(delegate { equipment.RemoveItem(slot, true, false); });
                    DiscardReconstructed(occupied.item);
                }
                else
                {
                    DiscardReconstructed(pickupable);
                    return;
                }
            }
            RunApplying(delegate
            {
                string oldSlot = FindEquipmentSlot(equipment, pickupable);
                if (oldSlot == slot) return;
                if (!string.IsNullOrEmpty(oldSlot)) equipment.RemoveItem(oldSlot, true, false);

                InventoryItem currentOccupied = equipment.GetItemInSlot(slot);
                if (currentOccupied != null)
                    equipment.RemoveItem(slot, true, false);
                if (pickupable.gameObject.activeInHierarchy) pickupable.Pickup(false);

                InventoryItem installed = new InventoryItem(pickupable);
                if (!equipment.AddItem(slot, installed, true))
                {
                    LogWarning("无法把 " + pickupable.GetTechType()
                        + " 安装到装备槽 " + slot);
                }
            });
        }

        private void SpawnMissing(string containerUid, SyncContainerItem item,
            long version, bool equipment)
        {
            if (item.TechType < 0 || !Enum.IsDefined(typeof(TechType), item.TechType))
            {
                LogWarning("快照中的 TechType 无效: " + item.TechType);
                return;
            }

            string key = containerUid + "|" + version.ToString(CultureInfo.InvariantCulture)
                + "|" + (equipment ? "E" : "I") + "|" + item.ItemUid;
            if (!_spawning.Add(key)) return;
            _plugin.StartCoroutine(SpawnIntoContainer(
                containerUid, item, (TechType)item.TechType, version, key));
        }

        private IEnumerator SpawnIntoContainer(string containerUid, SyncContainerItem item,
            TechType techType, long version, string spawnKey)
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
                    LogWarning("重建容器物品失败: " + techType);
                    yield break;
                }

                Pickupable pickupable = go.GetComponent<Pickupable>();
                if (pickupable == null || !IsStillDesired(containerUid, version, item))
                {
                    UnityEngine.Object.Destroy(go);
                    yield break;
                }
                _reconstructed.Add(pickupable);
                _computedEchoObjects[pickupable] =
                    UnityEngine.Time.unscaledTime + 15f;

                UniqueIdentifier ui = go.GetComponent<UniqueIdentifier>();
                if (ui == null) ui = go.GetComponentInChildren<UniqueIdentifier>(true);
                if (ui == null) ui = go.AddComponent<UniqueIdentifier>();
                ui.Id = item.ItemUid;

                ContainerTarget target = ResolveContainer(containerUid);
                if (target == null)
                {
                    DiscardReconstructed(pickupable);
                    yield break;
                }

                if (target.Items != null) InstallInItemsContainer(target.Items, pickupable);
                else if (target.Equipment != null && !string.IsNullOrEmpty(item.Slot))
                    InstallInEquipment(target.Equipment, item.Slot, pickupable);
                else DiscardReconstructed(pickupable);

                LogInfo("重建容器物品 uid=" + item.ItemUid + " type=" + techType
                    + " container=" + containerUid);
            }
            finally
            {
                _spawning.Remove(spawnKey);
            }
        }

        private bool IsStillDesired(string containerUid, long version, SyncContainerItem item)
        {
            DesiredState state;
            if (!_desired.TryGetValue(containerUid, out state) || state.Version != version)
                return false;
            SyncContainerItem current;
            return state.Items.TryGetValue(item.ItemUid, out current)
                && current.TechType == item.TechType
                && current.Slot == item.Slot;
        }

        // ------------------------------------------------------------------
        // Game-container resolution
        // ------------------------------------------------------------------

        private ContainerTarget ResolveContainer(string uid)
        {
            if (string.IsNullOrEmpty(uid)) return null;
            UniqueIdentifier ui;
            if (!UniqueIdentifier.TryGetIdentifier(uid, out ui) || ui == null) return null;
            List<ContainerTarget> targets = ResolveOnIdentifier(ui, uid);
            for (int i = 0; i < targets.Count; i++)
                if (targets[i].IsShared) return targets[i];
            return null;
        }

        private List<ContainerTarget> ResolveOnIdentifier(UniqueIdentifier ui,
            string expectedUid)
        {
            List<ContainerTarget> result = new List<ContainerTarget>();
            HashSet<object> seen = new HashSet<object>();
            MonoBehaviour[] behaviours = ui.GetComponentsInParent<MonoBehaviour>(true);

            for (int i = 0; i < behaviours.Length; i++)
            {
                MonoBehaviour behaviour = behaviours[i];
                if (behaviour == null) continue;
                List<ReflectedValue> members = ReflectedMembers(behaviour.GetType());
                for (int k = 0; k < members.Count; k++)
                {
                    object value;
                    try { value = members[k].Read(behaviour); }
                    catch { continue; }

                    ContainerTarget target = AsContainerTarget(value);
                    if (target == null || target.Uid != expectedUid || !seen.Add(value))
                        continue;
                    target.Owner = behaviour.transform;
                    result.Add(target);
                }
            }
            return result;
        }

        private List<ReflectedValue> ReflectedMembers(Type type)
        {
            List<ReflectedValue> result;
            if (_reflectedValues.TryGetValue(type, out result)) return result;
            result = new List<ReflectedValue>();

            BindingFlags flags = BindingFlags.Instance | BindingFlags.Public
                | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            Type current = type;
            while (current != null && current != typeof(object)
                && current != typeof(MonoBehaviour))
            {
                FieldInfo[] fields = current.GetFields(flags);
                for (int i = 0; i < fields.Length; i++)
                {
                    if (IsContainerValueType(fields[i].FieldType))
                        result.Add(new ReflectedValue(fields[i]));
                }
                PropertyInfo[] properties = current.GetProperties(flags);
                for (int i = 0; i < properties.Length; i++)
                {
                    if (properties[i].CanRead
                        && properties[i].GetIndexParameters().Length == 0
                        && IsContainerValueType(properties[i].PropertyType))
                        result.Add(new ReflectedValue(properties[i]));
                }
                current = current.BaseType;
            }
            _reflectedValues[type] = result;
            return result;
        }

        private static bool IsContainerValueType(Type type)
        {
            return type == typeof(ItemsContainer) || type == typeof(Equipment);
        }

        private static ContainerTarget AsContainerTarget(object value)
        {
            ItemsContainer items = value as ItemsContainer;
            if (items != null && items.tr != null)
                return new ContainerTarget(ContainerUid(items), items, null);

            Equipment equipment = value as Equipment;
            if (equipment != null && equipment.owner != null)
                return new ContainerTarget(ContainerUid(equipment), null, equipment);
            return null;
        }

        // ------------------------------------------------------------------
        // IDs, guards and small helpers
        // ------------------------------------------------------------------

        internal static string ContainerUid(ItemsContainer container)
        {
            return container != null ? Plugin.UidOf(container.tr) : "";
        }

        internal static string ContainerUid(Equipment equipment)
        {
            return equipment != null ? Plugin.UidOf(equipment.tr) : "";
        }

        internal static string ItemUid(Pickupable pickupable)
        {
            if (pickupable == null) return "";
            UniqueIdentifier ui = pickupable.GetComponent<UniqueIdentifier>();
            if (ui == null) ui = pickupable.GetComponentInChildren<UniqueIdentifier>(true);
            return ui != null ? ui.Id : "";
        }

        internal static bool IsShared(ItemsContainer container)
        {
            return container != null && container.tr != null
                && container.tr.GetComponentInParent<Player>() == null;
        }

        internal static bool IsShared(Equipment equipment)
        {
            return equipment != null && equipment.owner != null
                && equipment.owner.GetComponentInParent<Player>() == null;
        }

        internal bool RequireIds(string itemUid, string containerUid,
            Pickupable item, string operation)
        {
            if (string.IsNullOrEmpty(itemUid))
            {
                WarnMissingItemUid(item, operation);
                return false;
            }
            if (string.IsNullOrEmpty(containerUid))
            {
                LogWarning("容器没有 UniqueIdentifier，跳过 " + operation);
                return false;
            }
            return true;
        }

        private void WarnMissingItemUid(Pickupable item, string operation)
        {
            string key = operation + ":" + (item != null ? item.name : "null");
            if (_warnedItemUid.Add(key))
                LogWarning("物品没有自己的 UniqueIdentifier: " + key + "（跳过同步）");
        }

        private void DiscardReconstructed(Pickupable pickupable)
        {
            if (pickupable == null || !_reconstructed.Remove(pickupable)) return;
            _computedEchoObjects[pickupable] =
                UnityEngine.Time.unscaledTime + 5f;
            if (pickupable.gameObject != null)
                UnityEngine.Object.Destroy(pickupable.gameObject);
        }

        private void DetachWithoutDestroy(
            ItemsContainer container, Pickupable pickupable)
        {
            if (container == null || pickupable == null) return;
            string uid = ItemUid(pickupable);
            container.RemoveItem(pickupable, false);
            if (!string.IsNullOrEmpty(uid))
            {
                _detachedItems[uid] = new DetachedItem
                {
                    Pickupable = pickupable,
                    ExpiresAt = UnityEngine.Time.unscaledTime + 2f,
                };
            }
        }

        private static Pickupable FindInItemsContainer(ItemsContainer container, string itemUid)
        {
            if (string.IsNullOrEmpty(itemUid)) return null;
            foreach (InventoryItem item in container)
            {
                if (item != null && item.item != null && ItemUid(item.item) == itemUid)
                    return item.item;
            }
            return null;
        }

        private static string FindEquipmentSlot(Equipment equipment, Pickupable pickupable)
        {
            if (pickupable == null) return "";
            Dictionary<string, InventoryItem>.Enumerator slots = equipment.GetEquipment();
            while (slots.MoveNext())
            {
                InventoryItem item = slots.Current.Value;
                if (item != null && item.item == pickupable) return slots.Current.Key;
            }
            return "";
        }

        private void RunApplying(Action action)
        {
            _applying++;
            try { action(); }
            finally { _applying--; }
        }

        private static void LogInfo(string message)
        {
            Plugin.Log.LogInfo("BZM-WORLD " + message);
        }

        private static void LogWarning(string message)
        {
            Plugin.Log.LogWarning("BZM-WORLD " + message);
        }

        private sealed class DesiredState
        {
            public readonly long Version;
            public readonly Dictionary<string, SyncContainerItem> Items =
                new Dictionary<string, SyncContainerItem>(StringComparer.Ordinal);

            public DesiredState(long version) { Version = version; }
        }

        private sealed class DetachedItem
        {
            public Pickupable Pickupable;
            public float ExpiresAt;
        }

        private sealed class ContainerTarget
        {
            public readonly string Uid;
            public readonly ItemsContainer Items;
            public readonly Equipment Equipment;
            public Transform Owner;

            public ContainerTarget(string uid, ItemsContainer items, Equipment equipment)
            {
                Uid = uid;
                Items = items;
                Equipment = equipment;
            }

            public bool IsShared
            {
                get
                {
                    return Items != null
                        ? UnityContainerWorld.IsShared(Items)
                        : UnityContainerWorld.IsShared(Equipment);
                }
            }
        }

        private sealed class ReflectedValue
        {
            private readonly FieldInfo _field;
            private readonly PropertyInfo _property;

            public ReflectedValue(FieldInfo field) { _field = field; }
            public ReflectedValue(PropertyInfo property) { _property = property; }

            public object Read(object owner)
            {
                return _field != null
                    ? _field.GetValue(owner)
                    : _property.GetValue(owner, null);
            }
        }
    }
}
