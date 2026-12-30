using System;
using System.Collections.Generic;
using System.Reflection;
using BelowZeroMultiplayer.WorldState;
using HarmonyLib;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    public partial class Plugin
    {
        // Older clients skip ANIM values without an equals sign. These are transient
        // visual hints only, never a request to use a machine or change items.
        private const string MachinePrefix = "#fx1:";
        private const int OpenPanel = 1, Working = 2;
        private sealed class MachineView
        {
            internal Component Target;
            internal int Local;
            internal bool PanelVisible;
            internal List<DoorPanel> Doors;
            internal float Swing;
            internal double Refresh;
            internal readonly Dictionary<int, (int flags, double until)> Peers =
                new Dictionary<int, (int, double)>();
        }

        // These stock meshes have hinge origins and no Animator. Rotate only
        // the visual leaf around the cabinet's up axis, never the collider.
        private sealed class DoorPanel
        {
            internal Transform Leaf;
            internal Quaternion Closed, Open;
        }

        private static List<DoorPanel> CabinetDoors(StorageContainer storage)
        {
            var doors = new List<DoorPanel>();
            foreach (Transform leaf in storage.GetComponentsInChildren<Transform>(true))
            {
                float angle;
                switch (leaf.name)
                {
                    case "submarine_locker_02_door": angle = 64; break;
                    case "marg_props_fridge_door": angle = 62; break;
                    case "submarine_Storage_locker_big_01_door_L": angle = -68; break;
                    case "submarine_Storage_locker_big_01_door_R": angle = 68; break;
                    default: continue;
                }
                if (leaf.parent == null || leaf.GetComponentInChildren<Collider>(true) != null) continue;
                Vector3 axis = leaf.parent.InverseTransformDirection(storage.transform.up);
                doors.Add(new DoorPanel {
                    Leaf = leaf, Closed = leaf.localRotation,
                    Open = Quaternion.AngleAxis(angle, axis) * leaf.localRotation
                });
            }
            return doors;
        }

        private static void SwingDoors(MachineView view, bool reset)
        {
            if (view.Doors == null) return;
            float goal = !reset && view.PanelVisible ? 1f : 0f;
            if (view.Swing == goal) return;
            view.Swing = reset ? 0f : Mathf.MoveTowards(view.Swing, goal, Time.unscaledDeltaTime / 0.38f);
            float progress = Mathf.SmoothStep(0f, 1f, view.Swing);
            foreach (var panel in view.Doors)
                if (panel.Leaf != null)
                    panel.Leaf.localRotation = Quaternion.Slerp(panel.Closed, panel.Open, progress);
        }

        private readonly Dictionary<string, MachineView> _machineViews = new Dictionary<string, MachineView>();
        private readonly List<string> _finishedViews = new List<string>();
        private readonly List<int> _expiredViews = new List<int>();
        private double _nextMachineTick;
        private static readonly FieldInfo ChargerOpenHash = AccessTools.Field(typeof(Charger), "animParamOpen");
        private static readonly FieldInfo ChargerOpened = AccessTools.Field(typeof(Charger), "opened");
        private static readonly FieldInfo PanelOpened = AccessTools.Field(typeof(GhostCrafter), "_opened");
        private static readonly FieldInfo CraftWorking = AccessTools.Field(typeof(Crafter), "_state");

        private static string MachineKey(Component target)
        {
            string kind = target is Fabricator ? "f" : target is Workbench ? "w" : target is PrecursorPartFabricator ? "p" : target is StorageContainer ? "s" : "c";
            // A module's embedded printer may be spawned by a prefab placeholder
            // with a different local child ID on every client.
            if (target is Fabricator)
            {
                var cabin = target.GetComponentInParent<SeaTruckSegment>();
                if (cabin != null)
                {
                    string vehicle = UidOf(cabin.transform);
                    if (!string.IsNullOrEmpty(vehicle)) return "ftruck:" + vehicle;
                }
            }
            string key = UnityDurableEntityWorld.BaseComponentKey(target, "fx", kind);
            if (key.Length == 0) key = UidOf(target.transform);
            return string.IsNullOrEmpty(key) ? null : kind + key;
        }

        private static int NativeFlags(Component target)
        {
            if (target is StorageContainer storage) return storage.GetOpen() ? OpenPanel : 0;
            if (target is Charger) return (bool)ChargerOpened.GetValue(target) ? OpenPanel : 0;
            return ((bool)PanelOpened.GetValue(target) ? OpenPanel : 0)
                | ((bool)CraftWorking.GetValue(target) ? Working : 0);
        }

        private static void RenderMachine(MachineView view)
        {
            Component target = view.Target;
            if (target == null || !target.gameObject.activeInHierarchy) return;
            int flags = NativeFlags(target);
            foreach (var peer in view.Peers.Values) flags |= peer.flags;
            bool working = (flags & Working) != 0;
            bool open = flags != 0;
            if (target is StorageContainer storage)
            {
                if (storage.animator != null && !string.IsNullOrEmpty(storage.animatorParam))
                    storage.animator.SetBool(storage.animatorParam, open);
                if (storage.animator == null && view.Doors == null)
                    view.Doors = CabinetDoors(storage);
                bool changed = view.PanelVisible != open;
                view.PanelVisible = open;
                if (changed && storage.openedVFX != null && !storage.GetOpen())
                {
                    if (open) storage.openedVFX.Play();
                    else storage.openedVFX.Stop();
                }
            }
            else if (target is Charger charger && charger.animator != null)
            {
                RenderCharger(charger, open);
            }
            else if (target is Fabricator fab && fab.animator != null)
            {
                fab.animator.SetBool(AnimatorHashID.open_fabricator, open);
                fab.animator.SetBool(AnimatorHashID.fabricating, working);
            }
            else if (target is Workbench bench && bench.animator != null)
            {
                bench.animator.SetBool(AnimatorHashID.open_workbench, open);
                bench.animator.SetBool(AnimatorHashID.working, working);
                if (bench.workingLight != null) bench.workingLight.SetActive(working);
                if (bench.fxLaserBeam != null)
                    foreach (var beam in bench.fxLaserBeam)
                        if (beam != null) beam.SetActive(working);
            }
        }

        // Models come from the already replicated Equipment. No shadow inventory.
        private static readonly FieldInfo ChargerEquipment = AccessTools.Field(typeof(Charger), "equipment");
        private static void RenderCharger(Charger charger, bool open)
        {
            var equipment = ChargerEquipment.GetValue(charger) as Equipment;
            if (equipment == null || charger.slotDefinitions == null) return;
            foreach (var slot in charger.slotDefinitions)
            {
                var item = equipment.GetItemInSlot(slot.id)?.item;
                bool present = item != null;
                bool ion = present && Charger.ionTechTypes.Contains(item.GetTechType());
                if (slot.battery != null) slot.battery.SetActive(present && !ion);
                if (slot.batteryIon != null) slot.batteryIon.SetActive(ion);
                open |= present;
            }
            charger.animator.SetBool((int)ChargerOpenHash.GetValue(charger), open);
            if (charger.ui != null) charger.ui.SetActive(open);
        }

        [HarmonyPatch]
        private static class ChargerSlotEvents
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(Charger), "OnEquip");
                yield return AccessTools.Method(typeof(Charger), "OnUnequip");
                yield return AccessTools.Method(typeof(Charger), "UpdateVisuals", Type.EmptyTypes);
            }

            private static void Postfix(Charger __instance)
            {
                if (_instance == null || !_instance.Announced || __instance.animator == null) return;
                string key = MachineKey(__instance);
                if (key != null && _instance._machineViews.TryGetValue(key, out var view))
                    RenderMachine(view);
                else RenderCharger(__instance, false);
            }
        }

        private void PublishMachine(Component target, bool endCharger = false)
        {
            if (!Announced || _net == null || target == null) return;
            string key = MachineKey(target);
            if (key == null || key.Length > 240) return;
            int flags = endCharger ? 0 : NativeFlags(target);
            if (!_machineViews.TryGetValue(key, out var view) || view.Target != target)
            {
                if (flags == 0) return;
                _machineViews[key] = view = new MachineView { Target = target };
            }
            if (view.Local != flags)
            {
                if ((flags & OpenPanel) != 0 && (view.Local & OpenPanel) == 0) Signal(Gesture.Reach);
                view.Local = flags;
                SendMachine(key, view);
            }
            if (view.Peers.Count != 0 || target is StorageContainer) RenderMachine(view);
        }

        private void SendMachine(string key, MachineView view)
        {
            _net.SendReliable("ANIM", MachinePrefix + view.Local + key);
            view.Refresh = Clock.Elapsed.TotalSeconds + 2;
        }

        private static Component FindMachine(string key)
        {
            Type type = key[0] == 'f' ? typeof(Fabricator) : key[0] == 'w' ? typeof(Workbench)
                : key[0] == 'p' ? typeof(PrecursorPartFabricator) : key[0] == 's' ? typeof(StorageContainer) : typeof(Charger);
            string uid = key.Substring(1);
            if (key.StartsWith("ftruck:", StringComparison.Ordinal)) uid = uid.Substring(6);
            if (!uid.StartsWith("fx:", StringComparison.Ordinal))
            {
                if (!UniqueIdentifier.TryGetIdentifier(uid, out var item) || item == null) return null;
                Component device = item.GetComponentInChildren(type);
                return device != null && MachineKey(device) == key ? device : null;
            }
            int split = uid.LastIndexOf(':');
            if (split <= 5) return null;
            Base root = UnityBaseWorld.FindBase(uid.Substring(5, split - 5));
            if (root == null) return null;
            foreach (Component machine in root.GetComponentsInChildren(type))
                if (MachineKey(machine) == key) return machine;
            return null;
        }

        private void ReceiveMachine(int sender, string payload)
        {
            if (!Announced || sender < 1 || payload.Length < 3 || payload.Length > 241) return;
            int flags = payload[0] - '0';
            string key = payload.Substring(1);
            if (flags < 0 || flags > 3 || "fwcs".IndexOf(key[0]) < 0 || ((key[0] == 'c' || key[0] == 's') && flags > 1)) return;
            if (!_machineViews.TryGetValue(key, out var view) || view.Target == null)
            {
                if (flags == 0 || _machineViews.Count >= 64) return;
                Component target = FindMachine(key);
                if (target == null) return;
                _machineViews[key] = view = new MachineView { Target = target };
            }
            if (flags == 0) view.Peers.Remove(sender);
            else view.Peers[sender] = (flags, Clock.Elapsed.TotalSeconds + 6);
            RenderMachine(view);
        }

        private void TickMachineViews()
        {
            if (_machineViews.Count == 0) return;
            double now = Clock.Elapsed.TotalSeconds;
            bool active = Announced && _net != null && _ui != null && _ui.InRoom;
            foreach (var view in _machineViews.Values)
                SwingDoors(view, !active || view.Target == null || !view.Target.gameObject.activeInHierarchy);
            if (active && now < _nextMachineTick) return;
            _nextMachineTick = now + 0.25;
            _finishedViews.Clear();
            foreach (var pair in _machineViews)
            {
                var view = pair.Value;
                if (!active || view.Target == null || !view.Target.gameObject.activeInHierarchy)
                {
                    view.Peers.Clear();
                    RenderMachine(view);
                    _finishedViews.Add(pair.Key);
                    continue;
                }
                _expiredViews.Clear();
                foreach (var peer in view.Peers)
                    if (peer.Value.until <= now) _expiredViews.Add(peer.Key);
                foreach (int id in _expiredViews) view.Peers.Remove(id);
                if (_expiredViews.Count > 0) RenderMachine(view);
                if (view.Local != 0 && now >= view.Refresh) SendMachine(pair.Key, view);
                if (view.Local == 0 && view.Peers.Count == 0 && view.Swing == 0f) _finishedViews.Add(pair.Key);
            }
            foreach (string key in _finishedViews) _machineViews.Remove(key);
        }

        [HarmonyPatch]
        private static class MachineVisualEvents
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (var type in new[] { typeof(Fabricator), typeof(Workbench) })
                {
                    yield return AccessTools.Method(type, "OnOpenedChanged");
                    yield return AccessTools.Method(type, "OnStateChanged");
                }
                yield return AccessTools.PropertySetter(typeof(StorageContainer), "open");
                yield return AccessTools.Method(typeof(Charger), "OnOpen");
                yield return AccessTools.Method(typeof(Charger), "OpenPDA");
                yield return AccessTools.Method(typeof(Charger), "OnCloseCallback");
            }
            private static void Postfix(Component __instance, MethodBase __originalMethod)
            {
                if (_instance == null) return;
                try { _instance.PublishMachine(__instance, __originalMethod.Name == "OnCloseCallback"); }
                catch (Exception e) { Log.LogWarning("Machine animation skipped: " + e.Message); }
            }
        }
    }
}
