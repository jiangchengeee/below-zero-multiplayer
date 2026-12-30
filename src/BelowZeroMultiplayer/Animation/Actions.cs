using HarmonyLib;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    public partial class Plugin
    {
        // One-shot gestures have no inventory or machine side effects.
        internal enum Gesture { None, Reach, Eat, Drink, Heal, Revive }
        internal static void Signal(Gesture action)
        {
            if (_instance != null && _instance.CanShowPlayers)
                _instance._net?.SendReliable("ANIM", "#act1:" + (int)action);
        }

        [HarmonyPatch(typeof(Survival), nameof(Survival.Eat))]
        private static class ConsumeAnimation
        {
            private static void Postfix(Survival __instance, GameObject __0, bool __result)
            {
                if (!__result || __0 == null || Player.main == null || __instance.gameObject != Player.main.gameObject) return;
                var food = __0.GetComponent<Eatable>();
                if (food != null) Signal(food.GetWaterValue() > food.GetFoodValue() ? Gesture.Drink : Gesture.Eat);
            }
        }

        [HarmonyPatch(typeof(Survival), nameof(Survival.Use))]
        private static class HealAnimation
        {
            private static void Postfix(GameObject __0, Inventory __1, bool __result)
            {
                if (__result && __1 == Inventory.main && __0 != null && CraftData.GetTechType(__0) == TechType.FirstAidKit)
                    Signal(Gesture.Heal);
            }
        }

        [HarmonyPatch(typeof(Player), nameof(Player.MovePlayerToRespawnPoint))]
        private static class ReviveAnimation
        {
            private static void Postfix(Player __instance, bool __0)
            {
                if (!__0 || __instance != Player.main) return;
                Signal(Gesture.Revive);
                _instance?.RequestFullAnimation();
            }
        }

        private static bool ApplyGesture(RemotePlayers.RemotePlayer actor, Gesture gesture)
        {
            if (gesture == Gesture.Revive)
            {
                actor.Motion.Clear();
                actor.Gesture = Gesture.None;
                actor.DeferredFalse.Clear();
                actor.PulseTrueFrame.Clear();
                if (actor.Animator != null) actor.Animator.Rebind();
                return true;
            }
            if (gesture < Gesture.Reach || gesture > Gesture.Heal || actor.Latest.Pilot) return false;
            actor.Gesture = gesture;
            actor.GestureAt = Time.unscaledTime;
            return true;
        }

        // Original inventory consumption has no third-person clip. Drive one
        // hand in avatar space and ease back to the current locomotion pose.
        private static bool PoseGesture(RemotePlayers.RemotePlayer actor)
        {
            var action = actor.Gesture;
            if (action == Gesture.None) return false;
            float t = (Time.unscaledTime - actor.GestureAt) / (action == Gesture.Reach ? .55f : 1.05f);
            if (t >= 1 || actor.Latest.Pilot || actor.LeftGrip != null || actor.HeldModel != null)
            {
                actor.Gesture = Gesture.None;
                return false;
            }
            if (actor.Reach == null)
            {
                actor.Reach = new GameObject("BZM hand target").transform;
                actor.Reach.SetParent(actor.Go.transform, false);
            }
            var target = actor.Reach;
            var ik = actor.IK;
            var head = ik.references.head;
            if (action == Gesture.Reach) target.localPosition = new Vector3(.19f,-.29f,.53f);
            else if (action == Gesture.Heal) target.localPosition = new Vector3(-.16f,-.34f,.18f);
            else if (head != null)
                target.position = head.position + actor.Go.transform.forward * .16f
                    + Vector3.up * (action == Gesture.Drink ? .015f : -.045f);
            else return false;
            ik.enabled = true;
            ik.solver.leftHandEffector.target = null;
            ik.solver.leftHandEffector.positionWeight = ik.solver.leftHandEffector.rotationWeight = 0;
            var hand = ik.solver.rightHandEffector;
            hand.target = target;
            hand.positionWeight = Mathf.SmoothStep(0, 1, Mathf.Min(t,1-t)*3);
            hand.rotationWeight = 0;
            ik.solver.IKPositionWeight = 1;
            return true;
        }
    }
}
