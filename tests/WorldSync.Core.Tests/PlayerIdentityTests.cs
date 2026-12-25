using System;
using System.IO;
using System.Linq;
using System.Text;
using BelowZeroMultiplayer.WorldSync.Core;
using Xunit;

namespace BelowZeroMultiplayer.WorldSync.Core.Tests
{
    public sealed class PlayerIdentityTests
    {
        private const string AnonymousA = "anon:000102030405060708090a0b0c0d0e0f";
        private const string AnonymousB = "anon:101112131415161718191a1b1c1d1e1f";
        private const string Steam = "steam:76561199684220342";

        [Fact]
        public void AnonymousIdentityIsExactly128BitsOfLowercaseHex()
        {
            byte[] bytes = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();

            Assert.Equal(AnonymousA, PlayerIdentity.CreateAnonymous(bytes));
            Assert.Equal(PlayerIdentityKind.Anonymous, PlayerIdentity.GetKind(AnonymousA));
            Assert.Equal("Explorer-0E0F", PlayerIdentity.AnonymousDisplayName(AnonymousA));
            Assert.Throws<ArgumentException>(() => PlayerIdentity.CreateAnonymous(new byte[15]));
        }

        [Fact]
        public void IdentityParserRejectsAliasesAndMalformedValues()
        {
            Assert.Equal(PlayerIdentityKind.Steam, PlayerIdentity.GetKind(Steam));
            Assert.Equal(PlayerIdentityKind.Development,
                PlayerIdentity.GetKind("dev:000102030405060708090a0b"));
            Assert.Equal(PlayerIdentityKind.Invalid,
                PlayerIdentity.GetKind(AnonymousA.ToUpperInvariant()));
            Assert.Equal(PlayerIdentityKind.Invalid,
                PlayerIdentity.GetKind("anon:000102030405060708090a0b0c0d0e"));
            Assert.Equal(PlayerIdentityKind.Invalid,
                PlayerIdentity.GetKind("steam:076561199684220342"));
            Assert.Equal(PlayerIdentityKind.Invalid, PlayerIdentity.GetKind("anonymous"));
        }

        [Fact]
        public void ProfilesAreIsolatedAndUnsafeNamesBecomeStableHashes()
        {
            string root = Path.Combine(Path.GetTempPath(), "bzm-identity-profile-test");

            string defaultPath = IdentityProfile.PathFor(root, "");
            string player2 = IdentityProfile.PathFor(root, "player2");
            string unsafeFirst = IdentityProfile.PathFor(root, "../player2");
            string unsafeSecond = IdentityProfile.PathFor(root, "../player2");
            string unsafeOther = IdentityProfile.PathFor(root, "..\\player2");

            Assert.Equal("bzm-identity.json", Path.GetFileName(defaultPath));
            Assert.Equal("bzm-identity-player2.json", Path.GetFileName(player2));
            Assert.Equal(unsafeFirst, unsafeSecond);
            Assert.NotEqual(unsafeFirst, unsafeOther);
            Assert.Equal(root, Path.GetDirectoryName(unsafeFirst));
            Assert.Matches(@"^bzm-identity-h-[0-9a-f]{32}\.json$", Path.GetFileName(unsafeFirst));
        }

        [Fact]
        public void LocalStoreCreatesAtomicallyReloadsAndRegeneratesAfterDeletion()
        {
            string directory = TempDirectory();
            string path = Path.Combine(directory, "bzm-identity.json");
            int generation = 0;
            LocalIdentityStore store = new LocalIdentityStore(
                path, () => Bytes(generation++ == 0 ? 0 : 16));

            LocalIdentityRecord first = store.LoadOrCreate();
            Assert.Equal(AnonymousA, first.Identity);
            Assert.Equal("Explorer-0E0F", first.DisplayName);
            Assert.Equal(LocalIdentityOutcome.Created, first.Outcome);
            Assert.True(File.Exists(path));
            Assert.False(File.Exists(path + ".tmp"));
            Assert.Contains("\"version\": 1", File.ReadAllText(path, Encoding.UTF8));
            Assert.Contains("\"identity\": \"" + AnonymousA + "\"", File.ReadAllText(path));

            LocalIdentityRecord loaded =
                new LocalIdentityStore(path, () => Bytes(16)).LoadOrCreate();
            Assert.Equal(first.Identity, loaded.Identity);
            Assert.Equal(LocalIdentityOutcome.Loaded, loaded.Outcome);

            File.Delete(path);
            LocalIdentityRecord regenerated = store.LoadOrCreate();
            Assert.Equal(AnonymousB, regenerated.Identity);
            Assert.NotEqual(first.Identity, regenerated.Identity);
            Assert.Equal(LocalIdentityOutcome.Created, regenerated.Outcome);
        }

