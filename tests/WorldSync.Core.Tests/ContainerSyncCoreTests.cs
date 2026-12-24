using System;
using System.Collections.Generic;
using BelowZeroMultiplayer.WorldSync.Core;
using Xunit;

namespace BelowZeroMultiplayer.WorldSync.Core.Tests
{
    public sealed class ContainerSyncCoreTests
    {
        [Fact]
        public void HostSnapshotReplicatesStorageAndEquipmentInMultipleChunks()
        {
            Harness h = new Harness();
            for (int i = 0; i < 19; i++)
                h.Host.World.Put("storage", "item-" + i, 100 + i);
            h.Host.World.Put("modules", "battery", 42, "Tank");
            h.Host.World.Put("modules", "chip", 43, "Chip1");
            h.Worlds("Guest").Put("storage", null, 0, clear: true).Put("modules", null, 0, clear: true);

            h.Host.Core.RequestPublish(0);
            h.Pump();

            Assert.Equal(h.Host.World.Contents("storage"), h.Guest.World.Contents("storage"));
            Assert.Equal(h.Host.World.Contents("modules"), h.Guest.World.Contents("modules"));
            Assert.Equal(19, h.Guest.World.Contents("storage").Count);
            Assert.Equal("Tank", h.Guest.World.Contents("modules")["battery"].Slot);
            Assert.True(h.Bus.SnapshotChunksBroadcast >= 3);
        }

        [Fact]
        public void NonHostCannotPublishABaselineSnapshot()
        {
            Harness h = new Harness();
            h.Host.World.Put("storage", "item", 10);

            h.Guest.Core.RequestPublish(0);
            h.Pump();

            Assert.Equal(0, h.Bus.SnapshotChunksBroadcast);
            Assert.Empty(h.Guest.World.Contents("storage"));
        }

        [Fact]
        public void ConcurrentMovesConvergeToTheServersLastMessage()
        {
            Harness h = new Harness();
            h.Host.World.Put("source", "item", 10);
            h.Guest.World.Put("source", "item", 10);
            h.Host.World.Put("host-destination", null, 0, clear: true);
            h.Host.World.Put("guest-destination", null, 0, clear: true);
            h.Guest.World.Put("host-destination", null, 0, clear: true);
            h.Guest.World.Put("guest-destination", null, 0, clear: true);

            // The server processes host first and guest second.
            h.Host.Core.NotifyMove("item", "host-destination", 10);
            h.Guest.Core.NotifyMove("item", "guest-destination", 10);
            h.Pump();

            foreach (Node node in h.Nodes)
            {
                Assert.True(node.World.Contents("source").Count == 0,
                    "states=" + string.Join(",", node.World.AppliedStates)
                    + " trace=" + string.Join(",", h.Bus.MessageTypes()));
                Assert.Empty(node.World.Contents("host-destination"));
                Assert.Equal("item", Assert.Single(node.World.Contents("guest-destination")).Key);
            }
        }

        [Fact]
        public void DeltaDuringSnapshotTransactionSurvivesTheOlderSnapshot()
        {
            ContainerSyncOptions options = new ContainerSyncOptions { MaxOutboundPerTick = 1 };
            Harness h = new Harness(options);
            for (int i = 0; i < 20; i++) h.Host.World.Put("storage", "item-" + i, i);
            h.Host.World.Put("destination", null, 0, clear: true);
            h.Guest.World.Put("destination", null, 0, clear: true);

            h.Host.Core.RequestPublish(0);
            h.Host.Core.Tick();                 // CONT_SYNC_BEGIN
            h.Bus.DeliverOne(h.Host);           // host captures and queues chunks
            h.Bus.DeliverOne(h.Guest);
            h.Host.Core.Tick();                 // only the first chunk
            h.Bus.DeliverOne(h.Guest);

            h.Guest.Core.NotifyMove("item-0", "destination", 0);
            h.Pump();

            Assert.DoesNotContain("item-0", h.Guest.World.Contents("storage").Keys);
            Assert.Contains("item-0", h.Guest.World.Contents("destination").Keys);
            Assert.Equal(h.Host.World.Contents("storage"), h.Guest.World.Contents("storage"));
            Assert.Equal(h.Host.World.Contents("destination"), h.Guest.World.Contents("destination"));
        }

