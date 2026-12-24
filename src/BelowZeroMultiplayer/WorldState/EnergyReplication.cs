using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using BelowZeroMultiplayer.WorldSync.Core;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    internal sealed class EnergyReplication
    {
        private readonly UnityEnergyWorld _world;
        private readonly EnergySyncCore _core;

        public EnergyReplication(Plugin plugin)
        {
            _world = new UnityEnergyWorld(plugin);
            EnergyContext context = new EnergyContext(plugin);
            _core = new EnergySyncCore(
                new ContainerSyncOptions(),
                context,
                _world,
                new EnergySink(plugin),
                new EnergyLog());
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
        public void ResetSession() { _core.ResetSession(); _world.ResetSession(); }
        public void Update() { _core.Tick(); }
        public bool HandleNetworkMessage(NetMessage msg)
        {
            return _core.HandleMessage(new WorldMessage(msg.Type, msg.Args));
        }
        public List<SyncEnergySlot> CaptureDebugState() { return _world.CaptureLoadedSlots(); }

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

        private sealed class EnergyContext : ISyncContext
        {
            private readonly Plugin _plugin;
            private long _generation;
            public EnergyContext(Plugin plugin) { _plugin = plugin; }
            public int LocalPlayerId { get { return _plugin.NetworkPlayerId; } }
            public bool CanSend { get { return _plugin.CanReplicateContainers; } }
            public bool CanPublishSnapshots { get { return _plugin.CanPublishContainerSnapshots; } }
            public bool CanAcceptMessages { get { return _plugin.CanAcceptContainerMessages; } }
            public double Now { get { return Time.unscaledTime; } }
            public string NextGeneration()
            {
                return "energy-" + Plugin.Clock.ElapsedMilliseconds.ToString(
                    CultureInfo.InvariantCulture) + "-"
                    + Interlocked.Increment(ref _generation).ToString(
                        CultureInfo.InvariantCulture);
            }
        }

        private sealed class EnergySink : IWorldMessageSink
        {
            private readonly Plugin _plugin;
            public EnergySink(Plugin plugin) { _plugin = plugin; }
            public void SendReliable(string type, params string[] args)
            {
                if (type == "ENERGY_SET" || type == "ENERGY_CLEAR")
                    EnergyLog.Write("发送 " + type + " " + string.Join(" ", args));
                _plugin.SendWorldState(type, args);
            }
        }

        private sealed class EnergyLog : ISyncLog
        {
            public void Info(string message) { Write(message); }
            public void Warning(string message)
            {
                Plugin.Log.LogWarning("BZM-ENERGY " + message);
                Write("WARN " + message);
            }

            public static void Write(string message)
            {
                Plugin.Log.LogInfo("BZM-ENERGY " + message);
                string directory = Environment.GetEnvironmentVariable("BZM_E2E_DIR");
                string role = Environment.GetEnvironmentVariable("BZM_E2E_ROLE");
                if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(role)) return;
                try
                {
                    lock (typeof(EnergyLog))
                    {
                        Directory.CreateDirectory(directory);
                        File.AppendAllText(Path.Combine(directory, "energy-" + role + ".log"),
                            DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)
                            + " " + message + "\n");
                    }
                }
                catch { }
            }
        }
    }
}
