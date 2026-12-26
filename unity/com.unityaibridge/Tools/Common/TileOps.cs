#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json;
using UnityAiBridge.Sdk;
using UnityEngine;
using UnityEngine.Tilemaps;

namespace UnityAiBridge.Tools
{
    public enum TileOpKind
    {
        /// <summary>The tile in each of 'cells'.</summary>
        Set,

        /// <summary>The tile in the rectangle from 'from' to 'to', or on its border with 'outline'.</summary>
        Rect,

        /// <summary>The tile on a straight line from 'from' to 'to'.</summary>
        Line,

        /// <summary>The tile in the cells that touch 'from' and have the same tile as it, or are empty as it.</summary>
        Fill,

        /// <summary>No tile in 'cells' and in the rectangle from 'from' to 'to'.</summary>
        Clear
    }

    /// <summary>A cell of a tile map.</summary>
    public sealed class TileCell
    {
        [JsonRequired]
        public int X { get; set; }

        [JsonRequired]
        public int Y { get; set; }

        public TileCell()
        {
        }

        public TileCell(int x, int y)
        {
            X = x;
            Y = y;
        }
    }

    /// <summary>The cells from 'min' to 'max', both included.</summary>
    public sealed class TileArea
    {
        [JsonRequired]
        [ToolParam("The cell with the lowest x and y, {x, y}.")]
        public TileCell Min { get; set; } = new TileCell();

        [JsonRequired]
        [ToolParam("The cell with the highest x and y, {x, y}.")]
        public TileCell Max { get; set; } = new TileCell();

        internal int Width => Max.X - Min.X + 1;

        internal int Height => Max.Y - Min.Y + 1;

        internal static TileArea Of(RectInt rect)
        {
            return new TileArea { Min = new TileCell(rect.xMin, rect.yMin), Max = new TileCell(rect.xMax - 1, rect.yMax - 1) };
        }
    }

    public sealed class TileOp
    {
        [JsonRequired]
        [ToolParam("set: 'tile' in 'cells'; rect: 'tile' from 'from' to 'to', only the border with 'outline'; line: 'tile' on a straight line from 'from' to 'to'; "
                   + "fill: 'tile' in the cells that touch 'from' and have the tile of 'from' (or are empty as it), not past the cells next to the tiles of the map; "
                   + "clear: no tile in 'cells' and from 'from' to 'to'. Cells are at most 1000000 from 0 in x and y.")]
        public TileOpKind Kind { get; set; }

        [ToolParam("Asset path, guid or id of a tile, such as Assets/Tiles/Wall.asset. Not for clear.")]
        public string? Tile { get; set; }

        [ToolParam("Cells for set and clear, each {x, y}.")]
        public List<TileCell>? Cells { get; set; }

        [ToolParam("A corner of the rectangle, the start of the line, or the cell where a fill starts, {x, y}.")]
        public TileCell? From { get; set; }

        [ToolParam("The other corner of the rectangle or the end of the line, {x, y}; both corners are included.")]
        public TileCell? To { get; set; }

        [ToolParam("For rect: only the border of the rectangle, such as the walls of a room.")]
        public bool Outline { get; set; }
    }

    /// <summary>
    /// The operations of one call on a copy of the map: each one sees the tiles of the ones before it. Nothing is written to the map,
    /// so a broken operation or a limit stops the call before the first change.
    /// </summary>
    internal sealed class TilePlan
    {
        public const int MaxOps = 100;
        public const int MaxCells = 100000;

        /// <summary>The farthest a cell of an operation may be from 0 in x and in y: no loop over cells comes near the end of int.</summary>
        public const int MaxCoordinate = 1000000;

        private readonly Tilemap _map;
        private readonly Dictionary<Vector2Int, TileBase?> _tiles = new Dictionary<Vector2Int, TileBase?>();
        private readonly List<Vector2Int> _occupied = new List<Vector2Int>();
        private int _cells;
        private bool _any;

