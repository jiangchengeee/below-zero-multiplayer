using System;
using System.Collections.Generic;
using BelowZeroMultiplayer.WorldSync.Core;
using Xunit;

namespace BelowZeroMultiplayer.WorldSync.Core.Tests
{
    public sealed class EnergySyncCoreTests
    {
        [Fact]
        public void HostSnapshotReplicatesInstalledAndEmptyBatterySlots()
        {
            EnergyHarness h = new EnergyHarness();
            h.Host.World.Put("vehicle", 0, "battery", 42, 0.73);
            h.Host.World.Put("vehicle", 1, "", -1, 0);
            h.Guest.World.Put("vehicle", 0, "", -1, 0);
            h.Guest.World.Put("vehicle", 1, "", -1, 0);

            h.Host.Core.RequestPublish(0);
            h.Pump();

            Assert.Equal(2, h.Bus.SnapshotCount);
            Assert.Equal(0.73, h.Guest.World.Get("vehicle", 0).Charge, 4);
            Assert.Equal("battery", h.Guest.World.Get("vehicle", 0).BatteryUid);
            Assert.False(h.Guest.World.Get("vehicle", 1).HasBattery);
        }

        [Fact]
        public void InstallRemoveAndChargeDeltasReachEveryReplica()
        {
            EnergyHarness h = new EnergyHarness();
            h.Host.World.Put("tool", 0, "", -1, 0);
            h.Guest.World.Put("tool", 0, "", -1, 0);
            h.Host.Core.RequestPublish(0);
            h.Pump();

            h.Guest.World.Put("tool", 0, "battery-2", 43, 0.9);
            h.Guest.Core.NotifyInstalled("tool", 0, "battery-2", 43, 0.9);
            h.Pump();
            Assert.Equal("battery-2", h.Host.World.Get("tool", 0).BatteryUid);
            Assert.Equal(0.9, h.Host.World.Get("tool", 0).Charge, 4);

            h.Guest.Core.NotifyCharge("tool", 0, "battery-2", 43, 0.4);
            h.Pump();
            Assert.Equal(0.4, h.Host.World.Get("tool", 0).Charge, 4);

            h.Guest.World.Put("tool", 0, "", -1, 0);
            h.Guest.Core.NotifyRemoved("tool", 0);
            h.Pump();
            Assert.False(h.Host.World.Get("tool", 0).HasBattery);
        }

        [Fact]
        public void ShortTripPersistsSmallChargeDeltaAfterThrottle()
        {
            EnergyHarness h = new EnergyHarness();
            h.Guest.World.Put("vehicle", 0, "", -1, 0);
            h.Host.Core.NotifyInstalled("vehicle", 0, "battery", 42, 0.9899);
            h.Pump();
            h.Host.Core.NotifyCharge("vehicle", 0, "battery", 42, 0.9887);
            h.Host.Core.Tick();
            h.Pump();
            Assert.Equal(0.9887, h.Guest.World.Get("vehicle", 0).Charge, 4);
            h.Host.Core.NotifyCharge("vehicle", 0, "battery", 42, 0.9875013);
            h.Clock.Now += 0.6;
            h.Host.Core.Tick();
            h.Pump();
            Assert.Equal(0.9875, h.Guest.World.Get("vehicle", 0).Charge, 4);
        }

        [Fact]
        public void RapidChargeChangesAreThrottledWithoutLosingTheLatestValue()
        {
            EnergyHarness h = new EnergyHarness();
            h.Host.World.Put("vehicle", 0, "battery", 42, 0.8);
            h.Guest.World.Put("vehicle", 0, "", -1, 0);
            h.Host.Core.RequestPublish(0);
            h.Pump();

            h.Host.Core.NotifyCharge("vehicle", 0, "battery", 42, 0.6);
            h.Host.Core.Tick();
            h.Pump();
            Assert.Equal(0.6, h.Guest.World.Get("vehicle", 0).Charge, 4);

            h.Host.Core.NotifyCharge("vehicle", 0, "battery", 42, 0.5);
            h.Host.Core.NotifyCharge("vehicle", 0, "battery", 42, 0.3);
            h.Host.Core.Tick();
            h.Pump();
            Assert.Equal(0.6, h.Guest.World.Get("vehicle", 0).Charge, 4);

            h.Clock.Now += 0.6;
            h.Host.Core.Tick();
            h.Pump();
            Assert.Equal(0.3, h.Guest.World.Get("vehicle", 0).Charge, 4);
        }

