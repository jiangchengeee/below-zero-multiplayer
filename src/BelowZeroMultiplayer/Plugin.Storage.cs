using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    /// <summary>容器同步（照 Nitrox ItemContainers 的 reparent 思路）：
    /// 容器 NotifyAddItem / NotifyRemoveItem 时，发 <itemUid> <containerUid>。
    /// 接收端按 uid 找容器，UnsafeAdd / Remove，用 ApplyingContainer 防回环。
    /// 容器身份 = 容器 tr 上的 UniqueIdentifier.Id。</summary>
    public partial class Plugin
    {
        public static bool ApplyingContainer;

        internal static void OnContainerItemAdded(ItemsContainer c, InventoryItem item)
        {
            if (ApplyingContainer || _instance == null || _instance._net == null) return;
            if (_instance._ui == null || !_instance._ui.InRoom) return;
            if (item == null || item.item == null) return;
            if (c.tr != null && c.tr.GetComponentInParent<Player>() != null) return;   // 玩家自己的背包/装备：不同步
            string iuid = UidOf(item.item.transform);
            string cuid = UidOf(c.tr);
            if (string.IsNullOrEmpty(iuid) || string.IsNullOrEmpty(cuid)) return;
            _instance._net.Send("CONT_MOVE", iuid, cuid, ((int)item.item.GetTechType()).ToString());
        }

        internal static void OnContainerItemRemoved(ItemsContainer c, InventoryItem item)
        {
            if (ApplyingContainer || _instance == null || _instance._net == null) return;
            if (_instance._ui == null || !_instance._ui.InRoom) return;
            if (item == null || item.item == null) return;
            if (c.tr != null && c.tr.GetComponentInParent<Player>() != null) return;
            string iuid = UidOf(item.item.transform);
            string cuid = UidOf(c.tr);
            if (string.IsNullOrEmpty(iuid) || string.IsNullOrEmpty(cuid)) return;
            _instance._net.Send("CONT_TAKE", iuid, cuid);
        }

        private static ItemsContainer FindContainerByUid(string cuid)
        {
            try
            {
                UniqueIdentifier ui;
                if (!UniqueIdentifier.TryGetIdentifier(cuid, out ui) || ui == null) return null;
                MonoBehaviour[] mbs = ui.GetComponentsInChildren<MonoBehaviour>(true);
                foreach (MonoBehaviour mb in mbs)
                {
                    if (mb == null) continue;
                    System.Reflection.FieldInfo[] fs = mb.GetType().GetFields(
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                        System.Reflection.BindingFlags.Instance);
                    foreach (System.Reflection.FieldInfo f in fs)
                    {
                        if (f.FieldType != typeof(ItemsContainer)) continue;
                        ItemsContainer c = f.GetValue(mb) as ItemsContainer;
                        if (c != null && c.tr != null && UidOf(c.tr) == cuid) return c;
                    }
                }
            }
            catch { }
            return null;
        }

        private void OnContMove(NetMessage msg)
        {
            if (msg.Args.Length < 5) return;
            string iuid = msg.Arg(2), cuid = msg.Arg(3);
            ItemsContainer c = FindContainerByUid(cuid);
            if (c == null) return;
            Pickupable p = FindPickupableByUid(iuid);
            if (p == null) return;
            ApplyingContainer = true;
            try
            {
                if (!c.Contains(p)) c.UnsafeAdd(new InventoryItem(p));
            }
            catch (Exception e) { Log.LogWarning("BZM: 容器加物品失败: " + e.Message); }
            finally { ApplyingContainer = false; }
        }

        private void OnContTake(NetMessage msg)
        {
            if (msg.Args.Length < 4) return;
            string iuid = msg.Arg(2), cuid = msg.Arg(3);
            ItemsContainer c = FindContainerByUid(cuid);
            if (c == null) return;
            ApplyingContainer = true;
            try
            {
                InventoryItem found = null;
                foreach (InventoryItem it in c)
                {
                    if (it != null && it.item != null && UidOf(it.item.transform) == iuid) { found = it; break; }
                }
                if (found != null) c.RemoveItem(found.item, true);
            }
            catch (Exception e) { Log.LogWarning("BZM: 容器删物品失败: " + e.Message); }
            finally { ApplyingContainer = false; }
        }
    }

    [HarmonyPatch(typeof(ItemsContainer), "NotifyAddItem")]
    public static class ItemsContainer_NotifyAddItem_Patch
    {
        static void Postfix(ItemsContainer __instance, InventoryItem item) { Plugin.OnContainerItemAdded(__instance, item); }
    }

    [HarmonyPatch(typeof(ItemsContainer), "NotifyRemoveItem")]
    public static class ItemsContainer_NotifyRemoveItem_Patch
    {
        static void Postfix(ItemsContainer __instance, InventoryItem item) { Plugin.OnContainerItemRemoved(__instance, item); }
    }
}
