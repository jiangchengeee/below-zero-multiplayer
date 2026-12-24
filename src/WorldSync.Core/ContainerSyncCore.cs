using System;
using System.Collections.Generic;
using System.Globalization;

namespace BelowZeroMultiplayer.WorldSync.Core
{
    /// <summary>
    /// Unity-independent reducer for shared container state.
    ///
    /// The core owns ordering, snapshot assembly, backpressure, delayed work
    /// and the desired contents of every replicated container. The game adapter
    /// is only responsible for reading and applying that desired state.
    /// </summary>
    public sealed class ContainerSyncCore
    {
        private const string ContMove = "CONT_MOVE";
        private const string ContTake = "CONT_TAKE";
        private const string ContEquip = "CONT_EQUIP";
        private const string ContUnequip = "CONT_UNEQUIP";
        private const string ContSync = "CONT_SYNC";
        private const string ContSyncBegin = "CONT_SYNC_BEGIN";
        private const string ContSyncEnd = "CONT_SYNC_END";

        private readonly ContainerSyncOptions _options;
        private readonly ISyncContext _context;
        private readonly IContainerWorld _world;
        private readonly IWorldMessageSink _sink;
        private readonly ISyncLog _log;

        private readonly Dictionary<string, IncomingSnapshot> _incoming =
            new Dictionary<string, IncomingSnapshot>(StringComparer.Ordinal);
        private readonly Dictionary<string, Queue<PendingWork>> _pendingWork =
            new Dictionary<string, Queue<PendingWork>>(StringComparer.Ordinal);
        private readonly Dictionary<string, DesiredContainer> _desired =
            new Dictionary<string, DesiredContainer>(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _desiredVersions =
            new Dictionary<string, long>(StringComparer.Ordinal);
        private readonly Queue<OutboundMessage> _outbound =
            new Queue<OutboundMessage>();
        private readonly HashSet<string> _warnedUnloaded =
            new HashSet<string>(StringComparer.Ordinal);

        private double _publishAt = -1d;
        private double _retryAt;
        private long _nextVersion;
        private string _pendingSnapshotGeneration;

        public ContainerSyncCore(
            ContainerSyncOptions options,
            ISyncContext context,
            IContainerWorld world,
            IWorldMessageSink sink,
            ISyncLog log)
        {
            _options = options ?? new ContainerSyncOptions();
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _world = world ?? throw new ArgumentNullException(nameof(world));
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            _log = log;
        }

        public int PendingContainerCount { get { return _pendingWork.Count; } }
        public int IncomingSnapshotCount { get { return _incoming.Count; } }

        // ------------------------------------------------------------------
        // Local events and lifecycle
        // ------------------------------------------------------------------

        public void NotifyMove(string itemUid, string containerUid, int techType,
            Action sent = null)
        {
            if (!_context.CanSend || string.IsNullOrEmpty(itemUid)
                || string.IsNullOrEmpty(containerUid)) return;
            Send(sent, ContMove, itemUid, containerUid,
                techType.ToString(CultureInfo.InvariantCulture));
        }

        public void NotifyTake(string itemUid, string containerUid, Action sent = null)
        {
            if (!_context.CanSend || string.IsNullOrEmpty(itemUid)
                || string.IsNullOrEmpty(containerUid)) return;
            Send(sent, ContTake, itemUid, containerUid);
        }

        public void NotifyEquip(string itemUid, string containerUid,
            int techType, string slot, Action sent = null)
        {
            if (!_context.CanSend || string.IsNullOrEmpty(itemUid)
                || string.IsNullOrEmpty(containerUid)
                || string.IsNullOrEmpty(slot)) return;
            Send(sent, ContEquip, itemUid, containerUid,
                techType.ToString(CultureInfo.InvariantCulture), slot);
        }

        public void NotifyUnequip(string itemUid, string containerUid, string slot,
            Action sent = null)
        {
            if (!_context.CanSend || string.IsNullOrEmpty(itemUid)
                || string.IsNullOrEmpty(containerUid)
                || string.IsNullOrEmpty(slot)) return;
            Send(sent, ContUnequip, itemUid, containerUid, slot);
        }

        /// <summary>Debounced request from INWORLD. Non-hosts ignore it.</summary>
        public void RequestPublish(double delaySeconds)
        {
            if (!_context.CanPublishSnapshots) return;
            double due = _context.Now + Math.Max(0d, delaySeconds);
            if (_publishAt < 0d || due < _publishAt) _publishAt = due;
        }

        public void ResetSession()
        {
            _incoming.Clear();
            _pendingWork.Clear();
            _desired.Clear();
            _desiredVersions.Clear();
            _outbound.Clear();
            _warnedUnloaded.Clear();
            _publishAt = -1d;
            _pendingSnapshotGeneration = null;
        }

        public void Tick()
        {
            if (_context.CanSend) FlushOutbound();

            if (_publishAt >= 0d && _context.Now >= _publishAt
                && _context.CanPublishSnapshots
                && _pendingSnapshotGeneration == null
                && _outbound.Count == 0)
            {
                _publishAt = -1d;
                _pendingSnapshotGeneration = _context.NextGeneration();
                // Server starts buffering deltas as soon as BEGIN arrives.
                // Capture only after its echo, so every earlier delta is already
                // ordered ahead of the snapshot in this client's inbox.
                _sink.SendReliable(ContSyncBegin, _pendingSnapshotGeneration);
            }

            if (_context.Now >= _retryAt)
            {
                _retryAt = _context.Now + _options.RetryPendingInterval;
                PruneIncomingSnapshots();
                FlushPendingWork();
            }
        }

        // ------------------------------------------------------------------
        // Incoming messages
        // ------------------------------------------------------------------

        public bool HandleMessage(WorldMessage msg)
        {
            if (msg.Args == null || msg.Args.Length == 0 || !_context.CanAcceptMessages)
                return true;

            switch (msg.Type)
            {
                case ContSync:
                    OnSnapshotChunk(msg);
                    return true;
                case ContSyncBegin:
                    OnSnapshotBegin(msg);
                    return true;
                case ContSyncEnd:
                    return true;
                case ContMove:
                case ContTake:
                case ContEquip:
                case ContUnequip:
                    OnDelta(msg);
                    return true;
                default:
                    return false;
            }
        }

        private void OnSnapshotBegin(WorldMessage msg)
        {
            string generation = msg.Arg(1);
            if (msg.IntArg(0) != _context.LocalPlayerId
                || string.IsNullOrEmpty(_pendingSnapshotGeneration)
                || generation != _pendingSnapshotGeneration
                || !_context.CanPublishSnapshots) return;
            PublishLoadedContainers();
        }

        private void PublishLoadedContainers()
        {
            string generation = _pendingSnapshotGeneration;
            if (string.IsNullOrEmpty(generation)) return;

            List<SyncContainerSnapshot> containers = _world.CaptureLoadedContainers()
                ?? new List<SyncContainerSnapshot>();
            int snapshots = 0;
            int entries = 0;

            for (int i = 0; i < containers.Count; i++)
            {
                SyncContainerSnapshot container = containers[i];
                if (container == null || string.IsNullOrEmpty(container.ContainerUid)) continue;

                List<SyncContainerItem> items = new List<SyncContainerItem>(container.Items);
                items.Sort(delegate(SyncContainerItem a, SyncContainerItem b)
                {
                    return string.CompareOrdinal(a.ItemUid, b.ItemUid);
                });

                int chunks = Math.Max(1,
                    (items.Count + _options.SnapshotChunkSize - 1) / _options.SnapshotChunkSize);
                if (chunks > _options.MaxSnapshotChunks)
                {
                    Warning("容器 " + container.ContainerUid + " 有 " + items.Count
                        + " 件物品，超过单个快照上限，跳过");
                    continue;
                }

                for (int chunk = 0; chunk < chunks; chunk++)
                {
                    List<string> args = new List<string>(4 + _options.SnapshotChunkSize * 3);
                    args.Add(container.ContainerUid);
                    args.Add(generation);
                    args.Add(chunk.ToString(CultureInfo.InvariantCulture));
                    args.Add(chunks.ToString(CultureInfo.InvariantCulture));

                    int end = Math.Min(items.Count, (chunk + 1) * _options.SnapshotChunkSize);
                    for (int index = chunk * _options.SnapshotChunkSize; index < end; index++)
                    {
                        SyncContainerItem item = items[index];
                        args.Add(item.ItemUid);
                        args.Add(item.TechType.ToString(CultureInfo.InvariantCulture));
                        args.Add(item.Slot ?? "");
                    }
                    _outbound.Enqueue(new OutboundMessage(ContSync, args.ToArray()));
                }
                snapshots++;
                entries += items.Count;
            }

            _outbound.Enqueue(new OutboundMessage(ContSyncEnd, new[] { generation }));
            _pendingSnapshotGeneration = null;
            Info("容器快照 → " + snapshots + " 个容器 / " + entries
                + " 件物品（按帧发送）");
        }

        private void OnSnapshotChunk(WorldMessage msg)
        {
            int sender = msg.IntArg(0);
            string containerUid = msg.Arg(1);
            string generation = msg.Arg(2);
            int chunkIndex = msg.IntArg(3, -1);
            int chunkCount = msg.IntArg(4, -1);
            int payloadLength = msg.Args.Length - 5;

            if (string.IsNullOrEmpty(containerUid) || string.IsNullOrEmpty(generation)
                || chunkCount < 1 || chunkCount > _options.MaxSnapshotChunks
                || chunkIndex < 0 || chunkIndex >= chunkCount
                || payloadLength < 0 || payloadLength % 3 != 0
                || payloadLength / 3 > _options.SnapshotChunkSize) return;

            string key = sender.ToString(CultureInfo.InvariantCulture) + "|"
                + containerUid + "|" + generation;
            IncomingSnapshot snapshot;
            if (!_incoming.TryGetValue(key, out snapshot))
            {
                if (_incoming.Count >= _options.MaxIncomingSnapshots)
                {
                    Warning("丢弃过快到达的容器快照（待拼装数量已满）");
                    return;
                }
                snapshot = new IncomingSnapshot(containerUid, chunkCount, _context.Now);
                _incoming[key] = snapshot;
            }
            if (snapshot.Chunks != chunkCount) return;

            List<SyncContainerItem> chunk = new List<SyncContainerItem>(payloadLength / 3);
            for (int i = 5; i + 2 < msg.Args.Length; i += 3)
            {
                int techType;
                if (string.IsNullOrEmpty(msg.Arg(i))
                    || !int.TryParse(msg.Arg(i + 1), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out techType)) return;
                chunk.Add(new SyncContainerItem(msg.Arg(i), techType, msg.Arg(i + 2)));
            }

            if (snapshot.Parts[chunkIndex] == null) snapshot.Remaining--;
            snapshot.Parts[chunkIndex] = chunk;
            if (snapshot.Remaining != 0) return;

            _incoming.Remove(key);
            List<SyncContainerItem> complete = new List<SyncContainerItem>();
            for (int i = 0; i < snapshot.Parts.Length; i++) complete.AddRange(snapshot.Parts[i]);

            ApplyCompletedSnapshot(containerUid, new PendingWork
            {
                Kind = PendingKind.Snapshot,
                Snapshot = complete
            }, snapshot.DeferredDeltas);
        }

        private void PruneIncomingSnapshots()
        {
            if (_incoming.Count == 0) return;
            List<string> expired = null;
            foreach (KeyValuePair<string, IncomingSnapshot> pair in _incoming)
            {
                if (_context.Now - pair.Value.CreatedAt <= _options.IncomingSnapshotLifetime)
                    continue;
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
                    PendingWork deferred = snapshot.DeferredDeltas[k];
                    QueueWork(deferred.ContainerUid, deferred);
                }
            }
        }

