using System.Collections.Generic;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    internal sealed class DurableEntityObservation
    {
        public string Kind;
        public string Uid;
        public Dictionary<string, string> Fields =
            new Dictionary<string, string>(System.StringComparer.Ordinal);
        public Vector3 Position;
        public bool Active;
        public bool Present = true;

        public string Key { get { return Kind + "|" + Uid; } }

        public DurableEntityObservation Clone()
        {
            DurableEntityObservation result = new DurableEntityObservation
            {
                Kind = Kind,
                Uid = Uid,
                Position = Position,
                Active = Active,
                Present = Present,
                Fields = new Dictionary<string, string>(
                    System.StringComparer.Ordinal),
            };
            foreach (KeyValuePair<string, string> pair in Fields)
                result.Fields[pair.Key] = pair.Value;
            return result;
        }
    }
}
