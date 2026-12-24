using System.Threading;
using System.Collections.Generic;
using System;
using System.Globalization;
using System.IO;
using BelowZeroMultiplayer.WorldSync.Core;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Connects the Unity-independent ContainerSyncCore to the running plugin.
    /// Protocol rules and ordering live in WorldSync.Core; game mutations live
    /// in UnityContainerWorld.
    /// </summary>
    internal sealed class ContainerReplication
    {
        private readonly UnityContainerWorld _world;
        private readonly ContainerSyncCore _core;

        public ContainerReplication(Plugin plugin)
        {
            _world = new UnityContainerWorld(plugin);
            PluginSyncContext context = new PluginSyncContext(plugin);
            _core = new ContainerSyncCore(
                new ContainerSyncOptions(),
                context,
                _world,
                new PluginMessageSink(plugin),
                new PluginSyncLog());
        }

        public void NotifyItemsContainerAdded(ItemsContainer container, InventoryItem item)
        {
            if (_world.IsApplying || container == null || item == null || item.item == null
                || !UnityContainerWorld.IsShared(container)) return;

            string itemUid = UnityContainerWorld.ItemUid(item.item);
            string containerUid = UnityContainerWorld.ContainerUid(container);
            if (_world.RequireIds(itemUid, containerUid, item.item, "add"))
                _core.NotifyMove(itemUid, containerUid, (int)item.item.GetTechType());
        }

        public void NotifyItemsContainerRemoved(ItemsContainer container, InventoryItem item)
        {
            if (_world.IsApplying || container == null || item == null || item.item == null
                || !UnityContainerWorld.IsShared(container)) return;

            string itemUid = UnityContainerWorld.ItemUid(item.item);
            string containerUid = UnityContainerWorld.ContainerUid(container);
            if (_world.RequireIds(itemUid, containerUid, item.item, "remove"))
                _core.NotifyTake(itemUid, containerUid);
        }

        public void NotifyEquipmentAdded(Equipment equipment, string slot, InventoryItem item)
        {
            if (_world.IsApplying || equipment == null || item == null || item.item == null
                || string.IsNullOrEmpty(slot) || !UnityContainerWorld.IsShared(equipment)) return;

            string itemUid = UnityContainerWorld.ItemUid(item.item);
            string containerUid = UnityContainerWorld.ContainerUid(equipment);
            if (_world.RequireIds(itemUid, containerUid, item.item, "equip"))
                _core.NotifyEquip(itemUid, containerUid, (int)item.item.GetTechType(), slot);
        }

        public void NotifyEquipmentRemoved(Equipment equipment, string slot, InventoryItem item)
        {
            if (_world.IsApplying || equipment == null || item == null || item.item == null
                || string.IsNullOrEmpty(slot) || !UnityContainerWorld.IsShared(equipment)) return;

            string itemUid = UnityContainerWorld.ItemUid(item.item);
            string containerUid = UnityContainerWorld.ContainerUid(equipment);
            if (_world.RequireIds(itemUid, containerUid, item.item, "unequip"))
                _core.NotifyUnequip(itemUid, containerUid, slot);
        }

        public void RequestPublish(float delaySeconds)
        {
            _core.RequestPublish(delaySeconds);
        }

        public void OnPeerEnteredWorld()
        {
            _core.RequestPublish(0.75);
        }

        public void ResetSession()
        {
            _core.ResetSession();
            _world.ResetSession();
        }

        public void Update()
        {
            _core.Tick();
        }

        public bool HandleNetworkMessage(NetMessage msg)
        {
            if (msg.Type == "CONT_MOVE" || msg.Type == "CONT_TAKE"
                || msg.Type == "CONT_EQUIP" || msg.Type == "CONT_UNEQUIP")
            {
                PluginSyncLog.Write(false, "收到 " + msg.Type + " sender=" + msg.Arg(0)
                    + " item=" + msg.Arg(1) + " container=" + msg.Arg(2));
            }
            else if (msg.Type == "CONT_SYNC_END")
            {
                PluginSyncLog.Write(false, "收到快照结束 sender=" + msg.Arg(0)
                    + " generation=" + msg.Arg(1));
            }
            return _core.HandleMessage(new WorldMessage(msg.Type, msg.Args));
        }

        internal List<SyncContainerSnapshot> CaptureDebugState()
        {
            return _world.CaptureLoadedContainers();
        }

        internal string MoveFirstAvailableItemForTest()
        {
            return _world.MoveFirstAvailableItem();
        }

        private sealed class PluginSyncContext : ISyncContext
        {
            private readonly Plugin _plugin;
            private long _generation;

            public PluginSyncContext(Plugin plugin) { _plugin = plugin; }
            public int LocalPlayerId
            {
                get { return _plugin.NetworkPlayerId; }
            }
            public bool CanSend { get { return _plugin.CanReplicateContainers; } }
            public bool CanPublishSnapshots { get { return _plugin.CanPublishContainerSnapshots; } }
            public bool CanAcceptMessages { get { return _plugin.CanAcceptContainerMessages; } }
            public double Now { get { return Time.unscaledTime; } }

            public string NextGeneration()
            {
                long sequence = Interlocked.Increment(ref _generation);
                return Plugin.Clock.ElapsedMilliseconds.ToString()
                    + "-" + sequence.ToString();
            }
        }

        private sealed class PluginMessageSink : IWorldMessageSink
        {
            private readonly Plugin _plugin;
            public PluginMessageSink(Plugin plugin) { _plugin = plugin; }
            public void SendReliable(string type, params string[] args)
            {
                if (type == "CONT_MOVE" || type == "CONT_TAKE"
                    || type == "CONT_EQUIP" || type == "CONT_UNEQUIP")
                {
                    PluginSyncLog.Write(false, "发送 " + type + " item="
                        + (args.Length > 0 ? args[0] : "") + " target="
                        + (args.Length > 1 ? args[1] : ""));
                }
                _plugin.SendWorldState(type, args);
            }
        }

        private sealed class PluginSyncLog : ISyncLog
        {
            public void Info(string message)
            {
                Write(false, message);
            }

            public void Warning(string message)
            {
                Write(true, message);
            }

            internal static void Write(bool warning, string message)
            {
                if (warning) Plugin.Log.LogWarning("BZM-WORLD " + message);
                else Plugin.Log.LogInfo("BZM-WORLD " + message);

                string directory = Environment.GetEnvironmentVariable("BZM_E2E_DIR");
                string role = Environment.GetEnvironmentVariable("BZM_E2E_ROLE");
                if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(role)) return;
                try
                {
                    lock (typeof(PluginSyncLog))
                    {
                        Directory.CreateDirectory(directory);
                        string path = Path.Combine(directory, "world-" + role + ".log");
                        File.AppendAllText(path, DateTime.Now.ToString(
                            "HH:mm:ss.fff", CultureInfo.InvariantCulture)
                            + (warning ? " WARN " : " INFO ") + message + "\n");
                    }
                }
                catch { }
            }
        }
    }
}
