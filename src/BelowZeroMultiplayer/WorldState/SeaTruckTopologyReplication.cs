using System;
using System.Collections.Generic;
using System.Globalization;
using BelowZeroMultiplayer.WorldSync.Core;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Replicates SeaTruck attach/detach as validated deltas behind one
    /// dedicated topology lease. Local native changes are proposed
    /// optimistically; authoritative server state corrects conflicts and a
    /// failed Unity apply is rolled back before requesting a fresh restore.
    /// </summary>
    internal sealed class SeaTruckTopologyReplication
    {
        private const string Entity = "seatrucktopology:world";
        private readonly Plugin _plugin;
        private readonly WorldLeaseReplication _leases;
        private readonly UnitySeaTruckTopology _world;
        private SeaTruckTopologyState _authoritative = new SeaTruckTopologyState();
        private SeaTruckTopologyState _previousLocal = new SeaTruckTopologyState();
        private SeaTruckTopologyState _desired;
        private SeaTruckTopologyState _pendingLocal;
        private bool _hasAuthoritative;
        private bool _restoreComplete;
        private bool _pending;
        private bool _hasPendingLocal;
        private bool _waitingForCoordinatorLogged;
        private ulong _generation;
        private float _timer;

        public SeaTruckTopologyReplication(
            Plugin plugin, WorldLeaseReplication leases)
        {
            _plugin = plugin;
            _leases = leases;
            _world = new UnitySeaTruckTopology();
        }

#if BZM_E2E
        internal ulong GenerationForTest { get { return _generation; } }
        internal int GroupCountForTest
        {
            get
            {
                HashSet<string> groups = new HashSet<string>(StringComparer.Ordinal);
                foreach (SeaTruckTopologyNode node in _authoritative.Nodes.Values)
                    groups.Add(node.Group);
                return groups.Count;
            }
        }

        internal string CaptureSnapshotForTest()
        {
            if (!_hasAuthoritative) return "";
            string error;
            return SeaTruckTopology.EncodeSnapshot(_authoritative, out error);
        }

        internal int RollbackSuccessCountForTest
        {
            get { return _world.RollbackSuccessCount; }
        }

        internal void InjectApplyFailureForTest()
        {
            _world.FailNextApplyForTest = true;
        }
#endif

        public void ResetSession()
        {
            _authoritative = new SeaTruckTopologyState();
            _previousLocal = new SeaTruckTopologyState();
            _desired = null;
            _pendingLocal = null;
            _hasAuthoritative = false;
            _restoreComplete = false;
            _pending = false;
            _hasPendingLocal = false;
            _waitingForCoordinatorLogged = false;
            _generation = 0;
            _timer = 0f;
        }

        public void OnRestoreComplete()
        {
            // MarkWorldRestoreComplete resets the shared lease queues. Any
            // topology proposal in flight before this restore is no longer
            // tracked, so clear its pending latch and publish from fresh
            // materialized state on the next tick.
            _pending = false;
            _pendingLocal = null;
            _hasPendingLocal = false;
            _restoreComplete = true;
            _timer = 0f;
        }

        public void OnNativeTopologyChanged()
        {
            if (!_plugin.IsPersistentWorldSession || !_plugin.IsWorldGameplayReady
                || !_restoreComplete || _world.IsApplying)
                return;
            SeaTruckTopologyState local;
            bool hasAny;
            string error;
            if (!_world.Capture(out local, out hasAny, out error) || !hasAny)
                return;
            _pendingLocal = local;
            _hasPendingLocal = true;
            _timer = 1f;
        }

        public void Update()
        {
            if (!_plugin.IsPersistentWorldSession || !_plugin.IsWorldRestoreReady || WaitScreen.IsWaiting
                || !_restoreComplete || _world.IsApplying)
                return;
            _timer += Time.unscaledDeltaTime;
            if (_timer < 0.5f) return;
            _timer = 0f;

            if (_desired != null)
            {
                bool applied;
                string error;
                if (!_world.Apply(_desired, out applied, out error))
                {
                    Plugin.Log.LogWarning("BZM-SEATRUCK 应用权威拓扑失败: " + error);
                    RequestResync();
                    return;
                }
                _desired = null;
            }

            if (_pending) return;

            if (_hasPendingLocal && _plugin.IsWorldGameplayReady)
            {
                SeaTruckTopologyState intent = _pendingLocal;
                _pendingLocal = null;
                _hasPendingLocal = false;
                ProposeLocal(intent);
                return;
            }

            SeaTruckTopologyState local;
            bool hasAny;
            string captureError;
            if (!_world.Capture(out local, out hasAny, out captureError))
            {
                Plugin.Log.LogWarning("BZM-SEATRUCK 本地拓扑捕获失败: " + captureError);
                return;
            }
            if (!hasAny)
            {
                _previousLocal = new SeaTruckTopologyState();
                return;
            }

            if (!_hasAuthoritative)
            {
                if (!_plugin.IsWorldGameplayReady) return;
                // The first topology snapshot is the durable baseline, so
                // only the current coordinator may publish it. A follower
                // merely downloaded the same base save and must wait for the
                // coordinator's ENTITY_FIELDS snapshot. Letting followers
                // propose here caused lease denial/timeout resync storms on
                // KCP while the host was still the only topology authority.
                if (_plugin.IsWorldCoordinator)
                {
                    ProposeLocal(local);
                }
                else
                {
                    if (!_waitingForCoordinatorLogged)
                    {
                        _waitingForCoordinatorLogged = true;
                        Plugin.Log.LogInfo(
                            "BZM-SEATRUCK 等待房主发布初始拓扑");
                    }
                    _previousLocal = new SeaTruckTopologyState();
                }
                return;
            }

            SeaTruckTopologyState correction = LoadedCorrections(
                _authoritative, local);
            if (correction.Nodes.Count > 0)
            {
                bool applied;
                string error;
                if (!_world.Apply(correction, out applied, out error))
                {
                    Plugin.Log.LogWarning(
                        "BZM-SEATRUCK 纠正本地拓扑失败: " + error);
                    RequestResync();
                }
            }
        }

        private void ProposeLocal(SeaTruckTopologyState local)
        {
            SeaTruckTopologyDelta delta;
            string error;
            if (!SeaTruckTopology.TryBuildDelta(
                _hasAuthoritative ? _authoritative : new SeaTruckTopologyState(),
                _previousLocal, local, out delta, out error))
            {
                Plugin.Log.LogWarning("BZM-SEATRUCK 计算拓扑差量失败: " + error);
                return;
            }
            _previousLocal = local.Clone();
            if (delta.IsEmpty) return;
            string encoded = SeaTruckTopology.EncodeDelta(delta, out error);
            if (string.IsNullOrEmpty(encoded))
            {
                Plugin.Log.LogWarning("BZM-SEATRUCK 编码拓扑差量失败: " + error);
                return;
            }
            _pending = true;
            _leases.QueueMutation(Entity, delegate(Action release)
            {
                _plugin.SendWorldState("ENTITY_FIELDS",
                    "seatrucktopology", "world", "delta", encoded);
                release();
            });
        }

        public bool HandleNetworkMessage(NetMessage msg)
        {
            if (msg.Args == null) return false;
            if (msg.Type == "ENTITY_FIELDS")
            {
                if (msg.Args.Length < 7 || msg.Arg(1) != "seatrucktopology"
                    || msg.Arg(2) != "world")
                    return false;
                return ApplyAuthoritativeFields(msg.Args, 3, msg.IntArg(0));
            }
            if (msg.Type == "WORLD_RESTORE_ENTITY")
            {
                if (msg.Args.Length < 7 || msg.Arg(2) != "seatrucktopology"
                    || msg.Arg(3) != "world")
                    return false;
                if (!msg.BoolArg(4)) return true;
                return ApplyAuthoritativeFields(msg.Args, 5, 0);
            }
            return false;
        }

        private bool ApplyAuthoritativeFields(
            string[] args, int start, int originPlayerId)
        {
            string rawGeneration = null;
            string snapshot = null;
            for (int i = start; i + 1 < args.Length; i += 2)
            {
                if (args[i] == "generation") rawGeneration = args[i + 1];
                if (args[i] == "snapshot") snapshot = args[i + 1];
            }
            ulong generation;
            if (string.IsNullOrEmpty(rawGeneration)
                || !ulong.TryParse(rawGeneration, NumberStyles.None,
                    CultureInfo.InvariantCulture, out generation)
                || generation == 0 || string.IsNullOrEmpty(snapshot))
                return true;
            SeaTruckTopologyState state;
            string error;
            if (!SeaTruckTopology.TryDecodeSnapshot(snapshot, out state, out error))
            {
                Plugin.Log.LogWarning("BZM-SEATRUCK 收到无效权威拓扑: " + error);
                RequestResync();
                return true;
            }
            _authoritative = state;
            _hasAuthoritative = true;
            _waitingForCoordinatorLogged = false;
            _generation = generation;
            if (originPlayerId == _plugin.NetworkPlayerId && _pending)
            {
                // A newer native intent queued while this proposal was in
                // flight must win. Otherwise enforce the server-accepted
                // snapshot because FixedUpdate may have auto-reconnected a
                // just-detached module while the lease round trip was open.
                _desired = _hasPendingLocal ? null : state.Clone();
                _pending = false;
                _timer = 0f;
                return true;
            }
            _desired = state.Clone();
            _pending = false;
            _timer = 0f;
            return true;
        }

        private static SeaTruckTopologyState LoadedCorrections(
            SeaTruckTopologyState authoritative,
            SeaTruckTopologyState local)
        {
            SeaTruckTopologyState correction = new SeaTruckTopologyState();
            Dictionary<string, List<SeaTruckTopologyNode>> groups =
                GroupNodes(authoritative);
            foreach (KeyValuePair<string, List<SeaTruckTopologyNode>> pair in groups)
            {
                bool loaded = true;
                bool equal = true;
                for (int i = 0; i < pair.Value.Count; i++)
                {
                    SeaTruckTopologyNode expected = pair.Value[i];
                    SeaTruckTopologyNode actual;
                    if (!local.Nodes.TryGetValue(expected.Uid, out actual))
                    {
                        loaded = false;
                        break;
                    }
                    if (actual.Class != expected.Class
                        || actual.Front != expected.Front
                        || actual.Rear != expected.Rear
                        || actual.Group != expected.Group)
                        equal = false;
                }
                if (!loaded || equal) continue;
                for (int i = 0; i < pair.Value.Count; i++)
                    correction.Nodes[pair.Value[i].Uid] =
                        pair.Value[i].Clone();
            }
            return correction;
        }

        private static Dictionary<string, List<SeaTruckTopologyNode>> GroupNodes(
            SeaTruckTopologyState state)
        {
            Dictionary<string, List<SeaTruckTopologyNode>> groups =
                new Dictionary<string, List<SeaTruckTopologyNode>>(StringComparer.Ordinal);
            foreach (SeaTruckTopologyNode node in state.Nodes.Values)
            {
                List<SeaTruckTopologyNode> nodes;
                if (!groups.TryGetValue(node.Group, out nodes))
                {
                    nodes = new List<SeaTruckTopologyNode>();
                    groups[node.Group] = nodes;
                }
                nodes.Add(node);
            }
            return groups;
        }

        private void RequestResync()
        {
            _pending = false;
            _desired = null;
            _pendingLocal = null;
            _hasPendingLocal = false;
            _plugin.RequestMaterializedWorldResync("topology");
        }
    }
}
