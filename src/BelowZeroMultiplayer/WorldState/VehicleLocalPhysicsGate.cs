using System.Reflection;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Nitrox-style observer boundary for vehicles. Unoccupied vehicles and
    /// remote-driven docked vehicles must not run their own buoyancy/gravity
    /// physics. A genuinely undocked, unoccupied vehicle keeps native
    /// gravity so a detached Prawn Suit still falls to the seabed.
    /// </summary>
    internal sealed class VehicleLocalPhysicsGate
    {
        private sealed class FrozenForces
        {
            public WorldForces Forces;
            public bool OriginalEnabled;
        }

        private sealed class DockState
        {
            public bool Initialized;
            public bool SawAttached;
            public bool IntentionalReleased;
            public bool WaitingForRedock;
            public float Since;
            public float InitialHoldUntil;
        }

        private readonly Plugin _plugin;
        private readonly Dictionary<int, FrozenForces> _forces =
            new Dictionary<int, FrozenForces>();
        private readonly Dictionary<int, bool> _bodyFrozen =
            new Dictionary<int, bool>();
        private readonly Dictionary<int, DockState> _dockStates =
            new Dictionary<int, DockState>();
        private static readonly HashSet<int> _intentionalUndocks =
            new HashSet<int>();
        private readonly HashSet<int> _seen = new HashSet<int>();
        private readonly HashSet<int> _seenBodies = new HashSet<int>();
        private readonly HashSet<int> _seenDocks = new HashSet<int>();
        private float _timer;
        private float _refreshAt;
        private SeaTruckSegment[] _trucks;
        private Hoverbike[] _bikes;
        private Exosuit[] _suits;
        private static bool _added;

        [HarmonyLib.HarmonyPatch]
        private static class VehicleLoaded
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return HarmonyLib.AccessTools.Method(typeof(SeaTruckSegment), "Start");
                yield return HarmonyLib.AccessTools.Method(typeof(Exosuit), "OnEnable");
                yield return HarmonyLib.AccessTools.Method(typeof(Hoverbike), "Start");
            }
            private static void Postfix() { _added = true; }
        }

        public VehicleLocalPhysicsGate(Plugin plugin)
        {
            _plugin = plugin;
        }

        internal static void NotifyIntentionalUndock(Dockable dock)
        {
            if (dock != null) _intentionalUndocks.Add(dock.GetInstanceID());
        }

        public void ResetSession()
        {
            RestoreAll();
            _trucks = null;
            _suits = null;
            _bikes = null;
            _intentionalUndocks.Clear();
            _seen.Clear();
            _seenBodies.Clear();
            _seenDocks.Clear();
            _timer = 0f;
        }

        public void Update()
        {
            if (!_plugin.IsPersistentWorldSession)
            {
                RestoreAll();
                return;
            }
            if (!_plugin.IsWorldRestoreReady)
                return;
            _timer += Time.unscaledDeltaTime;
            if (_timer < 0.05f) return;
            _timer = 0f;
            _seen.Clear();
            _seenBodies.Clear();

            // Cache discovery only. Ownership, child bodies, attachment and
            // gravity are still checked on each physics gate tick.
            if (_trucks == null || _added || Time.unscaledTime >= _refreshAt)
            {
                _trucks = UnityEngine.Object.FindObjectsOfType<SeaTruckSegment>();
                _suits = UnityEngine.Object.FindObjectsOfType<Exosuit>();
                _bikes = UnityEngine.Object.FindObjectsOfType<Hoverbike>();
                _refreshAt = Time.unscaledTime + 0.5f;
                _added = false;
            }
            SeaTruckSegment[] trucks = _trucks;
            for (int i = 0; i < trucks.Length; i++)
            {
                SeaTruckSegment segment = trucks[i];
                if (segment == null || !segment.gameObject.activeInHierarchy) continue;
                if (_plugin.Vehicles.NativeLaunch(Plugin.UidOf(segment.transform))) continue;
                if (segment.isFrontConnected && !segment.IsDocking())
                    UnitySeaTruckTopology.AlignModule(segment);
                SeaTruckSegment main = MainCab(segment);
                string mainUid = main != null
                    ? Plugin.UidOf(main.transform) : "";
                bool localDriver = !string.IsNullOrEmpty(mainUid)
                    && _plugin.CanPublishVehicleEntity(mainUid);
                bool remoteDriven = !string.IsNullOrEmpty(mainUid)
                    && _plugin.IsVehicleRemotelyDriven(mainUid);
                Dockable dock = FindDockable(segment);
                bool docked = EffectiveDocked(dock);
                if (docked) EnsureNativeAttachment(
                    dock, segment.transform);
                Apply(segment.transform, localDriver, remoteDriven,
                    docked, false);
            }

            Exosuit[] suits = _suits;
            for (int i = 0; i < suits.Length; i++)
            {
                Exosuit suit = suits[i];
                if (suit == null || !suit.gameObject.activeInHierarchy) continue;
                string uid = Plugin.UidOf(suit.transform);
                Dockable dock = FindDockable(suit);
                bool docked = EffectiveDocked(dock);
                if (docked) EnsureNativeAttachment(
                    dock, suit.transform);
                Apply(suit.transform,
                    _plugin.CanPublishVehicleEntity(uid),
                    _plugin.IsVehicleRemotelyDriven(uid),
                    docked, true);
            }

            Hoverbike[] bikes = _bikes;
            for (int i = 0; i < bikes.Length; i++)
            {
                Hoverbike bike = bikes[i];
                if (bike == null || !bike.gameObject.activeInHierarchy) continue;
                string uid = Plugin.UidOf(bike.transform);
                Dockable dock = FindDockable(bike);
                bool docked = EffectiveDocked(dock);
                if (docked) EnsureNativeAttachment(
                    dock, bike.transform);
                Apply(bike.transform,
                    _plugin.CanPublishVehicleEntity(uid),
                    _plugin.IsVehicleRemotelyDriven(uid),
                    docked, true);
            }

            List<int> stale = null;
            foreach (KeyValuePair<int, FrozenForces> pair in _forces)
            {
                if (_seen.Contains(pair.Key)) continue;
                if (stale == null) stale = new List<int>();
                stale.Add(pair.Key);
            }
            if (stale != null)
            {
                for (int i = 0; i < stale.Count; i++)
                {
                    FrozenForces frozen;
                    if (_forces.TryGetValue(stale[i], out frozen))
                        Restore(frozen);
                    _forces.Remove(stale[i]);
                }
            }
            List<int> staleBodies = null;
            foreach (int id in _bodyFrozen.Keys)
                if (!_seenBodies.Contains(id))
                {
                    if (staleBodies == null) staleBodies = new List<int>();
                    staleBodies.Add(id);
                }
            if (staleBodies != null)
                for (int i = 0; i < staleBodies.Count; i++)
                    _bodyFrozen.Remove(staleBodies[i]);
            List<int> staleDocks = null;
            foreach (int id in _dockStates.Keys)
                if (!_seenDocks.Contains(id))
                {
                    if (staleDocks == null) staleDocks = new List<int>();
                    staleDocks.Add(id);
                }
            if (staleDocks != null)
                for (int i = 0; i < staleDocks.Count; i++)
                    _dockStates.Remove(staleDocks[i]);
        }

        private bool EffectiveDocked(Dockable dock)
        {
            if (dock == null) return false;
            int id = dock.GetInstanceID();
            _seenDocks.Add(id);
            DockState state;
            if (!_dockStates.TryGetValue(id, out state))
            {
                state = new DockState
                {
                    Since = Time.unscaledTime,
                };
                _dockStates[id] = state;
            }
            if (dock.isDocked)
            {
                state.Initialized = true;
                state.SawAttached = true;
                state.IntentionalReleased = false;
                state.WaitingForRedock = false;
                state.InitialHoldUntil = 0f;
                return true;
            }
            if (!state.Initialized)
            {
                state.Initialized = true;
                state.InitialHoldUntil = Time.unscaledTime + 2f;
                // The save's serialized Dockable.docked flag is true while
                // Unity has not yet executed its repeated native Redock().
                if (dock.docked)
                {
                    state.SawAttached = true;
                    state.WaitingForRedock = true;
                    state.Since = Time.unscaledTime;
                    return true;
                }
            }
            if (Time.unscaledTime < state.InitialHoldUntil)
                return true;
            if (_intentionalUndocks.Remove(id))
                state.IntentionalReleased = true;
            if (state.WaitingForRedock)
            {
                // Bound a failed native redock so a genuinely loose vehicle
                // can still regain gravity instead of freezing forever.
                if (Time.unscaledTime - state.Since < 5f) return true;
                state.WaitingForRedock = false;
            }
            // A native docking reference can disappear briefly during load,
            // streaming or correction. Once attached, only the game's real
            // OnUndockingComplete (or an explicit test undock) may release it.
            if (state.SawAttached && !state.IntentionalReleased)
                return true;
            return false;
        }

        private static Dockable FindDockable(Component component)
        {
            if (component == null) return null;
            Dockable dock = component.GetComponent<Dockable>();
            if (dock == null)
                dock = component.GetComponentInParent<Dockable>();
            if (dock == null)
                dock = component.GetComponentInChildren<Dockable>(true);
            return dock;
        }

        private static void EnsureNativeAttachment(
            Dockable dock, Transform vehicle)
        {
            if (dock == null || vehicle == null)
                return;
            SeaTruckDockingBay bay =
                VehicleDocking.Bay(dock) as SeaTruckDockingBay;
            if (bay == null || bay.dockingPosition == null) return;
            if (vehicle.parent != bay.dockingPosition)
                vehicle.SetParent(bay.dockingPosition, false);
            vehicle.localPosition = Vector3.zero;
            vehicle.localRotation = Quaternion.identity;
        }

        private void Apply(Transform root, bool localDriver,
            bool remoteDriven, bool docked, bool gravityWhenIdle)
        {
            if (root == null) return;
            bool freeze = !localDriver
                && (remoteDriven || docked || !gravityWhenIdle);
            WorldForces[] allForces =
                root.GetComponentsInChildren<WorldForces>(true);
            for (int i = 0; i < allForces.Length; i++)
            {
                WorldForces forces = allForces[i];
                if (forces == null) continue;
                int id = forces.GetInstanceID();
                FrozenForces frozen;
                if (freeze)
                {
                    _seen.Add(id);
                    if (!_forces.TryGetValue(id, out frozen))
                    {
                        frozen = new FrozenForces
                        {
                            Forces = forces,
                            OriginalEnabled = forces.enabled,
                        };
                        _forces[id] = frozen;
                    }
                    forces.enabled = false;
                }
                else if (_forces.TryGetValue(id, out frozen))
                {
                    Restore(frozen);
                    _forces.Remove(id);
                }
            }

            Rigidbody[] bodies =
                root.GetComponentsInChildren<Rigidbody>(true);
            for (int i = 0; i < bodies.Length; i++)
            {
                Rigidbody body = bodies[i];
                if (body == null || body.isKinematic) continue;
                int bodyId = body.GetInstanceID();
                _seenBodies.Add(bodyId);
                bool wasFrozen;
                bool initialized = _bodyFrozen.TryGetValue(
                    bodyId, out wasFrozen);
                _bodyFrozen[bodyId] = freeze;
                // Clear inherited velocity once when loading/freezing or when
                // a driver releases. After that, a detached vehicle is
                // allowed to accelerate normally under gravity.
                if (freeze || !initialized || wasFrozen)
                {
                    body.velocity = Vector3.zero;
                    body.angularVelocity = Vector3.zero;
                }
            }
        }

        private static SeaTruckSegment MainCab(SeaTruckSegment start)
        {
            if (start == null) return null;
            HashSet<SeaTruckSegment> visited =
                new HashSet<SeaTruckSegment>();
            Queue<SeaTruckSegment> queue = new Queue<SeaTruckSegment>();
            queue.Enqueue(start);
            visited.Add(start);
            while (queue.Count > 0)
            {
                SeaTruckSegment current = queue.Dequeue();
                if (current == null) continue;
                if (current.isMainCab) return current;
                SeaTruckConnection[] links =
                {
                    current.frontConnection,
                    current.rearConnection,
                };
                for (int i = 0; i < links.Length; i++)
                {
                    SeaTruckConnection link = links[i];
                    SeaTruckConnection other =
                        link != null ? link.GetConnection() : null;
                    SeaTruckSegment peer =
                        other != null ? other.truckSegment : null;
                    if (peer != null && visited.Add(peer))
                        queue.Enqueue(peer);
                }
            }
            return null;
        }

        private void RestoreAll()
        {
            foreach (FrozenForces frozen in _forces.Values)
                Restore(frozen);
            _forces.Clear();
            _bodyFrozen.Clear();
            _dockStates.Clear();
        }

        private static void Restore(FrozenForces frozen)
        {
            if (frozen == null || frozen.Forces == null) return;
            frozen.Forces.enabled = frozen.OriginalEnabled;
        }
    }
}
