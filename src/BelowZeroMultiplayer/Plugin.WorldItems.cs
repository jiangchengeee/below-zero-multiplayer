using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using BelowZeroMultiplayer.WorldState;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    public partial class Plugin
    {
        internal static void NotifyLocalBreakableBroken(BreakableResource resource)
        {
            Plugin inst = _instance;
            if (inst == null || resource == null || !inst.IsPersistentWorldSession)
                return;
            string sourceUid = UidOf(resource.transform);
            if (!string.IsNullOrEmpty(sourceUid))
            {
                inst._worldLeaseReplication.QueueMutation("worlditem:" + sourceUid, release =>
                {
                    inst._net.Send("ENTITY_REMOVE", "worlditem", sourceUid);
                    release();
                });
            }
            Vector3 position = resource.transform.position;
            HashSet<string> known = CaptureNearbyPickupUids(position, 14f);
            UWE.CoroutineHost.StartCoroutine(
                inst.PublishBreakableLootLater(position, known));
        }

        private IEnumerator PublishBreakableLootLater(
            Vector3 center, HashSet<string> known)
        {
            float[] delays = { 0.25f, 0.75f, 1.5f, 3f };
            float elapsed = 0f;
            for (int pass = 0; pass < delays.Length; pass++)
            {
                yield return new WaitForSeconds(delays[pass] - elapsed);
                elapsed = delays[pass];
                if (!IsPersistentWorldSession || _worldLeaseReplication == null)
                    yield break;
                PublishNearbyLootOnce(center, known);
            }
        }

        private void PublishNearbyLootOnce(
            Vector3 center, HashSet<string> known)
        {
            Pickupable[] all = Resources.FindObjectsOfTypeAll<Pickupable>();
            for (int i = 0; i < all.Length; i++)
            {
                Pickupable pickup = all[i];
                if (pickup == null || !pickup.gameObject.scene.IsValid()
                    || !pickup.gameObject.activeInHierarchy
                    || (pickup.transform.position - center).sqrMagnitude > 14f * 14f
                    || PlayerOwnsPickupable(pickup)) continue;
                string uid = UnityContainerWorld.ItemUid(pickup);
                if (string.IsNullOrEmpty(uid) || !known.Add(uid)) continue;
                string tech = ((int)pickup.GetTechType()).ToString(
                    CultureInfo.InvariantCulture);
                Vector3 p = pickup.transform.position;
                Quaternion q = pickup.transform.rotation;
                string px = p.x.ToString("R", CultureInfo.InvariantCulture);
                string py = p.y.ToString("R", CultureInfo.InvariantCulture);
                string pz = p.z.ToString("R", CultureInfo.InvariantCulture);
                string qx = q.x.ToString("R", CultureInfo.InvariantCulture);
                string qy = q.y.ToString("R", CultureInfo.InvariantCulture);
                string qz = q.z.ToString("R", CultureInfo.InvariantCulture);
                string qw = q.w.ToString("R", CultureInfo.InvariantCulture);
                _worldLeaseReplication.QueueMutation("worlditem:" + uid, release =>
                {
                    _net.Send("ENTITY_FIELDS", "worlditem", uid,
                        "tech", tech, "kind", "resource",
                        "x", px, "y", py, "z", pz,
                        "qx", qx, "qy", qy, "qz", qz, "qw", qw);
                    release();
                });
            }
        }

        private static HashSet<string> CaptureNearbyPickupUids(
            Vector3 center, float radius)
        {
            HashSet<string> known = new HashSet<string>(StringComparer.Ordinal);
            Pickupable[] all = Resources.FindObjectsOfTypeAll<Pickupable>();
            float radiusSquared = radius * radius;
            for (int i = 0; i < all.Length; i++)
            {
                Pickupable pickup = all[i];
                if (pickup == null || !pickup.gameObject.scene.IsValid()
                    || (pickup.transform.position - center).sqrMagnitude
                        > radiusSquared) continue;
                string uid = UnityContainerWorld.ItemUid(pickup);
                if (!string.IsNullOrEmpty(uid)) known.Add(uid);
            }
            return known;
        }

        private static bool PlayerOwnsPickupable(Pickupable pickup)
        {
            Inventory inventory = Inventory.main;
            if (inventory == null || pickup == null) return false;
            if (inventory.container != null && inventory.container.Contains(pickup))
                return true;
            if (inventory.equipment != null)
            {
                Dictionary<string, InventoryItem>.Enumerator slots =
                    inventory.equipment.GetEquipment();
                while (slots.MoveNext())
                    if (slots.Current.Value != null
                        && slots.Current.Value.item == pickup) return true;
            }
            return false;
        }
    }
}