        // A cell was cleared: the bounds may be smaller than _xMin.._yMax say.
        private bool _shrunk;
        private int _xMin;
        private int _yMin;
        private int _xMax;
        private int _yMax;

        public TilePlan(Tilemap map)
        {
            _map = map;
            foreach (var (cell, _) in TileScan.Occupied(map))
            {
                _occupied.Add(cell);
                Grow(cell);
            }
        }

        /// <summary>Cells written by the operations, with the tile each one ends with; null clears.</summary>
        public IReadOnlyDictionary<Vector2Int, TileBase?> Tiles => _tiles;

        /// <summary>Cells that the operations went through, also those that keep their tile.</summary>
        public int Cells => _cells;

        /// <exception cref="ToolException">The operation is wrong or goes over a limit.</exception>
        public void Apply(int index, TileOp op, TileBase? tile)
        {
            var name = string.Format(CultureInfo.InvariantCulture, "ops[{0}]", index);
            Require(op.Kind == TileOpKind.Rect || !op.Outline, $"{name}: 'outline' is only for rect.");
            switch (op.Kind)
            {
                case TileOpKind.Set:
                    Require(op.Cells is { Count: > 0 }, $"{name}: set needs 'cells'.", "Give cells as [{x, y}, ...].");
                    Require(op.From == null && op.To == null, $"{name}: set takes 'cells', not 'from' and 'to'.", "For a rectangle use rect.");
                    Reserve(name, op.Cells!.Count);
                    foreach (var cell in op.Cells!)
                    {
                        Put(Cell(cell, name), tile);
                    }

                    break;
                case TileOpKind.Rect:
                    RequireCorners(op, name);
                    RequireNoCells(op, name);
                    PutRect(name, Cell(op.From!, name), Cell(op.To!, name), tile, op.Outline);
                    break;
                case TileOpKind.Line:
                    RequireCorners(op, name);
                    RequireNoCells(op, name);
                    PutLine(name, Cell(op.From!, name), Cell(op.To!, name), tile);
                    break;
                case TileOpKind.Fill:
                    Require(op.From != null, $"{name}: fill needs 'from', the cell where it starts.");
                    Require(op.To == null && op.Cells == null, $"{name}: fill takes only 'from'.");
                    Fill(name, Cell(op.From!, name), tile);
                    break;
                case TileOpKind.Clear:
                    Require(op.Cells is { Count: > 0 } || op.From != null || op.To != null, $"{name}: clear needs 'cells' or 'from' and 'to'.");
                    if (op.Cells != null)
                    {
                        Reserve(name, op.Cells.Count);
                        foreach (var cell in op.Cells)
                        {
                            Put(Cell(cell, name), null);
                        }
                    }

                    if (op.From != null || op.To != null)
                    {
                        RequireCorners(op, name);
                        PutRect(name, Cell(op.From!, name), Cell(op.To!, name), null, false);
                    }

                    break;
                default:
                    throw Invalid($"{name}: unknown kind '{op.Kind}'.");
            }
        }

        private TileBase? Get(Vector2Int cell)
        {
            return _tiles.TryGetValue(cell, out var tile) ? tile : _map.GetTile(new Vector3Int(cell.x, cell.y, 0));
        }

        private void Put(Vector2Int cell, TileBase? tile)
        {
            _tiles[cell] = tile;
            if (tile != null)
            {
                Grow(cell);
            }
            else
            {
                _shrunk = true;
            }
        }

        // The bounds of the tiles as they are now, after the cells that earlier operations cleared.
        private void Recount()
        {
            _any = false;
            foreach (var cell in _occupied)
            {
                if (!_tiles.TryGetValue(cell, out var tile) || tile != null)
                {
                    Grow(cell);
                }
            }

            foreach (var pair in _tiles)
            {
                if (pair.Value != null)
                {
                    Grow(pair.Key);
                }
            }

            _shrunk = false;
        }

