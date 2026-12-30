using System;
using System.Globalization;
using BepInEx;
using BelowZeroMultiplayer.WorldSync.Core;

namespace BelowZeroMultiplayer
{
    internal sealed class ClientIdentity
    {
        private readonly Plugin _host;

        internal ClientIdentity(Plugin host)
        {
            _host = host;
        }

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
        internal void TryResolveName()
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
            Plugin.Log.LogInfo("BZM: 拿到 Steam 昵称 = " + n);

            if (_host.Connection != null)
            {
                _host.Connection.PlayerName = n;
                if (_host.Connection.PlayerId != 0)
                {
                    _host.Connection.Send("RENAME", n);
                }
            }
        }

        internal void Configure()
        {
            _playerName = "玩家";
#if BZM_E2E
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BZM_E2E_ROLE")))
                _identityOverride = Environment.GetEnvironmentVariable("BZM_E2E_IDENTITY") ?? "";
#endif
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
            Plugin.Log.LogInfo("BZM: 身份选择开始（Steam 优先，2 秒后回退本机匿名身份；档案文件="
                + path + "）");
        }

        internal void TryResolveIdentity()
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
                Plugin.Log.LogWarning("BZM: 本机身份解析异常，本次使用临时匿名身份: " + e);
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
            Plugin.Log.LogInfo("BZM: 持久玩家身份 = " + selected.Identity
                + "（来源=" + source + "）");
#else
            Plugin.Log.LogInfo("BZM: 持久玩家身份 = " + selected.Identity);
#endif

            LocalIdentityRecord local = selected.LocalRecord;
            if (local != null)
            {
                switch (local.Outcome)
                {
                    case LocalIdentityOutcome.Created:
                        Plugin.Log.LogInfo("BZM: 已生成并保存本机匿名身份: " + local.FilePath);
                        break;
                    case LocalIdentityOutcome.Loaded:
                        Plugin.Log.LogInfo("BZM: 已加载本机匿名身份: " + local.FilePath);
                        break;
                    case LocalIdentityOutcome.RecoveredFromCorruption:
                        Plugin.Log.LogWarning("BZM: 身份文件损坏，原文件已备份到 " + local.BackupPath
                            + "，并生成新匿名身份: " + local.FilePath);
                        break;
                    case LocalIdentityOutcome.EphemeralOnError:
                        Plugin.Log.LogWarning("BZM: 身份文件无法持久化，本次使用临时匿名身份。"
                            + local.Error);
                        break;
                }
            }

            _host.StartNetworking();
        }
    }
}
