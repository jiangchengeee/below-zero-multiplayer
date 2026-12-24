using System;
using HarmonyLib;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    /// <summary>本地玩家真正把东西捡进背包（Inventory.Pickup 返回 true）→ 通知对面这个 uid 没了。</summary>
    [HarmonyPatch(typeof(Inventory), "Pickup", new Type[] { typeof(Pickupable), typeof(bool) })]
    public static class InventoryPickupPatch
    {
        static void Postfix(Pickupable pickupable, bool __result)
        {
            if (__result) Plugin.NotifyLocalItemPicked(pickupable);
        }
    }

    /// <summary>本地玩家把东西丢到地上（Drop 的 3 参数重载）→ 把 uid/位姿发给对面。</summary>
    [HarmonyPatch(typeof(Pickupable), "Drop", new Type[] { typeof(Vector3), typeof(Vector3), typeof(bool) })]
    public static class PickupableDropPatch
    {
        static void Postfix(Pickupable __instance)
        {
            Plugin.NotifyLocalItemDropped(__instance);
        }
    }

    /// <summary>PlaceTool 的“放置”（挂画之类）也走 Drop —— 它会单独做摆放，不当作掉落广播。</summary>
    [HarmonyPatch(typeof(PlaceTool), "Place")]
    public static class PlaceToolPlacePatch
    {
        static void Prefix() { Plugin.InPlaceTool = true; }
        static void Postfix() { Plugin.InPlaceTool = false; }
    }
}