        [Fact]
        public void DeltaDuringEnergySnapshotIsReplayedAfterEnd()
        {
            ContainerSyncOptions options = new ContainerSyncOptions { MaxOutboundPerTick = 1 };
            EnergyHarness h = new EnergyHarness(options);
            h.Host.World.Put("vehicle", 0, "b0", 40, 0.8);
            h.Host.World.Put("vehicle", 1, "b1", 41, 0.7);
            h.Guest.World.Put("vehicle", 0, "b0", 40, 0.8);
            h.Guest.World.Put("vehicle", 1, "b1", 41, 0.7);

            h.Host.Core.RequestPublish(0);
            h.Host.Core.Tick();
            h.Bus.DeliverOne(h.Host);
            h.Bus.DeliverOne(h.Guest);
            h.Host.Core.Tick();
            h.Bus.DeliverOne(h.Guest);

            h.Guest.World.Put("vehicle", 0, "", -1, 0);
            h.Guest.Core.NotifyRemoved("vehicle", 0);
            h.Pump();

            Assert.False(h.Host.World.Get("vehicle", 0).HasBattery);
            Assert.False(h.Guest.World.Get("vehicle", 0).HasBattery);
            Assert.Equal("b1", h.Host.World.Get("vehicle", 1).BatteryUid);
        }

        [Fact]
        public void SlotDeltaWaitsUntilOwnerAndComponentLoad()
        {
            EnergyHarness h = new EnergyHarness();
            h.Guest.World.SetLoaded("late", 0, false);
            h.Host.Core.NotifyInstalled("late", 0, "battery", 42, 0.5);
            h.Pump();
            Assert.Equal(1, h.Guest.Core.PendingSlotCount);

            h.Guest.World.SetLoaded("late", 0, true);
            h.Clock.Now += 1;
            h.Pump();
            Assert.Equal(0, h.Guest.Core.PendingSlotCount);
            Assert.Equal("battery", h.Guest.World.Get("late", 0).BatteryUid);
        }
    }

    internal sealed class EnergyHarness
    {
        public readonly FakeClock Clock = new FakeClock { Now = 1 };
        public readonly EnergyBus Bus;
        public readonly EnergyNode Host;
        public readonly EnergyNode Guest;

        public EnergyHarness(ContainerSyncOptions options = null)
        {
            options = options ?? new ContainerSyncOptions();
            Bus = new EnergyBus(1);
            Host = new EnergyNode(1, true, new EnergyWorld(), Bus, Clock, options);
            Guest = new EnergyNode(2, false, new EnergyWorld(), Bus, Clock, options);
            Bus.Register(Host);
            Bus.Register(Guest);
        }

        public void Pump()
        {
            for (int i = 0; i < 300; i++)
            {
                bool worked = false;
                while (Bus.DeliverOne(Host)) worked = true;
                while (Bus.DeliverOne(Guest)) worked = true;
                Host.Core.Tick();
                Guest.Core.Tick();
                if (!worked && !Bus.HasPending) break;
            }
        }
    }

    internal sealed class EnergyNode
    {
        public readonly int Id;
        public readonly EnergyWorld World;
        public readonly EnergySyncCore Core;

        public EnergyNode(int id, bool host, EnergyWorld world, EnergyBus bus,
            FakeClock clock, ContainerSyncOptions options)
        {
            Id = id;
            World = world;
            FakeContext context = new FakeContext(id, host, clock, null);
            Core = new EnergySyncCore(options, context, world,
                new EnergySink(id, bus), null);
        }
    }

    internal sealed class EnergySink : IWorldMessageSink
    {
        private readonly int _id;
        private readonly EnergyBus _bus;
        public EnergySink(int id, EnergyBus bus) { _id = id; _bus = bus; }
        public void SendReliable(string type, params string[] args)
        {
            _bus.ClientSend(_id, type, args);
        }
    }

    internal sealed class EnergyWorld : IEnergyWorld
    {
        private readonly Dictionary<string, SyncEnergySlot> _slots =
            new Dictionary<string, SyncEnergySlot>(StringComparer.Ordinal);
        private readonly HashSet<string> _unloaded = new HashSet<string>(StringComparer.Ordinal);

        private static string Key(string owner, int index) { return owner + "|" + index; }

        public EnergyWorld Put(string owner, int index,
            string batteryUid, int tech, double charge)
        {
            SyncEnergySlot slot = new SyncEnergySlot(owner, index, batteryUid, tech, charge);
            _slots[slot.Key] = slot;
            return this;
        }

