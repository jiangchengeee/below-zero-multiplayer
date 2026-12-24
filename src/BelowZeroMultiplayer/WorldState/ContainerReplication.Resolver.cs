using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Locates persistent game containers by their UniqueIdentifier. Game code
    /// exposes containers through fields or properties on several unrelated
    /// component types, so this part centralizes that reflection and caches the
    /// small set of relevant members per component type.
    /// </summary>
    internal sealed partial class ContainerReplication
    {
        private readonly Dictionary<Type, List<ReflectedValue>> _reflectedValues =
            new Dictionary<Type, List<ReflectedValue>>();

        private List<ContainerTarget> FindLoadedSharedContainers()
        {
            Dictionary<string, ContainerTarget> byUid =
                new Dictionary<string, ContainerTarget>(StringComparer.Ordinal);
            UniqueIdentifier[] identifiers =
                Resources.FindObjectsOfTypeAll<UniqueIdentifier>();

            for (int i = 0; i < identifiers.Length; i++)
            {
                UniqueIdentifier ui = identifiers[i];
                if (ui == null || ui.gameObject == null || !ui.gameObject.scene.IsValid()
                    || string.IsNullOrEmpty(ui.Id) || byUid.ContainsKey(ui.Id)) continue;

                List<ContainerTarget> targets = ResolveOnIdentifier(ui, ui.Id);
                for (int k = 0; k < targets.Count; k++)
                {
                    if (targets[k].IsShared) byUid[targets[k].Uid] = targets[k];
                }
            }

            List<ContainerTarget> result = new List<ContainerTarget>(byUid.Values);
            result.Sort(delegate(ContainerTarget a, ContainerTarget b)
            {
                return string.CompareOrdinal(a.Uid, b.Uid);
            });
            return result;
        }

        private ContainerTarget ResolveContainer(string uid)
        {
            if (string.IsNullOrEmpty(uid)) return null;
            UniqueIdentifier ui;
            if (!UniqueIdentifier.TryGetIdentifier(uid, out ui) || ui == null) return null;
            List<ContainerTarget> targets = ResolveOnIdentifier(ui, uid);
            for (int i = 0; i < targets.Count; i++)
            {
                if (targets[i].IsShared) return targets[i];
            }
            return null;
        }

        private List<ContainerTarget> ResolveOnIdentifier(UniqueIdentifier ui, string expectedUid)
        {
            List<ContainerTarget> result = new List<ContainerTarget>();
            HashSet<object> seen = new HashSet<object>();
            MonoBehaviour[] behaviours = ui.GetComponentsInParent<MonoBehaviour>(true);

            for (int i = 0; i < behaviours.Length; i++)
            {
                MonoBehaviour behaviour = behaviours[i];
                if (behaviour == null) continue;
                List<ReflectedValue> members = ReflectedMembers(behaviour.GetType());
                for (int k = 0; k < members.Count; k++)
                {
                    object value;
                    try { value = members[k].Read(behaviour); }
                    catch { continue; }

                    ContainerTarget target = AsContainerTarget(value);
                    if (target == null || target.Uid != expectedUid || !seen.Add(value)) continue;
                    result.Add(target);
                }
            }
            return result;
        }

        private List<ReflectedValue> ReflectedMembers(Type type)
        {
            List<ReflectedValue> result;
            if (_reflectedValues.TryGetValue(type, out result)) return result;
            result = new List<ReflectedValue>();

            BindingFlags flags = BindingFlags.Instance | BindingFlags.Public
                | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            Type current = type;
            while (current != null && current != typeof(object) && current != typeof(MonoBehaviour))
            {
                FieldInfo[] fields = current.GetFields(flags);
                for (int i = 0; i < fields.Length; i++)
                {
                    if (IsContainerValueType(fields[i].FieldType))
                        result.Add(new ReflectedValue(fields[i]));
                }
                PropertyInfo[] properties = current.GetProperties(flags);
                for (int i = 0; i < properties.Length; i++)
                {
                    if (properties[i].CanRead && properties[i].GetIndexParameters().Length == 0
                        && IsContainerValueType(properties[i].PropertyType))
                        result.Add(new ReflectedValue(properties[i]));
                }
                current = current.BaseType;
            }
            _reflectedValues[type] = result;
            return result;
        }

        private static bool IsContainerValueType(Type type)
        {
            return type == typeof(ItemsContainer) || type == typeof(Equipment);
        }

        private static ContainerTarget AsContainerTarget(object value)
        {
            ItemsContainer items = value as ItemsContainer;
            if (items != null && items.tr != null)
                return new ContainerTarget(ContainerUid(items), items, null);

            Equipment equipment = value as Equipment;
            if (equipment != null && equipment.owner != null)
                return new ContainerTarget(ContainerUid(equipment), null, equipment);
            return null;
        }

        private static string ContainerUid(ItemsContainer container)
        {
            return container != null ? Plugin.UidOf(container.tr) : "";
        }

        private static string ContainerUid(Equipment equipment)
        {
            return equipment != null ? Plugin.UidOf(equipment.tr) : "";
        }

        private static string ItemUid(Pickupable pickupable)
        {
            if (pickupable == null) return "";
            UniqueIdentifier ui = pickupable.GetComponent<UniqueIdentifier>();
            if (ui == null) ui = pickupable.GetComponentInChildren<UniqueIdentifier>(true);
            return ui != null ? ui.Id : "";
        }

        private static bool IsShared(ItemsContainer container)
        {
            return container != null && container.tr != null
                && container.tr.GetComponentInParent<Player>() == null;
        }

        private static bool IsShared(Equipment equipment)
        {
            return equipment != null && equipment.owner != null
                && equipment.owner.GetComponentInParent<Player>() == null;
        }

        private sealed class ContainerTarget
        {
            public readonly string Uid;
            public readonly ItemsContainer Items;
            public readonly Equipment Equipment;

            public ContainerTarget(string uid, ItemsContainer items, Equipment equipment)
            {
                Uid = uid;
                Items = items;
                Equipment = equipment;
            }

            public bool IsShared
            {
                get
                {
                    return Items != null
                        ? ContainerReplication.IsShared(Items)
                        : ContainerReplication.IsShared(Equipment);
                }
            }
        }

        private sealed class ReflectedValue
        {
            private readonly FieldInfo _field;
            private readonly PropertyInfo _property;

            public ReflectedValue(FieldInfo field) { _field = field; }
            public ReflectedValue(PropertyInfo property) { _property = property; }

            public object Read(object owner)
            {
                return _field != null ? _field.GetValue(owner) : _property.GetValue(owner, null);
            }
        }
    }
}