        [Fact]
        public void DeltaForUnloadedContainerIsQueuedUntilItAppears()
        {
            Harness h = new Harness();
            h.Host.World.Put("source", "item", 10);
            h.Guest.World.Put("source", "item", 10);
            h.Guest.World.SetLoaded("destination", false);

            h.Host.Core.NotifyMove("item", "destination", 10);
            h.Pump();

            Assert.Equal(1, h.Guest.Core.PendingContainerCount);
            Assert.Empty(h.Guest.World.Contents("destination"));

            h.Guest.World.SetLoaded("destination", true);
            h.Clock.Now += 1;
            h.Pump();

            Assert.Equal(0, h.Guest.Core.PendingContainerCount);
            Assert.Contains("item", h.Guest.World.Contents("destination").Keys);
            Assert.Empty(h.Guest.World.Contents("source"));
        }

        [Fact]
        public void ClientBuffersDeltaUntilEverySnapshotChunkWasAssembled()
        {
            FakeWorld world = new FakeWorld();
            world.Put("storage", "old", 1);
            world.Put("destination", null, 0, clear: true);
            FakeClock clock = new FakeClock();
            FakeBus bus = new FakeBus(1);
            FakeContext context = new FakeContext(2, false, clock, bus);
            ContainerSyncCore core = new ContainerSyncCore(
                new ContainerSyncOptions(), context, world, new FakeSink(context, bus),
                new FakeLog());

            Assert.True(core.HandleMessage(new WorldMessage("CONT_SYNC",
                "1", "storage", "gen", "0", "2", "first", "1", "")));
            Assert.Equal(1, core.IncomingSnapshotCount);
            Assert.True(core.HandleMessage(new WorldMessage("CONT_MOVE",
                "1", "first", "destination", "1")));
            Assert.Empty(world.AppliedStates);

            Assert.True(core.HandleMessage(new WorldMessage("CONT_SYNC",
                "1", "storage", "gen", "1", "2", "second", "2", "")));

            Assert.Equal(new[] { "storage@1", "storage@2", "destination@3" },
                world.AppliedStates);
            Assert.Equal(new[] { "second" }, world.Contents("storage").Keys);
            Assert.Contains("first", world.Contents("destination").Keys);
            Assert.Single(world.Contents("destination"));
        }

        [Fact]
        public void SnapshotOutboundIsPacedAcrossTicksAndEndsWithEndMarker()
        {
            ContainerSyncOptions options = new ContainerSyncOptions { MaxOutboundPerTick = 2 };
            Harness h = new Harness(options);
            for (int i = 0; i < 18; i++) h.Host.World.Put("storage", "item-" + i, i);

            h.Host.Core.RequestPublish(0);
            h.Host.Core.Tick();                   // BEGIN
            h.Bus.DeliverOne(h.Host);             // queue chunks + END

            int maxInOneTick = 0;
            for (int tick = 0; tick < 10; tick++)
            {
                int before = h.Bus.CountMessagesFrom(1);
                h.Host.Core.Tick();
                int sent = h.Bus.CountMessagesFrom(1) - before;
                if (sent > maxInOneTick) maxInOneTick = sent;
            }

            Assert.InRange(maxInOneTick, 1, 2);
            Assert.Equal("CONT_SYNC_END", h.Bus.MessagesFrom(1)[h.Bus.MessagesFrom(1).Count - 1].Type);
        }

        [Fact]
        public void LeaseReleaseReceiptWaitsBehindQueuedSnapshotMessages()
        {
            ContainerSyncOptions options = new ContainerSyncOptions { MaxOutboundPerTick = 1 };
            Harness h = new Harness(options);
            for (int i = 0; i < 19; i++) h.Host.World.Put("storage", "item-" + i, i);

            h.Host.Core.RequestPublish(0);
            h.Host.Core.Tick();                 // CONT_SYNC_BEGIN is sent immediately
            h.Bus.DeliverOne(h.Host);           // host queues chunks + END

            int sent = 0;
            h.Host.Core.NotifyTake("item-0", "storage", delegate { sent++; });
            Assert.Equal(0, sent);

            h.Pump();
            Assert.Equal(1, sent);
        }

