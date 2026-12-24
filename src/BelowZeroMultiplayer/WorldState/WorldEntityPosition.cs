using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>Exact Unity world position for one spatially indexed entity.</summary>
    internal sealed class WorldEntityPosition
    {
        public string Kind;
        public string Uid;
        public Vector3 Position;
    }
}
