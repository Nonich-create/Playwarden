#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Playwarden.Sdk;
using UnityEngine;
using UnityEngine.Tilemaps;

namespace Playwarden.Tools
{
    /// <summary>A place on a grid: a cell, or a position in the world.</summary>
    public sealed class TilePlace
    {
        [ToolParam("A cell of the grid, {x, y}.")]
        public TileCell? Cell { get; set; }

        [ToolParam("A position in the world {x, y, z}: the cell of the layer 'z' of the call that is drawn there. The z of the position does not choose the layer.")]
        public Vector3? Point { get; set; }
    }

    public sealed class TilePathResult
    {
        public bool Found { get; set; }

        /// <summary>The cells from 'from' to 'to', both included, at most 500 of them; empty without a way.</summary>
        public List<TileCell> Cells { get; set; } = new List<TileCell>();

        /// <summary>The centre of each of 'cells' in the world, where the first floor map draws it, or the first wall map without floors.</summary>
        public List<Vector3> Points { get; set; } = new List<Vector3>();

        /// <summary>Of the whole way, in cells: 1 for a straight step, 1.414 for a diagonal one; 0 without a way.</summary>
        public float Length { get; set; }

        /// <summary>How many cells the search went through.</summary>
        public int Visited { get; set; }

        /// <summary>How many cells the way has when not all of them are listed.</summary>
        public int? TotalCells { get; set; }

        /// <summary>Without a way: the cell that can be reached and is nearest to 'to', counted in steps over a grid without walls.</summary>
        public TileCell? Closest { get; set; }

        /// <summary>The centre of 'closest' in the world.</summary>
        public Vector3? ClosestPoint { get; set; }
    }

    /// <summary>Ways over the cells of 2D tile maps.</summary>
    public static class TilePathTools
    {
        private const int MaxField = 1000000;
        private const int MaxListed = 500;

        // Costs in whole numbers, so that ways of equal length compare as equal.
        private const long StraightCost = 10000;
        private const long DiagonalCost = 14142;

        // The four straight steps, then the four diagonal ones.
        private static readonly int[] StepX = { 1, -1, 0, 0, 1, 1, -1, -1 };
        private static readonly int[] StepY = { 0, 0, 1, -1, 1, -1, 1, -1 };

