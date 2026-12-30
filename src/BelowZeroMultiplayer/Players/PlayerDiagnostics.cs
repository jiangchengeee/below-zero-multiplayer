using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    internal sealed class PlayerDiagnostics
    {
        private readonly Plugin _host;

        internal PlayerDiagnostics(Plugin host)
        {
            _host = host;
        }

        private bool _dumpedHierarchy;

        /// <summary>临时诊断：把 Player.main 的层级打出来（找有没有可用的玩家模型）。</summary>
        /// <summary>临时诊断：打一下玩家动画器的参数（后面做远程玩家的动作要驱动这些）。</summary>
        private void DumpAnimatorParams()
        {
            try
            {
                Player p = Player.main;
                Animator a = p != null ? p.playerAnimator : null;
                if (a == null)
                {
                    Plugin.Log.LogInfo("BZM-ANIM: playerAnimator 是 null");
                    return;
                }

                string s = "";
                AnimatorControllerParameter[] ps = a.parameters;
                for (int i = 0; i < ps.Length; i++)
                {
                    AnimatorControllerParameter q = ps[i];
                    string def = "";
                    switch (q.type)
                    {
                        case AnimatorControllerParameterType.Float: def = q.defaultFloat.ToString("F2"); break;
                        case AnimatorControllerParameterType.Int: def = q.defaultInt.ToString(); break;
                        case AnimatorControllerParameterType.Bool: def = q.defaultBool.ToString(); break;
                        case AnimatorControllerParameterType.Trigger: def = "trigger"; break;
                    }
                    s += q.name + "(" + q.type + "=" + def + ") ";
                }
                Plugin.Log.LogInfo("BZM-ANIM 参数[" + ps.Length + "]: " + s);
                Plugin.Log.LogInfo("BZM-ANIM playerAnimator 在 " + a.gameObject.name);

                AnimatorClipInfo[] clips = a.GetCurrentAnimatorClipInfo(0);
                string cn = "";
                for (int i = 0; i < clips.Length; i++) cn += clips[i].clip.name + " ";
                Plugin.Log.LogInfo("BZM-ANIM 当前clip: " + cn + "  speed=" + a.speed);

                // 诊断：这个动画器有几层、每层在播什么（挥刀可能不在第 0 层）
                Plugin.Log.LogInfo("BZM-ANIM layers=" + a.layerCount + " cullingMode=" + a.cullingMode);
                for (int l = 0; l < a.layerCount; l++)
                {
                    AnimatorClipInfo[] lc = a.GetCurrentAnimatorClipInfo(l);
                    string ln = "";
                    for (int i = 0; i < lc.Length; i++) ln += lc[i].clip.name + " ";
                    AnimatorStateInfo si = a.GetCurrentAnimatorStateInfo(l);
                    Plugin.Log.LogInfo("BZM-ANIM layer" + l + " weight=" + a.GetLayerWeight(l)
                        + " hash=" + si.fullPathHash + " clip=" + ln);
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-ANIM 失败: " + e.Message);
            }
        }

        private void DumpPlayerHierarchy(Transform t, int depth, ref string sb)
        {
            if (depth > 3) return;
            sb += "\n" + new string(' ', depth * 2) + t.name;
            MonoBehaviour[] comps = t.GetComponents<MonoBehaviour>();
            for (int i = 0; i < comps.Length; i++)
            {
                if (comps[i] != null) sb += " [" + comps[i].GetType().Name + "]";
            }
            SkinnedMeshRenderer smr = t.GetComponent<SkinnedMeshRenderer>();
            if (smr != null) sb += " <SkinnedMeshRenderer>";
            for (int i = 0; i < t.childCount; i++)
            {
                DumpPlayerHierarchy(t.GetChild(i), depth + 1, ref sb);
            }
        }

        private readonly System.Collections.Generic.Dictionary<int, int> _posRx =
            new System.Collections.Generic.Dictionary<int, int>();
        private float _posRxTimer;

        /// <summary>每 5 秒打一行：我是谁、收到谁的 POS 多少个、画了几个球。带 PID 区分两个实例。</summary>
        internal void Tick()
        {
            _posRxTimer += Time.unscaledDeltaTime;
            if (_posRxTimer < 5f)
            {
                return;
            }
            _posRxTimer = 0f;

            string counts = "";
            foreach (System.Collections.Generic.KeyValuePair<int, int> kv in _posRx)
            {
                counts += "id" + kv.Key + "=" + kv.Value + " ";
            }

            int pid = 0;
            try { pid = System.Diagnostics.Process.GetCurrentProcess().Id; } catch { }

            Plugin.Log.LogInfo("BZM-DIAG pid=" + pid
                + " myId=" + (_host.Connection != null ? _host.Connection.PlayerId : 0)
                + " inRoom=" + (_host.Lobby != null && _host.Lobby.InRoom)
                + " 收到POS[" + counts + "]"
                + " 球数=" + _host.Peers.Active.Count);
            _posRx.Clear();

            try
            {
                Animator la = Player.main != null ? Player.main.playerAnimator : null;
                string rs = "";
                foreach (KeyValuePair<int, RemotePlayers.RemotePlayer> kv2 in _host.Peers.Active)
                {
                    rs += " id" + kv2.Key + "{got=" + (kv2.Value.GotAnim ? 1 : 0)
                        + " " + AnimaBrief(kv2.Value.Animator) + "}";
                    RemotePlayers.RemotePlayer rq = kv2.Value;
                    if (rq.HeldModel != null && rq.Go != null)
                    {
                        rs += " HM{parent=" + (rq.HeldModel.transform.parent != null ? rq.HeldModel.transform.parent.name : "null")
                            + " hmpos=" + rq.HeldModel.transform.position.ToString("F1")
                            + " gopos=" + rq.Go.transform.position.ToString("F1")
                            + " sockpos=" + (rq.HeldModel.transform.parent != null ? rq.HeldModel.transform.parent.position.ToString("F1") : "-")
                            + "}";
                    }
                }
                Plugin.Log.LogInfo("BZM-ADIAG pid=" + pid + " local{" + AnimaBrief(la) + "}" + rs);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-ADIAG 失败: " + e.Message);
            }
        }

        private static string AnimaBrief(Animator a)
        {
            if (a == null)
            {
                return "null";
            }
            try
            {
                return "uw=" + (a.GetBool("is_underwater") ? 1 : 0)
                    + " truck=" + (a.GetBool("piloting_seatruck") ? 1 : 0)
                    + " htool=" + (a.GetBool("holding_tool") ? 1 : 0)
                    + " utool=" + (a.GetBool("using_tool") ? 1 : 0)
                    + " hknife=" + (a.GetBool("holding_knife") ? 1 : 0)
                    + " ms=" + a.GetFloat("move_speed").ToString("F1", CultureInfo.InvariantCulture);
            }
            catch
            {
                return "err";
            }
        }

        internal void Record(int id)
        {
            if (!_posRx.ContainsKey(id))
            {
                _posRx[id] = 0;
            }
            _posRx[id]++;
        }

        internal void Inspect(Player player)
        {
            if (!_dumpedHierarchy)
            {
                _dumpedHierarchy = true;
                string sb = "";
                DumpPlayerHierarchy(player.transform, 0, ref sb);
                Plugin.Log.LogInfo("BZM-HIER 玩家层级:" + sb);
                DumpAnimatorParams();
            }
        }

        internal void CheckScreenshotKey()
        {
            // F9：让游戏自己截个屏（写文件到 /tmp/bzm_shot.png）—— 用来检查对方模型长啥样
            if (Input.GetKeyDown(KeyCode.F9))
            {
                try
                {
                    ScreenCapture.CaptureScreenshot("/tmp/bzm_shot.png");
                    Plugin.Log.LogInfo("BZM: 截图 → /tmp/bzm_shot.png");
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning("BZM: 截图失败: " + e.Message);
                }
            }

            // Apply the train motion before sampling its occupant.
        }
    }
}
