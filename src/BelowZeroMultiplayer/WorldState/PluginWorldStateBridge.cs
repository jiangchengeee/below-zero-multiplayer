using System;
using System.Globalization;
#if BZM_E2E
using System.IO;
#endif
using System.Threading;
using BelowZeroMultiplayer.WorldSync.Core;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Shared plugin-to-Core bridge. Domain modules provide their own world
    /// adapter; connection state, clock, generation and E2E logging stay here.
    /// </summary>
    internal sealed class PluginWorldSyncContext : ISyncContext
    {
        private readonly Plugin _plugin;
        private readonly string _generationPrefix;
        private long _generation;

        public PluginWorldSyncContext(Plugin plugin, string generationPrefix)
        {
            _plugin = plugin;
            _generationPrefix = generationPrefix ?? "";
        }

        public int LocalPlayerId { get { return _plugin.NetworkPlayerId; } }
        public bool CanSend { get { return _plugin.CanSendWorldState; } }
        public bool CanPublishSnapshots { get { return _plugin.CanAuthorWorldState; } }
        public bool CanAcceptMessages { get { return _plugin.CanAcceptWorldStateMessages; } }
        public double Now { get { return Time.unscaledTime; } }

        public string NextGeneration()
        {
            long sequence = Interlocked.Increment(ref _generation);
            return _generationPrefix
                + Plugin.Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)
                + "-" + sequence.ToString(CultureInfo.InvariantCulture);
        }
    }

    internal sealed class PluginWorldMessageSink : IWorldMessageSink
    {
        private readonly Plugin _plugin;
        private readonly Action<string, string[]> _beforeSend;

        public PluginWorldMessageSink(Plugin plugin,
            Action<string, string[]> beforeSend = null)
        {
            _plugin = plugin;
            _beforeSend = beforeSend;
        }

        public void SendReliable(string type, params string[] args)
        {
            if (_beforeSend != null) _beforeSend(type, args);
            _plugin.SendWorldState(type, args);
        }
    }

    /// <summary>
    /// Battery slot Set/Clear is a shared-resource mutation. Structural
    /// changes and repeated charge updates are serialized under the owning
    /// EnergyMixin's World lease; snapshot control remains unleased because
    /// only the current coordinator may publish it.
    /// </summary>
    internal sealed class LeasedEnergyMessageSink : IWorldMessageSink
    {
        private readonly Plugin _plugin;
        private readonly WorldLeaseReplication _leases;
        private readonly Action<string, string[]> _beforeSend;

        public LeasedEnergyMessageSink(
            Plugin plugin, WorldLeaseReplication leases,
            Action<string, string[]> beforeSend = null)
        {
            _plugin = plugin;
            _leases = leases;
            _beforeSend = beforeSend;
        }

        public void SendReliable(string type, params string[] args)
        {
            bool mutation = (type == "ENERGY_SET" || type == "ENERGY_CLEAR")
                && args != null && args.Length > 0
                && !string.IsNullOrEmpty(args[0]);
            if (!_plugin.IsPersistentWorldSession || !mutation)
            {
                if (_beforeSend != null) _beforeSend(type, args);
                _plugin.SendWorldState(type, args);
                return;
            }

            string entity = "energy:" + args[0];
            _leases.QueueMutation(entity, delegate(Action release)
            {
                if (_beforeSend != null) _beforeSend(type, args);
                _plugin.SendWorldState(type, args);
                release();
            });
        }
    }

    /// <summary>Per-domain log; E2E builds additionally write isolated files.</summary>
    internal sealed class PluginWorldSyncLog : ISyncLog
    {
        private readonly string _category;
        private readonly string _fileTag;

        public PluginWorldSyncLog(string category, string fileTag)
        {
            _category = category;
            _fileTag = fileTag;
        }

        public void Info(string message) { Write(false, message); }
        public void Warning(string message) { Write(true, message); }

        public void Write(bool warning, string message)
        {
            string line = _category + " " + message;
            if (warning) Plugin.Log.LogWarning(line);
            else Plugin.Log.LogInfo(line);

#if BZM_E2E
            string directory = Environment.GetEnvironmentVariable("BZM_E2E_DIR");
            string role = Environment.GetEnvironmentVariable("BZM_E2E_ROLE");
            if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(role)) return;
            try
            {
                lock (typeof(PluginWorldSyncLog))
                {
                    Directory.CreateDirectory(directory);
                    File.AppendAllText(
                        Path.Combine(directory, _fileTag + "-" + role + ".log"),
                        DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)
                        + (warning ? " WARN " : " INFO ") + message + "\n");
                }
            }
            catch { }
#endif
        }
    }
}
