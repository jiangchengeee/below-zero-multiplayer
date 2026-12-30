using System;
using System.Collections.Generic;
using System.Text;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Sparse durable entity replication for fires, creatures, base runtime,
    /// vehicles and dropped world items. The first scan publishes a
    /// non-overwriting baseline; creature samples use simulation ownership
    /// directly, other changes use resource leases. Restore merges materialized fields into the same
    /// observation table so streaming unload/reload does not echo.
    /// </summary>
    internal sealed class DurableEntityReplication
    {
        private const int BaselineChunkEntities = 256;
        private const int DeferredLiveLimit = 4096;
        private const int MaxLiveAppliesPerFrame = 256;
        private const float LiveApplyTimeBudgetSeconds = 0.002f;
        private readonly Plugin _plugin;
        private readonly UnityDurableEntityWorld _world;
        private readonly WorldLeaseReplication _leases;
        private readonly SimulationOwnershipReplication _simulations;
        private readonly Dictionary<string, DurableEntityObservation> _last =
            new Dictionary<string, DurableEntityObservation>(StringComparer.Ordinal);
        private readonly Dictionary<string, DurableEntityObservation> _pending =
            new Dictionary<string, DurableEntityObservation>(StringComparer.Ordinal);
        private readonly Queue<NetMessage> _deferredLive =
            new Queue<NetMessage>();
        private readonly Dictionary<string, DockingRestore> _dockingRestores =
            new Dictionary<string, DockingRestore>(StringComparer.Ordinal);
        private float _scanTimer;
        private float _dockingReassertTimer;
        private int _presenceTicks;
        private uint _scanNumber;
        private sealed class PendingCreature
        {
            public string RequestId;
            public DurableEntityObservation Sample;
            public float Deadline;
        }

        private long _sequence;
        private readonly Dictionary<string, PendingCreature> _creatures =
            new Dictionary<string, PendingCreature>(StringComparer.Ordinal);
        private bool _baselineSent;
        private bool _deferredOverflow;

        public DurableEntityReplication(
            Plugin plugin, WorldLeaseReplication leases,
            SimulationOwnershipReplication simulations)
        {
            _plugin = plugin;
            _leases = leases;
            _simulations = simulations;
            _world = new UnityDurableEntityWorld(plugin, simulations);
        }

        internal bool CanAdvanceFiltration(string uid)
        {
            return _baselineSent && !_deferredOverflow
                && !_pending.ContainsKey("basemachine|" + uid)
                && _simulations.CanAuthor("basemachine:" + uid);
        }

        public void ResetSession()
        {
            _last.Clear();
            _creatures.Clear();
            _pending.Clear();
            _scanTimer = 0f;
            _presenceTicks = 0;
            _baselineSent = false;
            _deferredLive.Clear();
            _dockingRestores.Clear();
            _deferredOverflow = false;
            _dockingReassertTimer = 0f;
        }

        public void Update()
        {
            if (!_plugin.IsPersistentWorldSession || !_plugin.IsWorldRestoreReady)
                return;
            if (_plugin.IsWorldGameplayReady)
            {
                if (_deferredOverflow)
                {
                    _deferredLive.Clear();
                    _deferredOverflow = false;
                    _plugin.RequestMaterializedWorldResync("live_overflow");
                    return;
                }
                // A joining client can receive a catch-up burst as soon as it
                // sends INWORLD. Apply a small budget per frame so Unity gets
                // through its first gameplay ticks without a main-thread spike.
                int budget = MaxLiveAppliesPerFrame;
                float started = UnityEngine.Time.realtimeSinceStartup;
                while (budget-- > 0 && _deferredLive.Count > 0)
                {
                    ApplyDeferredLive(_deferredLive.Dequeue());
                    if (UnityEngine.Time.realtimeSinceStartup - started
                        >= LiveApplyTimeBudgetSeconds) break;
                }
                ReassertRestoredDocking();
            }
            if (!_plugin.IsWorldGameplayReady || _deferredLive.Count > 0)
            {
                // Presence and simulation ownership are metadata; they do not
                // mutate Unity objects and must be reported before gameplay so
                // a slow-loading peer still receives its fair owner set.
                _scanTimer += UnityEngine.Time.unscaledDeltaTime;
                if (_scanTimer < 1f) return;
                _scanTimer = 0f;
                if (!_plugin.IsWorldGameplayReady && !WaitScreen.IsWaiting) FlushPending(true);
                ReportPresence(_world.CaptureForReplication());
                return;
            }
            _scanTimer += UnityEngine.Time.unscaledDeltaTime;
            if (_scanTimer < 1f) return;
            _scanTimer = 0f;
            FlushPending();
            _scanNumber++;
            if (_creatures.Count > 0)
            {
                foreach (string uid in new List<string>(_creatures.Keys))
                {
                    if (_creatures[uid].Deadline > UnityEngine.Time.unscaledTime
                        && _simulations.CanAuthor("creature:" + uid)) continue;
                    _creatures.Remove(uid);
                    _last.Remove("creature|" + uid);
                }
            }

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
                    DurableEntityObservation observable =
                        AuthoritativeObservation(current[i]);
                    if (observable == null)
                    {
                        _last.Remove(current[i].Key);
                        continue;
                    }
                    baseline.Add(observable);
                    _last[current[i].Key] = observable.Clone();
                }
                // Entity baselines seed missing materialized fields; only the
                // current World coordinator is authoritative for that seed.
                // Guests still keep the same local observation table so a
                // coordinator handoff can publish a fresh baseline.
                if (_plugin.IsWorldCoordinator) SendBaseline(baseline);
                _baselineSent = true;
                ReportPresence(current);
                return;
            }

            for (int i = 0; i < current.Count; i++)
            {
                DurableEntityObservation observation =
                    AuthoritativeObservation(current[i]);
                if (observation == null)
                {
                    _last.Remove(current[i].Key);
                    continue;
                }
                if (observation.Kind == "creature" && _creatures.ContainsKey(observation.Uid))
                    continue;
                DurableEntityObservation previous;
                _last.TryGetValue(observation.Key, out previous);
                Dictionary<string, string> changed = ChangedFields(previous, observation);
                if (changed.Count > 0)
                {
                    string entity = observation.Kind + ":" + observation.Uid;
                    if (observation.Kind == "creature")
                    {
                        // Sample and send in this tick. Never queue an old owner's
                        // creature state behind a second, independently timed lease.
                        if (!_simulations.CanAuthor(entity)) continue;
                        // Throttle only distant, continuous motion. Any semantic
                        // transition, damage, new authority or death bypasses it.
                        if (previous != null && DeferDistantMotion(observation, changed)) continue;
                        string id = (++_sequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
                        _creatures[observation.Uid] = new PendingCreature
                        {
                            RequestId = id, Sample = observation.Clone(),
                            Deadline = UnityEngine.Time.unscaledTime + 10f,
                        };
                        SendFields(observation.Kind, observation.Uid, changed, id);
                        continue;
                    }
                    DurableEntityObservation snapshot = observation.Clone();
                    _last[observation.Key] = snapshot;
                    _leases.QueueMutation(entity, release =>
                    {
                        try
                        {
                            if (snapshot.Kind == "vehicle" && !_simulations.CanAuthor(entity))
                                foreach (string field in new List<string>(changed.Keys))
                                    if (RequiresSimulationAuthority(snapshot.Kind, field)) changed.Remove(field);
                            if (changed.Count != 0) SendFields(snapshot.Kind, snapshot.Uid, changed);
                        }
                        finally { release(); }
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

        private bool DeferDistantMotion(DurableEntityObservation sample, Dictionary<string, string> changes)
        {
            float distance = _plugin.Peers.NearestPlayerDistanceSquared(sample.Position);
            if (distance <= 80f * 80f) return false;
            foreach (string key in changes.Keys)
                switch (key)
                {
                    case "x": case "y": case "z":
                    case "qx": case "qy": case "qz": case "qw":
                    case "vx": case "vy": case "vz": break;
                    default: return false;
                }
            uint interval = distance > 150f * 150f ? 5u : 2u;
            return (_scanNumber + unchecked((uint)sample.Uid.GetHashCode())) % interval != 0;
        }

        private DurableEntityObservation AuthoritativeObservation(
            DurableEntityObservation observation)
        {
            if (observation == null) return null;
            bool owns = _simulations.CanAuthor(
                observation.Kind + ":" + observation.Uid);
            if (observation.Kind == "basemachine" && !owns) return null;
            if (observation.Kind == "creature" && !owns) return null;
            // Base runtime fields are driven by every client's local Unity
            // scene, not by a per-entity simulation owner. Treat the World
            // coordinator as their authority; otherwise a joining follower
            // observes the same native changes, races the host for the
            // baseruntime lease and repeatedly resynchronizes the whole World.
            if (observation.Kind == "baseruntime"
                && !_plugin.IsWorldCoordinator)
                return null;
            if (owns || observation.Kind != "vehicle")
                return observation;

            DurableEntityObservation filtered = observation.Clone();
            List<string> remove = null;
            foreach (KeyValuePair<string, string> pair in filtered.Fields)
            {
                if (!RequiresSimulationAuthority(
                        observation.Kind, pair.Key)) continue;
                if (remove == null) remove = new List<string>();
                remove.Add(pair.Key);
            }
            if (remove != null)
                for (int i = 0; i < remove.Count; i++)
                    filtered.Fields.Remove(remove[i]);
            return filtered;
        }

        private static bool RequiresSimulationAuthority(
            string kind, string field)
        {
            if (kind == "vehicle")
            {
                switch (field)
                {
                    case "health":
                    case "power":
                    case "pose_rev":
                    case "x":
                    case "y":
                    case "z":
                    case "qx":
                    case "qy":
                    case "qz":
                    case "qw":
                        return true;
                    default:
                        return false;
                }
            }
            return false;
        }

        public bool HandleNetworkMessage(NetMessage msg)
        {
            if (msg.Args == null) return false;
            if (msg.Type == "CREATURE_RESULT")
            {
                PendingCreature pending;
                string uid = msg.Arg(1);
                if (!_creatures.TryGetValue(uid, out pending) || pending.RequestId != msg.Arg(0))
                    return true;
                _creatures.Remove(uid);
                string status = msg.Arg(2);
                if ((status == "buffered" || status == "persisted" || status == "unchanged")
                    && _simulations.CanAuthor("creature:" + uid))
                    _last[pending.Sample.Key] = pending.Sample;
                else
                {
                    _last.Remove(pending.Sample.Key);
                    Plugin.Log.LogWarning("BZM-SYNC creature=" + uid + " result=" + status);
                }
                return true;
            }
            if (msg.Type == "ENTITY_FIELDS")
            {
                if (msg.Args.Length < 5) return true;
                if (msg.IntArg(0) == _plugin.NetworkPlayerId)
                {
                    if (msg.Arg(1) == "vehicle")
                        _plugin.Vehicles.Confirm(msg.Arg(2), msg.Args, 3);
                    return true;
                }
                if (_plugin.IsWorldGameplayReady
                    && IsImmediateMachineTransition(msg))
                {
                    ApplyIncoming(msg.Arg(1), msg.Arg(2), true, msg.Args, 3);
                    return true;
                }
                DeferLive(msg);
                return true;
            }
            if (msg.Type == "ENTITY_REMOVE")
            {
                if (msg.Args.Length < 3) return true;
                if (msg.IntArg(0) == _plugin.NetworkPlayerId) return true;
                DeferLive(msg);
                return true;
            }
            if (msg.Type == "WORLD_RESTORE_ENTITY")
            {
                if (msg.Args.Length < 5) return true;
                if (_plugin.IsWorldGameplayReady && !_baselineSent)
                {
                    // A post-INWORLD catch-up uses the same restore envelope
                    // as initial restore. Spread it across gameplay frames
                    // instead of stalling the first ready tick.
                    DeferLive(msg);
                    return true;
                }
                bool present = msg.Arg(4) == "1"
                    || msg.Arg(4).Equals("true", StringComparison.OrdinalIgnoreCase);
                ApplyIncoming(msg.Arg(2), msg.Arg(3), present, msg.Args, 5);
                return true;
            }
            return false;
        }

        private void DeferLive(NetMessage msg)
        {
            if (_deferredLive.Count >= DeferredLiveLimit)
            {
                _deferredOverflow = true;
                return;
            }
            _deferredLive.Enqueue(msg);
        }

        private static bool IsImmediateMachineTransition(NetMessage msg)
        {
            if (msg.Arg(1) != "basemachine") return false;
            for (int i = 3; i < msg.Args.Length; i += 2)
                if (msg.Args[i] == "recipe" || msg.Args[i] == "in_progress")
                    return true;
            return false;
        }

        private void ApplyDeferredLive(NetMessage msg)
        {
            if (msg.Type == "ENTITY_FIELDS")
                ApplyIncoming(msg.Arg(1), msg.Arg(2), true, msg.Args, 3);
            else if (msg.Type == "ENTITY_REMOVE")
                ApplyIncoming(msg.Arg(1), msg.Arg(2), false, msg.Args, 3);
            else if (msg.Type == "WORLD_RESTORE_ENTITY")
            {
                bool present = msg.Arg(4) == "1"
                    || msg.Arg(4).Equals("true", StringComparison.OrdinalIgnoreCase);
                ApplyIncoming(msg.Arg(2), msg.Arg(3), present, msg.Args, 5);
            }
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
            RememberRestoredDocking(kind, uid, fields, observation);

            bool applied = _world.Apply(kind, uid, fields, present);
            if (applied)
            {
                // Apply() already validated and copied these authoritative
                // fields. Do not rescan every loaded entity after each delta.
                _last[key] = observation.Clone();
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

        internal void CancelDockRestore(string uid)
        {
            string key = "vehicle|" + uid;
            _dockingRestores.Remove(key);
            if (_pending.TryGetValue(key, out var pending))
                foreach (string field in DockFields) pending.Fields.Remove(field);
        }

        private static readonly string[] DockFields = { "docked", "dock_bay", "dock_type" };

        private void RememberRestoredDocking(
            string kind, string uid, Dictionary<string, string> fields,
            DurableEntityObservation observation)
        {
            if (kind != "vehicle" || fields == null
                || !fields.TryGetValue("docked", out string desired))
                return;
            string key = kind + "|" + uid;
            if (desired != "1")
            {
                _dockingRestores.Remove(key);
                return;
            }
            // Never replay stale power, health or motion while finalizing a dock.
            if (!_dockingRestores.TryGetValue(key, out var restore))
                _dockingRestores[key] = restore = new DockingRestore { Deadline = -1f };
            restore.Observation = new DurableEntityObservation { Kind = kind, Uid = uid };
            foreach (string field in DockFields)
                if (observation.Fields.TryGetValue(field, out var value))
                    restore.Observation.Fields[field] = value;
        }

        private void ReassertRestoredDocking()
        {
            if (_dockingRestores.Count == 0) return;
            _dockingReassertTimer += UnityEngine.Time.unscaledDeltaTime;
            if (_dockingReassertTimer < 0.5f) return;
            _dockingReassertTimer = 0f;
            float now = UnityEngine.Time.unscaledTime;
            List<string> remove = null;
            foreach (KeyValuePair<string, DockingRestore> pair
                in _dockingRestores)
            {
                DockingRestore restore = pair.Value;
                // Native save finalization can overwrite Dockable.bay after
                // WorldOpen reports ready. Keep a bounded convergence guard
                // through the first gameplay window.
                if (restore.Deadline < 0f) restore.Deadline = now + 10f;
                DurableEntityObservation observation = restore.Observation;
                _world.Apply(
                    observation.Kind, observation.Uid,
                    observation.Fields, observation.Present);
                if (now >= restore.Deadline)
                {
                    if (remove == null) remove = new List<string>();
                    remove.Add(pair.Key);
                }
            }
            if (remove != null)
                for (int i = 0; i < remove.Count; i++)
                    _dockingRestores.Remove(remove[i]);
        }

        private void FlushPending(bool constructionOnly=false)
        {
            if (_pending.Count == 0) return;
            List<string> keys = new List<string>(_pending.Keys);
            for (int i = 0; i < keys.Count; i++)
            {
                DurableEntityObservation pending = _pending[keys[i]];
                if (constructionOnly && (pending.Kind!="vehicle" || !pending.Fields.ContainsKey("build"))) continue;
                if (!_world.Apply(pending.Kind, pending.Uid,
                    pending.Fields, pending.Present)) continue;
                _pending.Remove(keys[i]);
                _last[pending.Key] = pending.Clone();
            }
        }

        private static readonly string[] VehiclePose = { "x", "y", "z", "qx", "qy", "qz", "qw", "pose_rev" };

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
            // Position, rotation and their version form one atomic sample.
            // A component-only diff otherwise drops the unchanged version tag.
            if (current.Kind == "vehicle" && current.Fields.ContainsKey("pose_rev")
                && Array.Exists(VehiclePose, changed.ContainsKey))
                foreach (string field in VehiclePose) changed[field] = current.Fields[field];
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
            string kind, string uid, Dictionary<string, string> fields, string requestId = null)
        {
            if (fields == null || fields.Count == 0) return;
            List<string> keys = new List<string>(fields.Keys);
            keys.Sort(StringComparer.Ordinal);
            // Creature patches carry one complete sample and receive one result.
            int maxFieldsPerMessage = requestId == null ? 16 : keys.Count;
            for (int start = 0; start < keys.Count; start += maxFieldsPerMessage)
            {
                int count = Math.Min(maxFieldsPerMessage, keys.Count - start);
                string[] args = new string[2 + count * 2];
                args[0] = requestId ?? kind;
                args[1] = uid;
                int index = 2;
                for (int i = 0; i < count; i++)
                {
                    string key = keys[start + i];
                    args[index++] = key;
                    args[index++] = fields[key];
                }
                _plugin.SendWorldState(requestId == null ? "ENTITY_FIELDS" : "CREATURE_PATCH", args);
            }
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
                _plugin.Presence.ReportEntityCells(pair.Value);
                _plugin.Presence.ReportLoadedEntities(pair.Key, pair.Value);
                _simulations.ObserveLoaded(pair.Key, pair.Value);
            }
        }

        private static string B64(byte[] bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=')
                .Replace('+', '-').Replace('/', '_');
        }

        private sealed class DockingRestore
        {
            public DurableEntityObservation Observation;
            public float Deadline;
        }
    }
}
