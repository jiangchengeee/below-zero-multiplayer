using System;
using System.Collections.Generic;
using System.Globalization;
using BelowZeroMultiplayer.WorldState.Patches;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
#if BZM_E2E
    internal sealed class SimulationOwnershipSnapshot
    {
        public string Entity;
        public int PlayerId;
        public string Identity;
        public string Kind;
        public ulong Epoch;
        public double AgeSeconds;
        public bool Local;
    }
#endif

    /// <summary>
    /// Short-lived simulation authority for creatures and undocked vehicles.
    /// This is deliberately independent from WorldLeaseReplication: a world
    /// lease serializes one edit, while simulation authority elects the one
    /// client allowed to run native AI and publish its repeated outcomes.
    /// </summary>
    internal sealed class SimulationOwnershipReplication
    {
        private const string Acquire = "SIM_ACQUIRE";
        private const string Renew = "SIM_RENEW";
        private const string Release = "SIM_RELEASE";
        private const string Granted = "SIM_GRANTED";
        private const string Denied = "SIM_DENIED";
        private const string Changed = "SIM_CHANGED";
        private const int LeaseTtlMs = 12000;
        private const double RenewEverySeconds = 3.0;
        private const double OwnerFreshSeconds = 15.0;
        private const double RetrySeconds = 2.0;

        private sealed class Request
        {
            public string Entity;
            public bool IsRenewal;
            public bool Exclusive;
        }

        private sealed class Owner
        {
            public int PlayerId;
            public string Identity = "";
            public string Kind = "";
            public ulong Epoch;
            public double ObservedAt;
        }

        private readonly Plugin _plugin;
        private readonly Dictionary<string, Request> _requests =
            new Dictionary<string, Request>(StringComparer.Ordinal);
        private readonly Dictionary<string, Owner> _owners =
            new Dictionary<string, Owner>(StringComparer.Ordinal);
        private readonly HashSet<string> _pendingEntities =
            new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, double> _retryAfter =
            new Dictionary<string, double>(StringComparer.Ordinal);
        private readonly Dictionary<string, double> _yieldedUntil =
            new Dictionary<string, double>(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _loaded =
            new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        private long _sequence;
        private float _updateTimer;

        public SimulationOwnershipReplication(Plugin plugin)
        {
            _plugin = plugin;
        }

        public void ObserveLoaded(
            string kind, IList<WorldEntityPosition> positions)
        {
            if (kind != "creature" && kind != "vehicle"
                && kind != "basemachine") return;
            HashSet<string> active = new HashSet<string>(StringComparer.Ordinal);
            if (positions != null)
            {
                for (int i = 0; i < positions.Count; i++)
                {
                    WorldEntityPosition sample = positions[i];
                    if (sample != null && sample.ActiveInHierarchy
                        && !string.IsNullOrEmpty(sample.Uid))
                        active.Add(kind + ":" + sample.Uid);
                }
            }

            HashSet<string> previous;
            if (_loaded.TryGetValue(kind, out previous))
            {
                if (previous.SetEquals(active)) return;
                List<string> removed = new List<string>();
                foreach (string entity in previous)
                    if (!active.Contains(entity)) removed.Add(entity);
                for (int i = 0; i < removed.Count; i++)
                    ReleaseIfOwned(removed[i]);
            }
            _loaded[kind] = active;
            Reconcile();
        }

        public void Update()
        {
            if (!_plugin.IsPersistentWorldSession || !_plugin.IsWorldRestoreReady)
                return;
            _updateTimer += Time.unscaledDeltaTime;
            if (_updateTimer < 0.5f) return;
            _updateTimer = 0f;
            RefreshExpiredOwners();
            TickRenewals();
            Reconcile();
        }

        public void OnPeerEnteredWorld(int peerPlayerId)
        {
            if (!_plugin.IsPersistentWorldSession || !_plugin.IsWorldCoordinator
                || peerPlayerId <= 0 || peerPlayerId == _plugin.NetworkPlayerId)
                return;
            List<string> creatures = new List<string>();
            foreach (KeyValuePair<string, Owner> pair in _owners)
                if (pair.Value.PlayerId == _plugin.NetworkPlayerId
                    && pair.Key.StartsWith("creature:", StringComparison.Ordinal))
                    creatures.Add(pair.Key);
            creatures.Sort(StringComparer.Ordinal);
            if (creatures.Count == 0) return;
            int yieldCount = Math.Max(1, creatures.Count / 3);
            double until = Time.unscaledTime + OwnerFreshSeconds;
            for (int i = 0; i < yieldCount; i++)
            {
                string entity = creatures[creatures.Count - 1 - i];
                _yieldedUntil[entity] = until;
                ReleaseIfOwned(entity);
            }
        }

        public bool CanAuthor(string entity)
        {
            if (string.IsNullOrEmpty(entity)) return true;
            if (!_plugin.IsPersistentWorldSession) return true;
            if (!_plugin.IsWorldRestoreReady) return false;
            if (HasFreshLocalOwner(entity)) return true;
            if (!_plugin.IsWorldCoordinator) return false;

            // Compatibility for rolling upgrades and the gap before the first
            // SIM_CHANGED: the coordinator may exercise the legacy fallback
            // only while no live remote owner is known.
            Owner owner;
            return !_owners.TryGetValue(entity, out owner)
                || !IsFresh(owner) || owner.PlayerId == 0;
        }

        public bool HandleNetworkMessage(NetMessage msg)
        {
            if (msg.Type == Granted) return OnGranted(msg);
            if (msg.Type == Denied) return OnDenied(msg);
            if (msg.Type == Changed) return OnChanged(msg);
            return false;
        }

        public void ClaimExclusive(string entity)
        {
            if (!_plugin.IsPersistentWorldSession || string.IsNullOrEmpty(entity))
                return;
            if (HasFreshLocalOwner(entity)) return;
            List<string> cancel = new List<string>();
            foreach (KeyValuePair<string, Request> pair in _requests)
                if (pair.Value.Entity == entity) cancel.Add(pair.Key);
            for (int i = 0; i < cancel.Count; i++)
                _requests.Remove(cancel[i]);
            _pendingEntities.Remove(entity);
            _retryAfter.Remove(entity);
            string requestId = NextRequestId();
            _requests[requestId] = new Request
            {
                Entity = entity,
                Exclusive = true,
            };
            _pendingEntities.Add(entity);
            _plugin.SendWorldState(Acquire, requestId, entity,
                "exclusive", LeaseTtlMs.ToString(CultureInfo.InvariantCulture));
        }

        public bool CanRunLocalMachineCraft(string entity)
        {
            if (!_plugin.IsPersistentWorldSession) return true;
            if (HasFreshLocalOwner(entity)) return true;
            foreach (Request request in _requests.Values)
                if (request.Exclusive && request.Entity == entity) return true;
            return false;
        }

#if BZM_E2E
        internal bool IsLocalOwnerForTest(string entity)
        {
            return HasFreshLocalOwner(entity);
        }

        public List<SimulationOwnershipSnapshot> CaptureDebug()
        {
            List<SimulationOwnershipSnapshot> result =
                new List<SimulationOwnershipSnapshot>(_owners.Count);
            foreach (KeyValuePair<string, Owner> pair in _owners)
            {
                Owner owner = pair.Value;
                if (owner == null || owner.PlayerId == 0) continue;
                result.Add(new SimulationOwnershipSnapshot
                {
                    Entity = pair.Key,
                    PlayerId = owner.PlayerId,
                    Identity = owner.Identity,
                    Kind = owner.Kind,
                    Epoch = owner.Epoch,
                    AgeSeconds = Math.Max(0.0, Time.unscaledTime - owner.ObservedAt),
                    Local = owner.PlayerId == _plugin.NetworkPlayerId
                        && IsFresh(owner),
                });
            }
            result.Sort(delegate(
                SimulationOwnershipSnapshot a, SimulationOwnershipSnapshot b)
            {
                return string.CompareOrdinal(a.Entity, b.Entity);
            });
            return result;
        }

        internal void ClaimAllLoadedMachinesForTest()
        {
            HashSet<string> machines;
            if (!_loaded.TryGetValue("basemachine", out machines)) return;
            List<string> entities = new List<string>(machines);
            entities.Sort(StringComparer.Ordinal);
            for (int i = 0; i < entities.Count; i++)
                ClaimExclusive(entities[i]);
        }

        internal void ReleaseAndYieldMachineOwnersForTest(double seconds)
        {
            List<string> owned = new List<string>();
            foreach (KeyValuePair<string, Owner> pair in _owners)
                if (pair.Key.StartsWith(
                        "basemachine:", StringComparison.Ordinal)
                    && pair.Value != null
                    && pair.Value.PlayerId == _plugin.NetworkPlayerId)
                    owned.Add(pair.Key);
            double until = Time.unscaledTime + Math.Max(1.0, seconds);
            for (int i = 0; i < owned.Count; i++)
            {
                _yieldedUntil[owned[i]] = until;
                ReleaseIfOwned(owned[i]);
            }
        }

        internal int LocalMachineOwnerCountForTest()
        {
            int count = 0;
            foreach (KeyValuePair<string, Owner> pair in _owners)
                if (pair.Key.StartsWith(
                        "basemachine:", StringComparison.Ordinal)
                    && pair.Value != null
                    && pair.Value.PlayerId == _plugin.NetworkPlayerId
                    && IsFresh(pair.Value))
                    count++;
            return count;
        }

        internal bool ReleaseAndYieldCreatureForTest(
            string uid, double seconds)
        {
            string entity = "creature:" + uid;
            if (string.IsNullOrEmpty(uid) || !HasFreshLocalOwner(entity))
                return false;
            _yieldedUntil[entity] =
                Time.unscaledTime + Math.Max(1.0, seconds);
            ReleaseIfOwned(entity);
            return true;
        }
#endif

        public void ResetSession()
        {
            _requests.Clear();
            _owners.Clear();
            _pendingEntities.Clear();
            _retryAfter.Clear();
            _yieldedUntil.Clear();
            _loaded.Clear();
            _sequence = 0;
            _updateTimer = 0f;
        }

        private void Reconcile()
        {
            if (!_plugin.IsPersistentWorldSession || !_plugin.IsWorldRestoreReady)
                return;
            double now = Time.unscaledTime;
            foreach (HashSet<string> set in _loaded.Values)
            {
                foreach (string entity in set)
                {
                    if (HasFreshLocalOwner(entity)) continue;
                    Owner owner;
                    if (_owners.TryGetValue(entity, out owner)
                        && owner.PlayerId != 0 && IsFresh(owner)) continue;
                    if (_pendingEntities.Contains(entity)) continue;
                    double yieldedUntil;
                    if (_plugin.IsWorldCoordinator
                        && _yieldedUntil.TryGetValue(entity, out yieldedUntil)
                        && yieldedUntil > now) continue;
                    double retry;
                    if (_retryAfter.TryGetValue(entity, out retry) && retry > now)
                        continue;
                    SendAcquire(entity);
                }
            }
        }

        private void TickRenewals()
        {
            double now = Time.unscaledTime;
            List<string> entities = new List<string>(_owners.Keys);
            for (int i = 0; i < entities.Count; i++)
            {
                string entity = entities[i];
                Owner owner = _owners[entity];
                if (owner.PlayerId != _plugin.NetworkPlayerId
                    || !IsFresh(owner) || !IsLoaded(entity)
                    || _pendingEntities.Contains(entity)
                    || now - owner.ObservedAt < RenewEverySeconds)
                    continue;
                SendRenew(entity);
            }
        }

        private void RefreshExpiredOwners()
        {
            List<string> expired = new List<string>();
            foreach (KeyValuePair<string, Owner> pair in _owners)
            {
                if (pair.Value.PlayerId != 0 && !IsFresh(pair.Value))
                    expired.Add(pair.Key);
            }
            for (int i = 0; i < expired.Count; i++)
            {
                _owners.Remove(expired[i]);
                _retryAfter[expired[i]] = Time.unscaledTime + 0.25;
            }
        }

        private void SendAcquire(string entity)
        {
            string requestId = NextRequestId();
            _requests[requestId] = new Request { Entity = entity };
            _pendingEntities.Add(entity);
            _plugin.SendWorldState(Acquire, requestId, entity,
                "transient", LeaseTtlMs.ToString(CultureInfo.InvariantCulture));
        }

        private void SendRenew(string entity)
        {
            string requestId = NextRequestId();
            _requests[requestId] = new Request { Entity = entity, IsRenewal = true };
            _pendingEntities.Add(entity);
            _plugin.SendWorldState(Renew, requestId, entity,
                LeaseTtlMs.ToString(CultureInfo.InvariantCulture));
        }

        private bool OnGranted(NetMessage msg)
        {
            if (msg.Args.Length < 4) return true;
            Request request;
            if (!_requests.TryGetValue(msg.Arg(0), out request)) return true;
            _requests.Remove(msg.Arg(0));
            _pendingEntities.Remove(request.Entity);
            if (!string.Equals(request.Entity, msg.Arg(1), StringComparison.Ordinal))
            {
                _retryAfter[request.Entity] = Time.unscaledTime + RetrySeconds;
                return true;
            }
            ulong epoch;
            if (!ulong.TryParse(msg.Arg(3), NumberStyles.None,
                CultureInfo.InvariantCulture, out epoch))
            {
                _retryAfter[request.Entity] = Time.unscaledTime + RetrySeconds;
                return true;
            }
            Owner owner;
            if (!_owners.TryGetValue(request.Entity, out owner))
                owner = new Owner();
            owner.PlayerId = _plugin.NetworkPlayerId;
            owner.Epoch = epoch;
            owner.ObservedAt = Time.unscaledTime;
            _owners[request.Entity] = owner;
            _retryAfter.Remove(request.Entity);
            if (!IsLoaded(request.Entity)) ReleaseIfOwned(request.Entity);
            if (request.Entity.StartsWith(
                    "basemachine:", StringComparison.Ordinal))
                BaseMachineActivity.MarkOwnerReleased(request.Entity);
            return true;
        }

        private bool OnDenied(NetMessage msg)
        {
            if (msg.Args.Length < 3) return true;
            Request request;
            if (!_requests.TryGetValue(msg.Arg(0), out request)) return true;
            _requests.Remove(msg.Arg(0));
            _pendingEntities.Remove(request.Entity);
            if (request.IsRenewal) _owners.Remove(request.Entity);
            _retryAfter[request.Entity] = Time.unscaledTime + RetrySeconds;
            return true;
        }

        private bool OnChanged(NetMessage msg)
        {
            if (msg.Args.Length < 5) return true;
            string entity = msg.Arg(0);
            int playerId;
            ulong epoch;
            if (!int.TryParse(msg.Arg(1), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out playerId)
                || !ulong.TryParse(msg.Arg(4), NumberStyles.None,
                    CultureInfo.InvariantCulture, out epoch))
                return true;
            Owner owner = new Owner
            {
                PlayerId = playerId,
                Identity = msg.Arg(2),
                Kind = msg.Arg(3),
                Epoch = epoch,
                ObservedAt = Time.unscaledTime,
            };
            _owners[entity] = owner;
            if (playerId == 0)
            {
                if (entity.StartsWith(
                        "basemachine:", StringComparison.Ordinal))
                    BaseMachineActivity.MarkOwnerReleased(entity);
                _retryAfter[entity] = Time.unscaledTime + 0.25;
            }
            else if (playerId == _plugin.NetworkPlayerId)
            {
                _retryAfter.Remove(entity);
                if (!IsLoaded(entity)) ReleaseIfOwned(entity);
            }
            else if (entity.StartsWith(
                    "basemachine:", StringComparison.Ordinal))
            {
                BaseMachineActivity.MarkRemoteOwner(entity);
            }
            return true;
        }

        private void ReleaseIfOwned(string entity)
        {
            if (!HasFreshLocalOwner(entity)) return;
            _owners.Remove(entity);
            _plugin.SendWorldState(Release, entity);
            _retryAfter.Remove(entity);
        }

        private bool HasFreshLocalOwner(string entity)
        {
            Owner owner;
            return _owners.TryGetValue(entity, out owner)
                && owner.PlayerId == _plugin.NetworkPlayerId && IsFresh(owner);
        }

        private bool IsLoaded(string entity)
        {
            HashSet<string> creatures;
            if (entity.StartsWith("creature:", StringComparison.Ordinal)
                && _loaded.TryGetValue("creature", out creatures))
                return creatures.Contains(entity);
            HashSet<string> vehicles;
            if (entity.StartsWith("vehicle:", StringComparison.Ordinal))
                return _loaded.TryGetValue("vehicle", out vehicles)
                    && vehicles.Contains(entity);
            HashSet<string> machines;
            return entity.StartsWith("basemachine:", StringComparison.Ordinal)
                && _loaded.TryGetValue("basemachine", out machines)
                && machines.Contains(entity);
        }

        private static bool IsFresh(Owner owner)
        {
            return owner != null && owner.PlayerId != 0
                && Time.unscaledTime - owner.ObservedAt <= OwnerFreshSeconds;
        }

        private string NextRequestId()
        {
            _sequence++;
            return "sim-" + _plugin.NetworkPlayerId.ToString(
                CultureInfo.InvariantCulture) + "-"
                + _sequence.ToString(CultureInfo.InvariantCulture);
        }
    }
}
