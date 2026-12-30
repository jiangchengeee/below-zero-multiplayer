using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    internal sealed class BaseSnapshots
    {
        private readonly Plugin _host;

        internal BaseSnapshots(Plugin host)
        {
            _host = host;
        }

        // ---------------- 基地同步（整个 Base 的 protobuf 快照） ----------------
        //
        // 两边是同一份存档 → 同一个 Base 对象。谁造了新东西/拆了东西，Base 的那几个数组
        // （cells / faces / links / masks ...，都是 [ProtoMember]）就会变。
        // 我们每 2 秒把自己 Base 序列化一遍，跟上次比；
        //   变了 → 发 BASE <key> <base64 protobuf>
        // 对方收到 → ProtoBuf.Serializer.Merge 到自己那个 Base 上 → RebuildGeometry()。
        //
        // key：优先用 Base 物体上的 UniqueIdentifier.Id（两边一样）；没有就退化成坐标。
        private float _basePollTimer;
        private float _baseDiagTimer;
        private float _baseInitUntil;   // 这个时刻之前看到的基地算读档自带的（静默记录）
        private readonly Dictionary<string, byte[]> _baseLast = new Dictionary<string, byte[]>();

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }

        internal static string BaseKey(Base b)
        {
            UniqueIdentifier ui = b.GetComponent<UniqueIdentifier>();
            if (ui != null && !string.IsNullOrEmpty(ui.Id))
            {
                return ui.Id;
            }
            Vector3 p = b.transform.position;
            return "pos:" + Mathf.RoundToInt(p.x) + "," + Mathf.RoundToInt(p.y) + "," + Mathf.RoundToInt(p.z);
        }

        internal static byte[] SerializeBase(Base b)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                ProtoBuf.Serializer.Serialize(ms, b);
                return ms.ToArray();
            }
        }

        internal void PollBaseSync()
        {
            if (_host.Connection == null)
            {
                return;
            }
            _basePollTimer += Time.unscaledDeltaTime;
            if (_basePollTimer < 2f)
            {
                return;
            }
            _basePollTimer = 0f;

            if (Player.main == null)
            {
                return;
            }

            Base[] bases = UnityEngine.Object.FindObjectsOfType<Base>();
            bool initial = Time.unscaledTime < _baseInitUntil;
            if (_host.IsPersistentWorldSession)
            {
                // BaseReplication owns persistent scans and BASE_DELTA.
                // Ghost construction still uses its dedicated snapshot path.
                _host.Ghosts.PollGhostSync();
                return;
            }
            HashSet<string> activeBaseKeys = new HashSet<string>();
            for (int i = 0; i < bases.Length; i++)
            {
                Base active = bases[i];
                if (active != null && !active.isGhost
                    && active.gameObject.activeInHierarchy)
                    activeBaseKeys.Add(BaseKey(active));
            }
            _host.Presence.ReportLoadedArtifacts("base", activeBaseKeys);

            _baseDiagTimer += 2f;
            if (_baseDiagTimer >= 5f)
            {
                _baseDiagTimer = 0f;
                int nGhost = 0;
                int nActive = 0;
                int nUid = 0;
                for (int i = 0; i < bases.Length; i++)
                {
                    Base db = bases[i];
                    if (db == null) continue;
                    if (db.isGhost) nGhost++; else nActive++;
                    if (db.GetComponent<UniqueIdentifier>() != null) nUid++;
                }
                int dpid = 0;
                try { dpid = Process.GetCurrentProcess().Id; } catch { }
                Plugin.Log.LogInfo("BZM-BASE-DIAG pid=" + dpid + " bases=" + bases.Length
                    + " active=" + nActive + " ghost=" + nGhost + " uid=" + nUid
                    + " dict=" + _baseLast.Count);
            }

            for (int i = 0; i < bases.Length; i++)
            {
                Base b = bases[i];
                if (b == null || b.isGhost)
                {
                    continue;
                }

                string key = BaseKey(b);
                byte[] data;
                try
                {
                    data = SerializeBase(b);
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning("BZM-BASE 序列化失败: " + e.Message);
                    continue;
                }

                byte[] prev;
                if (_baseLast.TryGetValue(key, out prev))
                {
                    if (SameBytes(prev, data))
                    {
                        continue;
                    }
                    _baseLast[key] = data;
                    SendBaseState(key, b, data);
                    Plugin.Log.LogInfo("BZM-BASE 发送 key=" + key + " bytes=" + data.Length);
                }
                else
                {
                    _baseLast[key] = data;
                    if (initial)
                    {
                        // 刚进世界第一次扫：两边本来就同一份，只记下来
                        Plugin.Log.LogInfo("BZM-BASE 发现基地 key=" + key + " bytes=" + data.Length
                            + " name=" + b.name + " cells=" + (b.cells != null ? b.cells.Length : 0));
                    }
                    else
                    {
                        // 世界跑起来之后**新出现**的基地 —— 对面没有这个 Base 对象，发过去让它新建
                        SendBaseState(key, b, data);
                        Plugin.Log.LogInfo("BZM-BASE 新基地 → 发送 key=" + key + " bytes=" + data.Length
                            + " pos=" + b.transform.position.ToString("F1"));
                    }
                }
            }

            DiagGhosts();
            _host.Ghosts.PollGhostSync();
        }

        internal void ReportActiveArtifactPresence()
        {
            if (!_host.IsPersistentWorldSession) return;
            HashSet<string> bases = new HashSet<string>();
            Base[] activeBases = UnityEngine.Object.FindObjectsOfType<Base>();
            for (int i = 0; i < activeBases.Length; i++)
            {
                Base b = activeBases[i];
                if (b == null || b.isGhost || !b.gameObject.activeInHierarchy) continue;
                bases.Add(BaseKey(b));
            }
            _host.Presence.ReportLoadedArtifacts("base", bases);

            HashSet<string> ghosts = new HashSet<string>();
            ConstructableBase[] candidates =
                UnityEngine.Resources.FindObjectsOfTypeAll<ConstructableBase>();
            for (int i = 0; i < candidates.Length; i++)
            {
                ConstructableBase ghost = candidates[i];
                if (ghost == null || ghost.constructed || ghost.gameObject == null
                    || !ghost.gameObject.scene.IsValid()
                    || !ghost.gameObject.activeInHierarchy) continue;
                ghosts.Add(BuildingGhosts.GhostKey(ghost));
            }
            _host.Presence.ReportLoadedArtifacts("ghost", ghosts);
        }

        // 半透明"未完成建造"对象的诊断：看它是什么组件、ghostBase 多大、有没有 UID。
        private readonly HashSet<int> _ghostDiagSeen = new HashSet<int>();

        private readonly HashSet<int> _ghostDiag2Seen = new HashSet<int>();

        private void DiagGhosts()
        {
            try
            {
                // isGhost 的 Base 长什么样？它身上挂了什么组件？（ConstructableBase 没被 FindObjectsOfType 找到，所以换个角度看）
                Base[] allB = UnityEngine.Object.FindObjectsOfType<Base>();
                for (int i = 0; i < allB.Length; i++)
                {
                    Base gb2 = allB[i];
                    if (gb2 == null || !gb2.isGhost) continue;
                    if (!_ghostDiag2Seen.Add(gb2.GetInstanceID())) continue;
                    string comps = "";
                    Component[] ccs = gb2.GetComponents<Component>();
                    for (int k = 0; k < ccs.Length; k++) comps += (ccs[k] == null ? "null" : ccs[k].GetType().Name) + "|";
                    string compsIn = "";
                    Component[] ccs2 = gb2.GetComponentsInChildren<Component>(true);
                    for (int k = 0; k < ccs2.Length && k < 40; k++) compsIn += (ccs2[k] == null ? "null" : ccs2[k].GetType().Name) + "|";
                    Plugin.Log.LogInfo("BZM-GHOSTX ghostbase name=" + gb2.name + " comps=" + comps
                        + " childComps=" + compsIn
                        + " parent=" + (gb2.transform.parent != null ? gb2.transform.parent.name : "-")
                        + " childCount=" + gb2.transform.childCount
                        + " active=" + gb2.gameObject.activeInHierarchy
                        + " enabled=" + gb2.enabled);
                }

                ConstructableBase[] cbs = Resources.FindObjectsOfTypeAll<ConstructableBase>();
                for (int i = 0; i < cbs.Length; i++)
                {
                    ConstructableBase c2 = cbs[i];
                    if (c2 == null) continue;
                    bool sceneValid = c2.gameObject != null && c2.gameObject.scene.IsValid();
                    if (!sceneValid || c2.constructed) continue;
                    if (!_ghostDiagSeen.Add(c2.GetInstanceID())) continue;
                    Plugin.Log.LogInfo("BZM-GHOSTX ConstructableBase(all) " + c2.name + " tt=" + c2.techType
                        + " amt=" + c2.constructedAmount.ToString("F2", CultureInfo.InvariantCulture)
                        + " active=" + c2.gameObject.activeInHierarchy + " enabled=" + c2.enabled
                        + " pos=" + c2.transform.position.ToString("F1"));
                }

                ConstructableBase[] cbs2 = UnityEngine.Object.FindObjectsOfType<ConstructableBase>();
                for (int i = 0; i < cbs2.Length; i++)
                {
                    ConstructableBase cb = cbs2[i];
                    if (cb == null || cb.constructed) continue;
                    if (!_ghostDiagSeen.Add(cb.GetInstanceID())) continue;

                    UniqueIdentifier ui = cb.GetComponent<UniqueIdentifier>();
                    if (ui == null) ui = cb.GetComponentInChildren<UniqueIdentifier>(true);
                    BaseGhost bg = cb.GetComponentInChildren<BaseGhost>(true);
                    string bs = "null";
                    if (bg != null)
                    {
                        Base gb = bg.GhostBase;
                        bs = bg.GetType().Name + " offset=" + bg.TargetOffset
                            + " gb=" + (gb != null
                                ? (gb.GetSize() + " cells=" + (gb.cells != null ? gb.cells.Length : 0) + " ghost=" + gb.isGhost)
                                : "null")
                            + " target=" + (bg.TargetBase != null ? BaseKey(bg.TargetBase) : "null");
                    }
                    Plugin.Log.LogInfo("BZM-GHOST " + cb.name + " tt=" + cb.techType
                        + " amt=" + cb.constructedAmount.ToString("F2", CultureInfo.InvariantCulture)
                        + " pos=" + cb.transform.position.ToString("F1")
                        + " rot=" + cb.transform.eulerAngles.ToString("F0")
                        + " uid=" + (ui != null ? ui.Id : "null")
                        + " bg={" + bs + "}");
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-GHOST 诊断失败: " + e.Message);
            }
        }

        private void SendBaseState(string key, Base b, byte[] data)
        {
            Vector3 p = b.transform.position;
            Quaternion q = b.transform.rotation;
            string px = p.x.ToString("R", CultureInfo.InvariantCulture);
            string py = p.y.ToString("R", CultureInfo.InvariantCulture);
            string pz = p.z.ToString("R", CultureInfo.InvariantCulture);
            string qx = q.x.ToString("R", CultureInfo.InvariantCulture);
            string qy = q.y.ToString("R", CultureInfo.InvariantCulture);
            string qz = q.z.ToString("R", CultureInfo.InvariantCulture);
            string qw = q.w.ToString("R", CultureInfo.InvariantCulture);
            string encoded = Convert.ToBase64String(data);
            _host.Session.Leases.QueueMutation("base:" + key, release =>
            {
                _host.Connection.Send("BASE", key, px, py, pz, qx, qy, qz, qw, encoded);
                release();
            });
        }

        private Base CreateBaseFromPrefab(string key, Vector3 pos, Quaternion rot)
        {
            try
            {
                GameObject prefab = BaseGhost.GetBasePrefab();
                if (prefab == null)
                {
                    Plugin.Log.LogWarning("BZM-BASE: BaseGhost.GetBasePrefab() 是 null");
                    return null;
                }
                GameObject go = UnityEngine.Object.Instantiate(prefab, pos, rot);
                try
                {
                    if (LargeWorld.main != null && LargeWorld.main.streamer != null
                        && LargeWorld.main.streamer.cellManager != null)
                    {
                        LargeWorld.main.streamer.cellManager.RegisterEntity(go);
                    }
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning("BZM-BASE 注册实体失败: " + e.Message);
                }
                Base nb = go.GetComponent<Base>();
                UniqueIdentifier ui = go.GetComponent<UniqueIdentifier>();
                if (ui != null)
                {
                    ui.Id = key;
                }
                return nb;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-BASE 新建基地失败: " + e.Message);
                return null;
            }
        }

        internal void OnBase(NetMessage msg)
        {
            Plugin.Log.LogInfo("BZM-BASE 收到消息 args=" + msg.Args.Length);
            if (msg.Args.Length < 10)
            {
                return;
            }

            // 还在主菜单 / 读档中（Player.main == null）→ 不能用 Base 预制体凭空建基地
            // （刚才下载存档时收到 BASE 消息、在菜单里 Instantiate Base 之后，整个主线程就没反应了）。
            if (Player.main == null)
            {
                Plugin.Log.LogInfo("BZM-BASE 当前不在游戏里 → 忽略这条");
                return;
            }

            int id = msg.IntArg(0);
            if (_host.Connection != null && id == _host.Connection.PlayerId)
            {
                return;
            }

            string key = msg.Arg(1);
            float x, y, z, qx, qy, qz, qw;
            if (!float.TryParse(msg.Arg(2), NumberStyles.Float, CultureInfo.InvariantCulture, out x)) return;
            if (!float.TryParse(msg.Arg(3), NumberStyles.Float, CultureInfo.InvariantCulture, out y)) return;
            if (!float.TryParse(msg.Arg(4), NumberStyles.Float, CultureInfo.InvariantCulture, out z)) return;
            if (!float.TryParse(msg.Arg(5), NumberStyles.Float, CultureInfo.InvariantCulture, out qx)) return;
            if (!float.TryParse(msg.Arg(6), NumberStyles.Float, CultureInfo.InvariantCulture, out qy)) return;
            if (!float.TryParse(msg.Arg(7), NumberStyles.Float, CultureInfo.InvariantCulture, out qz)) return;
            if (!float.TryParse(msg.Arg(8), NumberStyles.Float, CultureInfo.InvariantCulture, out qw)) return;
            byte[] data;
            try
            {
                data = Convert.FromBase64String(msg.Arg(9));
            }
            catch
            {
                return;
            }

            Base target = null;
            Base[] bases = UnityEngine.Object.FindObjectsOfType<Base>();
            for (int i = 0; i < bases.Length; i++)
            {
                Base b = bases[i];
                if (b != null && !b.isGhost && BaseKey(b) == key)
                {
                    target = b;
                    break;
                }
            }

            if (target == null)
            {
                // 对面新建的基地，本地世界里还没有这个 Base 对象 → 用游戏自己的 Base 预制体造一个
                // （游戏在 BaseGhost.Finish() 里新建基地就是这么做的：UnityEngine.Object.Instantiate(_basePrefab) +
                //   LargeWorld streamer 注册 + 设 UniqueIdentifier，再 CopyFrom）
                target = CreateBaseFromPrefab(key, new Vector3(x, y, z), new Quaternion(qx, qy, qz, qw));
                if (target == null)
                {
                    Plugin.Log.LogWarning("BZM-BASE 本地找不到 key=" + key);
                    return;
                }
                Plugin.Log.LogInfo("BZM-BASE 新建了本地 Base key=" + key);
            }

            byte[] cur = null;
            try { cur = SerializeBase(target); } catch { }
            if (SameBytes(cur, data))
            {
                _baseLast[key] = data;
                return;
            }

            try
            {
                using (MemoryStream ms = new MemoryStream(data))
                {
                    ProtoBuf.Serializer.Merge(ms, target);
                }

                // Merge 只换了数据数组（cells/faces/links...）。
                // 还有几个派生数组（cellObjects / cellLighting / flowData）和 previousfaces 是私有的、
                // 按 baseShape 大小分配的 —— 新建的 Base 在 Awake 时大小是 0 → 它们还是 null →
                // Base.Update() 里 foreach(cellLighting) 直接 NullReferenceException（日志里刷了几千条）。
                // 照游戏读档 FinishDeserialization() 的做法补：AllocateArrays → StorePreviousFaces → Rebuild。
                System.Reflection.BindingFlags flags =
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                System.Reflection.MethodInfo miAlloc = typeof(Base).GetMethod("AllocateArrays", flags);
                System.Reflection.MethodInfo miPrev = typeof(Base).GetMethod("StorePreviousFaces", flags);
                if (miAlloc != null) miAlloc.Invoke(target, null);
                if (miPrev != null) miPrev.Invoke(target, null);

                target.RebuildGeometry();
                _baseLast[key] = data;
                Plugin.Log.LogInfo("BZM-BASE 应用 key=" + key + " bytes=" + data.Length);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-BASE 应用失败: " + e.Message);
            }
        }

        /// <summary>Base 被拆空时（Harmony 钩子）把 key 丢进来，主线程 Update 里发出去。</summary>

        internal void OnBaseGone(NetMessage msg)
        {
            if (msg.Args.Length < 2) return;
            int id = msg.IntArg(0);
            if (_host.Connection != null && id == _host.Connection.PlayerId) return;
            string key = msg.Arg(1);

            Base[] bases = UnityEngine.Object.FindObjectsOfType<Base>();
            for (int i = 0; i < bases.Length; i++)
            {
                Base b = bases[i];
                if (b != null && !b.isGhost && BaseKey(b) == key)
                {
                    _baseLast.Remove(key);
                    UnityEngine.Object.Destroy(b.gameObject);
                    Plugin.Log.LogInfo("BZM-BASE 对面拆了 → 删掉本地 Base key=" + key);
                    return;
                }
            }
            _baseLast.Remove(key);
        }

        internal void ResetScene() => _baseInitUntil = Time.unscaledTime + 10f;

        internal void FlushRemovals()
        {
            // 基地被拆空（Base.OnPreDestroy → 对象销毁）→ 通知对面也删掉
            string goneKey;
            while (Plugin.BaseGoneQueue.TryDequeue(out goneKey))
            {
                if (_host.IsPersistentWorldSession)
                {
                    _host.Session.Bases.ForgetLocalBase(goneKey);
                }
                else
                {
                    _baseLast.Remove(goneKey);
                    if (_host.Connection != null)
                    {
                        string key = goneKey;
                        _host.Session.Leases.QueueMutation("base:" + key, release =>
                        {
                            _host.Connection.Send("BASEGONE", key);
                            release();
                        });
                    }
                }
                Plugin.Log.LogInfo("BZM-BASE 拆掉了 → 发送 BASEGONE key=" + goneKey);
            }
        }
    }
}
