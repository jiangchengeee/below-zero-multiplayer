using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Replicates the contents of persistent world containers.
    ///
    /// There are two paths, both idempotent:
    ///   - full snapshots: sent when a player enters the world and answers INWORLD;
    ///   - live deltas: add/remove events on ItemsContainer and Equipment.
    ///
    /// A snapshot is split into small reliable chunks. The receiver keeps the chunks
    /// until the complete set arrives, then reconciles the local container with the
    /// snapshot. Mutations that arrive before their container is streamed into the
    /// world are queued and replayed in order.
    ///
    /// Player inventories are deliberately excluded: each player owns their own
    /// inventory, while storage containers remain part of the shared world.
    /// </summary>
    internal sealed partial class ContainerReplication
    {
        private const int SnapshotChunkSize = 8;
        private const int MaxSnapshotChunks = 256;
        private const int MaxIncomingSnapshots = 128;
        private const int MaxQueuedWorkPerContainer = 256;
        private const int MaxOutboundPerFrame = 8;
        private const float RetryPendingInterval = 0.25f;
        private const float IncomingSnapshotLifetime = 15f;

        private readonly Plugin _plugin;
        private readonly Dictionary<string, IncomingSnapshot> _incoming =
            new Dictionary<string, IncomingSnapshot>(StringComparer.Ordinal);
        private readonly Dictionary<string, Queue<PendingWork>> _pendingWork =
            new Dictionary<string, Queue<PendingWork>>(StringComparer.Ordinal);
        private readonly Dictionary<string, DesiredContainer> _desired =
            new Dictionary<string, DesiredContainer>(StringComparer.Ordinal);
        private readonly HashSet<string> _spawning =
            new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _warnedItemUid =
            new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _warnedUnloaded =
            new HashSet<string>(StringComparer.Ordinal);
        private readonly Queue<OutboundMessage> _outbound = new Queue<OutboundMessage>();

        private long _generation;
        private float _publishAt = -1f;
        private float _retryAt;
        private int _applying;
        private string _pendingSnapshotGeneration;

        public ContainerReplication(Plugin plugin)
        {
            _plugin = plugin;
        }

        // ---------------------------------------------------------------------
        // Public entry points used by Plugin and the thin Harmony patches.
        // ---------------------------------------------------------------------

        public void NotifyItemsContainerAdded(ItemsContainer container, InventoryItem item)
        {
            if (IsSuppressed() || container == null || item == null || item.item == null) return;
            if (!_plugin.CanReplicateContainers || !IsShared(container)) return;

            string itemUid = ItemUid(item.item);
            string containerUid = ContainerUid(container);
            if (!HasIds(itemUid, containerUid, item.item, "add")) return;

            Send("CONT_MOVE", itemUid, containerUid,
                ((int)item.item.GetTechType()).ToString(CultureInfo.InvariantCulture));
        }

        public void NotifyItemsContainerRemoved(ItemsContainer container, InventoryItem item)
        {
            if (IsSuppressed() || container == null || item == null || item.item == null) return;
            if (!_plugin.CanReplicateContainers || !IsShared(container)) return;

            string itemUid = ItemUid(item.item);
            string containerUid = ContainerUid(container);
            if (!HasIds(itemUid, containerUid, item.item, "remove")) return;

            Send("CONT_TAKE", itemUid, containerUid);
        }

        public void NotifyEquipmentAdded(Equipment equipment, string slot, InventoryItem item)
        {
            if (IsSuppressed() || equipment == null || item == null || item.item == null) return;
            if (string.IsNullOrEmpty(slot) || !_plugin.CanReplicateContainers || !IsShared(equipment)) return;

            string itemUid = ItemUid(item.item);
            string containerUid = ContainerUid(equipment);
            if (!HasIds(itemUid, containerUid, item.item, "equip")) return;

            Send("CONT_EQUIP", itemUid, containerUid,
                ((int)item.item.GetTechType()).ToString(CultureInfo.InvariantCulture), slot);
        }

        public void NotifyEquipmentRemoved(Equipment equipment, string slot, InventoryItem item)
        {
            if (IsSuppressed() || equipment == null || item == null || item.item == null) return;
            if (string.IsNullOrEmpty(slot) || !_plugin.CanReplicateContainers || !IsShared(equipment)) return;

            string itemUid = ItemUid(item.item);
            string containerUid = ContainerUid(equipment);
            if (!HasIds(itemUid, containerUid, item.item, "unequip")) return;

            Send("CONT_UNEQUIP", itemUid, containerUid, slot);
        }

        /// <summary>Publish all containers currently streamed in after a short debounce.</summary>
        public void RequestPublish(float delaySeconds)
        {
            if (!_plugin.CanPublishContainerSnapshots) return;
            float due = Time.unscaledTime + Mathf.Max(0f, delaySeconds);
            if (_publishAt < 0f || due < _publishAt) _publishAt = due;
        }

        public void OnPeerEnteredWorld()
        {
            // INWORLD is broadcast after the joining client has finished loading.
            // Existing players answer with their current state, including changes made
            // after the room save was uploaded.
            RequestPublish(0.75f);
        }

        public void ResetSession()
        {
            _incoming.Clear();
            _pendingWork.Clear();
            _desired.Clear();
            _spawning.Clear();
            _warnedUnloaded.Clear();
            _outbound.Clear();
            _publishAt = -1f;
            _pendingSnapshotGeneration = null;
        }

        public void Update()
        {
            FlushOutbound();
            if (_publishAt >= 0f && Time.unscaledTime >= _publishAt
                && _plugin.CanPublishContainerSnapshots
                && _pendingSnapshotGeneration == null
                && _outbound.Count == 0)
            {
                _publishAt = -1f;
                _pendingSnapshotGeneration =
                    Plugin.Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)
                    + "-" + (++_generation).ToString(CultureInfo.InvariantCulture);
                // The server starts buffering live deltas before we capture.
                // We publish only after this BEGIN comes back, which guarantees
                // all earlier server-ordered changes are already in our inbox.
                _plugin.SendWorldState("CONT_SYNC_BEGIN", _pendingSnapshotGeneration);
            }

            if (Time.unscaledTime >= _retryAt)
            {
                _retryAt = Time.unscaledTime + RetryPendingInterval;
                PruneIncomingSnapshots();
                FlushPendingWork();
            }
        }

        public bool HandleNetworkMessage(NetMessage msg)
        {
            if (msg.Args == null || msg.Args.Length == 0) return false;
            if (!_plugin.CanAcceptContainerMessages) return true;

            int sender = msg.IntArg(0);
            // Container changes are echoed to their sender too. Applying our own
            // change again is idempotent, and the echo gives every client the same
            // server-defined order when two players mutate one container at once.

            switch (msg.Type)
            {
                case "CONT_SYNC":
                    OnSnapshotChunk(msg);
                    return true;
                case "CONT_SYNC_BEGIN":
                    OnSnapshotBegin(msg);
                    return true;
                case "CONT_SYNC_END":
                    return true;
                case "CONT_MOVE":
                case "CONT_TAKE":
                case "CONT_EQUIP":
                case "CONT_UNEQUIP":
                    OnDelta(msg);
                    return true;
                default:
                    return false;
            }
        }

        // ---------------------------------------------------------------------
        // Publishing snapshots and deltas.
        // ---------------------------------------------------------------------

        private void PublishLoadedContainers()
        {
            string generation = _pendingSnapshotGeneration;
            if (string.IsNullOrEmpty(generation)) return;
            List<ContainerTarget> containers = FindLoadedSharedContainers();
            int snapshots = 0;
            int entries = 0;

            for (int i = 0; i < containers.Count; i++)
            {
                ContainerTarget target = containers[i];
                List<SnapshotItem> items = ReadSnapshot(target);

                int chunks = Mathf.Max(1, (items.Count + SnapshotChunkSize - 1) / SnapshotChunkSize);
                for (int chunk = 0; chunk < chunks; chunk++)
                {
                    List<string> args = new List<string>(4 + SnapshotChunkSize * 3);
                    args.Add(target.Uid);
                    args.Add(generation);
                    args.Add(chunk.ToString(CultureInfo.InvariantCulture));
                    args.Add(chunks.ToString(CultureInfo.InvariantCulture));

                    int end = Mathf.Min(items.Count, (chunk + 1) * SnapshotChunkSize);
                    for (int itemIndex = chunk * SnapshotChunkSize; itemIndex < end; itemIndex++)
                    {
                        SnapshotItem item = items[itemIndex];
                        args.Add(item.ItemUid);
                        args.Add(item.TechType.ToString(CultureInfo.InvariantCulture));
                        args.Add(item.Slot ?? "");
                    }
                    _outbound.Enqueue(new OutboundMessage("CONT_SYNC", args.ToArray()));
                }

                snapshots++;
                entries += items.Count;
            }

            _outbound.Enqueue(new OutboundMessage("CONT_SYNC_END", new[] { generation }));
            _pendingSnapshotGeneration = null;
            Plugin.Log.LogInfo("BZM-WORLD 容器快照 → " + snapshots + " 个容器 / "
                + entries + " 件物品（按帧发送）");
        }

        private void OnSnapshotBegin(NetMessage msg)
        {
            string generation = msg.Arg(1);
            if (string.IsNullOrEmpty(_pendingSnapshotGeneration)
                || generation != _pendingSnapshotGeneration
                || !_plugin.CanPublishContainerSnapshots) return;

            PublishLoadedContainers();
        }

        private void Send(string type, params string[] args)
        {
            // Once snapshot chunks are queued, later live deltas must queue
            // behind them. Otherwise a delta could arrive first and be
            // overwritten by the older snapshot when its last chunk arrives.
            if (_outbound.Count > 0)
            {
                _outbound.Enqueue(new OutboundMessage(type, args));
                return;
            }
            _plugin.SendWorldState(type, args);
        }

        private void FlushOutbound()
        {
            int sent = 0;
            while (_outbound.Count > 0 && sent < MaxOutboundPerFrame
                && _plugin.CanReplicateContainers)
            {
                OutboundMessage message = _outbound.Dequeue();
                _plugin.SendWorldState(message.Type, message.Args);
                sent++;
            }
        }

        private List<SnapshotItem> ReadSnapshot(ContainerTarget target)
        {
            List<SnapshotItem> items = new List<SnapshotItem>();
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
                    items.Add(new SnapshotItem(uid, (int)item.item.GetTechType(), ""));
                }
            }
            else if (target.Equipment != null)
            {
                Dictionary<string, InventoryItem>.Enumerator slots = target.Equipment.GetEquipment();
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
                    items.Add(new SnapshotItem(uid, (int)item.item.GetTechType(), slots.Current.Key));
                }
            }

            items.Sort(delegate(SnapshotItem a, SnapshotItem b)
            {
                return string.CompareOrdinal(a.ItemUid, b.ItemUid);
            });
            return items;
        }

        // ---------------------------------------------------------------------
        // Receiving snapshots and assembling reliable chunks.
        // ---------------------------------------------------------------------

        private void OnSnapshotChunk(NetMessage msg)
        {
            int sender = msg.IntArg(0);
            string containerUid = msg.Arg(1);
            string generation = msg.Arg(2);
            int chunkIndex = msg.IntArg(3, -1);
            int chunkCount = msg.IntArg(4, -1);
            int payloadLength = msg.Args.Length - 5;

            if (string.IsNullOrEmpty(containerUid) || string.IsNullOrEmpty(generation)
                || chunkCount < 1 || chunkCount > MaxSnapshotChunks
                || chunkIndex < 0 || chunkIndex >= chunkCount
                || payloadLength < 0 || payloadLength % 3 != 0) return;

            string key = sender.ToString(CultureInfo.InvariantCulture) + "|"
                + containerUid + "|" + generation;
            IncomingSnapshot snapshot;
            if (!_incoming.TryGetValue(key, out snapshot))
            {
                if (_incoming.Count >= MaxIncomingSnapshots)
                {
                    Plugin.Log.LogWarning("BZM-WORLD 丢弃过快到达的容器快照（待拼装数量已满）");
                    return;
                }
                snapshot = new IncomingSnapshot(containerUid, chunkCount);
                _incoming[key] = snapshot;
            }
            if (snapshot.Chunks != chunkCount) return;

            List<SnapshotItem> chunk = new List<SnapshotItem>(payloadLength / 3);
            for (int i = 5; i + 2 < msg.Args.Length; i += 3)
            {
                int techType;
                if (string.IsNullOrEmpty(msg.Arg(i))
                    || !int.TryParse(msg.Arg(i + 1), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out techType)) return;
                chunk.Add(new SnapshotItem(msg.Arg(i), techType, msg.Arg(i + 2)));
            }

            if (snapshot.Parts[chunkIndex] == null) snapshot.Remaining--;
            snapshot.Parts[chunkIndex] = chunk;
            if (snapshot.Remaining != 0) return;

            _incoming.Remove(key);
            List<SnapshotItem> items = new List<SnapshotItem>();
            for (int i = 0; i < snapshot.Parts.Length; i++)
            {
                items.AddRange(snapshot.Parts[i]);
            }

            ApplyCompletedSnapshot(containerUid, new PendingWork
            {
                Kind = PendingKind.Snapshot,
                Snapshot = items
            }, snapshot.DeferredDeltas);
        }

        private void PruneIncomingSnapshots()
        {
            if (_incoming.Count == 0) return;
            List<string> expired = null;
            foreach (KeyValuePair<string, IncomingSnapshot> pair in _incoming)
            {
                if (Time.unscaledTime - pair.Value.CreatedAt <= IncomingSnapshotLifetime) continue;
                if (expired == null) expired = new List<string>();
                expired.Add(pair.Key);
            }
            if (expired == null) return;
            for (int i = 0; i < expired.Count; i++)
            {
                IncomingSnapshot snapshot = _incoming[expired[i]];
                _incoming.Remove(expired[i]);
                for (int k = 0; k < snapshot.DeferredDeltas.Count; k++)
                {
                    QueueWork(snapshot.ContainerUid, snapshot.DeferredDeltas[k]);
                }
            }
        }

        private void OnDelta(NetMessage msg)
        {
            string containerUid = msg.Arg(2);
            if (string.IsNullOrEmpty(containerUid) || msg.Arg(1) == "") return;
            PendingWork work = new PendingWork
            {
                Kind = PendingKind.Delta,
                Message = msg,
                MessageType = msg.Type
            };

            // While a snapshot is being assembled, applying a newer delta first
            // would let the older snapshot overwrite it when the final chunk
            // arrives. Hold deltas and replay them immediately after the snapshot.
            IncomingSnapshot assembling = FindAssemblingSnapshot(containerUid);
            if (assembling != null)
            {
                assembling.DeferredDeltas.Add(work);
                return;
            }
            EnqueueOrApply(containerUid, work);
        }

        private IncomingSnapshot FindAssemblingSnapshot(string containerUid)
        {
            IncomingSnapshot result = null;
            foreach (IncomingSnapshot snapshot in _incoming.Values)
            {
                if (snapshot.ContainerUid != containerUid) continue;
                if (result == null || snapshot.CreatedAt > result.CreatedAt) result = snapshot;
            }
            return result;
        }

        private void ApplyCompletedSnapshot(string containerUid, PendingWork snapshotWork,
            List<PendingWork> deferredDeltas)
        {
            ContainerTarget target = ResolveContainer(containerUid);
            bool hasEarlierWork = _pendingWork.ContainsKey(containerUid);
            if (target == null || hasEarlierWork)
            {
                QueueWork(containerUid, snapshotWork);
                for (int i = 0; i < deferredDeltas.Count; i++)
                {
                    QueueWork(containerUid, deferredDeltas[i]);
                }
                return;
            }

            ApplyWork(target, snapshotWork);
            for (int i = 0; i < deferredDeltas.Count; i++)
            {
                target = ResolveContainer(containerUid);
                if (target == null)
                {
                    for (int k = i; k < deferredDeltas.Count; k++)
                    {
                        QueueWork(containerUid, deferredDeltas[k]);
                    }
                    return;
                }
                ApplyWork(target, deferredDeltas[i]);
            }
        }

        private void EnqueueOrApply(string containerUid, PendingWork work)
        {
            ContainerTarget target = ResolveContainer(containerUid);
            if (target != null)
            {
                ApplyWork(target, work);
                return;
            }

            QueueWork(containerUid, work);
        }

        private void QueueWork(string containerUid, PendingWork work)
        {
            Queue<PendingWork> queue;
            if (!_pendingWork.TryGetValue(containerUid, out queue))
            {
                queue = new Queue<PendingWork>();
                _pendingWork[containerUid] = queue;
            }
            if (queue.Count >= MaxQueuedWorkPerContainer)
            {
                Plugin.Log.LogWarning("BZM-WORLD 容器 " + containerUid + " 的待处理消息过多，清空重建");
                queue.Clear();
            }
            queue.Enqueue(work);

            if (_warnedUnloaded.Add(containerUid))
            {
                Plugin.Log.LogInfo("BZM-WORLD 容器尚未加载，排队等待: " + containerUid);
            }
        }

        private void FlushPendingWork()
        {
            if (_pendingWork.Count == 0) return;

            List<string> ready = null;
            foreach (KeyValuePair<string, Queue<PendingWork>> pair in _pendingWork)
            {
                if (ResolveContainer(pair.Key) != null)
                {
                    if (ready == null) ready = new List<string>();
                    ready.Add(pair.Key);
                }
            }
            if (ready == null) return;

            for (int i = 0; i < ready.Count; i++)
            {
                string uid = ready[i];
                ContainerTarget target = ResolveContainer(uid);
                Queue<PendingWork> queue = _pendingWork[uid];
                while (queue.Count > 0 && target != null)
                {
                    ApplyWork(target, queue.Dequeue());
                    target = ResolveContainer(uid);
                }
                if (queue.Count == 0)
                {
                    _pendingWork.Remove(uid);
                    _warnedUnloaded.Remove(uid);
                    Plugin.Log.LogInfo("BZM-WORLD 延迟消息已应用: " + uid);
                }
            }
        }

        // ---------------------------------------------------------------------
        // Reconciliation. Every mutation is guarded so game events don't echo.
        // ---------------------------------------------------------------------

        private void ApplyWork(ContainerTarget target, PendingWork work)
        {
            if (work.Kind == PendingKind.Snapshot)
            {
                ApplySnapshot(target, work.Snapshot);
                return;
            }

            switch (work.MessageType)
            {
                case "CONT_MOVE":
                    ApplyMove(target, work.Message);
                    break;
                case "CONT_TAKE":
                    ApplyTake(target, work.Message);
                    break;
                case "CONT_EQUIP":
                    ApplyEquip(target, work.Message);
                    break;
                case "CONT_UNEQUIP":
                    ApplyUnequip(target, work.Message);
                    break;
            }
        }

        private void ApplySnapshot(ContainerTarget target, List<SnapshotItem> items)
        {
            DesiredContainer desired = new DesiredContainer();
            for (int i = 0; i < items.Count; i++)
            {
                SnapshotItem item = items[i];
                // An item can only live in one container. If another snapshot
                // previously placed it elsewhere, this newer state wins.
                ForgetDesiredItem(item.ItemUid);
                desired.Items[item.ItemUid] = item;
            }
            _desired[target.Uid] = desired;

            if (target.Items != null)
            {
                ReconcileItemsContainer(target.Items, desired);
            }
            else if (target.Equipment != null)
            {
                ReconcileEquipment(target.Equipment, desired);
            }
        }

        private void ReconcileItemsContainer(ItemsContainer container, DesiredContainer desired)
        {
            List<Pickupable> current = new List<Pickupable>();
            foreach (InventoryItem item in container)
            {
                if (item != null && item.item != null) current.Add(item.item);
            }

            RunApplying(delegate
            {
                for (int i = 0; i < current.Count; i++)
                {
                    Pickupable pickupable = current[i];
                    string uid = ItemUid(pickupable);
                    if (!string.IsNullOrEmpty(uid) && !desired.Items.ContainsKey(uid))
                    {
                        container.RemoveItem(pickupable, true);
                    }
                }
            });

            foreach (SnapshotItem item in desired.Items.Values)
            {
                Pickupable pickupable = Plugin.FindPickupableByUid(item.ItemUid);
                if (pickupable != null) InstallInItemsContainer(container, pickupable);
                else SpawnMissing(item, false);
            }
        }

        private void ReconcileEquipment(Equipment equipment, DesiredContainer desired)
        {
            Dictionary<string, string> currentSlots = new Dictionary<string, string>(StringComparer.Ordinal);
            Dictionary<string, InventoryItem>.Enumerator slots = equipment.GetEquipment();
            while (slots.MoveNext())
            {
                InventoryItem item = slots.Current.Value;
                if (item != null && item.item != null)
                {
                    currentSlots[slots.Current.Key] = ItemUid(item.item);
                }
            }

            RunApplying(delegate
            {
                foreach (KeyValuePair<string, string> slot in currentSlots)
                {
                    SnapshotItem wanted;
                    if (!desired.Items.TryGetValue(slot.Value, out wanted)
                        || wanted.Slot != slot.Key)
                    {
                        equipment.RemoveItem(slot.Key, true, false);
                    }
                }
            });

            foreach (SnapshotItem wanted in desired.Items.Values)
            {
                if (string.IsNullOrEmpty(wanted.Slot)) continue;
                InventoryItem occupied = equipment.GetItemInSlot(wanted.Slot);
                if (occupied != null && occupied.item != null
                    && ItemUid(occupied.item) == wanted.ItemUid) continue;

                Pickupable pickupable = Plugin.FindPickupableByUid(wanted.ItemUid);
                if (pickupable != null) InstallInEquipment(equipment, wanted.Slot, pickupable);
                else SpawnMissing(wanted, true);
            }
        }

        private void ApplyMove(ContainerTarget target, NetMessage msg)
        {
            string itemUid = msg.Arg(1);
            int techType = msg.IntArg(3, -1);
            string slot = target.Equipment != null ? msg.Arg(4) : "";
            SnapshotItem item = new SnapshotItem(itemUid, techType, slot);

            ForgetDesiredItem(itemUid);
            GetDesired(target.Uid).Items[itemUid] = item;

            Pickupable pickupable = Plugin.FindPickupableByUid(itemUid);
            if (pickupable == null)
            {
                SpawnMissing(item, target.Equipment != null);
                return;
            }
            if (target.Items != null) InstallInItemsContainer(target.Items, pickupable);
            else if (target.Equipment != null && !string.IsNullOrEmpty(slot))
                InstallInEquipment(target.Equipment, slot, pickupable);
        }

        private void ApplyTake(ContainerTarget target, NetMessage msg)
        {
            string itemUid = msg.Arg(1);
            DesiredContainer desired;
            if (_desired.TryGetValue(target.Uid, out desired)) desired.Items.Remove(itemUid);

            if (target.Items != null)
            {
                Pickupable pickupable = FindInItemsContainer(target.Items, itemUid);
                if (pickupable != null)
                {
                    RunApplying(delegate { target.Items.RemoveItem(pickupable, true); });
                }
            }
            else if (target.Equipment != null)
            {
                string slot = msg.Arg(3);
                InventoryItem item = string.IsNullOrEmpty(slot)
                    ? FindInEquipment(target.Equipment, itemUid)
                    : target.Equipment.GetItemInSlot(slot);
                if (item != null && item.item != null)
                {
                    string foundUid = ItemUid(item.item);
                    string foundSlot = FindEquipmentSlot(target.Equipment, item);
                    if (foundUid == itemUid && !string.IsNullOrEmpty(foundSlot))
                    {
                        RunApplying(delegate { target.Equipment.RemoveItem(foundSlot, true, false); });
                    }
                }
            }
        }

        private void ApplyEquip(ContainerTarget target, NetMessage msg)
        {
            if (target.Equipment == null) return;
            string itemUid = msg.Arg(1);
            int techType = msg.IntArg(3, -1);
            string slot = msg.Arg(4);
            if (string.IsNullOrEmpty(slot)) return;

            SnapshotItem item = new SnapshotItem(itemUid, techType, slot);
            ForgetDesiredItem(itemUid);
            GetDesired(target.Uid).Items[itemUid] = item;

            Pickupable pickupable = Plugin.FindPickupableByUid(itemUid);
            if (pickupable != null) InstallInEquipment(target.Equipment, slot, pickupable);
            else SpawnMissing(item, true);
        }

        private void ApplyUnequip(ContainerTarget target, NetMessage msg)
        {
            if (target.Equipment == null) return;
            string itemUid = msg.Arg(1);
            string slot = msg.Arg(3);
            DesiredContainer desired;
            if (_desired.TryGetValue(target.Uid, out desired)) desired.Items.Remove(itemUid);

            InventoryItem item = !string.IsNullOrEmpty(slot)
                ? target.Equipment.GetItemInSlot(slot)
                : FindInEquipment(target.Equipment, itemUid);
            if (item == null || item.item == null || ItemUid(item.item) != itemUid) return;

            string actualSlot = FindEquipmentSlot(target.Equipment, item);
            if (string.IsNullOrEmpty(actualSlot)) return;
            RunApplying(delegate { target.Equipment.RemoveItem(actualSlot, true, false); });
        }

        private void InstallInItemsContainer(ItemsContainer container, Pickupable pickupable)
        {
            if (container.Contains(pickupable)) return;
            RunApplying(delegate
            {
                // A world pickup is still active. Pickup(false) disables its colliders,
                // unregisters it from the streamer and makes it safe to store.
                if (pickupable.gameObject.activeInHierarchy) pickupable.Pickup(false);
                container.UnsafeAdd(new InventoryItem(pickupable));
            });
        }

        private void InstallInEquipment(Equipment equipment, string slot, Pickupable pickupable)
        {
            RunApplying(delegate
            {
                string oldSlot = FindEquipmentSlot(equipment, pickupable);
                if (oldSlot == slot) return;
                if (!string.IsNullOrEmpty(oldSlot)) equipment.RemoveItem(oldSlot, true, false);

                InventoryItem occupied = equipment.GetItemInSlot(slot);
                if (occupied != null) equipment.RemoveItem(slot, true, false);
                if (pickupable.gameObject.activeInHierarchy) pickupable.Pickup(false);

                InventoryItem installed = new InventoryItem(pickupable);
                if (!equipment.AddItem(slot, installed, true))
                {
                    Plugin.Log.LogWarning("BZM-WORLD 无法把 " + pickupable.GetTechType()
                        + " 安装到装备槽 " + slot);
                }
            });
        }

        private void SpawnMissing(SnapshotItem item, bool equipment)
        {
            if (item.TechType < 0 || !Enum.IsDefined(typeof(TechType), item.TechType))
            {
                Plugin.Log.LogWarning("BZM-WORLD 快照中的 TechType 无效: " + item.TechType);
                return;
            }
            TechType techType = (TechType)item.TechType;

            string key = (equipment ? "E|" : "I|") + item.ItemUid + "|"
                + item.TechType.ToString(CultureInfo.InvariantCulture) + "|" + (item.Slot ?? "");
            if (!_spawning.Add(key)) return;
            _plugin.StartCoroutine(SpawnIntoContainer(item, techType, key));
        }

        private IEnumerator SpawnIntoContainer(SnapshotItem item, TechType techType, string spawnKey)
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
                    Plugin.Log.LogWarning("BZM-WORLD 重建容器物品失败: " + techType);
                    yield break;
                }

                Pickupable pickupable = go.GetComponent<Pickupable>();
                if (pickupable == null || !IsStillDesired(item))
                {
                    UnityEngine.Object.Destroy(go);
                    yield break;
                }

                UniqueIdentifier ui = go.GetComponent<UniqueIdentifier>();
                if (ui == null) ui = go.GetComponentInChildren<UniqueIdentifier>(true);
                if (ui == null) ui = go.AddComponent<UniqueIdentifier>();
                ui.Id = item.ItemUid;

                ContainerTarget target = null;
                SnapshotItem wanted = item;
                foreach (KeyValuePair<string, DesiredContainer> pair in _desired)
                {
                    SnapshotItem current;
                    if (!pair.Value.Items.TryGetValue(item.ItemUid, out current)) continue;
                    target = ResolveContainer(pair.Key);
                    if (target != null)
                    {
                        wanted = current;
                        break;
                    }
                }
                if (target == null)
                {
                    UnityEngine.Object.Destroy(go);
                    yield break;
                }

                if (target.Items != null) InstallInItemsContainer(target.Items, pickupable);
                else if (target.Equipment != null && !string.IsNullOrEmpty(wanted.Slot))
                    InstallInEquipment(target.Equipment, wanted.Slot, pickupable);
                else UnityEngine.Object.Destroy(go);

                Plugin.Log.LogInfo("BZM-WORLD 重建容器物品 uid=" + item.ItemUid
                    + " type=" + techType + " container=" + target.Uid);
            }
            finally
            {
                _spawning.Remove(spawnKey);
            }
        }

        private bool IsStillDesired(SnapshotItem expected)
        {
            foreach (KeyValuePair<string, DesiredContainer> pair in _desired)
            {
                SnapshotItem current;
                if (!pair.Value.Items.TryGetValue(expected.ItemUid, out current)) continue;
                return current.TechType == expected.TechType
                    && (current.Slot ?? "") == (expected.Slot ?? "");
            }
            return false;
        }

        // ---------------------------------------------------------------------
        // Small helpers.
        // ---------------------------------------------------------------------

        private DesiredContainer GetDesired(string containerUid)
        {
            DesiredContainer desired;
            if (!_desired.TryGetValue(containerUid, out desired))
            {
                desired = new DesiredContainer();
                _desired[containerUid] = desired;
            }
            return desired;
        }

        private void ForgetDesiredItem(string itemUid)
        {
            foreach (DesiredContainer desired in _desired.Values)
            {
                desired.Items.Remove(itemUid);
            }
        }

        private static Pickupable FindInItemsContainer(ItemsContainer container, string itemUid)
        {
            foreach (InventoryItem item in container)
            {
                if (item != null && item.item != null && ItemUid(item.item) == itemUid)
                    return item.item;
            }
            return null;
        }

        private static InventoryItem FindInEquipment(Equipment equipment, string itemUid)
        {
            Dictionary<string, InventoryItem>.Enumerator slots = equipment.GetEquipment();
            while (slots.MoveNext())
            {
                InventoryItem item = slots.Current.Value;
                if (item != null && item.item != null && ItemUid(item.item) == itemUid)
                    return item;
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

        private static string FindEquipmentSlot(Equipment equipment, InventoryItem wanted)
        {
            if (wanted == null) return "";
            Dictionary<string, InventoryItem>.Enumerator slots = equipment.GetEquipment();
            while (slots.MoveNext())
            {
                if (slots.Current.Value == wanted) return slots.Current.Key;
            }
            return "";
        }

        private bool HasIds(string itemUid, string containerUid, Pickupable item, string operation)
        {
            if (string.IsNullOrEmpty(itemUid))
            {
                WarnMissingItemUid(item, operation);
                return false;
            }
            if (string.IsNullOrEmpty(containerUid))
            {
                Plugin.Log.LogWarning("BZM-WORLD 容器没有 UniqueIdentifier，跳过 " + operation);
                return false;
            }
            return true;
        }

        private void WarnMissingItemUid(Pickupable item, string operation)
        {
            string key = operation + ":" + (item != null ? item.name : "null");
            if (_warnedItemUid.Add(key))
            {
                Plugin.Log.LogWarning("BZM-WORLD 物品没有自己的 UniqueIdentifier: "
                    + key + "（跳过同步）");
            }
        }

        private void RunApplying(Action action)
        {
            _applying++;
            try { action(); }
            finally { _applying--; }
        }

        private bool IsSuppressed()
        {
            return _applying > 0;
        }

        private struct SnapshotItem
        {
            public readonly string ItemUid;
            public readonly int TechType;
            public readonly string Slot;

            public SnapshotItem(string itemUid, int techType, string slot)
            {
                ItemUid = itemUid;
                TechType = techType;
                Slot = slot ?? "";
            }
        }

        private sealed class DesiredContainer
        {
            public readonly Dictionary<string, SnapshotItem> Items =
                new Dictionary<string, SnapshotItem>(StringComparer.Ordinal);
        }

        private sealed class IncomingSnapshot
        {
            public readonly string ContainerUid;
            public readonly int Chunks;
            public readonly List<SnapshotItem>[] Parts;
            public readonly List<PendingWork> DeferredDeltas = new List<PendingWork>();
            public readonly float CreatedAt;
            public int Remaining;

            public IncomingSnapshot(string containerUid, int chunks)
            {
                ContainerUid = containerUid;
                Chunks = chunks;
                Parts = new List<SnapshotItem>[chunks];
                CreatedAt = Time.unscaledTime;
                Remaining = chunks;
            }
        }

        private enum PendingKind
        {
            Snapshot,
            Delta
        }

        private sealed class PendingWork
        {
            public PendingKind Kind;
            public List<SnapshotItem> Snapshot;
            public NetMessage Message;
            public string MessageType;
        }

        private sealed class OutboundMessage
        {
            public readonly string Type;
            public readonly string[] Args;

            public OutboundMessage(string type, string[] args)
            {
                Type = type;
                Args = args;
            }
        }
    }
}
