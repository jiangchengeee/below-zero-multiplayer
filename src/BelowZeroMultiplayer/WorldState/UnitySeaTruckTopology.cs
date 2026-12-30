using System;
using System.Collections.Generic;
using BelowZeroMultiplayer.WorldSync.Core;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Unity capture/apply boundary for SeaTruck chains. It never edits raw
    /// connection fields: topology changes go through the game's
    /// SeaTruckConnection.SetConnectedTo/Disconnect lifecycle so parenting,
    /// Rigidbody, power relay, exit and piloting state stay coherent.
    /// </summary>
    internal sealed class UnitySeaTruckTopology
    {
        public bool IsApplying { get; private set; }
#if BZM_E2E
        public bool FailNextApplyForTest { get; set; }
        public int RollbackSuccessCount { get; private set; }
#endif

        public bool Capture(
            out SeaTruckTopologyState state, out bool hasAny, out string error)
        {
            state = new SeaTruckTopologyState();
            hasAny = false;
            error = "";
            SeaTruckSegment[] segments = UnityEngine.Object.FindObjectsOfType<SeaTruckSegment>();
            Dictionary<string, SeaTruckSegment> byUid =
                new Dictionary<string, SeaTruckSegment>(StringComparer.Ordinal);
            List<SeaTruckTopologyNode> nodes = new List<SeaTruckTopologyNode>();
            for (int i = 0; i < segments.Length; i++)
            {
                SeaTruckSegment segment = segments[i];
                if (segment == null || !segment.gameObject.scene.IsValid()
                    || !segment.gameObject.activeInHierarchy) continue;
                UniqueIdentifier id = segment.GetComponent<UniqueIdentifier>();
                if (id == null || string.IsNullOrEmpty(id.Id))
                {
                    error = "SeaTruck segment has no stable UID";
                    return false;
                }
                if (byUid.ContainsKey(id.Id))
                {
                    error = "duplicate loaded SeaTruck UID " + id.Id;
                    return false;
                }
                byUid[id.Id] = segment;
            }

            foreach (KeyValuePair<string, SeaTruckSegment> pair in byUid)
            {
                SeaTruckSegment segment = pair.Value;
                SeaTruckSegment front;
                if (!Reciprocal(segment.frontConnection, true, out front, out error))
                    return false;
                SeaTruckSegment rear;
                if (!Reciprocal(segment.rearConnection, false, out rear, out error))
                    return false;
                nodes.Add(new SeaTruckTopologyNode
                {
                    Uid = pair.Key,
                    Class = SegmentClass(segment),
                    Front = front != null ? UidOf(front) : "-",
                    Rear = rear != null ? UidOf(rear) : "-",
                });
            }
            if (nodes.Count == 0)
            {
                hasAny = false;
                return true;
            }
            if (!SeaTruckTopology.TryCanonicalizeNodes(nodes, out state, out error))
                return false;
            hasAny = state.Nodes.Count > 0;
            return true;
        }

        public bool Apply(
            SeaTruckTopologyState desired,
            out bool anyGroupApplied, out string error)
        {
            anyGroupApplied = false;
            error = "";
            if (desired == null || desired.Nodes.Count == 0) return true;

            SeaTruckTopologyState before;
            bool hasBefore;
            if (!Capture(out before, out hasBefore, out error)) return false;
            if (!hasBefore) before = new SeaTruckTopologyState();
            Dictionary<string, SeaTruckSegment> local = LoadedSegments(out error);
            if (error.Length > 0) return false;

            List<string> groups = DesiredLoadedGroups(desired, local);
            if (groups.Count == 0) return true;
            HashSet<string> affectedBefore = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> desiredUids = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < groups.Count; i++)
            {
                HashSet<string> groupUids = GroupUids(desired, groups[i]);
                foreach (string uid in groupUids) desiredUids.Add(uid);
            }
            foreach (KeyValuePair<string, SeaTruckTopologyNode> pair in before.Nodes)
                if (desiredUids.Contains(pair.Key)) affectedBefore.Add(pair.Value.Group);

            IsApplying = true;
            try
            {
                for (int i = 0; i < groups.Count; i++)
                {
                    SeaTruckTopologyState group = GroupState(desired, groups[i]);
                    ApplyGroup(group, local, out error);
                    if (error.Length > 0) throw new InvalidOperationException(error);
                }
                anyGroupApplied = true;
                return true;
            }
            catch (Exception exception)
            {
                error = exception.Message;
                Plugin.Log.LogWarning("BZM-SEATRUCK 拓扑应用失败，执行回滚: " + error);
                try
                {
                    SeaTruckTopologyState rollback = new SeaTruckTopologyState();
                    foreach (KeyValuePair<string, SeaTruckTopologyNode> pair in before.Nodes)
                        if (affectedBefore.Contains(pair.Value.Group))
                            rollback.Nodes[pair.Key] = pair.Value.Clone();
                    if (rollback.Nodes.Count > 0)
                    {
                        ApplyGroupsInternal(rollback, local);
#if BZM_E2E
                        RollbackSuccessCount++;
#endif
                    }
                }
                catch (Exception rollbackError)
                {
                    Plugin.Log.LogError("BZM-SEATRUCK 回滚失败: " + rollbackError.Message);
                }
                return false;
            }
            finally
            {
                IsApplying = false;
            }
        }

        private void ApplyGroupsInternal(
            SeaTruckTopologyState state, Dictionary<string, SeaTruckSegment> local)
        {
            List<string> groups = DesiredLoadedGroups(state, local);
            for (int i = 0; i < groups.Count; i++)
            {
                string ignored;
                ApplyGroup(GroupState(state, groups[i]), local, out ignored);
            }
        }

        private void ApplyGroup(
            SeaTruckTopologyState desired,
            Dictionary<string, SeaTruckSegment> local,
            out string error)
        {
            error = "";
            foreach (string uid in desired.Nodes.Keys)
            {
                if (!local.ContainsKey(uid))
                {
                    error = "topology target segment is not loaded: " + uid;
                    return;
                }
            }
            foreach (KeyValuePair<string, SeaTruckSegment> pair in local)
            {
                if (!desired.Nodes.ContainsKey(pair.Key)) continue;
                SeaTruckSegment segment = pair.Value;
                DisconnectPair(segment.frontConnection);
                DisconnectPair(segment.rearConnection);
            }
#if BZM_E2E
            if (FailNextApplyForTest)
            {
                FailNextApplyForTest = false;
                error = "BZM E2E injected topology apply failure";
                return;
            }
#endif
            foreach (SeaTruckTopologyNode node in desired.Nodes.Values)
            {
                if (node.Front == "-") continue;
                SeaTruckSegment child;
                local.TryGetValue(node.Uid, out child);
                if (child != null)
                {
                    child.SetPlayer(null);
                    child.PropagatePlayer();
                }
            }

            SeaTruckTopologyNode head = null;
            foreach (SeaTruckTopologyNode node in desired.Nodes.Values)
                if (node.Front == "-") { head = node; break; }
            if (head == null)
            {
                error = "topology group has no head";
                return;
            }
            SeaTruckTopologyNode current = head;
            while (current.Rear != "-")
            {
                SeaTruckTopologyNode childNode;
                if (!desired.Nodes.TryGetValue(current.Rear, out childNode))
                {
                    error = "topology rear child missing";
                    return;
                }
                SeaTruckSegment parentSegment;
                SeaTruckSegment childSegment;
                if (!local.TryGetValue(current.Uid, out parentSegment)
                    || !local.TryGetValue(childNode.Uid, out childSegment))
                {
                    error = "topology endpoint segment missing";
                    return;
                }
                SeaTruckConnection parentRear = parentSegment.rearConnection;
                SeaTruckConnection childFront = childSegment.frontConnection;
                if (parentRear == null || childFront == null)
                {
                    error = "SeaTruck segment lacks connection component";
                    return;
                }
                childFront.SetConnectedTo(parentRear);
                if (childFront.GetConnection() != parentRear
                    || parentRear.GetConnection() != childFront)
                {
                    error = "SeaTruck connection did not become reciprocal";
                    return;
                }
                AlignModule(childSegment);
                current = childNode;
            }
        }

        // A reciprocal pair defines a rigid transform. Use the same two
        // socket origins and orientation as SeaTruckSegment.Update. There is
        // no independent pose for a linked module, even after the pilot exits.
        internal static void AlignModule(SeaTruckSegment module)
        {
            var front = module.frontConnection;
            if (front == null) return;
            var rear = front.GetConnection();
            if (rear == null || rear.GetConnection() != front || rear.truckSegment == null
                || rear.truckSegment.rearConnection != rear || front.connectionPoint == null
                || rear.connectionPoint == null) return;
            var child = module.transform;
            var parent = rear.truckSegment.transform;
            if (child.parent != parent)
            {
                if (parent.IsChildOf(child)) return;
                child.SetParent(parent, true);
            }
            var orientation = rear.transform.rotation;
            if (Quaternion.Angle(child.rotation, orientation) > 0.02f)
                child.rotation = orientation;
            Vector3 offset = rear.connectionPoint.position - front.connectionPoint.position;
            if (offset.sqrMagnitude > 0.000001f) child.position += offset;
        }

        private static void DisconnectPair(SeaTruckConnection connection)
        {
            if (connection == null) return;
            SeaTruckConnection other = connection.GetConnection();
            if (other == null) return;
            connection.Disconnect();
            if (other.GetConnection() != null) other.Disconnect();
        }

        private static bool Reciprocal(
            SeaTruckConnection connection, bool front,
            out SeaTruckSegment opposite, out string error)
        {
            opposite = null;
            error = "";
            if (connection == null) return true;
            SeaTruckConnection other = connection.GetConnection();
            if (other == null) return true;
            opposite = other.truckSegment;
            if (opposite == null)
            {
                error = "SeaTruck connection peer has no segment";
                return false;
            }
            SeaTruckConnection back = front
                ? opposite.rearConnection : opposite.frontConnection;
            if (back == null || back.GetConnection() != connection)
            {
                // Below Zero's detach flow clears one side first. A
                // non-reciprocal link is therefore treated as disconnected
                // for capture; apply still verifies both sides after connect.
                opposite = null;
                return true;
            }
            return true;
        }

        private static Dictionary<string, SeaTruckSegment> LoadedSegments(
            out string error)
        {
            error = "";
            Dictionary<string, SeaTruckSegment> result =
                new Dictionary<string, SeaTruckSegment>(StringComparer.Ordinal);
            SeaTruckSegment[] segments = UnityEngine.Object.FindObjectsOfType<SeaTruckSegment>();
            for (int i = 0; i < segments.Length; i++)
            {
                SeaTruckSegment segment = segments[i];
                if (segment == null || !segment.gameObject.scene.IsValid()
                    || !segment.gameObject.activeInHierarchy) continue;
                UniqueIdentifier id = segment.GetComponent<UniqueIdentifier>();
                if (id == null || string.IsNullOrEmpty(id.Id))
                {
                    error = "SeaTruck segment has no stable UID";
                    return result;
                }
                result[id.Id] = segment;
            }
            return result;
        }

        private static List<string> DesiredLoadedGroups(
            SeaTruckTopologyState desired,
            Dictionary<string, SeaTruckSegment> local)
        {
            Dictionary<string, List<string>> byGroup =
                new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (SeaTruckTopologyNode node in desired.Nodes.Values)
            {
                List<string> nodes;
                if (!byGroup.TryGetValue(node.Group, out nodes))
                {
                    nodes = new List<string>();
                    byGroup[node.Group] = nodes;
                }
                nodes.Add(node.Uid);
            }
            List<string> groups = new List<string>();
            foreach (KeyValuePair<string, List<string>> pair in byGroup)
            {
                bool complete = true;
                for (int i = 0; i < pair.Value.Count; i++)
                    if (!local.ContainsKey(pair.Value[i])) { complete = false; break; }
                if (complete) groups.Add(pair.Key);
            }
            groups.Sort(StringComparer.Ordinal);
            return groups;
        }

        private static HashSet<string> GroupUids(
            SeaTruckTopologyState state, string group)
        {
            HashSet<string> result = new HashSet<string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, SeaTruckTopologyNode> pair in state.Nodes)
                if (pair.Value.Group == group) result.Add(pair.Key);
            return result;
        }

        private static SeaTruckTopologyState GroupState(
            SeaTruckTopologyState state, string group)
        {
            SeaTruckTopologyState result = new SeaTruckTopologyState();
            foreach (KeyValuePair<string, SeaTruckTopologyNode> pair in state.Nodes)
                if (pair.Value.Group == group)
                    result.Nodes[pair.Key] = pair.Value.Clone();
            return result;
        }

        private static string SegmentClass(SeaTruckSegment segment)
        {
            if (segment.isMainCab) return "main";
            if (segment.GetComponent<SeaTruckAquarium>() != null) return "aquarium";
            if (segment.GetComponent<SeaTruckDockingBay>() != null) return "dockingbay";
            Component[] components = segment.GetComponentsInChildren<Component>(true);
            for (int i = 0; i < components.Length; i++)
            {
                Component component = components[i];
                if (component == null) continue;
                switch (component.GetType().Name)
                {
                    case "SeaTruckFabricator":
                    case "SeaTruckFabricatorModule":
                        return "fabricator";
                    case "SeaTruckSleeperModule":
                        return "sleeper";
                    case "SeaTruckStorageModule":
                        return "storage";
                    case "SeaTruckTeleportationModule":
                    case "SeaTruckTeleporter":
                        return "teleport";
                    case "SeaTruckPlanterModule":
                        return "planter";
                }
            }
            return "module";
        }

        private static string UidOf(SeaTruckSegment segment)
        {
            UniqueIdentifier id = segment.GetComponent<UniqueIdentifier>();
            return id != null ? id.Id : "";
        }
    }
}
