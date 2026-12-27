using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Serializes World mutations behind short server leases. A mutation is not
    /// sent until the server grants its entity lease; denial triggers a fresh
    /// materialized restore instead of trying to undo an already-sent action.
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
        private readonly Dictionary<string, Request> _requests =
            new Dictionary<string, Request>(StringComparer.Ordinal);
#if BZM_E2E
        private readonly Dictionary<string, HeldLease> _held =
            new Dictionary<string, HeldLease>(StringComparer.Ordinal);
#endif
        private long _sequence;
        private bool _paused;
#if BZM_E2E
        private int _deniedCount;
#endif

#if BZM_E2E
        public int DeniedCount { get { return _deniedCount; } }
        public int HeldCount { get { return _held.Count; } }
#endif
        public bool HasPendingMutations
        {
            get { return _queues.Count > 0 || _requests.Count > 0 || _inFlight.Count > 0; }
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
            if (!_plugin.IsWorldRestoreReady)
            {
                _paused = true;
                return;
            }
            StartNext(entity);
        }

        public void Update()
        {
#if BZM_E2E
            ReleaseExpiredHolds();
#endif
            if (_plugin.IsPersistentWorldSession && _paused
                && _plugin.IsWorldRestoreReady)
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
            Plugin.Log.LogWarning("BZM-LEASE 超时，重新同步世界: " + entity);
            _plugin.RequestMaterializedWorldResync();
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
                _plugin.SendWorldState(Release, msg.Arg(1));
                return true;
            }
            _requests.Remove(msg.Arg(0));
            string entity = msg.Arg(1);
            if (!string.Equals(entity, request.Mutation.Entity, StringComparison.Ordinal))
            {
                ResetSession();
                _plugin.RequestMaterializedWorldResync();
                return true;
            }

            _inFlight.Remove(entity);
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
                    if (released) return;
                    released = true;
                    // Mutation and release are sent in order on the reliable
                    // lane. A delayed Core outbound queue invokes this only
                    // after the mutation actually reached the network sink.
                    _plugin.SendWorldState(Release, entity);
                    StartNext(entity);
                };
                request.Mutation.Send(release);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-LEASE mutation 执行失败: " + e.Message);
                ResetSession();
                _plugin.RequestMaterializedWorldResync();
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
                _plugin.RequestMaterializedWorldResync();
                return;
            }

            Request request;
            if (!_requests.TryGetValue(requestId, out request)) return;
            string entity = request.Mutation.Entity;
            _requests.Remove(requestId);
            _inFlight.Remove(entity);
            Queue<Mutation> discarded;
            if (_queues.TryGetValue(entity, out discarded))
            {
                // Local Unity has already applied every queued action. One
                // materialized restore rolls all of them back coherently.
                _queues.Remove(entity);
            }
            Plugin.Log.LogWarning("BZM-LEASE 被拒绝: " + entity
                + " code=" + msg.Arg(2) + " → 重新同步");
            _plugin.RequestMaterializedWorldResync();
        }

        private void StartNext(string entity)
        {
            if (_inFlight.Contains(entity) || !_plugin.IsWorldRestoreReady) return;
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
