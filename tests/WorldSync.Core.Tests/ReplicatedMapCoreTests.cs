using System;
using System.Collections.Generic;
using System.Text;
using BelowZeroMultiplayer.WorldSync.Core;
using Xunit;

namespace BelowZeroMultiplayer.WorldSync.Core.Tests
{
    public sealed class ReplicatedMapCoreTests
    {
        [Fact]
        public void HostPublishesInitialAndChangedValuesOnly()
        {
            MapHarness h = new MapHarness();
            h.Host.World.Set("base", "power", "80");
            h.Host.World.Set("time", "world", "100");
            h.Host.Core.PublishFull();
            h.Pump();
            Assert.Equal("80", h.Guest.World.Get("base", "power"));
            Assert.Equal("100", h.Guest.World.Get("time", "world"));

            int before = h.Bus.SetCount;
            h.Host.Core.Tick();
            h.Pump();
            Assert.Equal(before, h.Bus.SetCount);

            h.Host.World.Set("base", "power", "70");
            h.Clock.Now += 1.1;
            h.Host.Core.Tick();
            h.Pump();
            Assert.Equal("70", h.Guest.World.Get("base", "power"));
            Assert.Equal(before + 1, h.Bus.SetCount);
        }

        [Fact]
        public void RemovalsApplyToProgressButNotToStreamedRuntimeObjects()
        {
            MapHarness h = new MapHarness();
            h.Host.World.Set("progress", "goal-a", "1");
            h.Host.World.Set("base", "base-a", "state");
            h.Host.Core.PublishFull();
            h.Pump();

            h.Host.World.Remove("progress", "goal-a");
            h.Host.World.Remove("base", "base-a");
            h.Clock.Now += 1.1;
            h.Host.Core.Tick();
            h.Pump();

            Assert.False(h.Guest.World.Has("progress", "goal-a"));
            Assert.True(h.Guest.World.Has("base", "base-a"));
        }

        [Fact]
        public void FullPublishResendsUnchangedBaselineToLateGuest()
        {
            MapHarness h = new MapHarness();
            h.Host.World.Set("time", "world", "123");
            h.Host.Core.PublishFull();
            h.Pump();
            int before = h.Bus.SetCount;
            h.Host.Core.PublishFull();
            h.Pump();
            Assert.Equal(before + 1, h.Bus.SetCount);
            Assert.Equal("123", h.Guest.World.Get("time", "world"));
        }

        [Fact]
        public void GuestsNeverPublishAuthoritativeValues()
        {
            MapHarness h = new MapHarness();
            h.Guest.World.Set("time", "world", "999");
            h.Guest.Core.PublishFull();
            h.Pump();
            Assert.Equal(0, h.Bus.SetCount);
            Assert.Equal("", h.Host.World.Get("time", "world"));
        }
    }

    internal sealed class MapHarness
    {
        public readonly FakeClock Clock = new FakeClock { Now = 1 };
        public readonly MapBus Bus = new MapBus(1);
        public readonly MapNode Host;
        public readonly MapNode Guest;

        public MapHarness()
        {
            MapSyncDomain[] domains =
            {
                new MapSyncDomain("time", false),
                new MapSyncDomain("base", false),
                new MapSyncDomain("progress", true),
            };
            Host = new MapNode(1, true, new MapWorld(), Bus, Clock, domains);
            Guest = new MapNode(2, false, new MapWorld(), Bus, Clock, domains);
            Bus.Register(Host);
            Bus.Register(Guest);
        }

        public void Pump()
        {
            for (int i = 0; i < 100; i++)
            {
                bool work = false;
                while (Bus.DeliverOne(Host)) work = true;
                while (Bus.DeliverOne(Guest)) work = true;
                Host.Core.Tick();
                Guest.Core.Tick();
                if (!work && !Bus.HasPending) break;
            }
        }
    }

    internal sealed class MapNode
    {
        public readonly int Id;
        public readonly MapWorld World;
        public readonly ReplicatedMapSyncCore Core;

        public MapNode(int id, bool host, MapWorld world, MapBus bus,
            FakeClock clock, MapSyncDomain[] domains)
        {
            Id = id;
            World = world;
            FakeContext context = new FakeContext(id, host, clock, null);
            Core = new ReplicatedMapSyncCore(context, world,
                new MapSink(id, bus), null, domains);
        }
    }

