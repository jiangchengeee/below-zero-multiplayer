using HarmonyLib;

namespace BelowZeroMultiplayer
{
    /// <summary>拉“分离车厢”杆之前先看：这列海蛟号里还有别的玩家 → 不让拉。</summary>
    [HarmonyPatch(typeof(SeaTruckSegment), "OnClickDetachLever")]
    public static class SeatruckDetachLeverPatch
    {
        static bool Prefix(SeaTruckSegment __instance)
        {
            return Plugin.AllowSeatruckStructureChange(__instance);
        }
    }

    /// <summary>“引导车厢”（坐在车厢驾驶位）会立刻把它跟前车断开 —— 里面还有别人时禁止。
    /// 主舱（isMainCab）的驾驶是正常开车，不拦。</summary>
    [HarmonyPatch(typeof(SeaTruckMotor), "StartPiloting")]
    public static class SeatruckModulePilotPatch
    {
        static bool Prefix(SeaTruckMotor __instance)
        {
            if (__instance == null || __instance.truckSegment == null) return true;
            if (__instance.truckSegment.isMainCab) return true;
            return Plugin.AllowSeatruckStructureChange(__instance.truckSegment);
        }
    }

    /// <summary>车厢拼接/断开最终都走 SeaTruckConnection.SetConnectedTo —— 里还有人时不让改。
    /// （读档恢复连接时 _remoteTruckIn 是空的，所以不受影响）</summary>
    [HarmonyPatch(typeof(SeaTruckConnection), "SetConnectedTo")]
    public static class SeatruckConnectionChangePatch
    {
        static bool Prefix(SeaTruckConnection __instance)
        {
            if (__instance == null || __instance.truckSegment == null) return true;
            return Plugin.AllowSeatruckStructureChange(__instance.truckSegment);
        }
    }
}
