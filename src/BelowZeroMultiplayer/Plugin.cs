using System;
using System.Globalization;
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
    /// M1：每秒打印自己的世界坐标。
    /// M2：把坐标发给服务器（POS id x y z 文本行）。
    /// </summary>
    [BepInPlugin(PluginInfo.GUID, PluginInfo.Name, PluginInfo.Version)]
    public class Plugin : BaseUnityPlugin
    {
        /// <summary>给别的类用的日志器。</summary>
        internal static ManualLogSource Log;

        // ---------------- 网络（M2） ----------------
        private const string ServerHost = "127.0.0.1";
        private const int ServerPort = 7888;
        private const int PlayerId = 1;                  // 先固定 id，M4 再按连接分配
        private const int SendIntervalMs = 100;          // 20 Hz，别每帧发

        private TcpClient _client;
        private Thread _netThread;
        private volatile bool _running;

        // 主线程（Update）写，网络线程读 → 用锁保护
        private readonly object _posLock = new object();
        private Vector3 _pos;
        private bool _hasPos;

        private float _logTimer;

        private void Awake()
        {
            Log = Logger;
            Log.LogInfo("BZM: Hello from Below Zero multiplayer!");
            StartNetworking();
        }

        private void Update()
        {
            // 每帧都读位置（便宜），只是每帧不打印
            Player player = Player.main;
            if (player != null)
            {
                Vector3 pos = player.transform.position;
                lock (_posLock)
                {
                    _pos = pos;
                    _hasPos = true;
                }

                // 日志每秒一条
                _logTimer += Time.deltaTime;
                if (_logTimer >= 1f)
                {
                    _logTimer = 0f;
                    Log.LogInfo($"BZM: pos = ({pos.x:F1}, {pos.y:F1}, {pos.z:F1})");
                }
            }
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
                        client.Connect(ServerHost, ServerPort);
                        _client = client;
                        Log.LogInfo($"BZM: 已连接服务器 {ServerHost}:{ServerPort}");

                        var stream = client.GetStream();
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
                                // InvariantCulture：避免某些系统区域设置把小数点写成逗号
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
    }

    /// <summary>插件基本信息（BepInEx 用它们来识别你的 mod）。</summary>
    internal static class PluginInfo
    {
        public const string GUID = "com.jiangchengeee.bzm";
        public const string Name = "Below Zero Multiplayer";
        public const string Version = "0.0.1";
    }
}