        private void OnDelta(WorldMessage msg)
        {
            string containerUid = msg.Arg(2);
            string itemUid = msg.Arg(1);
            if (string.IsNullOrEmpty(containerUid) || string.IsNullOrEmpty(itemUid)) return;

            PendingWork work = new PendingWork
            {
                Kind = PendingKind.Delta,
                Message = msg,
                ContainerUid = containerUid
            };
            IncomingSnapshot assembling = FindAssemblingSnapshot();
            if (assembling != null)
            {
                assembling.DeferredDeltas.Add(work);
                return;
            }
            EnqueueOrApply(containerUid, work);
        }

        // ------------------------------------------------------------------
        // Desired-state reducer and delayed work
        // ------------------------------------------------------------------

        private IncomingSnapshot FindAssemblingSnapshot()
        {
            IncomingSnapshot result = null;
            foreach (IncomingSnapshot snapshot in _incoming.Values)
            {
                if (result == null || snapshot.CreatedAt > result.CreatedAt) result = snapshot;
            }
            return result;
        }

        private void ApplyCompletedSnapshot(string containerUid, PendingWork snapshotWork,
            List<PendingWork> deferredDeltas)
        {
            bool hasEarlierWork = _pendingWork.ContainsKey(containerUid);
            if (hasEarlierWork || !_world.IsContainerLoaded(containerUid))
            {
                QueueWork(containerUid, snapshotWork);
                for (int i = 0; i < deferredDeltas.Count; i++)
                    QueueWork(deferredDeltas[i].ContainerUid, deferredDeltas[i]);
                return;
            }

            ApplyWork(containerUid, snapshotWork);
            for (int i = 0; i < deferredDeltas.Count; i++)
            {
                PendingWork deferred = deferredDeltas[i];
                if (!_world.IsContainerLoaded(deferred.ContainerUid))
                {
                    for (int k = i; k < deferredDeltas.Count; k++)
                    {
                        PendingWork remaining = deferredDeltas[k];
                        QueueWork(remaining.ContainerUid, remaining);
                    }
                    return;
                }
                ApplyWork(deferred.ContainerUid, deferred);
            }
        }

