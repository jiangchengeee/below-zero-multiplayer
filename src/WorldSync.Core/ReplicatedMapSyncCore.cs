using System;
using System.Collections.Generic;

namespace BelowZeroMultiplayer.WorldSync.Core
{
    /// <summary>Port for one or more host-authoritative key/value state domains.</summary>
    public interface IReplicatedMapWorld
    {
        Dictionary<string, string> ReadDomain(string domain);
        void Apply(string domain, string key, string value, bool exists);
    }

    /// <summary>An allow-remove domain sends deletions; streaming domains only upsert.</summary>
    public sealed class MapSyncDomain
    {
        public readonly string Name;
        public readonly bool AllowRemove;

        public MapSyncDomain(string name, bool allowRemove)
        {
            Name = name;
            AllowRemove = allowRemove;
        }
    }

    /// <summary>
    /// Host-authoritative replicated map. The host compares its current world
    /// with the last published values and sends only changes. Guests keep the
    /// host values and never publish authoritative state.
    /// </summary>
    public sealed class ReplicatedMapSyncCore
    {
        private const string WorldSet = "WORLD_SET";
        private const string WorldRemove = "WORLD_REMOVE";
        private const string WorldBatch = "WORLD_BATCH";
        private const int BatchChanges = 256;

        private readonly ISyncContext _context;
        private readonly IReplicatedMapWorld _world;
        private readonly IWorldMessageSink _sink;
        private readonly ISyncLog _log;
        private readonly List<MapSyncDomain> _domains;
        private readonly Dictionary<string, string> _published =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly HashSet<string> _removable =
            new HashSet<string>(StringComparer.Ordinal);

        private double _nextPublishAt;

        public ReplicatedMapSyncCore(ISyncContext context, IReplicatedMapWorld world,
            IWorldMessageSink sink, ISyncLog log, params MapSyncDomain[] domains)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _world = world ?? throw new ArgumentNullException(nameof(world));
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            _log = log;
            _domains = new List<MapSyncDomain>(domains ?? new MapSyncDomain[0]);
            for (int i = 0; i < _domains.Count; i++)
                if (_domains[i].AllowRemove) _removable.Add(_domains[i].Name);
        }

        public int PublishedCount { get { return _published.Count; } }

        public void Tick()
        {
            if (!_context.CanPublishSnapshots || !_context.CanSend) return;
            if (_context.Now < _nextPublishAt) return;
            _nextPublishAt = _context.Now + 1.0;
            Publish(false);
        }

        /// <summary>Called after INWORLD so a joining client gets every key once.</summary>
        public void PublishFull()
        {
            if (!_context.CanPublishSnapshots || !_context.CanSend) return;
            Publish(true);
        }

        public void ResetSession()
        {
            _published.Clear();
            _nextPublishAt = 0;
        }

        private void Publish(bool force)
        {
            List<string> batch = new List<string>();
            for (int d = 0; d < _domains.Count; d++)
            {
                MapSyncDomain domain = _domains[d];
                Dictionary<string, string> current = _world.ReadDomain(domain.Name)
                    ?? new Dictionary<string, string>();
                foreach (KeyValuePair<string, string> pair in current)
                {
                    string composite = domain.Name + "|" + pair.Key;
                    string previous;
                    if (!force && _published.TryGetValue(composite, out previous)
                        && previous == pair.Value) continue;
                    _published[composite] = pair.Value;
                    batch.Add("SET\t" + domain.Name + "\t" + pair.Key + "\t"
                        + System.Uri.EscapeDataString(pair.Value ?? ""));
                }

                if (!domain.AllowRemove) continue;
                List<string> removed = null;
                foreach (KeyValuePair<string, string> previous in _published)
                {
                    int split = previous.Key.IndexOf('|');
                    if (split <= 0 || previous.Key.Substring(0, split) != domain.Name) continue;
                    string key = previous.Key.Substring(split + 1);
                    if (current.ContainsKey(key)) continue;
                    if (removed == null) removed = new List<string>();
                    removed.Add(key);
                }
                if (removed == null) continue;
                for (int i = 0; i < removed.Count; i++)
                {
                    _published.Remove(domain.Name + "|" + removed[i]);
                    batch.Add("REMOVE\t" + domain.Name + "\t" + removed[i]);
                }
            }
            SendBatch(batch);
            if (_log != null) _log.Info("主机状态表已发布，共 " + _published.Count + " 项");
        }

        private void SendBatch(List<string> changes)
        {
            if (changes == null || changes.Count == 0) return;
            for (int start = 0; start < changes.Count; start += BatchChanges)
            {
                int count = Math.Min(BatchChanges, changes.Count - start);
                System.Text.StringBuilder text = new System.Text.StringBuilder();
                text.Append("1\n");
                for (int i = 0; i < count; i++)
                    text.Append(changes[start + i]).Append('\n');
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(text.ToString());
                string encoded = System.Convert.ToBase64String(bytes)
                    .TrimEnd('=').Replace('+', '-').Replace('/', '_');
                _sink.SendReliable(WorldBatch, encoded);
            }
        }

        public bool HandleMessage(WorldMessage msg)
        {
            if (msg.Type != WorldSet && msg.Type != WorldRemove) return false;
            if (!_context.CanAcceptMessages || _context.CanPublishSnapshots) return true;
            // S→C: hostPlayerId, domain, key, [value]
            string domain = msg.Arg(1);
            string key = msg.Arg(2);
            if (string.IsNullOrEmpty(domain) || string.IsNullOrEmpty(key)) return true;
            if (!IsConfigured(domain)) return true;
            if (msg.Type == WorldSet)
            {
                _world.Apply(domain, key, msg.Arg(3), true);
                _published[domain + "|" + key] = msg.Arg(3);
            }
            else
            {
                if (!_removable.Contains(domain)) return true;
                _world.Apply(domain, key, "", false);
                _published.Remove(domain + "|" + key);
            }
            return true;
        }

        private bool IsConfigured(string domain)
        {
            for (int i = 0; i < _domains.Count; i++)
                if (_domains[i].Name == domain) return true;
            return false;
        }
    }
}
