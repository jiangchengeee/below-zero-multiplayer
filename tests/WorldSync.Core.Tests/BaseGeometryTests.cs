using System;
using System.Collections.Generic;
using System.IO;
using BelowZeroMultiplayer.WorldSync.Core;
using Xunit;

namespace BelowZeroMultiplayer.WorldSync.Core.Tests
{
    public sealed class BaseGeometryTests
    {
        [Fact]
        public void CodecRoundTripsCellsAndTombstones()
        {
            List<BaseCellState> cells = new List<BaseCellState>
            {
                Cell(1, 2, 3, 4, 5, true, false),
                Cell(-2, 0, 7, 0, 0, false, true),
            };
            cells[1].Removed = true;
            cells[0].Faces = new byte[] { 1, 2, 3, 4, 5, 6 };

            List<BaseCellState> decoded = BaseGeometryCodec.Decode(
                BaseGeometryCodec.Encode(cells));

            Assert.Equal(2, decoded.Count);
            Assert.True(cells[0].StateEquals(decoded[0]));
            Assert.True(cells[1].StateEquals(decoded[1]));
        }

        [Fact]
        public void CodecRejectsCorruptOrDuplicatePayload()
        {
            BaseCellState cell = Cell(1, 2, 3, 4, 5, false, false);
            byte[] encoded = BaseGeometryCodec.Encode(new[] { cell });
            Assert.Throws<InvalidDataException>(() =>
                BaseGeometryCodec.Decode(encoded[0..^1]));
            Assert.Throws<InvalidDataException>(() =>
                BaseGeometryCodec.Decode(new byte[] { 1, 0, 0, 0, 0, 0 }));
            List<BaseCellState> duplicate = new List<BaseCellState>
            {
                Cell(1, 1, 1, 1, 0, false, false),
                Cell(1, 1, 1, 2, 0, false, false),
            };
            Assert.Throws<InvalidDataException>(() =>
                BaseGeometryCodec.Decode(BaseGeometryCodec.Encode(duplicate)));
        }

        [Fact]
        public void DiffEmitsOnlyChangedCellsAndStableTombstones()
        {
            BaseGeometrySnapshot previous = new BaseGeometrySnapshot
            {
                Cells = new List<BaseCellState>
                {
                    Cell(1, 0, 0, 1, 0, false, false),
                    Cell(2, 0, 0, 2, 0, false, false),
                },
            };
            BaseGeometrySnapshot current = new BaseGeometrySnapshot
            {
                Cells = new List<BaseCellState>
                {
                    Cell(1, 0, 0, 1, 0, false, false),
                    Cell(3, 0, 0, 3, 0, true, false),
                },
            };

            List<BaseCellState> changed =
                BaseGeometryDiff.ChangedCells(previous, current);

            Assert.Equal(2, changed.Count);
            Assert.Equal("2,0,0", changed[0].Key);
            Assert.True(changed[0].Removed);
            Assert.Equal("3,0,0", changed[1].Key);
            Assert.True(changed[1].IsGlass);
        }

        private static BaseCellState Cell(
            int x, int y, int z, byte cell, byte link, bool glass, bool unpowered)
        {
            return new BaseCellState
            {
                X = x,
                Y = y,
                Z = z,
                CellType = cell,
                Link = link,
                IsGlass = glass,
                Unpowered = unpowered,
            };
        }
    }
}
