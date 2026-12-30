using System;
using System.Collections.Generic;
using System.Globalization;
using RootMotion.FinalIK;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    public partial class Plugin
    {
        // Sample pulses each frame, blend continuous values at render rate.
        private void LateUpdate()
        {
            // Sample after ArmsController.Update has written this frame's booleans.
            if (Announced && !IsLoadingScene) SendAnimState();
        }

        private void SendAnimState()
        {
            if (_net == null)
            {
                return;
            }

            Player p = Player.main;
            if (p == null)
            {
                return;
            }

            Animator a = p.playerAnimator;
            if (a == null)
            {
                return;
            }

            // Keep one-frame pulses on the ordered stream, including their release.
            string main = a.GetBool(PulseParams[0]) ? "1" : "0";
            string alt = a.GetBool(PulseParams[1]) ? "1" : "0";
            if (!_lastAnimSent.TryGetValue(PulseParams[0], out var lastMain) || lastMain != main ||
                !_lastAnimSent.TryGetValue(PulseParams[1], out var lastAlt) || lastAlt != alt)
            {
                _lastAnimSent[PulseParams[0]] = main;
                _lastAnimSent[PulseParams[1]] = alt;
                _net.SendReliable("ANIM", "using_tool=" + main, "using_tool_alt=" + alt);
            }
            SendSwipe(a);
            SampleEffect();

            _animTimer += Time.unscaledDeltaTime;
            if (_animTimer < 0.033f)
            {
                return;
            }
            _animTimer %= 0.033f;

            // 每 2 秒全量重发一次。
            // 接收方在切场景（Main / Essentials / IceCliffs）时会清空 _remotePlayers 重建 →
            // 只靠"增量"的话重建之后只收到那几个变了的参数（其余全丢）→ 就会显示成残缺的姿势。
            _animFullTimer += 0.033f;
            if (_animFullTimer >= 2f)
            {
                _animFullTimer = 0f;
                _lastAnimSent.Clear();
                _lastHeldTech = "?";
            }

            AnimatorControllerParameter[] ps = a.parameters;
            List<string> changed = null;
            bool discrete = false;
            string held = GetHeldTech();
#if BZM_E2E
            if (_fxHeld != null) held = _fxHeld;
#endif
            bool gripChanged = held != _lastHeldTech;

            for (int i = 0; i < ps.Length; i++)
            {
                AnimatorControllerParameter q = ps[i];
                if (q.type == AnimatorControllerParameterType.Trigger || q.name == "using_tool" || q.name == "using_tool_alt")
                {
                    continue;
                }

                string v;
                switch (q.type)
                {
                    case AnimatorControllerParameterType.Float:
                        v = a.GetFloat(q.name).ToString("F2", CultureInfo.InvariantCulture);
                        break;
                    case AnimatorControllerParameterType.Int:
                        v = a.GetInteger(q.name).ToString(CultureInfo.InvariantCulture);
                        break;
                    default:
                        v = a.GetBool(q.name) ? "1" : "0";
                        break;
                }

#if BZM_E2E
                if (_fxHeld != null && q.name.StartsWith("holding_", StringComparison.Ordinal))
                {
                    bool active = q.name == "holding_tool" && held != ""
                        || q.name == "holding_knife" && (held == "Knife" || held == "HeatBlade")
                        || q.name == "holding_seaglide" && held == "Seaglide";
                    v = active ? "1" : "0";
                }
#endif
                string old;
                if (!_lastAnimSent.TryGetValue(q.name, out old) || old != v)
                {
                    _lastAnimSent[q.name] = v;
                    if (q.name.StartsWith("holding_", StringComparison.Ordinal))
                    {
                        gripChanged = true;
                        continue;
                    }
                    if (changed == null)
                    {
                        changed = new List<string>();
                    }
                    discrete |= q.type != AnimatorControllerParameterType.Float;
                    changed.Add(q.name + "=" + v);
                }
            }

            if (changed != null)
            {
                if (discrete) _net.SendReliable("ANIM", changed.ToArray());
                else _net.Send("ANIM", changed.ToArray());
            }

            if (gripChanged)
            {
                // One reliable packet contains the socket model and the entire grip.
                var grip = new List<string> { "#grip:" + held };
                foreach (var q in ps)
                    if (q.name.StartsWith("holding_", StringComparison.Ordinal) &&
                        _lastAnimSent.TryGetValue(q.name, out var v))
                        grip.Add(q.name + "=" + v);
                _net.SendReliable("ANIM", grip.ToArray());
                if (held != _lastHeldTech) _net.SendReliable("HAND", held);
                _lastHeldTech = held;
            }
        }

        // Verified layer-1 fullPathHash for view_knife_swipe1/2 on the BZ player.
        private const int SwipeA = -1953791338, SwipeB = -701938966;
        private int _lastSwipeState;
        private void SendSwipe(Animator animator)
        {
            if (animator.layerCount < 2) return;
            int state = animator.GetCurrentAnimatorStateInfo(1).fullPathHash;
            if (state == _lastSwipeState) return;
            _lastSwipeState = state;
            if (state == SwipeA || state == SwipeB)
                _net.SendReliable("ANIM", state == SwipeA ? "#swipe1" : "#swipe2");
        }

        private static void PlaySwipe(RemotePlayers.RemotePlayer rp, int state)
        {
            var a = rp.Animator;
            if (a == null || rp.Latest.Pilot || a.layerCount < 2 || a.GetBool("using_pda")
                || (rp.HeldTech != "Knife" && rp.HeldTech != "HeatBlade")
                || !a.HasState(1, state) || a.GetCurrentAnimatorStateInfo(1).fullPathHash == state
                || (a.IsInTransition(1) && a.GetNextAnimatorStateInfo(1).fullPathHash == state)) return;
            a.CrossFadeInFixedTime(state, 0.04f, 1);
        }

        // Seat targets take precedence. A two-handed prop must never be
        // parented to a hand that is also controlled by its IK targets.
        internal void UpdateRemoteHandIK(RemotePlayers.RemotePlayer rp, SeaTruckMotor motor)
        {
            FullBodyBipedIK ik = rp.IK;
            if (ik == null || rp.Animator == null)
            {
                return;
            }

            bool grip = motor == null && !rp.Latest.Pilot && !rp.Animator.GetBool("using_pda");
            if (rp.HeldModel != null && rp.HeldModel.activeSelf != grip)
                rp.HeldModel.SetActive(grip);
            rp.Tool.Apply(grip && rp.HeldModel != null && rp.Effect == rp.HeldTech && Time.unscaledTime < rp.EffectUntil,
                rp.Animator.GetBool("is_underwater"));
            if (motor == null && PoseGesture(rp)) return;
            if (motor != null) rp.Gesture = Gesture.None;
            if (grip && rp.LeftGrip != null)
            {
                ik.enabled = true;
                ik.solver.leftHandEffector.target = rp.LeftGrip;
                ik.solver.leftHandEffector.positionWeight = 1f;
                ik.solver.leftHandEffector.rotationWeight = rp.RightGrip == null ? 1f : 0f;
                ik.solver.rightHandEffector.target = rp.RightGrip;
                ik.solver.rightHandEffector.positionWeight = rp.RightGrip == null ? 0f : 1f;
                ik.solver.rightHandEffector.rotationWeight = 0f;
                ik.solver.IKPositionWeight = 1f;
                return;
            }
            if (motor == null)
            {
                if (ik.enabled)
                {
                    ik.enabled = false;
                    ik.solver.IKPositionWeight = 0f;
                    ik.solver.leftHandEffector.target = null;
                    ik.solver.rightHandEffector.target = null;
                }
                return;
            }

            if (!ik.enabled)
            {
                ik.enabled = true;
            }
            ik.solver.leftHandEffector.target = motor.leftHandTarget;
            ik.solver.rightHandEffector.target = motor.rightHandTarget;
            ik.solver.leftHandEffector.positionWeight = 1f;
            ik.solver.leftHandEffector.rotationWeight = 1f;
            ik.solver.rightHandEffector.positionWeight = 1f;
            ik.solver.rightHandEffector.rotationWeight = 1f;
            ik.solver.IKPositionWeight = 1f;
        }

        private string _lastHeldTech = "?";

        private string GetHeldTech()
        {
            try
            {
                Inventory inv = Inventory.main;
                if (inv == null || inv.quickSlots == null) return "";
                InventoryItem it = inv.quickSlots.heldItem;
                if (it == null || it.item == null) return "";
                return CraftData.GetTechType(it.item.gameObject).ToString();
            }
            catch { return ""; }
        }

        internal void OnAnimTrig(NetMessage msg)
        {
            if (!CanShowPlayers) return;
            if (msg.Args.Length < 2) return;
            int id = msg.IntArg(0);
            if (_net != null && id == _net.PlayerId) return;
            RemotePlayers.RemotePlayer rp;
            if (!Peers.Active.TryGetValue(id, out rp) || rp.Animator == null) return;
            string nm = msg.Arg(1);
            if (!nm.StartsWith("#", StringComparison.Ordinal)) ApplyPlayerTrigger(rp, Animator.StringToHash(nm));
            else if (int.TryParse(nm.Substring(1), out int hash)) ApplyPlayerTrigger(rp, hash);
        }

        private static void ApplyPlayerTrigger(RemotePlayers.RemotePlayer rp, int hash)
        {
            if (rp.Animator == null) return;
            foreach (var parameter in rp.Animator.parameters)
                if (parameter.type == AnimatorControllerParameterType.Trigger && parameter.nameHash == hash)
                {
                    rp.Animator.SetTrigger(hash);
                    return;
                }
        }

        internal void OnHand(NetMessage msg)
        {
            if (!CanShowPlayers) return;
            if (msg.Args.Length < 2) return;
            int id = msg.IntArg(0);
            if (_net != null && id == _net.PlayerId) return;
            string tech = msg.Arg(1);

            RemotePlayers.RemotePlayer rp;
            if (Peers.Active.TryGetValue(id, out rp) && rp.Go != null)
            {
                AttachHeldModel(rp, tech);
            }
            else
            {
                Peers.BufferHand(id, tech);
            }
        }

        internal void AttachHeldModel(RemotePlayers.RemotePlayer rp, string tech)
        {
            if (rp.HeldTech == tech) return;
            rp.Tool.Apply(false, false);
            rp.Tool = new ToolView();
            rp.HeldTech = tech;
            rp.LeftGrip = rp.RightGrip = null;
            int revision = ++rp.GripRevision;

            if (rp.HeldModel != null)
            {
                rp.HeldModel.SetActive(false);
                Destroy(rp.HeldModel);
                rp.HeldModel = null;
            }
            if (string.IsNullOrEmpty(tech)) return;

            TechType tt;
            try { tt = (TechType)Enum.Parse(typeof(TechType), tech); }
            catch { return; }

            UWE.CoroutineHost.StartCoroutine(LoadHeldModel(rp, tt, tech, revision));
        }

        private System.Collections.IEnumerator LoadHeldModel(RemotePlayers.RemotePlayer rp, TechType tt, string tech, int revision)
        {
            TaskResult<GameObject> result = new TaskResult<GameObject>();
            yield return CraftData.InstantiateFromPrefabAsync(tt, result, false);

            GameObject go = null;
            try { go = result.Get(); } catch { }
            if (go == null)
            {
                if (rp.GripRevision == revision) rp.HeldTech = null;
                yield break;
            }
            if (rp.Go == null || rp.GripRevision != revision) { go.SetActive(false); Destroy(go); yield break; }

            try
            {
                // 这个 prefab 是"世界里的拾取物"版本 —— 带 Rigidbody 会往下掉，删掉它
                foreach (Rigidbody rb in go.GetComponentsInChildren<Rigidbody>(true)) Destroy(rb);
                foreach (Collider c in go.GetComponentsInChildren<Collider>(true)) Destroy(c);

                Transform socket = FindHandSocket(rp.Go);
                if (socket == null) { rp.HeldTech = null; Destroy(go); yield break; }
                var tool = go.GetComponent<PlayerTool>();
                if (tool != null && tool.leftHandIKTarget != null && tool.leftHandIKTarget.IsChildOf(go.transform))
                    rp.LeftGrip = tool.leftHandIKTarget;
                if (tt == TechType.Seaglide)
                {
                    foreach (var part in go.GetComponentsInChildren<Transform>(true))
                    {
                        if (part.name == "left_hand_grip") rp.LeftGrip = part;
                        if (part.name == "right_hand_grip") rp.RightGrip = part;
                    }
                }
                if (rp.LeftGrip != null && rp.RightGrip != null)
                {
                    // The Seaglide plug is plugIntoCamera, not a wrist mount.
                    // Keep its grip plane horizontal in the avatar's yaw frame.
                    go.transform.SetParent(rp.Go.transform, false);
                    go.transform.localPosition = new Vector3(0f, -0.39f, 0.38f);
                    go.transform.localRotation = Quaternion.identity;
                    go.transform.localScale = Vector3.one * 0.85f;
                }
                else
                {
                    rp.RightGrip = null;
                    var plug = go.GetComponent<ModelPlug>();
                    if (plug != null) ModelPlug.PlugIntoSocket(plug, socket);
                    if (go.transform.parent != socket) go.transform.SetParent(socket, true);
                }
                rp.Tool.Bind(tool);
                foreach (MonoBehaviour mb in go.GetComponentsInChildren<MonoBehaviour>(true))
                    if (mb != rp.Tool.Fx) Destroy(mb);
                rp.HeldModel = go;
            }
            catch (Exception e)
            {
                Log.LogWarning("BZM: 手持模型挂接失败: " + e.Message);
                Destroy(go);
            }
        }

        internal static Transform FindHandSocket(GameObject clone)
        {
            if (Player.main == null || Player.main.socketRightHand == null) return null;
            string nm = Player.main.socketRightHand.name;
            foreach (Transform t in clone.GetComponentsInChildren<Transform>(true))
            {
                if (t.name == nm) return t;
            }
            return null;
        }

        internal void OnAnim(NetMessage msg)
        {
            if (!CanShowPlayers) return;
            if (msg.Args.Length < 2)
            {
                return;
            }

            int id = msg.IntArg(0);
            if (_net != null && id == _net.PlayerId)
            {
                return;
            }

            string trigger = msg.Arg(1);
            if (ReceiveAnimation(id, trigger)) return;
            if (trigger.StartsWith("#act1:", StringComparison.Ordinal))
            {
                if (int.TryParse(trigger.Substring(6), out int action) && Peers.Active.TryGetValue(id, out var person))
                    ApplyGesture(person, (Gesture)action);
                return;
            }
            if (trigger.StartsWith("#tool1:", StringComparison.Ordinal))
            {
                if (Peers.Active.TryGetValue(id, out var person))
                {
                    person.Effect = trigger.Substring(7);
                    person.EffectUntil = Time.unscaledTime + 1.5f;
                }
                return;
            }
            if (msg.Args.Length == 2 && trigger.StartsWith(MachinePrefix, StringComparison.Ordinal))
            {
                ReceiveMachine(id, trigger.Substring(MachinePrefix.Length));
                return;
            }
            if (trigger.StartsWith("#trigger:", StringComparison.Ordinal))
            {
                if (int.TryParse(trigger.Substring(9), NumberStyles.Integer, CultureInfo.InvariantCulture, out int hash)
                    && Peers.Active.TryGetValue(id, out var actor)) ApplyPlayerTrigger(actor, hash);
                return;
            }
            if (trigger == "#swipe1" || trigger == "#swipe2")
            {
                if (Peers.Active.TryGetValue(id, out var wielder))
                    PlaySwipe(wielder, trigger == "#swipe1" ? SwipeA : SwipeB);
                return;
            }
            if (trigger.StartsWith("#grip:", StringComparison.Ordinal))
            {
                string held = trigger.Substring(6);
                if (Peers.Active.TryGetValue(id, out var wielder) && wielder.Go != null)
                    AttachHeldModel(wielder, held);
                else Peers.BufferHand(id, held);
            }
            RemotePlayers.RemotePlayer rp;
            if (Peers.Active.TryGetValue(id, out rp) && rp.Go != null && rp.Animator != null)
            {
                bool first = !rp.GotAnim;
                ApplyAnimValues(rp, msg.Args, 1);
                if (first)
                {
                    Log.LogInfo("BZM: 收到 id=" + id + " 的 ANIM 参数 " + (msg.Args.Length - 1)
                        + " 个 → 用发送者的动画状态");
                }
            }
            else
            {
                Peers.BufferAnimation(id, msg.Args);
            }
        }

        /// <summary>把 "name=value" 列表套到某个远程玩家的 Animator 上（按参数类型解析）。</summary>
        internal static void ApplyAnimValues(RemotePlayers.RemotePlayer rp, string[] args, int start)
        {
            if (rp.ParamTypes == null)
            {
                rp.ParamTypes = new Dictionary<string, AnimatorControllerParameterType>();
                AnimatorControllerParameter[] ps = rp.Animator.parameters;
                for (int i = 0; i < ps.Length; i++)
                {
                    rp.ParamTypes[ps[i].name] = ps[i].type;
                }
            }

            for (int i = start; i < args.Length; i++)
            {
                string s = args[i];
                int eq = s.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                string name = s.Substring(0, eq);
                string val = s.Substring(eq + 1);

                AnimatorControllerParameterType type;
                if (!rp.ParamTypes.TryGetValue(name, out type))
                {
                    continue;   // 不是这个动画器的参数
                }

                switch (type)
                {
                    case AnimatorControllerParameterType.Float:
                        float f;
                        if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out f))
                        {
                            if (float.IsNaN(f) || float.IsInfinity(f)) continue;
                            if (name == "move_speed" || name == "move_speed_x" || name == "move_speed_y"
                                || name == "move_speed_z" || name == "view_yaw" || name == "view_pitch" || name == "view_turn")
                            {
                                int hash = Animator.StringToHash(name);
                                if (!rp.Motion.ContainsKey(hash)) rp.Animator.SetFloat(hash, f);
                                rp.Motion[hash] = f;
                            }
                            else rp.Animator.SetFloat(name, f);
                        }
                        break;
                    case AnimatorControllerParameterType.Int:
                        int n;
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                        {
                            rp.Animator.SetInteger(name, n);
                        }
                        break;
                    case AnimatorControllerParameterType.Bool:
                        bool bv = val == "1";
                        if (name == "using_tool" || name == "using_tool_alt")
                        {

                            if (bv)
                            {
                                rp.DeferredFalse.Remove(name);
                                rp.PulseTrueFrame[name] = Time.frameCount;
                            }
                            else
                            {
                                int tf;
                                // 同一帧就收到 true→false：先压到下一帧，别让动画器白等
                                if (rp.PulseTrueFrame.TryGetValue(name, out tf) && tf == Time.frameCount)
                                {
                                    if (!rp.DeferredFalse.Contains(name)) rp.DeferredFalse.Add(name);
                                    break;
                                }
                            }
                        }
                        rp.Animator.SetBool(name, bv);
                        break;
                }
            }

            rp.GotAnim = true;
        }

        internal static void BlendMotion(RemotePlayers.RemotePlayer actor)
        {
            var animator = actor.Animator;
            if (animator == null) return;
            float blend = 1f - Mathf.Exp(-Time.unscaledDeltaTime * 32f);
            foreach (var pair in actor.Motion)
            {
                float value = Mathf.Lerp(animator.GetFloat(pair.Key), pair.Value, blend);
                animator.SetFloat(pair.Key, Mathf.Abs(value - pair.Value) < 0.005f ? pair.Value : value);
            }
        }
    }
}