        private void Grow(Vector2Int cell)
        {
            if (!_any)
            {
                _any = true;
                _xMin = _xMax = cell.x;
                _yMin = _yMax = cell.y;
                return;
            }

            _xMin = Math.Min(_xMin, cell.x);
            _xMax = Math.Max(_xMax, cell.x);
            _yMin = Math.Min(_yMin, cell.y);
            _yMax = Math.Max(_yMax, cell.y);
        }

        // Counted before the cells are touched, so a call over the limit changes nothing and does not run long.
        private void Reserve(string name, long count)
        {
            if (_cells + count > MaxCells)
            {
                throw Invalid(
                    string.Format(CultureInfo.InvariantCulture, "{0} goes over {1} cells in one call ({2} before it, {3} in it).", name, MaxCells, _cells, count),
                    "Paint a large area in several calls, or with fill inside of a border.");
            }

            _cells += (int)count;
        }

        private void PutRect(string name, Vector2Int a, Vector2Int b, TileBase? tile, bool outline)
        {
            int xMin = Math.Min(a.x, b.x), xMax = Math.Max(a.x, b.x), yMin = Math.Min(a.y, b.y), yMax = Math.Max(a.y, b.y);
            long width = (long)xMax - xMin + 1, height = (long)yMax - yMin + 1;
            var count = outline && width > 2 && height > 2 ? (2 * width) + (2 * height) - 4 : width * height;
            Reserve(name, count);
            for (var y = yMin; y <= yMax; y++)
            {
                for (var x = xMin; x <= xMax; x++)
                {
                    if (!outline || x == xMin || x == xMax || y == yMin || y == yMax)
                    {
                        Put(new Vector2Int(x, y), tile);
                    }
                    else if (x == xMin + 1)
                    {
                        x = xMax - 1;
                    }
                }
            }
        }

        // Bresenham: every cell on the way, one per step of the longer axis.
        private void PutLine(string name, Vector2Int a, Vector2Int b, TileBase? tile)
        {
            long dx = Math.Abs((long)b.x - a.x), dy = Math.Abs((long)b.y - a.y);
            Reserve(name, Math.Max(dx, dy) + 1);
            int sx = a.x < b.x ? 1 : -1, sy = a.y < b.y ? 1 : -1;
            long error = dx - dy;
            var x = a.x;
            var y = a.y;
            while (true)
            {
                Put(new Vector2Int(x, y), tile);
                if (x == b.x && y == b.y)
                {
                    break;
                }

                var twice = 2 * error;
                if (twice > -dy)
                {
                    error -= dy;
                    x += sx;
                }

                if (twice < dx)
                {
                    error += dx;
                    y += sy;
                }
            }
        }

        private void Fill(string name, Vector2Int start, TileBase? tile)
        {
            if (_shrunk)
            {
                Recount();
            }

            if (!_any)
            {
                throw Invalid(
                    $"{name}: the map has no tiles, so a fill has no border.",
                    "Paint the border first, such as a rect with 'outline' in the same call, or use rect for an area.");
            }

            // The border: the cells next to the tiles of the map, as they are before this fill.
            // In long: the map may have tiles at the end of int that no operation could put there.
            long xMin = (long)_xMin - 1, xMax = (long)_xMax + 1, yMin = (long)_yMin - 1, yMax = (long)_yMax + 1;
            if (start.x < xMin || start.x > xMax || start.y < yMin || start.y > yMax)
            {
                throw Invalid(
                    string.Format(
                        CultureInfo.InvariantCulture, "{0}: the cell {1}, {2} is outside of the map and the cells around it, from {3}, {4} to {5}, {6}.",
                        name, start.x, start.y, xMin, yMin, xMax, yMax),
                    "Start a fill inside of the area to fill.");
            }

            var replaced = Get(start);
            if (replaced == tile)
            {
                return;
            }

            var seen = new HashSet<Vector2Int> { start };
            var queue = new Queue<Vector2Int>();
            queue.Enqueue(start);
            var found = new List<Vector2Int>();
            while (queue.Count > 0)
            {
                var cell = queue.Dequeue();
                found.Add(cell);
                if (_cells + found.Count > MaxCells)
                {
                    // Throws: a fill that would go over the limit stops at once.
                    Reserve(name, found.Count);
                }

                foreach (var next in new[] { cell + Vector2Int.right, cell + Vector2Int.left, cell + Vector2Int.up, cell + Vector2Int.down })
                {
                    if (next.x >= xMin && next.x <= xMax && next.y >= yMin && next.y <= yMax && seen.Add(next) && Get(next) == replaced)
                    {
                        queue.Enqueue(next);
                    }
                }
            }

            Reserve(name, found.Count);
            foreach (var cell in found)
            {
                Put(cell, tile);
            }
        }