        [Fact]
        public void CorruptFileIsBackedUpBeforeReplacementAndIdentitySurvivesRename()
        {
            string directory = TempDirectory();
            string path = Path.Combine(directory, "bzm-identity.json");
            const string corrupt = "{not valid json";
            File.WriteAllText(path, corrupt, Encoding.UTF8);
            LocalIdentityStore store = new LocalIdentityStore(path, () => Bytes(0));

            LocalIdentityRecord recovered = store.LoadOrCreate();
            Assert.Equal(LocalIdentityOutcome.RecoveredFromCorruption, recovered.Outcome);
            Assert.Equal(AnonymousA, recovered.Identity);
            Assert.True(File.Exists(recovered.BackupPath));
            Assert.Equal(corrupt, File.ReadAllText(recovered.BackupPath, Encoding.UTF8));
            Assert.NotEqual(corrupt, File.ReadAllText(path, Encoding.UTF8));

            File.WriteAllText(path,
                "{\"version\":1,\"identity\":\"" + AnonymousA +
                "\",\"displayName\":\"Miner \\\"Q\\\"\"}",
                new UTF8Encoding(false));
            LocalIdentityRecord renamed = store.LoadOrCreate();
            Assert.Equal(LocalIdentityOutcome.Loaded, renamed.Outcome);
            Assert.Equal(AnonymousA, renamed.Identity);
            Assert.Equal("Miner \"Q\"", renamed.DisplayName);
        }

        [Fact]
        public void FilesystemFailureReturnsUsableEphemeralIdentityInsteadOfThrowing()
        {
            string directory = TempDirectory();
            string path = Path.Combine(directory, "cannot-write-here");
            Directory.CreateDirectory(path);
            LocalIdentityStore store = new LocalIdentityStore(path, () => Bytes(0));

            LocalIdentityRecord record = store.LoadOrCreate();

            Assert.Equal(AnonymousA, record.Identity);
            Assert.Equal(LocalIdentityOutcome.EphemeralOnError, record.Outcome);
            Assert.False(string.IsNullOrEmpty(record.Error));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp-*"));
        }

        [Fact]
        public void SteamWinsDuringGraceButLateSteamCannotReplaceChosenAnonymousIdentity()
        {
            string directory = TempDirectory();
            string path = Path.Combine(directory, "bzm-identity.json");
            DateTimeOffset start = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
            string steam = "";
            PlayerIdentityResolver resolver = new PlayerIdentityResolver(
                "", () => steam, () => "Ada", new LocalIdentityStore(path, () => Bytes(0)),
                TimeSpan.FromSeconds(2));

            SelectedPlayerIdentity initial = resolver.Poll(start);
            Assert.Null(initial);
            Assert.False(File.Exists(path));

            SelectedPlayerIdentity anonymous = resolver.Poll(start.AddSeconds(3));
            Assert.Equal(AnonymousA, anonymous.Identity);
            Assert.Equal(PlayerIdentitySource.LocalAnonymous, anonymous.Source);

            steam = Steam;
            SelectedPlayerIdentity stillAnonymous = resolver.Poll(start.AddSeconds(4));
            Assert.Same(anonymous, stillAnonymous);
            Assert.Equal(AnonymousA, stillAnonymous.Identity);
        }

        [Fact]
        public void SteamBeforeDeadlineAvoidsCreatingAnonymousFile()
        {
            string directory = TempDirectory();
            string path = Path.Combine(directory, "bzm-identity.json");
            DateTimeOffset start = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
            PlayerIdentityResolver resolver = new PlayerIdentityResolver(
                "", () => Steam, () => "Ada", new LocalIdentityStore(path, () => Bytes(0)),
                TimeSpan.FromSeconds(2));

            SelectedPlayerIdentity selected = resolver.Poll(start.AddMilliseconds(250));

            Assert.NotNull(selected);
            Assert.Equal(Steam, selected.Identity);
            Assert.Equal("Ada", selected.DisplayName);
            Assert.Equal(PlayerIdentitySource.Steam, selected.Source);
            Assert.False(File.Exists(path));
        }

        [Fact]
        public void ExplicitTestOverrideHasPriorityAndIsNeverPersisted()
        {
            string directory = TempDirectory();
            string path = Path.Combine(directory, "bzm-identity.json");
            DateTimeOffset now = DateTimeOffset.UtcNow;
            PlayerIdentityResolver resolver = new PlayerIdentityResolver(
                AnonymousB, () => Steam, () => "Ada",
                new LocalIdentityStore(path, () => Bytes(0)), TimeSpan.FromSeconds(2));

            SelectedPlayerIdentity selected = resolver.Poll(now);

            Assert.Equal(AnonymousB, selected.Identity);
            Assert.Equal(PlayerIdentitySource.ExplicitTestOverride, selected.Source);
            Assert.False(File.Exists(path));
        }

        private static byte[] Bytes(int start)
        {
            return Enumerable.Range(start, 16).Select(i => (byte)i).ToArray();
        }

        private static string TempDirectory()
        {
            string path = Path.Combine(
                Path.GetTempPath(), "bzm-identity-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }
    }
}
