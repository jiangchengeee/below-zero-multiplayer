using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using BepInEx;
using BepInEx.Logging;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// Below Zero Multiplayer —— 联机 mod 的入口。
    /// M0：确认插件被 BepInEx 加载。
    /// M1：读自己的世界坐标。
    /// M2：把坐标发给服务器（POS id x y z 文本行）。
    /// M3：收到别人的坐标 → 在游戏里生成一个球跟着动。
    /// </summary>
    [BepInPlugin(PluginInfo.GUID, PluginInfo.Name, PluginInfo.Version)]
    public class Plugin : BaseUnityPlugin
    {
        /// <summary>给别的类用的日志器。</summary>
        internal static ManualLogSource Log;

        // ---------------- 网络配置 ----------------
        // 现在放在 BepInEx 配置文件里（BepInEx/config/com.jiangchengeee.bzm.cfg）
        // 默认连云服务器；想连本机就改成 127.0.0.1
        private string _serverHost;
        private int _serverPort;
        private const int SendIntervalMs = 33;           // 30 Hz（每 33ms 发一次）

        // ---------------- 玩家身份 ----------------
        /// <summary>
        /// 玩家名字。
        ///
        /// 游戏本身**没有**"玩家名"这个概念 —— 它是单机游戏，没有账号系统。
        /// 但联机必须有：聊天要知道是谁说的，房间要知道谁是房主。
        /// 所以这个名字是联机系统自己加上去的，默认取 Steam 昵称
        /// （游戏自带 Steamworks.NET），拿不到就先用"玩家"。
        /// </summary>
        private string _playerName;

        /// <summary>从 Steam 昵称拿一个默认名字。拿不到就回退。</summary>
        private static string TryGetSteamName()
        {
            try
            {
                string n = Steamworks.SteamFriends.GetPersonaName();
                if (!string.IsNullOrEmpty(n))
                {
                    return n.Trim();
                }
            }
            catch
            {
                // Steam 还没初始化好：不要报错，等一会儿再试
            }
            return null;
        }

        /// <summary>Steam 昵称拿到没有。</summary>
        private bool _nameFromSteam;

        /// <summary>
        /// Steam 昵称通常要晚一点才拿得到 —— 插件加载（Awake）比 Steamworks 初始化更早。
        /// 所以这里每帧试一次，拿到就改名字并告诉服务器。
        /// </summary>
        private void TryResolveName()
        {
            string n = TryGetSteamName();
            if (string.IsNullOrEmpty(n))
            {
                return;
            }

            _nameFromSteam = true;
            _playerName = n;
            Log.LogInfo("BZM: 拿到 Steam 昵称 = " + n);

            if (_net != null)
            {
                _net.PlayerName = n;
                if (_net.PlayerId != 0)
                {
                    _net.Send("RENAME", n);
                }
            }
        }

        // ---------------- 插值参数 ----------------
        /// <summary>
        /// 显示延迟：屏幕上的球画的是"这么久以前"的对方位置。
        /// 取 2 个广播周期 —— 要有余量才有多于一个的点可供插值；
        /// 缓冲太浅就吸收不了抖动，太深又白白增加延迟。
        /// （Nitrox 用 4 个周期：他们 30Hz，所以是 133ms）
        /// </summary>
        private const double InterpDelay = 2.0 * SendIntervalMs / 1000.0;

        /// <summary>缓冲里最多留多久的数据（秒）。留久了没用，只占内存。</summary>
        private const double SnapshotLifetime = 2.0;

        /// <summary>目标一下子跑这么远 → 当作传送，清掉旧缓冲别慢慢滑</summary>
        private const float TeleportDistance = 20f;

        /// <summary>
        /// 全局时钟（秒）。主线程和网络线程都读它。
        /// 用 Stopwatch 而不是 DateTime.Now：它是单调递增的，
        /// 系统时间被改（校时/夏令时）也不会倒退。
        /// </summary>
        internal static readonly Stopwatch Clock = Stopwatch.StartNew();

        private Net _net;

        // 自己的位置：主线程写、网络线程读 → 用锁
        private readonly object _posLock = new object();
        private Vector3 _pos;
        private bool _hasPos;

        private float _logTimer;

        // 别人发来的样本：网络线程收到就排队，主线程每帧取走。
        // ConcurrentQueue 自己线程安全，不用额外加锁。
        private readonly ConcurrentQueue<IncomingSample> _incoming =
            new ConcurrentQueue<IncomingSample>();

        // 别人对应的球 + 快照缓冲：只在主线程（Update）里碰
        private readonly Dictionary<int, RemotePlayer> _remotePlayers = new Dictionary<int, RemotePlayer>();

        /// <summary>一个快照 = 某一时刻对方在哪。</summary>
        private struct Snapshot
        {
            public Vector3 Pos;
            public float Yaw;        // 朝向（度）
            public double Time;      // 距 Clock 启动的秒数
        }

        /// <summary>网络线程塞进队列的东西。</summary>
        private struct IncomingSample
        {
            public int Id;
            public Vector3 Pos;
            public float Yaw;
            public double Time;
        }

        /// <summary>一个远程玩家的显示状态：球 + 它自己的快照缓冲。</summary>
        private class RemotePlayer
        {
            public GameObject Go;                                        // 克隆的玩家模型
            public Animator Animator;                                    // 它身上的动画器
            public Vector3 LastPos;                                      // 上一帧位置（算速度用）
            public double LastTime;
            public Vector3 Smoothed;                                     // 平滑后的本地速度（动画用）
            public bool GotAnim;                                         // 收到过发送者的 ANIM 参数
            public Dictionary<string, AnimatorControllerParameterType> ParamTypes;
            public string HeldTech;                                      // 对方手里拿的 TechType
            public GameObject HeldModel;                                 // 对面手里那个模型
            public readonly List<Snapshot> Snapshots = new List<Snapshot>();   // 按时间递增

            /// <summary>新到一个样本：放进缓冲，必要时清掉太老的。</summary>
            public void Add(IncomingSample s)
            {
                // 一下子跑出去太远 → 当作传送（重生/读档/瞬移）。
                // 不清理的话，球会从旧位置拉一条直线飞过去，很丑。
                if (Snapshots.Count > 0)
                {
                    Vector3 last = Snapshots[Snapshots.Count - 1].Pos;
                    if ((s.Pos - last).sqrMagnitude > TeleportDistance * TeleportDistance)
                    {
                        Snapshots.Clear();
                    }
                }

                Snapshots.Add(new Snapshot { Pos = s.Pos, Yaw = s.Yaw, Time = s.Time });

                // 这个玩家第一次出现：直接摆到位，别从原点滑过来
                if (Snapshots.Count == 1 && Go != null)
                {
                    Go.transform.position = s.Pos;
                }
            }

            /// <summary>丢掉已经用不到的旧快照（但至少留最新的一个）。</summary>
            public void Prune(double now)
            {
                double cutoff = now - SnapshotLifetime;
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

        private void Awake()
        {
            Log = Logger;
            Log.LogInfo("BZM: Hello from Below Zero multiplayer!");

            try
            {
                new HarmonyLib.Harmony("com.jiangchengeee.bzm.triggers")
                    .PatchAll(System.Reflection.Assembly.GetExecutingAssembly());
                Log.LogInfo("BZM: Harmony Trigger 钩子已挂");
            }
            catch (Exception e) { Log.LogWarning("BZM: Harmony 挂载失败: " + e.Message); }

            // 服务器地址/端口：写进 BepInEx 配置，改的时候不用重新编译
            _serverHost = Config.Bind("网络", "ServerHost", "8.148.11.139",
                "联机服务器地址（本地测试改成 127.0.0.1）").Value;
            _serverPort = Config.Bind("网络", "ServerPort", 7888, "联机服务器端口").Value;
            Log.LogInfo("BZM: 服务器地址 = " + _serverHost + ":" + _serverPort);

            string steamName = TryGetSteamName();
            _nameFromSteam = steamName != null;
            _playerName = steamName ?? "玩家";
            Log.LogInfo("BZM: 玩家名 = " + _playerName + (_nameFromSteam ? "" : "（Steam 昵称还没拿到，稍后重试）"));

            // 启动时把上次留下的"临时房间存档"清掉（bzm_*）
            // —— 那是房主存档的副本，用完就扔；想留的玩家要点"保存到本地"另存
            int cleaned = SaveFiles.CleanRoomSaves();
            if (cleaned > 0)
            {
                Log.LogInfo("BZM: 启动时清理了 " + cleaned + " 个临时房间存档");
            }

            CreateUI();
            StartNetworking();

            // 场景切换的"心跳"：看插件在切场景之后还活着没有
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnSceneLoaded;

            // 退出存档回主菜单时，游戏会加载 Cleaner 场景并把所有"根物体"Destroy 掉
            // （BepInEx_Manager 就是根物体！我们的 UI 根物体也是）。
            // 游戏留了个空组件 SceneCleanerPreserve 当"别删"标记，给它打上。
            PreserveRoot(gameObject);
        }

        // ---------------- 界面 ----------------

        private LobbyUI _ui;

        private void CreateUI()
        {
            // 单独一个 GameObject 装 UI，DontDestroyOnLoad 保证切场景（主菜单→存档）时不销毁
            GameObject go = new GameObject("BZM_LobbyUI");
            DontDestroyOnLoad(go);
            PreserveRoot(go);
            _ui = go.AddComponent<LobbyUI>();

            // 界面的"嘴"和"眼"：发消息走 Net，读状态走这里
            _ui.Sender = SendFromUi;
            _ui.ConnectedGetter = () => _net != null && _net.Connected;
            _ui.PlayerNameGetter = () => _playerName;
            _ui.MyIdGetter = () => _net != null ? _net.PlayerId : 0;
        }

        /// <summary>
        /// 给根物体打上"退出存档时别删"的标记。
        /// 游戏的 SceneCleaner 会 Destroy 所有没有 SceneCleanerPreserve 的根物体。
        /// </summary>
        private static void PreserveRoot(GameObject go)
        {
            if (go != null && go.GetComponent<SceneCleanerPreserve>() == null)
            {
                go.AddComponent<SceneCleanerPreserve>();
            }
        }

        /// <summary>界面发一条协议消息。</summary>
        private void SendFromUi(string type, string[] args)
        {
            if (_net != null)
            {
                _net.Send(type, args);
            }
        }

        /// <summary>
        /// Ctrl+R 开关弹窗。R = Room。
        ///
        /// 按在哪里决定弹什么：
        ///   弹窗已开      → 关掉
        ///   在房间里      → 房间页（成员/申请/聊天/解散）
        ///   主菜单（没房间）→ 大厅页（搜房间、建房）
        ///   游戏里且没房间 → 什么都不做（这是需求里明确要的）
        /// </summary>
        private void HandleHotkey()
        {
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (!(ctrl && Input.GetKeyDown(KeyCode.R)))
            {
                return;
            }

            if (_ui == null)
            {
                Log.LogWarning("BZM-HOTKEY: UI 已经被销毁了（_ui == null）");
                return;
            }

            Log.LogInfo($"BZM-HOTKEY: isOpen={_ui.IsOpen} inRoom={_ui.InRoom} playerMain={(Player.main != null)}");

            if (_ui.IsOpen)
            {
                _ui.SetOpen(false);
                return;
            }

            if (_ui.InRoom)
            {
                _ui.SetOpen(true);      // 会自己弹房间页
                return;
            }

            if (Player.main == null)
            {
                _ui.SetOpen(true);      // 主菜单 → 大厅页
            }
            // else: 已经在游戏里、又没有房间 → 没反应
        }

        private bool _dumpedHierarchy;

        /// <summary>临时诊断：把 Player.main 的层级打出来（找有没有可用的玩家模型）。</summary>
        /// <summary>临时诊断：打一下玩家动画器的参数（后面做远程玩家的动作要驱动这些）。</summary>
        private void DumpAnimatorParams()
        {
            try
            {
                Player p = Player.main;
                Animator a = p != null ? p.playerAnimator : null;
                if (a == null)
                {
                    Log.LogInfo("BZM-ANIM: playerAnimator 是 null");
                    return;
                }

                string s = "";
                AnimatorControllerParameter[] ps = a.parameters;
                for (int i = 0; i < ps.Length; i++)
                {
                    AnimatorControllerParameter q = ps[i];
                    string def = "";
                    switch (q.type)
                    {
                        case AnimatorControllerParameterType.Float: def = q.defaultFloat.ToString("F2"); break;
                        case AnimatorControllerParameterType.Int: def = q.defaultInt.ToString(); break;
                        case AnimatorControllerParameterType.Bool: def = q.defaultBool.ToString(); break;
                        case AnimatorControllerParameterType.Trigger: def = "trigger"; break;
                    }
                    s += q.name + "(" + q.type + "=" + def + ") ";
                }
                Log.LogInfo("BZM-ANIM 参数[" + ps.Length + "]: " + s);

                AnimatorClipInfo[] clips = a.GetCurrentAnimatorClipInfo(0);
                string cn = "";
                for (int i = 0; i < clips.Length; i++) cn += clips[i].clip.name + " ";
                Log.LogInfo("BZM-ANIM 当前clip: " + cn + "  speed=" + a.speed);
            }
            catch (Exception e)
            {
                Log.LogWarning("BZM-ANIM 失败: " + e.Message);
            }
        }

        private void DumpPlayerHierarchy(Transform t, int depth, ref string sb)
        {
            if (depth > 3) return;
            sb += "\n" + new string(' ', depth * 2) + t.name;
            MonoBehaviour[] comps = t.GetComponents<MonoBehaviour>();
            for (int i = 0; i < comps.Length; i++)
            {
                if (comps[i] != null) sb += " [" + comps[i].GetType().Name + "]";
            }
            SkinnedMeshRenderer smr = t.GetComponent<SkinnedMeshRenderer>();
            if (smr != null) sb += " <SkinnedMeshRenderer>";
            for (int i = 0; i < t.childCount; i++)
            {
                DumpPlayerHierarchy(t.GetChild(i), depth + 1, ref sb);
            }
        }

        private float _animTimer;
        private float _animFullTimer;
        private readonly System.Collections.Generic.Dictionary<string, string> _lastAnimSent =
            new System.Collections.Generic.Dictionary<string, string>();
        private readonly System.Collections.Generic.Dictionary<int, List<string>> _pendingAnim =
            new System.Collections.Generic.Dictionary<int, List<string>>();

        private readonly System.Collections.Generic.Dictionary<int, int> _posRx =
            new System.Collections.Generic.Dictionary<int, int>();
        private float _posRxTimer;

        public static readonly System.Collections.Concurrent.ConcurrentQueue<string> TriggerQueue =
            new System.Collections.Concurrent.ConcurrentQueue<string>();

        private void Update()
        {
            DiagPosRx();

            if (!_nameFromSteam)
            {
                TryResolveName();
            }

            HandleHotkey();
            PumpNetwork();
            SendAnimState();

            string trig;
            while (TriggerQueue.TryDequeue(out trig))
            {
                if (_net != null) _net.Send("ANIMTRIG", trig);
            }

            // F9：让游戏自己截个屏（写文件到 /tmp/bzm_shot.png）—— 用来检查对方模型长啥样
            if (Input.GetKeyDown(KeyCode.F9))
            {
                try
                {
                    ScreenCapture.CaptureScreenshot("/tmp/bzm_shot.png");
                    Log.LogInfo("BZM: 截图 → /tmp/bzm_shot.png");
                }
                catch (Exception e)
                {
                    Log.LogWarning("BZM: 截图失败: " + e.Message);
                }
            }

            // 1) 读自己的位置
            Player player = Player.main;
            if (player != null)
            {
                if (!_dumpedHierarchy)
                {
                    _dumpedHierarchy = true;
                    string sb = "";
                    DumpPlayerHierarchy(player.transform, 0, ref sb);
                    Log.LogInfo("BZM-HIER 玩家层级:" + sb);
                    DumpAnimatorParams();
                }

                Vector3 pos = player.transform.position;
                lock (_posLock)
                {
                    _pos = pos;
                    _hasPos = true;
                }

                _logTimer += Time.deltaTime;
                if (_logTimer >= 1f)
                {
                    _logTimer = 0f;
                    Log.LogInfo($"BZM: pos = ({pos.x:F1}, {pos.y:F1}, {pos.z:F1})  fps={1f / Mathf.Max(Time.smoothDeltaTime, 1e-4f):F0}");
                }
            }

            // 2) 把别人的位置画出来
            UpdateRemotePlayers();
        }

        // ---------------- 在游戏里显示别人（快照缓冲 + 时间轴插值） ----------------
        private void UpdateRemotePlayers()
        {
            double now = Clock.Elapsed.TotalSeconds;

            // 1) 把网络线程收到的样本搬进各自的缓冲
            IncomingSample s;
            while (_incoming.TryDequeue(out s))
            {
                RemotePlayer rp;
                if (!_remotePlayers.TryGetValue(s.Id, out rp))
                {
                    rp = new RemotePlayer();
                    rp.Go = CreateMarker(s.Id);
                    _remotePlayers[s.Id] = rp;
                    Log.LogInfo($"BZM: 生成对方 id={s.Id} 的球 @ ({s.Pos.x:F1}, {s.Pos.y:F1}, {s.Pos.z:F1})");
                }

                rp.Add(s);
            }

            // 2) 每帧画出"InterpDelay 之前"那一刻，每个人在哪
            double renderTime = now - InterpDelay;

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

                Vector3 pos;
                float yaw;
                if (rp.Sample(renderTime, out pos, out yaw))
                {
                    rp.Go.transform.position = pos;
                    rp.Go.transform.rotation = Quaternion.Euler(0f, yaw, 0f);   // 模型朝向

                    // ---- 驱动动画（照游戏 ArmsController.SetPlayerSpeedParameters 的做法）----
                    Vector3 vel = Vector3.zero;
                    if (rp.LastTime > 0)
                    {
                        double dt = now - rp.LastTime;
                        if (dt > 0.01 && dt < 1.0)
                        {
                            float d = Vector3.Distance(pos, rp.LastPos);
                            if (d < 20f)   // 传送(读档/重生)不算速度
                            {
                                vel = (pos - rp.LastPos) / (float)dt;
                            }
                        }
                    }
                    rp.LastPos = pos;
                    rp.LastTime = now;

                    // 世界速度 → 相对朝向的本地速度（游戏是相对瞄准方向）
                    Vector3 local = Quaternion.Inverse(Quaternion.Euler(0f, yaw, 0f)) * vel;

                    // 游戏用 Slerp 平滑（smoothSpeedUnderWater = 4）
                    rp.Smoothed = Vector3.Slerp(rp.Smoothed, local, 4f * Time.deltaTime);

                    if (rp.Animator == null)
                    {
                        rp.Animator = FindBodyAnimator(rp.Go);

                        if (rp.Animator != null)
                        {
                            // 之前先到、还没法套的 ANIM 参数，现在补上
                            List<string> pending;
                            if (_pendingAnim.TryGetValue(kv.Key, out pending))
                            {
                                ApplyAnimValues(rp, pending.ToArray(), 0);
                                _pendingAnim.Remove(kv.Key);
                            }
                        }
                    }

                    string ph;
                    if (_pendingHand.TryGetValue(kv.Key, out ph))
                    {
                        _pendingHand.Remove(kv.Key);
                        AttachHeldModel(rp, ph);
                    }

                    if (rp.Animator != null && !rp.GotAnim)
                    {
                        // 还没收到发送者的 ANIM → 先用我们自己算的移动速度（兜底）
                        float speed = rp.Smoothed.magnitude;
                        rp.Animator.SetFloat("move_speed", speed);
                        rp.Animator.SetFloat("move_speed_x", rp.Smoothed.x);
                        rp.Animator.SetFloat("move_speed_y", rp.Smoothed.y);
                        rp.Animator.SetFloat("move_speed_z", rp.Smoothed.z);
                        rp.Animator.SetBool("is_underwater", pos.y < -0.5f);
                        rp.Animator.SetBool("swimming_fast", speed > 3f);
                    }
                }
            }

            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++)
                {
                    _remotePlayers.Remove(dead[i]);
                }
                Log.LogInfo("BZM: 清掉 " + dead.Count + " 个已销毁的球（下一个包会重建）");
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
                    go = Instantiate(body.gameObject);
                    go.name = "BZM_Remote_" + id;

                    StripRemoteComponents(go);

                    // 游戏把"本地玩家的头"藏起来了（SetHeadVisible(false)）——
                    // 克隆会把"藏起来"这个状态一起带过来，所以要重新打开。
                    RestoreRemoteHead(go);

                    Animator[] ans = go.GetComponentsInChildren<Animator>(true);
                    Log.LogInfo("BZM: 克隆玩家模型完成，Animator 数量=" + ans.Length);

                    go.transform.SetParent(null, true);
                }
            }
            catch (Exception e)
            {
                Log.LogWarning("BZM: 克隆玩家模型失败（退回球）: " + e.Message);
                go = null;
            }

            if (go == null)
            {
                // 兜底：还是球
                go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                Collider col = go.GetComponent<Collider>();
                if (col != null)
                {
                    Destroy(col);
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
                    Log.LogWarning("BZM: 克隆模型里没找到头（staticHead=" + n1 + " riggedHead=" + n2 + "）");
                }
            }
            catch (Exception e)
            {
                Log.LogWarning("BZM: 恢复头部失败: " + e.Message);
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

                    // 试验 A：留下 IK / 手臂控制，让远端模型也能抬手臂
                    string tn = c.GetType().Name;
                    if (tn == "ArmsController" || tn == "AimIK" || tn == "FullBodyBipedIK" || tn == "AimIK2")
                    {
                        continue;
                    }

                    Destroy(c);
                }
            }
        }

        private void OnDestroy()
        {
            Log.LogInfo("BZM: 插件被销毁（OnDestroy）");
            if (_net != null)
            {
                _net.Stop();
            }
        }

        /// <summary>场景切完时打一行：插件/UI 还在不在。</summary>
        private void OnSceneLoaded(UnityEngine.SceneManagement.Scene scene,
            UnityEngine.SceneManagement.LoadSceneMode mode)
        {
            // 切场景会把我们建的球一起销毁（它们是建在场景里的普通物体）。
            // 所以这里清空记录，等下一个 POS 包来了重新建 ——
            // 不清的话字典里还留着"Go == null"的僵尸条目，就再也不会重建了。
            if (_remotePlayers.Count > 0)
            {
                // 注意：这里不光要清字典 —— 还要把球本身销毁掉。
                // 否则那个球如果没被场景带走（比如建在新场景里），就成了"孤球"：
                // 重建一个新的之后，屏幕上就变成两个球（一个在正确位置，一个在旧位置）。
                int n = 0;
                foreach (KeyValuePair<int, RemotePlayer> kv in _remotePlayers)
                {
                    if (kv.Value != null && kv.Value.Go != null)
                    {
                        Destroy(kv.Value.Go);
                        n++;
                    }
                }
                _remotePlayers.Clear();
                _pendingAnim.Clear();
                _pendingHand.Clear();
                Log.LogInfo("BZM: 切场景，清空远程玩家并销毁 " + n + " 个球（等新包重建）");
            }

            Log.LogInfo($"BZM: 场景 = {scene.name}  ui={(_ui != null)}  " +
                        $"playerMain={(Player.main != null)}  " +
                        $"inRoom={(_ui != null && _ui.InRoom)}  isOpen={(_ui != null && _ui.IsOpen)}");
        }

        // ---------------- 网络 ----------------

        private void StartNetworking()
        {
            _net = new Net
            {
                Host = _serverHost,
                Port = _serverPort,
                PlayerName = _playerName,
                SendIntervalMs = SendIntervalMs,
                GetPosition = ReadMyPosition,
                GetYaw = ReadMyYaw
            };
            _net.Start();
        }

        /// <summary>
        /// 给 Net 用：我现在的朝向（度）。
        ///
        /// 注意：**不能用 Player.main.transform.eulerAngles.y** ——
        /// 第一人称的视角是相机在转，玩家根节点的朝向基本不动。
        /// 视角的 yaw 存在 MainCameraControl.rotationX 里（就是它把相机左右转的那个值）。
        /// </summary>
        private float ReadMyYaw()
        {
            Player p = Player.main;
            if (p == null)
            {
                return 0f;
            }

            MainCameraControl mcc = MainCameraControl.main;
            if (mcc != null)
            {
                return mcc.rotationX;
            }

            return p.transform.eulerAngles.y;
        }

        /// <summary>给 Net 用：网络线程每 100ms 调它拿一次自己的位置。</summary>
        private Vector3? ReadMyPosition()
        {
            lock (_posLock)
            {
                return _hasPos ? (Vector3?)_pos : null;
            }
        }

        /// <summary>主线程：把收到的消息一条条处理掉。</summary>
        private void PumpNetwork()
        {
            if (_net == null)
            {
                return;
            }

            NetMessage msg;
            while (_net.TryRead(out msg))
            {
                switch (msg.Type)
                {
                    case "POS":
                        OnPos(msg);
                        break;
                    case "ANIM":
                        OnAnim(msg);
                        break;
                    case "HAND":
                        OnHand(msg);
                        break;
                    case "ANIMTRIG":
                        OnAnimTrig(msg);
                        break;
                    case "WELCOME":
                        break;   // Net 已经处理过了（分配 playerId）
                    default:
                        // 有新人进来 → 清掉上次发的缓存，下一次会把全部参数重发一遍
                        // （不然新来的人只能收到之后变化的参数，看不到当前状态）
                        if (msg.Type == "ROOM_JOINED" || msg.Type == "ROOM_MEMBER" || msg.Type == "ROOM_CREATED")
                        {
                            _lastAnimSent.Clear();
                        }

                        // ERROR 和房间相关的消息都交给大厅界面
                        if (_ui != null)
                        {
                            _ui.OnServerMessage(msg);
                        }
                        break;
                }
            }
        }

        // ---------------- 动画参数同步（ANIM） ----------------

        /// <summary>
        /// 每 0.1s 把自己 Animator 的参数值和上次发过的比一比，**变了才发**
        /// （ANIM name=value name=value ...）。
        /// 这样挥刀/用工具/跳跃/开 PDA/进载具 这些动作都会跟着同步。
        /// Trigger 类型读不出当前值（是一次性事件）→ 先跳过。
        /// </summary>
        private void SendAnimState()
        {
            if (_net == null)
            {
                return;
            }

            Player p = Player.main;
            if (p == null)
            {
                return;
            }

            Animator a = p.playerAnimator;
            if (a == null)
            {
                return;
            }

            _animTimer += Time.unscaledDeltaTime;
            if (_animTimer < 0.033f)
            {
                return;
            }
            _animTimer = 0f;

            // 每 2 秒全量重发一次。
            // 接收方在切场景（Main / Essentials / IceCliffs）时会清空 _remotePlayers 重建 →
            // 只靠"增量"的话重建之后只收到那几个变了的参数（其余全丢）→ 就会显示成残缺的姿势。
            _animFullTimer += 0.033f;
            if (_animFullTimer >= 2f)
            {
                _animFullTimer = 0f;
                _lastAnimSent.Clear();
                _lastHeldTech = "?";
            }

            AnimatorControllerParameter[] ps = a.parameters;
            List<string> changed = null;

            for (int i = 0; i < ps.Length; i++)
            {
                AnimatorControllerParameter q = ps[i];
                if (q.type == AnimatorControllerParameterType.Trigger)
                {
                    continue;
                }

                string v;
                switch (q.type)
                {
                    case AnimatorControllerParameterType.Float:
                        v = a.GetFloat(q.name).ToString("F2", CultureInfo.InvariantCulture);
                        break;
                    case AnimatorControllerParameterType.Int:
                        v = a.GetInteger(q.name).ToString(CultureInfo.InvariantCulture);
                        break;
                    default:
                        v = a.GetBool(q.name) ? "1" : "0";
                        break;
                }

                string old;
                if (!_lastAnimSent.TryGetValue(q.name, out old) || old != v)
                {
                    _lastAnimSent[q.name] = v;
                    if (changed == null)
                    {
                        changed = new List<string>();
                    }
                    changed.Add(q.name + "=" + v);
                }
            }

            if (changed != null)
            {
                _net.Send("ANIM", changed.ToArray());
            }

            // 手持道具（TechType）变了 → 发 HAND（让对面把模型换成正确的）
            string h = GetHeldTech();
            if (h != _lastHeldTech)
            {
                _lastHeldTech = h;
                _net.Send("HAND", h);
            }
        }

        // ---------------- 手持道具模型同步（HAND） ----------------

        private string _lastHeldTech = "?";
        private readonly Dictionary<int, string> _pendingHand = new Dictionary<int, string>();

        private string GetHeldTech()
        {
            try
            {
                Inventory inv = Inventory.main;
                if (inv == null || inv.quickSlots == null) return "";
                InventoryItem it = inv.quickSlots.heldItem;
                if (it == null || it.item == null) return "";
                return CraftData.GetTechType(it.item.gameObject).ToString();
            }
            catch { return ""; }
        }

        private void OnAnimTrig(NetMessage msg)
        {
            if (msg.Args.Length < 2) return;
            int id = msg.IntArg(0);
            if (_net != null && id == _net.PlayerId) return;
            RemotePlayer rp;
            if (!_remotePlayers.TryGetValue(id, out rp) || rp.Animator == null) return;
            string nm = msg.Arg(1);
            if (nm.StartsWith("#"))
            {
                int n;
                if (int.TryParse(nm.Substring(1), out n)) rp.Animator.SetTrigger(n);
            }
            else rp.Animator.SetTrigger(nm);
        }

        private void OnHand(NetMessage msg)
        {
            if (msg.Args.Length < 2) return;
            int id = msg.IntArg(0);
            if (_net != null && id == _net.PlayerId) return;
            string tech = msg.Arg(1);

            RemotePlayer rp;
            if (_remotePlayers.TryGetValue(id, out rp) && rp.Go != null)
            {
                AttachHeldModel(rp, tech);
            }
            else
            {
                _pendingHand[id] = tech;
            }
        }

        private void AttachHeldModel(RemotePlayer rp, string tech)
        {
            if (rp.HeldTech == tech) return;
            rp.HeldTech = tech;

            if (rp.HeldModel != null)
            {
                Destroy(rp.HeldModel);
                rp.HeldModel = null;
            }
            if (string.IsNullOrEmpty(tech)) return;

            TechType tt;
            try { tt = (TechType)Enum.Parse(typeof(TechType), tech); }
            catch { return; }

            UWE.CoroutineHost.StartCoroutine(LoadHeldModel(rp, tt, tech));
        }

        private System.Collections.IEnumerator LoadHeldModel(RemotePlayer rp, TechType tt, string tech)
        {
            TaskResult<GameObject> result = new TaskResult<GameObject>();
            yield return CraftData.InstantiateFromPrefabAsync(tt, result, false);

            GameObject go = null;
            try { go = result.Get(); } catch { }
            if (go == null) yield break;
            if (rp.HeldTech != tech) { Destroy(go); yield break; }

            try
            {
                // 这个 prefab 是"世界里的拾取物"版本 —— 带 Rigidbody 会往下掉，删掉它
                foreach (Rigidbody rb in go.GetComponentsInChildren<Rigidbody>(true)) Destroy(rb);
                foreach (Collider c in go.GetComponentsInChildren<Collider>(true)) Destroy(c);

                Transform socket = FindHandSocket(rp.Go);
                ModelPlug plug = go.GetComponent<ModelPlug>();
                Log.LogInfo("BZM: 手持模型 " + tech + " 载入 go=" + go.name
                    + " plug=" + (plug != null) + " socket=" + (socket != null ? socket.name : "null"));

                if (socket != null)
                {
                    if (plug != null) ModelPlug.PlugIntoSocket(plug, socket);
                    // 世界拾取物的脚本（Pickupable 等）会把模型抢去挂到 CellRoot → 留在原地。
                    // 全部 MonoBehaviour 拆掉（先 Plug 完再拆，plug 要留着用）。
                    foreach (MonoBehaviour mb in go.GetComponentsInChildren<MonoBehaviour>(true)) Destroy(mb);
                    if (go.transform.parent != socket) go.transform.SetParent(socket, true);
                    Log.LogInfo("BZM: 手持模型父节点=" + (go.transform.parent != null ? go.transform.parent.name : "null")
                        + " 是克隆子物体=" + go.transform.IsChildOf(rp.Go.transform));
                }
                rp.HeldModel = go;
            }
            catch (Exception e)
            {
                Log.LogWarning("BZM: 手持模型挂接失败: " + e.Message);
                Destroy(go);
            }
        }

        private static Transform FindHandSocket(GameObject clone)
        {
            if (Player.main == null || Player.main.socketRightHand == null) return null;
            string nm = Player.main.socketRightHand.name;
            foreach (Transform t in clone.GetComponentsInChildren<Transform>(true))
            {
                if (t.name == nm) return t;
            }
            return null;
        }

        private void OnAnim(NetMessage msg)
        {
            if (msg.Args.Length < 2)
            {
                return;
            }

            int id = msg.IntArg(0);
            if (_net != null && id == _net.PlayerId)
            {
                return;
            }

            RemotePlayer rp;
            if (_remotePlayers.TryGetValue(id, out rp) && rp.Go != null && rp.Animator != null)
            {
                bool first = !rp.GotAnim;
                ApplyAnimValues(rp, msg.Args, 1);
                if (first)
                {
                    Log.LogInfo("BZM: 收到 id=" + id + " 的 ANIM 参数 " + (msg.Args.Length - 1)
                        + " 个 → 用发送者的动画状态");
                }
            }
            else
            {
                // 模型还没建出来（或还没找到 Animator）→ 先存着
                List<string> list;
                if (!_pendingAnim.TryGetValue(id, out list))
                {
                    list = new List<string>();
                    _pendingAnim[id] = list;
                }
                for (int i = 1; i < msg.Args.Length; i++)
                {
                    list.Add(msg.Args[i]);
                }
            }
        }

        /// <summary>把 "name=value" 列表套到某个远程玩家的 Animator 上（按参数类型解析）。</summary>
        private static void ApplyAnimValues(RemotePlayer rp, string[] args, int start)
        {
            if (rp.ParamTypes == null)
            {
                rp.ParamTypes = new Dictionary<string, AnimatorControllerParameterType>();
                AnimatorControllerParameter[] ps = rp.Animator.parameters;
                for (int i = 0; i < ps.Length; i++)
                {
                    rp.ParamTypes[ps[i].name] = ps[i].type;
                }
            }

            for (int i = start; i < args.Length; i++)
            {
                string s = args[i];
                int eq = s.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                string name = s.Substring(0, eq);
                string val = s.Substring(eq + 1);

                AnimatorControllerParameterType type;
                if (!rp.ParamTypes.TryGetValue(name, out type))
                {
                    continue;   // 不是这个动画器的参数
                }

                switch (type)
                {
                    case AnimatorControllerParameterType.Float:
                        float f;
                        if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out f))
                        {
                            rp.Animator.SetFloat(name, f);
                        }
                        break;
                    case AnimatorControllerParameterType.Int:
                        int n;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                        {
                            rp.Animator.SetInteger(name, n);
                        }
                        break;
                    case AnimatorControllerParameterType.Bool:
                        rp.Animator.SetBool(name, val == "1");
                        break;
                }
            }

            rp.GotAnim = true;
        }

        /// <summary>每 5 秒打一行：我是谁、收到谁的 POS 多少个、画了几个球。带 PID 区分两个实例。</summary>
        private void DiagPosRx()
        {
            _posRxTimer += Time.unscaledDeltaTime;
            if (_posRxTimer < 5f)
            {
                return;
            }
            _posRxTimer = 0f;

            string counts = "";
            foreach (System.Collections.Generic.KeyValuePair<int, int> kv in _posRx)
            {
                counts += "id" + kv.Key + "=" + kv.Value + " ";
            }

            int pid = 0;
            try { pid = System.Diagnostics.Process.GetCurrentProcess().Id; } catch { }

            Log.LogInfo("BZM-DIAG pid=" + pid
                + " myId=" + (_net != null ? _net.PlayerId : 0)
                + " inRoom=" + (_ui != null && _ui.InRoom)
                + " 收到POS[" + counts + "]"
                + " 球数=" + _remotePlayers.Count);
            _posRx.Clear();

            try
            {
                Animator la = Player.main != null ? Player.main.playerAnimator : null;
                string rs = "";
                foreach (KeyValuePair<int, RemotePlayer> kv2 in _remotePlayers)
                {
                    rs += " id" + kv2.Key + "{got=" + (kv2.Value.GotAnim ? 1 : 0)
                        + " " + AnimaBrief(kv2.Value.Animator) + "}";
                    RemotePlayer rq = kv2.Value;
                    if (rq.HeldModel != null && rq.Go != null)
                    {
                        rs += " HM{parent=" + (rq.HeldModel.transform.parent != null ? rq.HeldModel.transform.parent.name : "null")
                            + " hmpos=" + rq.HeldModel.transform.position.ToString("F1")
                            + " gopos=" + rq.Go.transform.position.ToString("F1")
                            + " sockpos=" + (rq.HeldModel.transform.parent != null ? rq.HeldModel.transform.parent.position.ToString("F1") : "-")
                            + "}";
                    }
                }
                Log.LogInfo("BZM-ADIAG pid=" + pid + " local{" + AnimaBrief(la) + "}" + rs);
            }
            catch (Exception e)
            {
                Log.LogWarning("BZM-ADIAG 失败: " + e.Message);
            }
        }

        private static string AnimaBrief(Animator a)
        {
            if (a == null)
            {
                return "null";
            }
            try
            {
                return "uw=" + (a.GetBool("is_underwater") ? 1 : 0)
                    + " truck=" + (a.GetBool("piloting_seatruck") ? 1 : 0)
                    + " htool=" + (a.GetBool("holding_tool") ? 1 : 0)
                    + " utool=" + (a.GetBool("using_tool") ? 1 : 0)
                    + " hknife=" + (a.GetBool("holding_knife") ? 1 : 0)
                    + " ms=" + a.GetFloat("move_speed").ToString("F1", CultureInfo.InvariantCulture);
            }
            catch
            {
                return "err";
            }
        }

        /// <summary>POS &lt;id&gt; &lt;x&gt; &lt;y&gt; &lt;z&gt;</summary>
        private void OnPos(NetMessage msg)
        {
            if (msg.Args.Length < 4)
            {
                return;
            }

            int id = msg.IntArg(0);
            float x, y, z;
            if (!float.TryParse(msg.Arg(1), NumberStyles.Float, CultureInfo.InvariantCulture, out x)) return;
            if (!float.TryParse(msg.Arg(2), NumberStyles.Float, CultureInfo.InvariantCulture, out y)) return;
            if (!float.TryParse(msg.Arg(3), NumberStyles.Float, CultureInfo.InvariantCulture, out z)) return;

            float yaw = 0f;
            if (msg.Args.Length >= 5)
            {
                float.TryParse(msg.Arg(4), NumberStyles.Float, CultureInfo.InvariantCulture, out yaw);
            }

            if (!_posRx.ContainsKey(id))
            {
                _posRx[id] = 0;
            }
            _posRx[id]++;

            if (_net != null && id == _net.PlayerId)
            {
                return;   // 自己的不用画
            }

            _incoming.Enqueue(new IncomingSample
            {
                Id = id,
                Pos = new Vector3(x, y, z),
                Yaw = yaw,
                Time = msg.RecvTime   // 用"收到那一刻"的时间，不是处理时刻
            });
        }
    }

    /// <summary>插件基本信息（BepInEx 用它们来识别你的 mod）。</summary>
    internal static class PluginInfo
    {
        public const string GUID = "com.jiangchengeee.bzm";
        public const string Name = "Below Zero Multiplayer";
        public const string Version = "0.0.1";
    }
}
