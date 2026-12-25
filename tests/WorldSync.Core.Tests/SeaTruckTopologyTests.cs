using System;
using BelowZeroMultiplayer.WorldSync.Core;
using Xunit;

namespace BelowZeroMultiplayer.WorldSync.Core.Tests
{
    public sealed class SeaTruckTopologyTests
    {
        private const string ChainVector =
            "MgpTCUEJbWFpbgktCUIJbWFpbjpBClMJQglzdG9yYWdlCUEJLQltYWluOkEK";
        private const string SplitVector =
            "MgpTCUEJbWFpbgktCS0JbWFpbjpBClMJQglzdG9yYWdlCS0JLQltb2Q6Qgo";

        [Fact]
        public void CanonicalChainMatchesSharedGoVector()
        {
            SeaTruckTopologyState state;
            string error;
            Assert.True(SeaTruckTopology.TryDecodeSnapshot(
                ChainVector, out state, out error), error);
            Assert.Equal("main:A", state.Nodes["A"].Group);
            Assert.Equal("A", state.Nodes["B"].Front);
            Assert.Equal(ChainVector, SeaTruckTopology.EncodeSnapshot(state, out error));
            Assert.Equal("", error);
        }

        [Fact]
        public void CanonicalizesFreshUnityCaptureWithoutClientGroupLabels()
        {
            SeaTruckTopologyState state;
            string error;
            Assert.True(SeaTruckTopology.TryCanonicalizeNodes(
                new[]
                {
                    new SeaTruckTopologyNode
                    {
                        Uid = "B", Class = "storage", Front = "A", Rear = "-",
                    },
                    new SeaTruckTopologyNode
                    {
                        Uid = "A", Class = "main", Front = "-", Rear = "B",
                    },
                }, out state, out error), error);
            Assert.Equal("main:A", state.Nodes["A"].Group);
            Assert.Equal("main:A", state.Nodes["B"].Group);
        }

        [Fact]
        public void DeltaSplitsChainAndReplacesWholeGroups()
        {
            SeaTruckTopologyState state;
            SeaTruckTopologyDelta delta;
            SeaTruckTopologyState next;
            string error;
            Assert.True(SeaTruckTopology.TryDecodeSnapshot(
                ChainVector, out state, out error), error);
            Assert.True(SeaTruckTopology.TryDecodeDelta(
                SplitVector, out delta, out error), error);
            Assert.True(SeaTruckTopology.TryApply(
                state, delta, out next, out error), error);
            Assert.Equal("main:A", next.Nodes["A"].Group);
            Assert.Equal("mod:B", next.Nodes["B"].Group);
            Assert.Equal("-", next.Nodes["A"].Rear);
            Assert.Equal("-", next.Nodes["B"].Front);
        }

        [Fact]
        public void BuildsMinimalAtomicAttachAndDetachChanges()
        {
            SeaTruckTopologyState authority, previous, current;
            string error;
            Assert.True(SeaTruckTopology.TryDecodeSnapshot(
                ChainVector, out authority, out error), error);
            previous = authority.Clone();
            current = authority.Clone();
            current.Nodes["B"].Front = "-";
            current.Nodes["B"].Rear = "-";
            current.Nodes["B"].Group = "mod:B";
            current.Nodes["A"].Rear = "-";
            current.Nodes["A"].Group = "main:A";

            SeaTruckTopologyDelta delta;
            Assert.True(SeaTruckTopology.TryBuildDelta(
                authority, previous, current, out delta, out error), error);
            Assert.Equal(2, delta.Upserts.Count);
            string encoded = SeaTruckTopology.EncodeDelta(delta, out error);
            Assert.NotEqual("", encoded);
            Assert.Equal(SplitVector, encoded);
        }

        [Theory]
        [InlineData("2\nS\tA\tmain\t-\tB\tmain:A\nS\tB\tstorage\t-\t-\tmain:A\n")]
        [InlineData("2\nS\tA\tmain\t-\t-\tmain:A\nS\tA\tstorage\t-\t-\tmod:A\n")]
        [InlineData("2\nS\tA\tmain\t-\tB\tmain:A\nS\tB\tstorage\tA\t-\tmod:B\n")]
        public void RejectsNonReciprocalDuplicateAndCrossGroupNodes(string text)
        {
            string encoded = Convert.ToBase64String(
                    System.Text.Encoding.UTF8.GetBytes(text))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            SeaTruckTopologyState state;
            string error;
            Assert.False(SeaTruckTopology.TryDecodeSnapshot(
                encoded, out state, out error));
            Assert.NotEqual("", error);
        }

        [Fact]
        public void EncodeRejectsStateWhoseEncodedPayloadExceedsSharedLimit()
        {
            SeaTruckTopologyState state = new SeaTruckTopologyState();
            for (int i = 0; i < 100; i++)
            {
                string uid = i.ToString("D3") + new string('x', 125);
                state.Nodes[uid] = new SeaTruckTopologyNode
                {
                    Uid = uid, Class = "module", Front = "-", Rear = "-",
                    Group = "mod:" + uid,
                };
            }
            string error;
            Assert.Equal("", SeaTruckTopology.EncodeSnapshot(state, out error));
            Assert.Contains("too large", error);
        }
    }
}
