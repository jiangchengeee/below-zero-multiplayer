using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BelowZeroMultiplayer.WorldState;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    /// <summary>Creates the game services and runs them in Unity frame order.</summary>
    [BepInPlugin(PluginInfo.GUID, PluginInfo.Name, PluginInfo.Version)]
    public partial class Plugin : BaseUnityPlugin
    {
        /// <summary>给别的类用的日志器。</summary>
        internal static ManualLogSource Log;

        private ConnectionSettings _settings;

        internal string NetworkPlayerIdentity => Identity.NetworkPlayerIdentity;
        internal string NetworkPlayerName => Identity.NetworkPlayerName;
#if BZM_E2E
        private bool _uiPreviewShown;
        internal string NetworkIdentitySourceForTest => Identity.NetworkIdentitySourceForTest;
        internal string LocalIdentityPathForTest => Identity.LocalIdentityPathForTest;
        internal string LocalIdentityOutcomeForTest => Identity.LocalIdentityOutcomeForTest;
#endif

        // ---------------- 插值参数 ----------------
        /// <summary>缓冲里最多留多久的数据（秒）。留久了没用，只占内存。</summary>
        internal const double SnapshotLifetime = 2.0;

        /// <summary>目标一下子跑这么远 → 当作传送，清掉旧缓冲别慢慢滑</summary>
        internal const float TeleportDistance = 20f;

        /// <summary>
        /// 全局时钟（秒）。主线程和网络线程都读它。
        /// 用 Stopwatch 而不是 DateTime.Now：它是单调递增的，
        /// 系统时间被改（校时/夏令时）也不会倒退。
        /// </summary>
        internal static readonly Stopwatch Clock = Stopwatch.StartNew();

        private Net _net;
        internal Net Connection => _net;
        internal LobbyUI Lobby => _ui;

        internal RemotePlayers Peers { get; private set; }
        internal TeamVitals Vitals { get; private set; }
        internal VehicleState VehicleState { get; private set; }
        internal VehicleMotion Motion { get; private set; }
        internal BaseSnapshots Bases { get; private set; }
        internal BuildingGhosts Ghosts { get; private set; }
        internal WorldItems Items { get; private set; }
        internal MessageRouter Messages { get; private set; }
        internal WorldSession Session { get; private set; }
        internal WorldPresence Presence { get; private set; }
        internal ClientIdentity Identity { get; private set; }
        internal PlayerDiagnostics Diagnostics { get; private set; }
        internal RespawnPoints Respawns { get; private set; }
        internal PlayerMotion Positions { get; private set; }
        internal WorldEntry Entry { get; private set; }

        private void Awake()
        {
            _instance = this;
            Log = Logger;
            Entry = new WorldEntry(this);
            Positions = new PlayerMotion(this);
            Respawns = new RespawnPoints(this);
            Diagnostics = new PlayerDiagnostics(this);
            Identity = new ClientIdentity(this);
            Peers = new RemotePlayers(this);
            Vitals = new TeamVitals(this);
            Motion = new VehicleMotion(this);
            VehicleState = new VehicleState(this);
            Bases = new BaseSnapshots(this);
            Ghosts = new BuildingGhosts(this);
            Items = new WorldItems(this);
            Messages = new MessageRouter(this);
            Presence = new WorldPresence(this);

            Session = new WorldSession(this);
            Log.LogInfo("BZM: Hello from Below Zero multiplayer!");

            try
            {
                new HarmonyLib.Harmony("com.jiangchengeee.bzm.triggers")
                    .PatchAll(System.Reflection.Assembly.GetExecutingAssembly());
                Log.LogInfo("BZM: Harmony Trigger 钩子已挂");
            }
            catch (Exception e) { Log.LogWarning("BZM: Harmony 挂载失败: " + e.Message); }

            _settings = new ConnectionSettings(Config);
            Log.LogInfo("BZM: 游戏语言 = " + Loc.CurrentLanguage);

            Identity.Configure();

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
            Identity.TryResolveIdentity();
#if BZM_E2E
            _worldStateTestDriver = WorldStateTestDriver.Create(
                this, _ui, Session.Containers, Session.Energy,
                Session.Progress);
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
            _ui.PlayerNameGetter = () => NetworkPlayerName;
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

        private float _animTimer;
        private float _animFullTimer;

        private readonly System.Collections.Generic.Dictionary<string, string> _lastAnimSent =
            new System.Collections.Generic.Dictionary<string, string>();
        internal static void QueuePlayerTrigger(int hash)
        {
            if (_instance == null || !_instance.Announced || _instance._net == null) return;
            _instance._net.SendReliable("ANIM", "#trigger:" + hash.ToString(CultureInfo.InvariantCulture));
        }

        // ---------------- “同一时间只有一个人建造”的锁 ----------------
        // 本地 Construct 成功推进 → LocalBuildPulse 时间戳；每 0.5 秒广播 BUILDING。
        // 收到别人的 BUILDING → OtherBuildAt/OtherBuildPid（1.5 秒有效）。
        // 规则：对方在建造 且 对方 playerId 更小（低 id 优先）→ 禁止本地建造枪输入。
        private static Plugin _instance;

        internal static string CurrentPlayerIdentity
        {
            get { return _instance != null ? _instance.NetworkPlayerIdentity : ""; }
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
            if (inst == null || inst.Session.Ownership == null) return true;
            return inst.Session.Ownership.RequestVehicleEntry(
                uid, () =>
                {
                    // A vehicle may have streamed in since the previous two-second scan.
                    inst.Motion.InvalidateCache();
                    onGranted?.Invoke();
                }, onDenied);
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

        private bool _spawnNearHostLogged;

        internal bool Announced => Entry.Announced;
        internal bool WaitingForHost => _spawnNearHost;
        internal bool CanShowPlayers => Announced && !IsLoadingScene && Player.main != null;
        internal void InvalidateAnimationCache() => _lastAnimSent.Clear();

        internal void RequestFullAnimation()
        {
            _lastAnimSent.Clear();
            _lastHeldTech = "?";
            _animTimer = 0.033f;
        }

        internal bool SpawnReady()
        {
            if (_spawnNearHost || WaitForBuiltInterior()) return false;
            return _joinSpawnHost == 0 || FinishWorldJoinSpawn(Player.main);
        }

        internal void ResetReplications()
        {
            _restoreCab = null;
            _exitBed = null;
            Session.Reset();
            Presence.ResetLoadedPresenceCache();
        }

        public static void ResetWorldAnnounce()
        {
            if (_instance == null) return;
            _instance._joinSpawnHost = 0;
            _instance.Entry.LeaveWorld();
        }

        internal static void ReportWorldSpatialMetadataForRestore()
        {
            if (_instance != null) _instance.Entry.ReportPresence();
        }

        internal static void MarkWorldRestoreComplete(string worldId)
        {
            if (_instance != null) _instance.Entry.Restored(worldId);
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

        public static List<VitalsEntry> GetVitalsEntries() =>
            _instance == null ? new List<VitalsEntry>() : _instance.Vitals.GetVitalsEntries();

        public struct VitalsEntry
        {
            public int Id;
            public string Name;
            public float Health, MaxHealth, Food, Water, Oxygen, MaxOxygen, Temp, MaxTemp;
        }

        internal void OnBuilding(NetMessage msg)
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

        private void Update()
        {
            try { IsLoadingScene = WaitScreen.IsWaiting; } catch { }
            Diagnostics.Tick();

            Identity.TryResolveIdentity();
            Identity.TryResolveName();

            HandleHotkey();
#if BZM_E2E
            TryShowUiPreview();
#endif
            double stage = MotionTiming.BeginFrame(IsWorldGameplayReady);
            Messages.Pump();
            TickMachineViews();
            TickAnimations();
            stage = MotionTiming.Record(MotionTiming.Stage.Pump, stage);
            stage = Session.Tick(stage);
#if BZM_E2E
            if (_worldStateTestDriver != null) _worldStateTestDriver.Tick();
            if (_uiClickTestDriver != null) _uiClickTestDriver.Tick();
#endif
            Motion.SendVehicleState();
            VehicleState.SendVehicleHealth();
            Respawns.PollTruckInside();
            Vitals.PollPlayerVitals();
            Vitals.UpdateRemoteVitalsHuds();
            Respawns.PollRespawnPoint();
            Bases.PollBaseSync();
            TrySpawnNearHost();
            Entry.TryAnnounce();

            Bases.FlushRemovals();

            // 本地正在建造 → 每 0.5 秒广播一次（对面靠这个禁止他自己建造）
            if (Time.unscaledTime - LocalBuildPulse < 0.5f && Time.unscaledTime >= _buildSendAt)
            {
                _buildSendAt = Time.unscaledTime + 0.5f;
                if (_net != null) _net.Send("BUILDING");
            }

            Diagnostics.CheckScreenshotKey();

            Motion.UpdateEntitySmoothing();

            Positions.CaptureLocal();
            if (CanShowPlayers) Peers.UpdateRemotePlayers();
            stage = MotionTiming.Record(MotionTiming.Stage.Other, stage);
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
            Peers.ClearModels();
            Peers.ClearSamples();
            Motion.ResetScene();
            Positions.Clear();
            Respawns.ResetScene();
            Vitals.ResetScene();

            // 切场景后 10 秒内看到的基地当作“读档自带的”（只记录不发）；
            // 10 秒后新冒出来的才是玩家新建的。之前用“第一次扫就算初始化”，
            // 但读档时第一次扫可能基地还没生成 → 已有基地会被误判成新基地发出去。
            Bases.ResetScene();

            Log.LogInfo($"BZM: 场景 = {scene.name}  ui={(_ui != null)}  " +
                        $"playerMain={(Player.main != null)}  " +
                        $"inRoom={(_ui != null && _ui.InRoom)}  isOpen={(_ui != null && _ui.IsOpen)}");
        }

        // ---------------- 网络 ----------------

        internal void StartNetworking()
        {
            if (string.IsNullOrEmpty(NetworkPlayerIdentity))
            {
                Log.LogWarning("BZM: 身份尚未确定，暂不连接服务器");
                return;
            }

            _net = _settings.Create(Identity, Positions);
            _net.Start();
        }

        public static readonly ConcurrentQueue<string> BaseGoneQueue = new ConcurrentQueue<string>();
        internal static float ParseFloat(string s)
        {
            float f;
            float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out f);
            return f;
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
