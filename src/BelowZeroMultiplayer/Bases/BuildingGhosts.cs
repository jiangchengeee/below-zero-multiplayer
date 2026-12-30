using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    internal sealed class BuildingGhosts
    {
        private readonly Plugin _host;

        internal BuildingGhosts(Plugin host)
        {
            _host = host;
        }

        // ---------------- 半成品（未完成建造）ghost 同步 ----------------
        // GHOST <key> <techType> <amount> <x y z> <qx qy qz qw> <targetBaseKey> <ghostProto b64> <ghostBaseProto b64>
        // 发送端：用 Resources.FindObjectsOfTypeAll 找未完成的 ConstructableBase（FindObjectsOfType 找不到它）
        // 接收端：CraftData 实例化同一个 prefab，把 ghostBase 快照 Merge 进去，补齐数组，
        //         BaseGhost.Place() + ConstructableBase.SetState(false) → 半透明蓝图。
        private readonly Dictionary<string, ConstructableBase> _ghostLocal = new Dictionary<string, ConstructableBase>();
        private readonly Dictionary<string, string> _ghostLastArgs = new Dictionary<string, string>();
        private readonly HashSet<string> _ghostFromRemote = new HashSet<string>();
        private readonly HashSet<string> _ghostCreating = new HashSet<string>();
        private readonly Dictionary<string, string[]> _ghostPendingArgs = new Dictionary<string, string[]>();

        internal static string GhostKey(ConstructableBase cb)
        {
            UniqueIdentifier ui = cb.GetComponent<UniqueIdentifier>();
            if (ui == null) ui = cb.GetComponentInChildren<UniqueIdentifier>(true);
            if (ui != null && !string.IsNullOrEmpty(ui.Id)) return ui.Id;
            Vector3 p = cb.transform.position;
            return "g:" + Mathf.RoundToInt(p.x) + "," + Mathf.RoundToInt(p.y) + "," + Mathf.RoundToInt(p.z);
        }

        private static Base FindBaseByKey(string key)
        {
            Base[] bases = UnityEngine.Object.FindObjectsOfType<Base>();
            for (int i = 0; i < bases.Length; i++)
            {
                Base b = bases[i];
                if (b != null && !b.isGhost && BaseSnapshots.BaseKey(b) == key) return b;
            }
            return null;
        }

        private string[] BuildGhostArgs(ConstructableBase cb, BaseGhost bg, string key, out string sig)
        {
            Vector3 p = cb.transform.position;
            Quaternion q = cb.transform.rotation;

            string ghostB64 = "";
            try
            {
                using (MemoryStream ms = new MemoryStream())
                {
                    ProtoBuf.Serializer.Serialize(ms, bg);
                    ghostB64 = Convert.ToBase64String(ms.ToArray());
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning("BZM-GHOST ghost 序列化失败: " + e.Message); }

            string ghostBaseB64 = "";
            try
            {
                if (bg.GhostBase != null) ghostBaseB64 = Convert.ToBase64String(BaseSnapshots.SerializeBase(bg.GhostBase));
            }
            catch (Exception e) { Plugin.Log.LogWarning("BZM-GHOST ghostBase 序列化失败: " + e.Message); }

            string[] a = new string[13];
            a[0] = key;
            a[1] = ((int)cb.techType).ToString(CultureInfo.InvariantCulture);
            a[2] = cb.constructedAmount.ToString("R", CultureInfo.InvariantCulture);
            a[3] = p.x.ToString("R", CultureInfo.InvariantCulture);
            a[4] = p.y.ToString("R", CultureInfo.InvariantCulture);
            a[5] = p.z.ToString("R", CultureInfo.InvariantCulture);
            a[6] = q.x.ToString("R", CultureInfo.InvariantCulture);
            a[7] = q.y.ToString("R", CultureInfo.InvariantCulture);
            a[8] = q.z.ToString("R", CultureInfo.InvariantCulture);
            a[9] = q.w.ToString("R", CultureInfo.InvariantCulture);
            a[10] = bg.TargetBase != null ? BaseSnapshots.BaseKey(bg.TargetBase) : "";
            a[11] = ghostB64;
            a[12] = ghostBaseB64;
            sig = string.Join("|", a);
            return a;
        }

        internal void PollGhostSync()
        {
            if (_host.Connection == null) return;

            ConstructableBase[] all = UnityEngine.Resources.FindObjectsOfTypeAll<ConstructableBase>();
            HashSet<string> seen = new HashSet<string>();
            HashSet<string> activeKeys = new HashSet<string>();

            for (int i = 0; i < all.Length; i++)
            {
                ConstructableBase cb = all[i];
                if (cb == null || cb.constructed) continue;
                if (cb.gameObject == null || !cb.gameObject.scene.IsValid()) continue;   // 排除 prefab 资产

                string key = GhostKey(cb);
                seen.Add(key);
                if (cb.gameObject.activeInHierarchy) activeKeys.Add(key);
                // 之前这里 “对面建的就不发” —— 但现在要两边都能加资源（进度双向），
                // 两边都发快照；收到的进度用 max 合并（见 ApplyGhostAmount）。

                BaseGhost bg = cb.GetComponentInChildren<BaseGhost>(true);
                if (bg == null) continue;

                string sig;
                string[] args = BuildGhostArgs(cb, bg, key, out sig);
                string old;
                bool changed = !_ghostLastArgs.TryGetValue(key, out old) || old != sig;
                if (changed) _ghostLastArgs[key] = sig;

                // 每次都发：服务器每个连接的发送队列是「满了就丢」（drop），
                // 一个 GHOST 丢了对面就永远看不到；每 2 秒重发一次兜底。
                _host.Session.Leases.QueueMutation("ghost:" + key, release =>
                {
                    _host.Connection.Send("GHOST", args);
                    release();
                });
                if (changed)
                {
                    Plugin.Log.LogInfo("BZM-GHOST 发送 key=" + key + " tt=" + cb.techType + " amt="
                        + cb.constructedAmount.ToString("F2", CultureInfo.InvariantCulture)
                        + " arglen=" + (args[0].Length + args[11].Length + args[12].Length));
                }
            }

            // 之前有、现在没有的 ghost（造好了 / 拆了）→ 通知对面删掉
            if (_ghostLastArgs.Count > 0)
            {
                List<string> gone = null;
                foreach (KeyValuePair<string, string> kv in _ghostLastArgs)
                {
                    if (seen.Contains(kv.Key)) continue;
                    if (gone == null) gone = new List<string>();
                    gone.Add(kv.Key);
                }
                if (gone != null)
                {
                    for (int i = 0; i < gone.Count; i++)
                    {
                        _ghostLastArgs.Remove(gone[i]);
                        string key = gone[i];
                        _host.Session.Leases.QueueMutation("ghost:" + key, release =>
                        {
                            _host.Connection.Send("GHOSTGONE", key);
                            release();
                        });
                        Plugin.Log.LogInfo("BZM-GHOST 消失 → 发送 GHOSTGONE key=" + gone[i]);
                    }
                }
            }
            _host.Presence.ReportLoadedArtifacts("ghost", activeKeys);
        }

        internal void OnGhost(NetMessage msg)
        {
            Plugin.Log.LogInfo("BZM-GHOST 收到消息 args=" + msg.Args.Length);
            if (msg.Args.Length < 14) return;
            int id = msg.IntArg(0);
            if (_host.Connection != null && id == _host.Connection.PlayerId) return;

            string key = msg.Arg(1);

            ConstructableBase cb;
            if (!_ghostLocal.TryGetValue(key, out cb) || cb == null)
            {
                // 自己放的那个 ghost 不在 _ghostLocal（只记了对面重建的）→ 按 key 找一下
                cb = FindLocalGhostByKey(key);
                if (cb != null) _ghostLocal[key] = cb;
            }
            if (cb != null)
            {
                ApplyGhostAmount(cb, Plugin.ParseFloat(msg.Arg(3)), false);
                return;
            }

            if (_ghostCreating.Contains(key))
            {
                _ghostPendingArgs[key] = msg.Args;
                return;
            }

            _ghostCreating.Add(key);
            UWE.CoroutineHost.StartCoroutine(CreateGhostCoroutine(key, msg.Args));
        }

        private static ConstructableBase FindLocalGhostByKey(string key)
        {
            ConstructableBase[] all = UnityEngine.Resources.FindObjectsOfTypeAll<ConstructableBase>();
            for (int i = 0; i < all.Length; i++)
            {
                ConstructableBase c = all[i];
                if (c == null || c.constructed) continue;
                if (c.gameObject == null || !c.gameObject.scene.IsValid()) continue;
                if (GhostKey(c) == key) return c;
            }
            return null;
        }

        private void ApplyGhostAmount(ConstructableBase cb, float amt, bool force)
        {
            try
            {
                // 只升不降：本地正在加资源的时候，对方发来的旧进度（每 2 秒重发）不能把我们打回去！
                // （之前 0.48 的包每 2 秒把本地涨上去的进度重置回 0.48 → “一直建造造不出来”）
                if (!force && amt <= cb.constructedAmount + 1e-4f) return;

                cb.constructedAmount = amt;
                System.Reflection.MethodInfo um = typeof(Constructable).GetMethod("UpdateMaterial",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (um != null) um.Invoke(cb, null);
            }
            catch (Exception e) { Plugin.Log.LogWarning("BZM-GHOST 设进度失败: " + e.Message); }
        }

        private System.Collections.IEnumerator CreateGhostCoroutine(string key, string[] a)
        {
            int ttInt = 0;
            int.TryParse(a[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out ttInt);
            TechType tt = (TechType)ttInt;

            TaskResult<GameObject> result = new TaskResult<GameObject>();
            yield return CraftData.InstantiateFromPrefabAsync(tt, result, false);

            GameObject go = null;
            try { go = result.Get(); } catch { }
            _ghostCreating.Remove(key);

            if (go == null)
            {
                Plugin.Log.LogWarning("BZM-GHOST 预制体实例化失败 tt=" + tt);
                yield break;
            }

            bool ok = FinishGhostCreation(key, a, go);
            if (ok)
            {
                string[] newer;
                if (_ghostPendingArgs.TryGetValue(key, out newer))
                {
                    _ghostPendingArgs.Remove(key);
                    ConstructableBase cb;
                    if (_ghostLocal.TryGetValue(key, out cb) && cb != null)
                        ApplyGhostAmount(cb, Plugin.ParseFloat(newer[3]), false);
                }
            }
        }

        private bool FinishGhostCreation(string key, string[] a, GameObject go)
        {
            try
            {
                float amt = Plugin.ParseFloat(a[3]);
                Vector3 pos = new Vector3(Plugin.ParseFloat(a[4]), Plugin.ParseFloat(a[5]), Plugin.ParseFloat(a[6]));
                Quaternion rot = new Quaternion(Plugin.ParseFloat(a[7]), Plugin.ParseFloat(a[8]), Plugin.ParseFloat(a[9]), Plugin.ParseFloat(a[10]));
                string tbKey = a[11] ?? "";
                byte[] ghostBytes = string.IsNullOrEmpty(a[12]) ? null : Convert.FromBase64String(a[12]);
                byte[] gbBytes = string.IsNullOrEmpty(a[13]) ? null : Convert.FromBase64String(a[13]);
                TechType tt = (TechType)int.Parse(a[2], CultureInfo.InvariantCulture);

                go.transform.position = pos;
                go.transform.rotation = rot;

                ConstructableBase cb = go.GetComponent<ConstructableBase>();
                BaseGhost bg = cb != null && cb.model != null ? cb.model.GetComponent<BaseGhost>() : null;
                if (bg == null) bg = go.GetComponentInChildren<BaseGhost>(true);
                if (cb == null || bg == null)
                {
                    Plugin.Log.LogWarning("BZM-GHOST 实例化出来没有 ConstructableBase/BaseGhost");
                    UnityEngine.Object.Destroy(go);
                    return false;
                }

                // 跟 Builder.CreateGhost 一样先 SetupGhost
                bg.SetupGhost();

                Base gb = bg.GhostBase;
                if (gb != null && gbBytes != null)
                {
                    using (MemoryStream ms = new MemoryStream(gbBytes))
                    {
                        ProtoBuf.Serializer.Merge(ms, gb);
                    }
                    System.Reflection.BindingFlags flags =
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                    System.Reflection.MethodInfo ma = typeof(Base).GetMethod("AllocateArrays", flags);
                    System.Reflection.MethodInfo mp = typeof(Base).GetMethod("StorePreviousFaces", flags);
                    if (ma != null) ma.Invoke(gb, null);
                    if (mp != null) mp.Invoke(gb, null);
                    gb.isGhost = true;
                    gb.isPlaced = true;
                }

                if (ghostBytes != null)
                {
                    using (MemoryStream ms = new MemoryStream(ghostBytes))
                    {
                        ProtoBuf.Serializer.Merge(ms, bg);
                    }
                }

                if (!string.IsNullOrEmpty(tbKey))
                {
                    Base tb = FindBaseByKey(tbKey);
                    if (tb != null)
                    {
                        System.Reflection.FieldInfo fi = typeof(BaseGhost).GetField("targetBase",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                        if (fi != null) fi.SetValue(bg, tb);
                    }
                }

                bg.Place();
                cb.SetState(false);

                // 关键：prefab 实例化出来的 UniqueIdentifier.Id 是随机的新 guid；
                // 不改的话 GhostKey(cb) 跟 sender 的 key 对不上 → 又被当成“自己新放的 ghost”发回去
                // → 无限复制（日志里出现了上百个 ghost）。把它改回 sender 的 key。
                UniqueIdentifier gui = cb.GetComponent<UniqueIdentifier>();
                if (gui == null) gui = cb.GetComponentInChildren<UniqueIdentifier>(true);
                if (gui != null) gui.Id = key;
                else Plugin.Log.LogWarning("BZM-GHOST 重建的 ghost 没找到 UniqueIdentifier");

                ApplyGhostAmount(cb, amt, true);

                _ghostLocal[key] = cb;
                _ghostFromRemote.Add(key);
                Plugin.Log.LogInfo("BZM-GHOST 重建半成品 key=" + key + " tt=" + tt
                    + " amt=" + amt.ToString("F2", CultureInfo.InvariantCulture));
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-GHOST 重建失败: " + e);
                return false;
            }
        }

        internal void OnGhostGone(NetMessage msg)
        {
            if (msg.Args.Length < 2) return;
            int id = msg.IntArg(0);
            if (_host.Connection != null && id == _host.Connection.PlayerId) return;
            string key = msg.Arg(1);
            _ghostPendingArgs.Remove(key);
            ConstructableBase cb;
            if (_ghostLocal.TryGetValue(key, out cb) && cb != null)
            {
                UnityEngine.Object.Destroy(cb.gameObject);
                Plugin.Log.LogInfo("BZM-GHOST 对面删了半成品 key=" + key);
            }
            _ghostLocal.Remove(key);
            _ghostFromRemote.Remove(key);
            _ghostLastArgs.Remove(key);
        }
    }
}