        [BridgeTool(
            "find_tile_path",
            "Finds the shortest way from one cell to another over the tile maps of one Grid, rectangular or isometric, such as to check that a level can be walked through. "
            + "A cell is blocked by a tile in one of 'walls'; with 'floors' only a cell with a tile in one of them can be walked on, so a gap in the floor blocks too. "
            + "Give 'walls', 'floors' or both. Cells of the maps are matched by their numbers, also when a map is moved inside of its Grid. Steps go to the four neighbour cells, with 'diagonal' to all eight, but never past the corner of a blocked cell. "
            + "The search covers the bounds of the maps together with 'from' and 'to' and one cell around them, up to 1000000 cells. "
            + "Without a way 'found' is false and 'closest' is the cell that can be reached nearest to 'to'. "
            + "At most 500 cells of a way are listed: for the rest call again from the last one. "
            + "get_tilemap shows the cells of a map. For 3D levels with a NavMesh use find_nav_path. Nothing is changed.",
            Category = "Tilemap", Access = AccessLevel.ReadOnly)]
        public static TilePathResult FindTilePath(
            ToolContext context,
            [ToolParam("The start: {cell: {x, y}} or {point: {x, y, z}}.")] TilePlace from,
            [ToolParam("The goal: {cell: {x, y}} or {point: {x, y, z}}.")] TilePlace to,
            [ToolParam("Ids or paths of objects with a Tilemap: a cell with a tile in one of them is blocked.")] List<string>? walls = null,
            [ToolParam("Ids or paths of objects with a Tilemap: only a cell with a tile in one of them can be walked on.")] List<string>? floors = null,
            [ToolParam("Only the tiles of 'walls' that have a collider block: a tile with the collider type None is decoration. It does not change 'floors'.")]
            bool collidersOnly = false,
            [ToolParam("Also step to the four diagonal neighbours.")] bool diagonal = false,
            [ToolParam("The layer of cells to search, the 'z' of paint_tiles, at most 1000000 from 0.")] int z = 0)
        {
            TilePlan.RequireLayer(z);
            var wallCount = walls?.Count ?? 0;
            Require(wallCount > 0 || floors?.Count > 0, "Neither 'walls' nor 'floors' is given.", "Give the tile maps that block the way, the ones to walk on, or both.");

            // Everything that can be wrong is found before the search.
            Grid? grid = null;
            var wallMaps = Maps(context, walls, "walls", ref grid);
            var floorMaps = Maps(context, floors, "floors", ref grid);

            // Positions are those of a map and not of the Grid: a map can be moved inside of its Grid.
            var shown = floorMaps.Count > 0 ? floorMaps[0] : wallMaps[0];
            var start = CellOf(shown, from, "from", z);
            var goal = CellOf(shown, to, "to", z);
            RequireWalkable(wallMaps, floorMaps, collidersOnly, start, "from", z);
            RequireWalkable(wallMaps, floorMaps, collidersOnly, goal, "to", z);
            var field = FieldOf(wallMaps.Concat(floorMaps), start, goal, z);
            var walkable = ReadWalkable(field, wallMaps, floorMaps, collidersOnly, z);

            var search = Search(walkable, field.width, IndexIn(field, start), IndexIn(field, goal), diagonal);
            var result = new TilePathResult { Found = search.Path != null, Visited = search.Visited };
            if (search.Path != null)
            {
                foreach (var index in search.Path.Take(MaxListed))
                {
                    var cell = CellAt(field, index);
                    result.Cells.Add(new TileCell(cell.x, cell.y));
                    result.Points.Add(CentreOf(shown, cell, z));
                }

                result.Length = (float)search.Cost / StraightCost;
                result.TotalCells = search.Path.Count > MaxListed ? search.Path.Count : (int?)null;
            }
            else
            {
                var cell = CellAt(field, search.Closest);
                result.Closest = new TileCell(cell.x, cell.y);
                result.ClosestPoint = CentreOf(shown, cell, z);
            }

            ToolLog.Trace(string.Format(
                CultureInfo.InvariantCulture,
                "find_tile_path: in the Grid '{0}' from {1}, {2} to {3}, {4}, layer z {5}, {6} wall and {7} floor maps, field {8}x{9}, diagonal {10}, colliders only {11}: "
                + "{12}, {13} cells visited, length {14}, request {15}",
                ToolLog.Short(grid!.name), start.x, start.y, goal.x, goal.y, z, wallMaps.Count, floorMaps.Count, field.width, field.height, diagonal, collidersOnly,
                result.Found ? "found" : "no way", result.Visited, result.Length, context.RequestId));
            return result;
        }

        // The maps of one argument; all maps of the call must be in one Grid.
        private static List<Tilemap> Maps(ToolContext context, List<string>? targets, string argument, ref Grid? grid)
        {
            var maps = new List<Tilemap>();
            foreach (var target in targets ?? new List<string>())
            {
                Require(!string.IsNullOrWhiteSpace(target), $"'{argument}' has an empty entry.");
                var map = TilemapTools.FindMap(context, target);
                var found = TilemapTools.GridOf(map);
                Require(found != null, $"The Tilemap of '{target}' has no Grid above it.", "Give tile maps that are inside of a Grid, such as those made by create_tilemap.");
                Require(
                    grid == null || grid == found,
                    $"The Tilemap of '{target}' is in another Grid than the maps before it, so their cells do not match.",
                    "Give maps of one Grid; search each Grid by its own call.");
                grid = found;
                maps.Add(map);
            }

            return maps;
        }

        // Not GetCellCenterWorld: of a Tilemap it gives the anchor of its tiles, which need not be the centre.
        private static Vector3 CentreOf(Tilemap map, Vector2Int cell, int z)
        {
            return map.LocalToWorld(map.CellToLocalInterpolated(new Vector3(cell.x + 0.5f, cell.y + 0.5f, z)));
        }

        private static Vector2Int CellOf(Tilemap map, TilePlace? place, string argument, int z)
        {
            Require(
                place != null && (place.Cell != null) != (place.Point != null),
                $"'{argument}' needs 'cell' or 'point', one of the two.", "Give {cell: {x, y}} or {point: {x, y, z}}.");
            Vector2Int cell;
            if (place!.Cell != null)
            {
                cell = new Vector2Int(place.Cell.X, place.Cell.Y);
            }
            else
            {
                // The position is taken at the height of the layer: with Z as Y its own z would move the cell on screen.
                var plain = Grid.InverseSwizzle(map.cellSwizzle, map.WorldToLocal(place.Point!.Value));
                plain.z = Grid.InverseSwizzle(map.cellSwizzle, map.CellToLocal(new Vector3Int(0, 0, z))).z;
                var found = map.LocalToCell(Grid.Swizzle(map.cellSwizzle, plain));
                cell = new Vector2Int(found.x, found.y);
            }

            Require(
                Math.Abs((long)cell.x) <= TilePlan.MaxCoordinate && Math.Abs((long)cell.y) <= TilePlan.MaxCoordinate,
                string.Format(CultureInfo.InvariantCulture, "'{0}' is the cell {1}, {2}, farther than {3} from 0.", argument, cell.x, cell.y, TilePlan.MaxCoordinate));
            return cell;
        }