        [Fact]
        public void RandomInterleavedMovesAndTakesKeepEveryReplicaConverged()
        {
            Harness h = new Harness();
            for (int c = 0; c < 5; c++)
            {
                h.Host.World.Put("box-" + c, null, 0, clear: true);
                h.Guest.World.Put("box-" + c, null, 0, clear: true);
            }
            for (int i = 0; i < 12; i++)
                h.Host.World.Put("box-0", "item-" + i, 1000 + i);

            h.Host.Core.RequestPublish(0);
            h.Pump();
            AssertReplicasEqual(h);

            Random random = new Random(20261224);
            for (int step = 0; step < 250; step++)
            {
                Node actor = random.Next(2) == 0 ? h.Host : h.Guest;
                string item = "item-" + random.Next(12);
                if (random.Next(4) == 0)
                {
                    actor.Core.NotifyTake(item, "box-" + random.Next(5));
                }
                else
                {
                    actor.Core.NotifyMove(item, "box-" + random.Next(5), 2000 + step);
                }
                h.Pump();
                AssertReplicasEqual(h);
            }
        }

        private static void AssertReplicasEqual(Harness h)
        {
            for (int c = 0; c < 5; c++)
            {
                string uid = "box-" + c;
                Assert.Equal(h.Host.World.Contents(uid), h.Guest.World.Contents(uid));
            }
        }
    }

    internal sealed class Harness
    {
        public readonly FakeClock Clock = new FakeClock { Now = 1 };
        public readonly FakeBus Bus;
        public readonly TestNode Host;
        public readonly TestNode Guest;
        public readonly List<Node> Nodes;

        public Harness(ContainerSyncOptions options = null, int hostId = 1)
        {
            options = options ?? new ContainerSyncOptions();
            Bus = new FakeBus(hostId);
            Host = new TestNode(hostId, true, new FakeWorld(), Bus, Clock, options);
            Guest = new TestNode(hostId + 1, false, new FakeWorld(), Bus, Clock, options);
            Bus.Register(hostId, Host.Core);
            Bus.Register(hostId + 1, Guest.Core);
            Nodes = new List<Node> { Host, Guest };
            Worlds("Guest").Put("storage", null, 0, clear: true);
            Worlds("Guest").Put("modules", null, 0, clear: true);
        }

        public FakeWorld Worlds(string name)
        {
            return name == "Guest" ? Guest.World : Host.World;
        }

        public void Pump()
        {
            for (int step = 0; step < 300; step++)
            {
                bool work = false;
                while (Bus.DeliverOne(Host)) work = true;
                while (Bus.DeliverOne(Guest)) work = true;
                Host.Core.Tick();
                Guest.Core.Tick();
                if (!work && !Bus.HasPendingMessages) break;
            }
        }
    }

    internal class Node
    {
        public readonly FakeWorld World;
        public readonly ContainerSyncCore Core;

        protected Node(FakeWorld world, ContainerSyncCore core)
        {
            World = world;
            Core = core;
        }
    }

    internal sealed class TestNode : Node
    {
        public TestNode(int id, bool host, FakeWorld world, FakeBus bus,
            ContainerSyncOptions options = null)
            : this(id, host, world, bus, new FakeClock { Now = 1 }, options)
        {
        }

        public TestNode(int id, bool host, FakeWorld world, FakeBus bus,
            FakeClock clock, ContainerSyncOptions options)
            : base(world, CreateCore(id, host, world, bus, clock, options))
        {
        }

        private static ContainerSyncCore CreateCore(int id, bool host, FakeWorld world,
            FakeBus bus, FakeClock clock, ContainerSyncOptions options)
        {
            FakeContext context = new FakeContext(id, host, clock, bus);
            return new ContainerSyncCore(options ?? new ContainerSyncOptions(),
                context, world, new FakeSink(context, bus), new FakeLog());
        }
    }

    internal sealed class FakeContext : ISyncContext
    {
        private readonly FakeClock _clock;
        private int _generation;

        public int LocalPlayerId { get; }
        public bool Host { get; }
        public bool CanSend { get; set; } = true;
        public bool CanPublishSnapshots { get { return Host && CanSend; } }
        public bool CanAcceptMessages { get; set; } = true;
        public double Now { get { return _clock.Now; } }

        public FakeContext(int id, bool host, FakeClock clock, FakeBus bus)
        {
            LocalPlayerId = id;
            Host = host;
            _clock = clock;
        }

