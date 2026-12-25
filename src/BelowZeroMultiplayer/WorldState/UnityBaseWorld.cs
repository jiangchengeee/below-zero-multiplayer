using System;
using System.Collections.Generic;
using System.Reflection;
using BelowZeroMultiplayer.WorldSync.Core;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Unity adapter for stable base-grid cells. It only reads fields and
    /// applies already-merged deltas; conflict and persistence policy stays on
    /// the server.
    /// </summary>
    internal sealed class UnityBaseWorld
    {
        private static readonly BindingFlags PrivateInstance =
            BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly MethodInfo EnsureSizeMethod =
            typeof(Base).GetMethod("EnsureSize", PrivateInstance);
        private static readonly MethodInfo StorePreviousFacesMethod =
            typeof(Base).GetMethod("StorePreviousFaces", PrivateInstance);
        private static readonly MethodInfo RecalculateFlowDataMethod =
            typeof(Base).GetMethod("RecalculateFlowData", PrivateInstance);

        public List<BaseGeometrySnapshot> CaptureAll()
        {
            Base[] bases = UnityEngine.Object.FindObjectsOfType<Base>();
            List<BaseGeometrySnapshot> result = new List<BaseGeometrySnapshot>(bases.Length);
            for (int i = 0; i < bases.Length; i++)
            {
                Base b = bases[i];
                if (b == null || b.isGhost || !b.gameObject.activeInHierarchy) continue;
                BaseGeometrySnapshot snapshot = Capture(b);
                if (snapshot != null) result.Add(snapshot);
            }
            return result;
        }

        public BaseGeometrySnapshot CaptureByKey(string key)
        {
            Base b = FindBase(key);
            return b != null ? Capture(b) : null;
        }

        private static BaseGeometrySnapshot Capture(Base b)
        {
            if (b == null || b.baseShape == null || b.cells == null || b.faces == null
                || b.links == null || b.isGlass == null || b.unpowered == null
                ) return null;
            Int3 shape = b.baseShape.ToInt3();
            if (shape.x <= 0 || shape.y <= 0 || shape.z <= 0) return null;
            string key = BaseKey(b);
            if (string.IsNullOrEmpty(key)) return null;

            Vector3 position = b.transform.position;
            Quaternion rotation = b.transform.rotation;
            BaseGeometrySnapshot snapshot = new BaseGeometrySnapshot
            {
                Meta = new BaseGeometryMeta
                {
                    BaseKey = key,
                    PositionX = position.x,
                    PositionY = position.y,
                    PositionZ = position.z,
                    RotationX = rotation.x,
                    RotationY = rotation.y,
                    RotationZ = rotation.z,
                    RotationW = rotation.w,
                    ShapeX = shape.x,
                    ShapeY = shape.y,
                    ShapeZ = shape.z,
                    OffsetX = b.cellOffset.x,
                    OffsetY = b.cellOffset.y,
                    OffsetZ = b.cellOffset.z,
                    AnchorX = b.anchor.x,
                    AnchorY = b.anchor.y,
                    AnchorZ = b.anchor.z,
                },
            };

            for (int x = 0; x < shape.x; x++)
            {
                for (int y = 0; y < shape.y; y++)
                {
                    for (int z = 0; z < shape.z; z++)
                    {
                        int index = b.baseShape.GetIndex(x, y, z);
                        if (index < 0 || index >= b.cells.Length) continue;
                        Base.CellType cellType = b.cells[index];
                        int faceBase = index * 6;
                        bool hasFace = false;
                        byte[] faces = new byte[6];
                        for (int face = 0; face < 6 && faceBase + face < b.faces.Length; face++)
                        {
                            faces[face] = (byte)b.faces[faceBase + face];
                            if (faces[face] != 0) hasFace = true;
                        }
                        byte link = index < b.links.Length ? b.links[index] : (byte)0;
                        byte mask = b.masks != null && index < b.masks.Length
                            ? b.masks[index] : (byte)0;
                        bool glass = index < b.isGlass.Length && b.isGlass[index];
                        bool unpowered = index < b.unpowered.Length && b.unpowered[index];
                        if (cellType == Base.CellType.Empty && !hasFace && link == 0
                            && mask == 0 && !glass) continue;

                        snapshot.Cells.Add(new BaseCellState
                        {
                            X = x + b.cellOffset.x,
                            Y = y + b.cellOffset.y,
                            Z = z + b.cellOffset.z,
                            CellType = (byte)cellType,
                            Link = link,
                            Mask = mask,
                            IsGlass = glass,
                            Unpowered = unpowered,
                            Faces = faces,
                        });
                    }
                }
            }
            return snapshot;
        }

        /// <summary>Replace the whole local geometry from an authoritative snapshot.</summary>
        public bool ApplySnapshot(BaseGeometrySnapshot snapshot)
        {
            if (snapshot == null || snapshot.Meta == null) return false;
            Base b = FindBase(snapshot.Meta.BaseKey);
            if (b == null)
            {
                if (Player.main == null) return false;
                b = CreateBase(snapshot);
            }
            if (b == null) return false;

            try
            {
                Int3 target = new Int3(
                    snapshot.Meta.ShapeX, snapshot.Meta.ShapeY, snapshot.Meta.ShapeZ);
                Int3 current = b.baseShape != null ? b.baseShape.ToInt3() : default(Int3);
                if (!(current == target))
                    b.SetSize(target);
                b.cellOffset = new Int3(
                    snapshot.Meta.OffsetX, snapshot.Meta.OffsetY, snapshot.Meta.OffsetZ);
                b.anchor = new Int3(
                    snapshot.Meta.AnchorX, snapshot.Meta.AnchorY, snapshot.Meta.AnchorZ);
                ClearGeometry(b);
                ApplyCells(b, snapshot.Cells);
                Rebuild(b);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-BASE 应用实体级快照失败 "
                    + snapshot.Meta.BaseKey + ": " + e);
                return false;
            }
        }

        /// <summary>Merge live cell changes into the currently loaded base.</summary>
        public bool ApplyDelta(BaseGeometryMeta meta, IList<BaseCellState> cells)
        {
            if (meta == null) return false;
            Base b = FindBase(meta.BaseKey);
            if (b == null)
            {
                if (Player.main == null) return false;
                b = CreateBase(new BaseGeometrySnapshot { Meta = meta });
            }
            if (b == null) return false;
            try
            {
                EnsureShape(b, meta);
                b.cellOffset = new Int3(meta.OffsetX, meta.OffsetY, meta.OffsetZ);
                b.anchor = new Int3(meta.AnchorX, meta.AnchorY, meta.AnchorZ);
                ApplyCells(b, cells);
                Rebuild(b);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-BASE 应用实体级增量失败 "
                    + meta.BaseKey + ": " + e);
                return false;
            }
        }

        public bool RemoveBase(string key)
        {
            Base b = FindBase(key);
            if (b == null) return true;
            try
            {
                UnityEngine.Object.Destroy(b.gameObject);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-BASE 删除失败 " + key + ": " + e.Message);
                return false;
            }
        }

        private static void EnsureShape(Base b, BaseGeometryMeta meta)
        {
            if (EnsureSizeMethod == null) throw new InvalidOperationException("Base.EnsureSize missing");
            Int3 min = new Int3(meta.OffsetX, meta.OffsetY, meta.OffsetZ);
            Int3 max = new Int3(
                meta.OffsetX + meta.ShapeX - 1,
                meta.OffsetY + meta.ShapeY - 1,
                meta.OffsetZ + meta.ShapeZ - 1);
            EnsureSizeMethod.Invoke(b, new object[] { new Int3.Bounds(min, max) });
        }

        private static void ClearGeometry(Base b)
        {
            if (b.cells != null) Array.Clear(b.cells, 0, b.cells.Length);
            if (b.faces != null) Array.Clear(b.faces, 0, b.faces.Length);
            if (b.links != null) Array.Clear(b.links, 0, b.links.Length);
            if (b.masks != null) Array.Clear(b.masks, 0, b.masks.Length);
            if (b.isGlass != null) Array.Clear(b.isGlass, 0, b.isGlass.Length);
            if (b.unpowered != null) Array.Clear(b.unpowered, 0, b.unpowered.Length);
        }

        private static void ApplyCells(Base b, IList<BaseCellState> cells)
        {
            if (cells == null) return;
            for (int i = 0; i < cells.Count; i++)
            {
                BaseCellState cell = cells[i];
                if (cell == null) continue;
                Int3 local = new Int3(
                    cell.X - b.cellOffset.x,
                    cell.Y - b.cellOffset.y,
                    cell.Z - b.cellOffset.z);
                int index = b.baseShape.GetIndex(local);
                if (index < 0 || index >= b.cells.Length)
                    throw new InvalidOperationException("base cell outside local shape");
                int faceBase = index * 6;
                if (cell.Removed)
                {
                    b.cells[index] = Base.CellType.Empty;
                    if (index < b.links.Length) b.links[index] = 0;
                    if (index < b.masks.Length) b.masks[index] = 0;
                    if (index < b.isGlass.Length) b.isGlass[index] = false;
                    if (index < b.unpowered.Length) b.unpowered[index] = false;
                    for (int face = 0; face < 6 && faceBase + face < b.faces.Length; face++)
                        b.faces[faceBase + face] = Base.FaceType.None;
                    continue;
                }
                b.cells[index] = (Base.CellType)cell.CellType;
                if (index < b.links.Length) b.links[index] = cell.Link;
                if (b.masks != null && index < b.masks.Length)
                    b.masks[index] = cell.Mask;
                if (index < b.isGlass.Length) b.isGlass[index] = cell.IsGlass;
                if (index < b.unpowered.Length) b.unpowered[index] = cell.Unpowered;
                for (int face = 0; face < 6 && faceBase + face < b.faces.Length; face++)
                {
                    b.faces[faceBase + face] = cell.Faces != null && face < cell.Faces.Length
                        ? (Base.FaceType)cell.Faces[face] : Base.FaceType.None;
                }
            }
        }

        private static void Rebuild(Base b)
        {
            if (StorePreviousFacesMethod != null)
                StorePreviousFacesMethod.Invoke(b, null);
            if (RecalculateFlowDataMethod != null)
                RecalculateFlowDataMethod.Invoke(b, null);
            b.RebuildGeometry();
        }

        private static Base CreateBase(BaseGeometrySnapshot snapshot)
        {
            try
            {
                GameObject prefab = BaseGhost.GetBasePrefab();
                if (prefab == null) return null;
                BaseGeometryMeta meta = snapshot.Meta;
                GameObject go = UnityEngine.Object.Instantiate(
                    prefab,
                    new Vector3(meta.PositionX, meta.PositionY, meta.PositionZ),
                    new Quaternion(meta.RotationX, meta.RotationY, meta.RotationZ, meta.RotationW));
                try
                {
                    if (LargeWorld.main != null && LargeWorld.main.streamer != null
                        && LargeWorld.main.streamer.cellManager != null)
                        LargeWorld.main.streamer.cellManager.RegisterEntity(go);
                }
                catch { }
                Base b = go.GetComponent<Base>();
                UniqueIdentifier ui = go.GetComponent<UniqueIdentifier>();
                if (ui == null) ui = go.GetComponentInChildren<UniqueIdentifier>(true);
                if (ui == null) ui = go.AddComponent<UniqueIdentifier>();
                ui.Id = meta.BaseKey;
                return b;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-BASE 创建实体失败: " + e.Message);
                return null;
            }
        }

        internal static Base FindBase(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            UniqueIdentifier ui;
            if (UniqueIdentifier.TryGetIdentifier(key, out ui) && ui != null)
            {
                Base b = ui.GetComponent<Base>();
                if (b == null) b = ui.GetComponentInParent<Base>();
                if (b == null) b = ui.GetComponentInChildren<Base>(true);
                if (b != null && !b.isGhost) return b;
            }
            Base[] bases = UnityEngine.Object.FindObjectsOfType<Base>();
            for (int i = 0; i < bases.Length; i++)
            {
                Base b = bases[i];
                if (b != null && !b.isGhost && BaseKey(b) == key) return b;
            }
            return null;
        }

        internal static string BaseKey(Base b)
        {
            if (b == null) return "";
            UniqueIdentifier ui = b.GetComponent<UniqueIdentifier>();
            if (ui == null) ui = b.GetComponentInChildren<UniqueIdentifier>(true);
            if (ui != null && !string.IsNullOrEmpty(ui.Id)) return ui.Id;
            Vector3 p = b.transform.position;
            return "pos:" + Mathf.RoundToInt(p.x) + ","
                + Mathf.RoundToInt(p.y) + "," + Mathf.RoundToInt(p.z);
        }
    }
}
