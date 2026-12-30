using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    public partial class Plugin
    {
        // Never run VFXConstructing.StartConstruction on a replica. Native completion
        // changes physics, broadcasts gameplay messages and applies splash impulses.
        private sealed partial class AssemblyView : BuildView
        {
            private string uid;
            internal GameObject preview;
            private VFXConstructing target;
            private Animator platform;
            private VFXOverlayMaterial outline;
            private readonly Dictionary<Renderer, Material[]> originals = new Dictionary<Renderer, Material[]>();
            internal readonly List<Material> Materials = new List<Material>();
            private bool loading, closed;
            private Vector3 position;
            private Quaternion rotation;

            internal static AssemblyView Create(string id, string[] fields)
            {
                var a = new float[7];
                for (int i = 0; i < a.Length; i++)
                    if (!float.TryParse(fields[4+i], NumberStyles.Float, Wire, out a[i])
                        || !(Mathf.Abs(a[i]) <= 5000f)) return null;
                var q = new Quaternion(a[3],a[4],a[5],a[6]);
                if (Mathf.Abs(Quaternion.Dot(q,q)-1) > .01f) return null;
                var p = new Vector3(a[0],a[1],a[2]);
                if ((p - Player.main.transform.position).sqrMagnitude > 250f * 250f) return null;
                return new AssemblyView { uid = id, position = p, rotation = q.normalized };
            }

            internal override bool Show(float progress)
            {
                if (target == null && UniqueIdentifier.TryGetIdentifier(uid, out var item) && item != null)
                {
                    var fx = item.GetComponentInChildren<VFXConstructing>();
                    if (fx == null || !fx.IsConstructed() || CraftData.GetTechType(item.gameObject) != Product
                        || (item.transform.position - position).sqrMagnitude > 100) return false;
                    ReleaseMeshes();
                    target = fx;
                    foreach (var r in fx.GetComponentsInChildren<Renderer>())
                        if (r.enabled && (r is MeshRenderer || r is SkinnedMeshRenderer)) Paint(r, fx);
                    Outline(fx.gameObject, fx);
                }
                if (!loading)
                {
                    loading = true;
                    if (Product == TechType.Hoverbike)
                    {
                        foreach (var pad in FindObjectsOfType<Hoverpad>())
                        {
                            if (pad.bikeSpawnPoint == null || pad.animator == null ||
                                (pad.bikeSpawnPoint.position - position).sqrMagnitude > .25f ||
                                pad.animator.GetBool("fabricate")) continue;
                            platform = pad.animator;
                            platform.SetBool("fabricate", true);
                            break;
                        }
                    }
                    _instance.StartCoroutine(LoadMeshes());
                }
                if (outline != null) outline.material.SetFloat(ShaderPropertyID._SubConstructProgress, progress);
                foreach (var bot in Bots) bot.Update(progress);
                foreach (var m in Materials)
                {
                    m.SetFloat(ShaderPropertyID._Built, progress);
                    m.SetFloat(ShaderPropertyID._SubConstructProgress, progress);
                }
                return true;
            }

            // Entity streaming can lag behind the animation. Copy render data only,
            // without instantiating any vehicle behaviours, IDs or colliders.
            private IEnumerator LoadMeshes()
            {
                var request = CraftData.GetPrefabForTechTypeAsync(Product, verbose: false);
                yield return request;
                if (closed) yield break;
                var prefab = request.GetResult();
                if (prefab == null) yield break;
                if (Product != TechType.Hoverbike) _instance.StartCoroutine(LoadBots(prefab));
                if (target != null) yield break;
                var fx = prefab.GetComponentInChildren<VFXConstructing>(true);
                if (fx == null) yield break;
                preview = new GameObject("BZM assembly preview");
                preview.transform.SetPositionAndRotation(position,rotation);
                foreach (var source in fx.GetComponentsInChildren<Renderer>(true))
                {
                    var r = CopyMesh(preview.transform, prefab.transform, source);
                    if (r != null) Paint(r, fx);
                }
                Outline(preview, fx);
            }

            private void Outline(GameObject root, VFXConstructing fx)
            {
                if (fx.ghostMaterial == null) return;
                outline = root.AddComponent<VFXOverlayMaterial>();
                outline.ApplyOverlay(fx.ghostMaterial, "BZM assembly", true);
            }

            private void Paint(Renderer renderer, VFXConstructing fx)
            {
                var slots = renderer.sharedMaterials;
                var before = (Material[])slots.Clone();
                bool changed = false;
                for (int i = 0; i < slots.Length; i++)
                {
                    var src = slots[i];
                    if (src == null || src.shader == null || src.shader.name != "MarmosetUBER") continue;
                    var m = slots[i] = new Material(src);
                    Materials.Add(m);
                    changed = true;
                    m.EnableKeyword("FX_BUILDING");
                    m.SetTexture(ShaderPropertyID._EmissiveTex, fx.alphaDetailTexture);
                    m.SetColor(ShaderPropertyID._BorderColor, fx.wireColor);
                    m.SetVector(ShaderPropertyID._BuildParams, new Vector4(.035f,.07f,.08f,-.12f));
                    m.SetFloat(ShaderPropertyID._Cutoff,.42f);
                    m.SetFloat(ShaderPropertyID._NoiseStr,1.9f);
                    m.SetFloat(ShaderPropertyID._NoiseThickness,.52f);
                    m.SetFloat(ShaderPropertyID._BuildLinear,0);
                    m.SetFloat(ShaderPropertyID._MyCullVariable,0);
                    m.SetFloat(ShaderPropertyID._Built,0);
                }
                if (!changed) return;
                originals[renderer] = before;
                renderer.sharedMaterials = slots;
            }

            private void ReleaseMeshes()
            {
                if (outline != null) outline.RemoveOverlay();
                if (preview != null) Destroy(preview);
                foreach (var pair in originals)
                {
                    if (pair.Key == null) continue;
                    var slots = pair.Key.sharedMaterials;
                    for (int i=0; i<slots.Length && i<pair.Value.Length; i++)
                        if (Materials.Contains(slots[i])) slots[i] = pair.Value[i];
                    pair.Key.sharedMaterials = slots;
                }
                originals.Clear();
                foreach (var m in Materials) Destroy(m);
                Materials.Clear();
            }

            internal override void Clear()
            {
                closed = true;
                if (platform != null) platform.SetBool("fabricate", false);
                if (fleet != null) Destroy(fleet);
                Bots.Clear();
                ReleaseMeshes();
            }
        }
    }
}
