using System;
using System.Collections.Generic;
using System.Globalization;
using BelowZeroMultiplayer.WorldState;

namespace BelowZeroMultiplayer
{
    internal sealed class WorldPresence
    {
        private readonly Plugin _host;

        internal WorldPresence(Plugin host)
        {
            _host = host;
        }

        private readonly Dictionary<string, string> _lastLoadedPresence =
            new Dictionary<string, string>(StringComparer.Ordinal);

        internal void ReportEntityCells(IList<WorldEntityPosition> positions)
        {
            if (!_host.IsPersistentWorldSession || _host.Connection == null || positions == null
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
                    if (args != null) _host.Connection.SendReliable("ENTITY_CELLS", args.ToArray());
                    currentKind = sample.Kind;
                    args = new List<string>(33) { currentKind };
                }
                args.Add(sample.Uid);
                args.Add(sample.Position.x.ToString("R", CultureInfo.InvariantCulture));
                args.Add(sample.Position.y.ToString("R", CultureInfo.InvariantCulture));
                args.Add(sample.Position.z.ToString("R", CultureInfo.InvariantCulture));
            }
            if (args != null && args.Count > 1)
                _host.Connection.SendReliable("ENTITY_CELLS", args.ToArray());
        }

        /// <summary>
        /// Reports the complete active/loaded set for one spatial entity kind.
        /// Each adapter owns exactly one kind so reports can never overwrite
        /// another adapter's presence. Unlike ENTITY_CELLS this is authoritative
        /// presence: Unity can keep a far base/time-capsule active beyond the
        /// player's coarse cell, and the server must still deliver its deltas.
        /// </summary>
        internal void ReportLoadedEntities(
            string kind, IList<WorldEntityPosition> positions)
        {
            if (!_host.IsPersistentWorldSession || _host.Connection == null || !_host.Connection.Connected
                || _host.Connection.PlayerId == 0)
                return;
            if (kind != "container" && kind != "energy" && kind != "base"
                && kind != "ghost" && kind != "baseruntime" && kind != "fire"
                && kind != "creature" && kind != "vehicle" && kind != "worlditem"
                && kind != "basemachine")
                throw new ArgumentException("Unsupported loaded entity kind.", nameof(kind));

            SortedSet<string> active = new SortedSet<string>(StringComparer.Ordinal);
            if (positions != null)
            {
                for (int i = 0; i < positions.Count; i++)
                {
                    WorldEntityPosition sample = positions[i];
                    if (sample == null || !sample.ReportAsLoaded
                        || string.IsNullOrEmpty(sample.Uid)
                        || sample.Kind != kind) continue;
                    active.Add(sample.Uid);
                }
            }
            if (active.Count > 512)
            {
                Plugin.Log.LogWarning("BZM: " + kind
                    + " 激活对象超过 512，跳过完整 presence 上报");
                return;
            }
            string signature = _host.Connection.PlayerId.ToString(CultureInfo.InvariantCulture)
                + "\n" + string.Join("\n", active);
            string previous;
            if (_lastLoadedPresence.TryGetValue(kind, out previous)
                && previous == signature)
                return;

            string[] args = new string[active.Count + 1];
            args[0] = kind;
            int index = 1;
            foreach (string uid in active) args[index++] = uid;
            _host.Connection.SendReliable("ENTITY_LOADED", args);
            _lastLoadedPresence[kind] = signature;
            Plugin.Log.LogInfo("BZM: ENTITY_LOADED " + kind + " active=" + active.Count);
        }

        internal void ReportLoadedArtifacts(string kind, IEnumerable<string> uids)
        {
            if (!_host.IsPersistentWorldSession || _host.Connection == null || !_host.Connection.Connected
                || _host.Connection.PlayerId == 0) return;
            SortedSet<string> sorted = new SortedSet<string>(StringComparer.Ordinal);
            if (uids != null)
            {
                foreach (string uid in uids)
                {
                    if (!string.IsNullOrEmpty(uid)) sorted.Add(uid);
                }
            }
            if (sorted.Count > 512) return;
            string signature = _host.Connection.PlayerId.ToString(CultureInfo.InvariantCulture)
                + "\n" + string.Join("\n", sorted);
            string previous;
            if (_lastLoadedPresence.TryGetValue(kind, out previous)
                && previous == signature) return;
            string[] args = new string[sorted.Count + 1];
            args[0] = kind;
            int index = 1;
            foreach (string uid in sorted) args[index++] = uid;
            _host.Connection.SendReliable("ENTITY_LOADED", args);
            _lastLoadedPresence[kind] = signature;
            Plugin.Log.LogInfo("BZM: ENTITY_LOADED " + kind + " active=" + sorted.Count);
        }

        internal void ResetLoadedPresenceCache()
        {
            _lastLoadedPresence.Clear();
        }
    }
}
