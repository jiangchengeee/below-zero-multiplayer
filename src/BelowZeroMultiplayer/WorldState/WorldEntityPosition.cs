using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>Exact Unity world position for one spatially indexed entity.</summary>
    internal sealed class WorldEntityPosition
    {
        public string Kind;
        public string Uid;
        public Vector3 Position;
        public bool ActiveInHierarchy;
        // Inactive EnergyMixins are still included in shared slot snapshots.
        public bool ReportAsLoaded => ActiveInHierarchy || Kind == "energy";
        // Diagnostic-only fields for spatial calibration.
        public string RootName;
        public string SceneName;
    }
}