        private void EnqueueOrApply(string containerUid, PendingWork work)
        {
            if (_world.IsContainerLoaded(containerUid))
            {
                ApplyWork(containerUid, work);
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
            if (queue.Count >= _options.MaxQueuedWorkPerContainer)
            {
                Warning("容器 " + containerUid + " 的待处理消息过多，清空重建");
                queue.Clear();
            }
            queue.Enqueue(work);
            if (_warnedUnloaded.Add(containerUid))
                Info("容器尚未加载，排队等待: " + containerUid);
        }

        private void FlushPendingWork()
        {
            if (_pendingWork.Count == 0) return;
            List<string> ready = null;
            foreach (KeyValuePair<string, Queue<PendingWork>> pair in _pendingWork)
            {
                if (!_world.IsContainerLoaded(pair.Key)) continue;
                if (ready == null) ready = new List<string>();
                ready.Add(pair.Key);
            }
            if (ready == null) return;

            for (int i = 0; i < ready.Count; i++)
            {
                string uid = ready[i];
                Queue<PendingWork> queue = _pendingWork[uid];
                while (queue.Count > 0 && _world.IsContainerLoaded(uid))
                    ApplyWork(uid, queue.Dequeue());
                if (queue.Count == 0)
                {
                    _pendingWork.Remove(uid);
                    _warnedUnloaded.Remove(uid);
                    Info("延迟消息已应用: " + uid);
                }
            }
        }

        private void ApplyWork(string containerUid, PendingWork work)
        {
            DesiredContainer desired = GetOrCreateDesired(containerUid);

            if (work.Kind == PendingKind.Snapshot)
            {
                desired = new DesiredContainer();
                List<string> changedOldContainers = new List<string>();
                for (int i = 0; i < work.Snapshot.Count; i++)
                {
                    SyncContainerItem item = work.Snapshot[i].Clone();
                    CollectChangedContainers(item.ItemUid, containerUid, changedOldContainers);
                    desired.Items[item.ItemUid] = item;
                }
                _desired[containerUid] = desired;
                PublishChangedContainers(changedOldContainers);
                PublishDesired(containerUid, desired);
                return;
            }

            string itemUid = work.Message.Arg(1);
            switch (work.Message.Type)
            {
                case ContMove:
                    List<string> movedFrom = new List<string>();
                    CollectChangedContainers(itemUid, containerUid, movedFrom);
                    desired = GetOrCreateDesired(containerUid);
                    desired.Items[itemUid] = new SyncContainerItem(
                        itemUid, work.Message.IntArg(3, -1), work.Message.Arg(4));
                    PublishChangedContainers(movedFrom);
                    PublishDesired(containerUid, desired);
                    break;
                case ContTake:
                    desired.Items.Remove(itemUid);
                    PublishDesired(containerUid, desired);
                    break;
                case ContEquip:
                    List<string> equippedFrom = new List<string>();
                    CollectChangedContainers(itemUid, containerUid, equippedFrom);
                    desired = GetOrCreateDesired(containerUid);
                    desired.Items[itemUid] = new SyncContainerItem(
                        itemUid, work.Message.IntArg(3, -1), work.Message.Arg(4));
                    PublishChangedContainers(equippedFrom);
                    PublishDesired(containerUid, desired);
                    break;
                case ContUnequip:
                    desired.Items.Remove(itemUid);
                    PublishDesired(containerUid, desired);
                    break;
            }
        }

        private void PublishDesired(string containerUid, DesiredContainer desired)
        {
            long version = ++_nextVersion;
            _desiredVersions[containerUid] = version;
            List<SyncContainerItem> copy = new List<SyncContainerItem>(desired.Items.Count);
            foreach (SyncContainerItem item in desired.Items.Values) copy.Add(item.Clone());
            _world.ApplyDesiredState(containerUid, copy, version);
        }

        private DesiredContainer GetOrCreateDesired(string containerUid)
        {
            DesiredContainer desired;
            if (!_desired.TryGetValue(containerUid, out desired))
            {
                desired = new DesiredContainer();
                _desired[containerUid] = desired;
            }
            return desired;
        }

        private void CollectChangedContainers(string itemUid, string exceptContainerUid,
            List<string> changed)
        {
            foreach (KeyValuePair<string, DesiredContainer> pair in _desired)
            {
                if (pair.Key == exceptContainerUid) continue;
                if (!pair.Value.Items.Remove(itemUid)) continue;
                if (!changed.Contains(pair.Key)) changed.Add(pair.Key);
            }
        }

        private void PublishChangedContainers(List<string> changed)
        {
            for (int i = 0; i < changed.Count; i++)
            {
                DesiredContainer desired;
                if (_desired.TryGetValue(changed[i], out desired))
                    PublishDesired(changed[i], desired);
            }
        }

        // ------------------------------------------------------------------
        // Outbound pacing
        // ------------------------------------------------------------------

        private void Send(Action sent, string type, params string[] args)
        {
            if (_outbound.Count > 0)
            {
                _outbound.Enqueue(new OutboundMessage(type, args, sent));
                return;
            }
            _sink.SendReliable(type, args);
            if (sent != null) sent();
        }

        private void FlushOutbound()
        {
            int sent = 0;
            while (_outbound.Count > 0 && sent < _options.MaxOutboundPerTick
                && _context.CanSend)
            {
                OutboundMessage message = _outbound.Dequeue();
                _sink.SendReliable(message.Type, message.Args);
                if (message.Sent != null) message.Sent();
                sent++;
            }
        }

        private void Info(string message)
        {
            if (_log != null) _log.Info(message);
        }

        private void Warning(string message)
        {
            if (_log != null) _log.Warning(message);
        }

        private sealed class DesiredContainer
        {
            public readonly Dictionary<string, SyncContainerItem> Items =
                new Dictionary<string, SyncContainerItem>(StringComparer.Ordinal);
        }

        private sealed class IncomingSnapshot
        {
            public readonly string ContainerUid;
            public readonly int Chunks;
            public readonly List<SyncContainerItem>[] Parts;
            public readonly List<PendingWork> DeferredDeltas = new List<PendingWork>();
            public readonly double CreatedAt;
            public int Remaining;

            public IncomingSnapshot(string containerUid, int chunks, double createdAt)
            {
                ContainerUid = containerUid;
                Chunks = chunks;
                Parts = new List<SyncContainerItem>[chunks];
                CreatedAt = createdAt;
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
            public List<SyncContainerItem> Snapshot;
            public WorldMessage Message;
            public string ContainerUid;
        }

        private sealed class OutboundMessage
        {
            public readonly string Type;
            public readonly string[] Args;
            public readonly Action Sent;

            public OutboundMessage(string type, string[] args, Action sent = null)
            {
                Type = type;
                Args = args;
                Sent = sent;
            }
        }
    }
}
