using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using BelowZeroMultiplayer.WorldState;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    internal sealed class WorldItems
    {
        private readonly Plugin _host;

        internal WorldItems(Plugin host)
        {
            _host = host;
        }

        // ---------------- 物品 / 库存同步（拾取 / 掉落） ----------------
        //
        // 身份用游戏自己的 UniqueIdentifier.Id（同一份存档两边一样）。
        // 拾取：本地 Inventory.Pickup 成功 → 发 ITEM_PICK <uid> → 对面把同一个 uid 的
        //       Pickupable 也 Pickup(false)（变成“不在世界里”的状态）
        // 掉落：本地 Pickupable.Drop 之后 → 发 ITEM_DROP <uid> <techType> <pos> <rot>
        //       → 对面找 uid：找得到就让它原地 Drop 回来；找不到（比如刚造出来的新物品）
        //         就用 TechType 实例化一个、把 uid 设回去。

        private bool _applyingRemoteItem;
        private readonly HashSet<string> _itemMissingLogged = new HashSet<string>();

        internal static string ItemUid(Pickupable p)
        {
            if (p == null) return "";
            UniqueIdentifier ui = p.GetComponent<UniqueIdentifier>();
            if (ui == null) ui = p.GetComponentInParent<UniqueIdentifier>();
            return ui != null ? ui.Id : "";
        }

        internal void NotifyLocalItemPicked(Pickupable p)
        {
            if (_applyingRemoteItem || _host.Connection == null || p == null) return;
            Plugin.Signal(Plugin.Gesture.Reach);
            string uid = ItemUid(p);
            if (string.IsNullOrEmpty(uid))
            {
                if (_itemMissingLogged.Add("pick:" + p.name))
                    Plugin.Log.LogWarning("BZM-ITEM 捡起的物品没有 UniqueIdentifier: " + p.name + "（跳过同步）");
                return;
            }
            if (_host.IsPersistentWorldSession)
            {
                _host.Session.Leases.QueueMutation("worlditem:" + uid, release =>
                {
                    _host.SendWorldState("ENTITY_REMOVE", "worlditem", uid);
                    _host.Session.PlayerState.InventoryChanged();
                    release();
                });
            }
            else
            {
                _host.Connection.Send("ITEM_PICK", uid);
            }
            Plugin.Log.LogInfo("BZM-ITEM 本地捡起 → uid=" + uid + " " + p.GetTechType());
        }

        internal void NotifyLocalItemDropped(Pickupable p)
        {
            if (Plugin.InPlaceTool || _applyingRemoteItem || _host.Connection == null || p == null) return;
            string uid = ItemUid(p);
            if (string.IsNullOrEmpty(uid))
            {
                if (_itemMissingLogged.Add("drop:" + p.name))
                    Plugin.Log.LogWarning("BZM-ITEM 丢下的物品没有 UniqueIdentifier: " + p.name + "（跳过同步）");
                return;
            }
            Vector3 pos = p.transform.position;
            Quaternion rot = p.transform.rotation;
            string tech = ((int)p.GetTechType()).ToString(CultureInfo.InvariantCulture);
            string px = pos.x.ToString("R", CultureInfo.InvariantCulture);
            string py = pos.y.ToString("R", CultureInfo.InvariantCulture);
            string pz = pos.z.ToString("R", CultureInfo.InvariantCulture);
            string qx = rot.x.ToString("R", CultureInfo.InvariantCulture);
            string qy = rot.y.ToString("R", CultureInfo.InvariantCulture);
            string qz = rot.z.ToString("R", CultureInfo.InvariantCulture);
            string qw = rot.w.ToString("R", CultureInfo.InvariantCulture);
            if (_host.IsPersistentWorldSession)
            {
                _host.Session.Leases.QueueMutation("worlditem:" + uid, release =>
                {
                    _host.SendWorldState("ENTITY_FIELDS", "worlditem", uid,
                        "transfer", "inventory", "tech", tech, "kind", "drop",
                        "x", px, "y", py, "z", pz,
                        "qx", qx, "qy", qy, "qz", qz, "qw", qw);
                    release();
                });
            }
            else
            {
                _host.Connection.Send("ITEM_DROP", uid, tech, px, py, pz, qx, qy, qz, qw);
            }
            Plugin.Log.LogInfo("BZM-ITEM 本地丢下 → uid=" + uid + " " + p.GetTechType());
        }

        internal static Pickupable FindPickupableByUid(string uid)
        {
            UniqueIdentifier ui;
            if (UniqueIdentifier.TryGetIdentifier(uid, out ui) && ui != null)
            {
                Pickupable p = ui.GetComponent<Pickupable>();
                if (p == null) p = ui.GetComponentInParent<Pickupable>();
                if (p != null) return p;
            }
            // 拾取后 gameObject 被 SetActive(false)，TryGetIdentifier 可能找不到 → 全扫一遍
            Pickupable[] all = UnityEngine.Resources.FindObjectsOfTypeAll<Pickupable>();
            for (int i = 0; i < all.Length; i++)
            {
                Pickupable p = all[i];
                if (p == null) continue;
                if (!p.gameObject.scene.IsValid()) continue;
                UniqueIdentifier u = p.GetComponent<UniqueIdentifier>();
                if (u == null) u = p.GetComponentInParent<UniqueIdentifier>();
                if (u != null && u.Id == uid) return p;
            }
            return null;
        }

        internal void OnItemPick(NetMessage msg)
        {
            if (msg.Args.Length < 2) return;
            int id = msg.IntArg(0);
            if (_host.Connection != null && id == _host.Connection.PlayerId) return;
            string uid = msg.Arg(1);

            Pickupable p = FindPickupableByUid(uid);
            if (p == null)
            {
                Plugin.Log.LogInfo("BZM-ITEM 对面捡起，但本地找不到 uid=" + uid);
                return;
            }
            if (!p.gameObject.activeInHierarchy) return;   // 本地也已经不在世界里了

            _applyingRemoteItem = true;
            try { p.Pickup(false); }
            catch (Exception e) { Plugin.Log.LogWarning("BZM-ITEM 应用拾取失败: " + e.Message); }
            finally { _applyingRemoteItem = false; }
            Plugin.Log.LogInfo("BZM-ITEM 对面捡起 → 本地移除 uid=" + uid + " " + p.GetTechType());
        }

        internal void OnItemDrop(NetMessage msg)
        {
            if (msg.Args.Length < 10) return;
            int id = msg.IntArg(0);
            if (_host.Connection != null && id == _host.Connection.PlayerId) return;
            string uid = msg.Arg(1);
            TechType tt = (TechType)msg.IntArg(2);
            float x, y, z, qx, qy, qz, qw;
            if (!float.TryParse(msg.Arg(3), NumberStyles.Float, CultureInfo.InvariantCulture, out x)) return;
            if (!float.TryParse(msg.Arg(4), NumberStyles.Float, CultureInfo.InvariantCulture, out y)) return;
            if (!float.TryParse(msg.Arg(5), NumberStyles.Float, CultureInfo.InvariantCulture, out z)) return;
            if (!float.TryParse(msg.Arg(6), NumberStyles.Float, CultureInfo.InvariantCulture, out qx)) return;
            if (!float.TryParse(msg.Arg(7), NumberStyles.Float, CultureInfo.InvariantCulture, out qy)) return;
            if (!float.TryParse(msg.Arg(8), NumberStyles.Float, CultureInfo.InvariantCulture, out qz)) return;
            if (!float.TryParse(msg.Arg(9), NumberStyles.Float, CultureInfo.InvariantCulture, out qw)) return;
            Vector3 pos = new Vector3(x, y, z);
            Quaternion rot = new Quaternion(qx, qy, qz, qw);

            Pickupable p = FindPickupableByUid(uid);
            if (p != null)
            {
                ApplyRemoteDrop(p, pos, rot);
            }
            else
            {
                _host.StartCoroutine(SpawnDroppedItem(uid, tt, pos, rot));
            }
        }

        private void ApplyRemoteDrop(Pickupable p, Vector3 pos, Quaternion rot)
        {
            _applyingRemoteItem = true;
            try
            {
                p.transform.position = pos;
                p.transform.rotation = rot;
                p.Drop(pos, Vector3.zero, false);
            }
            catch (Exception e) { Plugin.Log.LogWarning("BZM-ITEM 应用掉落失败: " + e.Message); }
            finally { _applyingRemoteItem = false; }
            Plugin.Log.LogInfo("BZM-ITEM 对面丢下 → 本地掉落 uid=" + ItemUid(p));
        }

        private System.Collections.IEnumerator SpawnDroppedItem(string uid, TechType tt, Vector3 pos, Quaternion rot)
        {
            TaskResult<GameObject> result = new TaskResult<GameObject>();
            yield return CraftData.InstantiateFromPrefabAsync(tt, result, false);

            GameObject go = null;
            try { go = result.Get(); } catch { }
            if (go == null)
            {
                Plugin.Log.LogWarning("BZM-ITEM 掉落物实例化失败 " + tt);
                yield break;
            }

            go.transform.position = pos;
            go.transform.rotation = rot;

            UniqueIdentifier ui = go.GetComponent<UniqueIdentifier>();
            if (ui == null) ui = go.GetComponentInChildren<UniqueIdentifier>(true);
            if (ui == null) ui = go.AddComponent<UniqueIdentifier>();
            ui.Id = uid;

            try
            {
                if (LargeWorld.main != null && LargeWorld.main.streamer != null
                    && LargeWorld.main.streamer.cellManager != null)
                {
                    LargeWorld.main.streamer.cellManager.RegisterEntity(go);
                }
            }
            catch { }

            Plugin.Log.LogInfo("BZM-ITEM 对面丢下的物品 → 本地生成 uid=" + uid + " " + tt);
        }

        internal bool ApplyDurableWorldItem(
            string uid, bool present, IDictionary<string, string> fields)
        {
            if (!present)
            {
                Pickupable pickup = FindPickupableByUid(uid);
                if (pickup == null) return false;
                OnItemPick(new NetMessage
                {
                    Type = "ITEM_PICK", Args = new[] { "0", uid },
                });
                return true;
            }
            if (fields == null || !fields.ContainsKey("tech")
                || !fields.ContainsKey("x") || !fields.ContainsKey("y")
                || !fields.ContainsKey("z") || !fields.ContainsKey("qx")
                || !fields.ContainsKey("qy") || !fields.ContainsKey("qz")
                || !fields.ContainsKey("qw")) return true;
            OnItemDrop(new NetMessage
            {
                Type = "ITEM_DROP",
                Args = new[]
                {
                    "0", uid, fields["tech"],
                    fields["x"], fields["y"], fields["z"],
                    fields["qx"], fields["qy"], fields["qz"], fields["qw"],
                },
            });
            return true;
        }

        internal void NotifyLocalBreakableBroken(BreakableResource resource)
        {
            if (resource == null || !_host.IsPersistentWorldSession)
                return;
            string sourceUid = Plugin.UidOf(resource.transform);
            if (!string.IsNullOrEmpty(sourceUid))
            {
                _host.Session.Leases.QueueMutation("worlditem:" + sourceUid, release =>
                {
                    _host.Connection.Send("ENTITY_REMOVE", "worlditem", sourceUid);
                    release();
                });
            }
            Vector3 position = resource.transform.position;
            HashSet<string> known = CaptureNearbyPickupUids(position, 14f);
            UWE.CoroutineHost.StartCoroutine(
                PublishBreakableLootLater(position, known));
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
                if (!_host.IsPersistentWorldSession || _host.Session.Leases == null)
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
                _host.Session.Leases.QueueMutation("worlditem:" + uid, release =>
                {
                    _host.Connection.Send("ENTITY_FIELDS", "worlditem", uid,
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
