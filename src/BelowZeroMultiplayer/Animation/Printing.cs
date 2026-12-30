using UnityEngine;

namespace BelowZeroMultiplayer
{
    public partial class Plugin
    {
        // A separate visual root owns the asynchronous model and all its materials.
        // Never borrow the native ghost: durable restore can reset it mid-print.
        private sealed class PrintView : BuildView
        {
            private readonly GhostCrafter printer;
            internal CrafterGhostModel Ghost;
            private bool beams, fitted;
            private MeshRenderer left, right;
            private static MeshRenderer Beam(GameObject emitter)
            {
                if (emitter == null) return null;
                var mesh = emitter.GetComponent<MeshFilter>();
                var source = emitter.GetComponent<MeshRenderer>();
                if (source == null || mesh == null) return null;
                var copy = new GameObject("BZM laser");
                copy.transform.SetParent(emitter.transform, false);
                copy.AddComponent<MeshFilter>().sharedMesh = mesh.sharedMesh;
                var renderer = copy.AddComponent<MeshRenderer>();
                renderer.sharedMaterials = source.sharedMaterials;
                return renderer;
            }

            private void FitPrintRange()
            {
                if (Ghost.transform.childCount == 0) return;
                fitted = true;
                var vfx = Ghost.GetComponentInChildren<VFXFabricating>();
                if (vfx == null) return;
                // A thin horizontal blade may occupy only the upper half of the
                // stock build range. Use this preview's actual visible bounds.
                float lo = float.PositiveInfinity, hi = float.NegativeInfinity;
                foreach (var r in vfx.GetComponentsInChildren<Renderer>())
                {
                    if (!r.enabled || !(r is MeshRenderer || r is SkinnedMeshRenderer)) continue;
                    lo = Mathf.Min(lo, r.bounds.min.y);
                    hi = Mathf.Max(hi, r.bounds.max.y);
                }
                if (hi - lo < .001f) return;
                vfx.localMinY = lo - vfx.transform.position.y;
                vfx.localMaxY = hi - vfx.transform.position.y;
            }
            internal PrintView(GhostCrafter target) { printer = target; }

            internal override bool Show(float progress)
            {
                if (printer == null || !printer.gameObject.activeInHierarchy || printer.ghost == null
                    || printer.ghost.itemSpawnPoint == null) return false;
                if (Ghost == null)
                {
                    var root = new GameObject("BZM print preview");
                    root.transform.SetParent(printer.ghost.itemSpawnPoint, false);
                    Ghost = root.AddComponent<CrafterGhostModel>();
                    Ghost.itemSpawnPoint = root.transform;
                    Ghost._EmissiveTex = printer.ghost._EmissiveTex;
                    Ghost._NoiseTex = printer.ghost._NoiseTex;
                    Ghost.UpdateModel(Product);
                }
                if (!fitted) FitPrintRange();
                Ghost.UpdateProgress(progress);
                bool working = progress > 0 && progress < 1;
                if (working != beams) SetBeams(working);
                if (working && printer is Fabricator fabricator)
                    Shader.SetGlobalFloat(ShaderPropertyID._FabricatorPosY,
                        Mathf.Min(Ghost.transform.position.y, fabricator.leftBeam.transform.position.y) + .03f);
                return true;
            }

            private void SetBeams(bool on)
            {
                beams = on;
                if (printer == null || (bool)CraftWorking.GetValue(printer)) return;
                if (printer is Workbench w)
                {
                    foreach (var beam in w.fxLaserBeam)
                        if (beam != null) beam.SetActive(on);
                    if (w.workingLight != null) w.workingLight.SetActive(on);
                }
                if (printer is Fabricator f)
                {
                    if (on && left == null) left = Beam(f.leftBeam);
                    if (on && right == null) right = Beam(f.rightBeam);
                    if (left != null) left.enabled = on;
                    if (right != null) right.enabled = on;
                    if (f.fabLight != null) f.fabLight.enabled = on;
                }
            }

            internal override void Clear()
            {
                if (beams) SetBeams(false);
                if (left != null) Destroy(left.gameObject);
                if (right != null) Destroy(right.gameObject);
                if (Ghost == null) return;
                Ghost.gameObject.SetActive(false);
                Ghost.StopAllCoroutines();
                Ghost.UpdateModel(TechType.None);
                Destroy(Ghost.gameObject);
            }
        }
    }
}
