using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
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
        /// <summary>收到这条消息时所在的连接代次；重连后旧代次的消息会被丢弃。</summary>
        public long Session;

        /// <summary>收到这条消息的时刻（距 Plugin.Clock 启动的秒数）。
        /// 位置插值要用"到达时刻"，不是"被处理的时刻"。</summary>
        public double RecvTime;
        internal uint TraceSeq;
        internal long TraceReceived;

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
            bool hasPct = line.IndexOf('%') >= 0;
            for (int i = 1; i < f.Length; i++)
            {
                if (!hasPct) { m.Args[i - 1] = f[i]; continue; }   // base64 里没有 % → 不用逐字符转义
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
        public const int ProtocolVersion = 4;

        public string Host = "127.0.0.1";
        public int Port = 7888;
        public string PlayerName = "玩家";
        public string PlayerIdentity = "";
        public int SendIntervalMs = 100;

        /// <summary>位置来源。返回 null = 还没拿到位置，先不发。</summary>
        internal Func<PlayerPose?> GetPosition;

        // "tcp" = 原来的 TCP 一条长连接；"kcp" = UDP（KCP 可靠通道 + 裸 UDP 不可靠通道）
        public string Transport = "tcp";

        // ---- 状态 ----
        private volatile bool _kcpMode;
        private Socket _kcpSocket;
        private kcp2k.Kcp _kcp;
        private long _unrelSeq;
        private readonly Dictionary<long, uint> _rawLastSeq = new Dictionary<long, uint>();
        private readonly StringBuilder _kcpLineBuf = new StringBuilder();
        private readonly System.Random _rng = new System.Random();

        private readonly ConcurrentQueue<NetMessage> _inbox = new ConcurrentQueue<NetMessage>();
        private readonly object _writeLock = new object();

        private TcpClient _client;
        private NetworkStream _stream;
        private Thread _recvThread;
        private Thread _sendThread;
        private volatile bool _running;

        private volatile int _playerId;
        private volatile bool _connected;
        private volatile bool _protocolRejected;
        private volatile string _protocolRejection = "";
        private long _session;

        /// <summary>服务器分配的玩家 id（0 = 还没拿到）。</summary>
        public int PlayerId { get { return _playerId; } }

        public bool Connected { get { return _connected; } }
        public bool ProtocolRejected { get { return _protocolRejected; } }
        public string ProtocolRejection { get { return _protocolRejection; } }

        public void Start()
        {
            _running = true;
            _protocolRejected = false;
            _protocolRejection = "";
            _kcpMode = Transport == "kcp";
            _recvThread = new Thread(_kcpMode ? (ThreadStart)KcpLoop : RecvLoop)
                { IsBackground = true, Name = _kcpMode ? "BZM-Kcp" : "BZM-Net" };
            _recvThread.Start();
            _sendThread = new Thread(SendLoop) { IsBackground = true, Name = "BZM-Send" };
            _sendThread.Start();
        }

        public void Stop()
        {
            _running = false;
            try { _client?.Close(); } catch { /* 忽略 */ }
            try { _kcpSocket?.Close(); } catch { /* 忽略 */ }
        }

        /// <summary>主线程取一条收到的消息。</summary>
        public bool TryRead(out NetMessage msg)
        {
            long currentSession = Interlocked.Read(ref _session);
            while (_inbox.TryDequeue(out msg))
            {
                if (msg.Session == currentSession
                    && msg.Session == Interlocked.Read(ref _session)) return true;
            }
            return false;
        }

        /// <summary>发一条消息（参数自动 URL 编码；调用方不用关心换行）。</summary>
        public void Send(string type, params string[] args)
        {
            if (_kcpMode)
            {
                if (IsUnreliableType(type)) { SendUnreliable(type, args); return; }
                SendReliable(type, args);
                return;
            }

            byte[] bytes = Encoding.UTF8.GetBytes(BuildLine(type, args));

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

        /// <summary>不可靠通道只管这些“状态”：丢了等下一个包就行。</summary>
        private static bool IsUnreliableType(string type)
        {
            // ENT（载具位姿）也是 33ms 一条的高频状态：KCP 的到达时间抖动会让
            // 乘客视角里的海蛟号轻微抖（POS 走裸 UDP 就没事）→ 一起走裸 UDP。
            return type == "POS" || type == "ANIM" || type == "HAND" || type == "ENT";
        }

        private static string BuildLine(string type, string[] args)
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
            return sb.ToString();
        }

        /// <summary>强制走可靠通道（KCP）。一次性的东西（比如 using_tool 那一帧的脉冲）不能丢。</summary>
        public void SendReliable(string type, params string[] args)
        {
            if (!_kcpMode) { Send(type, args); return; }
            SendReliableCore(BuildLine(type, args));
        }

        private void SendReliableCore(string line)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(line);
            lock (_writeLock)
            {
                try { if (_kcp != null) _kcp.Send(bytes, 0, bytes.Length); }
                catch { }
            }
        }

        /// <summary>裸 UDP 不可靠发送：U &lt;seq&gt; &lt;type&gt; &lt;args...&gt;</summary>
        private void SendUnreliable(string type, string[] args)
        {
            Socket s = _kcpSocket;
            if (s == null) return;
            string line = BuildLine(type, args);
            line = line.Substring(0, line.Length - 1);   // 数据报不要结尾的 \n
            uint seq = (uint)Interlocked.Increment(ref _unrelSeq);
            byte[] payload = Encoding.UTF8.GetBytes("U " + seq.ToString(CultureInfo.InvariantCulture) + " " + line);

            // 服务器靠首字节 0xF7（rawMagic）把裸数据报和 KCP 包区分开 —— 必须带上！
            byte[] bytes = new byte[payload.Length + 1];
            bytes[0] = 0xF7;
            Buffer.BlockCopy(payload, 0, bytes, 1, payload.Length);

            // 规则 7：不可靠数据报 ≤ 1200 字节。超了（比如 ANIM 的 2 秒全量重发）就走可靠通道。
            if (bytes.Length > 1200)
            {
                SendReliableCore(line + "\n");
                return;
            }
            long sent = type == "ENT" && seq % 11 == 0 ? DateTime.UtcNow.Ticks : 0;
            try { s.Send(bytes); } catch { return; }
            if (sent != 0) Plugin.Log.LogInfo($"BZM-MOVE tx id={_playerId} seq={seq} utc={sent}");
        }

        // ---------------- 连接 + 接收 ----------------

        private void RecvLoop()
        {
            while (_running && !_protocolRejected)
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
                        Interlocked.Increment(ref _session);
                        _connected = true;

                        Plugin.Log.LogInfo($"BZM: 已连接服务器 {Host}:{Port}");

                        // 先报名字，服务器回 WELCOME <playerId>
                        Send("HELLO", PlayerName, PlayerIdentity,
                            ProtocolVersion.ToString(CultureInfo.InvariantCulture));

                        using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                        {
                            string line;
                            while (_running && (line = reader.ReadLine()) != null)
                            {
                                HandleIncomingLine(line);
                                if (_protocolRejected) break;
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

                if (_running && !_protocolRejected)
                {
                    Thread.Sleep(2000);   // 2 秒后重连
                }
            }
        }

        // ---------------- KCP 传输（UDP 可靠 + 裸 UDP 不可靠） ----------------

        private void HandleIncomingLine(string line)
        {
            NetMessage m = NetMessage.Parse(line);
            m.Session = Interlocked.Read(ref _session);
            if (m.Type == "PROTOCOL_REJECTED")
            {
                MarkProtocolRejected(m.Arg(0), m.Arg(1), m.Arg(2));
                return;
            }
            if (m.Type == "WELCOME")
            {
                int serverVersion = m.IntArg(2, -1);
                if (serverVersion != ProtocolVersion)
                {
                    MarkProtocolRejected("version_mismatch",
                        ProtocolVersion.ToString(CultureInfo.InvariantCulture),
                        serverVersion > 0
                            ? serverVersion.ToString(CultureInfo.InvariantCulture)
                            : "unknown");
                    return;
                }
                _playerId = m.IntArg(0);
                Plugin.Log.LogInfo($"BZM: 服务器分配了 playerId = {PlayerId}（名字: {PlayerName}）");
            }
            _inbox.Enqueue(m);
        }

        private void MarkProtocolRejected(
            string code, string clientVersion, string serverVersion)
        {
            if (_protocolRejected) return;
            _protocolRejection = (code ?? "") + ":" + (clientVersion ?? "")
                + ":" + (serverVersion ?? "");
            _protocolRejected = true;
            _playerId = 0;
            _inbox.Enqueue(new NetMessage
            {
                Type = "PROTOCOL_REJECTED",
                Args = new[]
                {
                    code ?? "", clientVersion ?? "", serverVersion ?? "",
                },
                Session = Interlocked.Read(ref _session),
                RecvTime = Plugin.Clock.Elapsed.TotalSeconds,
            });
        }

        private void KcpOutput(byte[] buffer, int size)
        {
            try { _kcpSocket?.Send(buffer, 0, size, SocketFlags.None); } catch { }
        }

        private void DrainKcpLines()
        {
            if (_kcpLineBuf.Length == 0) return;
            // 之前每行都 ToString() 复制整个缓冲 + Remove 前移 → 大存档时 O(n²) 很慢
            string s = _kcpLineBuf.ToString();
            int start = 0;
            while (true)
            {
                int nl = s.IndexOf('\n', start);
                if (nl < 0) break;
                string line = s.Substring(start, nl - start).TrimEnd('\r');
                start = nl + 1;
                HandleIncomingLine(line);
            }
            if (start > 0) _kcpLineBuf.Remove(0, start);
        }

        /// <summary>收到一条裸 UDP 不可靠包：U &lt;seq&gt; &lt;TYPE&gt; &lt;playerId&gt; &lt;args...&gt;。</summary>
        private void HandleRawDatagram(byte[] data, int n)
        {
            string s = Encoding.UTF8.GetString(data, 1, n - 1);
            string[] parts = s.Split(' ');
            if (parts.Length < 4) return;

            uint seq;
            if (!uint.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out seq)) return;

            int senderId;
            if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out senderId)) return;
            if (senderId == 0 || senderId == _playerId) return;

            // POS and ENT originate on different threads. A newer animation
            // or position must not invalidate an in-flight vehicle sample.
            int stream = parts[2] == "POS" ? 0 : parts[2] == "ENT" ? 1
                : parts[2] == "ANIM" ? 2 : 3;
            long key = ((long)senderId << 2) | (uint)stream;
            uint last;
            if (_rawLastSeq.TryGetValue(key, out last) && unchecked((int)(seq - last)) <= 0) return;
            _rawLastSeq[key] = seq;

            NetMessage m = new NetMessage();
            m.RecvTime = Plugin.Clock.Elapsed.TotalSeconds;
            m.Session = Interlocked.Read(ref _session);
            m.Type = parts[2];
            if (m.Type == "ENT" && seq % 11 == 0)
            {
                m.TraceSeq = seq;
                m.TraceReceived = DateTime.UtcNow.Ticks;
            }
            m.Args = new string[parts.Length - 3];
            for (int i = 3; i < parts.Length; i++)
            {
                try { m.Args[i - 3] = Uri.UnescapeDataString(parts[i]); }
                catch { m.Args[i - 3] = parts[i]; }
            }
            _inbox.Enqueue(m);
        }

        private void KcpLoop()
        {
            while (_running && !_protocolRejected)
            {
                Socket sock = null;
                try
                {
                    IPAddress ip = null;
                    foreach (IPAddress a in Dns.GetHostAddresses(Host))
                    {
                        if (a.AddressFamily == AddressFamily.InterNetwork) { ip = a; break; }
                    }
                    if (ip == null) throw new Exception("解析不到 IPv4 地址: " + Host);
                    IPEndPoint ep = new IPEndPoint(ip, Port);

                    sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    sock.Connect(ep);
                    _kcpSocket = sock;

                    uint conv = (uint)_rng.Next(1, int.MaxValue);
                    if ((conv & 0xFF) == 0xF7) conv ^= 1;   // 别和裸包的 rawMagic 撞

                    kcp2k.Kcp k = new kcp2k.Kcp(conv, KcpOutput);
                    k.SetNoDelay(1, 10, 2, true);   // 回退：开拥塞控制后上传也变慢了(26s→40s)。存档 blob 已改走 TCP
                    k.SetWindowSize(1024, 1024);
                    _kcp = k;

                    Interlocked.Increment(ref _session);
                    _rawLastSeq.Clear();
                    _connected = true;
                    _playerId = 0;
                    _kcpLineBuf.Length = 0;
                    Plugin.Log.LogInfo("BZM: KCP 连接 " + Host + ":" + Port + " conv=" + conv);

                    SendReliable("HELLO", PlayerName, PlayerIdentity,
                        ProtocolVersion.ToString(CultureInfo.InvariantCulture));

                    byte[] dbuf = new byte[4096];
                    byte[] rbuf = new byte[65536];
                    long lastRecv = Plugin.Clock.ElapsedMilliseconds;
                    long lastPing = lastRecv;
                    uint transportAt = 0, previousRto = 0;
                    int peakPending = 0;

                    while (_running && !_protocolRejected)
                    {
                        // Drain a bounded burst before sleeping. A catch-up
                        // snapshot can queue many datagrams ahead of live ENT.
                        int packets = 0;
                        while (packets < 64 && sock.Available > 0)
                        {
                            packets++;
                            int n = sock.Receive(dbuf);
                            if (n > 0)
                            {
                                lastRecv = Plugin.Clock.ElapsedMilliseconds;
                                if (dbuf[0] == 0xF7) HandleRawDatagram(dbuf, n);
                                else lock (_writeLock) { k.Input(dbuf, 0, n); }
                            }
                        }

                        uint now = (uint)Plugin.Clock.ElapsedMilliseconds;
                        lock (_writeLock)
                        {
                            peakPending = Math.Max(peakPending, k.WaitSnd);
                            k.Update(now);
                            k.Flush();
                        }

                        while (true)
                        {
                            int n;
                            lock (_writeLock) n = k.Receive(rbuf, rbuf.Length);
                            if (n <= 0) break;
                            _kcpLineBuf.Append(Encoding.UTF8.GetString(rbuf, 0, n));
                            DrainKcpLines();
                            if (_protocolRejected) break;
                        }

                        if (now - transportAt >= 5000)
                        {
                            Plugin.Log.LogInfo($"BZM-KCP rttMs={k.rx_srtt} pendingMax={peakPending} timeoutRetransmits={k.xmit - previousRto} inbox={_inbox.Count}");
                            previousRto = k.xmit;
                            peakPending = 0;
                            transportAt = now;
                        }

                        long elapsed = Plugin.Clock.ElapsedMilliseconds;
                        if (elapsed - lastPing >= 2000)
                        {
                            lastPing = elapsed;
                            SendReliable("PING");   // 服务端按可靠消息刷新读超时。
                        }

                        // 加载存档时主线程卡住 30~60s，这期间可能收不到包 → 不要把连接判死
                        // （重连会拿到新的 playerId → 房间状态被清 → 窗口就卡在那了）
                        int timeoutMs = Plugin.IsLoadingScene ? 180000 : 20000;
                        if (elapsed - lastRecv > timeoutMs)
                        {
                            Plugin.Log.LogWarning("BZM: KCP " + (timeoutMs / 1000) + " 秒没收到任何包 → 重连");
                            break;
                        }

                        if (packets < 64) Thread.Sleep(2);
                    }
                }
                catch (Exception e)
                {
                    if (_running) Plugin.Log.LogWarning("BZM: KCP 连接异常: " + e.Message);
                }
                finally
                {
                    _connected = false;
                    _playerId = 0;
                    _kcp = null;
                    try { sock?.Close(); } catch { }
                    _kcpSocket = null;
                }

                if (_running && !_protocolRejected) Thread.Sleep(2000);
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
                        PlayerPose? pose = GetPosition();
                        if (pose.HasValue)
                        {
                            MotionTiming.Record(MotionTiming.Stage.PoseAge, pose.Value.Captured);
                            Send("POS", pose.Value.Args(_playerId));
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
