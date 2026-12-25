using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace BelowZeroMultiplayer.WorldSync.Core
{
    public enum LocalIdentityOutcome
    {
        Loaded,
        Created,
        RecoveredFromCorruption,
        EphemeralOnError
    }

    public sealed class LocalIdentityRecord
    {
        public string Identity { get; }
        public string DisplayName { get; }
        public string FilePath { get; }
        public string BackupPath { get; }
        public LocalIdentityOutcome Outcome { get; }
        public string Error { get; }

        public LocalIdentityRecord(
            string identity,
            string displayName,
            string filePath,
            string backupPath,
            LocalIdentityOutcome outcome,
            string error = null)
        {
            Identity = identity;
            DisplayName = displayName;
            FilePath = filePath;
            BackupPath = backupPath ?? "";
            Outcome = outcome;
            Error = error ?? "";
        }
    }

    /// <summary>
    /// Owns the non-Steam identity file. A bad file is copied aside before a
    /// replacement is written, and filesystem failures fall back to an
    /// in-memory identity so multiplayer startup never crashes.
    /// </summary>
    public sealed class LocalIdentityStore
    {
        private const int Version = 1;
        private const int MaxFileBytes = 4096;
        private readonly string _filePath;
        private readonly Func<byte[]> _randomBytes;

        public LocalIdentityStore(string filePath, Func<byte[]> randomBytes = null)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("Identity file path is required.", nameof(filePath));
            _filePath = Path.GetFullPath(filePath);
            _randomBytes = randomBytes ?? SecureRandomBytes;
        }

        public string FilePath { get { return _filePath; } }

        public LocalIdentityRecord LoadOrCreate()
        {
            bool existed = File.Exists(_filePath);
            if (existed)
            {
                int version;
                string identity;
                string storedName;
                try
                {
                    FileInfo info = new FileInfo(_filePath);
                    if (info.Length <= MaxFileBytes &&
                        IdentityJsonCodec.TryDecode(File.ReadAllText(_filePath, Encoding.UTF8),
                            out version, out identity, out storedName) &&
                        version == Version &&
                        PlayerIdentity.GetKind(identity) == PlayerIdentityKind.Anonymous)
                    {
                        return new LocalIdentityRecord(
                            identity,
                            NormalizeDisplayName(storedName, identity),
                            _filePath, "", LocalIdentityOutcome.Loaded);
                    }
                }
                catch (Exception e)
                {
                    // Do not overwrite a file we failed to read. An in-memory
                    // identity still lets the player connect without a crash.
                    return Ephemeral("Cannot read identity file: " + e.Message);
                }
            }

            LocalIdentityRecord generated = NewRecord();
            string backupPath = "";
            if (existed)
            {
                try
                {
                    backupPath = BackupCorruptFile();
                }
                catch (Exception e)
                {
                    // Preserve the unreadable original. Never replace it if a
                    // required safety backup could not be created.
                    return new LocalIdentityRecord(
                        generated.Identity, generated.DisplayName, _filePath, "",
                        LocalIdentityOutcome.EphemeralOnError,
                        "Cannot back up corrupt identity file: " + e.Message);
                }
            }

            try
            {
                WriteAtomic(generated.Identity, generated.DisplayName);
                return new LocalIdentityRecord(
                    generated.Identity, generated.DisplayName, _filePath, backupPath,
                    existed ? LocalIdentityOutcome.RecoveredFromCorruption
                        : LocalIdentityOutcome.Created);
            }
            catch (Exception writeError)
            {
                // Two instances may race on first creation. If the other
                // instance won, reuse its durable identity.
                LocalIdentityRecord raced = TryLoadExisting();
                if (raced != null)
                    return raced;
                return new LocalIdentityRecord(
                    generated.Identity, generated.DisplayName, _filePath, backupPath,
                    LocalIdentityOutcome.EphemeralOnError,
                    "Cannot persist identity file: " + writeError.Message);
            }
        }

        private LocalIdentityRecord TryLoadExisting()
        {
            try
            {
                if (!File.Exists(_filePath))
                    return null;
                string text = File.ReadAllText(_filePath, Encoding.UTF8);
                int version;
                string identity;
                string storedName;
                if (!IdentityJsonCodec.TryDecode(text, out version, out identity, out storedName) ||
                    version != Version ||
                    PlayerIdentity.GetKind(identity) != PlayerIdentityKind.Anonymous)
                    return null;
                return new LocalIdentityRecord(
                    identity, NormalizeDisplayName(storedName, identity),
                    _filePath, "", LocalIdentityOutcome.Loaded);
            }
            catch
            {
                return null;
            }
        }

        private LocalIdentityRecord NewRecord()
        {
            string identity = PlayerIdentity.CreateAnonymous(_randomBytes());
            return new LocalIdentityRecord(
                identity,
                PlayerIdentity.AnonymousDisplayName(identity),
                _filePath, "", LocalIdentityOutcome.Created);
        }

        private LocalIdentityRecord Ephemeral(string error)
        {
            LocalIdentityRecord generated = NewRecord();
            return new LocalIdentityRecord(
                generated.Identity, generated.DisplayName, _filePath, "",
                LocalIdentityOutcome.EphemeralOnError, error);
        }

        private string BackupCorruptFile()
        {
            string timestamp = DateTime.UtcNow.ToString(
                "yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
            string backup = _filePath + ".corrupt-" + timestamp + "-" +
                Guid.NewGuid().ToString("N").Substring(8);
            File.Copy(_filePath, backup, false);
            return backup;
        }

        private void WriteAtomic(string identity, string displayName)
        {
            string directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            string temp = _filePath + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(
                    IdentityJsonCodec.Encode(Version, identity, displayName));
                using (FileStream stream = new FileStream(
                    temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                if (File.Exists(_filePath))
                    File.Replace(temp, _filePath, null);
                else
                    File.Move(temp, _filePath);
            }
            finally
            {
                try
                {
                    if (File.Exists(temp))
                        File.Delete(temp);
                }
                catch
                {
                }
            }
        }

        private static string NormalizeDisplayName(string storedName, string identity)
        {
            return PlayerIdentity.IsSafeDisplayName(storedName)
                ? storedName.Trim()
                : PlayerIdentity.AnonymousDisplayName(identity);
        }

        private static byte[] SecureRandomBytes()
        {
            byte[] bytes = new byte[PlayerIdentity.AnonymousBytes];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
                rng.GetBytes(bytes);
            return bytes;
        }
    }

    internal static class IdentityJsonCodec
    {
        public static string Encode(int version, string identity, string displayName)
        {
            return "{\n"
                + "  \"version\": " + version.ToString(CultureInfo.InvariantCulture) + ",\n"
                + "  \"identity\": \"" + Escape(identity) + "\",\n"
                + "  \"displayName\": \"" + Escape(displayName) + "\"\n"
                + "}\n";
        }

        public static bool TryDecode(
            string json, out int version, out string identity, out string displayName)
        {
            version = 0;
            identity = "";
            displayName = "";
            Dictionary<string, object> values;
            if (!new Parser(json).TryParseObject(out values))
                return false;
            object rawVersion;
            object rawIdentity;
            object rawDisplayName;
            if (!values.TryGetValue("version", out rawVersion) ||
                !(rawVersion is long) ||
                !values.TryGetValue("identity", out rawIdentity) ||
                !(rawIdentity is string))
                return false;
            long number = (long)rawVersion;
            if (number < int.MinValue || number > int.MaxValue)
                return false;
            version = (int)number;
            identity = (string)rawIdentity;
            if (values.TryGetValue("displayName", out rawDisplayName))
            {
                if (!(rawDisplayName is string))
                    return false;
                displayName = (string)rawDisplayName;
            }
            return true;
        }

        private static string Escape(string value)
        {
            StringBuilder result = new StringBuilder(value.Length + 16);
            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                switch (ch)
                {
                    case '"': result.Append("\\\""); break;
                    case '\\': result.Append("\\\\"); break;
                    case '\b': result.Append("\\b"); break;
                    case '\f': result.Append("\\f"); break;
                    case '\n': result.Append("\\n"); break;
                    case '\r': result.Append("\\r"); break;
                    case '\t': result.Append("\\t"); break;
                    default:
                        if (ch < 0x20)
                            result.Append("\\u").Append(((int)ch).ToString("x4"));
                        else
                            result.Append(ch);
                        break;
                }
            }
            return result.ToString();
        }

        private sealed class Parser
        {
            private readonly string _text;
            private int _index;

            public Parser(string text)
            {
                _text = text ?? "";
            }

            public bool TryParseObject(out Dictionary<string, object> values)
            {
                values = new Dictionary<string, object>(StringComparer.Ordinal);
                SkipWhitespace();
                if (!Take('{'))
                    return false;
                SkipWhitespace();
                if (Take('}'))
                    return End();

                while (true)
                {
                    string key;
                    if (!TryReadString(out key) || values.ContainsKey(key))
                        return false;
                    SkipWhitespace();
                    if (!Take(':'))
                        return false;
                    SkipWhitespace();

                    object value;
                    if (!TryReadValue(out value))
                        return false;
                    values.Add(key, value);
                    SkipWhitespace();
                    if (Take('}'))
                        return End();
                    if (!Take(','))
                        return false;
                    SkipWhitespace();
                }
            }

            private bool TryReadValue(out object value)
            {
                value = null;
                if (_index >= _text.Length)
                    return false;
                if (_text[_index] == '"')
                {
                    string text;
                    if (!TryReadString(out text))
                        return false;
                    value = text;
                    return true;
                }

                int start = _index;
                if (_text[_index] == '-')
                    _index++;
                int digits = 0;
                while (_index < _text.Length && _text[_index] >= '0' && _text[_index] <= '9')
                {
                    _index++;
                    digits++;
                }
                if (digits == 0)
                    return false;
                long number;
                if (!long.TryParse(
                    _text.Substring(start, _index - start),
                    NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture,
                    out number))
                    return false;
                value = number;
                return true;
            }

            private bool TryReadString(out string value)
            {
                value = "";
                if (!Take('"'))
                    return false;
                StringBuilder result = new StringBuilder();
                while (_index < _text.Length)
                {
                    char ch = _text[_index++];
                    if (ch == '"')
                    {
                        value = result.ToString();
                        return true;
                    }
                    if (ch < 0x20)
                        return false;
                    if (ch != '\\')
                    {
                        result.Append(ch);
                        continue;
                    }
                    if (_index >= _text.Length)
                        return false;
                    char escaped = _text[_index++];
                    switch (escaped)
                    {
                        case '"': result.Append('"'); break;
                        case '\\': result.Append('\\'); break;
                        case '/': result.Append('/'); break;
                        case 'b': result.Append('\b'); break;
                        case 'f': result.Append('\f'); break;
                        case 'n': result.Append('\n'); break;
                        case 'r': result.Append('\r'); break;
                        case 't': result.Append('\t'); break;
                        case 'u':
                            if (_index + 4 > _text.Length)
                                return false;
                            int code;
                            if (!int.TryParse(
                                _text.Substring(_index, 4),
                                NumberStyles.HexNumber,
                                CultureInfo.InvariantCulture,
                                out code))
                                return false;
                            result.Append((char)code);
                            _index += 4;
                            break;
                        default:
                            return false;
                    }
                }
                return false;
            }

            private void SkipWhitespace()
            {
                while (_index < _text.Length && char.IsWhiteSpace(_text[_index]))
                    _index++;
            }

            private bool Take(char expected)
            {
                if (_index >= _text.Length || _text[_index] != expected)
                    return false;
                _index++;
                return true;
            }

            private bool End()
            {
                SkipWhitespace();
                return _index == _text.Length;
            }
        }
    }
}