        public string NextGeneration()
        {
            return "gen-" + LocalPlayerId + "-" + (++_generation);
        }
    }

    internal sealed class FakeClock
    {
        public double Now;
    }

    internal sealed class FakeSink : IWorldMessageSink
    {
        private readonly FakeContext _context;
        private readonly FakeBus _bus;

        public FakeSink(FakeContext context, FakeBus bus)
        {
            _context = context;
            _bus = bus;
        }

        public void SendReliable(string type, params string[] args)
        {
            _bus.ClientSend(_context.LocalPlayerId, type, args);
        }
    }

    internal sealed class FakeLog : ISyncLog
    {
        public readonly List<string> Warnings = new List<string>();
        public void Info(string message) { }
        public void Warning(string message) { Warnings.Add(message); }
    }

    internal sealed class FakeWorld : IContainerWorld
    {
        private readonly Dictionary<string, Dictionary<string, SyncContainerItem>> _containers =
            new Dictionary<string, Dictionary<string, SyncContainerItem>>(StringComparer.Ordinal);
        private readonly HashSet<string> _unloaded = new HashSet<string>(StringComparer.Ordinal);
        public readonly List<string> AppliedStates = new List<string>();

        public FakeWorld Put(string containerUid, string itemUid, int techType,
            string slot = "", bool clear = false)
        {
            Dictionary<string, SyncContainerItem> container;
            if (!_containers.TryGetValue(containerUid, out container))
            {
                container = new Dictionary<string, SyncContainerItem>(StringComparer.Ordinal);
                _containers[containerUid] = container;
            }
            if (clear) container.Clear();
            if (itemUid != null) container[itemUid] = new SyncContainerItem(itemUid, techType, slot);
            return this;
        }

        public Dictionary<string, SyncContainerItem> Contents(string containerUid)
        {
            Dictionary<string, SyncContainerItem> container;
            return _containers.TryGetValue(containerUid, out container)
                ? container : new Dictionary<string, SyncContainerItem>();
        }

        public void SetLoaded(string containerUid, bool loaded)
        {
            if (!_containers.ContainsKey(containerUid))
                _containers[containerUid] = new Dictionary<string, SyncContainerItem>();
            if (loaded) _unloaded.Remove(containerUid);
            else _unloaded.Add(containerUid);
        }

        public List<SyncContainerSnapshot> CaptureLoadedContainers()
        {
            List<SyncContainerSnapshot> result = new List<SyncContainerSnapshot>();
            foreach (KeyValuePair<string, Dictionary<string, SyncContainerItem>> pair in _containers)
            {
                if (_unloaded.Contains(pair.Key)) continue;
                List<SyncContainerItem> items = new List<SyncContainerItem>();
                foreach (SyncContainerItem item in pair.Value.Values) items.Add(item.Clone());
                result.Add(new SyncContainerSnapshot(pair.Key, items));
            }
            return result;
        }

        public bool IsContainerLoaded(string containerUid)
        {
            return _containers.ContainsKey(containerUid) && !_unloaded.Contains(containerUid);
        }

        public void ApplyDesiredState(string containerUid,
            IReadOnlyList<SyncContainerItem> items, long version)
        {
            AppliedStates.Add(containerUid + "@" + version);
            if (!_containers.ContainsKey(containerUid))
                _containers[containerUid] = new Dictionary<string, SyncContainerItem>(StringComparer.Ordinal);

            // Like InventoryItem.SetInventoryItem in the game, moving an item
            // into one container detaches it from every other local container.
            HashSet<string> incoming = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < items.Count; i++) incoming.Add(items[i].ItemUid);
            foreach (KeyValuePair<string, Dictionary<string, SyncContainerItem>> pair in _containers)
            {
                List<string> remove = null;
                foreach (string uid in incoming)
                {
                    if (!pair.Value.ContainsKey(uid)) continue;
                    if (remove == null) remove = new List<string>();
                    remove.Add(uid);
                }
                if (remove != null)
                    for (int i = 0; i < remove.Count; i++) pair.Value.Remove(remove[i]);
            }

