using System;
using System.Globalization;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    // Immutable after publication. The sender never reads Unity components.
    internal struct PlayerPose
    {
        internal Vector3 World, Local;
        internal float Yaw, LocalYaw;
        internal string Cabin;
        internal bool Pilot;
        internal double Captured;

        private static string Number(float value) =>
            value.ToString("0.###", CultureInfo.InvariantCulture);

        internal string[] Args(int id)
        {
            string[] args = new string[Cabin == null ? 5 : 11];
            args[0] = id.ToString(CultureInfo.InvariantCulture);
            args[1] = Number(World.x);
            args[2] = Number(World.y);
            args[3] = Number(World.z);
            args[4] = Number(Yaw);
            if (Cabin != null)
            {
                args[5] = Cabin;
                args[6] = Number(Local.x);
                args[7] = Number(Local.y);
                args[8] = Number(Local.z);
                args[9] = Number(LocalYaw);
                args[10] = Pilot ? "1" : "0";
            }
            return args;
        }

        internal static PlayerPose FromMessage(NetMessage msg, Vector3 world, float yaw)
        {
            PlayerPose pose = new PlayerPose { World = world, Yaw = yaw };
            if (msg.Args.Length != 11 || string.IsNullOrEmpty(msg.Arg(5))) return pose;
            float x, y, z, heading;
            if (Read(msg.Arg(6), out x) && Read(msg.Arg(7), out y)
                && Read(msg.Arg(8), out z) && Read(msg.Arg(9), out heading))
            {
                pose.Cabin = msg.Arg(5);
                pose.Local = new Vector3(x, y, z);
                pose.LocalYaw = heading;
                pose.Pilot = msg.Arg(10) == "1";
            }
            return pose;
        }

        private static bool Read(string value, out float result) =>
            float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result)
            && !float.IsNaN(result) && !float.IsInfinity(result);
    }

    public partial class Plugin
    {
        internal static SeaTruckSegment LocalCabin()
        {
            Player player = Player.main;
            if (player == null) return null;
            // EnterInterior records the first segment. GetPlayer can be set
            // on several linked modules and is not a unique frame of reference.
            SeaTruckSegment segment = player.currentInterior as SeaTruckSegment;
            return segment != null ? RespawnPoints.SeatruckFirstSegment(segment) : null;
        }

        internal static PlayerPose CapturePose(Vector3 pos, float yaw)
        {
            PlayerPose pose = new PlayerPose { World = pos, Yaw = yaw, Captured = MotionTiming.Now };
            SeaTruckSegment cabin = LocalCabin();
            if (cabin == null) return pose;
            string uid = UidOf(cabin.transform);
            if (string.IsNullOrEmpty(uid)) return pose;
            pose.Cabin = uid;
            pose.Local = cabin.transform.InverseTransformPoint(pos);
            pose.LocalYaw = Mathf.DeltaAngle(cabin.transform.eulerAngles.y, yaw);
            pose.Pilot = Player.main.inSeatruckPilotingChair && cabin.motor != null && cabin.motor.IsPiloted();
            return pose;
        }

        // Vanilla normally has no walking passenger when a moving train tips
        // past its standing limit. Keep an idle passenger in the cabin frame.
        // Movement, jumping and hatch interactions must remain available.
        [HarmonyLib.HarmonyPatch(typeof(GroundMotor), nameof(GroundMotor.UpdateMove))]
        private static class SteepCabinPassenger
        {
            private static bool Prefix(GroundMotor __instance, ref Vector3 __result)
            {
                var player = Player.main;
                if (player == null || player.groundMotor != __instance || player.inSeatruckPilotingChair
                    || !(player.currentInterior is SeaTruckSegment) || _instance == null
                    || !_instance.IsPersistentWorldSession || !_instance.IsWorldGameplayReady
                    || _instance._net == null || !_instance._net.Connected) return true;
                var cab = LocalCabin();
                if (cab == null || !cab.isMainCab || cab.isDocked || cab.IsWalkable()
                    || player.IsUnderwater() || __instance.jumping.jumping
                    || GameInput.GetButtonHeld(GameInput.Button.Jump)
                    || GameInput.GetMoveDirection().sqrMagnitude > 0.0001f) return true;
                __instance.OnTeleport();
                __instance.SetVelocity(Vector3.zero);
                __result = Vector3.zero;
                return false;
            }
        }

        // Both live ENT and durable catch-up move the same train. Carry only
        // the occupant of that exact train, preserving any walking this frame.
        internal static void ApplyNetworkPose(Transform target, Vector3 pos, Quaternion rot)
        {
            // Live packets and delayed restore snapshots must never move a
            // linked child independently of its physical parent.
            var segment = target.GetComponent<SeaTruckSegment>();
            if (segment != null && segment.isFrontConnected) return;
            SeaTruckSegment cabin = LocalCabin();
            Player player = Player.main;
            bool carry = cabin != null && cabin.transform == target
                && !player.inSeatruckPilotingChair && !player.transform.IsChildOf(target);
            Vector3 relative = carry ? target.InverseTransformPoint(player.transform.position) : Vector3.zero;
            Quaternion previous = target.rotation;
            target.SetPositionAndRotation(pos, rot);
            if (!carry) return;
            Vector3 next = target.TransformPoint(relative);
            float turn = Mathf.DeltaAngle(previous.eulerAngles.y, rot.eulerAngles.y);
            if ((next - player.transform.position).sqrMagnitude > 0.00000001f || Mathf.Abs(turn) > 0.001f)
            {
                player.SetPosition(next, Quaternion.AngleAxis(turn, Vector3.up) * player.transform.rotation);
                // GroundMotor will otherwise apply the same platform delta
                // again at the next movement tick, including its yaw.
                var platform = player.groundMotor?.movingPlatform;
                if (platform != null && platform.activePlatform != null
                    && platform.activePlatform.IsChildOf(target))
                {
                    Transform floor = platform.activePlatform;
                    platform.activeGlobalPoint = floor.TransformPoint(platform.activeLocalPoint);
                    platform.activeGlobalRotation = floor.rotation * platform.activeLocalRotation;
                    platform.lastMatrix = floor.localToWorldMatrix;
                    platform.platformVelocity = Vector3.zero;
                }
            }
        }
    }
}