        // The cells to search: the tiles of the layer in all maps, the two ends, and one cell around, to walk around the outermost walls.
        private static RectInt FieldOf(IEnumerable<Tilemap> maps, Vector2Int start, Vector2Int goal, int z)
        {
            long xMin = Math.Min(start.x, goal.x), xMax = Math.Max(start.x, goal.x), yMin = Math.Min(start.y, goal.y), yMax = Math.Max(start.y, goal.y);
            foreach (var map in maps)
            {
                if (TileScan.Bounds(map, z) is { } bounds)
                {
                    xMin = Math.Min(xMin, bounds.xMin);
                    yMin = Math.Min(yMin, bounds.yMin);
                    xMax = Math.Max(xMax, (long)bounds.xMin + bounds.width - 1);
                    yMax = Math.Max(yMax, (long)bounds.yMin + bounds.height - 1);
                }
            }

            long width = xMax - xMin + 3, height = yMax - yMin + 3;
            if (width > MaxField || height > MaxField || width * height > MaxField)
            {
                throw Invalid(
                    string.Format(CultureInfo.InvariantCulture, "The search would cover {0} x {1} cells, more than {2}.", width, height, MaxField),
                    "The cells searched are the bounds of the maps together with 'from' and 'to': bring those closer, or give maps that cover less.");
            }

            return new RectInt((int)(xMin - 1), (int)(yMin - 1), (int)width, (int)height);
        }

        // Each map is read at once: a call of GetTile for every neighbour of a million cells would freeze the editor.
        private static bool[] ReadWalkable(RectInt field, List<Tilemap> walls, List<Tilemap> floors, bool collidersOnly, int z)
        {
            var walkable = new bool[field.width * field.height];
            var bounds = new BoundsInt(field.xMin, field.yMin, z, field.width, field.height, 1);
            if (floors.Count == 0)
            {
                for (var i = 0; i < walkable.Length; i++)
                {
                    walkable[i] = true;
                }
            }

            foreach (var map in floors)
            {
                var tiles = map.GetTilesBlock(bounds);
                for (var i = 0; i < walkable.Length; i++)
                {
                    walkable[i] |= tiles[i] != null;
                }
            }

            foreach (var map in walls)
            {
                var tiles = map.GetTilesBlock(bounds);
                for (var i = 0; i < walkable.Length; i++)
                {
                    if (walkable[i] && tiles[i] != null && (!collidersOnly || HasCollider(map, new Vector3Int(field.xMin + (i % field.width), field.yMin + (i / field.width), z))))
                    {
                        walkable[i] = false;
                    }
                }
            }

            return walkable;
        }

        private static bool HasCollider(Tilemap map, Vector3Int cell)
        {
            return map.GetColliderType(cell) != Tile.ColliderType.None;
        }

        // The same rule as in ReadWalkable for a single cell, with the reason.
        private static void RequireWalkable(List<Tilemap> walls, List<Tilemap> floors, bool collidersOnly, Vector2Int cell, string argument, int z)
        {
            var position = new Vector3Int(cell.x, cell.y, z);
            var wall = walls.FirstOrDefault(m => m.HasTile(position) && (!collidersOnly || HasCollider(m, position)));
            var reason = floors.Count > 0 && !floors.Any(m => m.HasTile(position)) ? "no map of 'floors' has a tile there"
                : wall != null ? $"it has a tile of the wall map '{wall.name}'"
                : null;
            Require(
                reason == null,
                string.Format(CultureInfo.InvariantCulture, "'{0}', the cell {1}, {2} of the layer z = {3}, is blocked: {4}.", argument, cell.x, cell.y, z, reason),
                "Give a cell that can be walked on; get_tilemap shows the cells of a map.");
        }

        private static int IndexIn(RectInt field, Vector2Int cell)
        {
            return cell.x - field.xMin + ((cell.y - field.yMin) * field.width);
        }

        private static Vector2Int CellAt(RectInt field, int index)
        {
            return new Vector2Int(field.xMin + (index % field.width), field.yMin + (index / field.width));
        }

