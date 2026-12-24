using System.Collections.Generic;
using System.Globalization;

namespace BelowZeroMultiplayer.WorldSync.Core
{
    /// <summary>One replicated item. Slot is empty for ordinary storage containers.</summary>
    public sealed class SyncContainerItem : System.IEquatable<SyncContainerItem>
    {
        public string ItemUid { get; }
        public int TechType { get; }
        public string Slot { get; }

        public SyncContainerItem(string itemUid, int techType, string slot)
        {
            ItemUid = itemUid ?? "";
            TechType = techType;
            Slot = slot ?? "";
        }

        public SyncContainerItem Clone()
        {
            return new SyncContainerItem(ItemUid, TechType, Slot);
        }

        public bool Equals(SyncContainerItem other)
        {
            return other != null
                && ItemUid == other.ItemUid
                && TechType == other.TechType
                && Slot == other.Slot;
        }

        public override bool Equals(object obj)
        {
            return Equals(obj as SyncContainerItem);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = ItemUid != null ? ItemUid.GetHashCode() : 0;
                hash = hash * 397 ^ TechType;
                return hash * 397 ^ (Slot != null ? Slot.GetHashCode() : 0);
            }
        }
    }

    /// <summary>A point-in-time view of one loaded container.</summary>
    public sealed class SyncContainerSnapshot
    {
        public string ContainerUid { get; }
        public List<SyncContainerItem> Items { get; }

        public SyncContainerSnapshot(string containerUid, List<SyncContainerItem> items)
        {
            ContainerUid = containerUid ?? "";
            Items = items ?? new List<SyncContainerItem>();
        }
    }

    /// <summary>A protocol line after the server has attached the sender player id.</summary>
    public struct WorldMessage
    {
        public string Type;
        public string[] Args;

        public WorldMessage(string type, params string[] args)
        {
            Type = type;
            Args = args ?? new string[0];
        }

        public string Arg(int index)
        {
            return Args != null && index >= 0 && index < Args.Length ? Args[index] : "";
        }

        public int IntArg(int index, int fallback = 0)
        {
            int value;
            return int.TryParse(Arg(index), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out value) ? value : fallback;
        }
    }

    /// <summary>
    /// Game-side world port. The core decides which logical state should exist;
    /// the adapter turns that into ItemsContainer/Equipment/Pickupable calls.
    /// </summary>
    public interface IContainerWorld
    {
        List<SyncContainerSnapshot> CaptureLoadedContainers();
        bool IsContainerLoaded(string containerUid);
        void ApplyDesiredState(string containerUid,
            IReadOnlyList<SyncContainerItem> items, long version);
    }

    public interface IWorldMessageSink
    {
        void SendReliable(string type, params string[] args);
    }

    public interface ISyncContext
    {
        int LocalPlayerId { get; }
        bool CanSend { get; }
        bool CanPublishSnapshots { get; }
        bool CanAcceptMessages { get; }
        double Now { get; }
        string NextGeneration();
    }

    public interface ISyncLog
    {
        void Info(string message);
        void Warning(string message);
    }

    public sealed class ContainerSyncOptions
    {
        public int SnapshotChunkSize = 8;
        public int MaxSnapshotChunks = 256;
        public int MaxIncomingSnapshots = 128;
        public int MaxQueuedWorkPerContainer = 256;
        public int MaxOutboundPerTick = 8;
        public double RetryPendingInterval = 0.25;
        public double IncomingSnapshotLifetime = 15.0;
    }
}
