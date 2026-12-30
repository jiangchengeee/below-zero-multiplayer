using System;
using System.Text;
using UnityEngine;
using HarmonyLib;

namespace BelowZeroMultiplayer
{
    // Monotonic, process-local timings. No clock sync or wire changes.
    internal static class MotionTiming
    {
        internal enum Stage { Frame, Pump, Storage, Simulation, Durable, Private, Runtime, Other,
            SendGap, SendCost, PoseAge, EntQueue, PosQueue, VehicleBuffer, PlayerBuffer, SeatGrant,
            InputToSend, Physics, SeatQueue, Modules, Creatures, Machines, Count }

        private struct Bucket
        {
            internal int Count;
            internal double Sum, Max;
        }
        private static readonly Bucket[] Stats = new Bucket[(int)Stage.Count];
        private static double _frame, _lastSend, _report, _input;
        private static Vector3 _move;
        internal static double Now => Plugin.Clock.Elapsed.TotalSeconds;

        internal static double Record(Stage stage, double since)
        {
            double now = Now;
            if (since <= 0 || since > now) return now;
            double ms = (now - since) * 1000;
            lock (Stats)
            {
                ref Bucket b = ref Stats[(int)stage];
                b.Count++;
                b.Sum += ms;
                b.Max = Math.Max(b.Max, ms);
            }
            return now;
        }

        internal static void VehicleSent(double start)
        {
            Record(Stage.SendCost, start);
            if (start - _lastSend < 1) Record(Stage.SendGap, _lastSend);
            _lastSend = start;
            if (start - _input < 1) Record(Stage.InputToSend, _input);
            _input = 0;
        }

        internal static double BeginFrame(bool active)
        {
            double now = Now;
            if (!active)
            {
                _frame = 0;
                _report = now;
                return now;
            }
            if (_frame == 0) { lock (Stats) Array.Clear(Stats, 0, Stats.Length); }
            else Record(Stage.Frame, _frame);
            _frame = now;
            if (now - _report < 5) return now;
            _report = now;
            var text = new StringBuilder("BZM-TIMING ms(count/avg/max)");
            lock (Stats)
            {
                for (int i = 0; i < Stats.Length; i++)
                {
                    var b = Stats[i];
                    if (b.Count == 0) continue;
                    text.AppendFormat(System.Globalization.CultureInfo.InvariantCulture,
                        " {0}={1}/{2:F2}/{3:F2}", (Stage)i, b.Count, b.Sum / b.Count, b.Max);
                }
                Array.Clear(Stats, 0, Stats.Length);
            }
            Plugin.Log.LogInfo(text.ToString());
            return Now;
        }

        [HarmonyPatch(typeof(SeaTruckMotor), "FixedUpdate")]
        private static class PilotStep
        {
            private static void Prefix(SeaTruckMotor __instance, out double __state)
            {
                __state = 0;
                if (_frame == 0 || !__instance.IsPiloted()) return;
                __state = Now;
                Vector3 move = GameInput.GetMoveDirection();
                if ((move - _move).sqrMagnitude > 0.01f)
                {
                    if (_input == 0 || __state - _input > 1) _input = __state;
                    _move = move;
                }
            }
            private static void Postfix(double __state)
            {
                if (__state > 0) Record(Stage.Physics, __state);
            }
        }
    }
}
