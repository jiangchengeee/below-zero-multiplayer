using HarmonyLib;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    public partial class Plugin
    {
        private static readonly System.Reflection.FieldInfo Welding = AccessTools.Field(typeof(Welder), "fxIsPlaying");
        private static readonly System.Reflection.FieldInfo Cutting = AccessTools.Field(typeof(LaserCutter), "fxIsPlaying");
        private string _lastEffect = "";
        private float _effectRefresh;

        private void SampleEffect()
        {
            var tool = Inventory.main?.GetHeldTool();
            string effect = tool is ScannerTool scanner && scanner.scanBeam != null && scanner.scanBeam.activeSelf ? "Scanner"
                : tool is Welder welder && (bool)Welding.GetValue(welder) ? "Welder"
                : tool is LaserCutter cutter && (bool)Cutting.GetValue(cutter) ? "LaserCutter" : "";
            if (effect == _lastEffect && (effect == "" || Time.unscaledTime < _effectRefresh)) return;
            _lastEffect = effect;
            _effectRefresh = Time.unscaledTime + .6f;
            _net.SendReliable("ANIM", "#tool1:" + effect);
        }

        internal sealed class ToolView
        {
            private GameObject beam;
            private Light light;
            internal VFXController Fx;
            private bool active;
#if BZM_E2E
            internal bool Visible => beam != null ? beam.activeInHierarchy : Fx != null &&
                System.Array.Exists(Fx.emitters, e => e != null && e.instanceGO != null && e.instanceGO.activeInHierarchy);
#endif

            internal void Bind(PlayerTool tool)
            {
                if (tool is ScannerTool scanner) beam = scanner.scanBeam;
                if (tool is Welder welder) Fx = welder.fxControl;
                if (tool is LaserCutter cutter) { Fx = cutter.fxControl; light = cutter.fxLight; }
                if (beam != null) beam.SetActive(false);
                if (light != null) light.enabled = false;
                if (Fx != null)
                    foreach (var emitter in Fx.emitters)
                        if (emitter != null) emitter.parented = true;
            }

            internal void Apply(bool on, bool underwater)
            {
                if (on == active) return;
                active = on;
                if (beam != null) beam.SetActive(on);
                if (light != null) light.enabled = on && MiscSettings.flashes;
                if (Fx == null) return;
                if (!on) { Fx.StopAndDestroy(0f); return; }
                int i = underwater ? 1 : 0;
                if (MiscSettings.flashes && Fx.emitters.Length > i) Fx.Play(i);
                if (light != null && Fx.emitters.Length > 3) Fx.Play(3);
            }
        }
    }
}
