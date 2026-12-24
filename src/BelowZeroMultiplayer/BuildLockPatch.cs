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

namespace BelowZeroMultiplayer
{
    /// <summary>同一辆海蛟号只允许一个人驾驶（按 uid 判断，不是全局）：
    /// 别人正开着这辆（他的 ENT 在发这个 uid）→ 本地点方向盘直接不处理，并提示。</summary>
    [HarmonyPatch(typeof(SeaTruckMotor), "OnClickSteeringWheel")]
    public static class SeatruckPilotLockPatch
    {
        static bool Prefix(SeaTruckMotor __instance)
        {
            if (__instance == null || __instance.truckSegment == null) return true;
            return Plugin.AllowVehiclePiloting(Plugin.UidOf(__instance.truckSegment.transform));
        }
    }

    /// <summary>海虾号：同一辆只能一个人坐进驾驶座。</summary>
    [HarmonyPatch(typeof(Exosuit), "EnterVehicle")]
    public static class ExosuitPilotLockPatch
    {
        static bool Prefix(Exosuit __instance, Player player)
        {
            if (__instance == null) return true;
            if (player != null && player != Player.main) return true;   // 只拦本地玩家
            return Plugin.AllowVehiclePiloting(Plugin.UidOf(__instance.transform));
        }
    }

    /// <summary>雪狐号（Hoverbike）：同一辆只能一个人骑。</summary>
    [HarmonyPatch(typeof(Hoverbike), "EnterVehicle")]
    public static class HoverbikePilotLockPatch
    {
        static bool Prefix(Hoverbike __instance)
        {
            return Plugin.AllowVehiclePiloting(Plugin.UidOf(__instance.transform));
        }
    }
}
