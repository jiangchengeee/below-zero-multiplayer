using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BelowZeroMultiplayer.WorldSync.Core;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    internal sealed class PlayerItemState
    {
        public string Uid;
        public int TechType;
        public string Slot;
    }

    internal sealed class PlayerStateSnapshot
    {
        public readonly List<PlayerItemState> Inventory = new List<PlayerItemState>();
        public readonly List<PlayerItemState> Equipment = new List<PlayerItemState>();
        public readonly Dictionary<int, string> QuickSlots = new Dictionary<int, string>();
        public float HealthFraction = 1f;
        public float Food;
        public float Water;
        public float Heat = 50f;
        public float MaxHeat = 100f;
    }

    /// <summary>
    /// Applies one identity's private inventory/equipment snapshot. These items
    /// are deliberately outside shared-container replication and spatial
    /// interest: only the same persistent identity receives this state.
    /// </summary>
    internal sealed class UnityPlayerStateWorld
    {
        private readonly Plugin _plugin;
        private readonly HashSet<Pickupable> _reconstructed =
            new HashSet<Pickupable>();
        private int _applying;
        private int _pendingSpawns;
        private string[] _quickBindings = new string[0];

        public UnityPlayerStateWorld(Plugin plugin)
        {
            _plugin = plugin;
        }

        public bool IsApplying
        {
            get { return _applying > 0 || _pendingSpawns > 0; }
        }

        /// <summary>
        /// First join has no server-side personal state yet. The imported base
        /// save contains one player's inventory, so deterministically re-key
        /// every personal item by identity before publishing the baseline.
        /// This prevents two players from owning identical item UIDs.
        /// </summary>
        public void RekeyPersonalItems(string identity)
        {
            Inventory inventory = Inventory.main;
            if (inventory == null || string.IsNullOrEmpty(identity)) return;
            HashSet<Pickupable> seen = new HashSet<Pickupable>();
            if (inventory.container != null)
            {
                foreach (InventoryItem item in inventory.container)
                    if (item != null && item.item != null) Rekey(item.item, identity, seen);
            }
            if (inventory.equipment != null)
            {
                Dictionary<string, InventoryItem>.Enumerator slots =
                    inventory.equipment.GetEquipment();
                while (slots.MoveNext())
                    if (slots.Current.Value != null && slots.Current.Value.item != null)
                        Rekey(slots.Current.Value.item, identity, seen);
            }
        }

        public PlayerStateSnapshot Capture()
        {
            PlayerStateSnapshot snapshot = new PlayerStateSnapshot();
            Inventory inventory = Inventory.main;
            if (inventory == null || inventory.container == null) return snapshot;
            foreach (InventoryItem item in inventory.container)
            {
                PlayerItemState state = CaptureItem(item, "");
                if (state != null) snapshot.Inventory.Add(state);
            }
            snapshot.Inventory.Sort(delegate(PlayerItemState a, PlayerItemState b)
            {
                return string.CompareOrdinal(a.Uid, b.Uid);
            });

            if (inventory.equipment != null)
            {
                Dictionary<string, InventoryItem>.Enumerator slots =
                    inventory.equipment.GetEquipment();
                while (slots.MoveNext())
                {
                    PlayerItemState state = CaptureItem(
                        slots.Current.Value, slots.Current.Key);
                    if (state != null) snapshot.Equipment.Add(state);
                }
            }
            snapshot.Equipment.Sort(delegate(PlayerItemState a, PlayerItemState b)
            {
                int slot = string.CompareOrdinal(a.Slot, b.Slot);
                return slot != 0 ? slot : string.CompareOrdinal(a.Uid, b.Uid);
            });

            if (inventory.quickSlots != null)
            {
                int count = inventory.quickSlots.GetSlotCount();
                for (int index = 0; index < count; index++)
                {
                    InventoryItem item = inventory.quickSlots.GetSlotItem(index);
                    if (item == null || item.item == null) continue;
                    string uid = UnityContainerWorld.ItemUid(item.item);
                    if (!string.IsNullOrEmpty(uid)) snapshot.QuickSlots[index] = uid;
                }
            }

            Player player = Player.main;
            if (player != null)
            {
                LiveMixin live = player.liveMixin;
                if (live != null && live.maxHealth > 0f)
                    snapshot.HealthFraction = Mathf.Clamp01(live.health / live.maxHealth);
                Survival survival = player.GetComponent<Survival>();
                if (survival != null)
                {
                    snapshot.Food = survival.food;
                    snapshot.Water = survival.water;
                }
                BodyTemperature heat = player.GetComponent<BodyTemperature>();
                if (heat != null)
                {
                    snapshot.Heat = heat.currentBodyHeatValue;
                    snapshot.MaxHeat = Math.Max(1f, heat.maxBodyHeatValue);
                }
            }
            return snapshot;
        }

        public bool Apply(PlayerStateSnapshot snapshot)
        {
            Inventory inventory = Inventory.main;
            if (inventory == null || inventory.container == null || snapshot == null)
                return false;
            _applying++;
            try
            {
                ReconcileInventory(inventory, snapshot.Inventory);
                ReconcileEquipment(inventory, snapshot.Equipment);
                _quickBindings = new string[Math.Max(0,
                    inventory.quickSlots != null ? inventory.quickSlots.GetSlotCount() : 0)];
                for (int i = 0; i < _quickBindings.Length; i++) _quickBindings[i] = "";
                foreach (KeyValuePair<int, string> pair in snapshot.QuickSlots)
                {
                    if (pair.Key >= 0 && pair.Key < _quickBindings.Length)
                        _quickBindings[pair.Key] = pair.Value;
                }
                RestoreQuickBindings(inventory);
                ApplyVitals(snapshot);
            }
            finally
            {
                _applying--;
            }
            return true;
        }

        private void ReconcileInventory(
            Inventory inventory, List<PlayerItemState> desiredList)
        {
            Dictionary<string, PlayerItemState> desired =
                new Dictionary<string, PlayerItemState>(StringComparer.Ordinal);
            for (int i = 0; i < desiredList.Count; i++)
                desired[desiredList[i].Uid] = desiredList[i];

            List<Pickupable> remove = new List<Pickupable>();
            HashSet<string> kept = new HashSet<string>(StringComparer.Ordinal);
            foreach (InventoryItem item in inventory.container)
            {
                if (item == null || item.item == null) continue;
                string uid = UnityContainerWorld.ItemUid(item.item);
                if (string.IsNullOrEmpty(uid) || !desired.ContainsKey(uid)
                    || !kept.Add(uid))
                    remove.Add(item.item);
            }
            for (int i = 0; i < remove.Count; i++)
            {
                inventory.container.RemoveItem(remove[i], true);
                Discard(remove[i]);
            }
            for (int i = 0; i < desiredList.Count; i++)
            {
                PlayerItemState wanted = desiredList[i];
                if (FindInContainer(inventory.container, wanted.Uid) != null) continue;
                Pickupable existing = Plugin.FindPickupableByUid(wanted.Uid);
                if (existing != null)
                {
                    InstallInInventory(inventory.container, existing);
                    continue;
                }
                SpawnMissing(wanted, false);
            }
        }

        private void ReconcileEquipment(
            Inventory inventory, List<PlayerItemState> desiredList)
        {
            Equipment equipment = inventory.equipment;
            if (equipment == null) return;
            Dictionary<string, PlayerItemState> bySlot =
                new Dictionary<string, PlayerItemState>(StringComparer.Ordinal);
            for (int i = 0; i < desiredList.Count; i++)
                bySlot[desiredList[i].Slot] = desiredList[i];
            Dictionary<string, InventoryItem>.Enumerator current =
                equipment.GetEquipment();
            List<string> removeSlots = new List<string>();
            while (current.MoveNext())
            {
                PlayerItemState wanted;
                string uid = current.Current.Value != null
                    && current.Current.Value.item != null
                    ? UnityContainerWorld.ItemUid(current.Current.Value.item) : "";
                if (!bySlot.TryGetValue(current.Current.Key, out wanted)
                    || wanted.Uid != uid)
                    removeSlots.Add(current.Current.Key);
            }
            for (int i = 0; i < removeSlots.Count; i++)
                equipment.RemoveItem(removeSlots[i], true, false);
            for (int i = 0; i < desiredList.Count; i++)
            {
                PlayerItemState wanted = desiredList[i];
                InventoryItem occupied = equipment.GetItemInSlot(wanted.Slot);
                if (occupied != null && occupied.item != null
                    && UnityContainerWorld.ItemUid(occupied.item) == wanted.Uid) continue;
                Pickupable pickupable = Plugin.FindPickupableByUid(wanted.Uid);
                if (pickupable != null)
                {
                    if (pickupable.gameObject.activeInHierarchy) pickupable.Pickup(false);
                    equipment.AddItem(wanted.Slot, new InventoryItem(pickupable), true);
                }
                else
                {
                    SpawnMissing(wanted, true);
                }
            }
        }

        private void InstallInInventory(ItemsContainer container, Pickupable pickupable)
        {
            if (container.Contains(pickupable)) return;
            if (pickupable.gameObject.activeInHierarchy) pickupable.Pickup(false);
            container.UnsafeAdd(new InventoryItem(pickupable));
        }

        private void SpawnMissing(PlayerItemState wanted, bool equipment)
        {
            _pendingSpawns++;
            UWE.CoroutineHost.StartCoroutine(SpawnCoroutine(wanted, equipment));
        }

        private IEnumerator SpawnCoroutine(PlayerItemState wanted, bool equipment)
        {
            TaskResult<GameObject> result = new TaskResult<GameObject>();
            TechType tech = (TechType)wanted.TechType;
            yield return CraftData.InstantiateFromPrefabAsync(tech, result, false);
            GameObject go = null;
            try { go = result.Get(); } catch { }
            Pickupable pickupable = go != null ? go.GetComponent<Pickupable>() : null;
            if (pickupable == null)
            {
                if (go != null) UnityEngine.Object.Destroy(go);
                _pendingSpawns--;
                yield break;
            }
            UniqueIdentifier ui = go.GetComponent<UniqueIdentifier>();
            if (ui == null) ui = go.AddComponent<UniqueIdentifier>();
            ui.Id = wanted.Uid;
            _reconstructed.Add(pickupable);
            Inventory inventory = Inventory.main;
            if (inventory != null)
            {
                if (equipment)
                {
                    if (pickupable.gameObject.activeInHierarchy) pickupable.Pickup(false);
                    if (inventory.equipment != null)
                        inventory.equipment.AddItem(
                            wanted.Slot, new InventoryItem(pickupable), true);
                }
                else
                {
                    InstallInInventory(inventory.container, pickupable);
                }
                RestoreQuickBindings(inventory);
            }
            _pendingSpawns--;
        }

        private void RestoreQuickBindings(Inventory inventory)
        {
            try
            {
                if (inventory != null && inventory.quickSlots != null
                    && _quickBindings.Length == inventory.quickSlots.GetSlotCount())
                    inventory.quickSlots.RestoreBinding(_quickBindings);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-PLAYER 恢复快捷栏失败: " + e.Message);
            }
        }

        private static void ApplyVitals(PlayerStateSnapshot snapshot)
        {
            Player player = Player.main;
            if (player == null) return;
            LiveMixin live = player.liveMixin;
            if (live != null && live.maxHealth > 0f)
                live.health = Mathf.Clamp01(snapshot.HealthFraction) * live.maxHealth;
            Survival survival = player.GetComponent<Survival>();
            if (survival != null)
            {
                survival.food = snapshot.Food;
                survival.water = snapshot.Water;
            }
            BodyTemperature heat = player.GetComponent<BodyTemperature>();
            if (heat != null)
            {
                float max = Math.Max(1f, heat.maxBodyHeatValue);
                heat.currentColdMeterValue = Mathf.Clamp(
                    max - snapshot.Heat, 0f, max);
            }
        }

        private void Discard(Pickupable pickupable)
        {
            if (pickupable == null) return;
            try { UnityEngine.Object.Destroy(pickupable.gameObject); }
            catch { }
            _reconstructed.Remove(pickupable);
        }

        private static PlayerItemState CaptureItem(
            InventoryItem item, string slot)
        {
            if (item == null || item.item == null) return null;
            string uid = UnityContainerWorld.ItemUid(item.item);
            if (string.IsNullOrEmpty(uid)) return null;
            return new PlayerItemState
            {
                Uid = uid,
                TechType = (int)item.item.GetTechType(),
                Slot = slot ?? "",
            };
        }

        private static void Rekey(
            Pickupable pickupable, string identity, HashSet<Pickupable> seen)
        {
            if (pickupable == null || !seen.Add(pickupable)) return;
            UniqueIdentifier ui = pickupable.GetComponent<UniqueIdentifier>();
            if (ui == null) ui = pickupable.GetComponentInChildren<UniqueIdentifier>(true);
            if (ui == null) return;
            string old = ui.Id ?? "";
            if (old.Length == 0) return;
            byte[] digest;
            using (SHA256 sha = SHA256.Create())
                digest = sha.ComputeHash(Encoding.UTF8.GetBytes(identity + "\0" + old));
            byte[] guidBytes = new byte[16];
            Array.Copy(digest, guidBytes, guidBytes.Length);
            ui.Id = new Guid(guidBytes).ToString("D");
        }

        private static Pickupable FindInContainer(
            ItemsContainer container, string uid)
        {
            foreach (InventoryItem item in container)
            {
                if (item == null || item.item == null) continue;
                if (UnityContainerWorld.ItemUid(item.item) == uid) return item.item;
            }
            return null;
        }
    }
}
