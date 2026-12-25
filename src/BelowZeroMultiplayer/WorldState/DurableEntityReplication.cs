using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Sparse durable entity replication for fires, creatures, base runtime,
    /// vehicles and dropped world items. The first scan publishes a
    /// non-overwriting baseline; later scans send only changed fields behind
    /// one entity lease. Restore merges materialized fields into the same
    /// observation table so streaming unload/reload does not echo.
    /// </summary>
    internal sealed class DurableEntityReplication
    {
        private const int BaselineChunkEntities = 256;
        private readonly Plugin _plugin;
        private readonly UnityDurableEntityWorld _world;
        private readonly WorldLeaseReplication _leases;
        private readonly SimulationOwnershipReplication _simulations;
        private readonly Dictionary<string, DurableEntityObservation> _last =
            new Dictionary<string, DurableEntityObservation>(StringComparer.Ordinal);
        private readonly Dictionary<string, DurableEntityObservation> _pending =
            new Dictionary<string, DurableEntityObservation>(StringComparer.Ordinal);
        private float _scanTimer;
        private int _presenceTicks;
        private bool _baselineSent;

        public DurableEntityReplication(
            Plugin plugin, WorldLeaseReplication leases,
            SimulationOwnershipReplication simulations)
        {
            _plugin = plugin;
            _leases = leases;
            _simulations = simulations;
            _world = new UnityDurableEntityWorld(plugin, simulations);
        }

        public void ResetSession()
        {
            _last.Clear();
            _pending.Clear();
            _scanTimer = 0f;
            _presenceTicks = 0;
            _baselineSent = false;
        }

        public void Update()
        {
            if (!_plugin.IsPersistentWorldSession || !_plugin.IsWorldRestoreReady)
                return;
            _scanTimer += UnityEngine.Time.unscaledDeltaTime;
            if (_scanTimer < 1f) return;
            _scanTimer = 0f;
            FlushPending();

            // Presence includes every loaded machine so simulation ownership
            // can be claimed. Field replication is filtered separately below:
            // a follower must not baseline or mutate a machine it does not own.
            List<DurableEntityObservation> current = _world.CaptureForReplication();
            if (!_baselineSent)
            {
                List<DurableEntityObservation> baseline =
                    new List<DurableEntityObservation>();
                for (int i = 0; i < current.Count; i++)
                {
                    if (!CanReplicate(current[i]))
                    {
                        _last.Remove(current[i].Key);
                        continue;
                    }
                    baseline.Add(current[i]);
                    _last[current[i].Key] = current[i].Clone();
                }
                SendBaseline(baseline);
                _baselineSent = true;
                ReportPresence(current);
                return;
            }

            for (int i = 0; i < current.Count; i++)
            {
                DurableEntityObservation observation = current[i];
                if (!CanReplicate(observation))
                {
                    _last.Remove(observation.Key);
                    continue;
                }
                DurableEntityObservation previous;
                _last.TryGetValue(observation.Key, out previous);
                Dictionary<string, string> changed = ChangedFields(previous, observation);
                if (changed.Count > 0)
                {
                    string entity = observation.Kind + ":" + observation.Uid;
                    DurableEntityObservation snapshot = observation.Clone();
                    _last[observation.Key] = snapshot;
                    _leases.QueueMutation(entity, release =>
                    {
                        SendFields(snapshot.Kind, snapshot.Uid, changed);
                        release();
                    });
                }
            }
            _presenceTicks++;
            if (_presenceTicks >= 5)
            {
                _presenceTicks = 0;
                ReportPresence(current);
            }
        }

        private bool CanReplicate(DurableEntityObservation observation)
        {
            if (observation == null) return false;
            if (observation.Kind != "basemachine") return true;
            return _simulations.CanAuthor(
                "basemachine:" + observation.Uid);
        }

        public bool HandleNetworkMessage(NetMessage msg)
        {
            if (msg.Args == null) return false;
            if (msg.Type == "ENTITY_FIELDS")
            {
                if (msg.Args.Length < 5) return true;
                if (msg.IntArg(0) == _plugin.NetworkPlayerId) return true;
                ApplyIncoming(msg.Arg(1), msg.Arg(2), true, msg.Args, 3);
                return true;
            }
            if (msg.Type == "ENTITY_REMOVE")
            {
                if (msg.Args.Length < 3) return true;
                if (msg.IntArg(0) == _plugin.NetworkPlayerId) return true;
                ApplyIncoming(msg.Arg(1), msg.Arg(2), false, msg.Args, 3);
                return true;
            }
            if (msg.Type == "WORLD_RESTORE_ENTITY")
            {
                if (msg.Args.Length < 5) return true;
                bool present = msg.Arg(4) == "1"
                    || msg.Arg(4).Equals("true", StringComparison.OrdinalIgnoreCase);
                ApplyIncoming(msg.Arg(2), msg.Arg(3), present, msg.Args, 5);
                return true;
            }
            return false;
        }

#if BZM_E2E
        public List<DurableEntityObservation> CaptureDebug()
        {
            return _world.CaptureForReplication();
        }
#endif

        private bool ApplyIncoming(
            string kind, string uid, bool present, string[] args, int start)
        {
            Dictionary<string, string> fields =
                new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = start; i + 1 < args.Length; i += 2)
                fields[args[i]] = args[i + 1];
            string key = kind + "|" + uid;
            DurableEntityObservation observation;
            if (!_last.TryGetValue(key, out observation))
            {
                observation = new DurableEntityObservation { Kind = kind, Uid = uid };
            }
            observation.Present = present;
            if (present)
            {
                foreach (KeyValuePair<string, string> pair in fields)
                    observation.Fields[pair.Key] = pair.Value;
            }
            _last[key] = observation;

            bool applied = _world.Apply(kind, uid, fields, present);
            if (applied)
            {
                DurableEntityObservation captured = _world.CaptureOne(kind, uid);
                if (captured != null) _last[key] = captured;
                _pending.Remove(key);
            }
            else
            {
                DurableEntityObservation pending;
                if (!_pending.TryGetValue(key, out pending))
                    pending = observation.Clone();
                else
                {
                    pending.Present = present;
                    if (present)
                    {
                        foreach (KeyValuePair<string, string> pair in fields)
                            pending.Fields[pair.Key] = pair.Value;
                    }
                }
                _pending[key] = pending;
            }
            return true;
        }

        private void FlushPending()
        {
            if (_pending.Count == 0) return;
            List<string> keys = new List<string>(_pending.Keys);
            for (int i = 0; i < keys.Count; i++)
            {
                DurableEntityObservation pending = _pending[keys[i]];
                if (!_world.Apply(pending.Kind, pending.Uid,
                    pending.Fields, pending.Present)) continue;
                _pending.Remove(keys[i]);
                DurableEntityObservation captured =
                    _world.CaptureOne(pending.Kind, pending.Uid);
                if (captured != null) _last[pending.Key] = captured;
            }
        }

        private static Dictionary<string, string> ChangedFields(
            DurableEntityObservation previous, DurableEntityObservation current)
        {
            Dictionary<string, string> changed =
                new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> pair in current.Fields)
            {
                string old;
                if (previous == null || !previous.Present
                    || !previous.Fields.TryGetValue(pair.Key, out old)
                    || old != pair.Value)
                    changed[pair.Key] = pair.Value;
            }
            return changed;
        }

        private void SendBaseline(List<DurableEntityObservation> observations)
        {
            if (observations == null || observations.Count == 0) return;
            List<DurableEntityObservation> sorted =
                new List<DurableEntityObservation>(observations);
            sorted.Sort(delegate(DurableEntityObservation a, DurableEntityObservation b)
            {
                int kind = string.CompareOrdinal(a.Kind, b.Kind);
                return kind != 0 ? kind : string.CompareOrdinal(a.Uid, b.Uid);
            });
            for (int start = 0; start < sorted.Count; start += BaselineChunkEntities)
            {
                int count = Math.Min(BaselineChunkEntities, sorted.Count - start);
                StringBuilder payload = new StringBuilder();
                payload.Append("1\n");
                for (int i = 0; i < count; i++)
                {
                    DurableEntityObservation entity = sorted[start + i];
                    if (entity.Fields.Count == 0) continue;
                    payload.Append(entity.Kind).Append('\t').Append(entity.Uid);
                    foreach (KeyValuePair<string, string> pair in entity.Fields)
                    {
                        payload.Append('\t').Append(pair.Key).Append('\t').Append(pair.Value);
                    }
                    payload.Append('\n');
                }
                if (payload.Length <= 2) continue;
                _plugin.SendWorldState("ENTITY_BASELINE",
                    B64(Encoding.UTF8.GetBytes(payload.ToString())));
            }
        }

        private void SendFields(
            string kind, string uid, Dictionary<string, string> fields)
        {
            if (fields == null || fields.Count == 0) return;
            List<string> keys = new List<string>(fields.Keys);
            keys.Sort(StringComparer.Ordinal);
            // Type is passed separately to SendWorldState; each field adds
            // two args (name/value) after kind and uid.
            string[] args = new string[2 + keys.Count * 2];
            args[0] = kind;
            args[1] = uid;
            int index = 2;
            for (int i = 0; i < keys.Count; i++)
            {
                args[index++] = keys[i];
                args[index++] = fields[keys[i]];
            }
            _plugin.SendWorldState("ENTITY_FIELDS", args);
        }

        private void ReportPresence(List<DurableEntityObservation> current)
        {
            Dictionary<string, List<WorldEntityPosition>> byKind =
                new Dictionary<string, List<WorldEntityPosition>>(StringComparer.Ordinal);
            for (int i = 0; i < current.Count; i++)
            {
                DurableEntityObservation entity = current[i];
                if (!entity.Active) continue;
                List<WorldEntityPosition> list;
                if (!byKind.TryGetValue(entity.Kind, out list))
                {
                    list = new List<WorldEntityPosition>();
                    byKind[entity.Kind] = list;
                }
                list.Add(new WorldEntityPosition
                {
                    Kind = entity.Kind,
                    Uid = entity.Uid,
                    Position = entity.Position,
                    ActiveInHierarchy = true,
                });
            }
            foreach (KeyValuePair<string, List<WorldEntityPosition>> pair in byKind)
            {
                _plugin.ReportEntityCells(pair.Value);
                _plugin.ReportLoadedEntities(pair.Key, pair.Value);
                _simulations.ObserveLoaded(pair.Key, pair.Value);
            }
        }

        private static string B64(byte[] bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=')
                .Replace('+', '-').Replace('/', '_');
        }
    }
}
