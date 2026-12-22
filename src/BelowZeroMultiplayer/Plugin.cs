using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
        private const int PlayerId = 1;                  // 先固定，M4 按连接分配
        private const int SendIntervalMs = 100;          // 20 Hz

        private TcpClient _client;
        private Thread _netThread;
        private volatile bool _running;

        // 自己的位置：主线程写、网络线程读 → 用锁
        private readonly object _posLock = new object();
        private Vector3 _pos;
        private bool _hasPos;

        private float _logTimer;

        // 别人的位置：网络线程写、主线程读 → ConcurrentDictionary 自己线程安全
        private readonly ConcurrentDictionary<int, Vector3> _remotePositions =
            new ConcurrentDictionary<int, Vector3>();

        // 别人对应的“球”：只在主线程（Update）里用
        // 别人对应的球 + 插值状态：只在主线程（Update）里用
        private readonly Dictionary<int, RemotePlayer> _remotePlayers = new Dictionary<int, RemotePlayer>();

        /// <summary>两次收到坐标之间的过渡时长（= 发送间隔 100ms）</summary>
        private const float InterpSeconds = 0.1f;

        /// <summary>目标一下子跑这么远 → 当作传送，直接跳过去别慢慢滑</summary>
        private const float TeleportDistance = 20f;

        /// <summary>一个远程玩家的显示状态（插值用）。</summary>
        private class RemotePlayer
        {
            public GameObject Go;     // 游戏里那个球
            public Vector3 From;      // 过渡起点（上一帧显示的位置）
            public Vector3 To;        // 过渡终点（刚收到的新坐标）
            public float T = 1f;      // 0 → 1 的进度
        }

        private void Awake()
        {
            Log = Logger;
            Log.LogInfo("BZM: Hello from Below Zero multiplayer!");
            StartNetworking();
        }

        private void Update()
        {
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
                    Log.LogInfo($"BZM: pos = ({pos.x:F1}, {pos.y:F1}, {pos.z:F1})");
                }
            }

            // 2) 把别人的位置画出来
            UpdateRemotePlayers();
        }

        // ---------------- M3：在游戏里显示别人（带插值） ----------------
        private void UpdateRemotePlayers()
        {
            // 1) 收到新目标坐标 → 变成一段"从这里到那里"的过渡
            foreach (KeyValuePair<int, Vector3> kv in _remotePositions)
            {
                int id = kv.Key;
                Vector3 target = kv.Value;

                RemotePlayer rp;
                if (!_remotePlayers.TryGetValue(id, out rp))
                {
                    rp = new RemotePlayer();
                    rp.Go = CreateMarker(id);
                    rp.From = target;
                    rp.To = target;
                    rp.T = 1f;
                    rp.Go.transform.position = target;
                    _remotePlayers[id] = rp;
                    Log.LogInfo($"BZM: 生成对方 id={id} 的球 @ ({target.x:F1}, {target.y:F1}, {target.z:F1})");
                    continue;
                }

                if (rp.Go == null)
                {
                    continue;
                }

                if ((rp.To - target).sqrMagnitude > 0.0001f)   // 目标变了
                {
                    float dist = Vector3.Distance(rp.Go.transform.position, target);
                    if (dist >= TeleportDistance)
                    {
                        // 一下子跑很远（传送）→ 直接跳，别慢慢滑
                        rp.From = target;
                        rp.To = target;
                        rp.T = 1f;
                    }
                    else
                    {
                        // 从"现在显示的位置"出发，走向新目标
                        rp.From = rp.Go.transform.position;
                        rp.To = target;
                        rp.T = 0f;
                    }
                }
            }

            // 2) 每帧推进：pos = From + (To - From) * T
            float step = Time.deltaTime / InterpSeconds;
            foreach (KeyValuePair<int, RemotePlayer> kv in _remotePlayers)
            {
                RemotePlayer rp = kv.Value;
                if (rp.Go == null)
                {
                    continue;
                }

                if (rp.T < 1f)
                {
                    rp.T = Mathf.Clamp01(rp.T + step);
                }

                rp.Go.transform.position = Vector3.Lerp(rp.From, rp.To, rp.T);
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

                            if (hasPos)
                            {
                                string line = string.Format(
                                    CultureInfo.InvariantCulture,
                                    "POS {0} {1:F1} {2:F1} {3:F1}\n",
                                    PlayerId, pos.x, pos.y, pos.z);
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

        /// <summary>解析一行：POS &lt;id&gt; &lt;x&gt; &lt;y&gt; &lt;z&gt;</summary>
        private void HandleLine(string line)
        {
            string[] p = line.Split(' ');
            if (p.Length < 5 || p[0] != "POS")
            {
                return;
            }

            int id;
            float x, y, z;
            if (!int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out id)) return;
            if (!float.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out x)) return;
            if (!float.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out y)) return;
            if (!float.TryParse(p[4], NumberStyles.Float, CultureInfo.InvariantCulture, out z)) return;

            if (id == PlayerId)
            {
                return;   // 自己的不用画
            }

            _remotePositions[id] = new Vector3(x, y, z);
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
