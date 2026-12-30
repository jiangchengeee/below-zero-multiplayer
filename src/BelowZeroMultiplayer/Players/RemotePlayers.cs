using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using BelowZeroMultiplayer.WorldSync.Core;
using RootMotion.FinalIK;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    internal sealed class RemotePlayers
    {
        private readonly Plugin _host;
        private readonly Dictionary<int, string> _pendingHand = new Dictionary<int, string>();
        private readonly Dictionary<int, List<string>> _pendingAnim = new Dictionary<int, List<string>>();

        internal void BufferHand(int id, string tech) => _pendingHand[id] = tech;

        internal void BufferAnimation(int id, string[] args)
        {
            if (!_pendingAnim.TryGetValue(id, out var list))
                _pendingAnim[id] = list = new List<string>();
            for (int i = 1; i < args.Length; i++) list.Add(args[i]);
        }

        internal RemotePlayers(Plugin host)
        {
            _host = host;
        }

        // 别人发来的样本：网络线程收到就排队，主线程每帧取走。
        // ConcurrentQueue 自己线程安全，不用额外加锁。
        private readonly ConcurrentQueue<IncomingSample> _incoming =
            new ConcurrentQueue<IncomingSample>();

        // 别人对应的球 + 快照缓冲：只在主线程（Update）里碰
        private readonly Dictionary<int, RemotePlayer> _remotePlayers = new Dictionary<int, RemotePlayer>();

        /// <summary>一个快照 = 某一时刻对方在哪。</summary>
        internal struct Snapshot
        {
            public Vector3 Pos;
            public float Yaw;        // 朝向（度）
            public double Time;      // 距 Clock 启动的秒数
        }

        /// <summary>网络线程塞进队列的东西。</summary>
        internal struct IncomingSample
        {
            public int Id;
            public PlayerPose Pose;
            public double Time;
        }

        /// <summary>一个远程玩家的显示状态：球 + 它自己的快照缓冲。</summary>
        internal class RemotePlayer
        {
            public GameObject Go;                                        // 克隆的玩家模型
            public Animator Animator;                                    // 它身上的动画器
            public RemoteVitalsHud Vitals;                               // 头顶 血/氧/食/水 圆环（Nitrox 式）
            public bool VitalsTried;
            public FullBodyBipedIK IK;                                   // 驾驶座与双手道具的 IK
            public Vector3 LastPos;                                      // 上一帧位置（算速度用）
            public double LastTime;
            public Vector3 Smoothed;                                     // 平滑后的本地速度（动画用）
            public bool GotAnim;                                         // 收到过发送者的 ANIM 参数
            public Dictionary<string, AnimatorControllerParameterType> ParamTypes;
            public readonly Dictionary<int, float> Motion = new Dictionary<int, float>();
            public Plugin.Gesture Gesture;
            public Transform Reach;
            public float GestureAt, EffectUntil;
            public string Effect;
            public Plugin.ToolView Tool = new Plugin.ToolView();
            public int GripRevision;
            public Transform LeftGrip, RightGrip;
            public string HeldTech;                                      // 对方手里拿的 TechType
            public GameObject HeldModel;                                 // 对面手里那个模型
            // 瞬时布尔（using_tool / using_tool_alt）刚被设 true 的帧号
            public readonly Dictionary<string, int> PulseTrueFrame = new Dictionary<string, int>();
            public readonly List<string> DeferredFalse = new List<string>();   // 等下一帧再设回 false
            public readonly List<Snapshot> Snapshots = new List<Snapshot>();   // 按时间递增

            /// <summary>新到一个样本：放进缓冲，必要时清掉太老的。</summary>
            public readonly MotionTimeline Timeline = new MotionTimeline();
            public PlayerPose Latest;
            public void Add(IncomingSample sample)
            {
                PlayerPose pose = sample.Pose;
                if (Latest.Cabin != pose.Cabin || Latest.Pilot != pose.Pilot)
                {
                    Snapshots.Clear();
                    LastTime = 0;
                    Smoothed = Vector3.zero;
                }
                Timeline.Observe(sample.Time);
                Latest = pose;
                Snapshot s = new Snapshot {
                    Pos = pose.Cabin == null ? pose.World : pose.Local,
                    Yaw = pose.Cabin == null ? pose.Yaw : pose.LocalYaw,
                    Time = sample.Time
                };
                // 一下子跑出去太远 → 当作传送（重生/读档/瞬移）。
                // 不清理的话，球会从旧位置拉一条直线飞过去，很丑。
                if (Snapshots.Count > 0)
                {
                    Vector3 last = Snapshots[Snapshots.Count - 1].Pos;
                    if ((s.Pos - last).sqrMagnitude > Plugin.TeleportDistance * Plugin.TeleportDistance)
                    {
                        Snapshots.Clear();
                    }
                }

                Snapshots.Add(s);
            }

            /// <summary>丢掉已经用不到的旧快照（但至少留最新的一个）。</summary>
            public void Prune(double now)
            {
                double cutoff = now - Plugin.SnapshotLifetime;
                int drop = 0;
                while (drop < Snapshots.Count - 1 && Snapshots[drop].Time < cutoff)
                {
                    drop++;
                }
                if (drop > 0)
                {
                    Snapshots.RemoveRange(0, drop);
                }
            }

            /// <summary>
            /// 取"时间轴在 renderTime 这一刻"的位置。
            /// 返回 false = 还没有数据（缓冲是空的）。
            /// </summary>
            public bool Sample(double renderTime, out Vector3 pos, out float yaw)
            {
                int n = Snapshots.Count;
                if (n == 0)
                {
                    pos = default(Vector3);
                    yaw = 0f;
                    return false;
                }

                // 渲染点跑到缓冲范围之外 → 用最近的那个（数据断了就原地停住）
                if (renderTime <= Snapshots[0].Time)
                {
                    pos = Snapshots[0].Pos;
                    yaw = Snapshots[0].Yaw;
                    return true;
                }
                if (renderTime >= Snapshots[n - 1].Time)
                {
                    pos = Snapshots[n - 1].Pos;
                    yaw = Snapshots[n - 1].Yaw;
                    return true;
                }

                // 找到把 renderTime 夹在中间的那一对快照，在它们之间插值
                for (int i = 0; i + 1 < n; i++)
                {
                    Snapshot a = Snapshots[i];
                    Snapshot b = Snapshots[i + 1];
                    if (renderTime < b.Time)
                    {
                        double span = b.Time - a.Time;
                        float t = span > 1e-6 ? (float)((renderTime - a.Time) / span) : 1f;
                        pos = Vector3.Lerp(a.Pos, b.Pos, t);
                        yaw = Mathf.LerpAngle(a.Yaw, b.Yaw, t);   // 角度要按最短弧插值
                        return true;
                    }
                }

                pos = Snapshots[n - 1].Pos;
                yaw = Snapshots[n - 1].Yaw;
                return true;
            }
        }

        // ---------------- 在游戏里显示别人（快照缓冲 + 时间轴插值） ----------------
        internal void UpdateRemotePlayers()
        {
            double now = Plugin.Clock.Elapsed.TotalSeconds;

            // 上一帧刚设 true 的瞬时布尔，现在设回 false（让 Animator 至少有一帧看到 true）。
            foreach (KeyValuePair<int, RemotePlayer> kvp in _remotePlayers)
            {
                RemotePlayer rf = kvp.Value;
                for (int i = rf.DeferredFalse.Count - 1; i >= 0; i--)
                {
                    string nm = rf.DeferredFalse[i];
                    int tf;
                    if (!rf.PulseTrueFrame.TryGetValue(nm, out tf) || tf < Time.frameCount)
                    {
                        if (rf.Animator != null) rf.Animator.SetBool(nm, false);
                        rf.DeferredFalse.RemoveAt(i);
                    }
                }
            }

            // 1) 把网络线程收到的样本搬进各自的缓冲
            IncomingSample s;
            while (_incoming.TryDequeue(out s))
            {
                RemotePlayer rp;
                if (!_remotePlayers.TryGetValue(s.Id, out rp))
                {
                    // Deltas such as a one-frame tool pulse are not a pose.
                    if (!_pendingAnim.TryGetValue(s.Id, out var initial)
                        || (!initial.Contains("is_underwater=0") && !initial.Contains("is_underwater=1"))) continue;
                    rp = new RemotePlayer();
                    rp.Go = CreateMarker(s.Id);
                    _remotePlayers[s.Id] = rp;
                    Plugin.Log.LogInfo($"BZM: 生成对方 id={s.Id} 的球 @ ({s.Pose.World.x:F1}, {s.Pose.World.y:F1}, {s.Pose.World.z:F1})");
                }

                rp.Add(s);
            }

            List<int> dead = null;

            foreach (KeyValuePair<int, RemotePlayer> kv in _remotePlayers)
            {
                RemotePlayer rp = kv.Value;
                if (rp.Go == null)
                {
                    // 球被销毁了（切场景 / 被删）→ 记下来，等下从字典里移除，
                    // 这样下一个包会重新建一个
                    if (dead == null)
                    {
                        dead = new List<int>();
                    }
                    dead.Add(kv.Key);
                    continue;
                }

                rp.Prune(now);
                // A rider and the moving train must use the same timeline.
                double renderTime = _host.Motion.CabinTime(rp.Latest.Cabin, now)
                    ?? rp.Timeline.RenderAt(now);
                Vector3 pos;
                float yaw;
                if (rp.Sample(renderTime, out pos, out yaw))
                {
                    if (renderTime <= rp.Snapshots[rp.Snapshots.Count - 1].Time)
                        MotionTiming.Record(MotionTiming.Stage.PlayerBuffer, renderTime);
                    Vector3 motionPos = pos;
                    SeaTruckSegment cabin = _host.Motion.FindTruckSegmentByUid(rp.Latest.Cabin);
                    if (cabin != null)
                    {
                        pos = cabin.transform.TransformPoint(pos);
                        yaw += cabin.transform.eulerAngles.y;
                    }
                    else if (rp.Latest.Cabin != null)
                    {
                        pos = rp.Latest.World;
                        yaw = rp.Latest.Yaw;
                    }
                    rp.Go.transform.position = pos;
                    rp.Go.transform.rotation = Quaternion.Euler(0f, yaw, 0f);   // 模型朝向

                    // ---- 驱动动画（照游戏 ArmsController.SetPlayerSpeedParameters 的做法）----
                    Vector3 vel = Vector3.zero;
                    if (rp.LastTime > 0)
                    {
                        double dt = now - rp.LastTime;
                        if (dt > 0.01 && dt < 1.0)
                        {
                            float d = Vector3.Distance(motionPos, rp.LastPos);
                            if (d < 20f)   // 传送(读档/重生)不算速度
                            {
                                vel = (motionPos - rp.LastPos) / (float)dt;
                            }
                        }
                    }
                    rp.LastPos = motionPos;
                    rp.LastTime = now;

                    // 世界速度 → 相对朝向的本地速度（游戏是相对瞄准方向）
                    if (cabin != null) vel = cabin.transform.TransformDirection(vel);
                    Vector3 local = Quaternion.Inverse(Quaternion.Euler(0f, yaw, 0f)) * vel;

                    // 游戏用 Slerp 平滑（smoothSpeedUnderWater = 4）
                    rp.Smoothed = Vector3.Slerp(rp.Smoothed, local, 4f * Time.deltaTime);

                    if (rp.Animator == null)
                    {
                        rp.Animator = FindBodyAnimator(rp.Go);

                        if (!rp.VitalsTried)
                        {
                            rp.VitalsTried = true;
                            rp.Vitals = RemoteVitalsHud.Create(rp.Go.transform);
                        }

                        // 仅驾驶或有独立副手握点时启用 IK
                        rp.IK = rp.Go.GetComponentInChildren<FullBodyBipedIK>(true);
                        if (rp.IK != null)
                        {
                            rp.IK.enabled = false;
                        }

                        if (rp.Animator != null)
                        {
                            // 之前先到、还没法套的 ANIM 参数，现在补上
                            List<string> pending;
                            if (_pendingAnim.TryGetValue(kv.Key, out pending))
                            {
                                Plugin.ApplyAnimValues(rp, pending.ToArray(), 0);
                                _pendingAnim.Remove(kv.Key);
                            }
                        }
                    }

                    string ph;
                    if (_pendingHand.TryGetValue(kv.Key, out ph))
                    {
                        _pendingHand.Remove(kv.Key);
                        _host.AttachHeldModel(rp, ph);
                    }

                    // Use the same pose sample for the anchor and seat state.
                    // ANIM and POS arrive independently during a driver change.
                    SeaTruckMotor motor = rp.Latest.Pilot && cabin != null ? cabin.motor : null;
                    if (rp.Animator != null)
                    {
                        rp.Animator.SetBool("piloting_seatruck", motor != null);
                        if (rp.Latest.Cabin != null)
                        {
                            rp.Animator.SetBool("is_underwater", false);
                            rp.Animator.SetBool("swimming_fast", false);
                        }
                    }
                    if (motor != null && motor.pilotPosition != null)
                    {
                        rp.Go.transform.position = motor.pilotPosition.position;
                        rp.Go.transform.rotation = motor.pilotPosition.rotation;
                    }
                    Plugin.BlendMotion(rp);
                    _host.UpdateRemoteHandIK(rp, motor);
                }
            }

            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++)
                {
                    _remotePlayers.Remove(dead[i]);
                }
                Plugin.Log.LogInfo("BZM: 清掉 " + dead.Count + " 个已销毁的球（下一个包会重建）");
            }
        }

        /// <summary>
        /// 从克隆里挑出"身体"的 Animator。
        /// 克隆里有好几个 Animator（身体 / 头），头的没有 move_speed 参数；
        /// 拿错的话 SetFloat("move_speed") 没反应 → 还是站尸 pose。
        /// </summary>
        private static Animator FindBodyAnimator(GameObject go)
        {
            Animator[] ans = go.GetComponentsInChildren<Animator>(true);
            for (int i = 0; i < ans.Length; i++)
            {
                AnimatorControllerParameter[] ps = ans[i].parameters;
                for (int j = 0; j < ps.Length; j++)
                {
                    if (ps[j].name == "move_speed")
                    {
                        return ans[i];
                    }
                }
            }
            return ans.Length > 0 ? ans[0] : null;
        }

        /// <summary>
        /// 在对方的位置放一个"人"——直接把游戏自己的玩家模型克隆一份。
        ///
        /// 原来是个球（调试用），现在换成 Player/body/player_view_female 那个模型。
        /// 克隆出来的副本上要剥掉这些组件，不然会乱套：
        ///   - MonoBehaviour（ArmsController / AimIK / FullBodyBipedIK / StoryGoalHandler…）
        ///     它们假设自己是本地玩家，会去动相机、播声音
        ///   - AudioSource / Collider / Rigidbody
        /// 只留 Transform / Renderer / MeshFilter / Animator。
        /// </summary>
        private GameObject CreateMarker(int id)
        {
            GameObject go = null;

            try
            {
                Transform body = Player.main != null ? Player.main.transform.Find("body") : null;
                if (body != null)
                {
                    go = UnityEngine.Object.Instantiate(body.gameObject);
                    go.name = "BZM_Remote_" + id;

                    // The local socket may already contain a tool when the clone is made.
                    Transform socket = Plugin.FindHandSocket(go);
                    if (socket != null)
                        foreach (var tool in socket.GetComponentsInChildren<PlayerTool>(true))
                        {
                            tool.gameObject.SetActive(false);
                            UnityEngine.Object.Destroy(tool.gameObject);
                        }
                    StripRemoteComponents(go);

                    // 游戏把"本地玩家的头"藏起来了（SetHeadVisible(false)）——
                    // 克隆会把"藏起来"这个状态一起带过来，所以要重新打开。
                    RestoreRemoteHead(go);

                    Animator[] ans = go.GetComponentsInChildren<Animator>(true);
                    Plugin.Log.LogInfo("BZM: 克隆玩家模型完成，Animator 数量=" + ans.Length);

                    go.transform.SetParent(null, true);
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM: 克隆玩家模型失败（退回球）: " + e.Message);
                go = null;
            }

            if (go == null)
            {
                // 兜底：还是球
                go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                Collider col = go.GetComponent<Collider>();
                if (col != null)
                {
                    UnityEngine.Object.Destroy(col);
                }
                go.name = "BZM_Remote_" + id;
                go.transform.localScale = Vector3.one * 0.8f;

                try
                {
                    Renderer r = go.GetComponent<Renderer>();
                    if (r != null && r.material != null)
                    {
                        r.material.color = new Color(1f, 0.5f, 0.1f, 1f);
                    }
                }
                catch { }
            }

            return go;
        }

        /// <summary>克隆出来的模型上没有头 → 把游戏藏起来的 staticHead / riggedHead 打开。</summary>
        private void RestoreRemoteHead(GameObject clone)
        {
            try
            {
                Player src = Player.main;
                if (src == null)
                {
                    return;
                }

                string n1 = src.staticHead != null ? src.staticHead.gameObject.name : "";
                string n2 = src.riggedHead != null ? src.riggedHead.name : "";

                int found = 0;
                Transform[] all = clone.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    Transform t = all[i];
                    if ((n1.Length > 0 && t.name == n1) || (n2.Length > 0 && t.name == n2))
                    {
                        t.gameObject.SetActive(true);
                        found++;

                        // 藏头的时候把 shadowCastingMode 设成了 ShadowsOnly（只投影不显示）
                        SkinnedMeshRenderer smr = t.GetComponent<SkinnedMeshRenderer>();
                        if (smr != null)
                        {
                            smr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
                        }
                    }
                }

                if (found == 0)
                {
                    Plugin.Log.LogWarning("BZM: 克隆模型里没找到头（staticHead=" + n1 + " riggedHead=" + n2 + "）");
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM: 恢复头部失败: " + e.Message);
            }
        }

        /// <summary>把克隆出来的玩家模型上"会用"的组件都剥掉（只留渲染和骨架）。</summary>
        private static void StripRemoteComponents(GameObject go)
        {
            Transform[] all = go.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Component[] comps = all[i].GetComponents<Component>();
                for (int j = 0; j < comps.Length; j++)
                {
                    Component c = comps[j];
                    if (c == null) continue;
                    if (c is Transform) continue;
                    if (c is Renderer) continue;      // SkinnedMeshRenderer / MeshRenderer
                    if (c is MeshFilter) continue;
                    if (c is Animator) continue;      // 留个动画器，让它自己播默认动画
                    // 驾驶座的“双手扶方向盘”靠 FullBodyBipedIK 的 handEffector 指向
                    // SeaTruckMotor.leftHandTarget / rightHandTarget。ArmsController 会读本地
                    // 玩家状态（所以拆掉），这个 IK 我们手动驱动：平时禁用，仅在需要握持目标时启用。
                    if (c.GetType().FullName == "RootMotion.FinalIK.FullBodyBipedIK") continue;

                    // 试验 A 已回退：ArmsController / AimIK 的 Update 读的是「本地玩家」的状态，
                    // 留在克隆身上会把本地参数写进对方的动画器、IK 还指向本地玩家的手部目标
                    // → 对方模型乱做跑动动作 / 手别到背后。还是全部拆掉。
                    UnityEngine.Object.Destroy(c);
                }
            }
        }

        internal float NearestPlayerDistanceSquared(Vector3 point)
        {
            if (Player.main == null) return 0;
            float distance = (Player.main.transform.position - point).sqrMagnitude;
            foreach (var peer in _remotePlayers.Values)
                if (peer.Snapshots.Count != 0)
                    distance = Mathf.Min(distance, (peer.Latest.World - point).sqrMagnitude);
            return distance;
        }

        internal IReadOnlyDictionary<int, RemotePlayer> Active => _remotePlayers;
        internal void Enqueue(IncomingSample sample) => _incoming.Enqueue(sample);
        internal void ClearSamples()
        {
            _pendingAnim.Clear();
            _pendingHand.Clear();
            while (_incoming.TryDequeue(out _)) { }
        }

        internal void ClearModels()
        {
            foreach (var peer in _remotePlayers.Values)
                if (peer?.Go != null) UnityEngine.Object.Destroy(peer.Go);
            _remotePlayers.Clear();
        }

    }
}
