using HarmonyLib;

namespace BelowZeroMultiplayer
{
    /// <summary>钩住 Animator.SetTrigger —— 把游戏用的一次性 Trigger 也发到对面。</summary>
    [HarmonyPatch(typeof(UnityEngine.Animator), "SetTrigger", new[] { typeof(string) })]
    public static class AnimTriggerPatchStr
    {
        static void Postfix(string name)
        {
            if (!string.IsNullOrEmpty(name)) Plugin.TriggerQueue.Enqueue(name);
        }
    }

    [HarmonyPatch(typeof(UnityEngine.Animator), "SetTrigger", new[] { typeof(int) })]
    public static class AnimTriggerPatchInt
    {
        static void Postfix(int id) { Plugin.TriggerQueue.Enqueue("#" + id); }
    }
}
