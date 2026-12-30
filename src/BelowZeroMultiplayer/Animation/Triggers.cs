using HarmonyLib;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    // Never echo the remote clone, NPCs or equipment animators.
    [HarmonyPatch(typeof(Animator), nameof(Animator.SetTrigger), new[] { typeof(string) })]
    internal static class AnimTriggerPatchStr
    {
        private static void Postfix(Animator __instance, string __0)
        {
            if (!string.IsNullOrEmpty(__0) && Player.main != null && __instance == Player.main.playerAnimator)
                Plugin.QueuePlayerTrigger(Animator.StringToHash(__0));
        }
    }

    [HarmonyPatch(typeof(Animator), nameof(Animator.SetTrigger), new[] { typeof(int) })]
    internal static class AnimTriggerPatchInt
    {
        private static void Postfix(Animator __instance, int __0)
        {
            if (Player.main != null && __instance == Player.main.playerAnimator)
                Plugin.QueuePlayerTrigger(__0);
        }
    }
}