    internal sealed class MapSink : IWorldMessageSink
    {
        private readonly int _id;
        private readonly MapBus _bus;
        public MapSink(int id, MapBus bus) { _id = id; _bus = bus; }
        public void SendReliable(string type, params string[] args)
        {
            _bus.ClientSend(_id, type, args);
        }
    }

    internal sealed class MapWorld : IReplicatedMapWorld
    {
        private readonly Dictionary<string, Dictionary<string, string>> _domains =
            new Dictionary<string, Dictionary<string, string>>();
        public readonly List<string> Applied = new List<string>();

        public void Set(string domain, string key, string value)
        {
            Domain(domain)[key] = value;
        }

        public void Remove(string domain, string key)
        {
            Domain(domain).Remove(key);
        }

        public string Get(string domain, string key)
        {
            string value;
            return Domain(domain).TryGetValue(key, out value) ? value : "";
        }

        public bool Has(string domain, string key)
        {
            return Domain(domain).ContainsKey(key);
        }

        private Dictionary<string, string> Domain(string domain)
        {
            Dictionary<string, string> result;
            if (!_domains.TryGetValue(domain, out result))
            {
                result = new Dictionary<string, string>(StringComparer.Ordinal);
                _domains[domain] = result;
            }
            return result;
        }

        public Dictionary<string, string> ReadDomain(string domain)
        {
            return new Dictionary<string, string>(Domain(domain), StringComparer.Ordinal);
        }

        public void Apply(string domain, string key, string value, bool exists)
        {
            Applied.Add(domain + "|" + key + "=" + (exists ? value : "<remove>"));
            if (exists) Domain(domain)[key] = value;
            else Domain(domain).Remove(key);
        }
    }

    internal sealed class MapBus
    {
        private readonly int _hostId;
        private readonly Dictionary<int, MapNode> _nodes = new Dictionary<int, MapNode>();
        private readonly Dictionary<int, Queue<WorldMessage>> _inbox =
            new Dictionary<int, Queue<WorldMessage>>();
        public int SetCount { get; private set; }
        public bool HasPending
        {
            get
            {
                foreach (Queue<WorldMessage> queue in _inbox.Values)
                    if (queue.Count > 0) return true;
                return false;
            }
        }

        public MapBus(int hostId) { _hostId = hostId; }
        public void Register(MapNode node)
        {
            _nodes[node.Id] = node;
            _inbox[node.Id] = new Queue<WorldMessage>();
        }

        public void ClientSend(int sender, string type, params string[] args)
        {
            if (sender != _hostId) return;
            if (type == "WORLD_BATCH")
            {
                byte[] bytes = DecodeB64(args[0]);
                string[] lines = Encoding.UTF8.GetString(bytes).Split('\n');
                for (int i = 1; i < lines.Length; i++)
                {
                    if (lines[i].Length == 0) continue;
                    string[] parts = lines[i].Split('\t');
                    if (parts[0] == "SET")
                    {
                        SetCount++;
                        Enqueue(sender, "WORLD_SET", parts[1], parts[2],
                            Uri.UnescapeDataString(parts[3]));
                    }
                    else if (parts[0] == "REMOVE")
                    {
                        Enqueue(sender, "WORLD_REMOVE", parts[1], parts[2]);
                    }
                }
                return;
            }
            if (type == "WORLD_SET") SetCount++;
            Enqueue(sender, type, args);
        }

        private static byte[] DecodeB64(string value)
        {
            string standard = value.Replace('-', '+').Replace('_', '/');
            standard += new string('=', (4 - standard.Length % 4) % 4);
            return Convert.FromBase64String(standard);
        }

        private void Enqueue(int sender, string type, params string[] args)
        {
            string[] prefixed = new string[args.Length + 1];
            prefixed[0] = sender.ToString();
            Array.Copy(args, 0, prefixed, 1, args.Length);
            WorldMessage msg = new WorldMessage(type, prefixed);
            foreach (KeyValuePair<int, MapNode> pair in _nodes)
                if (pair.Key != sender) _inbox[pair.Key].Enqueue(msg);
        }

        public bool DeliverOne(MapNode node)
        {
            Queue<WorldMessage> queue = _inbox[node.Id];
            if (queue.Count == 0) return false;
            node.Core.HandleMessage(queue.Dequeue());
            return true;
        }
    }
}
