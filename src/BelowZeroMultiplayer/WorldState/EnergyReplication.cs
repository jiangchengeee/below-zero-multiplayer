using System.Collections.Generic;
using System.Globalization;
using BelowZeroMultiplayer.WorldSync.Core;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    internal sealed class EnergyReplication
    {
        private readonly Plugin _plugin;
        private readonly UnityEnergyWorld _world;
        private readonly EnergySyncCore _core;
        private readonly PluginWorldSyncLog _log;
        private float _spatialReportTimer;

        public EnergyReplication(
            Plugin plugin, WorldLeaseReplication leases)
        {
            _plugin = plugin;
            _world = new UnityEnergyWorld(plugin);
            _log = new PluginWorldSyncLog("BZM-ENERGY", "energy");
            _core = new EnergySyncCore(
                new ContainerSyncOptions(),
                new PluginWorldSyncContext(plugin, "energy-"),
                _world,
                new LeasedEnergyMessageSink(
                    plugin, leases, LogBeforeSend),
                _log);
        }

        public void NotifyAdded(EnergyMixin mixin, InventoryItem item)
        {
            if (_world.IsApplying || mixin == null || item == null || item.item == null)
                return;
            string ownerUid;
            int index;
            if (!_world.DescribeForNotify(mixin, out ownerUid, out index)) return;
            string batteryUid = UnityContainerWorld.ItemUid(item.item);
            if (string.IsNullOrEmpty(batteryUid)) return;
            ReportSlotPosition(ownerUid, index);
            IBattery battery = item.item.GetComponent<IBattery>();
            double charge = battery != null && battery.capacity > 0f
                ? battery.charge / battery.capacity : mixin.GetBatteryChargeValue();
            _core.NotifyInstalled(ownerUid, index, batteryUid,
                (int)item.item.GetTechType(), charge);
        }

        public void NotifyRemoved(EnergyMixin mixin, InventoryItem item)
        {
            if (_world.IsApplying || mixin == null || item == null || item.item == null)
                return;
            string ownerUid;
            int index;
            if (!_world.DescribeForNotify(mixin, out ownerUid, out index)) return;
            ReportSlotPosition(ownerUid, index);
            _core.NotifyRemoved(ownerUid, index);
        }

        public void NotifyCharge(Battery battery, float newCharge)
        {
            if (_world.IsApplying || battery == null || battery.capacity <= 0f) return;
            EnergyMixin mixin = battery.GetComponentInParent<EnergyMixin>();
            Pickupable pickupable = battery.GetComponent<Pickupable>();
            if (mixin == null || pickupable == null) return;
            if (!_plugin.CanPublishAutonomousEnergyCharge(mixin)) return;
            string ownerUid;
            int index;
            if (!_world.DescribeForNotify(mixin, out ownerUid, out index)) return;
            string batteryUid = UnityContainerWorld.ItemUid(pickupable);
            if (string.IsNullOrEmpty(batteryUid)) return;
            _core.NotifyCharge(ownerUid, index, batteryUid,
                (int)pickupable.GetTechType(), newCharge / battery.capacity);
        }

        // The installed cell can live outside the EnergyMixin hierarchy.
        // Read the owned cab's actual slots on the health tick and at parking.
        internal void SampleCab(SeaTruckSegment cab, string uid)
        {
            if (!_plugin.IsPersistentWorldSession || _world.IsApplying || !cab.isMainCab) return;
            foreach (var mixin in cab.GetComponentsInChildren<EnergyMixin>(true))
            {
                if (!_world.DescribeForNotify(mixin, out string owner, out int index) || owner != uid)
                    continue;
                var cell = mixin.GetBatteryGameObject();
                var item = cell == null ? null : cell.GetComponent<Pickupable>();
                if (item == null || mixin.GetBattery() == null) continue;
                _core.NotifyCharge(owner, index, UnityContainerWorld.ItemUid(item),
                    (int)item.GetTechType(), mixin.GetBatteryChargeValue());
            }
        }

        public void ReportEntityCells()
        {
            if (!_plugin.IsPersistentWorldSession) return;
            List<WorldEntityPosition> positions = _world.CaptureEntityPositions();
            _plugin.Presence.ReportEntityCells(positions);
            _plugin.Presence.ReportLoadedEntities("energy", positions);
        }

        public void ReportLoadedEntities()
        {
            if (!_plugin.IsPersistentWorldSession) return;
            _plugin.Presence.ReportLoadedEntities("energy", _world.CaptureEntityPositions());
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
        public void Update()
        {
            _core.Tick();
            _spatialReportTimer += Time.unscaledDeltaTime;
            if (_spatialReportTimer < 5f) return;
            _spatialReportTimer = 0f;
            ReportEntityCells();
        }
        public bool HandleNetworkMessage(NetMessage msg)
        {
            return _core.HandleMessage(new WorldMessage(msg.Type, msg.Args));
        }
#if BZM_E2E
        public List<SyncEnergySlot> CaptureDebugState() { return _world.CaptureLoadedSlots(); }
        internal List<WorldEntityPosition> CaptureEntityPositionsForTest()
        {
            return _world.CaptureEntityPositions();
        }
#endif

        public void ResetSession()
        {
            _core.ResetSession();
            _world.ResetSession();
        }

#if BZM_E2E
        // Drive the install path explicitly. Autonomous charge samples belong
        // to the simulation owner and would be suppressed on the guest.
        internal string ChangeBatteryForTest()
        {
            foreach (var slot in CaptureDebugState())
            {
                if (string.IsNullOrEmpty(slot.BatteryUid) || slot.Charge < 0.35) continue;
                double charge = slot.Charge - 0.25;
                _core.NotifyInstalled(slot.OwnerUid, slot.ComponentIndex,
                    slot.BatteryUid, slot.TechType, charge);
                return slot.BatteryUid + "|" + charge.ToString("R", CultureInfo.InvariantCulture);
            }
            return "";
        }

        internal string DebugAdjustCharge(float delta)
        {
            EnergyMixin[] mixins = Resources.FindObjectsOfTypeAll<EnergyMixin>();
            for (int i = 0; i < mixins.Length; i++)
            {
                EnergyMixin mixin = mixins[i];
                string ownerUid;
                int index;
                if (!_world.DescribeForNotify(mixin, out ownerUid, out index)) continue;
                IBattery battery = mixin.GetBattery();
                if (battery == null || battery.capacity <= 0f) continue;
                float change = delta * battery.capacity;
                battery.charge = Mathf.Clamp(battery.charge + change, 0f, battery.capacity);
                return ownerUid + "|" + index + "|" + battery.charge.ToString(
                    "F2", CultureInfo.InvariantCulture);
            }
            return "";
        }
#endif

        private void LogBeforeSend(string type, string[] args)
        {
            if (type == "ENERGY_SET" || type == "ENERGY_CLEAR")
                _log.Info("发送 " + type + " " + string.Join(" ", args));
        }

        private void ReportSlotPosition(string ownerUid, int componentIndex)
        {
            if (!_plugin.IsPersistentWorldSession) return;
            UnityEngine.Vector3 position;
            if (!_world.TryCaptureEntityPosition(ownerUid, componentIndex, out position))
                return;
            _plugin.Presence.ReportEntityCells(new List<WorldEntityPosition>
            {
                new WorldEntityPosition
                {
                    Kind = "energy",
                    Uid = ownerUid + "|" + componentIndex.ToString(CultureInfo.InvariantCulture),
                    Position = position,
                },
            });
        }
    }
}