            Dictionary<string, SyncContainerItem> target =
                new Dictionary<string, SyncContainerItem>(StringComparer.Ordinal);
            for (int i = 0; i < items.Count; i++) target[items[i].ItemUid] = items[i].Clone();
            _containers[containerUid] = target;
        }
    }

    internal sealed class FakeBus
    {
        private readonly int _hostId;
        private readonly Dictionary<int, ContainerSyncCore> _clients =
            new Dictionary<int, ContainerSyncCore>();
        private readonly Dictionary<ContainerSyncCore, int> _clientIds =
            new Dictionary<ContainerSyncCore, int>();
        private readonly Dictionary<int, Queue<WorldMessage>> _inboxes =
            new Dictionary<int, Queue<WorldMessage>>();
        private readonly List<TraceMessage> _trace = new List<TraceMessage>();
        private bool _barrier;
        private string _generation;
        private readonly List<WorldMessage> _buffered = new List<WorldMessage>();

        public int SnapshotChunksBroadcast { get; private set; }
        public bool HasPendingMessages
        {
            get
            {
                foreach (Queue<WorldMessage> queue in _inboxes.Values)
                    if (queue.Count > 0) return true;
                return false;
            }
        }

        public FakeBus(int hostId)
        {
            _hostId = hostId;
        }

        public void Register(int id, ContainerSyncCore core)
        {
            _clients[id] = core;
            _clientIds[core] = id;
            _inboxes[id] = new Queue<WorldMessage>();
        }

        public void ClientSend(int senderId, string type, params string[] args)
        {
            string[] prefixed = new string[args.Length + 1];
            prefixed[0] = senderId.ToString();
            Array.Copy(args, 0, prefixed, 1, args.Length);
            _trace.Add(new TraceMessage(senderId, type, prefixed));

            if (type == "CONT_SYNC_BEGIN")
            {
                if (senderId != _hostId || args.Length != 1) return;
                if (_barrier) FlushBarrier();
                _barrier = true;
                _generation = args[0];
                Broadcast(new WorldMessage(type, prefixed));
                return;
            }
            if (type == "CONT_SYNC")
            {
                if (!_barrier || senderId != _hostId || args.Length < 4 || args[1] != _generation)
                    return;
                SnapshotChunksBroadcast++;
                Broadcast(new WorldMessage(type, prefixed));
                return;
            }
            if (type == "CONT_SYNC_END")
            {
                if (!_barrier || senderId != _hostId || args.Length != 1 || args[0] != _generation)
                    return;
                Broadcast(new WorldMessage(type, prefixed));
                FlushBarrier();
                return;
            }
            WorldMessage delta = new WorldMessage(type, prefixed);
            if (_barrier) _buffered.Add(delta);
            else Broadcast(delta);
        }

        private void FlushBarrier()
        {
            _barrier = false;
            _generation = null;
            for (int i = 0; i < _buffered.Count; i++) Broadcast(_buffered[i]);
            _buffered.Clear();
        }

        private void Broadcast(WorldMessage message)
        {
            foreach (Queue<WorldMessage> inbox in _inboxes.Values) inbox.Enqueue(message);
        }

        public bool DeliverOne(Node node)
        {
            Queue<WorldMessage> inbox;
            if (!_inboxes.TryGetValue(_clientIds[node.Core], out inbox) || inbox.Count == 0)
                return false;
            node.Core.HandleMessage(inbox.Dequeue());
            return true;
        }

        public int CountMessagesFrom(int senderId)
        {
            int count = 0;
            for (int i = 0; i < _trace.Count; i++) if (_trace[i].SenderId == senderId) count++;
            return count;
        }

        public List<TraceMessage> MessagesFrom(int senderId)
        {
            List<TraceMessage> result = new List<TraceMessage>();
            for (int i = 0; i < _trace.Count; i++)
                if (_trace[i].SenderId == senderId) result.Add(_trace[i]);
            return result;
        }

        public List<string> MessageTypes()
        {
            List<string> result = new List<string>();
            for (int i = 0; i < _trace.Count; i++) result.Add(_trace[i].Type);
            return result;
        }
    }

    internal sealed class TraceMessage
    {
        public readonly int SenderId;
        public readonly string Type;
        public readonly string[] Args;

        public TraceMessage(int senderId, string type, string[] args)
        {
            SenderId = senderId;
            Type = type;
            Args = args;
        }
    }
}
