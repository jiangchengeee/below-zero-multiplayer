using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BelowZeroMultiplayer.WorldSync.Core
{
    public enum PlayerIdentityKind
    {
        Invalid,
        Steam,
        Anonymous,
        Development
    }

    /// <summary>
    /// Canonical persistent identity helpers shared by the client and its
    /// tests. Network player IDs are connection-local and are not identities.
    /// </summary>
    public static class PlayerIdentity
    {
        public const int AnonymousBytes = 16;
        private const int AnonymousHexLength = AnonymousBytes * 2;

        public static PlayerIdentityKind GetKind(string raw)
        {
            string value = (raw ?? "").Trim();
            if (value.StartsWith("steam:", StringComparison.Ordinal))
                return IsCanonicalSteam(value) ? PlayerIdentityKind.Steam : PlayerIdentityKind.Invalid;
            if (value.StartsWith("anon:", StringComparison.Ordinal))
                return IsCanonicalAnonymous(value) ? PlayerIdentityKind.Anonymous : PlayerIdentityKind.Invalid;
            if (value.StartsWith("dev:", StringComparison.Ordinal))
                return IsCanonicalDevelopment(value) ? PlayerIdentityKind.Development : PlayerIdentityKind.Invalid;
            return PlayerIdentityKind.Invalid;
        }

        public static bool TryParse(string raw, out string canonical, out PlayerIdentityKind kind)
        {
            string value = (raw ?? "").Trim();
            kind = GetKind(value);
            switch (kind)
            {
                case PlayerIdentityKind.Steam:
                    ulong steamId = ulong.Parse(
                        value.Substring("steam:".Length),
                        NumberStyles.None,
                        CultureInfo.InvariantCulture);
                    canonical = "steam:" + steamId.ToString(CultureInfo.InvariantCulture);
                    return true;
                case PlayerIdentityKind.Anonymous:
                case PlayerIdentityKind.Development:
                    canonical = value;
                    return true;
                default:
                    canonical = "";
                    return false;
            }
        }

        public static string CreateAnonymous(byte[] randomBytes)
        {
            if (randomBytes == null || randomBytes.Length != AnonymousBytes)
            {
                throw new ArgumentException(
                    "Anonymous identity requires exactly 16 random bytes.",
                    nameof(randomBytes));
            }

            const string hex = "0123456789abcdef";
            StringBuilder result = new StringBuilder("anon:", AnonymousHexLength + 5);
            for (int i = 0; i < randomBytes.Length; i++)
            {
                byte value = randomBytes[i];
                result.Append(hex[value >> 4]);
                result.Append(hex[value & 0x0f]);
            }
            return result.ToString();
        }

        public static string CreateRandomAnonymous()
        {
            byte[] bytes = new byte[AnonymousBytes];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
                rng.GetBytes(bytes);
            return CreateAnonymous(bytes);
        }

        public static string AnonymousDisplayName(string identity)
        {
            if (GetKind(identity) != PlayerIdentityKind.Anonymous)
                return "Explorer";
            string suffix = identity.Substring(identity.Length - 4);
            return "Explorer-" + suffix.ToUpperInvariant();
        }

        public static bool IsSafeDisplayName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;
            string trimmed = name.Trim();
            if (trimmed.Length > 32)
                return false;
            for (int i = 0; i < trimmed.Length; i++)
            {
                if (char.IsControl(trimmed[i]))
                    return false;
            }
            return true;
        }

        private static bool IsCanonicalSteam(string value)
        {
            const string prefix = "steam:";
            string digits = value.Substring(prefix.Length);
            ulong steamId;
            return digits.Length > 0
                && digits[0] != '0'
                && ulong.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out steamId)
                && steamId != 0;
        }

        private static bool IsCanonicalAnonymous(string value)
        {
            const string prefix = "anon:";
            string raw = value.Substring(prefix.Length);
            if (raw.Length != AnonymousHexLength)
                return false;
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if ((ch < '0' || ch > '9') && (ch < 'a' || ch > 'f'))
                    return false;
            }
            return true;
        }

        private static bool IsCanonicalDevelopment(string value)
        {
            const string prefix = "dev:";
            string raw = value.Substring(prefix.Length);
            if (raw.Length != 24)
                return false;
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if ((ch < '0' || ch > '9') && (ch < 'a' || ch > 'f'))
                    return false;
            }
            return true;
        }
    }

    /// <summary>Deterministic local file naming for optional multi-instance profiles.</summary>
    public static class IdentityProfile
    {
        private const int MaxProfileLength = 32;

        public static string FileNameFor(string profile)
        {
            if (string.IsNullOrEmpty(profile))
                return "bzm-identity.json";
            if (IsSafe(profile))
                return "bzm-identity-" + profile + ".json";

            byte[] hash;
            using (SHA256 sha = SHA256.Create())
                hash = sha.ComputeHash(Encoding.UTF8.GetBytes(profile));
            return "bzm-identity-h-" + ToHex(hash, 16) + ".json";
        }

        public static string PathFor(string configDirectory, string profile)
        {
            if (string.IsNullOrWhiteSpace(configDirectory))
                throw new ArgumentException("Config directory is required.", nameof(configDirectory));
            return System.IO.Path.Combine(configDirectory, FileNameFor(profile));
        }

        public static bool IsSafe(string profile)
        {
            if (string.IsNullOrEmpty(profile) || profile.Length > MaxProfileLength)
                return false;
            for (int i = 0; i < profile.Length; i++)
            {
                char ch = profile[i];
                bool letter = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z');
                bool digit = ch >= '0' && ch <= '9';
                if (!letter && !digit && ch != '_' && ch != '-')
                    return false;
            }
            return true;
        }

        private static string ToHex(byte[] bytes, int count)
        {
            const string hex = "0123456789abcdef";
            StringBuilder result = new StringBuilder(count * 2);
            for (int i = 0; i < count; i++)
            {
                result.Append(hex[bytes[i] >> 4]);
                result.Append(hex[bytes[i] & 0x0f]);
            }
            return result.ToString();
        }
    }
}