        // A* from start to goal, both walkable. Without a way Path is null, and Closest is the reached cell nearest to the goal.
        private static (List<int>? Path, long Cost, int Visited, int Closest) Search(bool[] walkable, int width, int start, int goal, bool diagonal)
        {
            var height = walkable.Length / width;
            int goalX = goal % width, goalY = goal / width;
            long Estimate(int x, int y)
            {
                long dx = Math.Abs(x - goalX), dy = Math.Abs(y - goalY);
                return diagonal
                    ? (StraightCost * Math.Max(dx, dy)) + ((DiagonalCost - StraightCost) * Math.Min(dx, dy))
                    : StraightCost * (dx + dy);
            }

            var cost = new long[walkable.Length];
            var previous = new int[walkable.Length];
            var done = new bool[walkable.Length];
            for (var i = 0; i < cost.Length; i++)
            {
                cost[i] = long.MaxValue;
            }

            var open = new OpenCells();
            cost[start] = 0;
            previous[start] = -1;
            open.Add(0, Estimate(start % width, start / width), start);
            var visited = 0;
            var closest = start;
            var closestLeft = long.MaxValue;
            var steps = diagonal ? 8 : 4;
            while (open.TakeFirst(out var index, out var left))
            {
                // A cell to which a shorter way was found later is in the queue twice.
                if (done[index])
                {
                    continue;
                }

                done[index] = true;
                visited++;
                if (left < closestLeft)
                {
                    closest = index;
                    closestLeft = left;
                }

                if (index == goal)
                {
                    var path = new List<int>();
                    for (var at = goal; at >= 0; at = previous[at])
                    {
                        path.Add(at);
                    }

                    path.Reverse();
                    return (path, cost[goal], visited, goal);
                }

                int x = index % width, y = index / width;
                for (var i = 0; i < steps; i++)
                {
                    int nx = x + StepX[i], ny = y + StepY[i];
                    if (nx < 0 || ny < 0 || nx >= width || ny >= height)
                    {
                        continue;
                    }

                    var to = nx + (ny * width);
                    // A diagonal step needs both cells beside it: no way past the corner of a wall.
                    if (!walkable[to] || done[to] || (i >= 4 && !(walkable[nx + (y * width)] && walkable[x + (ny * width)])))
                    {
                        continue;
                    }

                    var total = cost[index] + (i < 4 ? StraightCost : DiagonalCost);
                    if (total >= cost[to])
                    {
                        continue;
                    }

                    cost[to] = total;
                    previous[to] = index;
                    open.Add(total, Estimate(nx, ny), to);
                }
            }

            return (null, 0, visited, closest);
        }

        // The cells to look at next, as a binary heap: a set of a million cells would hold the editor for many seconds.
        private sealed class OpenCells
        {
            private readonly List<(long Total, long Left, int Index)> _heap = new List<(long, long, int)>();

            public void Add(long cost, long left, int index)
            {
                var item = (Total: cost + left, Left: left, Index: index);
                _heap.Add(item);
                var at = _heap.Count - 1;
                while (at > 0 && IsBefore(item, _heap[(at - 1) / 2]))
                {
                    _heap[at] = _heap[(at - 1) / 2];
                    at = (at - 1) / 2;
                }

                _heap[at] = item;
            }

            public bool TakeFirst(out int index, out long left)
            {
                if (_heap.Count == 0)
                {
                    (index, left) = (-1, 0);
                    return false;
                }

                (_, left, index) = _heap[0];
                var last = _heap[_heap.Count - 1];
                _heap.RemoveAt(_heap.Count - 1);
                if (_heap.Count == 0)
                {
                    return true;
                }

                var at = 0;
                while (true)
                {
                    var child = (2 * at) + 1;
                    if (child + 1 < _heap.Count && IsBefore(_heap[child + 1], _heap[child]))
                    {
                        child++;
                    }

                    if (child >= _heap.Count || !IsBefore(_heap[child], last))
                    {
                        _heap[at] = last;
                        return true;
                    }

                    _heap[at] = _heap[child];
                    at = child;
                }
            }

            // Of equal totals the one nearer to the goal goes first, which keeps the search narrow.
            private static bool IsBefore((long Total, long Left, int Index) a, (long Total, long Left, int Index) b)
            {
                return a.Total != b.Total ? a.Total < b.Total : a.Left != b.Left ? a.Left < b.Left : a.Index < b.Index;
            }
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
}
