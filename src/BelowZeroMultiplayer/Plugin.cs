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
using BepInEx.Configuration;
using BepInEx.Logging;
using BelowZeroMultiplayer.WorldState;
using BelowZeroMultiplayer.WorldSync.Core;
using RootMotion.FinalIK;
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
    public partial class Plugin : BaseUnityPlugin
    {
        /// <summary>给别的类用的日志器。</summary>
        internal static ManualLogSource Log;

        // ---------------- 网络配置 ----------------
        // 现在放在 BepInEx 配置文件里（BepInEx/config/com.jiangchengeee.bzm.cfg）
        // 默认连云服务器；想连本机就改成 127.0.0.1
        private string _serverHost;
        private string _transport;
        private int _serverPort;
        private const int SendIntervalMs = 33;           // 30 Hz（每 33ms 发一次）

        // ---------------- 玩家身份 ----------------
        /// <summary>
        /// 玩家名字。
        ///
        /// 游戏本身**没有**"玩家名"这个概念 —— 它是单机游戏，没有账号系统。
        /// 但联机必须有：聊天要知道是谁说的，房间要知道谁是房主。
        /// 所以这个名字是联机系统自己加上去的。Steam 玩家优先用 Steam
        /// 昵称；无名玩家使用与匿名身份一起保存的 Explorer-XXXX。
        /// </summary>
        private string _playerName;
        private string _playerIdentity = "";
        private PlayerIdentityResolver _identityResolver;
        private bool _identityResolved;
        private bool _allowSteamNameRefresh;
        private bool _steamNameResolved;
#if BZM_E2E
        private string _identitySource = "";
        private string _localIdentityPath = "";
        private string _localIdentityOutcome = "";
        private string _identityOverride = "";
        private bool _uiPreviewShown;
#endif

        internal string NetworkPlayerIdentity
        {
            get { return _playerIdentity; }
        }

        internal string NetworkPlayerName
        {
            get { return _playerName; }
        }

#if BZM_E2E
        internal string NetworkIdentitySourceForTest
        {
            get { return _identitySource; }
        }

        internal string LocalIdentityPathForTest
        {
            get { return _localIdentityPath; }
        }

        internal string LocalIdentityOutcomeForTest
        {
            get { return _localIdentityOutcome; }
        }
#endif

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

        private static string TryGetSteamIdentity()
        {
            try
            {
                ulong steamID = Steamworks.SteamUser.GetSteamID().m_SteamID;
                if (steamID != 0)
                    return "steam:" + steamID.ToString(CultureInfo.InvariantCulture);
            }
            catch
            {
                // Steamworks may still be initializing after plugin Awake.
            }
            return "";
        }

        /// <summary>
        /// Steam 昵称通常要晚一点才拿得到 —— 插件加载（Awake）比 Steamworks 初始化更早。
        /// 所以这里每帧试一次，拿到就改名字并告诉服务器。
        /// </summary>
        private void TryResolveName()
        {
            if (!_allowSteamNameRefresh || _steamNameResolved)
            {
                return;
            }

            string n = TryGetSteamName();
            if (string.IsNullOrEmpty(n))
            {
                return;
            }

            _steamNameResolved = true;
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
        private const double InterpDelay = 0.12;   // 和 EntInterpDelay 一致：不然人在车里时 POS 比车新 54ms → 模型飘出车外
        private const double EntInterpDelay = 0.12;   // 载具：UDP 到达间隔 max ~89ms > 66ms 缓冲 → 会用 120ms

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
            public RemoteVitalsHud Vitals;                               // 头顶 血/氧/食/水 圆环（Nitrox 式）
            public bool VitalsTried;
            public FullBodyBipedIK IK;                                   // 只用来做驾驶座“双手扶舵”的 IK
            public Vector3 LastPos;                                      // 上一帧位置（算速度用）
            public double LastTime;
            public Vector3 Smoothed;                                     // 平滑后的本地速度（动画用）
            public bool GotAnim;                                         // 收到过发送者的 ANIM 参数
            public Dictionary<string, AnimatorControllerParameterType> ParamTypes;
            public string HeldTech;                                      // 对方手里拿的 TechType
            public GameObject HeldModel;                                 // 对面手里那个模型
            // 瞬时布尔（using_tool / using_tool_alt）刚被设 true 的帧号
            public readonly Dictionary<string, int> PulseTrueFrame = new Dictionary<string, int>();
            public readonly List<string> DeferredFalse = new List<string>();   // 等下一帧再设回 false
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
            _instance = this;
            Log = Logger;
            _worldLeaseReplication = new WorldLeaseReplication(this);
            _seaTruckTopology =
                new SeaTruckTopologyReplication(this, _worldLeaseReplication);
            _simulationOwnership = new SimulationOwnershipReplication(this);
            _vehiclePhysicsGate = new VehicleLocalPhysicsGate(this);
            _containerReplication = new ContainerReplication(this, _worldLeaseReplication);
            _energyReplication = new EnergyReplication(
                this, _worldLeaseReplication);
            _baseReplication = new BaseReplication(this, _worldLeaseReplication);
            _durableEntityReplication =
                new DurableEntityReplication(
                    this, _worldLeaseReplication, _simulationOwnership);
            _playerStateReplication = new PlayerStateReplication(this);
            _worldRuntimeReplication = new WorldRuntimeReplication(this);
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
            _transport = Config.Bind("网络", "Transport", "tcp",
                "传输方式：tcp = 原来的一条 TCP 长连接；kcp = UDP（KCP 可靠通道 + 裸 UDP 不可靠通道，服务器要开 -net both）").Value;
#if BZM_E2E
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BZM_E2E_ROLE")))
            {
                string testHost = Environment.GetEnvironmentVariable("BZM_E2E_SERVER_HOST");
                string testPort = Environment.GetEnvironmentVariable("BZM_E2E_SERVER_PORT");
                int parsedPort;
                if (!string.IsNullOrEmpty(testHost)) _serverHost = testHost;
                if (!string.IsNullOrEmpty(testPort)
                    && int.TryParse(testPort, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out parsedPort))
                    _serverPort = parsedPort;
                _transport = "tcp";
                string testTransport = Environment.GetEnvironmentVariable(
                    "BZM_E2E_TRANSPORT");
                if (testTransport == "kcp" || testTransport == "tcp")
                    _transport = testTransport;
            }
#endif
            Log.LogInfo("BZM: 服务器地址 = " + _serverHost + ":" + _serverPort + " 传输=" + _transport);
            Log.LogInfo("BZM: 游戏语言 = " + Loc.CurrentLanguage);

            _playerName = "玩家";
#if BZM_E2E
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BZM_E2E_ROLE")))
                _identityOverride = Environment.GetEnvironmentVariable("BZM_E2E_IDENTITY") ?? "";
#endif
            ConfigureIdentityResolution();

            // 启动时把上次留下的"临时房间存档"清掉（bzm_*）
            // 联机世界不再提供保存到本地单机存档的入口。
            int cleaned = SaveFiles.CleanRoomSaves();
            if (cleaned > 0)
            {
                Log.LogInfo("BZM: 启动时清理了 " + cleaned + " 个临时房间存档");
            }

            _showVitalsCfg = Config.Bind("界面", "ShowTeammateVitals", true,
                "队友头顶显示 血/氧/食/水 圆环（Ctrl+R 房间页里也能开关）");
            _showVitals = _showVitalsCfg.Value;

            CreateUI();
            // Identity must be final before HELLO: an early HELLO with an
            // empty identity would make the server allocate a fallback ID
            // that later could not safely be migrated.
            TryResolveIdentity();
#if BZM_E2E
            _worldStateTestDriver = WorldStateTestDriver.Create(
                this, _ui, _containerReplication, _energyReplication,
                _worldRuntimeReplication);
            _uiClickTestDriver = UiClickTestDriver.Create(_ui);
#endif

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
            _ui.NetGetter = () => _net;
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
#if BZM_E2E
        private void TryShowUiPreview()
        {
            if (_uiPreviewShown || _ui == null || !IsMainMenuReadyForTest) return;
            string page = Environment.GetEnvironmentVariable("BZM_UI_PREVIEW");
            if (string.IsNullOrEmpty(page)) return;
            _uiPreviewShown = true;
            if (page == "room") _ui.OpenRoomPageForPreview();
            else if (page == "detail") _ui.OpenDetailPageForPreview();
            else if (page == "myrooms") _ui.OpenMyRoomsPageForPreview();
            else _ui.OpenWorldPageForPreview(page == "create");
        }
#endif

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

            if (_ui.HasActiveSession)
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
                Log.LogInfo("BZM-ANIM playerAnimator 在 " + a.gameObject.name);

                AnimatorClipInfo[] clips = a.GetCurrentAnimatorClipInfo(0);
                string cn = "";
                for (int i = 0; i < clips.Length; i++) cn += clips[i].clip.name + " ";
                Log.LogInfo("BZM-ANIM 当前clip: " + cn + "  speed=" + a.speed);

                // 诊断：这个动画器有几层、每层在播什么（挥刀可能不在第 0 层）
                Log.LogInfo("BZM-ANIM layers=" + a.layerCount + " cullingMode=" + a.cullingMode);
                for (int l = 0; l < a.layerCount; l++)
                {
                    AnimatorClipInfo[] lc = a.GetCurrentAnimatorClipInfo(l);
                    string ln = "";
                    for (int i = 0; i < lc.Length; i++) ln += lc[i].clip.name + " ";
                    AnimatorStateInfo si = a.GetCurrentAnimatorStateInfo(l);
                    Log.LogInfo("BZM-ANIM layer" + l + " weight=" + a.GetLayerWeight(l)
                        + " hash=" + si.fullPathHash + " clip=" + ln);
                }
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
        private readonly int[] _lastStateHash = new int[16];
        private bool _lastGuiUsing;
        private readonly System.Collections.Generic.Dictionary<string, string> _lastAnimSent =
            new System.Collections.Generic.Dictionary<string, string>();
        private readonly System.Collections.Generic.Dictionary<int, List<string>> _pendingAnim =
            new System.Collections.Generic.Dictionary<int, List<string>>();

        private readonly System.Collections.Generic.Dictionary<int, int> _posRx =
            new System.Collections.Generic.Dictionary<int, int>();
        private float _posRxTimer;

        public static readonly System.Collections.Concurrent.ConcurrentQueue<string> TriggerQueue =
            new System.Collections.Concurrent.ConcurrentQueue<string>();

        // ---------------- “同一时间只有一个人建造”的锁 ----------------
        // 本地 Construct 成功推进 → LocalBuildPulse 时间戳；每 0.5 秒广播 BUILDING。
        // 收到别人的 BUILDING → OtherBuildAt/OtherBuildPid（1.5 秒有效）。
        // 规则：对方在建造 且 对方 playerId 更小（低 id 优先）→ 禁止本地建造枪输入。
        private static Plugin _instance;

        internal static string CurrentPlayerIdentity
        {
            get { return _instance != null ? _instance._playerIdentity : ""; }
        }
        public static float LocalBuildPulse = -999f;
        public static float OtherBuildAt = -999f;
        public static int OtherBuildPid;
        private float _buildSendAt;

        public static bool AllowBuilderInput()
        {
            int my = _instance != null && _instance._net != null ? _instance._net.PlayerId : 0;
            if (my != 0 && OtherBuildPid != 0 && OtherBuildPid < my
                && Time.unscaledTime - OtherBuildAt < 1.5f)
            {
                return false;
            }
            return true;
        }

        public static void NotifyLocalConstructing()
        {
            LocalBuildPulse = Time.unscaledTime;
        }

        /// <summary>一个物体的 uid（UniqueIdentifier.Id）；没有就返回 ""。</summary>
        public static string UidOf(Transform t)
        {
            if (t == null) return "";
            UniqueIdentifier ui = t.GetComponent<UniqueIdentifier>();
            if (ui == null) ui = t.GetComponentInParent<UniqueIdentifier>();
            return ui != null ? ui.Id : "";
        }

        /// <summary>
        /// 车辆入口先向服务器申请独占驾驶权；获批后才执行原版“坐进驾驶位”。
        /// 返回值 true 表示可立即执行（单机或已是当前驾驶员）。
        /// </summary>
        internal static bool RequestVehicleEntry(
            string uid, Action onGranted, Action<string> onDenied)
        {
            Plugin inst = _instance;
            if (inst == null || inst._simulationOwnership == null) return true;
            return inst._simulationOwnership.RequestVehicleEntry(
                uid, onGranted, onDenied);
        }

        // ---------------- 玩家状态（血量/食物/水/氧气） ----------------

        private bool _showVitals = true;

        public static bool ShowTeammateVitals
        {
            get { Plugin i = _instance; return i == null || i._showVitals; }
        }

        public static void ToggleTeammateVitals()
        {
            Plugin i = _instance;
            if (i == null) return;
            i._showVitals = !i._showVitals;
            try { if (i._showVitalsCfg != null) i._showVitalsCfg.Value = i._showVitals; } catch { }
            Log.LogInfo("BZM: 队友头顶状态显示 = " + i._showVitals);
        }

        private ConfigEntry<bool> _showVitalsCfg;

        private void UpdateRemoteVitalsHuds()
        {
            if (_remotePlayers.Count == 0) return;
            foreach (KeyValuePair<int, RemotePlayer> kv in _remotePlayers)
            {
                RemotePlayer rp = kv.Value;
                if (rp == null || rp.Vitals == null) continue;
                PlayerVitals v;
                if (_remoteVitals.TryGetValue(kv.Key, out v) && Time.unscaledTime - v.At <= 5f)
                {
                    rp.Vitals.SetValues(v.Health, v.MaxHealth, v.Oxygen, v.MaxOxygen, v.Food, v.Water);
                }
            }
        }

        private class PlayerVitals
        {
            public float Health, MaxHealth, Food, Water, Oxygen, MaxOxygen, Temp, MaxTemp;
            public float At;
        }
        private readonly Dictionary<int, PlayerVitals> _remoteVitals = new Dictionary<int, PlayerVitals>();
        private float _vitalsSendAt;

        private void PollPlayerVitals()
        {
            if (_net == null || _net.PlayerId == 0) return;
            if (Time.unscaledTime < _vitalsSendAt) return;
            _vitalsSendAt = Time.unscaledTime + 1f;

            Player p = Player.main;
            if (p == null || p.liveMixin == null || p.oxygenMgr == null) return;
            Survival sv = p.GetComponent<Survival>();
            float food = sv != null ? sv.food : 0f;
            float water = sv != null ? sv.water : 0f;
            BodyTemperature bt = p.GetComponent<BodyTemperature>();
            float heat = bt != null ? bt.currentBodyHeatValue : 0f;
            float maxHeat = bt != null ? bt.maxBodyHeatValue : 100f;
            _net.Send("PSTAT",
                p.liveMixin.health.ToString("F1", CultureInfo.InvariantCulture),
                p.liveMixin.maxHealth.ToString("F1", CultureInfo.InvariantCulture),
                food.ToString("F1", CultureInfo.InvariantCulture),
                water.ToString("F1", CultureInfo.InvariantCulture),
                p.oxygenMgr.GetOxygenAvailable().ToString("F1", CultureInfo.InvariantCulture),
                p.oxygenMgr.GetOxygenCapacity().ToString("F1", CultureInfo.InvariantCulture),
                heat.ToString("F1", CultureInfo.InvariantCulture),
                maxHeat.ToString("F1", CultureInfo.InvariantCulture));
        }

        private void OnPStat(NetMessage msg)
        {
            if (msg.Args.Length < 9) return;
            int id = msg.IntArg(0);
            if (_net != null && id == _net.PlayerId) return;
            PlayerVitals v = new PlayerVitals
            {
                Health = PF(msg.Arg(1)),
                MaxHealth = PF(msg.Arg(2)),
                Food = PF(msg.Arg(3)),
                Water = PF(msg.Arg(4)),
                Oxygen = PF(msg.Arg(5)),
                MaxOxygen = PF(msg.Arg(6)),
                Temp = PF(msg.Arg(7)),
                MaxTemp = PF(msg.Arg(8)),
                At = Time.unscaledTime
            };
            _remoteVitals[id] = v;
            if (_ui != null) _ui.MarkRoomPageDirty();
        }

        private bool _spawnNearHostLogged;

        private SeaTruckSegment FindTruckSegmentByUid(string uid)
        {
            if (string.IsNullOrEmpty(uid) || _truckSegCache == null) return null;
            for (int i = 0; i < _truckSegCache.Length; i++)
            {
                SeaTruckSegment s = _truckSegCache[i];
                if (s != null && UidOf(s.transform) == uid) return s;
            }
            return null;
        }

        private readonly Dictionary<int, Vector3> _remoteRespawn = new Dictionary<int, Vector3>();
        private readonly Dictionary<int, float> _remoteRespawnAt = new Dictionary<int, float>();
        private float _respawnSendAt;

        private void PollRespawnPoint()
        {
            if (_net == null || _net.PlayerId == 0) return;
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
            _net.Send("RESPAWN",
                rp.x.ToString("F1", CultureInfo.InvariantCulture),
                rp.y.ToString("F1", CultureInfo.InvariantCulture),
                rp.z.ToString("F1", CultureInfo.InvariantCulture),
                hasBed ? "1" : "0");
        }


        private void OnRespawn(NetMessage msg)
        {
            if (msg.Args.Length < 5) return;
            int id = msg.IntArg(0);
            if (_net != null && id == _net.PlayerId) return;
            // GetRespawnPosition() 在没有床/复活舱时会返回剧情检查点。
            // PollRespawnPoint() 已用第 4 个参数明确区分，不能把 hasBed=0
            // 的点写进“房主床位”缓存，否则加入者会被传到固定的海面检查点。
            if (msg.Arg(4) != "1")
            {
                _remoteRespawn.Remove(id);
                _remoteRespawnAt.Remove(id);
                return;
            }
            _remoteRespawn[id] = new Vector3(PF(msg.Arg(1)), PF(msg.Arg(2)), PF(msg.Arg(3)));
            _remoteRespawnAt[id] = Time.unscaledTime;
        }

        /// <summary>海蛟号整列最前面那节（跟 SeaTruckSegment.GetFirstSegment 一样的走法：朝 front 找 isFrontConnected==false）。</summary>
        private static SeaTruckSegment SeatruckFirstSegment(SeaTruckSegment s)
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
        private static IInteriorSpace FindInteriorForRespawnPoint(Vector3 rpPos)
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
        private static bool FindSafeSpawnPointNear(Vector3 center, float yaw, out Vector3 result)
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

        private bool _inWorldAnnounced;
        private bool _worldRestoreReady;

        /// <summary>存档加载完、出生传送也做完 → 告诉房间里的人“我进世界了”。</summary>
        private void TryAnnounceInWorld()
        {
            if (_inWorldAnnounced) return;
            if (_net == null || _net.PlayerId == 0) return;
            if (_ui == null || !_ui.HasActiveSession) return;
            if (_ui.IsInWorldSession && !_worldRestoreReady) return;
            if (Player.main == null || WaitScreen.IsWaiting) return;
            if (_spawnNearHost) return;   // 出生传送还没做完
            if (_ui.IsInWorldSession
                && Time.unscaledTime - _worldRestoreLoadedAt < 3f)
                return; // 给初始 baseline/拓扑/物品恢复留出稳定窗口
            _inWorldAnnounced = true;
            _net.Send("INWORLD");
            _containerReplication.RequestPublish(0.25f);
            _energyReplication.RequestPublish(0.25f);
            Log.LogInfo("BZM: 进入世界 → 发 INWORLD");
        }

        public static void ResetWorldAnnounce()
        {
            if (_instance != null)
            {
                _instance._inWorldAnnounced = false;
                _instance._worldRestoreReady = false;
                if (_instance._containerReplication != null)
                    _instance._containerReplication.ResetSession();
                if (_instance._worldLeaseReplication != null)
                    _instance._worldLeaseReplication.ResetSession();
                if (_instance._seaTruckTopology != null)
                    _instance._seaTruckTopology.ResetSession();
                if (_instance._simulationOwnership != null)
                    _instance._simulationOwnership.ResetSession();
                if (_instance._vehiclePhysicsGate != null)
                    _instance._vehiclePhysicsGate.ResetSession();
                WorldState.Patches.BaseMachineActivity.ResetSession();
                if (_instance._energyReplication != null)
                    _instance._energyReplication.ResetSession();
                if (_instance._baseReplication != null)
                    _instance._baseReplication.ResetSession();
                if (_instance._durableEntityReplication != null)
                    _instance._durableEntityReplication.ResetSession();
                if (_instance._playerStateReplication != null)
                    _instance._playerStateReplication.ResetSession();
                if (_instance._worldRuntimeReplication != null)
                    _instance._worldRuntimeReplication.ResetSession();
                _instance.ResetLoadedPresenceCache();
            }
        }

        /// <summary>
        /// Sends the active Unity object inventory before WORLD_RESTORE_REQ.
        /// The server can then include far active objects (for example a time
        /// capsule or a base kept loaded outside the player's coarse cell).
        /// </summary>
        internal static void ReportWorldSpatialMetadataForRestore()
        {
            if (_instance == null || _instance._net == null
                || !_instance.IsPersistentWorldSession) return;
            if (_instance._baseReplication != null)
                _instance._baseReplication.ReportLoadedEntities();
            if (_instance._containerReplication != null)
                _instance._containerReplication.ReportLoadedEntities();
            if (_instance._energyReplication != null)
                _instance._energyReplication.ReportLoadedEntities();
            _instance.ReportActiveArtifactPresence();
        }

        internal static void MarkWorldRestoreComplete(string worldId)
        {
            if (_instance == null || _instance._ui == null) return;
            if (!_instance._ui.IsInWorldSession || _instance._ui.WorldSessionId != worldId)
                return;
            // Restore overwrote local objects, so mutations observed while the
            // resync was in flight no longer describe the restored state.
            if (_instance._worldLeaseReplication != null)
                _instance._worldLeaseReplication.ResetSession();
            _instance._worldRestoreReady = true;
            if (_instance._seaTruckTopology != null)
                _instance._seaTruckTopology.OnRestoreComplete();
            _instance._worldRestoreLoadedAt = Time.unscaledTime;
            _instance._inWorldAnnounced = false;
            if (_instance._containerReplication != null)
                _instance._containerReplication.ReportEntityCells();
            if (_instance._energyReplication != null)
                _instance._energyReplication.ReportEntityCells();
            if (_instance._baseReplication != null)
                _instance._baseReplication.ReportEntityCells();
            if (_instance._playerStateReplication != null)
                _instance._playerStateReplication.OnWorldRestoreComplete();
        }

        private static Texture2D _newGameThumb;

        /// <summary>新游戏（没有存档截图）用的官方宣传图：插件目录下的 bzm_newgame.jpg。</summary>
        public static Texture2D GetNewGameThumbnail()
        {
            if (_newGameThumb != null) return _newGameThumb;
            try
            {
                string p = System.IO.Path.Combine(Paths.PluginPath, "bzm_newgame.jpg");
                if (System.IO.File.Exists(p))
                {
                    byte[] bytes = System.IO.File.ReadAllBytes(p);
                    Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                    tex.LoadImage(bytes);
                    _newGameThumb = tex;
                    return tex;
                }
                Log.LogWarning("BZM: 找不到默认宣传图 " + p);
            }
            catch (Exception e) { Log.LogWarning("BZM: 读默认宣传图失败: " + e.Message); }
            return null;
        }



        public struct VitalsEntry
        {
            public int Id;
            public string Name;
            public float Health, MaxHealth, Food, Water, Oxygen, MaxOxygen, Temp, MaxTemp;
        }

        /// <summary>左上角队伍面板用的数据：自己在最前，然后是有 PSTAT 的远程玩家。</summary>
        public static List<VitalsEntry> GetVitalsEntries()
        {
            List<VitalsEntry> list = new List<VitalsEntry>();
            Plugin inst = _instance;
            if (inst == null || inst._ui == null || !inst._ui.HasActiveSession) return list;
            if (Player.main == null) return list;

            int my = inst._net != null ? inst._net.PlayerId : 0;
            if (my != 0)
            {
                Player p = Player.main;
                Survival sv = p.GetComponent<Survival>();
                BodyTemperature bt = p.GetComponent<BodyTemperature>();
                VitalsEntry e = new VitalsEntry();
                e.Id = my;
                e.Name = inst._playerName ?? "Me";
                if (p.liveMixin != null) { e.Health = p.liveMixin.health; e.MaxHealth = p.liveMixin.maxHealth; }
                if (p.oxygenMgr != null) { e.Oxygen = p.oxygenMgr.GetOxygenAvailable(); e.MaxOxygen = p.oxygenMgr.GetOxygenCapacity(); }
                e.Food = sv != null ? sv.food : 0f;
                e.Water = sv != null ? sv.water : 0f;
                e.Temp = bt != null ? bt.currentBodyHeatValue : 0f;
                e.MaxTemp = bt != null ? bt.maxBodyHeatValue : 100f;
                list.Add(e);
            }

            foreach (KeyValuePair<int, PlayerVitals> kv in inst._remoteVitals)
            {
                PlayerVitals v = kv.Value;
                if (Time.unscaledTime - v.At > 5f) continue;
                VitalsEntry e = new VitalsEntry();
                e.Id = kv.Key;
                string nm = inst._ui.GetMemberName(kv.Key);
                e.Name = string.IsNullOrEmpty(nm) ? ("#" + kv.Key) : nm;
                e.Health = v.Health; e.MaxHealth = v.MaxHealth;
                e.Food = v.Food; e.Water = v.Water;
                e.Oxygen = v.Oxygen; e.MaxOxygen = v.MaxOxygen;
                e.Temp = v.Temp; e.MaxTemp = v.MaxTemp;
                list.Add(e);
            }
            return list;
        }


        // 玩家在哪个车厢里会影响出生点和远程座位 IK；拓扑本身由
        // SeaTruckTopologyReplication 经专用 lease 实时同步，不再冻结结构。
        private readonly Dictionary<int, string> _remoteTruckIn = new Dictionary<int, string>();
        private float _truckInSendAt;

        private string GetLocalTruckInUid()
        {
            SeaTruckSegment[] segs = _truckSegCache;
            if (segs == null) return "-";
            for (int i = 0; i < segs.Length; i++)
            {
                SeaTruckSegment s = segs[i];
                if (s == null) continue;
                if (s.GetPlayer() != null)
                {
                    string uid = UidOf(s.transform);
                    if (!string.IsNullOrEmpty(uid)) return uid;
                }
            }
            return "-";
        }

        private void PollTruckInside()
        {
            if (_net == null || _net.PlayerId == 0) return;
            if (Time.unscaledTime < _truckInSendAt) return;
            _truckInSendAt = Time.unscaledTime + 1f;
            _net.Send("TRUCK_IN", GetLocalTruckInUid());
        }

        private void OnTruckIn(NetMessage msg)
        {
            if (msg.Args.Length < 2) return;
            int id = msg.IntArg(0);
            if (_net != null && id == _net.PlayerId) return;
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

        // ---------------- 物品 / 库存同步（拾取 / 掉落） ----------------
        //
        // 身份用游戏自己的 UniqueIdentifier.Id（同一份存档两边一样）。
        // 拾取：本地 Inventory.Pickup 成功 → 发 ITEM_PICK <uid> → 对面把同一个 uid 的
        //       Pickupable 也 Pickup(false)（变成“不在世界里”的状态）
        // 掉落：本地 Pickupable.Drop 之后 → 发 ITEM_DROP <uid> <techType> <pos> <rot>
        //       → 对面找 uid：找得到就让它原地 Drop 回来；找不到（比如刚造出来的新物品）
        //         就用 TechType 实例化一个、把 uid 设回去。

        private bool _applyingRemoteItem;
        private readonly HashSet<string> _itemMissingLogged = new HashSet<string>();
        public static bool InPlaceTool;

        private static string ItemUid(Pickupable p)
        {
            if (p == null) return "";
            UniqueIdentifier ui = p.GetComponent<UniqueIdentifier>();
            if (ui == null) ui = p.GetComponentInParent<UniqueIdentifier>();
            return ui != null ? ui.Id : "";
        }

        public static void NotifyLocalItemPicked(Pickupable p)
        {
            Plugin inst = _instance;
            if (inst == null || inst._applyingRemoteItem || inst._net == null || p == null) return;
            string uid = ItemUid(p);
            if (string.IsNullOrEmpty(uid))
            {
                if (inst._itemMissingLogged.Add("pick:" + p.name))
                    Log.LogWarning("BZM-ITEM 捡起的物品没有 UniqueIdentifier: " + p.name + "（跳过同步）");
                return;
            }
            if (inst.IsPersistentWorldSession)
            {
                inst._worldLeaseReplication.QueueMutation("worlditem:" + uid, release =>
                {
                    inst._net.Send("ENTITY_REMOVE", "worlditem", uid);
                    release();
                });
            }
            else
            {
                inst._net.Send("ITEM_PICK", uid);
            }
            Log.LogInfo("BZM-ITEM 本地捡起 → uid=" + uid + " " + p.GetTechType());
        }

        public static void NotifyLocalItemDropped(Pickupable p)
        {
            Plugin inst = _instance;
            if (inst == null || InPlaceTool || inst._applyingRemoteItem || inst._net == null || p == null) return;
            string uid = ItemUid(p);
            if (string.IsNullOrEmpty(uid))
            {
                if (inst._itemMissingLogged.Add("drop:" + p.name))
                    Log.LogWarning("BZM-ITEM 丢下的物品没有 UniqueIdentifier: " + p.name + "（跳过同步）");
                return;
            }
            Vector3 pos = p.transform.position;
            Quaternion rot = p.transform.rotation;
            string tech = ((int)p.GetTechType()).ToString(CultureInfo.InvariantCulture);
            string px = pos.x.ToString("R", CultureInfo.InvariantCulture);
            string py = pos.y.ToString("R", CultureInfo.InvariantCulture);
            string pz = pos.z.ToString("R", CultureInfo.InvariantCulture);
            string qx = rot.x.ToString("R", CultureInfo.InvariantCulture);
            string qy = rot.y.ToString("R", CultureInfo.InvariantCulture);
            string qz = rot.z.ToString("R", CultureInfo.InvariantCulture);
            string qw = rot.w.ToString("R", CultureInfo.InvariantCulture);
            if (inst.IsPersistentWorldSession)
            {
                inst._worldLeaseReplication.QueueMutation("worlditem:" + uid, release =>
                {
                    inst._net.Send("ENTITY_FIELDS", "worlditem", uid,
                        "tech", tech, "kind", "drop",
                        "x", px, "y", py, "z", pz,
                        "qx", qx, "qy", qy, "qz", qz, "qw", qw);
                    release();
                });
            }
            else
            {
                inst._net.Send("ITEM_DROP", uid, tech, px, py, pz, qx, qy, qz, qw);
            }
            Log.LogInfo("BZM-ITEM 本地丢下 → uid=" + uid + " " + p.GetTechType());
        }

        internal static Pickupable FindPickupableByUid(string uid)
        {
            UniqueIdentifier ui;
            if (UniqueIdentifier.TryGetIdentifier(uid, out ui) && ui != null)
            {
                Pickupable p = ui.GetComponent<Pickupable>();
                if (p == null) p = ui.GetComponentInParent<Pickupable>();
                if (p != null) return p;
            }
            // 拾取后 gameObject 被 SetActive(false)，TryGetIdentifier 可能找不到 → 全扫一遍
            Pickupable[] all = UnityEngine.Resources.FindObjectsOfTypeAll<Pickupable>();
            for (int i = 0; i < all.Length; i++)
            {
                Pickupable p = all[i];
                if (p == null) continue;
                if (!p.gameObject.scene.IsValid()) continue;
                UniqueIdentifier u = p.GetComponent<UniqueIdentifier>();
                if (u == null) u = p.GetComponentInParent<UniqueIdentifier>();
                if (u != null && u.Id == uid) return p;
            }
            return null;
        }

        private void OnItemPick(NetMessage msg)
        {
            if (msg.Args.Length < 2) return;
            int id = msg.IntArg(0);
            if (_net != null && id == _net.PlayerId) return;
            string uid = msg.Arg(1);

            Pickupable p = FindPickupableByUid(uid);
            if (p == null)
            {
                Log.LogInfo("BZM-ITEM 对面捡起，但本地找不到 uid=" + uid);
                return;
            }
            if (!p.gameObject.activeInHierarchy) return;   // 本地也已经不在世界里了

            _applyingRemoteItem = true;
            try { p.Pickup(false); }
            catch (Exception e) { Log.LogWarning("BZM-ITEM 应用拾取失败: " + e.Message); }
            finally { _applyingRemoteItem = false; }
            Log.LogInfo("BZM-ITEM 对面捡起 → 本地移除 uid=" + uid + " " + p.GetTechType());
        }

        private void OnItemDrop(NetMessage msg)
        {
            if (msg.Args.Length < 10) return;
            int id = msg.IntArg(0);
            if (_net != null && id == _net.PlayerId) return;
            string uid = msg.Arg(1);
            TechType tt = (TechType)msg.IntArg(2);
            float x, y, z, qx, qy, qz, qw;
            if (!float.TryParse(msg.Arg(3), NumberStyles.Float, CultureInfo.InvariantCulture, out x)) return;
            if (!float.TryParse(msg.Arg(4), NumberStyles.Float, CultureInfo.InvariantCulture, out y)) return;
            if (!float.TryParse(msg.Arg(5), NumberStyles.Float, CultureInfo.InvariantCulture, out z)) return;
            if (!float.TryParse(msg.Arg(6), NumberStyles.Float, CultureInfo.InvariantCulture, out qx)) return;
            if (!float.TryParse(msg.Arg(7), NumberStyles.Float, CultureInfo.InvariantCulture, out qy)) return;
            if (!float.TryParse(msg.Arg(8), NumberStyles.Float, CultureInfo.InvariantCulture, out qz)) return;
            if (!float.TryParse(msg.Arg(9), NumberStyles.Float, CultureInfo.InvariantCulture, out qw)) return;
            Vector3 pos = new Vector3(x, y, z);
            Quaternion rot = new Quaternion(qx, qy, qz, qw);

            Pickupable p = FindPickupableByUid(uid);
            if (p != null)
            {
                ApplyRemoteDrop(p, pos, rot);
            }
            else
            {
                StartCoroutine(SpawnDroppedItem(uid, tt, pos, rot));
            }
        }

        private void ApplyRemoteDrop(Pickupable p, Vector3 pos, Quaternion rot)
        {
            _applyingRemoteItem = true;
            try
            {
                p.transform.position = pos;
                p.transform.rotation = rot;
                p.Drop(pos, Vector3.zero, false);
            }
            catch (Exception e) { Log.LogWarning("BZM-ITEM 应用掉落失败: " + e.Message); }
            finally { _applyingRemoteItem = false; }
            Log.LogInfo("BZM-ITEM 对面丢下 → 本地掉落 uid=" + ItemUid(p));
        }

        private System.Collections.IEnumerator SpawnDroppedItem(string uid, TechType tt, Vector3 pos, Quaternion rot)
        {
            TaskResult<GameObject> result = new TaskResult<GameObject>();
            yield return CraftData.InstantiateFromPrefabAsync(tt, result, false);

            GameObject go = null;
            try { go = result.Get(); } catch { }
            if (go == null)
            {
                Log.LogWarning("BZM-ITEM 掉落物实例化失败 " + tt);
                yield break;
            }

            go.transform.position = pos;
            go.transform.rotation = rot;

            UniqueIdentifier ui = go.GetComponent<UniqueIdentifier>();
            if (ui == null) ui = go.GetComponentInChildren<UniqueIdentifier>(true);
            if (ui == null) ui = go.AddComponent<UniqueIdentifier>();
            ui.Id = uid;

            try
            {
                if (LargeWorld.main != null && LargeWorld.main.streamer != null
                    && LargeWorld.main.streamer.cellManager != null)
                {
                    LargeWorld.main.streamer.cellManager.RegisterEntity(go);
                }
            }
            catch { }

            Log.LogInfo("BZM-ITEM 对面丢下的物品 → 本地生成 uid=" + uid + " " + tt);
        }

        private void OnBuilding(NetMessage msg)
        {
            if (msg.Args.Length < 1) return;
            int id = msg.IntArg(0);
            if (_net != null && id == _net.PlayerId) return;
            OtherBuildAt = Time.unscaledTime;
            OtherBuildPid = id;
        }

        /// <summary>
        /// 只在一帧里为 true 的动画参数：GUIHand.GetUsingTool()/GetAltAttacking() 读的是
        /// “这一帧有没有用工具”，ArmsController 下一帧就把它设回 false。
        /// </summary>
        private static readonly string[] PulseParams = { "using_tool", "using_tool_alt" };

        public static volatile bool IsLoadingScene;

        private void ConfigureIdentityResolution()
        {
            string profile = Environment.GetEnvironmentVariable("BZM_PROFILE") ?? "";
            string path = IdentityProfile.PathFor(Paths.ConfigPath, profile);
            LocalIdentityStore store = new LocalIdentityStore(path);
            Func<string> steamIdentity = TryGetSteamIdentity;
            Func<string> steamName = TryGetSteamName;
#if BZM_E2E
            bool e2eRoleSet =
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BZM_E2E_ROLE"));
            if (e2eRoleSet
                && Environment.GetEnvironmentVariable("BZM_E2E_DISABLE_STEAM") == "1")
            {
                // Test-only provider stub. It uses the production identity
                // selection, persistence, logging and networking path while
                // making a Steam-enabled developer machine behave like a
                // machine where Steamworks never becomes available.
                steamIdentity = () => "";
                steamName = () => "";
            }
#endif
#if BZM_E2E
            _identityResolver = new PlayerIdentityResolver(
                _identityOverride,
                steamIdentity,
                steamName,
                store,
                TimeSpan.FromSeconds(2));
#else
            _identityResolver = new PlayerIdentityResolver(
                steamIdentity,
                steamName,
                store,
                TimeSpan.FromSeconds(2));
#endif
            Log.LogInfo("BZM: 身份选择开始（Steam 优先，2 秒后回退本机匿名身份；档案文件="
                + path + "）");
        }

        private void TryResolveIdentity()
        {
            if (_identityResolved || _identityResolver == null)
            {
                return;
            }

            SelectedPlayerIdentity selected;
            try
            {
                selected = _identityResolver.Poll(DateTimeOffset.UtcNow);
            }
            catch (Exception e)
            {
                // Identity persistence must never prevent normal multiplayer.
                // This path is reserved for unexpected crypto/runtime errors;
                // corrupt files and ordinary I/O errors are handled inside
                // LocalIdentityStore and reported with a precise outcome.
                string emergency = PlayerIdentity.CreateRandomAnonymous();
                selected = new SelectedPlayerIdentity(
                    emergency,
                    PlayerIdentity.AnonymousDisplayName(emergency),
                    PlayerIdentityKind.Anonymous,
                    PlayerIdentitySource.LocalAnonymous);
                Log.LogWarning("BZM: 本机身份解析异常，本次使用临时匿名身份: " + e);
            }

            if (selected == null)
            {
                return;
            }

            _identityResolved = true;
            _playerIdentity = selected.Identity;
            _playerName = string.IsNullOrEmpty(selected.DisplayName)
                ? "玩家"
                : selected.DisplayName;
            _allowSteamNameRefresh = selected.Kind == PlayerIdentityKind.Steam;
            _steamNameResolved = !string.IsNullOrEmpty(selected.DisplayName);

#if BZM_E2E
            string source;
            switch (selected.Source)
            {
                case PlayerIdentitySource.Steam: source = "Steam"; break;
                case PlayerIdentitySource.LocalAnonymous: source = "本机匿名"; break;
                default: source = "E2E 覆盖"; break;
            }
            _identitySource = selected.Source == PlayerIdentitySource.Steam ? "steam"
                : selected.Source == PlayerIdentitySource.LocalAnonymous ? "local"
                : "explicit";
            _localIdentityPath = selected.LocalRecord != null
                ? selected.LocalRecord.FilePath
                : "";
            _localIdentityOutcome = selected.LocalRecord != null
                ? selected.LocalRecord.Outcome.ToString()
                : "";
            Log.LogInfo("BZM: 持久玩家身份 = " + selected.Identity
                + "（来源=" + source + "）");
#else
            Log.LogInfo("BZM: 持久玩家身份 = " + selected.Identity);
#endif

            LocalIdentityRecord local = selected.LocalRecord;
            if (local != null)
            {
                switch (local.Outcome)
                {
                    case LocalIdentityOutcome.Created:
                        Log.LogInfo("BZM: 已生成并保存本机匿名身份: " + local.FilePath);
                        break;
                    case LocalIdentityOutcome.Loaded:
                        Log.LogInfo("BZM: 已加载本机匿名身份: " + local.FilePath);
                        break;
                    case LocalIdentityOutcome.RecoveredFromCorruption:
                        Log.LogWarning("BZM: 身份文件损坏，原文件已备份到 " + local.BackupPath
                            + "，并生成新匿名身份: " + local.FilePath);
                        break;
                    case LocalIdentityOutcome.EphemeralOnError:
                        Log.LogWarning("BZM: 身份文件无法持久化，本次使用临时匿名身份。"
                            + local.Error);
                        break;
                }
            }

            StartNetworking();
        }

        private void Update()
        {
            try { IsLoadingScene = WaitScreen.IsWaiting; } catch { }
            DiagPosRx();

            TryResolveIdentity();
            TryResolveName();

            HandleHotkey();
#if BZM_E2E
            TryShowUiPreview();
#endif
            PumpNetwork();
            _containerReplication.Update();
            _worldLeaseReplication.Update();
            _seaTruckTopology.Update();
            _simulationOwnership.Update();
            _vehiclePhysicsGate.Update();
            _energyReplication.Update();
            _baseReplication.Update();
            _durableEntityReplication.Update();
            _playerStateReplication.Update();
            _worldRuntimeReplication.Update();
#if BZM_E2E
            if (_worldStateTestDriver != null) _worldStateTestDriver.Tick();
            if (_uiClickTestDriver != null) _uiClickTestDriver.Tick();
#endif
            SendAnimState();
            SendVehicleState();
            SendVehicleHealth();
            PollTruckInside();
            PollPlayerVitals();
            UpdateRemoteVitalsHuds();
            PollRespawnPoint();
            PollBaseSync();
            TrySpawnNearHost();
            TryAnnounceInWorld();

            string trig;
            while (TriggerQueue.TryDequeue(out trig))
            {
                if (_net != null) _net.Send("ANIMTRIG", trig);
            }

            // 基地被拆空（Base.OnPreDestroy → 对象销毁）→ 通知对面也删掉
            string goneKey;
            while (BaseGoneQueue.TryDequeue(out goneKey))
            {
                if (IsPersistentWorldSession)
                {
                    _baseReplication.ForgetLocalBase(goneKey);
                }
                else
                {
                    _baseLast.Remove(goneKey);
                    if (_net != null)
                    {
                        string key = goneKey;
                        _worldLeaseReplication.QueueMutation("base:" + key, release =>
                        {
                            _net.Send("BASEGONE", key);
                            release();
                        });
                    }
                }
                Log.LogInfo("BZM-BASE 拆掉了 → 发送 BASEGONE key=" + goneKey);
            }

            // 本地正在建造 → 每 0.5 秒广播一次（对面靠这个禁止他自己建造）
            if (Time.unscaledTime - LocalBuildPulse < 0.5f && Time.unscaledTime >= _buildSendAt)
            {
                _buildSendAt = Time.unscaledTime + 0.5f;
                if (_net != null) _net.Send("BUILDING");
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

            // 2) 远程载具：按时间轴插值（先算好，下面把坐在驾驶座上的人对齐到座位上）
            UpdateEntitySmoothing();

            // 3) 把别人的位置画出来
            UpdateRemotePlayers();
        }

        // ---------------- 在游戏里显示别人（快照缓冲 + 时间轴插值） ----------------
        private void UpdateRemotePlayers()
        {
            double now = Clock.Elapsed.TotalSeconds;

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

                        if (!rp.VitalsTried)
                        {
                            rp.VitalsTried = true;
                            rp.Vitals = RemoteVitalsHud.Create(rp.Go.transform);
                        }

                        // 驾驶座用的 IK：平时关着，只有对方在开海蛟号的时候才开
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

                    // 对方在驾驶海蛟号时：别用 POS 插值出来的位置来摆人。
                    // POS 的 66ms 缓冲和载具插值有微小时间差，高速时模型会「飘」出座位。
                    // 直接对齐到本地那辆海蛟号的驾驶座（同一 prefab，位置一致）。
                    if (rp.Animator != null && rp.Animator.GetBool("piloting_seatruck"))
                    {
                        Transform seat = FindMainCabPilotSeat();
                        if (seat != null)
                        {
                            rp.Go.transform.position = seat.position;
                            rp.Go.transform.rotation = seat.rotation;
                        }
                    }

                    // 驾驶时把双手 IK target 指到本地海蛟号的方向盘握点（平时关着）
                    UpdateRemoteSeatIK(rp);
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
                    // 驾驶座的“双手扶方向盘”靠 FullBodyBipedIK 的 handEffector 指向
                    // SeaTruckMotor.leftHandTarget / rightHandTarget。ArmsController 会读本地
                    // 玩家状态（所以拆掉），这个 IK 我们手动驱动：平时禁用，只有对方在开
                    // 海蛟号时才开（UpdateRemoteSeatIK）。
                    if (c.GetType().FullName == "RootMotion.FinalIK.FullBodyBipedIK") continue;

                    // 试验 A 已回退：ArmsController / AimIK 的 Update 读的是「本地玩家」的状态，
                    // 留在克隆身上会把本地参数写进对方的动画器、IK 还指向本地玩家的手部目标
                    // → 对方模型乱做跑动动作 / 手别到背后。还是全部拆掉。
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

            // 切场景后旧的载具对象都没了：缓存的 Segment 列表作废，重新扫
            _truckSegCache = new SeaTruckSegment[0];
            _hoverbikeCache = new Hoverbike[0];
            _entCacheTimer = 0f;
            _entTracks.Clear();
            _remoteTruckIn.Clear();
            _remoteVitals.Clear();
            _remoteRespawn.Clear();
            _remoteRespawnAt.Clear();
            // 切场景后 10 秒内看到的基地当作“读档自带的”（只记录不发）；
            // 10 秒后新冒出来的才是玩家新建的。之前用“第一次扫就算初始化”，
            // 但读档时第一次扫可能基地还没生成 → 已有基地会被误判成新基地发出去。
            _baseInitUntil = Time.unscaledTime + 10f;

            Log.LogInfo($"BZM: 场景 = {scene.name}  ui={(_ui != null)}  " +
                        $"playerMain={(Player.main != null)}  " +
                        $"inRoom={(_ui != null && _ui.InRoom)}  isOpen={(_ui != null && _ui.IsOpen)}");
        }

        // ---------------- 网络 ----------------

        private void StartNetworking()
        {
            if (string.IsNullOrEmpty(_playerIdentity))
            {
                Log.LogWarning("BZM: 身份尚未确定，暂不连接服务器");
                return;
            }

            _net = new Net
            {
                Host = _serverHost,
                Port = _serverPort,
                PlayerName = _playerName,
                PlayerIdentity = _playerIdentity,
                SendIntervalMs = SendIntervalMs,
                Transport = _transport,
                GetPosition = ReadMyPosition,
                GetYaw = ReadMyYaw
            };
            _net.Start();
        }

        /// <summary>
        /// 给 Net 用：我现在的朝向（度）。
        ///
        /// 平时：用**相机的世界朝向**（= 玩家根节点的 yaw + 相机 local 的 rotationX）。
        /// 以前只用了 rotationX —— 游泳时玩家根节点的 yaw 是 0，看不出问题；
        /// 但从海蛟号驾驶座出来之后，玩家根节点的 yaw 变成了车头朝向
        /// （ExitLockedMode 只把 parent 清掉，没有把朝向改回去），
        /// 这时只用 rotationX 就会整体偏掉（比如“朝右”）。
        /// 驾驶载具时：用玩家 transform 自己的 yaw（= 座位朝向）。
        /// </summary>
        private float ReadMyYaw()
        {
            Player p = Player.main;
            if (p == null)
            {
                return 0f;
            }

            // 驾驶载具（海蛟号 / 海虾号）时，玩家被挂到座位上（localRotation = identity），
            // 第一人称的 rotationX 被 ResetCamera 复位过、只是「视角」不是座位朝向
            // → 这时用玩家 transform 自己的 yaw（= 座位的朝向）。
            if (p.inSeatruckPilotingChair || p.inExosuit || p.currentMountedVehicle != null || p.IsPiloting())
            {
                return p.transform.eulerAngles.y;
            }

            MainCameraControl mcc = MainCameraControl.main;
            if (mcc != null)
            {
                return mcc.rotation.eulerAngles.y;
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
                    case "ENT":
                        OnEnt(msg);
                        break;
                    case "VEHH":
                        OnVehHealth(msg);
                        break;
                    case "CONT_MOVE":
                    case "CONT_TAKE":
                    case "CONT_SYNC":
                    case "CONT_SYNC_BEGIN":
                    case "CONT_SYNC_END":
                    case "CONT_EQUIP":
                    case "CONT_UNEQUIP":
                        _containerReplication.HandleNetworkMessage(msg);
                        break;
                    case "ENERGY_SET":
                    case "ENERGY_CLEAR":
                    case "ENERGY_SNAPSHOT":
                    case "ENERGY_SYNC_BEGIN":
                    case "ENERGY_SYNC_END":
                        _energyReplication.HandleNetworkMessage(msg);
                        break;
                    case "WORLD_SET":
                    case "WORLD_REMOVE":
                        _worldRuntimeReplication.HandleNetworkMessage(msg);
                        break;
                    case "WORLD_RESTORE_CONTAINER":
                        if (_ui != null && msg.Arg(0) == _ui.WorldSessionId)
                        {
                            string[] args = new string[msg.Args.Length];
                            args[0] = "0";
                            args[1] = msg.Arg(2);
                            args[2] = "persist-" + msg.Arg(1);
                            for (int i = 3; i < args.Length; i++) args[i] = msg.Arg(i);
                            _containerReplication.HandleNetworkMessage(new NetMessage
                            {
                                Type = "CONT_SYNC",
                                Args = args,
                                Session = msg.Session,
                                RecvTime = msg.RecvTime,
                            });
                        }
                        break;
                    case "WORLD_RESTORE_SET":
                        if (_ui != null && msg.Arg(0) == _ui.WorldSessionId)
                        {
                            bool exists = msg.BoolArg(4);
                            NetMessage restored = new NetMessage
                            {
                                Type = exists ? "WORLD_SET" : "WORLD_REMOVE",
                                Args = exists
                                    ? new[] { "0", msg.Arg(2), msg.Arg(3), msg.Arg(5) }
                                    : new[] { "0", msg.Arg(2), msg.Arg(3) },
                                Session = msg.Session,
                                RecvTime = msg.RecvTime,
                            };
                            _worldRuntimeReplication.HandleNetworkMessage(restored);
                        }
                        break;
                    case "WORLD_RESTORE_ENERGY":
                        if (_ui != null && msg.Arg(0) == _ui.WorldSessionId)
                        {
                            bool exists = msg.BoolArg(4);
                            NetMessage restored = new NetMessage
                            {
                                Type = exists ? "ENERGY_SET" : "ENERGY_CLEAR",
                                Args = exists
                                    ? new[]
                                    {
                                        "0", msg.Arg(2), msg.Arg(3), msg.Arg(5),
                                        msg.Arg(6), msg.Arg(7),
                                    }
                                    : new[] { "0", msg.Arg(2), msg.Arg(3) },
                                Session = msg.Session,
                                RecvTime = msg.RecvTime,
                            };
                            _energyReplication.HandleNetworkMessage(restored);
                        }
                        break;
                    case "WORLD_RESTORE_BASE":
                        if (_ui != null && msg.Arg(0) == _ui.WorldSessionId)
                        {
                            if (msg.BoolArg(2))
                            {
                                string[] args = new string[msg.Args.Length - 2];
                                args[0] = "0";
                                for (int i = 1; i < args.Length; i++)
                                    args[i] = msg.Arg(i + 2);
                                OnBase(new NetMessage
                                {
                                    Type = "BASE",
                                    Args = args,
                                    Session = msg.Session,
                                    RecvTime = msg.RecvTime,
                                });
                            }
                            else
                            {
                                OnBaseGone(new NetMessage
                                {
                                    Type = "BASEGONE",
                                    Args = new[] { "0", msg.Arg(3) },
                                    Session = msg.Session,
                                    RecvTime = msg.RecvTime,
                                });
                            }
                        }
                        break;
                    case "WORLD_RESTORE_BASE_DELTA":
                        if (_ui != null && msg.Arg(0) == _ui.WorldSessionId)
                            _baseReplication.HandleNetworkMessage(msg);
                        break;
                    case "WORLD_RESTORE_ENTITY":
                        if (_ui != null && msg.Arg(0) == _ui.WorldSessionId)
                        {
                            if (!_seaTruckTopology.HandleNetworkMessage(msg))
                                _durableEntityReplication.HandleNetworkMessage(msg);
                        }
                        break;
                    case "WORLD_RESTORE_PLAYER_STATE":
                        if (_ui != null && msg.Arg(0) == _ui.WorldSessionId)
                            _playerStateReplication.HandleNetworkMessage(msg);
                        break;
                    case "WORLD_RESTORE_GHOST":
                        if (_ui != null && msg.Arg(0) == _ui.WorldSessionId)
                        {
                            if (msg.BoolArg(2))
                            {
                                string[] args = new string[msg.Args.Length - 2];
                                args[0] = "0";
                                for (int i = 1; i < args.Length; i++)
                                    args[i] = msg.Arg(i + 2);
                                OnGhost(new NetMessage
                                {
                                    Type = "GHOST",
                                    Args = args,
                                    Session = msg.Session,
                                    RecvTime = msg.RecvTime,
                                });
                            }
                            else
                            {
                                OnGhostGone(new NetMessage
                                {
                                    Type = "GHOSTGONE",
                                    Args = new[] { "0", msg.Arg(3) },
                                    Session = msg.Session,
                                    RecvTime = msg.RecvTime,
                                });
                            }
                        }
                        break;
                    case "LEASE_GRANTED":
                    case "LEASE_DENIED":
                        _worldLeaseReplication.HandleNetworkMessage(msg);
                        break;
                    case "SIM_GRANTED":
                    case "SIM_DENIED":
                    case "SIM_CHANGED":
                        _simulationOwnership.HandleNetworkMessage(msg);
                        break;
                    case "WORLD_ERROR":
                        if (IsPersistentWorldSession && msg.Args.Length >= 2
                            && msg.Arg(1) == "state_write_failed")
                            RequestMaterializedWorldResync();
                        break;
                    case "BASE":
                        OnBase(msg);
                        break;
                    case "BASE_DELTA":
                        _baseReplication.HandleNetworkMessage(msg);
                        break;
                    case "ENTITY_FIELDS":
                    case "ENTITY_REMOVE":
                        if (!_seaTruckTopology.HandleNetworkMessage(msg))
                            _durableEntityReplication.HandleNetworkMessage(msg);
                        break;
                    case "BASEGONE":
                        if (IsPersistentWorldSession)
                            _baseReplication.HandleNetworkMessage(msg);
                        else
                            OnBaseGone(msg);
                        break;
                    case "GHOST":
                        OnGhost(msg);
                        break;
                    case "GHOSTGONE":
                        OnGhostGone(msg);
                        break;
                    case "BUILDING":
                        OnBuilding(msg);
                        break;
                    case "ITEM_PICK":
                        OnItemPick(msg);
                        break;
                    case "ITEM_DROP":
                        OnItemDrop(msg);
                        break;
                    case "TRUCK_IN":
                        OnTruckIn(msg);
                        break;
                    case "PSTAT":
                        OnPStat(msg);
                        break;
                    case "RESPAWN":
                        OnRespawn(msg);
                        break;
                    case "WELCOME":
                        // Net 已经处理过了（分配 playerId）。
                        // 如果是重连（之前还在房间里）→ 服务器已经把咱们当新人了 →
                        // 清掉本地残留的房间状态，不然 Ctrl+R 打开的是早就没了的旧房间。
                        _containerReplication.ResetSession();
                        _worldLeaseReplication.ResetSession();
                        _seaTruckTopology.ResetSession();
                        _simulationOwnership.ResetSession();
                        _vehiclePhysicsGate.ResetSession();
                        WorldState.Patches.BaseMachineActivity.ResetSession();
                        _baseReplication.ResetSession();
                        _durableEntityReplication.ResetSession();
                        _playerStateReplication.ResetSession();
                        if (_ui != null && _ui.HasActiveSession)
                        {
                            _ui.OnReconnected();
                        }
                        break;
                    case "PROTOCOL_REJECTED":
                        Log.LogError("BZM: 协议握手被拒绝 "
                            + msg.Arg(0) + " client=" + msg.Arg(1)
                            + " server=" + msg.Arg(2));
                        if (_ui != null) _ui.ShowProtocolRejected(msg);
                        break;
                    default:
                        // 有新人进来 → 清掉上次发的缓存，下一次会把全部参数重发一遍
                        // （不然新来的人只能收到之后变化的参数，看不到当前状态）
                        if (msg.Type == "ROOM_JOINED" || msg.Type == "ROOM_MEMBER" || msg.Type == "ROOM_CREATED")
                        {
                            _lastAnimSent.Clear();
                        }
                        if (msg.Type == "ROOM_JOINED")
                        {
                            // 我是加入的一方 → 等存档加载完把玩家放到房主旁边（不再是存档里那个老出生点）
                            _spawnNearHost = true;
                            _spawnNearHostLogged = false;
                            _spawnNearHostAt = Time.unscaledTime;
                            _spawnNearHostUntil = Time.unscaledTime + 900f;   // 读档可能要几分钟，180 太短了
                        }
                        if (msg.Type == "INWORLD")
                        {
                            _containerReplication.OnPeerEnteredWorld();
                            _energyReplication.OnPeerEnteredWorld();
                            _worldRuntimeReplication.OnPeerEnteredWorld();
                            _simulationOwnership.OnPeerEnteredWorld(msg.IntArg(0));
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

            // 瞬时布尔：每帧都看，变了立刻发。
            // （33ms 的参数采样会漏掉一帧的脉冲 → 对面永远收不到“开始挥刀/用工具”。）
            //
            // 注意：这条消息只有这两个参数（不是成批的“变了才发”），
            // 而 Go 服务器的 handleAnim 里写的是 len(msg.Args) < 2 就 return ——
            // 只发 1 个参数的脉冲被服务器直接扔了（日志里本地有 using_tool=1，
            // 对面却从没“收到 using_tool=1”）。所以这里永远把两个参数一起发（凑够 2 个），
            // 服务器端也把那句改成 < 1。
            string pv0 = a.GetBool(PulseParams[0]) ? "1" : "0";
            string pv1 = a.GetBool(PulseParams[1]) ? "1" : "0";
            string po0, po1;
            bool ch0 = !_lastAnimSent.TryGetValue(PulseParams[0], out po0) || po0 != pv0;
            bool ch1 = !_lastAnimSent.TryGetValue(PulseParams[1], out po1) || po1 != pv1;
            if (ch0 || ch1)
            {
                _lastAnimSent[PulseParams[0]] = pv0;
                _lastAnimSent[PulseParams[1]] = pv1;
                // 一次性的（只有一帧 true）→ 必须走可靠通道，丢了挥刀就没动作
                _net.SendReliable("ANIM",
                    PulseParams[0] + "=" + pv0,
                    PulseParams[1] + "=" + pv1);
                if (ch0) Log.LogInfo("BZM-PULSE " + PulseParams[0] + "=" + pv0);
                if (ch1) Log.LogInfo("BZM-PULSE " + PulseParams[1] + "=" + pv1);
            }

            // 诊断：本地动画器状态变了就记一笔（看挥刀到底进没进某个状态）
            try
            {
                int lc = Mathf.Min(a.layerCount, _lastStateHash.Length);
                for (int l = 0; l < lc; l++)
                {
                    int sh = a.GetCurrentAnimatorStateInfo(l).fullPathHash;
                    if (sh != _lastStateHash[l])
                    {
                        _lastStateHash[l] = sh;
                        AnimatorClipInfo[] ci = a.GetCurrentAnimatorClipInfo(l);
                        string cl = "";
                        for (int k = 0; k < ci.Length; k++) cl += ci[k].clip.name + " ";
                        Log.LogInfo("BZM-STATE layer=" + l + " hash=" + sh + " clip=" + cl);
                    }
                }
                GUIHand gh = p.guiHand;
                if (gh != null)
                {
                    bool gu = gh.GetUsingTool();
                    if (gu != _lastGuiUsing)
                    {
                        _lastGuiUsing = gu;
                        Log.LogInfo("BZM-STATE guiHand.GetUsingTool=" + gu);
                    }
                }
            }
            catch (Exception e)
            {
                Log.LogWarning("BZM-STATE 失败: " + e.Message);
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

                // piloting_seatruck 决定“对面能不能开这辆海蛟号”——必须可靠送达。
                // （ANIM 走不可靠，丢了要等 2 秒全量重发，届时两人可能同时挤上驾驶座）
                if (changed.Contains("piloting_seatruck=1") || changed.Contains("piloting_seatruck=0"))
                {
                    _net.SendReliable("ANIM", "piloting_seatruck=" + (a.GetBool("piloting_seatruck") ? "1" : "0"));
                }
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
            public double LastRecv;
            public int Owner;   // 最近一次发这条 ENT 的玩家 id（“他在开这辆”）
            public bool OwnerDriving;   // true = 真的在驾驶；false = 只是在车里待着（续发位置用）
        }

        private readonly Dictionary<string, EntTrack> _entTracks = new Dictionary<string, EntTrack>();

        private void SendVehicleState()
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

            _entTimer += Time.unscaledDeltaTime;
            if (_entTimer < 0.033f)
            {
                return;
            }
            _entTimer = 0f;

            _localPilotedUids.Clear();
            _localDrivingVehicleUids.Clear();

            // 【性能】海蛟号的段列表每 2 秒刷新一次就够了。
            // 之前每 50ms 都 FindObjectsOfType → 每帧扫全场 → 驾驶者自己都掉帧发抖。
            _entCacheTimer -= 0.033f;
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

                SeaTruckSegment[] group = CollectSeatruckGroup(s);
                for (int j = 0; j < group.Length; j++)
                {
                    // One driver lock belongs to the main cab. Modules keep
                    // following the chain topology/transform and must not each
                    // acquire an independent vehicle simulation lease.
                    SendEnt(group[j].transform, group[j].isMainCab);
                }
            }

            // 房主：人在海蛟号里、但没在开（刚下车/站着）→ 也要续发它的位置。
            // 不然别人读完档后，他本地那辆会停在存档里的旧位置（房主早开远了）→ 看不见车。
            if (_ui != null && _net.PlayerId == _ui.SessionHostId)
            {
                string myTruckUid = GetLocalTruckInUid();
                if (!string.IsNullOrEmpty(myTruckUid) && myTruckUid != "-")
                {
                    SeaTruckSegment mt = FindTruckSegmentByUid(myTruckUid);
                    if (mt != null && (mt.motor == null || !mt.motor.IsPiloted()))
                    {
                        SeaTruckSegment[] mg = CollectSeatruckGroup(mt);
                        for (int j = 0; j < mg.Length; j++)
                        {
                            // driving=false → 别人不会以为我占着驾驶座
                            if (mg[j] != null) SendEnt(mg[j].transform, false);
                        }
                    }
                }
            }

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
            _simulationOwnership.SyncLocalVehicleDrivers(
                _localDrivingVehicleUids);
        }

        /// <summary>本地那辆海蛟号（主舱）的驾驶座 Transform（就是玩家被挂上去的 pilotPosition）。</summary>
        private Transform FindMainCabPilotSeat()
        {
            SeaTruckSegment[] segs = _truckSegCache;
            if (segs == null)
            {
                return null;
            }
            for (int i = 0; i < segs.Length; i++)
            {
                SeaTruckSegment s = segs[i];
                if (s != null && s.isMainCab && s.motor != null && s.motor.pilotPosition != null)
                {
                    return s.motor.pilotPosition;
                }
            }
            return null;
        }

        private SeaTruckMotor FindMainCabMotor()
        {
            SeaTruckSegment[] segs = _truckSegCache;
            if (segs == null)
            {
                return null;
            }
            for (int i = 0; i < segs.Length; i++)
            {
                SeaTruckSegment s = segs[i];
                if (s != null && s.isMainCab && s.motor != null)
                {
                    return s.motor;
                }
            }
            return null;
        }

        /// <summary>
        /// 海蛟号驾驶座「双手扶舵」是 FullBodyBipedIK 的 handEffector 指向
        /// SeaTruckMotor.leftHandTarget / rightHandTarget 做出来的（平时由 ArmsController 设置）。
        /// 我们克隆体上没有 ArmsController（它读本地玩家状态，会乱），所以手动开：
        /// 只有对方在驾驶海蛟号时才启用并设权重，其余时间关掉。
        /// </summary>
        private void UpdateRemoteSeatIK(RemotePlayer rp)
        {
            FullBodyBipedIK ik = rp.IK;
            if (ik == null || rp.Animator == null)
            {
                return;
            }

            bool piloting = rp.Animator.GetBool("piloting_seatruck");
            if (!piloting)
            {
                if (ik.enabled)
                {
                    ik.enabled = false;
                    ik.solver.IKPositionWeight = 0f;
                    ik.solver.leftHandEffector.target = null;
                    ik.solver.rightHandEffector.target = null;
                }
                return;
            }

            SeaTruckMotor motor = FindMainCabMotor();
            if (motor == null)
            {
                return;
            }

            if (!ik.enabled)
            {
                ik.enabled = true;
            }
            ik.solver.leftHandEffector.target = motor.leftHandTarget;
            ik.solver.rightHandEffector.target = motor.rightHandTarget;
            ik.solver.leftHandEffector.positionWeight = 1f;
            ik.solver.leftHandEffector.rotationWeight = 1f;
            ik.solver.rightHandEffector.positionWeight = 1f;
            ik.solver.rightHandEffector.rotationWeight = 1f;
            ik.solver.IKPositionWeight = 1f;
        }

        /// <summary>从一节海蛟号出发，顺着前后连接把连着的模块都找出来。</summary>
        private static SeaTruckSegment[] CollectSeatruckGroup(SeaTruckSegment start)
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
                    Log.LogWarning("BZM-ENT: " + t.name + " 没有 UniqueIdentifier，跳过");
                }
                return;
            }

            // 本地占用的载具：收 ENT 时不要被远程旧位置拖动。
            // 只有 driving=true 的主驾驶对象进入独立的驾驶权集合。
            _localPilotedUids.Add(ui.Id);
            if (driving) _localDrivingVehicleUids.Add(ui.Id);
            if (!_simulationOwnership.CanPublishVehicleEntity(ui.Id))
                return;

            Vector3 pos = t.position;
            Quaternion rot = t.rotation;
            _net.Send("ENT", ui.Id,
                pos.x.ToString("R", CultureInfo.InvariantCulture),
                pos.y.ToString("R", CultureInfo.InvariantCulture),
                pos.z.ToString("R", CultureInfo.InvariantCulture),
                rot.x.ToString("R", CultureInfo.InvariantCulture),
                rot.y.ToString("R", CultureInfo.InvariantCulture),
                rot.z.ToString("R", CultureInfo.InvariantCulture),
                rot.w.ToString("R", CultureInfo.InvariantCulture),
                driving ? "1" : "0");

            if (_entDiagCount < 30)
            {
                _entDiagCount++;
                Log.LogInfo("BZM-ENT 发送 " + t.name + " uid=" + ui.Id
                    + " pos=" + pos.ToString("F1") + " rot=" + rot.eulerAngles.ToString("F0"));
            }
        }

        private float _vehHealthSendAt;
        private float _vehDiagAt;

        /// <summary>把自己正在开的载具的耐久（LiveMixin health 比例）每秒发一次。</summary>
        private void SendVehicleHealth()
        {
            if (_net == null || _net.PlayerId == 0) return;
            if (Time.unscaledTime < _vehHealthSendAt) return;
            _vehHealthSendAt = Time.unscaledTime + 1f;
            if (_localPilotedUids.Count == 0) return;

            foreach (string uid in _localPilotedUids)
            {
                if (!_simulationOwnership.CanPublishVehicleEntity(uid))
                    continue;
                UniqueIdentifier ui;
                if (!UniqueIdentifier.TryGetIdentifier(uid, out ui) || ui == null) continue;
                LiveMixin lm = ui.GetComponent<LiveMixin>();
                if (lm == null) lm = ui.GetComponentInParent<LiveMixin>();
                if (lm == null) continue;
                float f = lm.maxHealth > 0.01f ? Mathf.Clamp01(lm.health / lm.maxHealth) : 1f;
                float pf = -1f;
                try
                {
                    Exosuit exo = ui.GetComponent<Exosuit>();
                    Hoverbike hb = ui.GetComponent<Hoverbike>();
                    SeaTruckSegment sg = ui.GetComponent<SeaTruckSegment>();
                    if (exo != null) { float h1, p1, t1; exo.GetHUDValues(out h1, out p1, out t1); pf = p1; }
                    else if (hb != null) { float h2, p2; hb.GetHUDValues(out h2, out p2); pf = p2; }
                    else if (sg != null)
                    {
                        PowerRelay rel = (sg.motor != null && sg.motor.relay != null) ? sg.motor.relay : sg.relay;
                        if (rel != null) { float mx = rel.GetMaxPower(); pf = mx > 0.001f ? rel.GetPower() / mx : 0f; }
                    }
                    if (Time.unscaledTime >= _vehDiagAt)
                    {
                        _vehDiagAt = Time.unscaledTime + 3f;
                        Log.LogInfo("BZM-VEH 发 uid=" + uid + " h=" + f.ToString("F2") + " pf=" + pf.ToString("F2")
                            + " exo=" + (exo != null) + " hb=" + (hb != null) + " sg=" + (sg != null)
                            + " relay=" + (sg != null && sg.relay != null)
                            + " motorRelay=" + (sg != null && sg.motor != null && sg.motor.relay != null));
                    }
                }
                catch { }
                _net.Send("VEHH", uid, f.ToString("F3", CultureInfo.InvariantCulture), pf.ToString("F3", CultureInfo.InvariantCulture));
            }
        }

        private void OnVehHealth(NetMessage msg)
        {
            if (msg.Args.Length < 3) return;
            int id = msg.IntArg(0);
            if (_net != null && id == _net.PlayerId) return;
            string uid = msg.Arg(1);
            if (_localPilotedUids.Contains(uid)) return;   // 我自己在开的这辆，以本地为准
            float f = PF(msg.Arg(2));
            UniqueIdentifier ui;
            if (!UniqueIdentifier.TryGetIdentifier(uid, out ui) || ui == null) return;
            LiveMixin lm = ui.GetComponent<LiveMixin>();
            if (lm == null) lm = ui.GetComponentInParent<LiveMixin>();
            if (lm == null) return;
            lm.health = Mathf.Clamp01(f) * lm.maxHealth;

            if (msg.Args.Length >= 4)
            {
                float pf = PF(msg.Arg(3));
                if (pf >= 0f) ApplyVehiclePower(ui, pf);
            }
        }

        /// <summary>把电量比例写回载具（海蛟号用 relay；海虾号/雪狐号用能量接口）。</summary>
        private void ApplyVehiclePower(UniqueIdentifier ui, float frac)
        {
            try
            {
                float f = Mathf.Clamp01(frac);

                // 海蛟号要先判：它身上还挂着别的 EnergyInterface（车厢模块的），
                // 之前先走 EnergyInterface 分支 → 写的是错的对象 → HUD 还是 100。
                SeaTruckSegment sg = ui.GetComponent<SeaTruckSegment>();
                if (sg != null)
                {
                    PowerRelay rel = (sg.motor != null && sg.motor.relay != null) ? sg.motor.relay : sg.relay;
                    if (rel != null)
                    {
                        float mx = rel.GetMaxPower();
                        float cur = rel.GetPower();
                        float d = f * mx - cur;
                        if (mx > 0.001f && Mathf.Abs(d) > 0.5f)
                        {
                            float modified;
                            rel.ModifyPower(d, out modified);
                        }
                        Log.LogInfo("BZM-VEH 写回 海蛟号 f=" + f.ToString("F2") + " cur=" + cur.ToString("F1") + "/" + mx.ToString("F1") + " d=" + d.ToString("F1"));
                    }
                    return;
                }

                Hoverbike hb = ui.GetComponent<Hoverbike>();
                if (hb != null && hb.energyMixin != null)
                {
                    float cur0 = hb.energyMixin.charge;
                    hb.energyMixin.ModifyCharge(f * hb.energyMixin.capacity - cur0);
                    Log.LogInfo("BZM-VEH 写回 雪狐号 " + f.ToString("F2"));
                    return;
                }

                EnergyInterface ei = ui.GetComponent<EnergyInterface>();
                if (ei == null) ei = ui.GetComponentInChildren<EnergyInterface>(true);
                if (ei != null)
                {
                    float charge, cap;
                    ei.GetValues(out charge, out cap);
                    float target = f * cap;
                    if (target > charge) ei.AddEnergy(target - charge);
                    else if (target < charge) ei.ConsumeEnergy(charge - target);
                    Log.LogInfo("BZM-VEH 写回 能量接口 " + f.ToString("F2"));
                }
            }
            catch (Exception e) { Log.LogWarning("BZM: 写回电量失败: " + e.Message); }
        }

        private void OnEnt(NetMessage msg)
        {
            if (msg.Args.Length < 9)
            {
                return;
            }

            int id = msg.IntArg(0);
            if (_net != null && id == _net.PlayerId)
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
                    Log.LogInfo("BZM-ENT 本地找不到 uid=" + uid);
                }
                return;
            }

            if (_localPilotedUids.Contains(uid))
            {
                return;   // 自己正在开的这辆，不用对方的
            }

            // 不直接设位置（那样 20Hz 的包看着一格一格跳）。
            // 跟玩家位置一样：存快照、按时间轴插值（同一个 InterpDelay）。
            EntTrack tr;
            if (!_entTracks.TryGetValue(uid, out tr))
            {
                tr = new EntTrack();
                _entTracks[uid] = tr;
            }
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
            tr.LastRecv = msg.RecvTime;
            tr.Samples.Add(new EntSample
            {
                Pos = new Vector3(x, y, z),
                Rot = new Quaternion(qx, qy, qz, qw),
                Time = msg.RecvTime
            });
        }

        /// <summary>每帧按时间轴插值出「InterpDelay 之前」那一刻的载具位姿（跟玩家位置同一套）。</summary>
        private void UpdateEntitySmoothing()
        {
            if (_entTracks.Count == 0)
            {
                return;
            }

            double now = Clock.Elapsed.TotalSeconds;
            double renderTime = now - EntInterpDelay;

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
                while (drop < n - 1 && tr.Samples[drop].Time < now - SnapshotLifetime)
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

                tr.T.position = pos;
                tr.T.rotation = rot;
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
                    Log.LogInfo("BZM-ENT-DIAG 到达间隔 avg=" + (_entStatSum / _entStatN * 1000.0).ToString("F1")
                        + "ms max=" + (_entStatMax * 1000.0).ToString("F0") + "ms n=" + _entStatN
                        + " 缓冲欠载=" + _entLate + " 车数=" + _entTracks.Count);
                }
                _entStatSum = 0;
                _entStatN = 0;
                _entStatMax = 0;
                _entLate = 0;
            }
        }

        // ---------------- 基地同步（整个 Base 的 protobuf 快照） ----------------
        //
        // 两边是同一份存档 → 同一个 Base 对象。谁造了新东西/拆了东西，Base 的那几个数组
        // （cells / faces / links / masks ...，都是 [ProtoMember]）就会变。
        // 我们每 2 秒把自己 Base 序列化一遍，跟上次比；
        //   变了 → 发 BASE <key> <base64 protobuf>
        // 对方收到 → ProtoBuf.Serializer.Merge 到自己那个 Base 上 → RebuildGeometry()。
        //
        // key：优先用 Base 物体上的 UniqueIdentifier.Id（两边一样）；没有就退化成坐标。
        private float _basePollTimer;
        private float _baseDiagTimer;
        private float _baseInitUntil;   // 这个时刻之前看到的基地算读档自带的（静默记录）
        private readonly Dictionary<string, byte[]> _baseLast = new Dictionary<string, byte[]>();

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }

        private static string BaseKey(Base b)
        {
            UniqueIdentifier ui = b.GetComponent<UniqueIdentifier>();
            if (ui != null && !string.IsNullOrEmpty(ui.Id))
            {
                return ui.Id;
            }
            Vector3 p = b.transform.position;
            return "pos:" + Mathf.RoundToInt(p.x) + "," + Mathf.RoundToInt(p.y) + "," + Mathf.RoundToInt(p.z);
        }

        private static byte[] SerializeBase(Base b)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                ProtoBuf.Serializer.Serialize(ms, b);
                return ms.ToArray();
            }
        }

        private void PollBaseSync()
        {
            if (_net == null)
            {
                return;
            }
            _basePollTimer += Time.unscaledDeltaTime;
            if (_basePollTimer < 2f)
            {
                return;
            }
            _basePollTimer = 0f;

            if (Player.main == null)
            {
                return;
            }

            Base[] bases = UnityEngine.Object.FindObjectsOfType<Base>();
            bool initial = Time.unscaledTime < _baseInitUntil;
            if (IsPersistentWorldSession)
            {
                // BaseReplication owns persistent scans and BASE_DELTA.
                // Ghost construction still uses its dedicated snapshot path.
                PollGhostSync();
                return;
            }
            HashSet<string> activeBaseKeys = new HashSet<string>();
            for (int i = 0; i < bases.Length; i++)
            {
                Base active = bases[i];
                if (active != null && !active.isGhost
                    && active.gameObject.activeInHierarchy)
                    activeBaseKeys.Add(BaseKey(active));
            }
            ReportLoadedArtifacts("base", activeBaseKeys);

            _baseDiagTimer += 2f;
            if (_baseDiagTimer >= 5f)
            {
                _baseDiagTimer = 0f;
                int nGhost = 0;
                int nActive = 0;
                int nUid = 0;
                for (int i = 0; i < bases.Length; i++)
                {
                    Base db = bases[i];
                    if (db == null) continue;
                    if (db.isGhost) nGhost++; else nActive++;
                    if (db.GetComponent<UniqueIdentifier>() != null) nUid++;
                }
                int dpid = 0;
                try { dpid = Process.GetCurrentProcess().Id; } catch { }
                Log.LogInfo("BZM-BASE-DIAG pid=" + dpid + " bases=" + bases.Length
                    + " active=" + nActive + " ghost=" + nGhost + " uid=" + nUid
                    + " dict=" + _baseLast.Count);
            }

            for (int i = 0; i < bases.Length; i++)
            {
                Base b = bases[i];
                if (b == null || b.isGhost)
                {
                    continue;
                }

                string key = BaseKey(b);
                byte[] data;
                try
                {
                    data = SerializeBase(b);
                }
                catch (Exception e)
                {
                    Log.LogWarning("BZM-BASE 序列化失败: " + e.Message);
                    continue;
                }

                byte[] prev;
                if (_baseLast.TryGetValue(key, out prev))
                {
                    if (SameBytes(prev, data))
                    {
                        continue;
                    }
                    _baseLast[key] = data;
                    SendBaseState(key, b, data);
                    Log.LogInfo("BZM-BASE 发送 key=" + key + " bytes=" + data.Length);
                }
                else
                {
                    _baseLast[key] = data;
                    if (initial)
                    {
                        // 刚进世界第一次扫：两边本来就同一份，只记下来
                        Log.LogInfo("BZM-BASE 发现基地 key=" + key + " bytes=" + data.Length
                            + " name=" + b.name + " cells=" + (b.cells != null ? b.cells.Length : 0));
                    }
                    else
                    {
                        // 世界跑起来之后**新出现**的基地 —— 对面没有这个 Base 对象，发过去让它新建
                        SendBaseState(key, b, data);
                        Log.LogInfo("BZM-BASE 新基地 → 发送 key=" + key + " bytes=" + data.Length
                            + " pos=" + b.transform.position.ToString("F1"));
                    }
                }
            }

            DiagGhosts();
            PollGhostSync();
        }

        private void ReportActiveArtifactPresence()
        {
            if (!IsPersistentWorldSession) return;
            HashSet<string> bases = new HashSet<string>();
            Base[] activeBases = UnityEngine.Object.FindObjectsOfType<Base>();
            for (int i = 0; i < activeBases.Length; i++)
            {
                Base b = activeBases[i];
                if (b == null || b.isGhost || !b.gameObject.activeInHierarchy) continue;
                bases.Add(BaseKey(b));
            }
            ReportLoadedArtifacts("base", bases);

            HashSet<string> ghosts = new HashSet<string>();
            ConstructableBase[] candidates =
                UnityEngine.Resources.FindObjectsOfTypeAll<ConstructableBase>();
            for (int i = 0; i < candidates.Length; i++)
            {
                ConstructableBase ghost = candidates[i];
                if (ghost == null || ghost.constructed || ghost.gameObject == null
                    || !ghost.gameObject.scene.IsValid()
                    || !ghost.gameObject.activeInHierarchy) continue;
                ghosts.Add(GhostKey(ghost));
            }
            ReportLoadedArtifacts("ghost", ghosts);
        }

        // 半透明"未完成建造"对象的诊断：看它是什么组件、ghostBase 多大、有没有 UID。
        private readonly HashSet<int> _ghostDiagSeen = new HashSet<int>();

        private readonly HashSet<int> _ghostDiag2Seen = new HashSet<int>();

        private void DiagGhosts()
        {
            try
            {
                // isGhost 的 Base 长什么样？它身上挂了什么组件？（ConstructableBase 没被 FindObjectsOfType 找到，所以换个角度看）
                Base[] allB = UnityEngine.Object.FindObjectsOfType<Base>();
                for (int i = 0; i < allB.Length; i++)
                {
                    Base gb2 = allB[i];
                    if (gb2 == null || !gb2.isGhost) continue;
                    if (!_ghostDiag2Seen.Add(gb2.GetInstanceID())) continue;
                    string comps = "";
                    Component[] ccs = gb2.GetComponents<Component>();
                    for (int k = 0; k < ccs.Length; k++) comps += (ccs[k] == null ? "null" : ccs[k].GetType().Name) + "|";
                    string compsIn = "";
                    Component[] ccs2 = gb2.GetComponentsInChildren<Component>(true);
                    for (int k = 0; k < ccs2.Length && k < 40; k++) compsIn += (ccs2[k] == null ? "null" : ccs2[k].GetType().Name) + "|";
                    Log.LogInfo("BZM-GHOSTX ghostbase name=" + gb2.name + " comps=" + comps
                        + " childComps=" + compsIn
                        + " parent=" + (gb2.transform.parent != null ? gb2.transform.parent.name : "-")
                        + " childCount=" + gb2.transform.childCount
                        + " active=" + gb2.gameObject.activeInHierarchy
                        + " enabled=" + gb2.enabled);
                }

                ConstructableBase[] cbs = Resources.FindObjectsOfTypeAll<ConstructableBase>();
                for (int i = 0; i < cbs.Length; i++)
                {
                    ConstructableBase c2 = cbs[i];
                    if (c2 == null) continue;
                    bool sceneValid = c2.gameObject != null && c2.gameObject.scene.IsValid();
                    if (!sceneValid || c2.constructed) continue;
                    if (!_ghostDiagSeen.Add(c2.GetInstanceID())) continue;
                    Log.LogInfo("BZM-GHOSTX ConstructableBase(all) " + c2.name + " tt=" + c2.techType
                        + " amt=" + c2.constructedAmount.ToString("F2", CultureInfo.InvariantCulture)
                        + " active=" + c2.gameObject.activeInHierarchy + " enabled=" + c2.enabled
                        + " pos=" + c2.transform.position.ToString("F1"));
                }

                ConstructableBase[] cbs2 = UnityEngine.Object.FindObjectsOfType<ConstructableBase>();
                for (int i = 0; i < cbs2.Length; i++)
                {
                    ConstructableBase cb = cbs2[i];
                    if (cb == null || cb.constructed) continue;
                    if (!_ghostDiagSeen.Add(cb.GetInstanceID())) continue;

                    UniqueIdentifier ui = cb.GetComponent<UniqueIdentifier>();
                    if (ui == null) ui = cb.GetComponentInChildren<UniqueIdentifier>(true);
                    BaseGhost bg = cb.GetComponentInChildren<BaseGhost>(true);
                    string bs = "null";
                    if (bg != null)
                    {
                        Base gb = bg.GhostBase;
                        bs = bg.GetType().Name + " offset=" + bg.TargetOffset
                            + " gb=" + (gb != null
                                ? (gb.GetSize() + " cells=" + (gb.cells != null ? gb.cells.Length : 0) + " ghost=" + gb.isGhost)
                                : "null")
                            + " target=" + (bg.TargetBase != null ? BaseKey(bg.TargetBase) : "null");
                    }
                    Log.LogInfo("BZM-GHOST " + cb.name + " tt=" + cb.techType
                        + " amt=" + cb.constructedAmount.ToString("F2", CultureInfo.InvariantCulture)
                        + " pos=" + cb.transform.position.ToString("F1")
                        + " rot=" + cb.transform.eulerAngles.ToString("F0")
                        + " uid=" + (ui != null ? ui.Id : "null")
                        + " bg={" + bs + "}");
                }
            }
            catch (Exception e)
            {
                Log.LogWarning("BZM-GHOST 诊断失败: " + e.Message);
            }
        }

        private void SendBaseState(string key, Base b, byte[] data)
        {
            Vector3 p = b.transform.position;
            Quaternion q = b.transform.rotation;
            string px = p.x.ToString("R", CultureInfo.InvariantCulture);
            string py = p.y.ToString("R", CultureInfo.InvariantCulture);
            string pz = p.z.ToString("R", CultureInfo.InvariantCulture);
            string qx = q.x.ToString("R", CultureInfo.InvariantCulture);
            string qy = q.y.ToString("R", CultureInfo.InvariantCulture);
            string qz = q.z.ToString("R", CultureInfo.InvariantCulture);
            string qw = q.w.ToString("R", CultureInfo.InvariantCulture);
            string encoded = Convert.ToBase64String(data);
            _worldLeaseReplication.QueueMutation("base:" + key, release =>
            {
                _net.Send("BASE", key, px, py, pz, qx, qy, qz, qw, encoded);
                release();
            });
        }

        private Base CreateBaseFromPrefab(string key, Vector3 pos, Quaternion rot)
        {
            try
            {
                GameObject prefab = BaseGhost.GetBasePrefab();
                if (prefab == null)
                {
                    Log.LogWarning("BZM-BASE: BaseGhost.GetBasePrefab() 是 null");
                    return null;
                }
                GameObject go = UnityEngine.Object.Instantiate(prefab, pos, rot);
                try
                {
                    if (LargeWorld.main != null && LargeWorld.main.streamer != null
                        && LargeWorld.main.streamer.cellManager != null)
                    {
                        LargeWorld.main.streamer.cellManager.RegisterEntity(go);
                    }
                }
                catch (Exception e)
                {
                    Log.LogWarning("BZM-BASE 注册实体失败: " + e.Message);
                }
                Base nb = go.GetComponent<Base>();
                UniqueIdentifier ui = go.GetComponent<UniqueIdentifier>();
                if (ui != null)
                {
                    ui.Id = key;
                }
                return nb;
            }
            catch (Exception e)
            {
                Log.LogWarning("BZM-BASE 新建基地失败: " + e.Message);
                return null;
            }
        }

        private void OnBase(NetMessage msg)
        {
            Log.LogInfo("BZM-BASE 收到消息 args=" + msg.Args.Length);
            if (msg.Args.Length < 10)
            {
                return;
            }

            // 还在主菜单 / 读档中（Player.main == null）→ 不能用 Base 预制体凭空建基地
            // （刚才下载存档时收到 BASE 消息、在菜单里 Instantiate Base 之后，整个主线程就没反应了）。
            if (Player.main == null)
            {
                Log.LogInfo("BZM-BASE 当前不在游戏里 → 忽略这条");
                return;
            }

            int id = msg.IntArg(0);
            if (_net != null && id == _net.PlayerId)
            {
                return;
            }

            string key = msg.Arg(1);
            float x, y, z, qx, qy, qz, qw;
            if (!float.TryParse(msg.Arg(2), NumberStyles.Float, CultureInfo.InvariantCulture, out x)) return;
            if (!float.TryParse(msg.Arg(3), NumberStyles.Float, CultureInfo.InvariantCulture, out y)) return;
            if (!float.TryParse(msg.Arg(4), NumberStyles.Float, CultureInfo.InvariantCulture, out z)) return;
            if (!float.TryParse(msg.Arg(5), NumberStyles.Float, CultureInfo.InvariantCulture, out qx)) return;
            if (!float.TryParse(msg.Arg(6), NumberStyles.Float, CultureInfo.InvariantCulture, out qy)) return;
            if (!float.TryParse(msg.Arg(7), NumberStyles.Float, CultureInfo.InvariantCulture, out qz)) return;
            if (!float.TryParse(msg.Arg(8), NumberStyles.Float, CultureInfo.InvariantCulture, out qw)) return;
            byte[] data;
            try
            {
                data = Convert.FromBase64String(msg.Arg(9));
            }
            catch
            {
                return;
            }

            Base target = null;
            Base[] bases = UnityEngine.Object.FindObjectsOfType<Base>();
            for (int i = 0; i < bases.Length; i++)
            {
                Base b = bases[i];
                if (b != null && !b.isGhost && BaseKey(b) == key)
                {
                    target = b;
                    break;
                }
            }

            if (target == null)
            {
                // 对面新建的基地，本地世界里还没有这个 Base 对象 → 用游戏自己的 Base 预制体造一个
                // （游戏在 BaseGhost.Finish() 里新建基地就是这么做的：Instantiate(_basePrefab) +
                //   LargeWorld streamer 注册 + 设 UniqueIdentifier，再 CopyFrom）
                target = CreateBaseFromPrefab(key, new Vector3(x, y, z), new Quaternion(qx, qy, qz, qw));
                if (target == null)
                {
                    Log.LogWarning("BZM-BASE 本地找不到 key=" + key);
                    return;
                }
                Log.LogInfo("BZM-BASE 新建了本地 Base key=" + key);
            }

            byte[] cur = null;
            try { cur = SerializeBase(target); } catch { }
            if (SameBytes(cur, data))
            {
                _baseLast[key] = data;
                return;
            }

            try
            {
                using (MemoryStream ms = new MemoryStream(data))
                {
                    ProtoBuf.Serializer.Merge(ms, target);
                }

                // Merge 只换了数据数组（cells/faces/links...）。
                // 还有几个派生数组（cellObjects / cellLighting / flowData）和 previousfaces 是私有的、
                // 按 baseShape 大小分配的 —— 新建的 Base 在 Awake 时大小是 0 → 它们还是 null →
                // Base.Update() 里 foreach(cellLighting) 直接 NullReferenceException（日志里刷了几千条）。
                // 照游戏读档 FinishDeserialization() 的做法补：AllocateArrays → StorePreviousFaces → Rebuild。
                System.Reflection.BindingFlags flags =
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                System.Reflection.MethodInfo miAlloc = typeof(Base).GetMethod("AllocateArrays", flags);
                System.Reflection.MethodInfo miPrev = typeof(Base).GetMethod("StorePreviousFaces", flags);
                if (miAlloc != null) miAlloc.Invoke(target, null);
                if (miPrev != null) miPrev.Invoke(target, null);

                target.RebuildGeometry();
                _baseLast[key] = data;
                Log.LogInfo("BZM-BASE 应用 key=" + key + " bytes=" + data.Length);
            }
            catch (Exception e)
            {
                Log.LogWarning("BZM-BASE 应用失败: " + e.Message);
            }
        }

        /// <summary>Base 被拆空时（Harmony 钩子）把 key 丢进来，主线程 Update 里发出去。</summary>
        public static readonly ConcurrentQueue<string> BaseGoneQueue = new ConcurrentQueue<string>();

        private void OnBaseGone(NetMessage msg)
        {
            if (msg.Args.Length < 2) return;
            int id = msg.IntArg(0);
            if (_net != null && id == _net.PlayerId) return;
            string key = msg.Arg(1);

            Base[] bases = UnityEngine.Object.FindObjectsOfType<Base>();
            for (int i = 0; i < bases.Length; i++)
            {
                Base b = bases[i];
                if (b != null && !b.isGhost && BaseKey(b) == key)
                {
                    _baseLast.Remove(key);
                    Destroy(b.gameObject);
                    Log.LogInfo("BZM-BASE 对面拆了 → 删掉本地 Base key=" + key);
                    return;
                }
            }
            _baseLast.Remove(key);
        }

        // ---------------- 半成品（未完成建造）ghost 同步 ----------------
        // GHOST <key> <techType> <amount> <x y z> <qx qy qz qw> <targetBaseKey> <ghostProto b64> <ghostBaseProto b64>
        // 发送端：用 Resources.FindObjectsOfTypeAll 找未完成的 ConstructableBase（FindObjectsOfType 找不到它）
        // 接收端：CraftData 实例化同一个 prefab，把 ghostBase 快照 Merge 进去，补齐数组，
        //         BaseGhost.Place() + ConstructableBase.SetState(false) → 半透明蓝图。
        private readonly Dictionary<string, ConstructableBase> _ghostLocal = new Dictionary<string, ConstructableBase>();
        private readonly Dictionary<string, string> _ghostLastArgs = new Dictionary<string, string>();
        private readonly HashSet<string> _ghostFromRemote = new HashSet<string>();
        private readonly HashSet<string> _ghostCreating = new HashSet<string>();
        private readonly Dictionary<string, string[]> _ghostPendingArgs = new Dictionary<string, string[]>();

        private static float PF(string s)
        {
            float f;
            float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out f);
            return f;
        }

        private static string GhostKey(ConstructableBase cb)
        {
            UniqueIdentifier ui = cb.GetComponent<UniqueIdentifier>();
            if (ui == null) ui = cb.GetComponentInChildren<UniqueIdentifier>(true);
            if (ui != null && !string.IsNullOrEmpty(ui.Id)) return ui.Id;
            Vector3 p = cb.transform.position;
            return "g:" + Mathf.RoundToInt(p.x) + "," + Mathf.RoundToInt(p.y) + "," + Mathf.RoundToInt(p.z);
        }

        private static Base FindBaseByKey(string key)
        {
            Base[] bases = UnityEngine.Object.FindObjectsOfType<Base>();
            for (int i = 0; i < bases.Length; i++)
            {
                Base b = bases[i];
                if (b != null && !b.isGhost && BaseKey(b) == key) return b;
            }
            return null;
        }

        private string[] BuildGhostArgs(ConstructableBase cb, BaseGhost bg, string key, out string sig)
        {
            Vector3 p = cb.transform.position;
            Quaternion q = cb.transform.rotation;

            string ghostB64 = "";
            try
            {
                using (MemoryStream ms = new MemoryStream())
                {
                    ProtoBuf.Serializer.Serialize(ms, bg);
                    ghostB64 = Convert.ToBase64String(ms.ToArray());
                }
            }
            catch (Exception e) { Log.LogWarning("BZM-GHOST ghost 序列化失败: " + e.Message); }

            string ghostBaseB64 = "";
            try
            {
                if (bg.GhostBase != null) ghostBaseB64 = Convert.ToBase64String(SerializeBase(bg.GhostBase));
            }
            catch (Exception e) { Log.LogWarning("BZM-GHOST ghostBase 序列化失败: " + e.Message); }

            string[] a = new string[13];
            a[0] = key;
            a[1] = ((int)cb.techType).ToString(CultureInfo.InvariantCulture);
            a[2] = cb.constructedAmount.ToString("R", CultureInfo.InvariantCulture);
            a[3] = p.x.ToString("R", CultureInfo.InvariantCulture);
            a[4] = p.y.ToString("R", CultureInfo.InvariantCulture);
            a[5] = p.z.ToString("R", CultureInfo.InvariantCulture);
            a[6] = q.x.ToString("R", CultureInfo.InvariantCulture);
            a[7] = q.y.ToString("R", CultureInfo.InvariantCulture);
            a[8] = q.z.ToString("R", CultureInfo.InvariantCulture);
            a[9] = q.w.ToString("R", CultureInfo.InvariantCulture);
            a[10] = bg.TargetBase != null ? BaseKey(bg.TargetBase) : "";
            a[11] = ghostB64;
            a[12] = ghostBaseB64;
            sig = string.Join("|", a);
            return a;
        }

        private void PollGhostSync()
        {
            if (_net == null) return;

            ConstructableBase[] all = UnityEngine.Resources.FindObjectsOfTypeAll<ConstructableBase>();
            HashSet<string> seen = new HashSet<string>();
            HashSet<string> activeKeys = new HashSet<string>();

            for (int i = 0; i < all.Length; i++)
            {
                ConstructableBase cb = all[i];
                if (cb == null || cb.constructed) continue;
                if (cb.gameObject == null || !cb.gameObject.scene.IsValid()) continue;   // 排除 prefab 资产

                string key = GhostKey(cb);
                seen.Add(key);
                if (cb.gameObject.activeInHierarchy) activeKeys.Add(key);
                // 之前这里 “对面建的就不发” —— 但现在要两边都能加资源（进度双向），
                // 两边都发快照；收到的进度用 max 合并（见 ApplyGhostAmount）。

                BaseGhost bg = cb.GetComponentInChildren<BaseGhost>(true);
                if (bg == null) continue;

                string sig;
                string[] args = BuildGhostArgs(cb, bg, key, out sig);
                string old;
                bool changed = !_ghostLastArgs.TryGetValue(key, out old) || old != sig;
                if (changed) _ghostLastArgs[key] = sig;

                // 每次都发：服务器每个连接的发送队列是「满了就丢」（drop），
                // 一个 GHOST 丢了对面就永远看不到；每 2 秒重发一次兜底。
                _worldLeaseReplication.QueueMutation("ghost:" + key, release =>
                {
                    _net.Send("GHOST", args);
                    release();
                });
                if (changed)
                {
                    Log.LogInfo("BZM-GHOST 发送 key=" + key + " tt=" + cb.techType + " amt="
                        + cb.constructedAmount.ToString("F2", CultureInfo.InvariantCulture)
                        + " arglen=" + (args[0].Length + args[11].Length + args[12].Length));
                }
            }

            // 之前有、现在没有的 ghost（造好了 / 拆了）→ 通知对面删掉
            if (_ghostLastArgs.Count > 0)
            {
                List<string> gone = null;
                foreach (KeyValuePair<string, string> kv in _ghostLastArgs)
                {
                    if (seen.Contains(kv.Key)) continue;
                    if (gone == null) gone = new List<string>();
                    gone.Add(kv.Key);
                }
                if (gone != null)
                {
                    for (int i = 0; i < gone.Count; i++)
                    {
                        _ghostLastArgs.Remove(gone[i]);
                        string key = gone[i];
                        _worldLeaseReplication.QueueMutation("ghost:" + key, release =>
                        {
                            _net.Send("GHOSTGONE", key);
                            release();
                        });
                        Log.LogInfo("BZM-GHOST 消失 → 发送 GHOSTGONE key=" + gone[i]);
                    }
                }
            }
            ReportLoadedArtifacts("ghost", activeKeys);
        }

        private void OnGhost(NetMessage msg)
        {
            Log.LogInfo("BZM-GHOST 收到消息 args=" + msg.Args.Length);
            if (msg.Args.Length < 14) return;
            int id = msg.IntArg(0);
            if (_net != null && id == _net.PlayerId) return;

            string key = msg.Arg(1);

            ConstructableBase cb;
            if (!_ghostLocal.TryGetValue(key, out cb) || cb == null)
            {
                // 自己放的那个 ghost 不在 _ghostLocal（只记了对面重建的）→ 按 key 找一下
                cb = FindLocalGhostByKey(key);
                if (cb != null) _ghostLocal[key] = cb;
            }
            if (cb != null)
            {
                ApplyGhostAmount(cb, PF(msg.Arg(3)), false);
                return;
            }

            if (_ghostCreating.Contains(key))
            {
                _ghostPendingArgs[key] = msg.Args;
                return;
            }

            _ghostCreating.Add(key);
            UWE.CoroutineHost.StartCoroutine(CreateGhostCoroutine(key, msg.Args));
        }

        private static ConstructableBase FindLocalGhostByKey(string key)
        {
            ConstructableBase[] all = UnityEngine.Resources.FindObjectsOfTypeAll<ConstructableBase>();
            for (int i = 0; i < all.Length; i++)
            {
                ConstructableBase c = all[i];
                if (c == null || c.constructed) continue;
                if (c.gameObject == null || !c.gameObject.scene.IsValid()) continue;
                if (GhostKey(c) == key) return c;
            }
            return null;
        }

        private void ApplyGhostAmount(ConstructableBase cb, float amt, bool force)
        {
            try
            {
                // 只升不降：本地正在加资源的时候，对方发来的旧进度（每 2 秒重发）不能把我们打回去！
                // （之前 0.48 的包每 2 秒把本地涨上去的进度重置回 0.48 → “一直建造造不出来”）
                if (!force && amt <= cb.constructedAmount + 1e-4f) return;

                cb.constructedAmount = amt;
                System.Reflection.MethodInfo um = typeof(Constructable).GetMethod("UpdateMaterial",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (um != null) um.Invoke(cb, null);
            }
            catch (Exception e) { Log.LogWarning("BZM-GHOST 设进度失败: " + e.Message); }
        }

        private System.Collections.IEnumerator CreateGhostCoroutine(string key, string[] a)
        {
            int ttInt = 0;
            int.TryParse(a[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out ttInt);
            TechType tt = (TechType)ttInt;

            TaskResult<GameObject> result = new TaskResult<GameObject>();
            yield return CraftData.InstantiateFromPrefabAsync(tt, result, false);

            GameObject go = null;
            try { go = result.Get(); } catch { }
            _ghostCreating.Remove(key);

            if (go == null)
            {
                Log.LogWarning("BZM-GHOST 预制体实例化失败 tt=" + tt);
                yield break;
            }

            bool ok = FinishGhostCreation(key, a, go);
            if (ok)
            {
                string[] newer;
                if (_ghostPendingArgs.TryGetValue(key, out newer))
                {
                    _ghostPendingArgs.Remove(key);
                    ConstructableBase cb;
                    if (_ghostLocal.TryGetValue(key, out cb) && cb != null)
                        ApplyGhostAmount(cb, PF(newer[3]), false);
                }
            }
        }

        private bool FinishGhostCreation(string key, string[] a, GameObject go)
        {
            try
            {
                float amt = PF(a[3]);
                Vector3 pos = new Vector3(PF(a[4]), PF(a[5]), PF(a[6]));
                Quaternion rot = new Quaternion(PF(a[7]), PF(a[8]), PF(a[9]), PF(a[10]));
                string tbKey = a[11] ?? "";
                byte[] ghostBytes = string.IsNullOrEmpty(a[12]) ? null : Convert.FromBase64String(a[12]);
                byte[] gbBytes = string.IsNullOrEmpty(a[13]) ? null : Convert.FromBase64String(a[13]);
                TechType tt = (TechType)int.Parse(a[2], CultureInfo.InvariantCulture);

                go.transform.position = pos;
                go.transform.rotation = rot;

                ConstructableBase cb = go.GetComponent<ConstructableBase>();
                BaseGhost bg = cb != null && cb.model != null ? cb.model.GetComponent<BaseGhost>() : null;
                if (bg == null) bg = go.GetComponentInChildren<BaseGhost>(true);
                if (cb == null || bg == null)
                {
                    Log.LogWarning("BZM-GHOST 实例化出来没有 ConstructableBase/BaseGhost");
                    Destroy(go);
                    return false;
                }

                // 跟 Builder.CreateGhost 一样先 SetupGhost
                bg.SetupGhost();

                Base gb = bg.GhostBase;
                if (gb != null && gbBytes != null)
                {
                    using (MemoryStream ms = new MemoryStream(gbBytes))
                    {
                        ProtoBuf.Serializer.Merge(ms, gb);
                    }
                    System.Reflection.BindingFlags flags =
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                    System.Reflection.MethodInfo ma = typeof(Base).GetMethod("AllocateArrays", flags);
                    System.Reflection.MethodInfo mp = typeof(Base).GetMethod("StorePreviousFaces", flags);
                    if (ma != null) ma.Invoke(gb, null);
                    if (mp != null) mp.Invoke(gb, null);
                    gb.isGhost = true;
                    gb.isPlaced = true;
                }

                if (ghostBytes != null)
                {
                    using (MemoryStream ms = new MemoryStream(ghostBytes))
                    {
                        ProtoBuf.Serializer.Merge(ms, bg);
                    }
                }

                if (!string.IsNullOrEmpty(tbKey))
                {
                    Base tb = FindBaseByKey(tbKey);
                    if (tb != null)
                    {
                        System.Reflection.FieldInfo fi = typeof(BaseGhost).GetField("targetBase",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                        if (fi != null) fi.SetValue(bg, tb);
                    }
                }

                bg.Place();
                cb.SetState(false);

                // 关键：prefab 实例化出来的 UniqueIdentifier.Id 是随机的新 guid；
                // 不改的话 GhostKey(cb) 跟 sender 的 key 对不上 → 又被当成“自己新放的 ghost”发回去
                // → 无限复制（日志里出现了上百个 ghost）。把它改回 sender 的 key。
                UniqueIdentifier gui = cb.GetComponent<UniqueIdentifier>();
                if (gui == null) gui = cb.GetComponentInChildren<UniqueIdentifier>(true);
                if (gui != null) gui.Id = key;
                else Log.LogWarning("BZM-GHOST 重建的 ghost 没找到 UniqueIdentifier");

                ApplyGhostAmount(cb, amt, true);

                _ghostLocal[key] = cb;
                _ghostFromRemote.Add(key);
                Log.LogInfo("BZM-GHOST 重建半成品 key=" + key + " tt=" + tt
                    + " amt=" + amt.ToString("F2", CultureInfo.InvariantCulture));
                return true;
            }
            catch (Exception e)
            {
                Log.LogWarning("BZM-GHOST 重建失败: " + e);
                return false;
            }
        }

        private void OnGhostGone(NetMessage msg)
        {
            if (msg.Args.Length < 2) return;
            int id = msg.IntArg(0);
            if (_net != null && id == _net.PlayerId) return;
            string key = msg.Arg(1);
            _ghostPendingArgs.Remove(key);
            ConstructableBase cb;
            if (_ghostLocal.TryGetValue(key, out cb) && cb != null)
            {
                Destroy(cb.gameObject);
                Log.LogInfo("BZM-GHOST 对面删了半成品 key=" + key);
            }
            _ghostLocal.Remove(key);
            _ghostFromRemote.Remove(key);
            _ghostLastArgs.Remove(key);
        }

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
                        bool bv = val == "1";
                        if (name == "using_tool" || name == "using_tool_alt")
                        {
                            Log.LogInfo("BZM-PULSE 收到 " + name + "=" + val);
                            if (bv)
                            {
                                rp.PulseTrueFrame[name] = Time.frameCount;
                            }
                            else
                            {
                                int tf;
                                // 同一帧就收到 true→false：先压到下一帧，别让动画器白等
                                if (rp.PulseTrueFrame.TryGetValue(name, out tf) && tf == Time.frameCount)
                                {
                                    if (!rp.DeferredFalse.Contains(name)) rp.DeferredFalse.Add(name);
                                    break;
                                }
                            }
                        }
                        rp.Animator.SetBool(name, bv);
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
        public const string Version = "1.0.1";
    }
}
