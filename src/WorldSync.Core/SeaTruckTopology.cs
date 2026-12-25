using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace BelowZeroMultiplayer.WorldSync.Core
{
    public sealed class SeaTruckTopologyNode
    {
        public string Uid = "";
        public string Class = "";
        public string Front = "-";
        public string Rear = "-";
        public string Group = "";

        public SeaTruckTopologyNode Clone()
        {
            return new SeaTruckTopologyNode
            {
                Uid = Uid, Class = Class, Front = Front, Rear = Rear, Group = Group,
            };
        }
    }

    public sealed class SeaTruckTopologyState
    {
        public readonly Dictionary<string, SeaTruckTopologyNode> Nodes =
            new Dictionary<string, SeaTruckTopologyNode>(StringComparer.Ordinal);

        public SeaTruckTopologyState Clone()
        {
            SeaTruckTopologyState copy = new SeaTruckTopologyState();
            foreach (KeyValuePair<string, SeaTruckTopologyNode> pair in Nodes)
                copy.Nodes[pair.Key] = pair.Value.Clone();
            return copy;
        }
    }

    public sealed class SeaTruckTopologyDelta
    {
        public readonly List<string> DeleteGroups = new List<string>();
        public readonly List<SeaTruckTopologyNode> Upserts =
            new List<SeaTruckTopologyNode>();

        public bool IsEmpty
        {
            get { return DeleteGroups.Count == 0 && Upserts.Count == 0; }
        }
    }

    /// <summary>
    /// Shared C# boundary for the SeaTruck topology protocol. Go and C# both
    /// validate and canonicalize the same graph; Unity code only maps game
    /// components into nodes and applies already-validated links.
    /// </summary>
    public static class SeaTruckTopology
    {
        public const int MaxEncodedBytes = 32 * 1024;
        public const int MaxSegments = 128;
        private const string Version = "2";

        private static readonly HashSet<string> Classes =
            new HashSet<string>(StringComparer.Ordinal)
            {
                "main", "aquarium", "fabricator", "sleeper", "storage",
                "dockingbay", "teleport", "planter", "module",
            };

        public static bool TryDecodeSnapshot(
            string encoded, out SeaTruckTopologyState state, out string error)
        {
            state = null;
            byte[] raw;
            if (!TryDecode(encoded, out raw, out error)) return false;
            string[] lines = Encoding.UTF8.GetString(raw).Split('\n');
            if (lines.Length == 0 || lines[0] != Version)
            {
                error = "unsupported topology version";
                return false;
            }
            List<SeaTruckTopologyNode> nodes = new List<SeaTruckTopologyNode>();
            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].Length == 0) continue;
                SeaTruckTopologyNode node;
                if (!TryParseNode(lines[i].Split('\t'), out node, out error))
                {
                    error = "line " + (i + 1).ToString(
                        CultureInfo.InvariantCulture) + ": " + error;
                    return false;
                }
                nodes.Add(node);
            }
            return TryCanonicalize(nodes, true, out state, out error);
        }

        public static bool TryDecodeDelta(
            string encoded, out SeaTruckTopologyDelta delta, out string error)
        {
            delta = new SeaTruckTopologyDelta();
            byte[] raw;
            if (!TryDecode(encoded, out raw, out error)) return false;
            string[] lines = Encoding.UTF8.GetString(raw).Split('\n');
            if (lines.Length == 0 || lines[0] != Version)
            {
                error = "unsupported topology version";
                return false;
            }
            HashSet<string> deletes = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].Length == 0) continue;
                string[] parts = lines[i].Split('\t');
                if (parts.Length == 2 && parts[0] == "D"
                    && IsValidGroup(parts[1]) && deletes.Add(parts[1]))
                {
                    delta.DeleteGroups.Add(parts[1]);
                    continue;
                }
                SeaTruckTopologyNode node;
                if (parts.Length != 6 || parts[0] != "S"
                    || !TryParseNode(parts, out node, out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "invalid topology delta record";
                    return false;
                }
                delta.Upserts.Add(node);
            }
            if (delta.Upserts.Count > 0)
            {
                SeaTruckTopologyState ignored;
                if (!TryCanonicalize(delta.Upserts, true, out ignored, out error))
                    return false;
            }
            delta.DeleteGroups.Sort(StringComparer.Ordinal);
            return true;
        }

        public static string EncodeSnapshot(
            SeaTruckTopologyState state, out string error)
        {
            if (state == null)
            {
                error = "missing topology state";
                return "";
            }
            SeaTruckTopologyState canonical;
            if (!TryCanonicalize(state.Nodes.Values, false, out canonical, out error))
                return "";
            List<SeaTruckTopologyNode> ordered =
                new List<SeaTruckTopologyNode>(canonical.Nodes.Values);
            ordered.Sort(CompareNodes);
            StringBuilder text = new StringBuilder(Version).Append('\n');
            for (int i = 0; i < ordered.Count; i++)
                AppendNode(text, ordered[i]);
            string encoded;
            if (!TryEncode(Encoding.UTF8.GetBytes(text.ToString()), out encoded, out error))
                return "";
            return encoded;
        }

        public static string EncodeDelta(
            SeaTruckTopologyDelta delta, out string error)
        {
            if (delta == null || delta.IsEmpty)
            {
                error = "cannot encode empty topology delta";
                return "";
            }
            StringBuilder text = new StringBuilder(Version).Append('\n');
            List<string> deletes = new List<string>(delta.DeleteGroups);
            deletes.Sort(StringComparer.Ordinal);
            for (int i = 0; i < deletes.Count; i++)
            {
                if (!IsValidGroup(deletes[i]))
                {
                    error = "invalid topology delete group";
                    return "";
                }
                text.Append("D\t").Append(deletes[i]).Append('\n');
            }
            List<SeaTruckTopologyNode> ordered =
                new List<SeaTruckTopologyNode>(delta.Upserts);
            ordered.Sort(CompareNodes);
            for (int i = 0; i < ordered.Count; i++)
                AppendNode(text, ordered[i]);
            if (!TryEncode(Encoding.UTF8.GetBytes(text.ToString()), out string encoded, out error))
                return "";
            // Decode once more so an invalid upsert graph can never be sent.
            SeaTruckTopologyDelta verified;
            if (!TryDecodeDelta(encoded, out verified, out error)) return "";
            return encoded;
        }

        public static bool TryApply(
            SeaTruckTopologyState current, SeaTruckTopologyDelta delta,
            out SeaTruckTopologyState next, out string error)
        {
            next = null;
            if (current == null || delta == null)
            {
                error = "missing topology state";
                return false;
            }
            Dictionary<string, SeaTruckTopologyNode> nodes =
                new Dictionary<string, SeaTruckTopologyNode>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, SeaTruckTopologyNode> pair in current.Nodes)
                nodes[pair.Key] = pair.Value.Clone();
            HashSet<string> delete = new HashSet<string>(
                delta.DeleteGroups, StringComparer.Ordinal);
            List<string> remove = new List<string>();
            foreach (KeyValuePair<string, SeaTruckTopologyNode> pair in nodes)
                if (delete.Contains(pair.Value.Group)) remove.Add(pair.Key);
            for (int i = 0; i < remove.Count; i++) nodes.Remove(remove[i]);

            HashSet<string> upsertGroups = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < delta.Upserts.Count; i++)
                upsertGroups.Add(delta.Upserts[i].Group);
            remove.Clear();
            foreach (KeyValuePair<string, SeaTruckTopologyNode> pair in nodes)
                if (upsertGroups.Contains(pair.Value.Group)) remove.Add(pair.Key);
            for (int i = 0; i < remove.Count; i++) nodes.Remove(remove[i]);
            for (int i = 0; i < delta.Upserts.Count; i++)
            {
                SeaTruckTopologyNode node = delta.Upserts[i].Clone();
                if (nodes.ContainsKey(node.Uid))
                {
                    error = "UID belongs to another topology group";
                    return false;
                }
                nodes[node.Uid] = node;
            }
            return TryCanonicalize(nodes.Values, false, out next, out error);
        }

        public static bool TryBuildDelta(
            SeaTruckTopologyState authoritative,
            SeaTruckTopologyState previousLocal,
            SeaTruckTopologyState local,
            out SeaTruckTopologyDelta delta, out string error)
        {
            delta = new SeaTruckTopologyDelta();
            error = "";
            if (authoritative == null || previousLocal == null || local == null)
            {
                error = "missing topology delta input";
                return false;
            }
            Dictionary<string, SeaTruckTopologyState> localGroups;
            Dictionary<string, SeaTruckTopologyState> previousGroups;
            Dictionary<string, SeaTruckTopologyState> authoritativeGroups;
            if (!Group(local, out localGroups, out error)
                || !Group(previousLocal, out previousGroups, out error)
                || !Group(authoritative, out authoritativeGroups, out error))
                return false;

            foreach (KeyValuePair<string, SeaTruckTopologyState> pair in localGroups)
            {
                SeaTruckTopologyState old;
                if (!authoritativeGroups.TryGetValue(pair.Key, out old)
                    || !GroupEquals(old, pair.Value))
                {
                    foreach (SeaTruckTopologyNode node in pair.Value.Nodes.Values)
                        delta.Upserts.Add(node.Clone());
                }
            }

            HashSet<string> localUids = new HashSet<string>(
                local.Nodes.Keys, StringComparer.Ordinal);
            HashSet<string> deletes = new HashSet<string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, SeaTruckTopologyState> pair in previousGroups)
            {
                if (localGroups.ContainsKey(pair.Key)) continue;
                bool stillPartiallyLoaded = false;
                foreach (string uid in pair.Value.Nodes.Keys)
                    if (localUids.Contains(uid)) { stillPartiallyLoaded = true; break; }
                if (stillPartiallyLoaded && deletes.Add(pair.Key))
                    delta.DeleteGroups.Add(pair.Key);
            }
            delta.DeleteGroups.Sort(StringComparer.Ordinal);
            return true;
        }

        public static bool TryCanonicalizeNodes(
            IEnumerable<SeaTruckTopologyNode> nodes,
            out SeaTruckTopologyState state, out string error)
        {
            return TryCanonicalize(nodes, false, out state, out error);
        }

        private static bool TryCanonicalize(
            IEnumerable<SeaTruckTopologyNode> input, bool requireGroup,
            out SeaTruckTopologyState state, out string error)
        {
            state = null;
            error = "";
            Dictionary<string, SeaTruckTopologyNode> nodes =
                new Dictionary<string, SeaTruckTopologyNode>(StringComparer.Ordinal);
            foreach (SeaTruckTopologyNode source in input)
            {
                SeaTruckTopologyNode node = source.Clone();
                node.Front = Normalize(node.Front);
                node.Rear = Normalize(node.Rear);
                if (!IsValidUid(node.Uid) || !Classes.Contains(node.Class)
                    || (requireGroup && !IsValidGroup(node.Group)))
                {
                    error = "invalid topology node identity";
                    return false;
                }
                if (nodes.ContainsKey(node.Uid))
                {
                    error = "duplicate topology segment " + node.Uid;
                    return false;
                }
                if (node.Front == node.Uid || node.Rear == node.Uid
                    || (node.Front != "-" && node.Rear != "-"
                        && node.Front == node.Rear))
                {
                    error = "invalid self or repeated topology link";
                    return false;
                }
                nodes[node.Uid] = node;
            }
            if (nodes.Count == 0)
            {
                state = new SeaTruckTopologyState();
                return true;
            }
            if (nodes.Count > MaxSegments)
            {
                error = "too many SeaTruck segments";
                return false;
            }
            Dictionary<string, List<string>> adjacency =
                new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (SeaTruckTopologyNode node in nodes.Values)
            {
                if (node.Front != "-")
                {
                    SeaTruckTopologyNode parent;
                    if (!nodes.TryGetValue(node.Front, out parent)
                        || parent.Rear != node.Uid)
                    {
                        error = "non-reciprocal front topology link";
                        return false;
                    }
                    AddNeighbor(adjacency, node.Uid, node.Front);
                    AddNeighbor(adjacency, node.Front, node.Uid);
                }
                if (node.Rear != "-")
                {
                    SeaTruckTopologyNode child;
                    if (!nodes.TryGetValue(node.Rear, out child)
                        || child.Front != node.Uid)
                    {
                        error = "non-reciprocal rear topology link";
                        return false;
                    }
                }
            }

            HashSet<string> visited = new HashSet<string>(StringComparer.Ordinal);
            foreach (string start in nodes.Keys)
            {
                if (visited.Contains(start)) continue;
                List<string> component = new List<string>();
                Queue<string> queue = new Queue<string>();
                queue.Enqueue(start);
                visited.Add(start);
                while (queue.Count > 0)
                {
                    string current = queue.Dequeue();
                    component.Add(current);
                    List<string> neighbors;
                    if (!adjacency.TryGetValue(current, out neighbors)) continue;
                    for (int i = 0; i < neighbors.Count; i++)
                        if (visited.Add(neighbors[i])) queue.Enqueue(neighbors[i]);
                }
                int edges = 0;
                int mains = 0;
                string main = "";
                string minimum = component[0];
                for (int i = 0; i < component.Count; i++)
                {
                    SeaTruckTopologyNode node = nodes[component[i]];
                    if (node.Front != "-") edges++;
                    if (node.Class == "main") { main = node.Uid; mains++; }
                    if (string.CompareOrdinal(node.Uid, minimum) < 0)
                        minimum = node.Uid;
                }
                if (edges != component.Count - 1)
                {
                    error = "SeaTruck topology contains a cycle";
                    return false;
                }
                if (mains > 1)
                {
                    error = "SeaTruck chain contains multiple main cabs";
                    return false;
                }
                if (main.Length > 0 && nodes[main].Front != "-")
                {
                    error = "SeaTruck main cab is not the chain head";
                    return false;
                }
                string group = main.Length > 0 ? "main:" + main : "mod:" + minimum;
                for (int i = 0; i < component.Count; i++)
                {
                    SeaTruckTopologyNode node = nodes[component[i]];
                    if (requireGroup && node.Group != group)
                    {
                        error = "segment group does not match canonical component";
                        return false;
                    }
                    node.Group = group;
                }
            }
            state = new SeaTruckTopologyState();
            foreach (KeyValuePair<string, SeaTruckTopologyNode> pair in nodes)
                state.Nodes[pair.Key] = pair.Value;
            return true;
        }

        private static bool Group(
            SeaTruckTopologyState state,
            out Dictionary<string, SeaTruckTopologyState> groups, out string error)
        {
            groups = new Dictionary<string, SeaTruckTopologyState>(StringComparer.Ordinal);
            error = "";
            foreach (KeyValuePair<string, SeaTruckTopologyNode> pair in state.Nodes)
            {
                SeaTruckTopologyState group;
                if (!groups.TryGetValue(pair.Value.Group, out group))
                {
                    group = new SeaTruckTopologyState();
                    groups[pair.Value.Group] = group;
                }
                group.Nodes[pair.Key] = pair.Value.Clone();
            }
            return true;
        }

        private static bool GroupEquals(
            SeaTruckTopologyState left, SeaTruckTopologyState right)
        {
            if (left.Nodes.Count != right.Nodes.Count) return false;
            foreach (KeyValuePair<string, SeaTruckTopologyNode> pair in left.Nodes)
            {
                SeaTruckTopologyNode other;
                if (!right.Nodes.TryGetValue(pair.Key, out other)) return false;
                if (pair.Value.Class != other.Class
                    || pair.Value.Front != other.Front
                    || pair.Value.Rear != other.Rear
                    || pair.Value.Group != other.Group) return false;
            }
            return true;
        }

        private static bool TryParseNode(
            string[] parts, out SeaTruckTopologyNode node, out string error)
        {
            node = null;
            error = "";
            if (parts.Length != 6 || parts[0] != "S")
            {
                error = "invalid topology segment record";
                return false;
            }
            node = new SeaTruckTopologyNode
            {
                Uid = parts[1], Class = parts[2],
                Front = Normalize(parts[3]), Rear = Normalize(parts[4]),
                Group = parts[5],
            };
            if (!IsValidUid(node.Uid) || !Classes.Contains(node.Class)
                || !IsValidGroup(node.Group))
            {
                node = null;
                error = "invalid topology node identity";
                return false;
            }
            return true;
        }

        private static bool TryDecode(
            string encoded, out byte[] raw, out string error)
        {
            raw = null;
            error = "";
            if (string.IsNullOrEmpty(encoded) || encoded.Length > MaxEncodedBytes)
            {
                error = "invalid topology payload size";
                return false;
            }
            try
            {
                string padded = encoded.Replace('-', '+').Replace('_', '/');
                padded += new string('=', (4 - padded.Length % 4) % 4);
                raw = Convert.FromBase64String(padded);
            }
            catch (FormatException)
            {
                error = "invalid topology encoding";
                return false;
            }
            if (raw.Length == 0 || raw.Length > MaxEncodedBytes)
            {
                raw = null;
                error = "invalid topology payload size";
                return false;
            }
            return true;
        }

        private static bool TryEncode(
            byte[] raw, out string encoded, out string error)
        {
            encoded = "";
            error = "";
            if (raw.Length == 0 || raw.Length > MaxEncodedBytes)
            {
                error = "invalid topology payload size";
                return false;
            }
            encoded = Convert.ToBase64String(raw).TrimEnd('=')
                .Replace('+', '-').Replace('/', '_');
            if (encoded.Length > MaxEncodedBytes)
            {
                encoded = "";
                error = "encoded topology payload is too large";
                return false;
            }
            return true;
        }

        private static void AppendNode(StringBuilder text, SeaTruckTopologyNode node)
        {
            text.Append("S\t").Append(node.Uid).Append('\t')
                .Append(node.Class).Append('\t')
                .Append(Normalize(node.Front)).Append('\t')
                .Append(Normalize(node.Rear)).Append('\t')
                .Append(node.Group).Append('\n');
        }

        private static void AddNeighbor(
            Dictionary<string, List<string>> adjacency, string from, string to)
        {
            List<string> list;
            if (!adjacency.TryGetValue(from, out list))
            {
                list = new List<string>();
                adjacency[from] = list;
            }
            list.Add(to);
        }

        private static int CompareNodes(
            SeaTruckTopologyNode left, SeaTruckTopologyNode right)
        {
            int group = string.CompareOrdinal(left.Group, right.Group);
            return group != 0 ? group : string.CompareOrdinal(left.Uid, right.Uid);
        }

        private static string Normalize(string value)
        {
            return string.IsNullOrEmpty(value) ? "-" : value;
        }

        private static bool IsValidUid(string value)
        {
            return !string.IsNullOrEmpty(value) && value.Length <= 128
                && value.IndexOfAny(new[] { '\t', '\r', '\n', '\0' }) < 0;
        }

        private static bool IsValidGroup(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            int split = value.IndexOf(':');
            if (split <= 0) return false;
            string prefix = value.Substring(0, split);
            return (prefix == "main" || prefix == "mod")
                && IsValidUid(value.Substring(split + 1));
        }
    }
}