        public SyncEnergySlot Get(string owner, int index)
        {
            SyncEnergySlot slot;
            return _slots.TryGetValue(Key(owner, index), out slot)
                ? slot : new SyncEnergySlot(owner, index, "", -1, 0);
        }

        public void SetLoaded(string owner, int index, bool loaded)
        {
            string key = Key(owner, index);
            if (!_slots.ContainsKey(key))
                _slots[key] = new SyncEnergySlot(owner, index, "", -1, 0);
            if (loaded) _unloaded.Remove(key); else _unloaded.Add(key);
        }

        public List<SyncEnergySlot> CaptureLoadedSlots()
        {
            List<SyncEnergySlot> result = new List<SyncEnergySlot>();
            foreach (KeyValuePair<string, SyncEnergySlot> pair in _slots)
                if (!_unloaded.Contains(pair.Key)) result.Add(pair.Value);
            return result;
        }

        public bool IsSlotLoaded(string owner, int index)
        {
            string key = Key(owner, index);
            return _slots.ContainsKey(key) && !_unloaded.Contains(key);
        }

        public void ApplyDesiredSlot(string owner, int index,
            SyncEnergySlot desired, long version)
        {
            if (desired.HasBattery)
            {
                foreach (KeyValuePair<string, SyncEnergySlot> pair in _slots)
                {
                    if (pair.Value.HasBattery && pair.Value.BatteryUid == desired.BatteryUid)
                        _slots[pair.Key] = new SyncEnergySlot(
                            pair.Value.OwnerUid, pair.Value.ComponentIndex, "", -1, 0);
                }
            }
            _slots[desired.Key] = desired;
        }
    }

    internal sealed class EnergyBus
    {
        private readonly int _hostId;
        private readonly Dictionary<int, EnergyNode> _nodes = new Dictionary<int, EnergyNode>();
        private readonly Dictionary<int, Queue<WorldMessage>> _inbox =
            new Dictionary<int, Queue<WorldMessage>>();
        private bool _barrier;
        private string _generation;
        private readonly List<WorldMessage> _buffered = new List<WorldMessage>();

        public int SnapshotCount { get; private set; }
        public bool HasPending
        {
            get
            {
                foreach (Queue<WorldMessage> queue in _inbox.Values)
                    if (queue.Count > 0) return true;
                return false;
            }
        }

        public EnergyBus(int hostId) { _hostId = hostId; }
        public void Register(EnergyNode node)
        {
            _nodes[node.Id] = node;
            _inbox[node.Id] = new Queue<WorldMessage>();
        }

        public void ClientSend(int sender, string type, params string[] args)
        {
            string[] prefixed = new string[args.Length + 1];
            prefixed[0] = sender.ToString();
            Array.Copy(args, 0, prefixed, 1, args.Length);
            if (type == "ENERGY_SYNC_BEGIN")
            {
                if (sender != _hostId || args.Length != 1) return;
                if (_barrier) Flush();
                _barrier = true; _generation = args[0];
                Broadcast(new WorldMessage(type, prefixed));
                return;
            }
            if (type == "ENERGY_SNAPSHOT")
            {
                if (!_barrier || sender != _hostId || args.Length != 6
                    || args[0] != _generation) return;
                SnapshotCount++;
                Broadcast(new WorldMessage(type, prefixed));
                return;
            }
            if (type == "ENERGY_SYNC_END")
            {
                if (!_barrier || sender != _hostId || args.Length != 1
                    || args[0] != _generation) return;
                Broadcast(new WorldMessage(type, prefixed));
                Flush();
                return;
            }
            WorldMessage delta = new WorldMessage(type, prefixed);
            if (_barrier) _buffered.Add(delta); else Broadcast(delta);
        }

        private void Flush()
        {
            _barrier = false; _generation = null;
            for (int i = 0; i < _buffered.Count; i++) Broadcast(_buffered[i]);
            _buffered.Clear();
        }

        private void Broadcast(WorldMessage msg)
        {
            foreach (Queue<WorldMessage> queue in _inbox.Values) queue.Enqueue(msg);
        }

        public bool DeliverOne(EnergyNode node)
        {
            Queue<WorldMessage> queue = _inbox[node.Id];
            if (queue.Count == 0) return false;
            node.Core.HandleMessage(queue.Dequeue());
            return true;
        }
    }
}
