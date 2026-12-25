using System;

namespace BelowZeroMultiplayer.WorldSync.Core
{
    public enum PlayerIdentitySource
    {
#if BZM_E2E
        ExplicitTestOverride,
#endif
        Steam,
        LocalAnonymous
    }

    public sealed class SelectedPlayerIdentity
    {
        public string Identity { get; }
        public string DisplayName { get; }
        public PlayerIdentityKind Kind { get; }
        public PlayerIdentitySource Source { get; }
        public LocalIdentityRecord LocalRecord { get; }

        public SelectedPlayerIdentity(
            string identity,
            string displayName,
            PlayerIdentityKind kind,
            PlayerIdentitySource source,
            LocalIdentityRecord localRecord = null)
        {
            Identity = identity;
            DisplayName = displayName ?? "";
            Kind = kind;
            Source = source;
            LocalRecord = localRecord;
        }
    }

    /// <summary>
    /// Selects one persistent identity before networking starts. Steam wins
    /// during a short startup grace period; after the grace expires an
    /// anonymous identity is chosen permanently for this process.
    /// </summary>
    public sealed class PlayerIdentityResolver
    {
#if BZM_E2E
        private readonly string _testOverride;
#endif
        private readonly Func<string> _tryGetSteamIdentity;
        private readonly Func<string> _tryGetSteamName;
        private readonly LocalIdentityStore _store;
        private readonly TimeSpan _steamGrace;
        private DateTimeOffset _deadline;
        private bool _started;
        private SelectedPlayerIdentity _selected;

        public PlayerIdentityResolver(
            Func<string> tryGetSteamIdentity,
            Func<string> tryGetSteamName,
            LocalIdentityStore store,
            TimeSpan steamGrace)
        {
            if (store == null)
                throw new ArgumentNullException(nameof(store));
            if (steamGrace < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(steamGrace));
            _tryGetSteamIdentity = tryGetSteamIdentity ?? (() => "");
            _tryGetSteamName = tryGetSteamName ?? (() => null);
            _store = store;
            _steamGrace = steamGrace;
        }

#if BZM_E2E
        public PlayerIdentityResolver(
            string testOverride,
            Func<string> tryGetSteamIdentity,
            Func<string> tryGetSteamName,
            LocalIdentityStore store,
            TimeSpan steamGrace)
            : this(tryGetSteamIdentity, tryGetSteamName, store, steamGrace)
        {
            _testOverride = testOverride ?? "";
        }
#endif

        public SelectedPlayerIdentity Selected { get { return _selected; } }

        public SelectedPlayerIdentity Poll(DateTimeOffset now)
        {
            if (_selected != null)
                return _selected;
            if (!_started)
            {
                _started = true;
                _deadline = now + _steamGrace;
            }

#if BZM_E2E
            string explicitIdentity;
            PlayerIdentityKind explicitKind;
            if (PlayerIdentity.TryParse(_testOverride, out explicitIdentity, out explicitKind))
            {
                _selected = new SelectedPlayerIdentity(
                    explicitIdentity,
                    DisplayNameForExplicit(explicitIdentity, explicitKind),
                    explicitKind,
                    PlayerIdentitySource.ExplicitTestOverride);
                return _selected;
            }
#endif

            if (now < _deadline)
            {
                string steamIdentity;
                PlayerIdentityKind steamKind;
                string rawSteam = SafeInvoke(_tryGetSteamIdentity);
                if (PlayerIdentity.TryParse(rawSteam, out steamIdentity, out steamKind) &&
                    steamKind == PlayerIdentityKind.Steam)
                {
                    _selected = new SelectedPlayerIdentity(
                        steamIdentity,
                        SafeDisplayName(SafeInvoke(_tryGetSteamName)),
                        PlayerIdentityKind.Steam,
                        PlayerIdentitySource.Steam);
                    return _selected;
                }
                return null;
            }

            LocalIdentityRecord local = _store.LoadOrCreate();
            _selected = new SelectedPlayerIdentity(
                local.Identity,
                local.DisplayName,
                PlayerIdentityKind.Anonymous,
                PlayerIdentitySource.LocalAnonymous,
                local);
            return _selected;
        }

#if BZM_E2E
        private string DisplayNameForExplicit(string identity, PlayerIdentityKind kind)
        {
            if (kind == PlayerIdentityKind.Anonymous)
                return PlayerIdentity.AnonymousDisplayName(identity);
            if (kind == PlayerIdentityKind.Steam)
                return SafeDisplayName(SafeInvoke(_tryGetSteamName));
            return PlayerIdentity.AnonymousDisplayName("anon:" + identity.Substring(identity.Length - 4));
        }
#endif

        private static string SafeInvoke(Func<string> callback)
        {
            try
            {
                return callback();
            }
            catch
            {
                return "";
            }
        }

        private static string SafeDisplayName(string raw)
        {
            return PlayerIdentity.IsSafeDisplayName(raw) ? raw.Trim() : "";
        }
    }
}
