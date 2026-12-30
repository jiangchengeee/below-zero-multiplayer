using System;
using System.Collections.Generic;
using System.Globalization;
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
        internal VehicleConstruction Vehicles => Session.Vehicles;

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

        internal bool IsPersistentWorldSession
        {
            get { return _ui != null && _ui.IsInWorldSession; }
        }

        internal bool IsWorldRestoreReady { get { return Entry.RestoreReady; } }

        internal bool IsWorldGameplayReady
        {
            get
            {
                return Entry.RestoreReady
                    && Announced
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
            return Session.Ownership != null
                ? Session.Ownership.CanAuthor(entity)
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

        // UpdateFiltering spends power and spawns items. It must wait for
        // the initial timer restore and INWORLD catch-up. Awake/Start and
        // native container initialization continue normally.
        internal static bool CanAdvanceFiltration(string uid)
        {
            if (_instance == null || !_instance.IsPersistentWorldSession) return true;
            return _instance.IsWorldGameplayReady && !string.IsNullOrEmpty(uid)
                && _instance.Session.Entities != null
                && _instance.Session.Entities.CanAdvanceFiltration(uid);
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
            if (_instance == null || _instance.Session.Ownership == null
                || !_instance.IsPersistentWorldSession)
                return;
            _instance.Session.Ownership.ClaimExclusive(entity);
        }

        internal static bool AllowLocalMachineCraft(string entity)
        {
            if (_instance == null || _instance.Session.Ownership == null
                || !_instance.IsPersistentWorldSession)
                return true;
            return _instance.Session.Ownership.CanRunLocalMachineCraft(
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
                RemotePlayers.RemotePlayer remote;
                if (Peers.Active.TryGetValue(playerId, out remote)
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
            foreach (KeyValuePair<int, RemotePlayers.RemotePlayer> pair in Peers.Active)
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
        internal bool HasPendingLeaseMutationsForPlayerState
        {
            get
            {
                return Session.Leases != null
                    && Session.Leases.HasPendingMutations;
            }
        }

        internal static void NotifySeaTruckTopologyChanged()
        {
            if (_instance == null || _instance.Session.Topology == null) return;
            _instance.Session.Topology.OnNativeTopologyChanged();
        }

        internal bool RequestEntityRepair(string entity)
        {
            if (!IsPersistentWorldSession || !IsWorldGameplayReady || _net == null
                || !(entity.StartsWith("container:", StringComparison.Ordinal)
                    || entity.StartsWith("worlditem:", StringComparison.Ordinal))) return false;
            _ui.TraceRestore("repair_request", entity);
            if (entity.StartsWith("worlditem:", StringComparison.Ordinal)
                && Session.PlayerState.MayOwnItem(entity.Substring("worlditem:".Length)))
                SendWorldState("WORLD_REPAIR_REQ", _ui.WorldSessionId, entity, "inventory");
            else SendWorldState("WORLD_REPAIR_REQ", _ui.WorldSessionId, entity);
            return true;
        }

        internal void RecordEntityRepair(string entity)
        {
            _ui.TraceRestore("repair_received", entity);
        }

        internal void RequestMaterializedWorldResync(string reason)
        {
            if (_ui != null && _ui.IsInWorldSession)
                _ui.RequestWorldResync(reason);
        }

        internal static void OnWorldCoordinatorChanged(string worldId, int coordinatorPid)
        {
            Plugin plugin = _instance;
            if (plugin == null || plugin._ui == null
                || plugin._ui.WorldSessionId != worldId) return;
            if (coordinatorPid != plugin.NetworkPlayerId) return;

            plugin.Session.TakeOver();
            Plugin.Log.LogInfo("BZM: 已接管持久世界协调者，开始发布权威基线");
        }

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
                    && (!Entry.RestoreReady
                        || UnityEngine.Time.unscaledTime - Entry.RestoredAt < 3f
                        || (Session.Containers != null
                            && Session.Containers.HasPendingRestoreWork)))
                    return false;
                return CanSendWorldState
                    && ((_ui.InRoom && _ui.RoomHostId != 0 && _ui.RoomHostId == _net.PlayerId)
                        || _ui.IsWorldCoordinator(_net.PlayerId));
            }
        }

        internal void SendWorldState(string type, params string[] args)
        {
            if (_net != null) _net.SendReliable(type, args);
        }

        internal bool CanPublishAutonomousEnergyCharge(EnergyMixin mixin)
        {
            if (mixin == null) return false;
            if (!IsPersistentWorldSession) return true;
            SeaTruckSegment segment =
                mixin.GetComponentInParent<SeaTruckSegment>();
            if (segment != null)
            {
                SeaTruckSegment[] group = VehicleMotion.CollectSeatruckGroup(segment);
                for (int i = 0; i < group.Length; i++)
                {
                    if (group[i] == null || !group[i].isMainCab) continue;
                    return Session.Ownership.CanPublishVehicleEntity(
                        UidOf(group[i].transform));
                }
                return false;
            }
            Exosuit exosuit = mixin.GetComponentInParent<Exosuit>();
            if (exosuit != null)
                return Session.Ownership.CanPublishVehicleEntity(
                    UidOf(exosuit.transform));
            Hoverbike hoverbike = mixin.GetComponentInParent<Hoverbike>();
            if (hoverbike != null)
                return Session.Ownership.CanPublishVehicleEntity(
                    UidOf(hoverbike.transform));
            // Static base consumers/producers advance their shared battery
            // charge on one coordinator, not once per observer.
            return IsWorldCoordinator;
        }

        internal bool CanPublishVehicleEntity(string uid)
        {
            return Session.Ownership != null
                && Session.Ownership.CanPublishVehicleEntity(uid);
        }

        internal bool IsVehicleRemotelyDriven(string uid)
        {
            return Session.Ownership != null
                && Session.Ownership.IsVehicleRemotelyDriven(uid);
        }

        internal static bool IsSeaTruckModuleAttachedToMainCab(
            SeaTruckSegment segment)
        {
            if (segment == null || segment.isMainCab) return false;
            SeaTruckSegment[] group = VehicleMotion.CollectSeatruckGroup(segment);
            for (int i = 0; i < group.Length; i++)
                if (group[i] != null && group[i].isMainCab) return true;
            return false;
        }

        internal static void OnNativeUndock(Dockable dock)
        {
            if (dock == null || _instance == null || !_instance.IsPersistentWorldSession) return;
            VehicleLocalPhysicsGate.NotifyIntentionalUndock(dock);
            _instance.Session.Entities?.CancelDockRestore(UidOf(dock.transform));
        }

        internal static void ContainerAdded(ItemsContainer container, InventoryItem item)
        {
            if (_instance != null && _instance.Session.Containers != null)
                _instance.Session.Containers.NotifyItemsContainerAdded(container, item);
        }

        internal static void ContainerRemoved(ItemsContainer container, InventoryItem item)
        {
            if (_instance != null && _instance.Session.Containers != null)
                _instance.Session.Containers.NotifyItemsContainerRemoved(container, item);
        }

        internal static void EquipmentAdded(Equipment equipment, string slot, InventoryItem item)
        {
            if (_instance != null && _instance.Session.Containers != null)
                _instance.Session.Containers.NotifyEquipmentAdded(equipment, slot, item);
        }

        internal static void EquipmentRemoved(Equipment equipment, string slot, InventoryItem item)
        {
            if (_instance != null && _instance.Session.Containers != null)
                _instance.Session.Containers.NotifyEquipmentRemoved(equipment, slot, item);
        }

        internal static void EnergyAdded(EnergyMixin mixin, InventoryItem item)
        {
            if (_instance != null && _instance.Session.Energy != null)
                _instance.Session.Energy.NotifyAdded(mixin, item);
        }

        internal static void EnergyRemoved(EnergyMixin mixin, InventoryItem item)
        {
            if (_instance != null && _instance.Session.Energy != null)
                _instance.Session.Energy.NotifyRemoved(mixin, item);
        }

        internal static void BatteryChargeChanged(Battery battery, float value)
        {
            if (_instance != null && _instance.Session.Energy != null)
                _instance.Session.Energy.NotifyCharge(battery, value);
        }
    }
}
