using System;
using System.Collections.Generic;
using System.Globalization;
using BelowZeroMultiplayer.WorldSync.Core;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Persistent-world base replication. Local scans emit only changed cells;
    /// restore messages replace from the server's materialized snapshot, and
    /// live messages merge cell tombstones without touching unrelated cells.
    /// </summary>
    internal sealed class BaseReplication
    {
        private readonly Plugin _plugin;
        private readonly UnityBaseWorld _world = new UnityBaseWorld();
        private readonly WorldLeaseReplication _leases;
        private readonly Dictionary<string, BaseGeometrySnapshot> _last =
            new Dictionary<string, BaseGeometrySnapshot>(StringComparer.Ordinal);
        private readonly Dictionary<string, BaseGeometrySnapshot> _pending =
            new Dictionary<string, BaseGeometrySnapshot>(StringComparer.Ordinal);
        private float _timer;

        public BaseReplication(Plugin plugin, WorldLeaseReplication leases)
        {
            _plugin = plugin;
            _leases = leases;
        }

        public void ResetSession()
        {
            _last.Clear();
            _pending.Clear();
            _timer = 0f;
        }

        public void Update()
        {
            if (!_plugin.IsPersistentWorldSession || !_plugin.IsWorldRestoreReady)
                return;
            _timer += UnityEngine.Time.unscaledDeltaTime;
            if (_timer < 2f) return;
            _timer = 0f;
            FlushPending();

            List<BaseGeometrySnapshot> current = _world.CaptureAll();
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < current.Count; i++)
            {
                BaseGeometrySnapshot next = current[i];
                string key = next.Meta.BaseKey;
                seen.Add(key);
                BaseGeometrySnapshot previous;
                _last.TryGetValue(key, out previous);
                List<BaseCellState> changed =
                    BaseGeometryDiff.ChangedCells(previous, next);
                bool metaChanged = previous == null
                    || !previous.Meta.PlacementEquals(next.Meta)
                    || previous.Meta.ShapeX != next.Meta.ShapeX
                    || previous.Meta.ShapeY != next.Meta.ShapeY
                    || previous.Meta.ShapeZ != next.Meta.ShapeZ
                    || previous.Meta.OffsetX != next.Meta.OffsetX
                    || previous.Meta.OffsetY != next.Meta.OffsetY
                    || previous.Meta.OffsetZ != next.Meta.OffsetZ
                    || previous.Meta.AnchorX != next.Meta.AnchorX
                    || previous.Meta.AnchorY != next.Meta.AnchorY
                    || previous.Meta.AnchorZ != next.Meta.AnchorZ;
                if (!metaChanged && changed.Count == 0) continue;
                _last[key] = Clone(next);
                SendDelta(next.Meta, changed);
            }

            List<string> removed = null;
            foreach (string key in _last.Keys)
            {
                if (seen.Contains(key)) continue;
                if (removed == null) removed = new List<string>();
                removed.Add(key);
            }
            if (removed != null)
            {
                for (int i = 0; i < removed.Count; i++)
                {
                    string key = removed[i];
                    _last.Remove(key);
                    _pending.Remove(key);
                    _leases.QueueMutation("base:" + key, release =>
                    {
                        _plugin.SendWorldState("BASEGONE", key);
                        release();
                    });
                }
            }
            ReportLoadedEntities();
            ReportEntityCells();
        }

        public void ReportLoadedEntities()
        {
            if (!_plugin.IsPersistentWorldSession) return;
            List<WorldEntityPosition> samples = new List<WorldEntityPosition>();
            List<BaseGeometrySnapshot> current = _world.CaptureAll();
            for (int i = 0; i < current.Count; i++)
            {
                BaseGeometryMeta meta = current[i].Meta;
                samples.Add(new WorldEntityPosition
                {
                    Kind = "base",
                    Uid = meta.BaseKey,
                    Position = new UnityEngine.Vector3(
                        meta.PositionX, meta.PositionY, meta.PositionZ),
                    ActiveInHierarchy = true,
                });
            }
            _plugin.Presence.ReportLoadedEntities("base", samples);
        }

        public void ReportEntityCells()
        {
            if (!_plugin.IsPersistentWorldSession) return;
            List<WorldEntityPosition> samples = new List<WorldEntityPosition>();
            List<BaseGeometrySnapshot> current = _world.CaptureAll();
            for (int i = 0; i < current.Count; i++)
            {
                BaseGeometryMeta meta = current[i].Meta;
                samples.Add(new WorldEntityPosition
                {
                    Kind = "base",
                    Uid = meta.BaseKey,
                    Position = new UnityEngine.Vector3(
                        meta.PositionX, meta.PositionY, meta.PositionZ),
                    ActiveInHierarchy = true,
                });
            }
            _plugin.Presence.ReportEntityCells(samples);
        }

        public void ForgetLocalBase(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            _last.Remove(key);
            _pending.Remove(key);
            _leases.QueueMutation("base:" + key, release =>
            {
                _plugin.SendWorldState("BASEGONE", key);
                release();
            });
        }

