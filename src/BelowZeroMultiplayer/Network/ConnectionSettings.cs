using System;
using System.Globalization;
using BepInEx.Configuration;

namespace BelowZeroMultiplayer
{
    internal sealed class ConnectionSettings
    {
        // ---------------- 网络配置 ----------------
        // 现在放在 BepInEx 配置文件里（BepInEx/config/com.jiangchengeee.bzm.cfg）
        // 默认连云服务器；想连本机就改成 127.0.0.1
        private readonly string _serverHost;
        private readonly string _transport;
        private readonly int _serverPort;
        private const int SendIntervalMs = 33;           // 30 Hz（每 33ms 发一次）

        internal ConnectionSettings(ConfigFile config)
        {
            // 服务器地址/端口：写进 BepInEx 配置，改的时候不用重新编译
            _serverHost = config.Bind("网络", "ServerHost", "8.148.11.139",
                "联机服务器地址（本地测试改成 127.0.0.1）").Value;
            _serverPort = config.Bind("网络", "ServerPort", 7888, "联机服务器端口").Value;
            _transport = config.Bind("网络", "Transport", "tcp",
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
            Plugin.Log.LogInfo("BZM: 服务器地址 = " + _serverHost + ":" + _serverPort + " 传输=" + _transport);
        }

        internal Net Create(ClientIdentity identity, PlayerMotion positions)
        {
            return new Net
            {
                Host = _serverHost,
                Port = _serverPort,
                PlayerName = identity.NetworkPlayerName,
                PlayerIdentity = identity.NetworkPlayerIdentity,
                SendIntervalMs = SendIntervalMs,
                Transport = _transport,
                GetPosition = positions.ReadMyPosition
            };
        }
    }
}
