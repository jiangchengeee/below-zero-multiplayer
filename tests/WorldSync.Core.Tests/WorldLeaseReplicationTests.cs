using System;
using System.Collections.Generic;
using System.Diagnostics;
using BelowZeroMultiplayer.WorldState;
using Xunit;

// Compile the production scheduler directly. Only the clock, network and
// plugin callbacks are replaced so expiry and late packets are deterministic.
namespace UnityEngine
{
    internal static class Time { internal static float unscaledTime; }
}

namespace BelowZeroMultiplayer
{
    internal record struct NetMessage(string Type, params string[] Args)
    {
        public string Arg(int index) => Args[index];
    }

    internal sealed class Plugin
    {
        public static readonly Stopwatch Clock = Stopwatch.StartNew();
        public static class Log { public static void LogWarning(string text) { } }
        public bool IsPersistentWorldSession => true;
        public bool CanSendWorldState = true;
        public bool IsWorldRestoreReady => true;
        public readonly List<NetMessage> Sent = new();
        public readonly List<string> Repairs = new();
        public void SendWorldState(string type, params string[] args) =>
            Sent.Add(new NetMessage(type, args));
        public bool RequestEntityRepair(string entity)
        {
            Repairs.Add(entity);
            return true;
        }
        public void RecordEntityRepair(string entity) => Assert.True(Repairs.Remove(entity));
        public void RequestMaterializedWorldResync(string reason) => Assert.Fail(reason);
    }
}

namespace BelowZeroMultiplayer.WorldSync.Core.Tests
{
    public sealed class WorldLeaseReplicationTests
    {
        [Fact]
        public void TimeoutPausesOnlyAffectedUidAndLateGrantUsesOldRequestId()
        {
            var plugin = new Plugin();
            var leases = new WorldLeaseReplication(plugin);
            const string a = "container:a", b = "seatrucktopology:world";
            UnityEngine.Time.unscaledTime = 0;
            leases.QueueMutation(a, _ => Assert.Fail("expired write was replayed"));
            string old = plugin.Sent[0].Arg(0);
            UnityEngine.Time.unscaledTime = 7;
            bool topologySent = false;
            leases.QueueMutation(b, release => { topologySent = true; release(); });
            UnityEngine.Time.unscaledTime = 11;
            leases.Update();
            Assert.Equal(a, Assert.Single(plugin.Repairs));
            Assert.Equal("LEASE_RELEASE", plugin.Sent[2].Type);
            Assert.Equal(old, plugin.Sent[2].Arg(1));
            leases.HandleNetworkMessage(new("LEASE_GRANTED", plugin.Sent[1].Arg(0), b));
            Assert.True(topologySent);
            bool freshSent = false;
            leases.QueueMutation(a, release => { freshSent = true; release(); });
            Assert.Equal(4, plugin.Sent.Count);
            leases.FinishRepair(a);
            string fresh = plugin.Sent[4].Arg(0);
            Assert.NotEqual(old, fresh);
            leases.HandleNetworkMessage(new("LEASE_GRANTED", old, a));
            Assert.Equal(old, plugin.Sent[5].Arg(1));
            Assert.False(freshSent);
            leases.HandleNetworkMessage(new("LEASE_GRANTED", fresh, a));
            Assert.True(freshSent);
            Assert.False(leases.HasPendingMutations);
        }

        [Fact]
        public void GrantWhileLoadingIsReleasedAndReacquiredWhenCoreCanSend()
        {
            var plugin = new Plugin();
            var leases = new WorldLeaseReplication(plugin);
            const string uid = "container:a";
            int sent = 0;
            leases.QueueMutation(uid, release => { sent++; release(); });
            plugin.CanSendWorldState = false;
            leases.HandleNetworkMessage(new("LEASE_GRANTED", plugin.Sent[0].Arg(0), uid));
            Assert.Equal(0, sent);
            Assert.Equal("LEASE_RELEASE", plugin.Sent[1].Type);
            leases.Update();
            Assert.Equal(2, plugin.Sent.Count);
            plugin.CanSendWorldState = true;
            leases.Update();
            leases.HandleNetworkMessage(new("LEASE_GRANTED", plugin.Sent[2].Arg(0), uid));
            Assert.Equal(1, sent);
            Assert.False(leases.HasPendingMutations);
        }

        [Fact]
        public void DelayedSendSerializesUidAndOldCallbackCannotReleaseNewSession()
        {
            var plugin = new Plugin();
            var leases = new WorldLeaseReplication(plugin);
            const string uid = "container:a";
            Action delayed = null;
            leases.QueueMutation(uid, release => delayed = release);
            leases.HandleNetworkMessage(new("LEASE_GRANTED", plugin.Sent[0].Arg(0), uid));
            leases.QueueMutation(uid, _ => Assert.Fail("stale session callback"));
            Assert.Single(plugin.Sent);
            leases.ResetSession();
            leases.QueueMutation(uid, release => release());
            delayed();
            Assert.Equal(2, plugin.Sent.Count);
            leases.HandleNetworkMessage(new("LEASE_GRANTED", plugin.Sent[1].Arg(0), uid));
            Assert.Equal(3, plugin.Sent.Count);
            Assert.False(leases.HasPendingMutations);
        }
    }
}
