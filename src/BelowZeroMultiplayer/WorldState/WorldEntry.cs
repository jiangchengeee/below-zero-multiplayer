using UnityEngine;

namespace BelowZeroMultiplayer
{
    internal sealed class WorldEntry
    {
        private readonly Plugin _host;

        internal WorldEntry(Plugin host)
        {
            _host = host;
        }

        private volatile bool _announced;
        internal bool Announced => _announced;
        internal bool RestoreReady { get; private set; }
        internal float RestoredAt { get; private set; }

        internal void ReportPresence()
        {
            if (_host.Connection == null || !_host.IsPersistentWorldSession) return;
            var world = _host.Session;
            world.Bases.ReportLoadedEntities();
            world.Containers.ReportLoadedEntities();
            world.Energy.ReportLoadedEntities();
            _host.Bases.ReportActiveArtifactPresence();
        }

        internal void Restored(string worldId)
        {
            var lobby = _host.Lobby;
            if (lobby == null || !lobby.IsInWorldSession || lobby.WorldSessionId != worldId) return;

            // A restore supersedes any local predictions made while it was in flight.
            var world = _host.Session;
            world.Leases.ResetSession();
            RestoreReady = true;
            world.Topology.OnRestoreComplete();
            RestoredAt = Time.unscaledTime;
            _announced = false;
            world.Containers.ReportEntityCells();
            world.Energy.ReportEntityCells();
            world.Bases.ReportEntityCells();
            world.PlayerState.OnWorldRestoreComplete();
        }

        internal void TryAnnounce()
        {
            if (_announced) return;
            var net = _host.Connection;
            var lobby = _host.Lobby;
            if (net == null || net.PlayerId == 0 || lobby == null || !lobby.HasActiveSession) return;
            if (lobby.IsInWorldSession && !RestoreReady) return;
            if (Player.main == null || WaitScreen.IsWaiting || !_host.SpawnReady()) return;
            if (lobby.IsInWorldSession && Time.unscaledTime - RestoredAt < 3f) return;

            // Send the resolved cabin pose before allowing the background sender to run.
            var first = _host.Positions.CaptureFirst();
            net.SendReliable("INWORLD");
            net.SendReliable("POS", first.Args(net.PlayerId));
            _host.RequestFullAnimation();
            _announced = true;
            _host.Session.Containers.RequestPublish(0.25f);
            _host.Session.Energy.RequestPublish(0.25f);
            Plugin.Log.LogInfo("BZM: 进入世界 → 发 INWORLD");
        }

        // A transport reconnect resets replication services without discarding the
        // world entry state. Only leaving the world clears these queues and flags.
        internal void LeaveWorld()
        {
            _announced = false;
            _host.Positions.ClearHost();
            _host.Peers.ClearSamples();
            _host.Positions.Clear();
            RestoreReady = false;
            _host.ResetReplications();
        }
    }
}
