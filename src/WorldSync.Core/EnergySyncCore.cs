using System;
using System.Collections.Generic;
using System.Globalization;

namespace BelowZeroMultiplayer.WorldSync.Core
{
    /// <summary>
    /// Ordered replication for battery slots owned by shared EnergyMixin objects.
    /// It follows the same host-snapshot transaction model as container state.
    /// </summary>
    public sealed class EnergySyncCore
    {
        private const string Begin = "ENERGY_SYNC_BEGIN";
        private const string End = "ENERGY_SYNC_END";
        private const string Snapshot = "ENERGY_SNAPSHOT";
        private const string Set = "ENERGY_SET";
        private const string Clear = "ENERGY_CLEAR";

        private readonly ContainerSyncOptions _options;
        private readonly ISyncContext _context;
        private readonly IEnergyWorld _world;
        private readonly IWorldMessageSink _sink;
        private readonly ISyncLog _log;

        private readonly Dictionary<string, Queue<EnergyWork>> _pending =
            new Dictionary<string, Queue<EnergyWork>>(StringComparer.Ordinal);
        private readonly Dictionary<string, SyncEnergySlot> _desired =
            new Dictionary<string, SyncEnergySlot>(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _versions =
            new Dictionary<string, long>(StringComparer.Ordinal);
        private readonly Dictionary<string, double> _lastChargeSentAt =
            new Dictionary<string, double>(StringComparer.Ordinal);
        private readonly Queue<Outbound> _outbound = new Queue<Outbound>();

        private readonly object _chargeLock = new object();
        private readonly Dictionary<string, SyncEnergySlot> _dirtyCharge =
            new Dictionary<string, SyncEnergySlot>(StringComparer.Ordinal);

        private double _publishAt = -1d;
        private double _retryAt;
        private long _nextVersion;
        private string _pendingGeneration;

        public EnergySyncCore(ContainerSyncOptions options, ISyncContext context,
            IEnergyWorld world, IWorldMessageSink sink, ISyncLog log)
        {
            _options = options ?? new ContainerSyncOptions();
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _world = world ?? throw new ArgumentNullException(nameof(world));
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            _log = log;
        }

        public int PendingSlotCount { get { return _pending.Count; } }

        public void NotifyInstalled(string ownerUid, int componentIndex,
            string batteryUid, int techType, double charge)
        {
            if (!_context.CanSend || string.IsNullOrEmpty(ownerUid)
                || string.IsNullOrEmpty(batteryUid)) return;
            SyncEnergySlot desired = new SyncEnergySlot(
                ownerUid, componentIndex, batteryUid, techType, ClampCharge(charge));
            RememberDesired(desired);
            Send(Set, ownerUid, Int(componentIndex), batteryUid,
                Int(techType), Charge(charge));
        }

        public void NotifyRemoved(string ownerUid, int componentIndex)
        {
            if (!_context.CanSend || string.IsNullOrEmpty(ownerUid)) return;
            SyncEnergySlot desired = new SyncEnergySlot(
                ownerUid, componentIndex, "", -1, 0d);
            RememberDesired(desired);
            Send(Clear, ownerUid, Int(componentIndex));
        }

        public void NotifyCharge(string ownerUid, int componentIndex,
            string batteryUid, int techType, double charge)
        {
            if (!_context.CanSend || string.IsNullOrEmpty(ownerUid)
                || string.IsNullOrEmpty(batteryUid)) return;
            SyncEnergySlot desired = new SyncEnergySlot(
                ownerUid, componentIndex, batteryUid, techType, ClampCharge(charge));
            lock (_chargeLock) _dirtyCharge[desired.Key] = desired;
        }

        public void RequestPublish(double delaySeconds)
        {
            if (!_context.CanPublishSnapshots) return;
            double due = _context.Now + Math.Max(0, delaySeconds);
            if (_publishAt < 0 || due < _publishAt) _publishAt = due;
        }

        public void ResetSession()
        {
            _pending.Clear();
            _desired.Clear();
            _versions.Clear();
            _lastChargeSentAt.Clear();
            _outbound.Clear();
            lock (_chargeLock) _dirtyCharge.Clear();
            _publishAt = -1;
            _pendingGeneration = null;
        }

        public void Tick()
        {
            if (_context.CanSend) FlushOutbound();
            if (_publishAt >= 0 && _context.Now >= _publishAt
                && _context.CanPublishSnapshots && _pendingGeneration == null
                && _outbound.Count == 0)
            {
                _publishAt = -1;
                _pendingGeneration = _context.NextGeneration();
                _sink.SendReliable(Begin, _pendingGeneration);
            }

            FlushChargeUpdates();
            if (_context.Now >= _retryAt)
            {
                _retryAt = _context.Now + _options.RetryPendingInterval;
                FlushPending();
            }
        }

        public bool HandleMessage(WorldMessage msg)
        {
            if (msg.Args == null || msg.Args.Length == 0 || !_context.CanAcceptMessages)
                return true;
            switch (msg.Type)
            {
                case Begin:
                    OnBegin(msg);
                    return true;
                case End:
                    return true;
                case Snapshot:
                    OnSnapshot(msg);
                    return true;
                case Set:
                    OnSet(msg);
                    return true;
                case Clear:
                    OnClear(msg);
                    return true;
                default:
                    return false;
            }
        }

        private void OnBegin(WorldMessage msg)
        {
            if (msg.IntArg(0) != _context.LocalPlayerId
                || _pendingGeneration == null || msg.Arg(1) != _pendingGeneration
                || !_context.CanPublishSnapshots) return;
            Publish();
        }

        private void Publish()
        {
            string generation = _pendingGeneration;
            if (string.IsNullOrEmpty(generation)) return;
            List<SyncEnergySlot> slots = _world.CaptureLoadedSlots()
                ?? new List<SyncEnergySlot>();
            slots.Sort(delegate(SyncEnergySlot a, SyncEnergySlot b)
            {
                return string.CompareOrdinal(a.Key, b.Key);
            });
            for (int i = 0; i < slots.Count; i++)
            {
                SyncEnergySlot slot = slots[i];
                _outbound.Enqueue(new Outbound(Snapshot, new[]
                {
                    generation,
                    slot.OwnerUid,
                    Int(slot.ComponentIndex),
                    slot.HasBattery ? slot.BatteryUid : "",
                    Int(slot.HasBattery ? slot.TechType : -1),
                    Charge(slot.Charge),
                }));
            }
            _outbound.Enqueue(new Outbound(End, new[] { generation }));
            _pendingGeneration = null;
            Info("电池快照 → " + slots.Count + " 个 EnergyMixin");
        }

        private void OnSnapshot(WorldMessage msg)
        {
            // S→C: playerId, generation, ownerUid, index, batteryUid, tech, charge
            SyncEnergySlot slot = ParseSlot(msg.Arg(2), msg.IntArg(3, -1),
                msg.Arg(4), msg.IntArg(5, -1), ParseCharge(msg.Arg(6)));
            if (slot == null || slot.ComponentIndex < 0) return;
            EnqueueOrApply(slot, new EnergyWork { Kind = WorkKind.Snapshot, Slot = slot });
        }

        private void OnSet(WorldMessage msg)
        {
            SyncEnergySlot slot = ParseSlot(msg.Arg(1), msg.IntArg(2, -1),
                msg.Arg(3), msg.IntArg(4, -1), ParseCharge(msg.Arg(5)));
            if (slot == null || slot.ComponentIndex < 0 || !slot.HasBattery) return;
            EnqueueOrApply(slot, new EnergyWork { Kind = WorkKind.Set, Slot = slot });
        }

        private void OnClear(WorldMessage msg)
        {
            string ownerUid = msg.Arg(1);
            int componentIndex = msg.IntArg(2, -1);
            if (string.IsNullOrEmpty(ownerUid) || componentIndex < 0) return;
            SyncEnergySlot slot = new SyncEnergySlot(
                ownerUid, componentIndex, "", -1, 0);
            EnqueueOrApply(slot, new EnergyWork { Kind = WorkKind.Clear, Slot = slot });
        }

        private void EnqueueOrApply(SyncEnergySlot slot, EnergyWork work)
        {
            if (_world.IsSlotLoaded(slot.OwnerUid, slot.ComponentIndex))
            {
                Apply(slot.OwnerUid, slot.ComponentIndex, work);
                return;
            }
            Queue(slot.OwnerUid, slot.ComponentIndex, work);
        }

        private void Queue(string ownerUid, int index, EnergyWork work)
        {
            string key = ownerUid + "|" + index;
            Queue<EnergyWork> queue;
            if (!_pending.TryGetValue(key, out queue))
            {
                queue = new Queue<EnergyWork>();
                _pending[key] = queue;
            }
            if (queue.Count >= _options.MaxQueuedWorkPerContainer) queue.Clear();
            queue.Enqueue(work);
        }

        private void FlushPending()
        {
            if (_pending.Count == 0) return;
            List<string> keys = new List<string>(_pending.Keys);
            for (int i = 0; i < keys.Count; i++)
            {
                Queue<EnergyWork> queue = _pending[keys[i]];
                while (queue.Count > 0)
                {
                    EnergyWork work = queue.Peek();
                    if (!_world.IsSlotLoaded(work.Slot.OwnerUid, work.Slot.ComponentIndex))
                        break;
                    queue.Dequeue();
                    Apply(work.Slot.OwnerUid, work.Slot.ComponentIndex, work);
                }
                if (queue.Count == 0) _pending.Remove(keys[i]);
            }
        }

        private void Apply(string ownerUid, int index, EnergyWork work)
        {
            SyncEnergySlot desired = work.Slot;
            _desired[desired.Key] = desired;
            long version = ++_nextVersion;
            _versions[desired.Key] = version;
            _world.ApplyDesiredSlot(ownerUid, index, desired, version);
            Info("应用 " + work.Kind + " " + desired.Key
                + (desired.HasBattery ? " battery=" + desired.BatteryUid
                    + " charge=" + Charge(desired.Charge) : " empty"));
        }

        private void FlushChargeUpdates()
        {
            if (!_context.CanSend) return;
            List<SyncEnergySlot> changed = null;
            List<string> consumed = null;
            lock (_chargeLock)
            {
                if (_dirtyCharge.Count == 0) return;
                foreach (KeyValuePair<string, SyncEnergySlot> pair in _dirtyCharge)
                {
                    double lastAt;
                    if (_lastChargeSentAt.TryGetValue(pair.Key, out lastAt)
                        && _context.Now - lastAt < 0.5) continue;
                    if (consumed == null) consumed = new List<string>();
                    consumed.Add(pair.Key);
                    SyncEnergySlot current = pair.Value;
                    if (_desired.TryGetValue(pair.Key, out var existing)
                        && existing.HasBattery
                        && existing.BatteryUid == current.BatteryUid
                        && Charge(existing.Charge) == Charge(current.Charge)) continue;
                    if (changed == null) changed = new List<SyncEnergySlot>();
                    changed.Add(current);
                    _lastChargeSentAt[pair.Key] = _context.Now;
                    _desired[pair.Key] = current;
                }
                if (consumed != null)
                    foreach (string key in consumed) _dirtyCharge.Remove(key);
            }
            if (changed == null) return;
            for (int i = 0; i < changed.Count; i++)
            {
                SyncEnergySlot slot = changed[i];
                Send(Set, slot.OwnerUid, Int(slot.ComponentIndex),
                    slot.BatteryUid, Int(slot.TechType), Charge(slot.Charge));
            }
        }

        private void RememberDesired(SyncEnergySlot slot)
        {
            lock (_chargeLock) _dirtyCharge.Remove(slot.Key);
            _desired[slot.Key] = slot;
        }

        private void Send(string type, params string[] args)
        {
            if (_outbound.Count > 0)
            {
                _outbound.Enqueue(new Outbound(type, args));
                return;
            }
            _sink.SendReliable(type, args);
        }

        private void FlushOutbound()
        {
            int sent = 0;
            while (_outbound.Count > 0 && sent < _options.MaxOutboundPerTick
                && _context.CanSend)
            {
                Outbound message = _outbound.Dequeue();
                _sink.SendReliable(message.Type, message.Args);
                sent++;
            }
        }

        private static SyncEnergySlot ParseSlot(string ownerUid, int index,
            string batteryUid, int techType, double charge)
        {
            if (string.IsNullOrEmpty(ownerUid) || index < 0) return null;
            return new SyncEnergySlot(ownerUid, index, batteryUid, techType, charge);
        }

        private static double ParseCharge(string text)
        {
            double value;
            return double.TryParse(text, NumberStyles.Float,
                CultureInfo.InvariantCulture, out value) ? ClampCharge(value) : 0d;
        }

        private static double ClampCharge(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return 0d;
            return Math.Max(0d, Math.Min(1d, value));
        }

        private static string Int(int value)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        private static string Charge(double value)
        {
            return ClampCharge(value).ToString("F4", CultureInfo.InvariantCulture);
        }

        private void Info(string message)
        {
            if (_log != null) _log.Info(message);
        }

        private enum WorkKind { Snapshot, Set, Clear }

        private sealed class EnergyWork
        {
            public WorkKind Kind;
            public SyncEnergySlot Slot;
        }

        private sealed class Outbound
        {
            public readonly string Type;
            public readonly string[] Args;
            public Outbound(string type, string[] args) { Type = type; Args = args; }
        }
    }
}
