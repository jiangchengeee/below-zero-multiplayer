using HarmonyLib;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// “同一时间只允许一个玩家建造” —— 对方正在建造（收到他的 BUILDING 脉冲）时，
    /// 本地建造枪的 HandleInput 直接不跑 → 按住建造键也不会有任何反应 / 不消耗资源。
    /// </summary>
    [HarmonyPatch(typeof(BuilderTool), "HandleInput")]
    public static class BuilderToolInputPatch
    {
        static bool Prefix()
        {
            return Plugin.AllowBuilderInput();
        }
    }

    /// <summary>Construct 真的推进了（返回 true）→ 记下“本地正在建造”的脉冲。</summary>
    [HarmonyPatch(typeof(Constructable), "Construct")]
    public static class ConstructPulsePatch
    {
        static void Postfix(bool __result)
        {
            if (__result) Plugin.NotifyLocalConstructing();
        }
    }
}
