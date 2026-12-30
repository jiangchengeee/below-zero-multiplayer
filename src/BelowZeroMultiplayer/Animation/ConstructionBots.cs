using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    public partial class Plugin
    {
        // The normal constructor takes a pickup lock, moves rigidbodies and
        // expects a native completion event. Only its visual paths are needed.
        private sealed class BotView
        {
            private readonly Vector3[] route;
            private readonly Vector3[] points;
            private readonly Transform model;
            private readonly LineRenderer beam;
            private readonly Vector3 nozzle;

            internal BotView(Transform root, Vector3[] path, Vector3[] targets, ConstructorBuildBot bot)
            {
                route = path;
                points = targets;
                model = new GameObject("Construction bot").transform;
                model.SetParent(root,false);
                foreach (var r in bot.GetComponentsInChildren<Renderer>(true))
                    CopyMesh(model, bot.transform, r);
                beam = model.gameObject.AddComponent<LineRenderer>();
                beam.sharedMaterial = bot.beamMaterial;
                beam.positionCount = 2;
                beam.startWidth = .08f;
                beam.endWidth = .4f;
                beam.startColor = Color.cyan;
                beam.endColor = new Color(.2f,1f,1f,0f);
                beam.enabled = false;
                nozzle = bot.beamOrigin == null ? Vector3.zero : bot.transform.InverseTransformPoint(bot.beamOrigin.position);
            }

            internal void Update(float progress)
            {
                float index = progress * (route.Length-1);
                int i = (int)index;
                Vector3 p = Vector3.Lerp(route[i],route[Mathf.Min(i+1,route.Length-1)],index-i);
                model.localPosition = p;
                Vector3 aim = points[0];
                foreach (var point in points)
                    if ((point-p).sqrMagnitude < (aim-p).sqrMagnitude) aim = point;
                if ((aim-p).sqrMagnitude > .001f) model.localRotation = Quaternion.LookRotation(aim-p);
                beam.enabled = progress > 0 && progress < 1 && (aim-p).sqrMagnitude < 64f;
                beam.SetPosition(0, model.TransformPoint(nozzle));
                beam.SetPosition(1, model.parent.TransformPoint(aim));
            }
        }

        private static MeshRenderer CopyMesh(Transform parent, Transform origin, Renderer source)
        {
            if (!source.enabled || !(source is MeshRenderer || source is SkinnedMeshRenderer)) return null;
            for (Transform t=source.transform; t!=null && t!=origin; t=t.parent)
                if (!t.gameObject.activeSelf) return null;
            var mesh = source is SkinnedMeshRenderer skinned ? skinned.sharedMesh : source.GetComponent<MeshFilter>()?.sharedMesh;
            if (mesh == null) return null;
            var child = new GameObject("mesh").transform;
            child.SetParent(parent,false);
            child.localPosition = origin.InverseTransformPoint(source.transform.position);
            child.localRotation = Quaternion.Inverse(origin.rotation) * source.transform.rotation;
            child.localScale = source.transform.lossyScale;
            child.gameObject.AddComponent<MeshFilter>().sharedMesh = mesh;
            var r = child.gameObject.AddComponent<MeshRenderer>();
            r.sharedMaterials = source.sharedMaterials;
            return r;
        }

        private sealed partial class AssemblyView
        {
            private GameObject fleet;
            internal readonly List<BotView> Bots = new List<BotView>();

            private IEnumerator LoadBots(GameObject prefab)
            {
                var paths = prefab.GetComponentsInChildren<BuildBotPath>(true);
                var targets = prefab.GetComponentInChildren<BuildBotBeamPoints>(true);
                if (paths.Length == 0 || targets == null || targets.beamPoints == null) yield break;
                Vector3[] Read(Transform[] points)
                {
                    var list = new List<Vector3>();
                    foreach (var pt in points)
                        if (pt != null) list.Add(prefab.transform.InverseTransformPoint(pt.position));
                    return list.ToArray();
                }
                var points = Read(targets.beamPoints);
                if (points.Length == 0) yield break;
                var request = CraftData.GetPrefabForTechTypeAsync(TechType.Constructor, verbose:false);
                yield return request;
                if (closed || prefab == null) yield break;
                var bay = request.GetResult()?.GetComponentInChildren<Constructor>(true);
                if (bay == null || bay.buildBotPrefab == null || bay.deployedRestPositions == null) yield break;
                var bot = bay.buildBotPrefab.GetComponent<ConstructorBuildBot>();
                if (bot == null) yield break;
                fleet = new GameObject("BZM construction bots");
                fleet.transform.SetPositionAndRotation(position,rotation);
                for (int i = 0; i < bay.deployedRestPositions.Length; i++)
                {
                    var path = paths[i % paths.Length];
                    if (path == null || path.points == null) continue;
                    var route = Read(path.points);
                    if (route.Length > 0) Bots.Add(new BotView(fleet.transform, route, points, bot));
                }
            }
        }
    }
}
