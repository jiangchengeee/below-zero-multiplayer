using HarmonyLib;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    // The bay also owns an occupant reference, buttons, mass and alignment.
    // Setting only Dockable.bay leaves the bay moving an already released suit.
    internal static class VehicleDocking
    {
        private static readonly System.Reflection.FieldInfo BayField =
            AccessTools.Field(typeof(Dockable), "bay");
        private static readonly System.Reflection.FieldInfo OccupantField =
            AccessTools.Field(typeof(SeaTruckDockingBay), "dockedObject");
        private static readonly System.Reflection.MethodInfo DockSuit =
            AccessTools.Method(typeof(SeaTruckDockingBay), "Dock");

        internal static IDockingBay FindBay(string uid)
        {
            if (string.IsNullOrEmpty(uid)) return null;
            UniqueIdentifier id;
            if (!UniqueIdentifier.TryGetIdentifier(uid, out id) || id == null)
                return null;
            MonoBehaviour[] behaviours =
                id.GetComponentsInParent<MonoBehaviour>(true);
            for (int i = 0; i < behaviours.Length; i++)
            {
                IDockingBay bay = behaviours[i] as IDockingBay;
                if (bay != null) return bay;
            }
            behaviours = id.GetComponentsInChildren<MonoBehaviour>(true);
            for (int i = 0; i < behaviours.Length; i++)
            {
                IDockingBay bay = behaviours[i] as IDockingBay;
                if (bay != null) return bay;
            }
            return null;
        }

        internal static Dockable FindOwned(UniqueIdentifier ui)
        {
            if (ui == null) return null;
            Dockable dock = ui.GetComponent<Dockable>();
            if (dock == null) dock = ui.GetComponentInChildren<Dockable>(true);
            if (dock == null)
            {
                Dockable parent = ui.GetComponentInParent<Dockable>();
                UniqueIdentifier owner = parent != null
                    ? parent.GetComponentInParent<UniqueIdentifier>() : null;
                if (owner != null && owner.Id == ui.Id) dock = parent;
            }
            return dock;
        }

        internal static IDockingBay Bay(Dockable dock) =>
            dock == null ? null : BayField.GetValue(dock) as IDockingBay;

        internal static Dockable Occupant(SeaTruckDockingBay bay) =>
            bay == null ? null : OccupantField.GetValue(bay) as Dockable;

        internal static bool Attach(Dockable dock, IDockingBay bay, int type)
        {
            if (bay == null) return false;
            if (bay is SeaTruckDockingBay truck)
            {
                Dockable occupant = Occupant(truck);
                if (occupant != null && occupant != dock) return false;
                DockSuit.Invoke(truck, new object[] { dock });
            }
            else dock.SetDocked(bay, (Vehicle.DockType)type);
            return dock.isDocked;
        }

        internal static void Release(Dockable dock)
        {
            if (Bay(dock) is SeaTruckDockingBay truck && Occupant(truck) == dock)
                ((IDockingBay)truck).EjectDocked();
            else dock.SetDocked(null, (Vehicle.DockType)0);
            dock.CancelInvoke("Redock");
            dock.docked = false;
            VehicleLocalPhysicsGate.NotifyIntentionalUndock(dock);
        }
    }
}
