using System;
using HarmonyLib;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// 海虾号的机械爪捡东西走的是自己的路：
    ///   pickupAble.Initialize(); new InventoryItem(...); exo.storageContainer.container.UnsafeAdd(item);
    /// —— 不经过 Inventory.Pickup → 我们挂在 Inventory.Pickup 上的 ITEM_PICK 发不出去。
    /// 这里按 OnPickupAsync 里同样的成功条件，在 OnPickup 的 prefix 里补发一次。
    /// </summary>
    [HarmonyPatch(typeof(ExosuitClawArm), "OnPickup")]
    public static class ExosuitClawPickupPatch
    {
        static void Prefix(ExosuitClawArm __instance)
        {
            try
            {
                Exosuit exo = __instance.GetComponentInParent<Exosuit>();
                if (exo == null || exo.storageContainer == null || exo.storageContainer.container == null) return;
                GameObject target = exo.GetActiveTarget();
                if (target == null) return;
                Pickupable p = target.GetComponent<Pickupable>();
                if (p != null && p.isPickupable && exo.storageContainer.container.HasRoomFor(p))
                {
                    Plugin.NotifyLocalItemPicked(p);
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-ITEM 海虾号拾取钩子失败: " + e.Message);
            }
        }
    }
}
