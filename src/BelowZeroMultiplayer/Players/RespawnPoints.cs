using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    internal sealed class RespawnPoints
    {
        private readonly Plugin _host;

        internal RespawnPoints(Plugin host)
        {
            _host = host;
        }

        private readonly Dictionary<int, Vector3> _remoteRespawn = new Dictionary<int, Vector3>();
        private readonly Dictionary<int, float> _remoteRespawnAt = new Dictionary<int, float>();
        private float _respawnSendAt;

        internal void PollRespawnPoint()
        {
            if (_host.Connection == null || _host.Connection.PlayerId == 0) return;
            if (Time.unscaledTime < _respawnSendAt) return;
            _respawnSendAt = Time.unscaledTime + 1f;
            Player p = Player.main;
            if (p == null) return;
            Vector3 rp;
            try { rp = p.GetRespawnPosition(); } catch { return; }
            if (rp.sqrMagnitude < 0.001f) return;

            // 没有“床/复活舱”时 GetRespawnPosition() 会退到剧情检查点（海面上的点）→ 不能当床位用！
            bool hasBed = false;
            try
            {
                var mi = typeof(Player).GetMethod("GetRespawnInterior",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (mi != null)
                {
                    object o = mi.Invoke(p, null);
                    hasBed = o != null && !(o is UnityEngine.Object && (UnityEngine.Object)o == null);
                }
            }
            catch { }
            _host.Connection.Send("RESPAWN",
                rp.x.ToString("F1", CultureInfo.InvariantCulture),
                rp.y.ToString("F1", CultureInfo.InvariantCulture),
                rp.z.ToString("F1", CultureInfo.InvariantCulture),
                hasBed ? "1" : "0");
        }

        internal void OnRespawn(NetMessage msg)
        {
            if (msg.Args.Length < 5) return;
            int id = msg.IntArg(0);
            if (_host.Connection != null && id == _host.Connection.PlayerId) return;
            // GetRespawnPosition() 在没有床/复活舱时会返回剧情检查点。
            // PollRespawnPoint() 已用第 4 个参数明确区分，不能把 hasBed=0
            // 的点写进“房主床位”缓存，否则加入者会被传到固定的海面检查点。
            if (msg.Arg(4) != "1")
            {
                _remoteRespawn.Remove(id);
                _remoteRespawnAt.Remove(id);
                return;
            }
            _remoteRespawn[id] = new Vector3(Plugin.ParseFloat(msg.Arg(1)), Plugin.ParseFloat(msg.Arg(2)), Plugin.ParseFloat(msg.Arg(3)));
            _remoteRespawnAt[id] = Time.unscaledTime;
        }

        /// <summary>海蛟号整列最前面那节（跟 SeaTruckSegment.GetFirstSegment 一样的走法：朝 front 找 isFrontConnected==false）。</summary>
        internal static SeaTruckSegment SeatruckFirstSegment(SeaTruckSegment s)
        {
            int guard = 0;
            while (s != null && guard++ < 64)
            {
                bool frontConnected = s.isFrontConnected;
                if (!frontConnected) return s;
                SeaTruckConnection fc = s.frontConnection;
                SeaTruckConnection conn = fc != null ? fc.GetConnection() : null;
                if (conn == null) return s;
                s = conn.truckSegment;
            }
            return s;
        }

        /// <summary>找一个“复活点正好在这个坐标”的 interior（海蛟号段 / 基地 / 救生舱）。</summary>        /// <summary>找一个“复活点正好在这个坐标”的 interior（海蛟号段 / 基地 / 救生舱）。</summary>
        internal static IInteriorSpace FindInteriorForRespawnPoint(Vector3 rpPos)
        {
            if (rpPos.sqrMagnitude < 0.001f) return null;
            try
            {
                MonoBehaviour[] all = Resources.FindObjectsOfTypeAll<MonoBehaviour>();
                for (int i = 0; i < all.Length; i++)
                {
                    MonoBehaviour m = all[i];
                    if (m == null) continue;
                    if (!m.gameObject.scene.IsValid()) continue;
                    IInteriorSpace intr = m as IInteriorSpace;
                    if (intr == null) continue;
                    try
                    {
                        RespawnPoint rp = intr.GetRespawnPoint();
                        if (rp == null) continue;
                        if ((rp.GetSpawnPosition() - rpPos).sqrMagnitude < 4f) return intr;
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        /// <summary>在房主（海蛟号里的座位）周围找一个“没有碰撞体”的最近点当出生点。</summary>        /// <summary>在房主（海蛟号里的座位）周围找一个“没有碰撞体”的最近点当出生点。</summary>
        internal static bool FindSafeSpawnPointNear(Vector3 center, float yaw, out Vector3 result)
        {
            result = center;
            float[] angles = { 90f, -90f, 0f, 180f, 45f, -45f, 135f, -135f };
            float[] dists = { 1.6f, 2.4f, 3.2f, 4.2f };
            for (int di = 0; di < dists.Length; di++)
            {
                for (int ai = 0; ai < angles.Length; ai++)
                {
                    Quaternion r = Quaternion.Euler(0f, yaw + angles[ai], 0f);
                    Vector3 cand = center + r * Vector3.forward * dists[di];
                    if (IsSpawnPointClear(cand))
                    {
                        result = cand;
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool IsSpawnPointClear(Vector3 pos)
        {
            try
            {
                Collider[] hits = Physics.OverlapSphere(pos, 0.5f, ~0, QueryTriggerInteraction.Ignore);
                for (int i = 0; i < hits.Length; i++)
                {
                    Collider c = hits[i];
                    if (c == null) continue;
                    if (c.GetComponentInParent<Player>() != null) continue;
                    return false;
                }
                return true;
            }
            catch { return false; }
        }

        // 玩家在哪个车厢里会影响出生点和远程座位 IK；拓扑本身由
        // SeaTruckTopologyReplication 经专用 lease 实时同步，不再冻结结构。
        private readonly Dictionary<int, string> _remoteTruckIn = new Dictionary<int, string>();
        private float _truckInSendAt;

        private string GetLocalTruckInUid()
        {
            SeaTruckSegment cabin = Plugin.LocalCabin();
            return cabin == null ? "-" : Plugin.UidOf(cabin.transform);
        }

        internal void PollTruckInside()
        {
            if (_host.Connection == null || _host.Connection.PlayerId == 0) return;
            if (Time.unscaledTime < _truckInSendAt) return;
            _truckInSendAt = Time.unscaledTime + 1f;
            _host.Connection.Send("TRUCK_IN", GetLocalTruckInUid());
        }

        internal void OnTruckIn(NetMessage msg)
        {
            if (msg.Args.Length < 2) return;
            int id = msg.IntArg(0);
            if (_host.Connection != null && id == _host.Connection.PlayerId) return;
            string uid = msg.Arg(1);
            if (string.IsNullOrEmpty(uid) || uid == "-")
            {
                _remoteTruckIn.Remove(id);
            }
            else
            {
                _remoteTruckIn[id] = uid;
            }
        }

        internal void ResetScene()
        {
            _remoteTruckIn.Clear();
            _remoteRespawn.Clear();
            _remoteRespawnAt.Clear();
        }

        internal bool TryPoint(int id, out Vector3 point) => _remoteRespawn.TryGetValue(id, out point);
        internal bool TryTime(int id, out float time) => _remoteRespawnAt.TryGetValue(id, out time);
        internal bool TryCabin(int id, out string cabin) => _remoteTruckIn.TryGetValue(id, out cabin);
        internal bool HasCabin(int id) => _remoteTruckIn.ContainsKey(id);
    }
}
