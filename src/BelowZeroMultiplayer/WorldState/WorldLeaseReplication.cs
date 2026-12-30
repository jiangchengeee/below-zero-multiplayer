using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Serializes World mutations behind short server leases. A mutation is not
    /// sent until the server grants its entity lease; conflicts use a scoped
    /// restore when the server can reconstruct the affected entity.
    /// </summary>
    internal sealed class WorldLeaseReplication
    {
        private const string Acquire = "LEASE_ACQUIRE";
        private const string Release = "LEASE_RELEASE";
        private const string Granted = "LEASE_GRANTED";
        private const string Denied = "LEASE_DENIED";
        private const string Transient = "transient";
        // World restoration and KCP catch-up can keep Unity below 10 FPS for
        // several seconds. A 3 second lease can expire after LEASE_GRANTED
        // but before the queued entity mutation reaches the server, producing
        // false "not_owned" responses and whole-world resync storms. Server
        // disconnect cleanup releases transient leases; 15 seconds only
        // bounds a live but wedged writer.
        private const int LeaseTtlMs = 15000;
        private const double RequestTimeout = 10.0;

        private sealed class Mutation
        {
            public string Entity;
            public Action<Action> Send;
        }

        private sealed class Request
        {
            public Mutation Mutation;
            public double Deadline;
        }

#if BZM_E2E
        private sealed class HeldLease
        {
            public Action Release;
            public double ReleaseAt;
        }
#endif

        private readonly Plugin _plugin;
        private readonly Dictionary<string, Queue<Mutation>> _queues =
            new Dictionary<string, Queue<Mutation>>(StringComparer.Ordinal);
        private readonly HashSet<string> _inFlight =
            new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _repairing =
            new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, Request> _requests =
            new Dictionary<string, Request>(StringComparer.Ordinal);
#if BZM_E2E
        private readonly Dictionary<string, HeldLease> _held =
            new Dictionary<string, HeldLease>(StringComparer.Ordinal);
#endif
        private long _sequence;
        private long _generation;
        private bool _paused;
#if BZM_E2E
        private int _deniedCount;
#endif

#if BZM_E2E
        public int DeniedCount { get { return _deniedCount; } }
        public int HeldCount { get { return _held.Count; } }
#endif
        private bool CanDispatch => _plugin.IsWorldRestoreReady && _plugin.CanSendWorldState;

        public bool HasPendingMutations
        {
            get { return _repairing.Count > 0 || _queues.Count > 0 || _requests.Count > 0 || _inFlight.Count > 0; }
        }

        public WorldLeaseReplication(Plugin plugin)
        {
            _plugin = plugin;
        }

        public void QueueMutation(string entity, Action<Action> send)
        {
            if (send == null || string.IsNullOrEmpty(entity)) return;
            if (!_plugin.IsPersistentWorldSession)
            {
                // Legacy rooms have no durable conflict domain.
                send(delegate { });
                return;
            }

            Queue<Mutation> queue;
            if (!_queues.TryGetValue(entity, out queue))
            {
                queue = new Queue<Mutation>();
                _queues[entity] = queue;
            }
            queue.Enqueue(new Mutation { Entity = entity, Send = send });
            StartNext(entity);
        }

        public void Update()
        {
#if BZM_E2E
            ReleaseExpiredHolds();
#endif
            if (_plugin.IsPersistentWorldSession && _paused && CanDispatch)
            {
                _paused = false;
                List<string> entities = new List<string>(_queues.Keys);
                for (int i = 0; i < entities.Count; i++) StartNext(entities[i]);
            }

            if (_requests.Count == 0) return;
            string expired = null;
            foreach (KeyValuePair<string, Request> pair in _requests)
            {
                if (pair.Value.Deadline > Time.unscaledTime) continue;
                expired = pair.Key;
                break;
            }
            if (expired == null) return;

            Request request = _requests[expired];
            string entity = request.Mutation.Entity;
            // Cancel only the timed-out entity. Clearing every in-flight
            // lease here discarded unrelated topology/container mutations and
            // left their owning subsystems permanently marked pending.
            _requests.Remove(expired);
            _inFlight.Remove(entity);
            _queues.Remove(entity);
            _plugin.SendWorldState(Release, entity, expired);
            Plugin.Log.LogWarning("BZM-LEASE 超时: " + entity);
            if (BeginRepair(entity)) return;
            _plugin.RequestMaterializedWorldResync("lease_timeout entity=" + entity + " req=" + expired);
        }

        public bool HandleNetworkMessage(NetMessage msg)
        {
            if (msg.Type == Granted) return OnGranted(msg);
            if (msg.Type == Denied)
            {
                OnDenied(msg);
                return true;
            }
            return false;
        }

        public void ResetSession()
        {
            _generation++;
            _repairing.Clear();
            _queues.Clear();
            _inFlight.Clear();
            _requests.Clear();
#if BZM_E2E
            _held.Clear();
#endif
            _paused = false;
        }

#if BZM_E2E
        public void HoldForTest(string entity, int holdMs)
        {
            if (!_plugin.IsPersistentWorldSession || string.IsNullOrEmpty(entity)) return;
            QueueMutation(entity, delegate(Action release)
            {
                Plugin.Log.LogInfo("BZM-LEASE test hold granted: " + entity);
                _held[entity] = new HeldLease
                {
                    Release = release,
                    ReleaseAt = Time.unscaledTime + Math.Max(0.1, holdMs / 1000.0),
                };
            });
        }
#endif

        private bool OnGranted(NetMessage msg)
        {
            Request request;
            if (!_requests.TryGetValue(msg.Arg(0), out request))
            {
                // A late grant after timeout must not hold the server lease
                // for the full TTL and block another client from writing.
                _plugin.SendWorldState(Release, msg.Arg(1), msg.Arg(0));
                return true;
            }
            _requests.Remove(msg.Arg(0));
            string entity = msg.Arg(1);
            if (!string.Equals(entity, request.Mutation.Entity, StringComparison.Ordinal))
            {
                ResetSession();
                _plugin.RequestMaterializedWorldResync("grant_mismatch req=" + msg.Arg(0));
                return true;
            }

            // A loading screen can appear while the grant is in transit.
            // Core would drop the send and never invoke its completion.
            if (!CanDispatch)
            {
                _plugin.SendWorldState(Release, entity, msg.Arg(0));
                _inFlight.Remove(entity);
                _paused = true;
                return true;
            }
            long generation = _generation;
            Queue<Mutation> queue;
            if (_queues.TryGetValue(entity, out queue) && queue.Count > 0
                && ReferenceEquals(queue.Peek(), request.Mutation))
            {
                queue.Dequeue();
                if (queue.Count == 0) _queues.Remove(entity);
            }

            try
            {
                bool released = false;
                Action release = delegate
                {
                    if (released || generation != _generation) return;
                    released = true;
                    // Mutation and release are sent in order on the reliable
                    // lane. A delayed Core outbound queue invokes this only
                    // after the mutation actually reached the network sink.
                    _plugin.SendWorldState(Release, entity, msg.Arg(0));
                    _inFlight.Remove(entity);
                    StartNext(entity);
                };
                request.Mutation.Send(release);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-LEASE mutation 执行失败: " + e.Message);
                _plugin.SendWorldState(Release, entity, msg.Arg(0));
                ResetSession();
                _plugin.RequestMaterializedWorldResync("mutation_exception entity=" + entity);
                return true;
            }
            return true;
        }

        private void OnDenied(NetMessage msg)
        {
#if BZM_E2E
            _deniedCount++;
#endif
            string requestId = msg.Arg(0);
            if (requestId == "mutation")
            {
                Plugin.Log.LogWarning("BZM-LEASE mutation 被拒绝: " + msg.Arg(1)
                    + " code=" + msg.Arg(2) + " → 重新同步");
                if (BeginRepair(msg.Arg(1))) return;
                _plugin.RequestMaterializedWorldResync("mutation_denied entity=" + msg.Arg(1) + " code=" + msg.Arg(2));
                return;
            }

            Request request;
            if (!_requests.TryGetValue(requestId, out request)) return;
            string entity = request.Mutation.Entity;
            _requests.Remove(requestId);
            _inFlight.Remove(entity);
            _queues.Remove(entity);
            Plugin.Log.LogWarning("BZM-LEASE 被拒绝: " + entity
                + " code=" + msg.Arg(2) + " → 重新同步");
            if (BeginRepair(entity)) return;
            _plugin.RequestMaterializedWorldResync("lease_denied entity=" + entity + " req=" + requestId + " code=" + msg.Arg(2));
        }

        private bool BeginRepair(string entity)
        {
            if (_repairing.Contains(entity)) return true;
            // Requesting a repair may synchronously start a full recovery,
            // which resets this session and clears all pending UID guards.
            _repairing.Add(entity);
            if (_plugin.RequestEntityRepair(entity)) return true;
            _repairing.Remove(entity);
            return false;
        }

        public void FinishRepair(string entity)
        {
            if (!_repairing.Remove(entity)) return;
            _plugin.RecordEntityRepair(entity);
            StartNext(entity);
        }

        private void StartNext(string entity)
        {
            if (_repairing.Contains(entity) || _inFlight.Contains(entity)) return;
            if (!CanDispatch)
            {
                _paused = true;
                return;
            }
            Queue<Mutation> queue;
            if (!_queues.TryGetValue(entity, out queue) || queue.Count == 0)
            {
                _queues.Remove(entity);
                return;
            }
            Mutation mutation = queue.Peek();
            string requestId = Plugin.Clock.ElapsedMilliseconds
                .ToString(CultureInfo.InvariantCulture)
                + "-" + (++_sequence).ToString(CultureInfo.InvariantCulture);
            _inFlight.Add(entity);
            _requests[requestId] = new Request
            {
                Mutation = mutation,
                Deadline = Time.unscaledTime + RequestTimeout,
            };
            _plugin.SendWorldState(Acquire, requestId, entity, Transient,
                LeaseTtlMs.ToString(CultureInfo.InvariantCulture));
        }

#if BZM_E2E
        private void ReleaseExpiredHolds()
        {
            if (_held.Count == 0) return;
            List<string> due = null;
            foreach (KeyValuePair<string, HeldLease> pair in _held)
            {
                if (pair.Value.ReleaseAt > Time.unscaledTime) continue;
                if (due == null) due = new List<string>();
                due.Add(pair.Key);
            }
            if (due == null) return;
            for (int i = 0; i < due.Count; i++)
            {
                string entity = due[i];
                HeldLease held = _held[entity];
                _held.Remove(entity);
                Plugin.Log.LogInfo("BZM-LEASE test hold release: " + entity);
                held.Release();
            }
        }
#endif
    }
}
