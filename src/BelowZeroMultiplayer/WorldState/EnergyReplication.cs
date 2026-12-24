using System.Collections.Generic;
using System.Globalization;
using BelowZeroMultiplayer.WorldSync.Core;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    internal sealed class EnergyReplication
    {
        private readonly UnityEnergyWorld _world;
        private readonly EnergySyncCore _core;
        private readonly PluginWorldSyncLog _log;

        public EnergyReplication(Plugin plugin)
        {
            _world = new UnityEnergyWorld(plugin);
            _log = new PluginWorldSyncLog("BZM-ENERGY", "energy");
            _core = new EnergySyncCore(
                new ContainerSyncOptions(),
                new PluginWorldSyncContext(plugin, "energy-"),
                _world,
                new PluginWorldMessageSink(plugin, LogBeforeSend),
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
            _core.NotifyRemoved(ownerUid, index);
        }

        public void NotifyCharge(Battery battery, float newCharge)
        {
            if (_world.IsApplying || battery == null || battery.capacity <= 0f) return;
            EnergyMixin mixin = battery.GetComponentInParent<EnergyMixin>();
            Pickupable pickupable = battery.GetComponent<Pickupable>();
            if (mixin == null || pickupable == null) return;
            string ownerUid;
            int index;
            if (!_world.DescribeForNotify(mixin, out ownerUid, out index)) return;
            string batteryUid = UnityContainerWorld.ItemUid(pickupable);
            if (string.IsNullOrEmpty(batteryUid)) return;
            _core.NotifyCharge(ownerUid, index, batteryUid,
                (int)pickupable.GetTechType(), newCharge / battery.capacity);
        }

        public void RequestPublish(float delaySeconds) { _core.RequestPublish(delaySeconds); }
        public void OnPeerEnteredWorld() { _core.RequestPublish(0.75); }
        public void Update() { _core.Tick(); }
        public bool HandleNetworkMessage(NetMessage msg)
        {
            return _core.HandleMessage(new WorldMessage(msg.Type, msg.Args));
        }
        public List<SyncEnergySlot> CaptureDebugState() { return _world.CaptureLoadedSlots(); }

        public void ResetSession()
        {
            _core.ResetSession();
            _world.ResetSession();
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

        private void LogBeforeSend(string type, string[] args)
        {
            if (type == "ENERGY_SET" || type == "ENERGY_CLEAR")
                _log.Info("发送 " + type + " " + string.Join(" ", args));
        }
    }
}
