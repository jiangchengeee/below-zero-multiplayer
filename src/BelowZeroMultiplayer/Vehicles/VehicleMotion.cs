using System;
using System.Collections.Generic;
using System.Globalization;
using BelowZeroMultiplayer.WorldState;
using BelowZeroMultiplayer.WorldSync.Core;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    internal sealed class VehicleMotion
    {
        private readonly Plugin _host;

        internal VehicleMotion(Plugin host)
        {
            _host = host;
        }

        internal SeaTruckSegment FindTruckSegmentByUid(string uid)
        {
            if (string.IsNullOrEmpty(uid) || _truckSegCache == null) return null;
            for (int i = 0; i < _truckSegCache.Length; i++)
            {
                SeaTruckSegment s = _truckSegCache[i];
                if (s != null && Plugin.UidOf(s.transform) == uid) return s;
            }
            return null;
        }

        // ---------------- 载具同步（海蛟号 / 海虾号） ----------------
        //
        // 消息 ENT <uid> <x> <y> <z> <qx> <qy> <qz> <qw>
        // uid = 游戏自己的 UniqueIdentifier.Id（同一份存档两边一样）。
        // 只有「本地玩家正在驾驶」的那辆载具才由本地发位姿 ——
        // 否则两个客户端会同时写同一辆车的 transform，互相打架。
        private float _entTimer;
        private int _entDiagCount;
        private readonly HashSet<string> _entMissing = new HashSet<string>();
        private float _entCacheTimer;
        private SeaTruckSegment[] _truckSegCache = new SeaTruckSegment[0];
        private Hoverbike[] _hoverbikeCache = new Hoverbike[0];
        private readonly HashSet<string> _localPilotedUids = new HashSet<string>();
        private readonly HashSet<string> _localDrivingVehicleUids =
            new HashSet<string>();

        // 诊断：ENT 到达间隔（看网络抖动）和“缓冲欠载”次数（renderTime 超过最新样本）
        private double _entStatSum;
        private int _entStatN;
        private double _entStatMax;
        private int _entLate;
        private float _entStatTimer;

        private struct EntSample
        {
            public Vector3 Pos;
            public Quaternion Rot;
            public double Time;
        }

        private class EntTrack
        {
            public Transform T;
            public readonly List<EntSample> Samples = new List<EntSample>();
            public readonly MotionTimeline Timeline = new MotionTimeline();
            public double RenderTime;
            public double LastRecv;
            public int Owner;   // 最近一次发这条 ENT 的玩家 id（“他在开这辆”）
            public bool OwnerDriving;   // true = 真的在驾驶；false = 只是在车里待着（续发位置用）
        }

        private readonly Dictionary<string, EntTrack> _entTracks = new Dictionary<string, EntTrack>();

        internal void SendVehicleState()
        {
            if (_host.Connection == null)
            {
                return;
            }

            Player p = Player.main;
            if (p == null)
            {
                return;
            }

            _entCacheTimer -= Time.unscaledDeltaTime;
            _entTimer += Time.unscaledDeltaTime;
            if (_entTimer < 0.033f)
            {
                return;
            }
            _entTimer %= 0.033f;

            _localPilotedUids.Clear();
            _localDrivingVehicleUids.Clear();

            // 【性能】海蛟号的段列表每 2 秒刷新一次就够了。
            // 之前每 50ms 都 FindObjectsOfType → 每帧扫全场 → 驾驶者自己都掉帧发抖。
            if (_entCacheTimer <= 0f || _truckSegCache == null)
            {
                _entCacheTimer = 2f;
                _truckSegCache = UnityEngine.Object.FindObjectsOfType<SeaTruckSegment>();
                _hoverbikeCache = UnityEngine.Object.FindObjectsOfType<Hoverbike>();
            }

            // 海蛟号：找「正在被驾驶」的那一节，再顺着连接把整列（车头 + 模块）都发出去
            SeaTruckSegment[] segs = _truckSegCache;
            for (int i = 0; i < segs.Length; i++)
            {
                SeaTruckSegment s = segs[i];
                if (s == null || s.motor == null || !s.motor.IsPiloted())
                {
                    continue;
                }

                if (s.isMainCab) _lastDrivenCab = s;
                SeaTruckSegment[] group = CollectSeatruckGroup(s);
                for (int j = 0; j < group.Length; j++)
                {
                    // One driver lock belongs to the main cab. Modules keep
                    // following the chain topology/transform and must not each
                    // acquire an independent vehicle simulation lease.
                    SendEnt(group[j].transform, group[j].isMainCab);
                }
            }

            // Only a real pilot marks the train local. A host standing in
            // the cabin must receive the guest driver's ENT stream too.

            // 海虾号：坐在里面就发（走路 / 跳 / 喷气都会动）
            Exosuit exo = p.currentMountedVehicle as Exosuit;
            if (exo != null)
            {
                SendEnt(exo.transform);
            }

            // 雪狐号（Hoverbike）：坐在上面就发
            if (p.inHovercraft && _hoverbikeCache != null)
            {
                for (int i = 0; i < _hoverbikeCache.Length; i++)
                {
                    Hoverbike hb = _hoverbikeCache[i];
                    if (hb != null && hb.GetPilotingCraft())
                    {
                        SendEnt(hb.transform);
                        break;
                    }
                }
            }
            _host.Session.Ownership.SyncLocalVehicleDrivers(
                _localDrivingVehicleUids);
        }

        /// <summary>从一节海蛟号出发，顺着前后连接把连着的模块都找出来。</summary>
        internal static SeaTruckSegment[] CollectSeatruckGroup(SeaTruckSegment start)
        {
            List<SeaTruckSegment> list = new List<SeaTruckSegment>();
            Queue<SeaTruckSegment> q = new Queue<SeaTruckSegment>();
            list.Add(start);
            q.Enqueue(start);

            while (q.Count > 0)
            {
                SeaTruckSegment s = q.Dequeue();
                if (s == null)
                {
                    continue;
                }
                SeaTruckConnection[] cs = { s.frontConnection, s.rearConnection };
                for (int k = 0; k < cs.Length; k++)
                {
                    SeaTruckConnection c = cs[k];
                    if (c == null)
                    {
                        continue;
                    }
                    SeaTruckConnection other = c.GetConnection();
                    if (other == null)
                    {
                        continue;
                    }
                    SeaTruckSegment o = other.truckSegment;
                    if (o != null && !list.Contains(o))
                    {
                        list.Add(o);
                        q.Enqueue(o);
                    }
                }
            }
            return list.ToArray();
        }

        private void SendEnt(Transform t, bool driving = true)
        {
            if (t == null)
            {
                return;
            }
            UniqueIdentifier ui = t.GetComponent<UniqueIdentifier>();
            if (ui == null || string.IsNullOrEmpty(ui.Id))
            {
                if (_entDiagCount < 3)
                {
                    _entDiagCount++;
                    Plugin.Log.LogWarning("BZM-ENT: " + t.name + " 没有 UniqueIdentifier，跳过");
                }
                return;
            }

            // 本地占用的载具：收 ENT 时不要被远程旧位置拖动。
            // 只有 driving=true 的主驾驶对象进入独立的驾驶权集合。
            _localPilotedUids.Add(ui.Id);
            if (driving) _localDrivingVehicleUids.Add(ui.Id);
            if (!_host.Session.Ownership.CanPublishVehicleEntity(ui.Id))
                return;

            SendVehiclePose(t, ui.Id, driving, false);
            if (_entDiagCount < 30)
            {
                _entDiagCount++;
                Plugin.Log.LogInfo("BZM-ENT 发送 " + t.name + " uid=" + ui.Id
                    + " pos=" + t.position.ToString("F1") + " rot=" + t.rotation.eulerAngles.ToString("F0"));
            }
        }

        private SeaTruckSegment _lastDrivenCab;

        internal void SendParkingPose(string entity)
        {
            if (_lastDrivenCab == null || _host.Connection == null) return;
            string uid = Plugin.UidOf(_lastDrivenCab.transform);
            if (entity != "vehicle:" + uid) return;
            var dock = VehicleDocking.FindOwned(_lastDrivenCab.GetComponent<UniqueIdentifier>());
            if ((dock == null || !dock.isDocked) && _host.Session.Ownership.CanPublishVehicleEntity(uid))
            {
                SendVehiclePose(_lastDrivenCab.transform, uid, true, true);
                _host.Session.Energy?.SampleCab(_lastDrivenCab, uid);
            }
            _lastDrivenCab = null;
        }

        private void SendVehiclePose(Transform t, string uid, bool driving, bool reliable)
        {
            double start = MotionTiming.Now;
            Vector3 pos = t.position;
            Quaternion rot = t.rotation;
            string[] args = { uid,
                pos.x.ToString("R", CultureInfo.InvariantCulture),
                pos.y.ToString("R", CultureInfo.InvariantCulture),
                pos.z.ToString("R", CultureInfo.InvariantCulture),
                rot.x.ToString("R", CultureInfo.InvariantCulture),
                rot.y.ToString("R", CultureInfo.InvariantCulture),
                rot.z.ToString("R", CultureInfo.InvariantCulture),
                rot.w.ToString("R", CultureInfo.InvariantCulture),
                driving ? "1" : "0" };
            if (reliable) _host.Connection.SendReliable("ENT", args);
            else _host.Connection.Send("ENT", args);
            if (driving && !reliable) MotionTiming.VehicleSent(start);
        }

        internal void OnEnt(NetMessage msg)
        {
            if (msg.Args.Length < 9)
            {
                return;
            }

            int id = msg.IntArg(0);
            if (_host.Connection != null && id == _host.Connection.PlayerId)
            {
                return;
            }

            string uid = msg.Arg(1);
            float x, y, z, qx, qy, qz, qw;
            if (!float.TryParse(msg.Arg(2), NumberStyles.Float, CultureInfo.InvariantCulture, out x)) return;
            if (!float.TryParse(msg.Arg(3), NumberStyles.Float, CultureInfo.InvariantCulture, out y)) return;
            if (!float.TryParse(msg.Arg(4), NumberStyles.Float, CultureInfo.InvariantCulture, out z)) return;
            if (!float.TryParse(msg.Arg(5), NumberStyles.Float, CultureInfo.InvariantCulture, out qx)) return;
            if (!float.TryParse(msg.Arg(6), NumberStyles.Float, CultureInfo.InvariantCulture, out qy)) return;
            if (!float.TryParse(msg.Arg(7), NumberStyles.Float, CultureInfo.InvariantCulture, out qz)) return;
            if (!float.TryParse(msg.Arg(8), NumberStyles.Float, CultureInfo.InvariantCulture, out qw)) return;

            UniqueIdentifier ui;
            if (!UniqueIdentifier.TryGetIdentifier(uid, out ui) || ui == null)
            {
                // 对面世界里这个 uid 本地没有（它新建的东西）→ 先记一笔，后续做生成同步
                if (_entMissing.Add(uid))
                {
                    Plugin.Log.LogInfo("BZM-ENT 本地找不到 uid=" + uid);
                }
                return;
            }

            if (_localPilotedUids.Contains(uid))
            {
                return;   // 自己正在开的这辆，不用对方的
            }

            // 不直接设位置（那样 20Hz 的包看着一格一格跳）。
            // 跟玩家位置一样：存快照、按时间轴插值（乘客跟随车辆时间轴）。
            EntTrack tr;
            if (!_entTracks.TryGetValue(uid, out tr))
            {
                tr = new EntTrack();
                _entTracks[uid] = tr;
            }
            if (tr.Owner != id || msg.RecvTime - tr.LastRecv > 1)
                tr.Samples.Clear();
            tr.T = ui.transform;
            tr.Owner = id;
            tr.OwnerDriving = msg.Args.Length > 9 && msg.Arg(9) == "1";
            if (tr.LastRecv > 0)
            {
                double di = msg.RecvTime - tr.LastRecv;
                if (di > 0 && di < 1.0)
                {
                    _entStatSum += di;
                    _entStatN++;
                    if (di > _entStatMax) _entStatMax = di;
                }
            }
            if (msg.TraceReceived != 0)
                Plugin.Log.LogInfo($"BZM-MOVE rx id={id} seq={msg.TraceSeq} utc={msg.TraceReceived} applied={DateTime.UtcNow.Ticks}");
            tr.Timeline.Observe(msg.RecvTime);
            tr.LastRecv = msg.RecvTime;
            tr.Samples.Add(new EntSample
            {
                Pos = new Vector3(x, y, z),
                Rot = new Quaternion(qx, qy, qz, qw),
                Time = msg.RecvTime
            });
        }

        /// <summary>每帧按时间轴插值出目标时间那一刻的载具位姿（跟玩家位置同一套）。</summary>
        internal void UpdateEntitySmoothing()
        {
            if (_entTracks.Count == 0)
            {
                return;
            }

            double now = Plugin.Clock.Elapsed.TotalSeconds;

            List<string> remove = null;
            foreach (KeyValuePair<string, EntTrack> kv in _entTracks)
            {
                EntTrack tr = kv.Value;
                if (tr.T == null)
                {
                    if (remove == null)
                    {
                        remove = new List<string>();
                    }
                    remove.Add(kv.Key);
                    continue;
                }

                if (_localPilotedUids.Contains(kv.Key))
                {
                    tr.Samples.Clear();   // 本地玩家自己正在开 → 交给本地
                    continue;
                }

                int n = tr.Samples.Count;
                if (n == 0)
                {
                    continue;
                }

                // 对方 1.5 秒没发新包（下车了）→ 停止接管，交回本地物理
                if (now - tr.Samples[n - 1].Time > 1.5)
                {
                    if (remove == null)
                    {
                        remove = new List<string>();
                    }
                    remove.Add(kv.Key);
                    continue;
                }

                // 丢掉太旧的快照（至少留最新一个）
                int drop = 0;
                while (drop < n - 1 && tr.Samples[drop].Time < now - Plugin.SnapshotLifetime)
                {
                    drop++;
                }
                if (drop > 0)
                {
                    tr.Samples.RemoveRange(0, drop);
                    n -= drop;
                }

                Vector3 pos;
                Quaternion rot;
                double renderTime = tr.RenderTime = tr.Timeline.RenderAt(now);
                if (renderTime <= tr.Samples[0].Time)
                {
                    pos = tr.Samples[0].Pos;
                    rot = tr.Samples[0].Rot;
                }
                else if (renderTime >= tr.Samples[n - 1].Time)
                {
                    _entLate++;
                    pos = tr.Samples[n - 1].Pos;
                    rot = tr.Samples[n - 1].Rot;
                }
                else
                {
                    int j = 0;
                    while (j + 1 < n && renderTime >= tr.Samples[j + 1].Time)
                    {
                        j++;
                    }
                    EntSample a = tr.Samples[j];
                    EntSample b = tr.Samples[j + 1];
                    double span = b.Time - a.Time;
                    float t = span > 1e-6 ? (float)((renderTime - a.Time) / span) : 1f;
                    pos = Vector3.Lerp(a.Pos, b.Pos, t);
                    rot = Quaternion.Slerp(a.Rot, b.Rot, t);
                }

                if (renderTime <= tr.LastRecv)
                    MotionTiming.Record(MotionTiming.Stage.VehicleBuffer, renderTime);
                Plugin.ApplyNetworkPose(tr.T, pos, rot);
            }

            if (remove != null)
            {
                for (int i = 0; i < remove.Count; i++)
                {
                    _entTracks.Remove(remove[i]);
                }
            }

            _entStatTimer += Time.unscaledDeltaTime;
            if (_entStatTimer >= 5f)
            {
                _entStatTimer = 0f;
                if (_entStatN > 0)
                {
                    Plugin.Log.LogInfo("BZM-ENT-DIAG 到达间隔 avg=" + (_entStatSum / _entStatN * 1000.0).ToString("F1")
                        + "ms max=" + (_entStatMax * 1000.0).ToString("F0") + "ms n=" + _entStatN
                        + " 缓冲欠载=" + _entLate + " 车数=" + _entTracks.Count);
                }
                _entStatSum = 0;
                _entStatN = 0;
                _entStatMax = 0;
                _entLate = 0;
            }
        }

        internal bool IsVehicleBeingDrivenForDurable(string uid)
        {
            if (string.IsNullOrEmpty(uid)) return false;
            return IsPiloting(uid) || HasRecentDriver(uid);
        }

        internal bool HasRecentDriver(string uid) =>
            _entTracks.TryGetValue(uid, out var track) && track != null
            && Plugin.Clock.Elapsed.TotalSeconds - track.LastRecv < 1.5 && track.OwnerDriving;

        internal bool IsPiloting(string uid) => _localPilotedUids.Contains(uid);
        internal IReadOnlyCollection<string> Piloted => _localPilotedUids;
        internal IReadOnlyList<SeaTruckSegment> Segments => _truckSegCache;

        internal double? CabinTime(string uid, double now)
        {
            if (uid != null && _entTracks.TryGetValue(uid, out var train)
                && train.Samples.Count > 0 && now - train.LastRecv < 0.25)
                return train.RenderTime;
            return null;
        }

        internal void InvalidateCache() => _entCacheTimer = 0;

        internal void ResetScene()
        {
            _truckSegCache = new SeaTruckSegment[0];
            _hoverbikeCache = new Hoverbike[0];
            _entCacheTimer = 0f;
            _entTracks.Clear();
            _lastDrivenCab = null;
            _localPilotedUids.Clear();
            _localDrivingVehicleUids.Clear();
        }

        internal bool IsLocalVehicleBeingDrivenForDurable(string uid)
        {
            return !string.IsNullOrEmpty(uid)
                && _localDrivingVehicleUids.Contains(uid);
        }

    }
}
