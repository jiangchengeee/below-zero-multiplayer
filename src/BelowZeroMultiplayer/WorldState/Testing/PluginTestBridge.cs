#if BZM_E2E
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using BelowZeroMultiplayer.WorldSync.Core;
using BelowZeroMultiplayer.WorldState;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    // Compiled only by the E2E project flavor. Test hooks need access to the host.
    public partial class Plugin
    {
        private WorldStateTestDriver _worldStateTestDriver;
        private UiClickTestDriver _uiClickTestDriver;
        private string _detachedSeaTruckHeadUid = "";
        private string _detachedSeaTruckTailUid = "";

        internal bool TryGetLocalPlayerPositionForTest(out Vector3 position)
        {
            Vector3? current = Positions.ReadMyPosition()?.World;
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

        internal List<BaseGeometrySnapshot> CaptureBaseGeometryForTest()
        {
            return Session.Bases != null
                ? Session.Bases.CaptureDebug()
                : new List<BaseGeometrySnapshot>();
        }
        internal List<DurableEntityObservation> CaptureDurableEntitiesForTest()
        {
            return Session.Entities != null
                ? Session.Entities.CaptureDebug()
                : new List<DurableEntityObservation>();
        }
        internal string CapturePlayerStateForTest()
        {
            return Session.PlayerState != null
                ? Session.PlayerState.CaptureDebug()
                : "";
        }

        internal int LeaseDenialCountForTest
        {
            get
            {
                return Session.Leases != null
                    ? Session.Leases.DeniedCount : 0;
            }
        }
        internal int HeldLeaseCountForTest
        {
            get
            {
                return Session.Leases != null
                    ? Session.Leases.HeldCount : 0;
            }
        }

        internal List<SimulationOwnershipSnapshot> CaptureSimulationOwnershipForTest()
        {
            return Session.Ownership != null
                ? Session.Ownership.CaptureDebug()
                : new List<SimulationOwnershipSnapshot>();
        }

        internal string CaptureSeaTruckTopologyForTest()
        {
            return Session.Topology != null
                ? Session.Topology.CaptureSnapshotForTest()
                : "";
        }

        internal int SeaTruckRollbackSuccessCountForTest
        {
            get
            {
                return Session.Topology != null
                    ? Session.Topology.RollbackSuccessCountForTest : 0;
            }
        }

        internal void InjectSeaTruckApplyFailureForTest()
        {
            if (Session.Topology != null)
                Session.Topology.InjectApplyFailureForTest();
        }

        internal ulong SeaTruckTopologyGenerationForTest
        {
            get
            {
                return Session.Topology != null
                    ? Session.Topology.GenerationForTest : 0;
            }
        }

        internal int SeaTruckTopologyGroupCountForTest
        {
            get
            {
                return Session.Topology != null
                    ? Session.Topology.GroupCountForTest : 0;
            }
        }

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
                if (_builtCab != null && UidOf(main.transform) != _builtCab) continue;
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
            return Session.Ownership != null
                && Session.Ownership.IsLocalOwnerForTest(entity);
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
            if (Session.Ownership != null)
                Session.Ownership.ClaimAllLoadedMachinesForTest();
        }

        internal void ReleaseAndYieldMachineSimulationsForTest(double seconds)
        {
            if (Session.Ownership != null)
                Session.Ownership.ReleaseAndYieldMachineOwnersForTest(seconds);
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

        internal string SetOxygenForTest(float fraction)
        {
            return Session.PlayerState != null
                ? Session.PlayerState.DebugSetOxygen(fraction) : "";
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
            return Session.Ownership != null
                && Session.Ownership.ReleaseAndYieldCreatureForTest(
                    uid, seconds);
        }

        internal string WorldReadinessForTest
        {
            get
            {
                return "restore=" + (Entry.RestoreReady ? "1" : "0")
                    + ";announced=" + (Announced ? "1" : "0")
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

        private bool _disableWorldSnapshotsForTest;

        internal void DisableWorldSnapshotsForTest()
        {
            _disableWorldSnapshotsForTest = true;
        }

        internal string UndockExosuitForTest()
        {
            Exosuit[] suits = UnityEngine.Object.FindObjectsOfType<Exosuit>();
            for (int i = 0; i < suits.Length; i++)
            {
                Exosuit suit = suits[i];
                if (suit == null) continue;
                UniqueIdentifier ui = suit.GetComponent<UniqueIdentifier>();
                Dockable dock = VehicleDocking.FindOwned(ui);
                if (ui == null || dock == null || !dock.isDocked) continue;
                try
                {
                    IDockingBay bay = VehicleDocking.Bay(dock);
                    if (bay is VehicleDockingBay pool)
                    {
                        pool.SetVehicleUndocked();
                        return ui.Id;
                    }
                    if (!(bay is SeaTruckDockingBay truck) || Player.main == null
                        || VehicleDocking.Occupant(truck) != dock) continue;
                    truck.OnClickEjectDocked(default);
                    if (dock.isDocked || VehicleDocking.Occupant(truck) != null) return "";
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
                return Session.Ownership != null
                    ? Session.Ownership.VehicleEntryDenialCountForTest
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
                if (_builtCab != null && uid != _builtCab) continue;
                HandTargetEventData eventData = new HandTargetEventData(
                    UnityEngine.EventSystems.EventSystem.current);
                entry.Invoke(segment.motor, new object[] { eventData });
                return uid;
            }
            return "";
        }

        internal int HoldContainerLeasesForTest(int holdMs)
        {
            if (Session.Containers == null || Session.Leases == null)
                return 0;
            List<SyncContainerSnapshot> containers = Session.Containers.CaptureDebugState();
            int held = 0;
            for (int i = 0; i < containers.Count; i++)
            {
                string uid = containers[i].ContainerUid;
                if (string.IsNullOrEmpty(uid)) continue;
                Session.Leases.HoldForTest("container:" + uid, holdMs);
                held++;
            }
            return held;
        }
    }
}
#endif
