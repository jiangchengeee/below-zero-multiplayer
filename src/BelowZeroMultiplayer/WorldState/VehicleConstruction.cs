using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    internal sealed class VehicleConstruction
    {
        private sealed class Construction
        {
            internal Transform Root;
            internal VFXConstructing Fx;
            internal TechType Tech;
            internal string Payload;
            internal double Retry, LaunchDeadline;
        }

        private readonly Dictionary<string, Construction> _building = new Dictionary<string, Construction>();
        private readonly HashSet<string> _creating = new HashSet<string>();
        private int _constructionEpoch;
        private readonly HashSet<string> _builtVehicles = new HashSet<string>();
        private readonly Plugin _plugin;
        private readonly WorldLeaseReplication _leases;

        internal VehicleConstruction(Plugin plugin, WorldLeaseReplication leases)
        {
            _plugin = plugin;
            _leases = leases;
        }

        internal void ResetSession()
        {
            _constructionEpoch++;
            _builtVehicles.Clear();
            _creating.Clear();
            _building.Clear();
        }

        private bool ConstructionReady => _plugin.IsPersistentWorldSession && _plugin.IsWorldRestoreReady
            && Player.main != null && !WaitScreen.IsWaiting;

        internal bool IsRegistered(string uid) => _builtVehicles.Contains(uid);
        internal static bool Supports(TechType type) =>
            type == TechType.Exosuit || type == TechType.Hoverbike ||
            (type >= TechType.SeaTruck && type <= TechType.SeaTruckTeleportationModule && (int)type != 2009);

        internal bool IsBuildingVehicle(string uid) => _building.ContainsKey(uid) || _creating.Contains(uid);

        internal bool NativeLaunch(string uid) =>
            _building.Count != 0 && !string.IsNullOrEmpty(uid) &&
            _building.TryGetValue(uid, out var item) && item.Payload == null;

        // Static child storage roots receive random IDs on prefab instantiation.
        // Only bind native fixtures on newly built vehicles, never their contents.
        private static void BindConstructionSlots(GameObject root, string uid)
        {
            var slots = root.GetComponentsInChildren<ChildObjectIdentifier>(true);
            foreach (var slot in slots)
            {
                if (slot.transform == root.transform || slot.GetComponentInParent<Pickupable>() != null) continue;
                string path = "";
                for (var t = slot.transform; t != root.transform; t = t.parent)
                    path = "-" + t.GetSiblingIndex().ToString(CultureInfo.InvariantCulture) + path;
                string key = uid + path;
                if (slot.Id != key) slot.Id = key;
            }
        }

        internal void Begin(GameObject root, TechType tech, string uid, VFXConstructing fx)
        {
            if (!_plugin.IsPersistentWorldSession || (root.GetComponent<SeaTruckSegment>() == null &&
                root.GetComponent<Exosuit>() == null && root.GetComponent<Hoverbike>() == null)) return;
            BindConstructionSlots(root, uid);
            _building[uid] = new Construction { Root = root.transform, Fx = fx, Tech = tech };
        }

        internal void Confirm(string uid, string[] fields, int first)
        {
            if (!_building.TryGetValue(uid, out var item)) return;
            for (int i = first; i + 1 < fields.Length; i += 2)
            {
                if (fields[i] != "build" || fields[i + 1] != item.Payload) continue;
                _building.Remove(uid);
                _builtVehicles.Add(uid);
                return;
            }
        }

        internal void Update()
        {
            if (_building.Count == 0 || !_plugin.IsWorldGameplayReady) return;
            double now = Plugin.Clock.Elapsed.TotalSeconds;
            foreach (var pair in _building)
            {
                string uid = pair.Key;
                var item = pair.Value;
                if (item.Root == null) { _building.Remove(uid); break; }
                if ((item.Fx != null && !item.Fx.isDone) || now < item.Retry) continue;
                // The bay assembles vehicles above the sea. Let the native splash
                // finish before freezing the unattended train and recording its pose.
                if (item.Payload == null && item.Tech >= TechType.SeaTruck && item.Root.position.y > 0)
                {
                    if (item.LaunchDeadline == 0) item.LaunchDeadline = now + 5;
                    if (now < item.LaunchDeadline) continue;
                }
                var p = item.Root.position;
                var q = item.Root.rotation;
                if (item.Payload == null)
                    item.Payload = FormattableString.Invariant($"{(int)item.Tech},{p.x:R},{p.y:R},{p.z:R},{q.x:R},{q.y:R},{q.z:R},{q.w:R}");
                item.Retry = now + 4;
                _leases.QueueMutation("vehicle:" + uid, release =>
                {
                    try
                    {
                        if (_building.TryGetValue(uid, out var current) && current == item)
                            _plugin.SendWorldState("ENTITY_FIELDS", "vehicle", uid, "build", item.Payload);
                    }
                    finally { release(); }
                });
                break;
            }
        }

        // Restore from the latest authoritative pose. Only use the birth transform
        // for modules or docked vehicles awaiting topology/dock application.
        internal void Restore(string uid, IDictionary<string, string> fields)
        {
            if (!fields.TryGetValue("build", out var raw)) return;
            _builtVehicles.Add(uid);
            if (!ConstructionReady || _creating.Contains(uid) ||
                (UniqueIdentifier.TryGetIdentifier(uid, out var existing) && existing != null)) return;
            var parts = raw.Split(',');
            if (parts.Length != 8 || !int.TryParse(parts[0], out int tech) || !Supports((TechType)tech)) return;
            string[] keys = { "x", "y", "z", "qx", "qy", "qz", "qw" };
            float[] v = new float[7];
            for (int i = 0; i < 7; i++)
                if (!float.TryParse(fields.TryGetValue(keys[i], out var value) ? value : parts[i + 1],
                    NumberStyles.Float, CultureInfo.InvariantCulture, out v[i])) return;
            _creating.Add(uid);
            _plugin.StartCoroutine(CreateReplica(_constructionEpoch, uid, (TechType)tech,
                new Vector3(v[0], v[1], v[2]), new Quaternion(v[3], v[4], v[5], v[6])));
        }

        private IEnumerator CreateReplica(int epoch, string uid, TechType tech, Vector3 pos, Quaternion rot)
        {
            GameObject root = null;
            try
            {
                var request = new TaskResult<GameObject>();
                yield return CraftData.InstantiateFromPrefabAsync(tech, request, false);
                root = request.Get();
                UniqueIdentifier existing;
                if (root == null || epoch != _constructionEpoch || !ConstructionReady ||
                    (UniqueIdentifier.TryGetIdentifier(uid, out existing) && existing != null)) yield break;
                var id = root.GetComponent<UniqueIdentifier>();
                if (id == null) yield break;
                root.transform.SetPositionAndRotation(pos, rot);
                id.Id = uid;
                BindConstructionSlots(root, uid);
                root.SetActive(true);
                LargeWorldEntity.Register(root);
                BindConstructionSlots(root, uid);
                Plugin.Log.LogInfo("BZM-VEHICLE created " + tech + " uid=" + uid);
                root = null;
            }
            finally
            {
                if (root != null) UnityEngine.Object.Destroy(root);
                if (epoch == _constructionEpoch) _creating.Remove(uid);
            }
        }
    }
}
