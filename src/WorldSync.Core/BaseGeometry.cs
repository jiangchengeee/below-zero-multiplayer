using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BelowZeroMultiplayer.WorldSync.Core
{
    /// <summary>
    /// Stable placement/grid metadata for one player base. Cell coordinates are
    /// stored in base world-grid space (native cell + cellOffset), so growing a
    /// base and re-indexing its local shape does not rename existing cells.
    /// </summary>
    public sealed class BaseGeometryMeta
    {
        public string BaseKey = "";
        public float PositionX;
        public float PositionY;
        public float PositionZ;
        public float RotationX;
        public float RotationY;
        public float RotationZ;
        public float RotationW = 1f;
        public int ShapeX;
        public int ShapeY;
        public int ShapeZ;
        public int OffsetX;
        public int OffsetY;
        public int OffsetZ;
        public int AnchorX;
        public int AnchorY;
        public int AnchorZ;

        public BaseGeometryMeta Clone()
        {
            return (BaseGeometryMeta)MemberwiseClone();
        }

        public bool PlacementEquals(BaseGeometryMeta other)
        {
            if (other == null) return false;
            const float epsilon = 0.01f;
            return Math.Abs(PositionX - other.PositionX) <= epsilon
                && Math.Abs(PositionY - other.PositionY) <= epsilon
                && Math.Abs(PositionZ - other.PositionZ) <= epsilon
                && Math.Abs(RotationX - other.RotationX) <= epsilon
                && Math.Abs(RotationY - other.RotationY) <= epsilon
                && Math.Abs(RotationZ - other.RotationZ) <= epsilon
                && Math.Abs(RotationW - other.RotationW) <= epsilon;
        }
    }

    public sealed class BaseCellState
    {
        public const int FaceCount = 6;

        public int X;
        public int Y;
        public int Z;
        public byte CellType;
        public byte Link;
        public byte Mask;
        public bool IsGlass;
        public bool Unpowered;
        public bool Removed;
        public byte[] Faces = new byte[FaceCount];

        public string Key
        {
            get { return BaseGeometryDiff.CellKey(X, Y, Z); }
        }

        public BaseCellState Clone()
        {
            return new BaseCellState
            {
                X = X,
                Y = Y,
                Z = Z,
                CellType = CellType,
                Link = Link,
                Mask = Mask,
                IsGlass = IsGlass,
                Unpowered = Unpowered,
                Removed = Removed,
                Faces = Faces != null && Faces.Length == FaceCount
                    ? (byte[])Faces.Clone()
                    : new byte[FaceCount],
            };
        }

        public bool StateEquals(BaseCellState other)
        {
            if (other == null || X != other.X || Y != other.Y || Z != other.Z
                || CellType != other.CellType || Link != other.Link
                || Mask != other.Mask || IsGlass != other.IsGlass
                || Unpowered != other.Unpowered || Removed != other.Removed
                || Faces == null || other.Faces == null
                || Faces.Length != FaceCount || other.Faces.Length != FaceCount)
                return false;
            for (int i = 0; i < FaceCount; i++)
                if (Faces[i] != other.Faces[i]) return false;
            return true;
        }
    }

    public sealed class BaseGeometrySnapshot
    {
        public BaseGeometryMeta Meta;
        public List<BaseCellState> Cells = new List<BaseCellState>();
    }

    public static class BaseGeometryDiff
    {
        public static string CellKey(int x, int y, int z)
        {
            return x.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "," + y.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "," + z.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        public static List<BaseCellState> ChangedCells(
            BaseGeometrySnapshot previous, BaseGeometrySnapshot current)
        {
            Dictionary<string, BaseCellState> before =
                Index(previous != null ? previous.Cells : null);
            Dictionary<string, BaseCellState> after =
                Index(current != null ? current.Cells : null);
            List<string> keys = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string key in before.Keys)
                if (seen.Add(key)) keys.Add(key);
            foreach (string key in after.Keys)
                if (seen.Add(key)) keys.Add(key);
            keys.Sort(StringComparer.Ordinal);

            List<BaseCellState> changed = new List<BaseCellState>();
            for (int i = 0; i < keys.Count; i++)
            {
                BaseCellState oldCell;
                BaseCellState newCell;
                bool hadOld = before.TryGetValue(keys[i], out oldCell);
                bool hasNew = after.TryGetValue(keys[i], out newCell);
                if (hadOld && hasNew && oldCell.StateEquals(newCell)) continue;
                if (hasNew)
                {
                    changed.Add(newCell.Clone());
                }
                else
                {
                    BaseCellState removed = oldCell.Clone();
                    removed.Removed = true;
                    removed.CellType = 0;
                    removed.Link = 0;
                    removed.Mask = 0;
                    removed.IsGlass = false;
                    removed.Unpowered = false;
                    removed.Faces = new byte[BaseCellState.FaceCount];
                    changed.Add(removed);
                }
            }
            return changed;
        }

        private static Dictionary<string, BaseCellState> Index(
            List<BaseCellState> cells)
        {
            Dictionary<string, BaseCellState> result =
                new Dictionary<string, BaseCellState>(StringComparer.Ordinal);
            if (cells == null) return result;
            for (int i = 0; i < cells.Count; i++)
            {
                BaseCellState cell = cells[i];
                if (cell != null && !cell.Removed) result[cell.Key] = cell;
            }
            return result;
        }
    }

    public static class BaseGeometryCodec
    {
        private const byte Version = 1;
        public const int MaxCells = 8192;
        private const int RecordBytes = 22;

        public static string EncodeBase64(IList<BaseCellState> cells)
        {
            byte[] bytes = Encode(cells);
            return Convert.ToBase64String(bytes).TrimEnd('=')
                .Replace('+', '-').Replace('/', '_');
        }

        public static byte[] Encode(IList<BaseCellState> cells)
        {
            int count = cells != null ? cells.Count : 0;
            if (count > MaxCells)
                throw new ArgumentException("Too many base cells.", nameof(cells));
            using (MemoryStream stream = new MemoryStream(5 + count * RecordBytes))
            using (BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(Version);
                writer.Write((uint)count);
                for (int i = 0; i < count; i++)
                {
                    BaseCellState cell = cells[i];
                    if (cell == null) throw new ArgumentException("Null base cell.", nameof(cells));
                    writer.Write(cell.X);
                    writer.Write(cell.Y);
                    writer.Write(cell.Z);
                    writer.Write(cell.CellType);
                    writer.Write(cell.Link);
                    byte flags = 0;
                    if (cell.IsGlass) flags |= 1;
                    if (cell.Unpowered) flags |= 2;
                    if (cell.Removed) flags |= 4;
                    writer.Write(flags);
                    writer.Write(cell.Mask);
                    byte[] faces = cell.Faces ?? new byte[BaseCellState.FaceCount];
                    if (faces.Length != BaseCellState.FaceCount)
                        throw new ArgumentException("Invalid face count.", nameof(cells));
                    writer.Write(faces);
                }
                writer.Flush();
                return stream.ToArray();
            }
        }

        public static List<BaseCellState> Decode(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 5)
                throw new InvalidDataException("Base geometry payload is empty.");
            using (MemoryStream stream = new MemoryStream(bytes, false))
            using (BinaryReader reader = new BinaryReader(stream, Encoding.UTF8))
            {
                if (reader.ReadByte() != Version)
                    throw new InvalidDataException("Unsupported base geometry version.");
                uint rawCount = reader.ReadUInt32();
                if (rawCount > MaxCells)
                    throw new InvalidDataException("Base geometry cell count is too large.");
                int count = (int)rawCount;
                if (bytes.Length != 5 + count * RecordBytes)
                    throw new InvalidDataException("Base geometry payload length mismatch.");
                List<BaseCellState> result = new List<BaseCellState>(count);
                HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < count; i++)
                {
                    BaseCellState cell = new BaseCellState
                    {
                        X = reader.ReadInt32(),
                        Y = reader.ReadInt32(),
                        Z = reader.ReadInt32(),
                        CellType = reader.ReadByte(),
                        Link = reader.ReadByte(),
                    };
                    byte flags = reader.ReadByte();
                    cell.IsGlass = (flags & 1) != 0;
                    cell.Unpowered = (flags & 2) != 0;
                    cell.Removed = (flags & 4) != 0;
                    cell.Mask = reader.ReadByte();
                    cell.Faces = reader.ReadBytes(BaseCellState.FaceCount);
                    if (cell.CellType >= 32)
                        throw new InvalidDataException("Invalid base cell type.");
                    if (!seen.Add(cell.Key))
                        throw new InvalidDataException("Duplicate base cell.");
                    result.Add(cell);
                }
                return result;
            }
        }
    }
}
