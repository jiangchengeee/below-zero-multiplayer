using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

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
    /// <summary>
    /// Only the native undock lifecycle may turn a previously attached
    /// vehicle into an idle gravity body. A transient docking-reference loss
    /// must not let it drift away.
    /// </summary>
    [HarmonyPatch(typeof(Dockable), "OnUndockingComplete")]
    internal static class DockableUndockBoundaryPatch
    {
        static void Postfix(Dockable __instance)
        {
            WorldState.VehicleLocalPhysicsGate
                .NotifyIntentionalUndock(__instance);
        }
    }

    /// <summary>
    /// SeaTruckDockingBay's explicit eject/enter hand actions bypass
    /// OnUndockingComplete. Mark only those user actions as intentional.
    /// Generic SetDocked(null) also happens during load and must not make a
    /// persisted docked vehicle fall.
    /// </summary>
    internal static class SeaTruckDockActionBoundary
    {
        private static readonly FieldInfo DockedObject =
            AccessTools.Field(
                typeof(SeaTruckDockingBay), "dockedObject");

        public static void Mark(SeaTruckDockingBay bay)
        {
            if (bay == null || DockedObject == null) return;
            Dockable dockable = DockedObject.GetValue(bay) as Dockable;
            if (dockable != null)
                WorldState.VehicleLocalPhysicsGate
                    .NotifyIntentionalUndock(dockable);
        }
    }

    [HarmonyPatch(typeof(SeaTruckDockingBay), "OnClickEjectDocked")]
    internal static class SeaTruckDockEjectBoundaryPatch
    {
        static void Prefix(SeaTruckDockingBay __instance)
        {
            SeaTruckDockActionBoundary.Mark(__instance);
        }
    }

    [HarmonyPatch(typeof(SeaTruckDockingBay), "OnClickExosuit")]
    internal static class SeaTruckDockEnterBoundaryPatch
    {
        static void Prefix(SeaTruckDockingBay __instance)
        {
            SeaTruckDockActionBoundary.Mark(__instance);
        }
    }
}

namespace BelowZeroMultiplayer
{
    internal static class VehicleEntryPatchSupport
    {
        private static float _lastDeniedAt = -999f;

        public static void InvokeOriginal(
            MethodBase original, object instance, object[] arguments)
        {
            if (original == null) return;
            try
            {
                original.Invoke(instance, arguments);
            }
            catch (TargetInvocationException e)
            {
                Exception root = e.InnerException ?? e;
                Plugin.Log.LogError("BZM-VEH 驾驶入口执行失败: " + root);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("BZM-VEH 驾驶入口调用失败: " + e);
            }
        }

        public static void ShowDenied(string uid, string reason)
        {
            string normalized = reason ?? "";
            string message;
            if (normalized == "busy")
                message = Loc.T(
                    "对方正在驾驶这辆载具，等他下来你再开",
                    "Someone else is piloting this vehicle — wait for them to get out");
            else if (normalized == "restore_not_ready"
                || normalized == "timeout")
                message = Loc.T(
                    "世界还在同步，请稍后再试",
                    "The world is still syncing — try again in a moment");
            else
                message = Loc.T(
                    "暂时无法取得这辆载具的驾驶权",
                    "Could not acquire control of this vehicle");

            Plugin.Log.LogInfo("BZM-VEH 拒绝驾驶 uid=" + uid
                + " reason=" + normalized);
            if (Time.unscaledTime - _lastDeniedAt < 1f) return;
            _lastDeniedAt = Time.unscaledTime;
            ErrorMessage.AddMessage(message);
        }
    }

    /// <summary>海蛟号：服务器批准独占驾驶权后，才执行原版“点方向盘”。</summary>
    [HarmonyPatch(typeof(SeaTruckMotor), "OnClickSteeringWheel")]
    public static class SeatruckPilotLockPatch
    {
        private static bool _resume;

        static bool Prefix(
            SeaTruckMotor __instance,
            HandTargetEventData eventData,
            MethodBase __originalMethod)
        {
            if (_resume || __instance == null || __instance.truckSegment == null)
                return true;
            string uid = Plugin.UidOf(__instance.truckSegment.transform);
            if (string.IsNullOrEmpty(uid)) return true;
            object[] arguments = new object[] { eventData };
            return Plugin.RequestVehicleEntry(uid,
                delegate
                {
                    _resume = true;
                    try
                    {
                        VehicleEntryPatchSupport.InvokeOriginal(
                            __originalMethod, __instance, arguments);
                    }
                    finally { _resume = false; }
                },
                delegate(string reason)
                {
                    VehicleEntryPatchSupport.ShowDenied(uid, reason);
                });
        }
    }

    /// <summary>海虾号：独占申请通过后才执行原版 EnterVehicle。</summary>
    [HarmonyPatch(typeof(Exosuit), "EnterVehicle")]
    public static class ExosuitPilotLockPatch
    {
        private static bool _resume;

        static bool Prefix(
            Exosuit __instance,
            Player player,
            bool teleport,
            bool playEnterAnimation,
            MethodBase __originalMethod)
        {
            if (_resume || __instance == null) return true;
            if (player != null && player != Player.main) return true;   // 只拦本地玩家
            string uid = Plugin.UidOf(__instance.transform);
            if (string.IsNullOrEmpty(uid)) return true;
            object[] arguments = new object[]
            {
                player, teleport, playEnterAnimation,
            };
            return Plugin.RequestVehicleEntry(uid,
                delegate
                {
                    _resume = true;
                    try
                    {
                        VehicleEntryPatchSupport.InvokeOriginal(
                            __originalMethod, __instance, arguments);
                    }
                    finally { _resume = false; }
                },
                delegate(string reason)
                {
                    VehicleEntryPatchSupport.ShowDenied(uid, reason);
                });
        }
    }

    /// <summary>雪狐号：独占申请通过后才执行原版 EnterVehicle。</summary>
    [HarmonyPatch(typeof(Hoverbike), "EnterVehicle")]
    public static class HoverbikePilotLockPatch
    {
        private static bool _resume;

        static bool Prefix(
            Hoverbike __instance, MethodBase __originalMethod)
        {
            if (_resume || __instance == null) return true;
            string uid = Plugin.UidOf(__instance.transform);
            if (string.IsNullOrEmpty(uid)) return true;
            object[] arguments = new object[0];
            return Plugin.RequestVehicleEntry(uid,
                delegate
                {
                    _resume = true;
                    try
                    {
                        VehicleEntryPatchSupport.InvokeOriginal(
                            __originalMethod, __instance, arguments);
                    }
                    finally { _resume = false; }
                },
                delegate(string reason)
                {
                    VehicleEntryPatchSupport.ShowDenied(uid, reason);
                });
        }
    }
}
