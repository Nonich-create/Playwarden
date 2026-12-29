#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Playwarden.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Playwarden.Tools
{
    /// <summary>Cells of equal size, row by row from the top left corner of the picture.</summary>
    public sealed class SheetGrid
    {
        [ToolParam("Size of one cell in pixels, {x, y}. Give either this or 'columns' and 'rows'.")]
        public Vector2? CellSize { get; set; }

        [ToolParam("How many cells a row has. With 'rows', instead of 'cellSize'.")]
        public int? Columns { get; set; }

        [ToolParam("How many rows of cells there are. With 'columns', instead of 'cellSize'.")]
        public int? Rows { get; set; }

        [ToolParam("Pixels left of and above the first cell, {x, y}. Default: 0, 0.")]
        public Vector2? Offset { get; set; }

        [ToolParam("Pixels between cells, {x, y}. Default: 0, 0.")]
        public Vector2? Padding { get; set; }

        [ToolParam("True (the default): a cell whose pixels are all transparent becomes no sprite.")]
        public bool? SkipEmpty { get; set; }
    }

    /// <summary>One sprite for each island of pixels that are not transparent.</summary>
    public sealed class SheetIslands
    {
        [ToolParam("An island that is narrower or lower than this many pixels becomes no sprite. Default: 4.")]
        public int? MinSize { get; set; }
    }

    /// <summary>Pixels of the picture file, counted from its bottom left corner as Unity does.</summary>
    public sealed class SheetRect
    {
        public int X { get; set; }

        public int Y { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }
    }

    public sealed class SheetSprite
    {
        public string Name { get; set; } = "";

        public SheetRect Rect { get; set; } = new SheetRect();
    }

    public sealed class SliceSheetResult
    {
        public string Texture { get; set; } = "";

        public List<SheetSprite> Sprites { get; set; } = new List<SheetSprite>();

        /// <summary>The sprites that had their name before: references to them stay.</summary>
        public List<string> Kept { get; set; } = new List<string>();

        /// <summary>The kept sprites that are another part of the picture now: what refers to them shows another frame.</summary>
        public List<string> Moved { get; set; } = new List<string>();

        /// <summary>The sprites that are there no more.</summary>
        public List<string> Removed { get; set; } = new List<string>();

        /// <summary>What the slicing may have got wrong: pixels that belong to no cell, a picture that Unity scales down.</summary>
        public string? Note { get; set; }
    }

    public static class SpriteSheetTools
    {
        private const string Category = "Asset";
        private const int MaxSprites = 2048;
        private const int MaxCells = 16384;
        private const int MaxIslands = 16384;
        private const int MaxPixels = 16384;
        private const int DefaultMinSize = 4;
        private const int MaxListed = 10;

        [BridgeTool(
            "slice_sprite_sheet",
            "Cuts a picture into sprites and imports it again: by a grid of equal cells ('grid'), or one sprite for each island of pixels "
            + "that are not transparent ('auto'). The sprites are named after the file with a number, row by row from the top, such as "
            + "Hero_0 in Hero.png, and are referred to as Assets/Art/Hero.png#Hero_0. The old slicing is replaced as a whole; a sprite that keeps "
            + "its name keeps its references, and 'moved' lists those that are another part of the picture now: what refers to them shows another frame. "
            + "A slicing that would remove a sprite that an asset or an open scene uses is refused unless "
            + "'allowRemove' is set; the check does not see code that loads sprites by name. A picture of the texture type Default becomes a Sprite. "
            + "Reading the pixels, for 'auto' and for skipping empty cells, needs a PNG or JPG file.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit)]
        public static SliceSheetResult SliceSpriteSheet(
            ToolContext context,
            [ToolParam("The picture: its path, guid or id.")] string texture,
            [ToolParam("Cut into equal cells. Give either 'grid' or 'auto'.")] SheetGrid? grid = null,
            [ToolParam("Cut around the islands of pixels that are not transparent; {} takes the defaults. Give either 'grid' or 'auto'.")] SheetIslands? auto = null,
            [ToolParam("The pivot of every sprite, {x, y} from 0 to 1 of its size from the bottom left corner. Default: 0.5, 0.5.")] Vector2? pivot = null,
            [ToolParam("Pixels of the picture in one unit of the world. Default: as the picture has it.")] float? pixelsPerUnit = null,
            [ToolParam("True: remove sprites although something uses them; those references break.")] bool allowRemove = false)
        {
            if ((grid == null) == (auto == null))
            {
                throw Invalid("Give exactly one of 'grid' and 'auto'.", "'grid' cuts equal cells; 'auto' cuts around what is drawn.");
            }

            if (pivot is { } given && !(given.x >= 0 && given.x <= 1 && given.y >= 0 && given.y <= 1))
            {
                throw Invalid("'pivot' must be from 0 to 1 in x and in y.", "It is relative to the size of a sprite: {x: 0.5, y: 0} is the middle of its bottom.");
            }

            if (pixelsPerUnit is { } unit && !(unit > 0 && unit < float.PositiveInfinity))
            {
                throw Invalid($"'pixelsPerUnit' must be a number above 0, got {unit.ToString(CultureInfo.InvariantCulture)}.");
            }

            var path = AssetPaths.ResolveEditable(context, texture);
            AssetPaths.RequireWritable(path);
            if (!(AssetImporter.GetAtPath(path) is TextureImporter importer))
            {
                throw Invalid($"'{path}' is not a picture that Unity imports as a texture.", "Give a PNG, JPG or another picture file.");
            }

            if (importer.textureType != TextureImporterType.Default && importer.textureType != TextureImporterType.Sprite)
            {
                throw Invalid(
                    $"'{path}' has the texture type {importer.textureType}, so it is not made of sprites. Nothing was changed.",
                    "If it is meant to be one, set textureType to 8 with set_import_settings first.");
            }

            importer.GetSourceTextureWidthAndHeight(out var width, out var height);
            var notes = new List<string>();
            var rects = grid != null ? CutGrid(path, grid, width, height, notes) : CutIslands(path, auto!);
            if (rects.Count == 0)
            {
                throw Invalid(
                    $"Nothing to cut in '{path}': no sprite would be made. Nothing was changed.",
                    grid != null ? "All cells are transparent." : "All pixels are transparent, or every island is smaller than 'minSize'.");
            }

            RequireFewEnough(rects.Count);
            var stem = Path.GetFileNameWithoutExtension(path);
            var names = rects.Select((_, i) => stem + "_" + i.ToString(CultureInfo.InvariantCulture)).ToList();
            var old = SpritesOf(path);
            var byName = ByName(old);
            var kept = names.Where(byName.ContainsKey).ToList();
            var ids = kept.ToDictionary(n => n, n => IdOf(byName[n]), StringComparer.Ordinal);
            // Of several sprites with one name only the first can hand its id over: the others go.
            var gone = old.Where(s => !ids.ContainsKey(s.name) || byName[s.name] != s).ToList();
            var removed = gone.Select(s => s.name).Distinct().OrderBy(n => n.Length).ThenBy(n => n, StringComparer.Ordinal).ToList();
            if (gone.Count > 0 && !allowRemove)
            {
                RequireUnused(context, path, gone);
            }

            OpenUiDocuments.RequireSaved(new[] { path }, "the import makes Unity ask the user which version to keep");
            AssetEditTools.SavePending(path);
            context.Files.Backup(path);

            if (importer.textureType == TextureImporterType.Default)
            {
                // What the Inspector does when the type is switched to Sprite.
                importer.textureType = TextureImporterType.Sprite;
                importer.mipmapEnabled = false;
                importer.alphaIsTransparency = true;
            }

            // The rects are in pixels of the file: a picture stretched to a power of two would not match them.
            importer.npotScale = TextureImporterNPOTScale.None;
            importer.spriteImportMode = SpriteImportMode.Multiple;
            if (pixelsPerUnit is { } pixels)
            {
                importer.spritePixelsPerUnit = pixels;
            }

            var point = pivot ?? new Vector2(0.5f, 0.5f);
            var alignment = point == new Vector2(0.5f, 0.5f) ? SpriteAlignment.Center : SpriteAlignment.Custom;
            var sheet = rects
                .Select((r, i) => new SpriteMetaData { name = names[i], rect = new Rect(r.x, r.y, r.width, r.height), pivot = point, alignment = (int)alignment })
                .ToArray();
            var guids = SpriteGuidsOf(importer);
#pragma warning disable CS0618 // The sprite editor package, which replaces it, is not a dependency of this package.
            var before = new HashSet<(string, Rect)>(importer.spritesheet.Select(s => (s.name, s.rect)));
            importer.spritesheet = sheet;
#pragma warning restore CS0618
            var moved = sheet.Where(s => ids.ContainsKey(s.name) && !before.Contains((s.name, s.rect))).Select(s => s.name).ToList();
            KeepIds(importer, ids, guids);
            importer.SaveAndReimport();
            CheckSliced(path, names, ids);
            if (Math.Max(width, height) > importer.maxTextureSize)
            {
                notes.Add($"The picture of {width}x{height} pixels is larger than its maxTextureSize {importer.maxTextureSize}, so Unity scales it down and the frames lose detail; "
                          + "set_import_settings can raise it.");
            }

            ToolLog.Trace($"slice_sprite_sheet '{path}' ({width}x{height}, {(grid != null ? "grid" : "islands")}): {names.Count} sprites, "
                          + $"{kept.Count} kept, {moved.Count} of them moved, {removed.Count} removed{(removed.Count > 0 ? $" ({ToolLog.Short(string.Join(", ", removed))}), allowRemove {allowRemove}" : "")}.");
            return new SliceSheetResult
            {
                Texture = path,
                Sprites = rects.Select((r, i) => new SheetSprite { Name = names[i], Rect = new SheetRect { X = r.x, Y = r.y, Width = r.width, Height = r.height } }).ToList(),
                Kept = kept,
                Moved = moved,
                Removed = removed,
                Note = notes.Count > 0 ? string.Join(" ", notes) : null
            };
        }

        // ----- where to cut -----

        private static List<RectInt> CutGrid(string path, SheetGrid grid, int width, int height, List<string> notes)
        {
            var bySize = grid.CellSize != null;
            if (bySize == (grid.Columns != null || grid.Rows != null) || (!bySize && (grid.Columns == null || grid.Rows == null)))
            {
                throw Invalid("'grid' needs either 'cellSize', or both 'columns' and 'rows'.");
            }

            var offset = Whole(grid.Offset ?? Vector2.zero, "grid.offset", 0);
            var padding = Whole(grid.Padding ?? Vector2.zero, "grid.padding", 0);
            Vector2Int cell;
            int columns, rows;
            if (bySize)
            {
                cell = Whole(grid.CellSize!.Value, "grid.cellSize", 1);
                columns = (width - offset.x + padding.x) / (cell.x + padding.x);
                rows = (height - offset.y + padding.y) / (cell.y + padding.y);
            }
            else
            {
                columns = grid.Columns!.Value;
                rows = grid.Rows!.Value;
                if (columns < 1 || rows < 1 || columns > MaxPixels || rows > MaxPixels)
                {
                    throw Invalid($"'grid.columns' and 'grid.rows' must be from 1 to {MaxPixels}.");
                }

                cell = new Vector2Int(
                    (int)((width - offset.x - (long)padding.x * (columns - 1)) / columns),
                    (int)((height - offset.y - (long)padding.y * (rows - 1)) / rows));
            }

            if (cell.x < 1 || cell.y < 1 || columns < 1 || rows < 1)
            {
                throw Invalid($"The grid does not fit into the picture of {width}x{height} pixels. Nothing was changed.", "Check the size of the cells, the offset and the padding.");
            }

            if ((long)columns * rows > MaxCells)
            {
                throw Invalid($"The grid has {(long)columns * rows} cells, and {MaxCells} is the limit.", "Use larger cells.");
            }

            // Wrong numbers for the grid mostly show in what is left over; a gap or a margin after the last cell is not that.
            var right = width - offset.x - columns * cell.x - (columns - 1) * padding.x;
            var bottom = height - offset.y - rows * cell.y - (rows - 1) * padding.y;
            static bool IsOdd(int left, int gap, int margin) => left > 0 && left != gap && left != margin && left != gap + margin;
            if (IsOdd(right, padding.x, offset.x) || IsOdd(bottom, padding.y, offset.y))
            {
                notes.Add($"The {columns}x{rows} cells of {cell.x}x{cell.y} pixels leave {right} pixels at the right and {bottom} at the bottom of the picture in no cell: "
                          + "check that this is the size of a frame.");
            }

            var cells = new List<RectInt>();
            for (var row = 0; row < rows; row++)
            {
                var y = height - offset.y - row * (cell.y + padding.y) - cell.y;
                for (var column = 0; column < columns; column++)
                {
                    cells.Add(new RectInt(offset.x + column * (cell.x + padding.x), y, cell.x, cell.y));
                }
            }

            if (grid.SkipEmpty == false)
            {
                return cells;
            }

            var picture = ReadPixels(path, "or pass grid.skipEmpty: false");
            return cells.Where(c => HasPixels(picture, c)).ToList();
        }

        private static List<RectInt> CutIslands(string path, SheetIslands auto)
        {
            var minSize = auto.MinSize ?? DefaultMinSize;
            if (minSize < 1)
            {
                throw Invalid("'auto.minSize' must be at least 1.");
            }

            var picture = ReadPixels(path, "or cut it with 'grid' and grid.skipEmpty: false");
            var islands = Islands(picture.Pixels, picture.Width, picture.Height);
            if (islands.Count > MaxIslands)
            {
                throw Invalid(
                    $"The picture has {islands.Count} separate islands of pixels, and {MaxIslands} is the limit.",
                    "Its background may not be transparent, or it is noise: cut it with 'grid'.");
            }

            var rects = MergeOverlapping(islands).Where(r => r.width >= minSize && r.height >= minSize).ToList();
            RequireFewEnough(rects.Count);
            return InReadingOrder(rects);
        }

        private static void RequireFewEnough(int sprites)
        {
            if (sprites > MaxSprites)
            {
                throw Invalid($"The picture would be cut into {sprites} sprites, and {MaxSprites} is the limit.", "Use larger cells, or a larger 'minSize'.");
            }
        }

        private readonly struct Picture
        {
            public Picture(Color32[] pixels, int width, int height)
            {
                Pixels = pixels;
                Width = width;
                Height = height;
            }

            /// <summary>Row by row from the bottom.</summary>
            public Color32[] Pixels { get; }

            public int Width { get; }

            public int Height { get; }
        }

        // The pixels of the file itself: the imported texture may be smaller, compressed or not readable.
        private static Picture ReadPixels(string path, string otherwise)
        {
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension != ".png" && extension != ".jpg" && extension != ".jpeg")
            {
                throw Invalid($"The pixels of '{path}' cannot be read: only of PNG and JPG files.", $"Save the picture as PNG, {otherwise}.");
            }

            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                if (!texture.LoadImage(File.ReadAllBytes(AssetPaths.FullPath(path))))
                {
                    throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity cannot read the picture '{path}'.", "The file may be damaged or have the wrong extension.");
                }

                return new Picture(texture.GetPixels32(), texture.width, texture.height);
            }
            finally
            {
                Object.DestroyImmediate(texture);
            }
        }

        private static bool HasPixels(Picture picture, RectInt cell)
        {
            for (var y = Math.Max(0, cell.yMin); y < Math.Min(picture.Height, cell.yMax); y++)
            {
                for (var x = Math.Max(0, cell.xMin); x < Math.Min(picture.Width, cell.xMax); x++)
                {
                    if (picture.Pixels[y * picture.Width + x].a > 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        // The bounds of the pixels that touch, also by a corner. Goes over the picture once, row by row, joining runs of pixels.
        private static List<RectInt> Islands(Color32[] pixels, int width, int height)
        {
            var parents = new List<int>();
            var bounds = new List<(int XMin, int YMin, int XMax, int YMax)>();
            var below = new List<(int Start, int End, int Island)>();
            var current = new List<(int Start, int End, int Island)>();

            int Root(int island)
            {
                while (parents[island] != island)
                {
                    parents[island] = parents[parents[island]];
                    island = parents[island];
                }

                return island;
            }

            for (var y = 0; y < height; y++)
            {
                current.Clear();
                var first = 0;
                var x = 0;
                while (x < width)
                {
                    if (pixels[y * width + x].a == 0)
                    {
                        x++;
                        continue;
                    }

                    var start = x;
                    while (x < width && pixels[y * width + x].a > 0)
                    {
                        x++;
                    }

                    var end = x - 1;
                    while (first < below.Count && below[first].End < start - 1)
                    {
                        first++;
                    }

                    var island = -1;
                    for (var i = first; i < below.Count && below[i].Start <= end + 1; i++)
                    {
                        var other = Root(below[i].Island);
                        if (island < 0)
                        {
                            island = other;
                        }
                        else if (other != island)
                        {
                            parents[other] = island;
                            var (a, b) = (bounds[island], bounds[other]);
                            bounds[island] = (Math.Min(a.XMin, b.XMin), Math.Min(a.YMin, b.YMin), Math.Max(a.XMax, b.XMax), Math.Max(a.YMax, b.YMax));
                        }
                    }

                    if (island < 0)
                    {
                        island = parents.Count;
                        parents.Add(island);
                        bounds.Add((start, y, end, y));
                    }
                    else
                    {
                        var a = bounds[island];
                        bounds[island] = (Math.Min(a.XMin, start), a.YMin, Math.Max(a.XMax, end), y);
                    }

                    current.Add((start, end, island));
                }

                (below, current) = (current, below);
            }

            return bounds.Where((_, i) => parents[i] == i)
                .Select(b => new RectInt(b.XMin, b.YMin, b.XMax - b.XMin + 1, b.YMax - b.YMin + 1))
                .ToList();
        }

        // Parts of one frame, such as a spark next to a sword, often lie inside of the bounds of the rest: they are one sprite.
        private static List<RectInt> MergeOverlapping(List<RectInt> rects)
        {
            while (true)
            {
                var sorted = rects.OrderBy(r => r.xMin).ToList();
                var taken = new bool[sorted.Count];
                var merged = new List<RectInt>(sorted.Count);
                for (var i = 0; i < sorted.Count; i++)
                {
                    if (taken[i])
                    {
                        continue;
                    }

                    var rect = sorted[i];
                    for (var j = i + 1; j < sorted.Count && sorted[j].xMin < rect.xMax; j++)
                    {
                        if (!taken[j] && rect.Overlaps(sorted[j]))
                        {
                            taken[j] = true;
                            var other = sorted[j];
                            rect.SetMinMax(Vector2Int.Min(rect.min, other.min), Vector2Int.Max(rect.max, other.max));
                        }
                    }

                    merged.Add(rect);
                }

                if (merged.Count == rects.Count)
                {
                    return merged;
                }

                rects = merged;
            }
        }

        // Rows from the top, each from left to right. A rect belongs to a row when its middle is within the height of the row.
        private static List<RectInt> InReadingOrder(List<RectInt> rects)
        {
            var left = rects.OrderByDescending(r => r.yMax).ThenBy(r => r.xMin).ToList();
            var ordered = new List<RectInt>(left.Count);
            while (left.Count > 0)
            {
                var row = new List<RectInt> { left[0] };
                var (bottom, top) = (left[0].yMin, left[0].yMax);
                left.RemoveAt(0);
                for (var i = 0; i < left.Count;)
                {
                    var middle = left[i].yMin + left[i].height / 2f;
                    if (middle >= bottom && middle <= top)
                    {
                        bottom = Math.Min(bottom, left[i].yMin);
                        row.Add(left[i]);
                        left.RemoveAt(i);
                    }
                    else
                    {
                        i++;
                    }
                }

                ordered.AddRange(row.OrderBy(r => r.xMin));
            }

            return ordered;
        }

        // ----- references -----

        private static List<Sprite> SpritesOf(string path)
        {
            return AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().ToList();
        }

        private static Dictionary<string, Sprite> ByName(List<Sprite> sprites)
        {
            return sprites.GroupBy(s => s.name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        }

        private static long IdOf(Object sprite)
        {
            return AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out _, out long id) ? id : 0;
        }

        // ReferenceIndex knows who uses the picture; which of its sprites is used is looked up in each of those.
        private static void RequireUnused(ToolContext context, string path, List<Sprite> removed)
        {
            ReferenceIndex.Ensure(context.ReportProgress, context.CancellationToken);
            var guid = AssetDatabase.AssetPathToGUID(path);
            var reference = new Regex("fileID[^0-9-]{0,4}(-?[0-9]+)[\\s\\S]{0,12}?guid[^0-9a-f]{0,6}" + guid, RegexOptions.CultureInvariant);
            var places = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
            var referrers = ReferenceIndex.ReferencesTo(new[] { path });
            // What such an asset refers to now may differ from what its file says.
            var unsaved = new HashSet<string>(UnsavedAssets.Find(_ => true), StringComparer.Ordinal);
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && stage.scene.isDirty)
            {
                unsaved.Add(stage.assetPath);
            }

            foreach (var referrer in referrers)
            {
                IEnumerable<Sprite> used;
                switch (referrer.Kind)
                {
                    case ReferenceKinds.UnsavedScene:
                        used = UsedByScene(referrer.Path, removed);
                        break;
                    case ReferenceKinds.UnsavedAsset:
                        used = UsedInMemory(referrer.Path, removed);
                        break;
                    case ReferenceKinds.BuildSettings:
                        continue;
                    default:
                        used = UsedInFile(referrer.Path, reference, removed);
                        if (unsaved.Contains(referrer.Path))
                        {
                            used = used.Union(UsedInMemory(referrer.Path, removed));
                        }

                        break;
                }

                var names = used.Select(s => s.name).ToList();
                if (names.Count > 0)
                {
                    places[referrer.Path] = names;
                }
            }

            if (places.Count == 0)
            {
                return;
            }

            var listed = places.Take(MaxListed).Select(p => $"{p.Key} ({string.Join(", ", p.Value.Take(MaxListed))}{(p.Value.Count > MaxListed ? ", ..." : "")})");
            throw Invalid(
                $"The new slicing would remove sprites of '{path}' that are used: {string.Join("; ", listed)}"
                + $"{(places.Count > MaxListed ? $" and {places.Count - MaxListed} more places" : "")}. Nothing was changed.",
                "Cut so that these names stay, or pass allowRemove: true; the references to the removed sprites then break.");
        }

        private static IEnumerable<Sprite> UsedInFile(string file, Regex reference, List<Sprite> removed)
        {
            var full = AssetPaths.FullPath(file);
            if (!File.Exists(full))
            {
                return Enumerable.Empty<Sprite>();
            }

            var text = File.ReadAllText(full);
            if (text.IndexOf('\0') >= 0)
            {
                // A binary file does not tell which sprite it uses.
                return removed;
            }

            var ids = new HashSet<string>(reference.Matches(text).Cast<Match>().Select(m => m.Groups[1].Value), StringComparer.Ordinal);
            var used = removed.Where(s => ids.Contains(IdOf(s).ToString(CultureInfo.InvariantCulture)));
            if (!text.StartsWith("%YAML", StringComparison.Ordinal))
            {
                // Style sheets and documents of UI Toolkit may name a sprite instead of giving its id.
                used = used.Union(removed.Where(s => Regex.IsMatch(text, "#" + Regex.Escape(s.name) + "(?![0-9A-Za-z])")));
            }

            return used.ToList();
        }

        private static IEnumerable<Sprite> UsedInMemory(string path, List<Sprite> removed)
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            var roots = stage != null && stage.assetPath == path && stage.prefabContentsRoot != null
                ? new Object[] { stage.prefabContentsRoot }
                : AssetDatabase.LoadAllAssetsAtPath(path).Where(o => o != null).ToArray();
            return Among(roots, removed);
        }

        private static IEnumerable<Sprite> UsedByScene(string label, List<Sprite> removed)
        {
            var dirty = Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).Where(s => s.isLoaded && s.isDirty).ToList();
            var named = dirty.Where(s => s.path == label).ToList();
            // A scene without a file has a label instead of its path.
            var scenes = named.Count > 0 ? named : dirty.Where(s => s.path.Length == 0).ToList();
            return Among(scenes.SelectMany(s => s.GetRootGameObjects()).Cast<Object>().ToArray(), removed);
        }

        private static IEnumerable<Sprite> Among(Object[] roots, List<Sprite> removed)
        {
            var found = new HashSet<Object>(EditorUtility.CollectDependencies(roots).Where(o => o != null));
            return removed.Where(found.Contains).ToList();
        }

        // ----- the import -----

        // By the name of the sprite, what the Sprite Editor of Unity knows it by.
        private static Dictionary<string, string> SpriteGuidsOf(TextureImporter importer)
        {
            var guids = new Dictionary<string, string>(StringComparer.Ordinal);
            using var serialized = new SerializedObject(importer);
            var sprites = serialized.FindProperty("m_SpriteSheet.m_Sprites");
            for (var i = 0; i < (sprites?.arraySize ?? 0); i++)
            {
                var sprite = sprites!.GetArrayElementAtIndex(i);
                if (sprite.FindPropertyRelative("m_Name") is { } name && sprite.FindPropertyRelative("m_SpriteID") is { } guid && !new GUID(guid.stringValue).Empty())
                {
                    guids.TryAdd(name.stringValue, guid.stringValue);
                }
            }

            return guids;
        }

        // The id of a sprite is what scenes and clips refer to: a sprite with the name of an old one gets its id.
        private static void KeepIds(TextureImporter importer, Dictionary<string, long> kept, Dictionary<string, string> guids)
        {
            using var serialized = new SerializedObject(importer);
            var sprites = serialized.FindProperty("m_SpriteSheet.m_Sprites");
            if (sprites == null)
            {
                ToolLog.Trace($"The importer of '{importer.assetPath}' has no list of sprites to write ids into; Unity matches them by name.");
                return;
            }

            var taken = new HashSet<long>(kept.Values);
            for (var i = 0; i < sprites.arraySize; i++)
            {
                var sprite = sprites.GetArrayElementAtIndex(i);
                var name = sprite.FindPropertyRelative("m_Name");
                var id = sprite.FindPropertyRelative("m_InternalID");
                if (name == null || id == null)
                {
                    continue;
                }

                // The Sprite Editor asks the user about every sprite without a guid of its own.
                if (sprite.FindPropertyRelative("m_SpriteID") is { } guid)
                {
                    if (guids.TryGetValue(name.stringValue, out var known))
                    {
                        guid.stringValue = known;
                    }
                    else if (new GUID(guid.stringValue).Empty() || guids.ContainsValue(guid.stringValue))
                    {
                        guid.stringValue = GUID.Generate().ToString();
                    }
                }

                if (kept.TryGetValue(name.stringValue, out var old) && old != 0)
                {
                    id.longValue = old;
                }
                else if (taken.Contains(id.longValue))
                {
                    // Unity gives it a new one.
                    id.longValue = 0;
                }
            }

            serialized.ApplyModifiedPropertiesWithoutUndo();
        }

        // A failure here brings the files back: the dispatcher restores what was backed up.
        private static void CheckSliced(string path, List<string> names, Dictionary<string, long> kept)
        {
            var sprites = SpritesOf(path);
            var now = ByName(sprites);
            var missing = names.Where(n => !now.ContainsKey(n)).ToList();
            if (missing.Count > 0 || sprites.Count != names.Count)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"Unity made {sprites.Count} sprites of '{path}' instead of {names.Count}"
                    + $"{(missing.Count > 0 ? $"; missing: {string.Join(", ", missing.Take(MaxListed))}" : "")}.",
                    "The reason may be in the Unity console.");
            }

            var changed = kept.Where(p => p.Value != 0 && IdOf(now[p.Key]) != p.Value).Select(p => p.Key).ToList();
            if (changed.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"Unity gave new ids to sprites of '{path}' that keep their names, so references to them would break: {string.Join(", ", changed.Take(MaxListed))}.",
                    "Cut the picture in the Sprite Editor of Unity.");
            }
        }

        private static Vector2Int Whole(Vector2 value, string parameter, int min)
        {
            foreach (var number in new[] { value.x, value.y })
            {
                if (!(number >= min && number <= MaxPixels) || number != Mathf.Floor(number))
                {
                    throw Invalid($"'{parameter}' must be whole numbers of pixels from {min} to {MaxPixels}.");
                }
            }

            return new Vector2Int((int)value.x, (int)value.y);
        }

        private static ToolException Invalid(string message, string? hint = null)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message, hint);
        }
    }
}