#if BZM_E2E
        public List<BaseGeometrySnapshot> CaptureDebug()
        {
            return _world.CaptureAll();
        }
#endif

        public bool HandleNetworkMessage(NetMessage msg)
        {
            if (msg.Args == null) return false;
            if (msg.Type == "WORLD_RESTORE_BASE_DELTA")
                return ApplyRestore(msg.Args);
            if (msg.Type == "BASE_DELTA")
            {
                if (msg.Args.Length < 19) return true;
                int sender = msg.IntArg(0);
                if (_plugin.NetworkPlayerId == sender) return true;
                if (!ApplyDelta(msg.Args, 1))
                    Plugin.Log.LogWarning("BZM-BASE 无法应用实体级增量");
                return true;
            }
            if (msg.Type == "BASEGONE")
            {
                string key = msg.Arg(1);
                _last.Remove(key);
                _pending.Remove(key);
                _world.RemoveBase(key);
                return true;
            }
            return false;
        }

        private bool ApplyRestore(string[] args)
        {
            if (args == null || args.Length < 4) return true;
            bool present = args[2] == "1"
                || args[2].Equals("true", StringComparison.OrdinalIgnoreCase);
            string key = args[3];
            if (!present)
            {
                _last.Remove(key);
                _pending.Remove(key);
                _world.RemoveBase(key);
                return true;
            }
            // Restore args after world/revision/present are the same 18-field
            // BASE_DELTA shape.
            if (args.Length != 21) return true;
            string[] delta = new string[18];
            Array.Copy(args, 3, delta, 0, 18);
            if (!TryParse(delta, 0, out BaseGeometryMeta meta, out List<BaseCellState> cells))
                return false;
            BaseGeometrySnapshot snapshot = new BaseGeometrySnapshot
            {
                Meta = meta,
                Cells = cells,
            };
            bool applied = _world.ApplySnapshot(snapshot);
            if (applied)
            {
                BaseGeometrySnapshot captured = _world.CaptureByKey(meta.BaseKey);
                if (captured != null) _last[meta.BaseKey] = captured;
                _pending.Remove(meta.BaseKey);
            }
            else
            {
                _pending[meta.BaseKey] = snapshot;
                _last[meta.BaseKey] = Clone(snapshot);
            }
            return true;
        }

        private bool ApplyDelta(string[] args, int start)
        {
            if (!TryParse(args, start, out BaseGeometryMeta meta, out List<BaseCellState> cells))
                return false;
            bool applied = _world.ApplyDelta(meta, cells);
            if (applied)
            {
                BaseGeometrySnapshot captured = _world.CaptureByKey(meta.BaseKey);
                if (captured != null) _last[meta.BaseKey] = captured;
                _pending.Remove(meta.BaseKey);
                return true;
            }
            BaseGeometrySnapshot pending;
            if (!_pending.TryGetValue(meta.BaseKey, out pending))
            {
                BaseGeometrySnapshot previous;
                _last.TryGetValue(meta.BaseKey, out previous);
                pending = previous != null ? Clone(previous)
                    : new BaseGeometrySnapshot { Meta = meta.Clone() };
            }
            MergePending(pending, meta, cells);
            _pending[meta.BaseKey] = pending;
            _last[meta.BaseKey] = Clone(pending);
            return true;
        }

        private bool TryParse(
            string[] args, int start,
            out BaseGeometryMeta meta, out List<BaseCellState> cells)
        {
            meta = null;
            cells = null;
            if (args == null || start < 0 || args.Length - start != 18) return false;
            float F(int offset)
            {
                return float.Parse(args[start + offset], NumberStyles.Float,
                    CultureInfo.InvariantCulture);
            }
            int I(int offset)
            {
                return int.Parse(args[start + offset], NumberStyles.Integer,
                    CultureInfo.InvariantCulture);
            }
            try
            {
                meta = new BaseGeometryMeta
                {
                    BaseKey = args[start],
                    PositionX = F(1), PositionY = F(2), PositionZ = F(3),
                    RotationX = F(4), RotationY = F(5), RotationZ = F(6), RotationW = F(7),
                    ShapeX = I(8), ShapeY = I(9), ShapeZ = I(10),
                    OffsetX = I(11), OffsetY = I(12), OffsetZ = I(13),
                    AnchorX = I(14), AnchorY = I(15), AnchorZ = I(16),
                };
                cells = BaseGeometryCodec.Decode(UnB64(args[start + 17]));
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-BASE 解析增量失败: " + e.Message);
                return false;
            }
        }

        private void SendDelta(BaseGeometryMeta meta, List<BaseCellState> cells)
        {
            if (meta == null) return;
            string[] args = new string[18];
            args[0] = meta.BaseKey;
            args[1] = F(meta.PositionX);
            args[2] = F(meta.PositionY);
            args[3] = F(meta.PositionZ);
            args[4] = F(meta.RotationX);
            args[5] = F(meta.RotationY);
            args[6] = F(meta.RotationZ);
            args[7] = F(meta.RotationW);
            args[8] = meta.ShapeX.ToString(CultureInfo.InvariantCulture);
            args[9] = meta.ShapeY.ToString(CultureInfo.InvariantCulture);
            args[10] = meta.ShapeZ.ToString(CultureInfo.InvariantCulture);
            args[11] = meta.OffsetX.ToString(CultureInfo.InvariantCulture);
            args[12] = meta.OffsetY.ToString(CultureInfo.InvariantCulture);
            args[13] = meta.OffsetZ.ToString(CultureInfo.InvariantCulture);
            args[14] = meta.AnchorX.ToString(CultureInfo.InvariantCulture);
            args[15] = meta.AnchorY.ToString(CultureInfo.InvariantCulture);
            args[16] = meta.AnchorZ.ToString(CultureInfo.InvariantCulture);
            args[17] = BaseGeometryCodec.EncodeBase64(cells);
            _leases.QueueMutation("base:" + meta.BaseKey, release =>
            {
                _plugin.SendWorldState("BASE_DELTA", args);
                release();
            });
        }

        private void FlushPending()
        {
            if (_pending.Count == 0) return;
            List<string> ready = null;
            List<string> keys = new List<string>(_pending.Keys);
            for (int i = 0; i < keys.Count; i++)
            {
                if (!_world.ApplySnapshot(_pending[keys[i]])) continue;
                if (ready == null) ready = new List<string>();
                ready.Add(keys[i]);
            }
            if (ready == null) return;
            for (int i = 0; i < ready.Count; i++)
            {
                string key = ready[i];
                _pending.Remove(key);
                BaseGeometrySnapshot captured = _world.CaptureByKey(key);
                if (captured != null) _last[key] = captured;
            }
        }

        private static void MergePending(
            BaseGeometrySnapshot snapshot, BaseGeometryMeta meta, List<BaseCellState> cells)
        {
            snapshot.Meta = meta.Clone();
            Dictionary<string, BaseCellState> byKey =
                new Dictionary<string, BaseCellState>(StringComparer.Ordinal);
            for (int i = 0; i < snapshot.Cells.Count; i++)
                if (snapshot.Cells[i] != null) byKey[snapshot.Cells[i].Key] = snapshot.Cells[i];
            for (int i = 0; i < cells.Count; i++)
                byKey[cells[i].Key] = cells[i].Clone();
            snapshot.Cells.Clear();
            snapshot.Cells.AddRange(byKey.Values);
        }

        private static BaseGeometrySnapshot Clone(BaseGeometrySnapshot source)
        {
            BaseGeometrySnapshot result = new BaseGeometrySnapshot
            {
                Meta = source.Meta != null ? source.Meta.Clone() : null,
            };
            for (int i = 0; i < source.Cells.Count; i++)
                if (source.Cells[i] != null) result.Cells.Add(source.Cells[i].Clone());
            return result;
        }

        private static string F(float value)
        {
            return value.ToString("R", CultureInfo.InvariantCulture);
        }

        private static byte[] UnB64(string value)
        {
            string standard = value.Replace('-', '+').Replace('_', '/');
            standard += new string('=', (4 - standard.Length % 4) % 4);
            return Convert.FromBase64String(standard);
        }
    }
}