        private static void RequireCorners(TileOp op, string name)
        {
            Require(op.From != null && op.To != null, $"{name}: {op.Kind.ToString().ToLowerInvariant()} needs 'from' and 'to'.");
        }

        private static void RequireNoCells(TileOp op, string name)
        {
            Require(
                op.Cells == null,
                $"{name}: {op.Kind.ToString().ToLowerInvariant()} takes 'from' and 'to', not 'cells'.", "For single cells use set.");
        }

        private static Vector2Int Cell(TileCell? cell, string name)
        {
            Require(cell != null, $"{name}: a cell is null.");
            Require(
                Math.Abs((long)cell!.X) <= MaxCoordinate && Math.Abs((long)cell.Y) <= MaxCoordinate,
                string.Format(CultureInfo.InvariantCulture, "{0}: the cell {1}, {2} is farther than {3} from 0.", name, cell.X, cell.Y, MaxCoordinate));
            return new Vector2Int(cell.X, cell.Y);
        }

        private static void Require(bool condition, string message, string? hint = null)
        {
            if (!condition)
            {
                throw Invalid(message, hint);
            }
        }

        private static ToolException Invalid(string message, string? hint = null)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message, hint);
        }
    }

    internal static class TileScan
    {
        /// <summary>The cells of the layer z = 0 that have a tile.</summary>
        public static IEnumerable<(Vector2Int Cell, TileBase Tile)> Occupied(Tilemap map)
        {
            var bounds = map.cellBounds;
            if (bounds.size.x <= 0 || bounds.size.y <= 0 || bounds.zMin > 0 || bounds.zMax <= 0)
            {
                yield break;
            }

            var start = new Vector3Int(bounds.xMin, bounds.yMin, 0);
            var end = new Vector3Int(bounds.xMax - 1, bounds.yMax - 1, 0);
            var count = map.GetTilesRangeCount(start, end);
            var positions = new Vector3Int[count];
            var tiles = new TileBase[count];
            count = map.GetTilesRangeNonAlloc(start, end, positions, tiles);
            for (var i = 0; i < count; i++)
            {
                if (positions[i].z == 0 && tiles[i] != null)
                {
                    yield return (new Vector2Int(positions[i].x, positions[i].y), tiles[i]);
                }
            }
        }

        /// <summary>The smallest rectangle around the tiles of the layer z = 0; null for a map without tiles.</summary>
        public static RectInt? Bounds(Tilemap map)
        {
            var any = false;
            int xMin = 0, yMin = 0, xMax = 0, yMax = 0;
            foreach (var (cell, _) in Occupied(map))
            {
                if (!any)
                {
                    any = true;
                    xMin = xMax = cell.x;
                    yMin = yMax = cell.y;
                    continue;
                }

                xMin = Math.Min(xMin, cell.x);
                xMax = Math.Max(xMax, cell.x);
                yMin = Math.Min(yMin, cell.y);
                yMax = Math.Max(yMax, cell.y);
            }

            return any ? new RectInt(xMin, yMin, xMax - xMin + 1, yMax - yMin + 1) : (RectInt?)null;
        }
    }
}
