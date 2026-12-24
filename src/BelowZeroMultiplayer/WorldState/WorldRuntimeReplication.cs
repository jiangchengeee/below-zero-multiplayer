using System.Collections.Generic;
using BelowZeroMultiplayer.WorldSync.Core;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>Plugin bridge for host-authoritative runtime/progress maps.</summary>
    internal sealed class WorldRuntimeReplication
    {
        private readonly UnityWorldRuntime _world;
        private readonly ReplicatedMapSyncCore _core;

        public WorldRuntimeReplication(Plugin plugin)
        {
            _world = new UnityWorldRuntime();
            RuntimeContext context = new RuntimeContext(plugin);
            _core = new ReplicatedMapSyncCore(
                context,
                _world,
                new RuntimeSink(plugin),
                null,
                new MapSyncDomain(UnityWorldRuntime.TimeDomain, false),
                new MapSyncDomain(UnityWorldRuntime.BaseDomain, false),
                new MapSyncDomain(UnityWorldRuntime.FireDomain, true),
                new MapSyncDomain(UnityWorldRuntime.CreatureDomain, false),
                new MapSyncDomain(UnityWorldRuntime.KnownTechDomain, true),
                new MapSyncDomain(UnityWorldRuntime.StoryGoalDomain, true),
                new MapSyncDomain(UnityWorldRuntime.PdaLogDomain, true),
                new MapSyncDomain(UnityWorldRuntime.EncyclopediaDomain, true));
        }

        public void Update()
        {
            _core.Tick();
            _world.FlushPending();
        }

        public void OnPeerEnteredWorld() { _core.PublishFull(); }
        public void ResetSession() { _core.ResetSession(); _world.ResetSession(); }
        public bool HandleNetworkMessage(NetMessage msg)
        {
            return _core.HandleMessage(new WorldMessage(msg.Type, msg.Args));
        }

        public Dictionary<string, string> CaptureDebug(string domain)
        {
            return _world.ReadDomain(domain);
        }

        public string DebugAdvanceTime(double seconds)
        {
            DayNightCycle cycle = DayNightCycle.main;
            if (cycle == null) return "";
            double before = cycle.timePassedAsDouble;
            cycle.timePassedAsDouble = before + seconds;
            return before.ToString("R", System.Globalization.CultureInfo.InvariantCulture)
                + "|" + cycle.timePassedAsDouble.ToString(
                    "R", System.Globalization.CultureInfo.InvariantCulture);
        }

        public string DebugPulseBasePower()
        {
            BasePowerRelay[] relays =
                Resources.FindObjectsOfTypeAll<BasePowerRelay>();
            for (int i = 0; i < relays.Length; i++)
            {
                BasePowerRelay relay = relays[i];
                if (relay == null || relay.GetMaxPower() <= 0f) continue;
                float before = relay.GetPower();
                float delta = -UnityEngine.Mathf.Min(10f, relay.GetMaxPower() * 0.1f);
                float modified;
                relay.ModifyPower(delta, out modified);
                if (UnityEngine.Mathf.Abs(modified) > 0.01f)
                    return before.ToString("R", System.Globalization.CultureInfo.InvariantCulture)
                        + "|" + relay.GetPower().ToString(
                            "R", System.Globalization.CultureInfo.InvariantCulture);
            }
            return "";
        }

        private sealed class RuntimeContext : ISyncContext
        {
            private readonly Plugin _plugin;
            public RuntimeContext(Plugin plugin) { _plugin = plugin; }
            public int LocalPlayerId { get { return _plugin.NetworkPlayerId; } }
            public bool CanSend { get { return _plugin.CanReplicateContainers; } }
            public bool CanPublishSnapshots { get { return _plugin.CanPublishContainerSnapshots; } }
            public bool CanAcceptMessages { get { return _plugin.CanAcceptContainerMessages; } }
            public double Now { get { return Time.unscaledTime; } }
            public string NextGeneration() { return ""; }
        }

        private sealed class RuntimeSink : IWorldMessageSink
        {
            private readonly Plugin _plugin;
            public RuntimeSink(Plugin plugin) { _plugin = plugin; }
            public void SendReliable(string type, params string[] args)
            {
                _plugin.SendWorldState(type, args);
            }
        }
    }
}
