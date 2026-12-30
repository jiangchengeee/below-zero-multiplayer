using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using BelowZeroMultiplayer.WorldState.Patches;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    public partial class Plugin
    {
        // Reliable starts, progress corrections and releases share one ordered channel.
        // Only native crafting events create sources. Rendering never calls Craft.
        private const string BuildPrefix = "#build1:";
        private sealed class BuildSource
        {
            internal GhostCrafter Printer;
            internal VFXConstructing Vehicle;
            internal TechType Product;
            internal float Delay;
            internal double Next;
            internal string Anchor;
        }

        private readonly Dictionary<string, BuildSource> _sources = new Dictionary<string, BuildSource>();
        private readonly Dictionary<string, BuildView> _builds = new Dictionary<string, BuildView>();
        private readonly List<string> _retired = new List<string>();
        private static readonly CultureInfo Wire = CultureInfo.InvariantCulture;

        private abstract class BuildView
        {
            internal int Sender;
            internal TechType Product;
            internal double Received;
            internal float Progress, Rate;
            internal abstract bool Show(float progress);
            internal abstract void Clear();
        }

        // The menu and direct recipes both pass through the accepted Craft call.
        internal static void ObservePrint(CrafterLogic logic)
        {
            if (_instance == null || !_instance.CanShowPlayers || logic == null) return;
            var printer = logic.GetComponentInParent<GhostCrafter>();
            if (printer == null) printer = logic.GetComponentInChildren<GhostCrafter>();
            if (printer == null || printer.ghost == null || printer.crafterLogic != logic) return;
            string key = MachineKey(printer);
            if (key == null || key.Length > 240) return;
            float delay = (float)AccessTools.Field(typeof(GhostCrafter), "spawnAnimationDelay").GetValue(printer);
            float duration = Mathf.Max(.1f, logic.timeCraftingEnd - logic.timeCraftingBegin - .1f);
            // Two recipes may complete and restart between consecutive Update ticks.
            // Separate even identical products so the previous coroutine cannot win.
            if (_instance._sources.ContainsKey(key))
                _instance._net.SendReliable("ANIM", BuildPrefix + key);
            _instance._sources[key] = new BuildSource { Printer = printer, Delay = Mathf.Clamp(delay/duration,0,.9f) };
        }

        private void ShowAssembly(string uid, TechType tech, VFXConstructing vfx, Transform root)
        {
            var p = root.position;
            var q = root.rotation;
            _sources["v" + uid] = new BuildSource
            {
                Vehicle = vfx, Product = tech,
                Anchor = FormattableString.Invariant($"|{p.x:R}|{p.y:R}|{p.z:R}|{q.x:R}|{q.y:R}|{q.z:R}|{q.w:R}")
            };
        }

        private void PublishBuild(string key, TechType type, float progress, float rate, string anchor = "")
        {
            _net.SendReliable("ANIM", FormattableString.Invariant(
                $"{BuildPrefix}{key}|{(int)type}|{Mathf.RoundToInt(progress * 10000)}|{Mathf.RoundToInt(rate * 10000)}{anchor}"));
        }

        private bool SampleBuild(string key, BuildSource src, double now)
        {
            float rate, progress;
            if (src.Printer != null && src.Printer.gameObject.activeInHierarchy && src.Printer.crafterLogic != null)
            {
                var logic = src.Printer.crafterLogic;
                if (BaseMachineActivity.IsRemote(logic)) return false;
                src.Product = logic.currentTechType;
                if (src.Product == TechType.None) return false;
                progress = Mathf.Clamp01((logic.progress - src.Delay) / (1f - src.Delay));
                rate = logic.progress < src.Delay ? 0 : 1f / Mathf.Max(.1f,
                    (logic.timeCraftingEnd - logic.timeCraftingBegin) * (1f - src.Delay));
            }
            else if (src.Vehicle != null && !src.Vehicle.IsConstructed())
            {
                progress = Mathf.Max(0f, src.Vehicle.constructed);
                rate = src.Vehicle.delay > 0 ? 0 : 1f / Mathf.Max(.1f, src.Vehicle.timeToConstruct);
            }
            else return false;
            if (now >= src.Next)
            {
                PublishBuild(key, src.Product, progress, rate, src.Anchor);
                src.Next = now + (progress >= 1 ? 1 : .25);
            }
            return true;
        }

        private bool ReceiveAnimation(int sender, string token)
        {
            if (!token.StartsWith(BuildPrefix, StringComparison.Ordinal)) return false;
            if (sender < 1 || token.Length > 410) return true;
            var fields = token.Substring(BuildPrefix.Length).Split('|');
            string key = fields[0];
            if (key.Length < 2 || key.Length > 240 || "fwpv".IndexOf(key[0]) < 0) return true;
            _builds.TryGetValue(key, out var view);
            if (view != null && view.Sender != sender) return true;
            if (fields.Length == 1)
            {
                view?.Clear();
                _builds.Remove(key);
                return true;
            }
            bool vehicle = key[0] == 'v';
            if (fields.Length != (vehicle ? 11 : 4) || !int.TryParse(fields[1], out var id)
                || !int.TryParse(fields[2], out var progress) || progress < 0 || progress > 10000
                || !int.TryParse(fields[3], out var rate) || rate < 0 || rate > 100000
                || id <= 0 || !Enum.IsDefined(typeof(TechType), (TechType)id)) return true;
            var type = (TechType)id;
            if (WorldState.VehicleConstruction.Supports(type) != vehicle || _sources.ContainsKey(key)) return true;
            if (view != null && view.Product != type)
            {
                view.Clear();
                _builds.Remove(key);
                view = null;
            }
            if (view == null)
            {
                if (_builds.Count >= 16) return true;
                if (vehicle) view = AssemblyView.Create(key.Substring(1), fields);
                else if (FindMachine(key) is GhostCrafter printer && printer.ghost != null)
                    view = new PrintView(printer);
                if (view == null) return true;
                view.Sender = sender;
                view.Product = type;
                _builds.Add(key, view);
            }
            view.Received = Clock.Elapsed.TotalSeconds;
            view.Progress = progress / 10000f;
            view.Rate = rate / 10000f;
            return true;
        }

        private void TickAnimations()
        {
            if (_sources.Count == 0 && _builds.Count == 0) return;
            bool live = CanShowPlayers && _net != null && _ui != null && _ui.InRoom;
            double now = Clock.Elapsed.TotalSeconds;
            _retired.Clear();
            foreach (var entry in _sources)
            {
                if (live && SampleBuild(entry.Key, entry.Value, now)) continue;
                if (live) _net.SendReliable("ANIM", BuildPrefix + entry.Key);
                _retired.Add(entry.Key);
            }
            foreach (string key in _retired) _sources.Remove(key);
            _retired.Clear();
            foreach (var entry in _builds)
            {
                var v = entry.Value;
                float age = (float)(now - v.Received);
                if (live && age < 2.5f && !_sources.ContainsKey(entry.Key)
                    && v.Show(Mathf.Clamp01(v.Progress + v.Rate * Mathf.Min(.35f, age)))) continue;
                v.Clear();
                _retired.Add(entry.Key);
            }
            foreach (string key in _retired) _builds.Remove(key);
        }
    }
}
