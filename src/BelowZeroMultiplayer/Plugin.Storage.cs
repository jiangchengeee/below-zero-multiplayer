using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using BelowZeroMultiplayer.WorldSync.Core;
using BelowZeroMultiplayer.WorldState;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// Integration surface between the plugin host and the world-state systems.
    /// Implementations live under WorldState/; Harmony patches only call these
    /// methods so game hooks stay small and synchronization logic stays isolated.
    /// </summary>
    public partial class Plugin
    {
        private ContainerReplication _containerReplication;
        private EnergyReplication _energyReplication;
        private BaseReplication _baseReplication;
        private DurableEntityReplication _durableEntityReplication;
        private PlayerStateReplication _playerStateReplication;
        private WorldRuntimeReplication _worldRuntimeReplication;
        private WorldLeaseReplication _worldLeaseReplication;
        private SimulationOwnershipReplication _simulationOwnership;
        private VehicleLocalPhysicsGate _vehiclePhysicsGate;
        private SeaTruckTopologyReplication _seaTruckTopology;
#if BZM_E2E
        private WorldStateTestDriver _worldStateTestDriver;
        private UiClickTestDriver _uiClickTestDriver;
        private string _detachedSeaTruckHeadUid = "";
        private string _detachedSeaTruckTailUid = "";
#endif
        private readonly Dictionary<string, string> _lastLoadedPresence =
            new Dictionary<string, string>(StringComparer.Ordinal);

        internal bool CanSendWorldState
        {
            get
            {
                return _instance != null
                    && _net != null
                    && _net.Connected
                    && _net.PlayerId != 0
                    && _ui != null
                    && (_ui.InRoom || _ui.IsInWorldSession)
                    && Player.main != null
                    && !WaitScreen.IsWaiting;
            }
        }

        internal bool CanAcceptWorldStateMessages
        {
            get
            {
                return _net != null
                    && _net.Connected
                    && _net.PlayerId != 0
                    && _ui != null
                    && (_ui.InRoom || _ui.IsInWorldSession);
            }
        }

        internal int NetworkPlayerId
        {
            get { return _net != null ? _net.PlayerId : 0; }
        }

#if BZM_E2E
        internal bool TryGetLocalPlayerPositionForTest(out Vector3 position)
        {
            Vector3? current = ReadMyPosition();
            if (!current.HasValue)
            {
                position = default(Vector3);
                return false;
            }
            position = current.Value;
            return true;
        }

        internal bool TeleportLocalPlayerForTest(Vector3 position)
        {
            if (Player.main == null) return false;
            Player.main.SetPosition(position, Player.main.transform.rotation);
            return true;
        }
#endif

        internal bool IsPersistentWorldSession
        {
            get { return _ui != null && _ui.IsInWorldSession; }
        }

        internal bool IsWorldRestoreReady { get { return _worldRestoreReady; } }

        internal bool IsWorldGameplayReady
        {
            get
            {
                return _worldRestoreReady
                    && _inWorldAnnounced
                    && !WaitScreen.IsWaiting;
            }
        }

        internal bool IsWorldCoordinator
        {
            get
            {
                return _ui != null && _net != null && _net.PlayerId != 0
                    && _ui.IsInWorldSession
                    && _ui.IsWorldCoordinator(_net.PlayerId);
            }
        }

        internal bool CanAuthorSimulationEntity(string entity)
        {
            return _simulationOwnership != null
                ? _simulationOwnership.CanAuthor(entity)
                : CanAuthorWorldState;
        }

        internal static bool CanRunNativeCreatureAI(string creatureUid)
        {
            if (_instance == null || string.IsNullOrEmpty(creatureUid)
                || !_instance.IsPersistentWorldSession)
                return true;
            return _instance.CanAuthorSimulationEntity(
                "creature:" + creatureUid);
        }

        internal static bool CanRunNativeMachineAI(string entity)
        {
            if (_instance == null || string.IsNullOrEmpty(entity)
                || !_instance.IsPersistentWorldSession)
                return true;
            // Unity also uses these Update methods after materialized restore
            // while WorldOpen/WaitScreen is finishing initialization. Only
            // suppress once this client has actually entered gameplay.
            if (!_instance.IsWorldGameplayReady) return true;
            return _instance.CanAuthorSimulationEntity(entity);
        }

        internal static void ClaimMachineSimulation(string entity)
        {
            if (_instance == null || _instance._simulationOwnership == null
                || !_instance.IsPersistentWorldSession)
                return;
            _instance._simulationOwnership.ClaimExclusive(entity);
        }

        internal static bool AllowLocalMachineCraft(string entity)
        {
            if (_instance == null || _instance._simulationOwnership == null
                || !_instance.IsPersistentWorldSession)
                return true;
            return _instance._simulationOwnership.CanRunLocalMachineCraft(
                entity);
        }

        internal bool TryResolveSimulationTarget(
            string kind, string uid, out GameObject target)
        {
            target = null;
            if (kind == "player")
            {
                int playerId;
                if (!int.TryParse(uid, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out playerId))
                    return false;
                if (playerId == NetworkPlayerId && Player.main != null)
                {
                    target = Player.main.gameObject;
                    return true;
                }
                RemotePlayer remote;
                if (_remotePlayers.TryGetValue(playerId, out remote)
                    && remote != null && remote.Go != null)
                {
                    target = remote.Go;
                    return true;
                }
                return false;
            }
            if (kind != "creature" && kind != "vehicle") return false;
            UniqueIdentifier id;
            if (!UniqueIdentifier.TryGetIdentifier(uid, out id) || id == null)
                return false;
            bool isCreature = id.GetComponentInParent<Creature>() != null;
            bool isVehicle = id.GetComponentInParent<SeaTruckSegment>() != null
                || id.GetComponentInParent<Exosuit>() != null
                || id.GetComponentInParent<Hoverbike>() != null;
            if ((kind == "creature" && !isCreature)
                || (kind == "vehicle" && !isVehicle))
                return false;
            target = id.gameObject;
            return true;
        }

        internal bool TryIdentifySimulationTarget(
            GameObject target, out string kind, out string uid)
        {
            kind = "";
            uid = "";
            if (target == null) return false;
            if (Player.main != null && target == Player.main.gameObject)
            {
                kind = "player";
                uid = NetworkPlayerId.ToString(CultureInfo.InvariantCulture);
                return NetworkPlayerId != 0;
            }
            foreach (KeyValuePair<int, RemotePlayer> pair in _remotePlayers)
            {
                if (pair.Value == null || pair.Value.Go != target) continue;
                kind = "player";
                uid = pair.Key.ToString(CultureInfo.InvariantCulture);
                return true;
            }
            UniqueIdentifier id = target.GetComponentInParent<UniqueIdentifier>();
            if (id == null) id = target.GetComponent<UniqueIdentifier>();
            if (id == null || string.IsNullOrEmpty(id.Id)) return false;
            if (id.GetComponentInParent<Creature>() != null)
            {
                kind = "creature";
                uid = id.Id;
                return true;
            }
            if (id.GetComponentInParent<SeaTruckSegment>() != null
                || id.GetComponentInParent<Exosuit>() != null
                || id.GetComponentInParent<Hoverbike>() != null)
            {
                kind = "vehicle";
                uid = id.Id;
                return true;
            }
            return false;
        }
#if BZM_E2E
        internal List<BaseGeometrySnapshot> CaptureBaseGeometryForTest()
        {
            return _baseReplication != null
                ? _baseReplication.CaptureDebug()
                : new List<BaseGeometrySnapshot>();
        }
        internal List<DurableEntityObservation> CaptureDurableEntitiesForTest()
        {
            return _durableEntityReplication != null
                ? _durableEntityReplication.CaptureDebug()
                : new List<DurableEntityObservation>();
        }
        internal string CapturePlayerStateForTest()
        {
            return _playerStateReplication != null
                ? _playerStateReplication.CaptureDebug()
                : "";
        }
#endif
        internal bool HasPendingLeaseMutationsForPlayerState
        {
            get
            {
                return _worldLeaseReplication != null
                    && _worldLeaseReplication.HasPendingMutations;
            }
        }
#if BZM_E2E
        internal int LeaseDenialCountForTest
        {
            get
            {
                return _worldLeaseReplication != null
                    ? _worldLeaseReplication.DeniedCount : 0;
            }
        }
        internal int HeldLeaseCountForTest
        {
            get
            {
                return _worldLeaseReplication != null
                    ? _worldLeaseReplication.HeldCount : 0;
            }
        }

        internal List<SimulationOwnershipSnapshot> CaptureSimulationOwnershipForTest()
        {
            return _simulationOwnership != null
                ? _simulationOwnership.CaptureDebug()
                : new List<SimulationOwnershipSnapshot>();
        }

        internal string CaptureSeaTruckTopologyForTest()
        {
            return _seaTruckTopology != null
                ? _seaTruckTopology.CaptureSnapshotForTest()
                : "";
        }

        internal int SeaTruckRollbackSuccessCountForTest
        {
            get
            {
                return _seaTruckTopology != null
                    ? _seaTruckTopology.RollbackSuccessCountForTest : 0;
            }
        }

        internal void InjectSeaTruckApplyFailureForTest()
        {
            if (_seaTruckTopology != null)
                _seaTruckTopology.InjectApplyFailureForTest();
        }

        internal ulong SeaTruckTopologyGenerationForTest
        {
            get
            {
                return _seaTruckTopology != null
                    ? _seaTruckTopology.GenerationForTest : 0;
            }
        }

        internal int SeaTruckTopologyGroupCountForTest
        {
            get
            {
                return _seaTruckTopology != null
                    ? _seaTruckTopology.GroupCountForTest : 0;
            }
        }
#endif

        internal static void NotifySeaTruckTopologyChanged()
        {
            if (_instance == null || _instance._seaTruckTopology == null) return;
            _instance._seaTruckTopology.OnNativeTopologyChanged();
        }

#if BZM_E2E
        internal string DetachSeaTruckTailForTest()
        {
            SeaTruckSegment[] segments =
                UnityEngine.Object.FindObjectsOfType<SeaTruckSegment>();
            for (int i = 0; i < segments.Length; i++)
            {
                SeaTruckSegment head = segments[i];
                if (head == null || !head.isMainCab
                    || head.rearConnection == null
                    || head.rearConnection.GetConnection() == null)
                    continue;
                SeaTruckSegment tail = head.rearConnection.GetConnection().truckSegment;
                string headUid = UidOf(head.transform);
                string tailUid = tail != null ? UidOf(tail.transform) : "";
                head.OnClickDetachLever(null);
                if (head.rearConnection.GetConnection() != null)
                    return "";
                if (tail != null)
                {
                    UnityEngine.Vector3 away =
                        tail.transform.position - head.transform.position;
                    if (away.sqrMagnitude < 0.01f)
                        away = -head.transform.forward;
                    away.Normalize();
                    UnityEngine.Vector3 separated =
                        tail.transform.position + away * 6f;
                    if (tail.rb != null) tail.rb.position = separated;
                    else tail.transform.position = separated;
                }
                _detachedSeaTruckHeadUid = headUid;
                _detachedSeaTruckTailUid = tailUid;
                return headUid + "->" + tailUid;
            }
            return "";
        }

        internal string ReattachSeaTruckTailForTest()
        {
            if (string.IsNullOrEmpty(_detachedSeaTruckHeadUid)
                || string.IsNullOrEmpty(_detachedSeaTruckTailUid))
                return "";
            SeaTruckSegment[] segments =
                UnityEngine.Object.FindObjectsOfType<SeaTruckSegment>();
            SeaTruckSegment head = null;
            SeaTruckSegment tail = null;
            for (int i = 0; i < segments.Length; i++)
            {
                SeaTruckSegment segment = segments[i];
                if (segment == null) continue;
                string uid = UidOf(segment.transform);
                if (uid == _detachedSeaTruckHeadUid) head = segment;
                if (uid == _detachedSeaTruckTailUid) tail = segment;
            }
            if (head == null || tail == null
                || head.rearConnection == null
                || tail.frontConnection == null)
                return "";
            if (tail.frontConnection.GetConnection() == head.rearConnection
                && head.rearConnection.GetConnection()
                    == tail.frontConnection)
                return _detachedSeaTruckHeadUid + "->"
                    + _detachedSeaTruckTailUid;

            UnityEngine.Vector3 shift =
                head.rearConnection.connectionPoint.position
                - tail.frontConnection.connectionPoint.position;
            UnityEngine.Quaternion rotation =
                UnityEngine.Quaternion.LookRotation(
                    head.transform.forward, head.transform.up);
            if (tail.rb != null)
            {
                tail.rb.position += shift;
                tail.rb.rotation = rotation;
                tail.rb.velocity = UnityEngine.Vector3.zero;
                tail.rb.angularVelocity = UnityEngine.Vector3.zero;
            }
            else
            {
                tail.transform.position += shift;
                tail.transform.rotation = rotation;
            }
            UnityEngine.Physics.SyncTransforms();

            string headUid = UidOf(head.transform);
            string tailUid = UidOf(tail.transform);
            tail.frontConnection.SetConnectedTo(
                head.rearConnection);
            if (tail.frontConnection.GetConnection()
                    != head.rearConnection
                || head.rearConnection.GetConnection()
                    != tail.frontConnection)
                return "";
            return headUid + "->" + tailUid;
        }

        internal string EnterSeaTruckForTest()
        {
            if (Player.main == null) return "";
            SeaTruckSegment[] segments =
                UnityEngine.Object.FindObjectsOfType<SeaTruckSegment>();
            for (int i = 0; i < segments.Length; i++)
            {
                SeaTruckSegment main = segments[i];
                if (main == null || !main.isMainCab || main.rearConnection == null
                    || main.rearConnection.GetConnection() == null) continue;
                main.Enter(Player.main);
                return UidOf(main.transform);
            }
            return "";
        }

        internal string ExitSeaTruckForTest()
        {
            if (Player.main == null) return "";
            SeaTruckSegment[] segments =
                UnityEngine.Object.FindObjectsOfType<SeaTruckSegment>();
            for (int i = 0; i < segments.Length; i++)
            {
                SeaTruckSegment segment = segments[i];
                if (segment == null || segment.GetPlayer() != Player.main) continue;
                segment.Exit(null, true, false, null, null);
                return UidOf(segment.transform);
            }
            return "";
        }

        internal string CaptureSeaTruckPassengerForTest()
        {
            if (Player.main == null) return "";
            SeaTruckSegment[] segments =
                UnityEngine.Object.FindObjectsOfType<SeaTruckSegment>();
            int count = 0;
            string firstHead = "";
            bool sameHead = true;
            for (int i = 0; i < segments.Length; i++)
            {
                SeaTruckSegment segment = segments[i];
                if (segment == null || segment.GetPlayer() != Player.main) continue;
                SeaTruckSegment first = segment;
                while (first.isFrontConnected
                    && first.frontConnection != null
                    && first.frontConnection.GetConnection() != null)
                    first = first.frontConnection.GetConnection().truckSegment;
                string head = first != null ? UidOf(first.transform) : "";
                if (string.IsNullOrEmpty(firstHead)) firstHead = head;
                else if (head != firstHead) sameHead = false;
                count++;
            }
            return "count=" + count + ";head=" + firstHead
                + ";same=" + (sameHead ? "1" : "0");
        }

        internal string StartFabricatorCraftForTest()
        {
            return StartFabricatorCraftForTest(120f);
        }

        internal string StartFabricatorCraftForTest(float duration)
        {
            Fabricator[] fabricators =
                UnityEngine.Object.FindObjectsOfType<Fabricator>();
            Array candidates = Enum.GetValues(typeof(TechType));
            for (int i = 0; i < fabricators.Length; i++)
            {
                Fabricator fabricator = fabricators[i];
                if (fabricator == null || fabricator.crafterLogic == null
                    || fabricator.crafterLogic.inProgress) continue;
                string uid = UnityBaseMachineWorld.CrafterUid(
                    fabricator.crafterLogic);
                if (string.IsNullOrEmpty(uid)) continue;
                for (int t = 0; t < candidates.Length; t++)
                {
                    TechType recipe = (TechType)candidates.GetValue(t);
                    if (recipe == TechType.None) continue;
                    if (!CrafterLogic.IsCraftRecipeUnlocked(recipe)
                        || !CrafterLogic.IsCraftRecipeFulfilled(recipe))
                        continue;
                    if (!fabricator.crafterLogic.Craft(recipe, duration)) continue;
                    return uid + "|" + ((int)recipe).ToString(
                        CultureInfo.InvariantCulture) + "|" + duration.ToString(
                        "R", CultureInfo.InvariantCulture);
                }
            }
            return "";
        }

        internal string StartFabricatorCraftOnUidForTest(
            string uid, int recipe, float duration)
        {
            Fabricator[] fabricators =
                UnityEngine.Object.FindObjectsOfType<Fabricator>();
            for (int i = 0; i < fabricators.Length; i++)
            {
                Fabricator fabricator = fabricators[i];
                if (fabricator == null || fabricator.crafterLogic == null
                    || UnityBaseMachineWorld.CrafterUid(
                        fabricator.crafterLogic) != uid) continue;
                if (!fabricator.crafterLogic.Craft(
                    (TechType)recipe, duration)) return "";
                return uid + "|" + recipe.ToString(
                    CultureInfo.InvariantCulture) + "|" + duration.ToString(
                    "R", CultureInfo.InvariantCulture);
            }
            return "";
        }

        internal string StartFabricatorCraftWithResourcesForTest(
            float duration)
        {
            return MachineCraftTestHarness.Start(this, duration);
        }

        internal string CaptureFabricatorCraftCompletionForTest()
        {
            return MachineCraftTestHarness.Capture(this);
        }

        internal bool IsLocalSimulationOwnerForTest(string entity)
        {
            return _simulationOwnership != null
                && _simulationOwnership.IsLocalOwnerForTest(entity);
        }

        internal int BlockedMachineUpdatesForTest
        {
            get
            {
                return BelowZeroMultiplayer.WorldState.Patches
                    .BaseMachineActivity.BlockedLocalUpdateCountForTest;
            }
        }

        internal int BlockedFiltrationUpdatesForTest
        {
            get
            {
                return BelowZeroMultiplayer.WorldState.Patches
                    .BaseMachineActivity.BlockedFiltrationUpdateCountForTest;
            }
        }

        internal int BlockedBioReactorUpdatesForTest
        {
            get
            {
                return BelowZeroMultiplayer.WorldState.Patches
                    .BaseMachineActivity.BlockedBioReactorUpdateCountForTest;
            }
        }

        internal int BlockedNuclearReactorUpdatesForTest
        {
            get
            {
                return BelowZeroMultiplayer.WorldState.Patches
                    .BaseMachineActivity.BlockedNuclearReactorUpdateCountForTest;
            }
        }

        internal void ClaimAllMachineSimulationsForTest()
        {
            if (_simulationOwnership != null)
                _simulationOwnership.ClaimAllLoadedMachinesForTest();
        }

        internal void ReleaseAndYieldMachineSimulationsForTest(double seconds)
        {
            if (_simulationOwnership != null)
                _simulationOwnership.ReleaseAndYieldMachineOwnersForTest(seconds);
        }

        internal string CaptureMachineRuntimeForTest()
        {
            List<DurableEntityObservation> observations =
                CaptureDurableEntitiesForTest();
            List<string> samples = new List<string>();
            for (int i = 0; i < observations.Count; i++)
            {
                DurableEntityObservation observation = observations[i];
                if (observation == null || observation.Kind != "basemachine")
                    continue;
                string kind = Field(observation, "kind");
                string values = kind == "filtration"
                    ? "w=" + Field(observation, "water_time")
                        + ",s=" + Field(observation, "salt_time")
                    : "consume=" + Field(observation, "consume");
                samples.Add(observation.Uid + "|" + kind + "|" + values);
            }
            samples.Sort(StringComparer.Ordinal);
            return string.Join(";", samples.ToArray());
        }

        private static string Field(
            DurableEntityObservation observation, string name)
        {
            string value;
            return observation.Fields != null
                && observation.Fields.TryGetValue(name, out value)
                ? value : "";
        }
#endif

        internal void RequestMaterializedWorldResync()
        {
            if (_ui != null && _ui.IsInWorldSession)
                _ui.RequestWorldResync();
        }

#if BZM_E2E
        internal string SetOxygenForTest(float fraction)
        {
            return _playerStateReplication != null
                ? _playerStateReplication.DebugSetOxygen(fraction) : "";
        }

        internal string PickCreatureAttackCandidateForTest()
        {
            return CreatureAttackTestHarness.PickOwnedCandidate(this);
        }

        internal string PrepareCreatureAttackForTest(
            string uid, string x, string y, string z, bool force)
        {
            return CreatureAttackTestHarness.Prepare(uid, x, y, z, force);
        }

        internal string CaptureCreatureAttackForTest(string uid)
        {
            return CreatureAttackTestHarness.Capture(this, uid);
        }

        internal string ProbeCreatureAttackDamageForTest(string uid)
        {
            return CreatureAttackTestHarness.ProbeDamage(uid);
        }

        internal string InjectCreatureMissingTargetForTest(string uid)
        {
            return CreatureAttackTestHarness.InjectMissingTarget(uid);
        }

        internal bool ReleaseAndYieldCreatureSimulationForTest(
            string uid, double seconds)
        {
            return _simulationOwnership != null
                && _simulationOwnership.ReleaseAndYieldCreatureForTest(
                    uid, seconds);
        }

#endif

        internal static void OnWorldCoordinatorChanged(string worldId, int coordinatorPid)
        {
            Plugin plugin = _instance;
            if (plugin == null || plugin._ui == null
                || plugin._ui.WorldSessionId != worldId) return;
            if (coordinatorPid != plugin.NetworkPlayerId) return;

            // The previous coordinator's local state was mirrored live. Publish
            // a fresh baseline now that server authority has moved to us.
            if (plugin._containerReplication != null)
                plugin._containerReplication.RequestPublish(0.25f);
            if (plugin._energyReplication != null)
                plugin._energyReplication.RequestPublish(0.25f);
            if (plugin._baseReplication != null)
            {
                plugin._baseReplication.ReportLoadedEntities();
                plugin._baseReplication.ReportEntityCells();
            }
            if (plugin._durableEntityReplication != null)
                plugin._durableEntityReplication.ResetSession();
            if (plugin._worldRuntimeReplication != null)
                plugin._worldRuntimeReplication.OnPeerEnteredWorld();
            Plugin.Log.LogInfo("BZM: 已接管持久世界协调者，开始发布权威基线");
        }

#if BZM_E2E
        internal string WorldReadinessForTest
        {
            get
            {
                return "restore=" + (_worldRestoreReady ? "1" : "0")
                    + ";announced=" + (_inWorldAnnounced ? "1" : "0")
                    + ";waiting=" + (WaitScreen.IsWaiting ? "1" : "0")
                    + ";player=" + (Player.main != null ? "1" : "0")
                    + ";active_session="
                    + (_ui != null && _ui.HasActiveSession ? "1" : "0")
                    + ";in_world_session="
                    + (_ui != null && _ui.IsInWorldSession ? "1" : "0")
                    + ";spawn=" + (_spawnNearHost ? "1" : "0")
                    + ";player_id=" + (_net != null ? _net.PlayerId : 0);
            }
        }

        internal bool IsWorldReadyForTest
        {
            get
            {
                return IsWorldGameplayReady && Player.main != null;
            }
        }

        internal bool IsMainMenuReadyForTest
        {
            get
            {
                try { return Player.main == null && uGUI_MainMenu.main != null; }
                catch { return false; }
            }
        }
#endif

        /// <summary>
        /// Only the room host publishes the baseline for shared containers.
        /// Other clients still publish incremental changes, but must never
        /// replace the host's current state with a possibly stale full copy.
        /// </summary>
        internal bool CanAuthorWorldState
        {
            get
            {
#if BZM_E2E
                if (_disableWorldSnapshotsForTest) return false;
#endif
                if (IsPersistentWorldSession
                    && (!_worldRestoreReady
                        || UnityEngine.Time.unscaledTime - _worldRestoreLoadedAt < 3f
                        || (_containerReplication != null
                            && _containerReplication.HasPendingRestoreWork)))
                    return false;
                return CanSendWorldState
                    && ((_ui.InRoom && _ui.RoomHostId != 0 && _ui.RoomHostId == _net.PlayerId)
                        || _ui.IsWorldCoordinator(_net.PlayerId));
            }
        }

#if BZM_E2E
        private bool _disableWorldSnapshotsForTest;
#endif
        private float _worldRestoreLoadedAt;

#if BZM_E2E
        internal void DisableWorldSnapshotsForTest()
        {
            _disableWorldSnapshotsForTest = true;
        }
#endif

        internal void SendWorldState(string type, params string[] args)
        {
            if (_net != null) _net.SendReliable(type, args);
        }

        internal void ReportEntityCells(IList<WorldEntityPosition> positions)
        {
            if (!IsPersistentWorldSession || _net == null || positions == null
                || positions.Count == 0)
                return;

            string currentKind = null;
            List<string> args = null;
            for (int i = 0; i < positions.Count; i++)
            {
                WorldEntityPosition sample = positions[i];
                if (sample == null || string.IsNullOrEmpty(sample.Uid)) continue;
                if (args == null || sample.Kind != currentKind || (args.Count - 1) / 4 >= 8)
                {
                    if (args != null) _net.SendReliable("ENTITY_CELLS", args.ToArray());
                    currentKind = sample.Kind;
                    args = new List<string>(33) { currentKind };
                }
                args.Add(sample.Uid);
                args.Add(sample.Position.x.ToString("R", CultureInfo.InvariantCulture));
                args.Add(sample.Position.y.ToString("R", CultureInfo.InvariantCulture));
                args.Add(sample.Position.z.ToString("R", CultureInfo.InvariantCulture));
            }
            if (args != null && args.Count > 1)
                _net.SendReliable("ENTITY_CELLS", args.ToArray());
        }

        /// <summary>
        /// Reports the complete active/loaded set for one spatial entity kind.
        /// Each adapter owns exactly one kind so reports can never overwrite
        /// another adapter's presence. Unlike ENTITY_CELLS this is authoritative
        /// presence: Unity can keep a far base/time-capsule active beyond the
        /// player's coarse cell, and the server must still deliver its deltas.
        /// </summary>
        internal void ReportLoadedEntities(
            string kind, IList<WorldEntityPosition> positions)
        {
            if (!IsPersistentWorldSession || _net == null || !_net.Connected
                || _net.PlayerId == 0)
                return;
            if (kind != "container" && kind != "energy" && kind != "base"
                && kind != "ghost" && kind != "baseruntime" && kind != "fire"
                && kind != "creature" && kind != "vehicle" && kind != "worlditem"
                && kind != "basemachine")
                throw new ArgumentException("Unsupported loaded entity kind.", nameof(kind));

            SortedSet<string> active = new SortedSet<string>(StringComparer.Ordinal);
            if (positions != null)
            {
                for (int i = 0; i < positions.Count; i++)
                {
                    WorldEntityPosition sample = positions[i];
                    if (sample == null || !sample.ActiveInHierarchy
                        || string.IsNullOrEmpty(sample.Uid)
                        || sample.Kind != kind) continue;
                    active.Add(sample.Uid);
                }
            }
            if (active.Count > 512)
            {
                Log.LogWarning("BZM: " + kind
                    + " 激活对象超过 512，跳过完整 presence 上报");
                return;
            }
            string signature = _net.PlayerId.ToString(CultureInfo.InvariantCulture)
                + "\n" + string.Join("\n", active);
            string previous;
            if (_lastLoadedPresence.TryGetValue(kind, out previous)
                && previous == signature)
                return;

            string[] args = new string[active.Count + 1];
            args[0] = kind;
            int index = 1;
            foreach (string uid in active) args[index++] = uid;
            _net.SendReliable("ENTITY_LOADED", args);
            _lastLoadedPresence[kind] = signature;
            Log.LogInfo("BZM: ENTITY_LOADED " + kind + " active=" + active.Count);
        }

        internal void ReportLoadedArtifacts(string kind, IEnumerable<string> uids)
        {
            if (!IsPersistentWorldSession || _net == null || !_net.Connected
                || _net.PlayerId == 0) return;
            SortedSet<string> sorted = new SortedSet<string>(StringComparer.Ordinal);
            if (uids != null)
            {
                foreach (string uid in uids)
                {
                    if (!string.IsNullOrEmpty(uid)) sorted.Add(uid);
                }
            }
            if (sorted.Count > 512) return;
            string signature = _net.PlayerId.ToString(CultureInfo.InvariantCulture)
                + "\n" + string.Join("\n", sorted);
            string previous;
            if (_lastLoadedPresence.TryGetValue(kind, out previous)
                && previous == signature) return;
            string[] args = new string[sorted.Count + 1];
            args[0] = kind;
            int index = 1;
            foreach (string uid in sorted) args[index++] = uid;
            _net.SendReliable("ENTITY_LOADED", args);
            _lastLoadedPresence[kind] = signature;
            Log.LogInfo("BZM: ENTITY_LOADED " + kind + " active=" + sorted.Count);
        }

        internal void ResetLoadedPresenceCache()
        {
            _lastLoadedPresence.Clear();
        }

        internal bool IsVehicleBeingDrivenForDurable(string uid)
        {
            if (string.IsNullOrEmpty(uid)) return false;
            if (_localPilotedUids.Contains(uid)) return true;
            EntTrack track;
            if (_entTracks.TryGetValue(uid, out track) && track != null
                && Clock.Elapsed.TotalSeconds - track.LastRecv < 1.5
                && track.OwnerDriving)
                return true;
            return false;
        }

        internal bool IsLocalVehicleBeingDrivenForDurable(string uid)
        {
            return !string.IsNullOrEmpty(uid)
                && _localDrivingVehicleUids.Contains(uid);
        }

        internal bool CanPublishAutonomousEnergyCharge(EnergyMixin mixin)
        {
            if (mixin == null) return false;
            if (!IsPersistentWorldSession) return true;
            SeaTruckSegment segment =
                mixin.GetComponentInParent<SeaTruckSegment>();
            if (segment != null)
            {
                SeaTruckSegment[] group = CollectSeatruckGroup(segment);
                for (int i = 0; i < group.Length; i++)
                {
                    if (group[i] == null || !group[i].isMainCab) continue;
                    return _simulationOwnership.CanPublishVehicleEntity(
                        UidOf(group[i].transform));
                }
                return false;
            }
            Exosuit exosuit = mixin.GetComponentInParent<Exosuit>();
            if (exosuit != null)
                return _simulationOwnership.CanPublishVehicleEntity(
                    UidOf(exosuit.transform));
            Hoverbike hoverbike = mixin.GetComponentInParent<Hoverbike>();
            if (hoverbike != null)
                return _simulationOwnership.CanPublishVehicleEntity(
                    UidOf(hoverbike.transform));
            // Static base consumers/producers advance their shared battery
            // charge on one coordinator, not once per observer.
            return IsWorldCoordinator;
        }

        internal bool CanPublishVehicleEntity(string uid)
        {
            return _simulationOwnership != null
                && _simulationOwnership.CanPublishVehicleEntity(uid);
        }

        internal bool IsVehicleRemotelyDriven(string uid)
        {
            return _simulationOwnership != null
                && _simulationOwnership.IsVehicleRemotelyDriven(uid);
        }

#if BZM_E2E
        internal string UndockExosuitForTest()
        {
            Exosuit[] suits = UnityEngine.Object.FindObjectsOfType<Exosuit>();
            for (int i = 0; i < suits.Length; i++)
            {
                Exosuit suit = suits[i];
                if (suit == null) continue;
                UniqueIdentifier ui = suit.GetComponent<UniqueIdentifier>();
                Dockable dock = FindOwnedDockable(ui);
                if (ui == null || dock == null || !dock.isDocked) continue;
                try
                {
                    System.Reflection.FieldInfo bayField =
                        typeof(Dockable).GetField(
                            "bay",
                            System.Reflection.BindingFlags.Instance
                            | System.Reflection.BindingFlags.NonPublic);
                    VehicleDockingBay bay =
                        bayField != null
                            ? bayField.GetValue(dock) as VehicleDockingBay
                            : null;
                    if (bay != null)
                    {
                        bay.SetVehicleUndocked();
                        return ui.Id;
                    }
                    // Some representative saves use a non-VehicleDockingBay
                    // IDockingBay implementation. Release the Dockable state
                    // directly and place the suit in open water so this test
                    // validates gravity, not a platform collider.
                    System.Reflection.MethodInfo setter =
                        typeof(Dockable).GetMethod(
                            "SetDocked",
                            System.Reflection.BindingFlags.Instance
                            | System.Reflection.BindingFlags.Public
                            | System.Reflection.BindingFlags.NonPublic);
                    if (setter == null || setter.GetParameters().Length != 2
                        || Player.main == null)
                        return "";
                    Type dockType = setter.GetParameters()[1].ParameterType;
                    setter.Invoke(dock, new object[]
                    {
                        null, Enum.ToObject(dockType, 0),
                    });
                    WorldState.VehicleLocalPhysicsGate
                        .NotifyIntentionalUndock(dock);
                    UnityEngine.Vector3 target =
                        Player.main.transform.position
                        + UnityEngine.Vector3.up * 2f;
                    Rigidbody body = dock.rb != null
                        ? dock.rb : suit.GetComponent<Rigidbody>();
                    if (body != null)
                    {
                        body.position = target;
                        body.velocity = UnityEngine.Vector3.zero;
                        body.angularVelocity = UnityEngine.Vector3.zero;
                    }
                    suit.transform.position = target;
                    return ui.Id;
                }
                catch
                {
                    return "";
                }
            }
            return "";
        }

        internal int VehicleEntryDenialCountForTest
        {
            get
            {
                return _simulationOwnership != null
                    ? _simulationOwnership.VehicleEntryDenialCountForTest
                    : 0;
            }
        }

        /// <summary>
        /// Invoke the real patched steering-wheel entry. The Harmony prefix
        /// must request the sticky driver lock before the native action runs.
        /// </summary>
        internal string RequestSeaTruckDriveForTest()
        {
            SeaTruckSegment[] segments =
                UnityEngine.Object.FindObjectsOfType<SeaTruckSegment>();
            MethodInfo entry = typeof(SeaTruckMotor).GetMethod(
                "OnClickSteeringWheel",
                BindingFlags.Instance
                | BindingFlags.Public
                | BindingFlags.NonPublic);
            if (entry == null) return "";
            for (int i = 0; i < segments.Length; i++)
            {
                SeaTruckSegment segment = segments[i];
                if (segment == null || !segment.isMainCab
                    || segment.motor == null)
                    continue;
                string uid = UidOf(segment.transform);
                if (string.IsNullOrEmpty(uid)) continue;
                HandTargetEventData eventData = new HandTargetEventData(
                    UnityEngine.EventSystems.EventSystem.current);
                entry.Invoke(segment.motor, new object[] { eventData });
                return uid;
            }
            return "";
        }
#endif

        internal static bool IsSeaTruckModuleAttachedToMainCab(
            SeaTruckSegment segment)
        {
            if (segment == null || segment.isMainCab) return false;
            SeaTruckSegment[] group = CollectSeatruckGroup(segment);
            for (int i = 0; i < group.Length; i++)
                if (group[i] != null && group[i].isMainCab) return true;
            return false;
        }

        internal bool ApplyDurableVehicleState(
            string uid, IDictionary<string, string> fields)
        {
            UniqueIdentifier ui;
            if (string.IsNullOrEmpty(uid) || fields == null
                || !UniqueIdentifier.TryGetIdentifier(uid, out ui) || ui == null)
                return false;
            bool localPilot = _localPilotedUids.Contains(uid);
            string raw;
            bool dockingPending = false;
            Dockable ownedDockable = FindOwnedDockable(ui);
            bool dockedState = ownedDockable != null && ownedDockable.isDocked;
            if (!localPilot && fields.TryGetValue("health", out raw))
            {
                float fraction;
                if (float.TryParse(raw, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out fraction))
                {
                    LiveMixin live = ui.GetComponent<LiveMixin>();
                    if (live == null) live = ui.GetComponentInParent<LiveMixin>();
                    if (live != null && live.maxHealth > 0f)
                        live.health = Mathf.Clamp01(fraction) * live.maxHealth;
                }
            }
            if (!localPilot && fields.TryGetValue("power", out raw))
            {
                float fraction;
                if (float.TryParse(raw, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out fraction))
                    ApplyVehiclePower(ui, Mathf.Clamp01(fraction));
            }
            if (fields.TryGetValue("docked", out raw))
            {
                Dockable dockable = FindOwnedDockable(ui);
                if (dockable == null)
                {
                    dockingPending = raw == "1";
                    dockedState = raw == "1";
                }
                else
                {
                    bool desired = raw == "1";
                    dockedState = desired;
                    if (dockable.isDocked != desired)
                    {
                        try
                        {
                            IDockingBay bay = null;
                            string bayUid = "";
                            if (desired
                                && fields.TryGetValue("dock_bay", out bayUid))
                                bay = FindDockingBay(bayUid);
                            string typeValue;
                            int typeNumber = desired ? 1 : 0;
                            if (fields.TryGetValue("dock_type", out typeValue))
                                int.TryParse(
                                    typeValue, NumberStyles.Integer,
                                    CultureInfo.InvariantCulture, out typeNumber);
                            System.Reflection.MethodInfo setter =
                                typeof(Dockable).GetMethod(
                                    "SetDocked",
                                    System.Reflection.BindingFlags.Instance
                                    | System.Reflection.BindingFlags.Public
                                    | System.Reflection.BindingFlags.NonPublic);
                            if (setter == null || setter.GetParameters().Length != 2)
                                throw new MissingMethodException(
                                    "Dockable.SetDocked(IDockingBay, DockType)");
                            if (desired && bay == null)
                            {
                                dockingPending = true;
                                bay = null;
                            }
                            Type dockTypeType = setter.GetParameters()[1].ParameterType;
                            object dockType = Enum.ToObject(dockTypeType, typeNumber);
                            if (!dockingPending)
                                setter.Invoke(dockable, new object[] { bay, dockType });
                        }
                        catch (Exception e)
                        {
                            Exception root = e.InnerException ?? e;
                            Log.LogWarning("BZM-VEH 写回 docking 失败 " + uid
                                + ": " + root.Message);
                            dockingPending = true;
                        }
                    }
                }
            }
            EntTrack activeTrack;
            bool remoteDriving = _entTracks.TryGetValue(uid, out activeTrack)
                && activeTrack != null
                && Clock.Elapsed.TotalSeconds - activeTrack.LastRecv < 1.5
                && activeTrack.OwnerDriving;
            if (!localPilot && !remoteDriving
                && !dockedState
                && fields.ContainsKey("x") && fields.ContainsKey("y")
                && fields.ContainsKey("z") && fields.ContainsKey("qx")
                && fields.ContainsKey("qy") && fields.ContainsKey("qz")
                && fields.ContainsKey("qw"))
            {
                float x, y, z, qx, qy, qz, qw;
                if (float.TryParse(fields["x"], NumberStyles.Float, CultureInfo.InvariantCulture, out x)
                    && float.TryParse(fields["y"], NumberStyles.Float, CultureInfo.InvariantCulture, out y)
                    && float.TryParse(fields["z"], NumberStyles.Float, CultureInfo.InvariantCulture, out z)
                    && float.TryParse(fields["qx"], NumberStyles.Float, CultureInfo.InvariantCulture, out qx)
                    && float.TryParse(fields["qy"], NumberStyles.Float, CultureInfo.InvariantCulture, out qy)
                    && float.TryParse(fields["qz"], NumberStyles.Float, CultureInfo.InvariantCulture, out qz)
                    && float.TryParse(fields["qw"], NumberStyles.Float, CultureInfo.InvariantCulture, out qw))
                {
                    ui.transform.position = new Vector3(x, y, z);
                    ui.transform.rotation = new Quaternion(qx, qy, qz, qw);
                }
            }
            return !dockingPending;
        }

        private static IDockingBay FindDockingBay(string uid)
        {
            if (string.IsNullOrEmpty(uid)) return null;
            UniqueIdentifier id;
            if (!UniqueIdentifier.TryGetIdentifier(uid, out id) || id == null)
                return null;
            MonoBehaviour[] behaviours =
                id.GetComponentsInParent<MonoBehaviour>(true);
            for (int i = 0; i < behaviours.Length; i++)
            {
                IDockingBay bay = behaviours[i] as IDockingBay;
                if (bay != null) return bay;
            }
            behaviours = id.GetComponentsInChildren<MonoBehaviour>(true);
            for (int i = 0; i < behaviours.Length; i++)
            {
                IDockingBay bay = behaviours[i] as IDockingBay;
                if (bay != null) return bay;
            }
            return null;
        }

        private static Dockable FindOwnedDockable(UniqueIdentifier ui)
        {
            if (ui == null) return null;
            Dockable dock = ui.GetComponent<Dockable>();
            if (dock == null) dock = ui.GetComponentInChildren<Dockable>(true);
            if (dock == null)
            {
                Dockable parent = ui.GetComponentInParent<Dockable>();
                UniqueIdentifier owner = parent != null
                    ? parent.GetComponentInParent<UniqueIdentifier>() : null;
                if (owner != null && owner.Id == ui.Id) dock = parent;
            }
            return dock;
        }

        internal bool ApplyDurableWorldItem(
            string uid, bool present, IDictionary<string, string> fields)
        {
            if (!present)
            {
                Pickupable pickup = FindPickupableByUid(uid);
                if (pickup == null) return false;
                OnItemPick(new NetMessage
                {
                    Type = "ITEM_PICK", Args = new[] { "0", uid },
                });
                return true;
            }
            if (fields == null || !fields.ContainsKey("tech")
                || !fields.ContainsKey("x") || !fields.ContainsKey("y")
                || !fields.ContainsKey("z") || !fields.ContainsKey("qx")
                || !fields.ContainsKey("qy") || !fields.ContainsKey("qz")
                || !fields.ContainsKey("qw")) return true;
            OnItemDrop(new NetMessage
            {
                Type = "ITEM_DROP",
                Args = new[]
                {
                    "0", uid, fields["tech"],
                    fields["x"], fields["y"], fields["z"],
                    fields["qx"], fields["qy"], fields["qz"], fields["qw"],
                },
            });
            return true;
        }

#if BZM_E2E
        internal int HoldContainerLeasesForTest(int holdMs)
        {
            if (_containerReplication == null || _worldLeaseReplication == null)
                return 0;
            List<SyncContainerSnapshot> containers = _containerReplication.CaptureDebugState();
            int held = 0;
            for (int i = 0; i < containers.Count; i++)
            {
                string uid = containers[i].ContainerUid;
                if (string.IsNullOrEmpty(uid)) continue;
                _worldLeaseReplication.HoldForTest("container:" + uid, holdMs);
                held++;
            }
            return held;
        }
#endif

        internal static void ContainerAdded(ItemsContainer container, InventoryItem item)
        {
            if (_instance != null && _instance._containerReplication != null)
                _instance._containerReplication.NotifyItemsContainerAdded(container, item);
        }

        internal static void ContainerRemoved(ItemsContainer container, InventoryItem item)
        {
            if (_instance != null && _instance._containerReplication != null)
                _instance._containerReplication.NotifyItemsContainerRemoved(container, item);
        }

        internal static void EquipmentAdded(Equipment equipment, string slot, InventoryItem item)
        {
            if (_instance != null && _instance._containerReplication != null)
                _instance._containerReplication.NotifyEquipmentAdded(equipment, slot, item);
        }

        internal static void EquipmentRemoved(Equipment equipment, string slot, InventoryItem item)
        {
            if (_instance != null && _instance._containerReplication != null)
                _instance._containerReplication.NotifyEquipmentRemoved(equipment, slot, item);
        }

        internal static void EnergyAdded(EnergyMixin mixin, InventoryItem item)
        {
            if (_instance != null && _instance._energyReplication != null)
                _instance._energyReplication.NotifyAdded(mixin, item);
        }

        internal static void EnergyRemoved(EnergyMixin mixin, InventoryItem item)
        {
            if (_instance != null && _instance._energyReplication != null)
                _instance._energyReplication.NotifyRemoved(mixin, item);
        }

        internal static void BatteryChargeChanged(Battery battery, float value)
        {
            if (_instance != null && _instance._energyReplication != null)
                _instance._energyReplication.NotifyCharge(battery, value);
        }
    }
}
