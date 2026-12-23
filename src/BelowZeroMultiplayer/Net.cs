using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    /// <summary>一条协议消息（已经解析好、参数也做过 URL 解码）。</summary>
    public struct NetMessage
    {
        public string Type;
        public string[] Args;

        /// <summary>收到这条消息的时刻（距 Plugin.Clock 启动的秒数）。
        /// 位置插值要用"到达时刻"，不是"被处理的时刻"。</summary>
        public double RecvTime;

        public string Arg(int i)
        {
            if (Args == null || i < 0 || i >= Args.Length)
            {
                return "";
            }
            return Args[i];
        }

        public int IntArg(int i, int fallback = 0)
        {
            int n;
            if (!int.TryParse(Arg(i), NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
            {
                return fallback;
            }
            return n;
        }

        public bool BoolArg(int i)
        {
            return Arg(i) == "1";
        }

        /// <summary>把一行解析成消息。参数做 URL 解码。</summary>
        public static NetMessage Parse(string line)
        {
            NetMessage m = new NetMessage();
            m.RecvTime = Plugin.Clock.Elapsed.TotalSeconds;   // 收到的那一刻就打时间戳
            string[] f = line.Split(' ');

            if (f.Length == 0 || f[0].Length == 0)
            {
                m.Type = "";
                m.Args = new string[0];
                return m;
            }

            m.Type = f[0];
            m.Args = new string[f.Length - 1];
            for (int i = 1; i < f.Length; i++)
            {
                try
                {
                    m.Args[i - 1] = Uri.UnescapeDataString(f[i]);
                }
                catch
                {
                    m.Args[i - 1] = f[i];   // 解不开就原样
                }
            }
            return m;
        }
    }

    /// <summary>
    /// 网络层：连接、发送、接收、重连。
    ///
    /// 线程：一个后台线程负责连接 + 读；一个后台线程负责每 100ms 发一次位置。
    /// 收到的消息不直接处理，而是塞进 _inbox 队列 —— Unity 的东西只能在主线程碰，
    /// 所以由主线程的 Update 来取（见 Plugin.Update）。
    /// </summary>
    public class Net
    {
        // ---- 配置 ----
        public string Host = "127.0.0.1";
        public int Port = 7888;
        public string PlayerName = "玩家";
        public int SendIntervalMs = 100;

        /// <summary>位置来源。返回 null = 还没拿到位置，先不发。</summary>
        public Func<Vector3?> GetPosition;

        /// <summary>朝向来源（度）。返回 0 就朝北。</summary>
        public Func<float> GetYaw;

        // ---- 状态 ----
        private readonly ConcurrentQueue<NetMessage> _inbox = new ConcurrentQueue<NetMessage>();
        private readonly object _writeLock = new object();

        private TcpClient _client;
        private NetworkStream _stream;
        private Thread _recvThread;
        private Thread _sendThread;
        private volatile bool _running;

        private volatile int _playerId;
        private volatile bool _connected;

        /// <summary>服务器分配的玩家 id（0 = 还没拿到）。</summary>
        public int PlayerId { get { return _playerId; } }

        public bool Connected { get { return _connected; } }

        public void Start()
        {
            _running = true;
            _recvThread = new Thread(RecvLoop) { IsBackground = true, Name = "BZM-Net" };
            _recvThread.Start();
            _sendThread = new Thread(SendLoop) { IsBackground = true, Name = "BZM-Send" };
            _sendThread.Start();
        }

        public void Stop()
        {
            _running = false;
            try { _client?.Close(); } catch { /* 忽略 */ }
        }

        /// <summary>主线程取一条收到的消息。</summary>
        public bool TryRead(out NetMessage msg)
        {
            return _inbox.TryDequeue(out msg);
        }

        /// <summary>发一条消息（参数自动 URL 编码；调用方不用关心换行）。</summary>
        public void Send(string type, params string[] args)
        {
            StringBuilder sb = new StringBuilder(type);
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    sb.Append(' ');
                    sb.Append(Uri.EscapeDataString(args[i] ?? ""));
                }
            }
            sb.Append('\n');
            byte[] bytes = Encoding.UTF8.GetBytes(sb.ToString());

            lock (_writeLock)
            {
                try
                {
                    if (_stream != null)
                    {
                        _stream.Write(bytes, 0, bytes.Length);
                    }
                }
                catch
                {
                    // 写失败 = 连接断了，接收线程会处理重连
                }
            }
        }

        // ---------------- 连接 + 接收 ----------------

        private void RecvLoop()
        {
            while (_running)
            {
                try
                {
                    using (TcpClient client = new TcpClient())
                    {
                        client.NoDelay = true;   // 关 Nagle：小包立刻发
                        client.Connect(Host, Port);
                        _client = client;

                        NetworkStream stream = client.GetStream();
                        lock (_writeLock)
                        {
                            _stream = stream;
                        }
                        _connected = true;

                        Plugin.Log.LogInfo($"BZM: 已连接服务器 {Host}:{Port}");

                        // 先报名字，服务器回 WELCOME <playerId>
                        Send("HELLO", PlayerName);

                        using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                        {
                            string line;
                            while (_running && (line = reader.ReadLine()) != null)
                            {
                                NetMessage m = NetMessage.Parse(line);
                                if (m.Type == "WELCOME")
                                {
                                    _playerId = m.IntArg(0);
                                    Plugin.Log.LogInfo($"BZM: 服务器分配了 playerId = {PlayerId}（名字: {PlayerName}）");
                                }
                                _inbox.Enqueue(m);
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    if (_running)
                    {
                        Plugin.Log.LogWarning($"BZM: 连接断开: {e.Message}");
                    }
                }
                finally
                {
                    _connected = false;
                    _playerId = 0;
                    lock (_writeLock)
                    {
                        _stream = null;
                    }
                }

                if (_running)
                {
                    Thread.Sleep(2000);   // 2 秒后重连
                }
            }
        }

        // ---------------- 每 100ms 发一次自己的位置 ----------------

        private void SendLoop()
        {
            while (_running)
            {
                try
                {
                    if (_connected && _playerId != 0 && GetPosition != null)
                    {
                        Vector3? p = GetPosition();
                        if (p.HasValue)
                        {
                            Vector3 v = p.Value;
                            float yaw = GetYaw != null ? GetYaw() : 0f;
                            Send("POS", _playerId.ToString(),
                                v.x.ToString("F1", CultureInfo.InvariantCulture),
                                v.y.ToString("F1", CultureInfo.InvariantCulture),
                                v.z.ToString("F1", CultureInfo.InvariantCulture),
                                yaw.ToString("F1", CultureInfo.InvariantCulture));
                        }
                    }
                }
                catch
                {
                    // 单次发送失败不影响循环
                }

                Thread.Sleep(SendIntervalMs);
            }
        }
    }
}
