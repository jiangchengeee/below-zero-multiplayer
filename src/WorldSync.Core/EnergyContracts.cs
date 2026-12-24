using System.Collections.Generic;

namespace BelowZeroMultiplayer.WorldSync.Core
{
    /// <summary>Desired state of one EnergyMixin battery slot.</summary>
    public sealed class SyncEnergySlot
    {
        public string OwnerUid { get; }
        public int ComponentIndex { get; }
        public string BatteryUid { get; }
        public int TechType { get; }
        public double Charge { get; }

        public SyncEnergySlot(string ownerUid, int componentIndex,
            string batteryUid, int techType, double charge)
        {
            OwnerUid = ownerUid ?? "";
            ComponentIndex = componentIndex;
            BatteryUid = batteryUid ?? "";
            TechType = techType;
            Charge = charge;
        }

        public bool HasBattery { get { return BatteryUid.Length > 0; } }

        public string Key
        {
            get { return OwnerUid + "|" + ComponentIndex; }
        }
    }

    public interface IEnergyWorld
    {
        List<SyncEnergySlot> CaptureLoadedSlots();
        bool IsSlotLoaded(string ownerUid, int componentIndex);
        void ApplyDesiredSlot(string ownerUid, int componentIndex,
            SyncEnergySlot desired, long version);
    }
}
