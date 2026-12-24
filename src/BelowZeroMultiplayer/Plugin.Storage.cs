using System.Collections.Generic;
using System.Globalization;
using BelowZeroMultiplayer.WorldSync.Core;
using BelowZeroMultiplayer.WorldState;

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
        private WorldRuntimeReplication _worldRuntimeReplication;
        private WorldLeaseReplication _worldLeaseReplication;
        private WorldStateTestDriver _worldStateTestDriver;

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

        internal bool IsWorldRestoreReady { get { return _worldRestoreReady; } }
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

        internal void RequestMaterializedWorldResync()
        {
            if (_ui != null && _ui.IsInWorldSession)
                _ui.RequestWorldResync();
        }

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
            if (plugin._worldRuntimeReplication != null)
                plugin._worldRuntimeReplication.OnPeerEnteredWorld();
            Plugin.Log.LogInfo("BZM: 已接管持久世界协调者，开始发布权威基线");
        }

        internal bool IsWorldReadyForTest
        {
            get
            {
                return _inWorldAnnounced
                    && Player.main != null
                    && !WaitScreen.IsWaiting;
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

        /// <summary>
        /// Only the room host publishes the baseline for shared containers.
        /// Other clients still publish incremental changes, but must never
        /// replace the host's current state with a possibly stale full copy.
        /// </summary>
        internal bool CanAuthorWorldState
        {
            get
            {
                return CanSendWorldState
                    && ((_ui.InRoom && _ui.RoomHostId != 0 && _ui.RoomHostId == _net.PlayerId)
                        || _ui.IsWorldCoordinator(_net.PlayerId));
            }
        }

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
