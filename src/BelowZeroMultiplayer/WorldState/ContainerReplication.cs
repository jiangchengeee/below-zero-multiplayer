using System.Collections.Generic;
using BelowZeroMultiplayer.WorldSync.Core;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Connects ContainerSyncCore to the plugin. Protocol rules live in
    /// WorldSync.Core; Unity mutations live in UnityContainerWorld.
    /// </summary>
    internal sealed class ContainerReplication
    {
        private readonly Plugin _plugin;
        private readonly UnityContainerWorld _world;
        private readonly ContainerSyncCore _core;
        private readonly WorldLeaseReplication _leases;
        private readonly PluginWorldSyncLog _log;
        private float _spatialReportTimer;
        private int _receivedMutationCount;
        private float _lastSnapshotActivity;

        public ContainerReplication(Plugin plugin, WorldLeaseReplication leases)
        {
            _plugin = plugin;
            _world = new UnityContainerWorld(plugin);
            _leases = leases;
            _log = new PluginWorldSyncLog("BZM-WORLD", "world");
            _core = new ContainerSyncCore(
                new ContainerSyncOptions(),
                new PluginWorldSyncContext(plugin, "container-"),
                _world,
                new PluginWorldMessageSink(plugin, LogBeforeSend),
                _log);
        }

        public void NotifyItemsContainerAdded(ItemsContainer container, InventoryItem item)
        {
            if (_world.IsApplying || container == null || item == null || item.item == null
                || !UnityContainerWorld.IsShared(container)) return;

            string itemUid = UnityContainerWorld.ItemUid(item.item);
            string containerUid = UnityContainerWorld.ContainerUid(container);
            if (_world.ShouldSuppressComputedEcho(
                    containerUid, itemUid, item.item, true)) return;
            if (_world.RequireIds(itemUid, containerUid, item.item, "add"))
            {
                ReportContainerPosition(containerUid);
                _leases.QueueMutation("container:" + containerUid, release =>
                    _core.NotifyMove(itemUid, containerUid,
                        (int)item.item.GetTechType(), release));
            }
        }

        public void NotifyItemsContainerRemoved(ItemsContainer container, InventoryItem item)
        {
            if (_world.IsApplying || container == null || item == null || item.item == null
                || !UnityContainerWorld.IsShared(container)) return;

            string itemUid = UnityContainerWorld.ItemUid(item.item);
            string containerUid = UnityContainerWorld.ContainerUid(container);
            if (_world.ShouldSuppressComputedEcho(
                    containerUid, itemUid, item.item, false)) return;
            if (_world.RequireIds(itemUid, containerUid, item.item, "remove"))
            {
                ReportContainerPosition(containerUid);
                _leases.QueueMutation("container:" + containerUid, release =>
                    _core.NotifyTake(itemUid, containerUid, release));
            }
        }

        public void NotifyEquipmentAdded(Equipment equipment, string slot, InventoryItem item)
        {
            if (_world.IsApplying || equipment == null || item == null || item.item == null
                || string.IsNullOrEmpty(slot) || !UnityContainerWorld.IsShared(equipment)) return;

            string itemUid = UnityContainerWorld.ItemUid(item.item);
            string containerUid = UnityContainerWorld.ContainerUid(equipment);
            if (_world.RequireIds(itemUid, containerUid, item.item, "equip"))
            {
                ReportContainerPosition(containerUid);
                _leases.QueueMutation("container:" + containerUid, release =>
                    _core.NotifyEquip(itemUid, containerUid,
                        (int)item.item.GetTechType(), slot, release));
            }
        }

        public void NotifyEquipmentRemoved(Equipment equipment, string slot, InventoryItem item)
        {
            if (_world.IsApplying || equipment == null || item == null || item.item == null
                || string.IsNullOrEmpty(slot) || !UnityContainerWorld.IsShared(equipment)) return;

            string itemUid = UnityContainerWorld.ItemUid(item.item);
            string containerUid = UnityContainerWorld.ContainerUid(equipment);
            if (_world.RequireIds(itemUid, containerUid, item.item, "unequip"))
            {
                ReportContainerPosition(containerUid);
                _leases.QueueMutation("container:" + containerUid, release =>
                    _core.NotifyUnequip(itemUid, containerUid, slot, release));
            }
        }

        public void ReportEntityCells()
        {
            if (!_plugin.IsPersistentWorldSession) return;
            List<WorldEntityPosition> positions = _world.CaptureEntityPositions();
            _plugin.Presence.ReportEntityCells(positions);
            _plugin.Presence.ReportLoadedEntities("container", positions);
        }

        public void ReportLoadedEntities()
        {
            if (!_plugin.IsPersistentWorldSession) return;
            _plugin.Presence.ReportLoadedEntities("container", _world.CaptureEntityPositions());
        }

        public void RequestPublish(float delaySeconds)
        {
            ReportEntityCells();
            _core.RequestPublish(delaySeconds);
        }

        public void OnPeerEnteredWorld()
        {
            ReportEntityCells();
            _core.RequestPublish(0.75);
        }

        public void ResetSession()
        {
            _core.ResetSession();
            _world.ResetSession();
            _lastSnapshotActivity = -1f;
        }

        public void Update()
        {
            _core.Tick();
            _world.FlushDetachedOrphans();
            _spatialReportTimer += UnityEngine.Time.unscaledDeltaTime;
            if (_spatialReportTimer < 5f) return;
            _spatialReportTimer = 0f;
            // Active Unity objects can stream in/out without a mutation.
            // Re-scanning refreshes both exact cells (for moving carriers) and
            // the explicit loaded set that overrides coarse geometry.
            ReportEntityCells();
        }

        public bool HandleNetworkMessage(NetMessage msg)
        {
            if (msg.Type == "CONT_SYNC_BEGIN" || msg.Type == "CONT_SYNC"
                || msg.Type == "CONT_SYNC_END")
                _lastSnapshotActivity = UnityEngine.Time.unscaledTime;
            if (IsDelta(msg.Type))
            {
                _receivedMutationCount++;
                _log.Info("收到 " + msg.Type + " sender=" + msg.Arg(0)
                    + " item=" + msg.Arg(1) + " container=" + msg.Arg(2));
            }
            else if (msg.Type == "CONT_SYNC_END")
            {
                _log.Info("收到快照结束 sender=" + msg.Arg(0)
                    + " generation=" + msg.Arg(1));
            }
            return _core.HandleMessage(new WorldMessage(msg.Type, msg.Args));
        }

#if BZM_E2E
        internal List<SyncContainerSnapshot> CaptureDebugState()
        {
            return _world.CaptureLoadedContainers();
        }

        internal List<WorldEntityPosition> CaptureEntityPositionsForTest()
        {
            return _world.CaptureEntityPositions();
        }

        internal string MoveFirstAvailableItemForTest()
        {
            return _world.MoveFirstAvailableItem();
        }

        internal string MoveNearestAvailableItemForTest(float radius)
        {
            string moved = _world.MoveNearestAvailableItem(radius);
            string[] parts = moved.Split(',');
            if (parts.Length < 4) return moved;
            string itemUid = parts[0], sourceUid = parts[1], destinationUid = parts[2];
            int techType;
            if (!int.TryParse(parts[3], out techType)) return "";
            _leases.QueueMutation("container:" + sourceUid, release =>
                _core.NotifyTake(itemUid, sourceUid, release));
            _leases.QueueMutation("container:" + destinationUid, release =>
                _core.NotifyMove(itemUid, destinationUid, techType, release));
            return itemUid + "," + sourceUid + "," + destinationUid
                + "," + parts[4] + "," + parts[5] + "," + parts[6];
        }

        internal int ReceivedMutationCountForTest
        {
            get { return _receivedMutationCount; }
        }

        internal float LastSnapshotActivityForTest
        {
            get { return _lastSnapshotActivity; }
        }
#endif

        internal bool HasPendingRestoreWork
        {
            get { return _world.HasPendingRestoreWork; }
        }

        private void LogBeforeSend(string type, string[] args)
        {
            if (!IsDelta(type)) return;
            _log.Info("发送 " + type + " item=" + Arg(args, 0) + " target=" + Arg(args, 1));
        }

        private void ReportContainerPosition(string containerUid)
        {
            if (!_plugin.IsPersistentWorldSession) return;
            UnityEngine.Vector3 position;
            if (!_world.TryCaptureEntityPosition(containerUid, out position)) return;
            _plugin.Presence.ReportEntityCells(new List<WorldEntityPosition>
            {
                new WorldEntityPosition
                {
                    Kind = "container", Uid = containerUid, Position = position,
                },
            });
        }

        private static bool IsDelta(string type)
        {
            return type == "CONT_MOVE" || type == "CONT_TAKE"
                || type == "CONT_EQUIP" || type == "CONT_UNEQUIP";
        }

        private static string Arg(string[] args, int index)
        {
            return args != null && index >= 0 && index < args.Length ? args[index] : "";
        }
    }
}
