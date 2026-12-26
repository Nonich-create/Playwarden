#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Tilemaps;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    /// <summary>What a new tile map collides with.</summary>
    public enum TilemapCollider
    {
        None,

        /// <summary>A shape for each tile.</summary>
        Tiles,

        /// <summary>The shapes of all tiles merged into one, on a static body.</summary>
        Composite
    }

    public sealed class TilemapCreateResult
    {
        /// <summary>The tile map.</summary>
        public ObjectRef Object { get; set; } = new ObjectRef();

        public string? Path { get; set; }

        /// <summary>The object with the Grid that the map is in.</summary>
        public ObjectRef Grid { get; set; } = new ObjectRef();

        /// <summary>False when the map was put into the given Grid.</summary>
        public bool GridCreated { get; set; }

        public Vector2 CellSize { get; set; }

        public string SortingLayer { get; set; } = "";

        public int SortingOrder { get; set; }

        public string Collider { get; set; } = "";
    }

    public sealed class TileAssetInfo
    {
        /// <summary>The tile file.</summary>
        public string Path { get; set; } = "";

        public string Sprite { get; set; } = "";
    }

    public sealed class CreateTilesResult
    {
        /// <summary>In the order of 'sprites'.</summary>
        public List<TileAssetInfo> Tiles { get; set; } = new List<TileAssetInfo>();
    }

    public sealed class PaintTilesResult
    {
        /// <summary>The tile map.</summary>
        public ObjectRef Object { get; set; } = new ObjectRef();

        /// <summary>Cells that got another tile or lost theirs.</summary>
        public int Changed { get; set; }

        /// <summary>Cells that the operations went through, also those that kept their tile.</summary>
        public int Cells { get; set; }

        /// <summary>The tiles of the map after the change; null when it has none.</summary>
        public TileArea? Bounds { get; set; }
    }

    public sealed class TileCount
    {
        public string Tile { get; set; } = "";

        public int Count { get; set; }
    }

    public sealed class TilemapView
    {
        /// <summary>The tile map.</summary>
        public ObjectRef Object { get; set; } = new ObjectRef();

        /// <summary>The smallest rectangle around all tiles; null when the map has none.</summary>
        public TileArea? Bounds { get; set; }

        /// <summary>All tiles of the map.</summary>
        public int Total { get; set; }

        /// <summary>The number of cells with each tile, in the whole map, most first.</summary>
        public List<TileCount> Counts { get; set; } = new List<TileCount>();

        /// <summary>The tile of each symbol of 'map'.</summary>
        public Dictionary<string, string> Legend { get; set; } = new Dictionary<string, string>();

        /// <summary>The cells of 'map'; null when the map has no tiles and no area was given.</summary>
        public TileArea? Area { get; set; }

        /// <summary>One string for each row, the highest y first; a symbol for each cell from the lowest x, '.' for no tile.</summary>
        public List<string> Map { get; set; } = new List<string>();

        /// <summary>The map is larger than 100 x 100 cells, and 'map' shows its top left part.</summary>
        public bool Truncated { get; set; }
    }

    /// <summary>Levels of 2D games made of tiles on a rectangular grid.</summary>
    public static class TilemapTools
    {
        private const string Category = "Tilemap";
        private const float MaxCellSize = 1000;
        private const int MaxSide = 100;
        private const int MaxSprites = 500;
        private const string Symbols = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

        [BridgeTool(
            "create_tilemap",
            "Creates a tile map for a 2D level: an object with Tilemap and TilemapRenderer in a Grid, with an optional 2D collider. "
            + "When 'parent' has a Grid, the map goes into that Grid, such as a second layer of a level; otherwise a new object called Grid is made, below 'parent' if given. "
            + "Tiles for it are made from sprites with create_tiles, painted with paint_tiles and read with get_tilemap.",
            Category = Category, Modes = ToolModes.Edit)]
        public static TilemapCreateResult CreateTilemap(
            ToolContext context,
            [ToolParam("Name of the tile map object.")] string name,
            [ToolParam("Id or path of the parent, such as the Grid of another map; inside of a prefab file: Assets/Level.prefab#/Level. Default: the new Grid is a root of the active scene.")]
            string? parent = null,
            [ToolParam("Size of a cell in units, {x, y}. Only for a new Grid. Default: 1, 1.")] Vector2? cellSize = null,
            [ToolParam("Sorting layer of the renderer, which must exist in the project. Default: Default.")] string? sortingLayer = null,
            [ToolParam("Order within the sorting layer, from -32768 to 32767: a higher one is drawn over a lower one.")] int sortingOrder = 0,
            [ToolParam("none; tiles: a TilemapCollider2D, a shape for each tile; composite: also a CompositeCollider2D and a static Rigidbody2D, "
                       + "which merge the shapes into one, for floors and walls.")]
            TilemapCollider collider = TilemapCollider.None)
        {
            // Everything that can be wrong is found before anything is created.
            Require(!string.IsNullOrWhiteSpace(name), "'name' must not be empty.");
            if (cellSize is { } size)
            {
                Require(
                    size.x > 0 && size.y > 0 && size.x <= MaxCellSize && size.y <= MaxCellSize,
                    "'cellSize' must have x and y above 0 and not above 1000.");
            }

            Require(sortingOrder >= short.MinValue && sortingOrder <= short.MaxValue, "'sortingOrder' must be from -32768 to 32767.");
            if (sortingLayer != null && SortingLayer.layers.All(l => l.name != sortingLayer))
            {
                throw Invalid(
                    $"There is no sorting layer '{sortingLayer}'.",
                    $"The project has: {string.Join(", ", SortingLayer.layers.Select(l => l.name))}.");
            }

            var resolved = parent != null ? context.Objects.Resolve<GameObject>(parent) : null;
            var given = resolved != null ? resolved.GetComponent<Grid>() : null;
            if (resolved != null && given == null && resolved.GetComponentInParent<Grid>(true) is { } outer && outer != null)
            {
                throw Invalid(
                    $"'{parent}' is inside of the Grid '{outer.name}' but has no Grid itself, and a Grid in a Grid would put the map off its cells.",
                    "Give the object that has the Grid as 'parent'.");
            }

            if (given != null)
            {
                RequireRectangular(given, $"The Grid '{given.name}'");
                if (cellSize is { } wanted && wanted != (Vector2)given.cellSize)
                {
                    throw Invalid(
                        string.Format(CultureInfo.InvariantCulture, "The Grid '{0}' has cells of {1} x {2}, which all its maps share.", given.name, given.cellSize.x, given.cellSize.y),
                        "Leave 'cellSize' out, or change the Grid with set_component_property.");
                }
            }

            // Last: a parent in a prefab file is opened for the change.
            var parentObject = resolved != null ? SceneAccess.Editable(context, resolved, parent!) : null;
            var grid = parentObject != null ? parentObject.GetComponent<Grid>() : null;

            var created = grid == null;
            if (created)
            {
                var holder = Create("Grid", parentObject);
                grid = Undo.AddComponent<Grid>(holder);
                if (cellSize is { } cell)
                {
                    grid.cellSize = new Vector3(cell.x, cell.y, grid.cellSize.z);
                }
            }

            var map = Create(name, grid!.gameObject);
            Undo.AddComponent<Tilemap>(map);
            var renderer = Undo.AddComponent<TilemapRenderer>(map);
            if (sortingLayer != null)
            {
                renderer.sortingLayerName = sortingLayer;
            }

            renderer.sortingOrder = sortingOrder;
            AddCollider(map, collider);
            SceneAccess.MarkDirty(map);

            ToolLog.Trace(string.Format(
                CultureInfo.InvariantCulture,
                "create_tilemap: '{0}' in the {1} Grid '{2}', sorting {3}/{4}, collider {5}, request {6}",
                ToolLog.Short(name), created ? "new" : "given", ToolLog.Short(grid.name), renderer.sortingLayerName, sortingOrder, collider, context.RequestId));
            return new TilemapCreateResult
            {
                Object = new ObjectRef { Id = context.Objects.GetId(map), Name = map.name },
                Path = ScenePaths.Of(map.transform),
                Grid = new ObjectRef { Id = context.Objects.GetId(grid.gameObject), Name = grid.name },
                GridCreated = created,
                CellSize = grid.cellSize,
                SortingLayer = renderer.sortingLayerName,
                SortingOrder = renderer.sortingOrder,
                Collider = collider.ToString().ToLowerInvariant()
            };
        }

        [BridgeTool(
            "create_tiles",
            "Creates tile assets from sprites, one Tile file for each sprite, named as the sprite. All sprites and paths are checked before the first file is made. "
            + "For a picture with several sprites give each by name: Assets/Art/Sheet.png#Sheet_3. "
            + "A tile that picks its sprite by its neighbours, for edges and corners, is made by create_rule_tile (needs the package com.unity.2d.tilemap.extras 6.0 or newer). "
            + "A sprite fills a cell when its size in units (pixels / pixels per unit) is the size of the cell.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit)]
        public static CreateTilesResult CreateTiles(
            ToolContext context,
            [ToolParam("The sprites: asset paths of pictures imported as sprites, path#name, guids or ids; up to 500.")] string[] sprites,
            [ToolParam("The folder of the new files, such as Assets/Tiles; it must exist.")] string folder,
            [ToolParam("What a tile collides with in a map with a collider: Sprite, the outline of the sprite; Grid, the whole cell; or None.")]
            Tile.ColliderType colliderType = Tile.ColliderType.Sprite)
        {
            Require(sprites.Length > 0, "'sprites' is empty.", "Give at least one sprite.");
            Require(
                sprites.Length <= MaxSprites,
                string.Format(CultureInfo.InvariantCulture, "'sprites' has {0} sprites, more than {1}.", sprites.Length, MaxSprites),
                "Split them into several calls.");
            var root = (folder ?? "").Trim().Replace('\\', '/').TrimEnd('/');
            Require(root.Length > 0, "'folder' must not be empty.");

            var planned = new List<(Sprite Sprite, string Source, string Path)>();
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var reference in sprites)
            {
                var sprite = FindSprite(context, reference, out var source);
                Require(
                    sprite.name.Length > 0 && sprite.name.IndexOf('/') < 0 && sprite.name.IndexOf('\\') < 0,
                    $"The sprite '{reference}' has a name that cannot be a file name: '{sprite.name}'.");
                var path = AssetPaths.ResolveNew($"{root}/{sprite.name}.asset");
                Require(
                    taken.Add(path),
                    $"Two sprites would be the file '{path}'.", "Each sprite once; put sprites with the same name into different folders with two calls.");
                planned.Add((sprite, source, path));
            }

            var result = new CreateTilesResult();
            foreach (var (sprite, source, path) in planned)
            {
                var tile = ScriptableObject.CreateInstance<Tile>();
                tile.sprite = sprite;
                tile.colliderType = colliderType;
                context.Files.RegisterCreated(path);
                AssetDatabase.CreateAsset(tile, path);
                if (!AssetDatabase.Contains(tile))
                {
                    Object.DestroyImmediate(tile);
                    throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not create '{path}'.", "The reason is in the Unity console.");
                }

                result.Tiles.Add(new TileAssetInfo { Path = path, Sprite = source });
            }

            ToolLog.Trace($"create_tiles: {result.Tiles.Count} tiles in '{ToolLog.Short(root)}', collider {colliderType}, request {context.RequestId}");
            return result;
        }

        [BridgeTool(
            "paint_tiles",
            "Paints tiles on a tile map: single cells, rectangles, lines, fills and clearing. The operations run in order, each one on the result of those before it, "
            + "so a rect with 'outline' and a fill inside of it in one call make a room with a floor. Everything is checked before the first cell changes; "
            + "the whole call is one change, which one undo removes. Up to 100 operations and 100000 cells. Cells are in the layer z = 0. "
            + "Gives the number of changed cells and the bounds of the tiles after it; get_tilemap shows the map.",
            Category = Category, Modes = ToolModes.Edit, SupportsDryRun = true)]
        public static PaintTilesResult PaintTiles(
            ToolContext context,
            [ToolParam("Id or path of the object with the Tilemap; inside of a prefab file: Assets/Level.prefab#/Grid/Ground.")] string target,
            [ToolParam("The operations, in order.")] List<TileOp> ops)
        {
            Require(ops is { Count: > 0 }, "'ops' is empty.", "Give at least one operation.");
            Require(
                ops.Count <= TilePlan.MaxOps,
                string.Format(CultureInfo.InvariantCulture, "'ops' has {0} operations, more than {1}.", ops.Count, TilePlan.MaxOps),
                "Split them into several calls.");
            var found = FindMap(context, target);
            var tiles = ResolveTiles(context, ops);
            var plan = new TilePlan(found);
            for (var i = 0; i < ops.Count; i++)
            {
                plan.Apply(i, ops[i], tiles[i]);
            }

            // Last: a map in a prefab file is opened for the change.
            var map = SceneAccess.Editable(context, found, target);
            var cells = new List<Vector3Int>();
            var values = new List<TileBase?>();
            foreach (var pair in plan.Tiles)
            {
                var cell = new Vector3Int(pair.Key.x, pair.Key.y, 0);
                if (map.GetTile(cell) != pair.Value)
                {
                    cells.Add(cell);
                    values.Add(pair.Value);
                }
            }

            if (cells.Count > 0)
            {
                // SetTile does not tell Undo itself; one write keeps the call one step of Undo.
                Undo.RegisterCompleteObjectUndo(map, "Paint tiles");
                map.SetTiles(cells.ToArray(), values.ToArray());
                SceneAccess.MarkDirty(map.gameObject);
            }

            var bounds = TileScan.Bounds(map);
            ToolLog.Trace(string.Format(
                CultureInfo.InvariantCulture,
                "paint_tiles: '{0}', {1} ops, {2} cells, {3} changed, bounds {4}, dry run {5}, request {6}",
                ToolLog.Short(map.name), ops.Count, plan.Cells, cells.Count, bounds?.ToString() ?? "none", context.IsDryRun, context.RequestId));
            return new PaintTilesResult
            {
                Object = new ObjectRef { Id = context.Objects.GetId(map.gameObject), Name = map.name },
                Changed = cells.Count,
                Cells = plan.Cells,
                Bounds = bounds is { } b ? TileArea.Of(b) : null
            };
        }

        [BridgeTool(
            "get_tilemap",
            "Shows a tile map as text: a string for each row from the top, a symbol for each cell, '.' for no tile, with the legend of the symbols, "
            + "the bounds of the tiles and how many there are of each. By default a tile gets the first letter of its name, or the next free letter when that one is taken. "
            + "At most 100 x 100 cells: without 'area' a larger map shows its top left part with 'truncated'. Cells are in the layer z = 0. "
            + "With more kinds of tiles than letters and digits, only the tiles of the cells shown get symbols.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static TilemapView GetTilemap(
            ToolContext context,
            [ToolParam("Id or path of the object with the Tilemap; inside of a prefab file: Assets/Level.prefab#/Grid/Ground.")] string target,
            [ToolParam("The cells to show, {min: {x, y}, max: {x, y}}, both included, up to 100 x 100. Default: the bounds of the tiles.")] TileArea? area = null,
            [ToolParam("Symbols for tiles, such as {\"#\": \"Assets/Tiles/Wall.asset\"}: one character each, not '.' or a space. Tiles that are not in it get letters.")]
            Dictionary<string, string>? legend = null)
        {
            if (area != null)
            {
                Require(area.Min != null && area.Max != null, "'area' needs 'min' and 'max'.");
                Require(area.Max.X >= area.Min.X && area.Max.Y >= area.Min.Y, "'area' must have 'max' not below 'min' in x and y.");
                Require(
                    (long)area.Max.X - area.Min.X < MaxSide && (long)area.Max.Y - area.Min.Y < MaxSide,
                    "'area' must be at most 100 x 100 cells.", "Read a larger map in parts.");
                Require(
                    Math.Abs((long)area.Min.X) <= TilePlan.MaxCoordinate && Math.Abs((long)area.Min.Y) <= TilePlan.MaxCoordinate
                    && Math.Abs((long)area.Max.X) <= TilePlan.MaxCoordinate && Math.Abs((long)area.Max.Y) <= TilePlan.MaxCoordinate,
                    string.Format(CultureInfo.InvariantCulture, "'area' must be at most {0} from 0 in x and y.", TilePlan.MaxCoordinate));
            }

            var map = FindMap(context, target);
            var given = new Dictionary<TileBase, char>();
            foreach (var pair in legend ?? new Dictionary<string, string>())
            {
                Require(
                    pair.Key.Length == 1 && pair.Key[0] != '.' && !char.IsWhiteSpace(pair.Key[0]) && !char.IsSurrogate(pair.Key[0]),
                    $"The legend symbol '{pair.Key}' must be one character, not '.' or a space.");
                var tile = FindTile(context, pair.Value);
                Require(!given.ContainsKey(tile), $"The legend gives two symbols to the tile '{pair.Value}'.");
                given[tile] = pair.Key[0];
            }

            var counts = new Dictionary<TileBase, int>();
            var total = 0;
            foreach (var (_, tile) in TileScan.Occupied(map))
            {
                counts[tile] = counts.TryGetValue(tile, out var n) ? n + 1 : 1;
                total++;
            }

            var references = counts.Keys.ToDictionary(t => t, t => ClipBuilder.ReferenceTo(context, t) ?? t.name);
            var bounds = TileScan.Bounds(map);
            var view = new TilemapView
            {
                Object = new ObjectRef { Id = context.Objects.GetId(map.gameObject), Name = map.name },
                Bounds = bounds is { } b ? TileArea.Of(b) : null,
                Total = total,
                Counts = counts.OrderByDescending(p => p.Value).ThenBy(p => references[p.Key], StringComparer.Ordinal)
                    .Select(p => new TileCount { Tile = references[p.Key], Count = p.Value }).ToList()
            };

            var shown = area;
            if (shown == null && bounds is { } all)
            {
                view.Truncated = all.width > MaxSide || all.height > MaxSide;
                // The top left part: rows are read from the top.
                shown = new TileArea
                {
                    Min = new TileCell(all.xMin, Math.Max(all.yMin, all.yMax - MaxSide)),
                    Max = new TileCell(Math.Min(all.xMax, all.xMin + MaxSide) - 1, all.yMax - 1)
                };
            }

            var block = shown != null ? map.GetTilesBlock(new BoundsInt(shown.Min.X, shown.Min.Y, 0, shown.Width, shown.Height, 1)) : null;

            // Every tile of the map gets its symbol, so that the parts of a large map read alike; with more kinds than symbols, only the tiles shown.
            var symbols = Assign(counts.Keys, given, references);
            if (symbols == null && block != null)
            {
                symbols = Assign(new HashSet<TileBase>(block.Where(t => t != null)), given, references);
            }

            if (symbols == null)
            {
                var kinds = block != null ? block.Where(t => t != null).Distinct().Count() : counts.Count;
                throw Invalid(
                    string.Format(CultureInfo.InvariantCulture, "The cells shown have {0} kinds of tiles, more than the {1} letters and digits for them.", kinds, Symbols.Length),
                    "Give 'legend' with symbols for some of the tiles, such as {\"#\": \"Assets/Tiles/Wall.asset\"}: any character but '.' and spaces; or a smaller 'area'.");
            }

            view.Legend = symbols.OrderBy(p => p.Value).ToDictionary(p => p.Value.ToString(), p => references[p.Key]);
            if (shown != null)
            {
                view.Area = shown;
                var width = shown.Width;
                var height = shown.Height;
                var row = new char[width];
                for (var y = height - 1; y >= 0; y--)
                {
                    for (var x = 0; x < width; x++)
                    {
                        var tile = block![x + (y * width)];
                        row[x] = tile != null && symbols.TryGetValue(tile, out var symbol) ? symbol : '.';
                    }

                    view.Map.Add(new string(row));
                }
            }

            ToolLog.Trace(string.Format(
                CultureInfo.InvariantCulture,
                "get_tilemap: '{0}', {1} tiles of {2} kinds, area {3}, truncated {4}, request {5}",
                ToolLog.Short(map.name), total, counts.Count, shown != null ? $"{shown.Width}x{shown.Height}" : "none", view.Truncated, context.RequestId));
            return view;
        }

        // The symbols of the tiles: those of 'legend', then letters from the names; null when there are not enough.
        private static Dictionary<TileBase, char>? Assign(IEnumerable<TileBase> tiles, Dictionary<TileBase, char> given, Dictionary<TileBase, string> references)
        {
            var list = tiles.ToList();
            var symbols = new Dictionary<TileBase, char>();
            var taken = new HashSet<char>();
            foreach (var tile in list)
            {
                if (given.TryGetValue(tile, out var symbol))
                {
                    symbols[tile] = symbol;
                    taken.Add(symbol);
                }
            }

            var unnamed = list.Where(t => !symbols.ContainsKey(t)).OrderBy(t => t.name, StringComparer.Ordinal).ThenBy(t => references[t], StringComparer.Ordinal);
            foreach (var tile in unnamed)
            {
                if (Pick(tile.name, taken) is not { } symbol)
                {
                    return null;
                }

                symbols[tile] = symbol;
            }

            return symbols;
        }

        // The next free symbol from the first letter of the name.
        private static char? Pick(string name, HashSet<char> taken)
        {
            var first = name.Length > 0 ? Symbols.IndexOf(char.ToUpperInvariant(name[0])) : -1;
            var start = Math.Max(first, 0);
            for (var i = 0; i < Symbols.Length; i++)
            {
                var symbol = Symbols[(start + i) % Symbols.Length];
                if (taken.Add(symbol))
                {
                    return symbol;
                }
            }

            return null;
        }

        /// <exception cref="ToolException">There is no such object, or it has no Tilemap.</exception>
        private static Tilemap FindMap(ToolContext context, string target)
        {
            var found = context.Objects.Resolve<Object>(target);
            var go = found as GameObject ?? (found as Component)?.gameObject;
            var map = go != null ? go.GetComponent<Tilemap>() : null;
            if (map == null)
            {
                throw Invalid($"'{target}' has no Tilemap.", "Give the object of a tile map, such as one made by create_tilemap.");
            }

            // The Tilemap is a GridLayout itself: the Grid is above it. A prefab whose root is the map has none, and its cells are rectangular.
            var layout = map.transform.parent != null ? map.transform.parent.GetComponentInParent<Grid>(true) : null;
            if (layout != null)
            {
                RequireRectangular(layout, $"The Tilemap of '{target}'");
            }

            return map;
        }

        /// <exception cref="ToolException">The grid is hexagonal or isometric.</exception>
        private static void RequireRectangular(GridLayout layout, string what)
        {
            if (layout.cellLayout != GridLayout.CellLayout.Rectangle)
            {
                throw Invalid(
                    $"{what} has the cell layout {layout.cellLayout}; the tile tools work only with Rectangle.",
                    "Hexagonal and isometric maps are not supported: use a Grid with the cell layout Rectangle.");
            }
        }

        // One tile asset for each operation but clear, before anything is planned.
        private static TileBase?[] ResolveTiles(ToolContext context, List<TileOp> ops)
        {
            var known = new Dictionary<string, TileBase>(StringComparer.Ordinal);
            var tiles = new TileBase?[ops.Count];
            for (var i = 0; i < ops.Count; i++)
            {
                var op = ops[i];
                var name = string.Format(CultureInfo.InvariantCulture, "ops[{0}]", i);
                Require(op != null, $"{name} is null.");
                if (op!.Kind == TileOpKind.Clear)
                {
                    Require(op.Tile == null, $"{name}: clear takes no 'tile'.");
                    continue;
                }

                Require(
                    !string.IsNullOrWhiteSpace(op.Tile),
                    $"{name}: {op.Kind.ToString().ToLowerInvariant()} needs 'tile'.", "Give the asset path of a tile, such as one made by create_tiles.");
                var reference = op.Tile!.Trim();
                if (!known.TryGetValue(reference, out var tile))
                {
                    tile = FindTile(context, reference);
                    known[reference] = tile;
                }

                tiles[i] = tile;
            }

            return tiles;
        }

        /// <exception cref="ToolException">Not one tile.</exception>
        private static TileBase FindTile(ToolContext context, string reference)
        {
            return Find<TileBase>(context, reference, "is not a tile", "Give a tile asset; create_tiles makes them from sprites.");
        }

        /// <exception cref="ToolException">Not one sprite.</exception>
        internal static Sprite FindSprite(ToolContext context, string reference, out string source)
        {
            var sprite = Find<Sprite>(context, reference, "has no Sprite", "Give a picture that is imported as a sprite: set_import_settings with textureType 8.");
            source = ClipBuilder.ReferenceTo(context, sprite)!;
            return sprite;
        }

        private static T Find<T>(ToolContext context, string reference, string wrong, string hint)
            where T : Object
        {
            var text = (reference ?? "").Trim();
            // An asset of another kind, such as the sprite of a tile, is a wrong argument, not a missing object: also by guid or path#name.
            var hash = text.LastIndexOf('#');
            var file = text.Length == 32 && text.All(Uri.IsHexDigit) ? AssetDatabase.GUIDToAssetPath(text)
                : hash > 0 && text.IndexOf("#/", StringComparison.Ordinal) < 0 && !AssetDatabase.AssetPathExists(text) ? text.Substring(0, hash)
                : text;
            if (file.Length > 0 && AssetDatabase.AssetPathExists(file) && !AssetDatabase.LoadAllAssetsAtPath(file).OfType<T>().Any())
            {
                throw Invalid($"'{text}' {wrong}.", hint);
            }

            return (T)ClipBuilder.ResolveObject(context, text, typeof(T), out _);
        }

        // A new object, in the scene or prefab of its parent, known to Undo.
        private static GameObject Create(string name, GameObject? parent)
        {
            var go = new GameObject(name);
            if (parent != null && SceneAccess.IsInPrefab(parent))
            {
                // Before Undo learns of it: the open scene must not count as changed.
                SceneManager.MoveGameObjectToScene(go, parent.scene);
            }

            Undo.RegisterCreatedObjectUndo(go, "Create " + go.name);
            if (parent != null)
            {
                go.layer = parent.layer;
                go.transform.SetParent(parent.transform, false);
            }

            return go;
        }

        private static void AddCollider(GameObject map, TilemapCollider collider)
        {
            if (collider == TilemapCollider.None)
            {
                return;
            }

            if (collider == TilemapCollider.Composite)
            {
                // First the body: a CompositeCollider2D would add a dynamic one, and the level would fall.
                Undo.AddComponent<Rigidbody2D>(map).bodyType = RigidbodyType2D.Static;
            }

            var tiles = Undo.AddComponent<TilemapCollider2D>(map);
            if (collider == TilemapCollider.Composite)
            {
                Undo.AddComponent<CompositeCollider2D>(map);
                tiles.compositeOperation = Collider2D.CompositeOperation.Merge;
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
