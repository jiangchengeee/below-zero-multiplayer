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
        private const string ServerHost = "127.0.0.1";
        private const int ServerPort = 7888;
        private const int SendIntervalMs = 100;          // 10 Hz（每 100ms 发一次）

        // ---------------- 玩家身份 ----------------
        /// <summary>服务器分配的玩家 id（连上之后收到 WELCOME 才知道；0 = 还没拿到）。</summary>
        private volatile int _playerId;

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
        private static string DetectPlayerName()
        {
            try
            {
                string n = Steamworks.SteamFriends.GetPersonaName();
                if (!string.IsNullOrEmpty(n))
                {
                    return n.Trim();
                }
            }
            catch (Exception e)
            {
                Log.LogWarning("BZM: 读 Steam 昵称失败（不影响联机）: " + e.Message);
            }
            return "玩家";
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
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        private TcpClient _client;
        private Thread _netThread;
        private volatile bool _running;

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
            public double Time;      // 距 Clock 启动的秒数
        }

        /// <summary>网络线程塞进队列的东西。</summary>
        private struct IncomingSample
        {
            public int Id;
            public Vector3 Pos;
            public double Time;
        }

        /// <summary>一个远程玩家的显示状态：球 + 它自己的快照缓冲。</summary>
        private class RemotePlayer
        {
            public GameObject Go;                                        // 游戏里那个球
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

                Snapshots.Add(new Snapshot { Pos = s.Pos, Time = s.Time });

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
            public bool Sample(double renderTime, out Vector3 pos)
            {
                int n = Snapshots.Count;
                if (n == 0)
                {
                    pos = default(Vector3);
                    return false;
                }

                // 渲染点跑到缓冲范围之外 → 用最近的那个（数据断了就原地停住）
                if (renderTime <= Snapshots[0].Time)
                {
                    pos = Snapshots[0].Pos;
                    return true;
                }
                if (renderTime >= Snapshots[n - 1].Time)
                {
                    pos = Snapshots[n - 1].Pos;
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
                        return true;
                    }
                }

                pos = Snapshots[n - 1].Pos;
                return true;
            }
        }

        private void Awake()
        {
            Log = Logger;
            Log.LogInfo("BZM: Hello from Below Zero multiplayer!");

            _playerName = DetectPlayerName();
            Log.LogInfo("BZM: 玩家名 = " + _playerName);

            CreateUI();
            StartNetworking();
        }

        // ---------------- 界面 ----------------

        private LobbyUI _ui;

        private void CreateUI()
        {
            // 单独一个 GameObject 装 UI，DontDestroyOnLoad 保证切场景（主菜单→存档）时不销毁
            GameObject go = new GameObject("BZM_LobbyUI");
            DontDestroyOnLoad(go);
            _ui = go.AddComponent<LobbyUI>();
        }

        /// <summary>Ctrl+R 开关弹窗。R = Room。</summary>
        private void HandleHotkey()
        {
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (ctrl && Input.GetKeyDown(KeyCode.R))
            {
                _ui.Toggle();
            }
        }

        private void Update()
        {
            HandleHotkey();

            // 1) 读自己的位置
            Player player = Player.main;
            if (player != null)
            {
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

            foreach (KeyValuePair<int, RemotePlayer> kv in _remotePlayers)
            {
                RemotePlayer rp = kv.Value;
                if (rp.Go == null)
                {
                    continue;
                }

                rp.Prune(now);

                Vector3 pos;
                if (rp.Sample(renderTime, out pos))
                {
                    rp.Go.transform.position = pos;
                }
            }
        }

        private GameObject CreateMarker(int id)
        {
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Sphere);

            // 去掉碰撞体：不然玩家会被球顶着走
            Collider col = go.GetComponent<Collider>();
            if (col != null)
            {
                Destroy(col);
            }

            go.name = $"BZM_Remote_{id}";
            go.transform.localScale = Vector3.one * 0.8f;

            // 尽量给个亮色（拿不到材质就算了，能看到球就行）
            try
            {
                Renderer r = go.GetComponent<Renderer>();
                if (r != null && r.material != null)
                {
                    r.material.color = new Color(1f, 0.5f, 0.1f, 1f);   // 橙色
                }
            }
            catch (Exception e)
            {
                Log.LogWarning($"BZM: 设置球颜色失败（不影响功能）: {e.Message}");
            }

            return go;
        }

        private void OnDestroy()
        {
            _running = false;
            try { _client?.Close(); } catch { /* 忽略 */ }
        }

        // ---------------- 网络线程 ----------------
        private void StartNetworking()
        {
            _running = true;
            _netThread = new Thread(NetworkLoop) { IsBackground = true, Name = "BZM-Net" };
            _netThread.Start();
        }

        private void NetworkLoop()
        {
            while (_running)
            {
                try
                {
                    using (var client = new TcpClient())
                    {
                        // 关掉 Nagle 算法：小包立刻发，不攒着等"凑够一车"
                        client.NoDelay = true;
                        client.Connect(ServerHost, ServerPort);
                        _client = client;
                        Log.LogInfo($"BZM: 已连接服务器 {ServerHost}:{ServerPort}");

                        NetworkStream stream = client.GetStream();

                        // 接收线程：负责读别人发来的行
                        var recvThread = new Thread(() => ReceiveLoop(stream))
                        {
                            IsBackground = true,
                            Name = "BZM-Recv"
                        };
                        recvThread.Start();

                        // 先报名字：服务器回 WELCOME <playerId>，之后才知道自己是谁
                        SendHello(stream);

                        // 本线程：负责发送自己的坐标
                        while (_running && client.Connected)
                        {
                            Vector3 pos;
                            bool hasPos;
                            lock (_posLock)
                            {
                                pos = _pos;
                                hasPos = _hasPos;
                            }

                            int pid = _playerId;
                            if (hasPos && pid != 0)
                            {
                                string line = string.Format(
                                    CultureInfo.InvariantCulture,
                                    "POS {0} {1:F1} {2:F1} {3:F1}\n",
                                    pid, pos.x, pos.y, pos.z);
                                byte[] bytes = Encoding.UTF8.GetBytes(line);
                                stream.Write(bytes, 0, bytes.Length);
                            }

                            Thread.Sleep(SendIntervalMs);
                        }
                    }
                }
                catch (Exception e)
                {
                    Log.LogWarning($"BZM: 服务器连接断开: {e.Message}");
                }
                finally
                {
                    _client = null;
                }

                if (_running)
                {
                    Thread.Sleep(2000);   // 2 秒后重连
                }
            }
        }

        private void ReceiveLoop(NetworkStream stream)
        {
            try
            {
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        HandleLine(line);
                    }
                }
            }
            catch (Exception e)
            {
                Log.LogWarning($"BZM: 接收断开: {e.Message}");
            }
        }

        /// <summary>报名字。服务器回 WELCOME &lt;playerId&gt;。</summary>
        private void SendHello(NetworkStream stream)
        {
            string name = string.IsNullOrEmpty(_playerName) ? "玩家" : _playerName;
            string line = "HELLO " + Uri.EscapeDataString(name) + "\n";
            byte[] bytes = Encoding.UTF8.GetBytes(line);
            stream.Write(bytes, 0, bytes.Length);
        }

        /// <summary>
        /// 收一行，按消息类型分发。
        ///
        /// 协议是 "TYPE arg1 arg2 ..."，所有参数都做过 URL 编码
        /// （名字、房间名、聊天内容可能含空格和换行）。
        /// </summary>
        private void HandleLine(string line)
        {
            string[] p = line.Split(' ');
            if (p.Length == 0)
            {
                return;
            }

            switch (p[0])
            {
                case "WELCOME":
                    OnWelcome(p);
                    return;
                case "ERROR":
                    Log.LogInfo("BZM: 服务器说: " + (p.Length >= 2 ? Uri.UnescapeDataString(p[1]) : ""));
                    return;
                case "POS":
                    OnPos(p);
                    return;
                default:
                    return;   // 房间相关的消息等大厅界面做完再处理
            }
        }

        private void OnWelcome(string[] p)
        {
            int id;
            if (p.Length < 2 || !int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out id))
            {
                return;
            }

            _playerId = id;
            Log.LogInfo($"BZM: 服务器分配了 playerId = {id}（名字: {_playerName}）");
        }

        /// <summary>POS &lt;id&gt; &lt;x&gt; &lt;y&gt; &lt;z&gt;</summary>
        private void OnPos(string[] p)
        {
            int id;
            float x, y, z;
            if (p.Length < 5) return;
            if (!int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out id)) return;
            if (!float.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out x)) return;
            if (!float.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out y)) return;
            if (!float.TryParse(p[4], NumberStyles.Float, CultureInfo.InvariantCulture, out z)) return;

            if (id == _playerId)
            {
                return;   // 自己的不用画
            }

            // 打上到达时刻，扔进队列。
            // 注意这里是**网络线程**：不能碰任何 Unity 对象（transform 之类），
            // 所以只入队，画的事留给主线程的 Update。
            _incoming.Enqueue(new IncomingSample
            {
                Id = id,
                Pos = new Vector3(x, y, z),
                Time = Clock.Elapsed.TotalSeconds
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
