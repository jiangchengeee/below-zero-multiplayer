using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>Exact Unity world position for one spatially indexed entity.</summary>
    internal sealed class WorldEntityPosition
    {
        public string Kind;
        public string Uid;
        public Vector3 Position;
        // Diagnostic-only fields for spatial calibration. Protocol reports use
        // Kind/Uid/Position and deliberately ignore these.
        public bool ActiveInHierarchy;
        public string RootName;
        public string SceneName;
    }
}
