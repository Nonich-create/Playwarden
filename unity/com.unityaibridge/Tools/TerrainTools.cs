#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    /// <summary>What the operations of sculpt_terrain start with.</summary>
    public enum SculptBase
    {
        /// <summary>The relief that is there.</summary>
        Current,

        /// <summary>Flat ground.</summary>
        Flat
    }

    public sealed class CreatedTerrain
    {
        public ObjectRef Terrain { get; set; } = new ObjectRef();

        /// <summary>The scene path; null when only the id leads to the object.</summary>
        public string? Path { get; set; }

        public AssetEntry Asset { get; set; } = new AssetEntry();

        /// <summary>The corner with the smallest x, y and z.</summary>
        public Vector3 Position { get; set; }

        public Vector3 Size { get; set; }

        public int HeightmapResolution { get; set; }

        /// <summary>Metres between two height samples, the longer one of both directions.</summary>
        public float SampleSpacing { get; set; }

        /// <summary>World height of the flat ground.</summary>
        public float GroundHeight { get; set; }

        /// <summary>World heights that the relief cannot leave.</summary>
        public float LowestHeight { get; set; }

        public float HighestHeight { get; set; }
    }

    public sealed class SculptedTerrain
    {
        public ObjectRef Terrain { get; set; } = new ObjectRef();

        public string Asset { get; set; } = "";

        /// <summary>The same operations with this seed and the same ground to start with give the same relief.</summary>
        public int Seed { get; set; }

        /// <summary>What was worked on: 'region' without what lies outside of the terrain, or the whole terrain.</summary>
        public TerrainRegion Region { get; set; } = new TerrainRegion();

        public int Samples { get; set; }

        /// <summary>World heights of the region after the command.</summary>
        public float MinHeight { get; set; }

        public float MaxHeight { get; set; }

        /// <summary>Samples that would have been below the bottom of the terrain.</summary>
        public int ClampedLow { get; set; }

        /// <summary>Samples that would have been above its top.</summary>
        public int ClampedHigh { get; set; }

        public long CalculationMs { get; set; }

        public long WriteMs { get; set; }

        public List<string>? Warnings { get; set; }
    }

    /// <summary>Making a terrain and giving it its shape.</summary>
    public static class TerrainTools
    {
        internal const string TerrainText = "The terrain: an id, or a scene path such as /Terrain.";

        private const string Category = "Terrain";
        private const string Extension = ".asset";
        private const float DefaultBase = 0.25f;
        private const float MaxSide = 100000;
        private const float MaxRise = 10000;

        // Others are silently replaced by the nearest one of these.
        private static readonly int[] Resolutions = { 33, 65, 129, 257, 513, 1025, 2049 };

        private static readonly Vector3 DefaultSize = new Vector3(1000, 600, 1000);

        [BridgeTool(
            "create_terrain",
            "Creates a flat terrain: the file with its data and an object in the active scene that shows it and collides. sculpt_terrain then gives it a relief. "
            + "The ground lies above the bottom of the terrain, so that valleys can be cut into it.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit)]
        public static CreatedTerrain CreateTerrain(
            ToolContext context,
            [ToolParam("The new file, such as Assets/Terrain/Island.asset; the folder must exist. The object gets the name of the file.")] string path,
            [ToolParam("Metres along x and z, and in y the whole range of heights from the bottom to the highest possible peak. Default: 1000, 600, 1000.")] Vector3? size = null,
            [ToolParam("Height samples along each side: 33, 65, 129, 257, 513, 1025 or 2049. More shows finer detail and makes everything slower.")] int heightmapResolution = 513,
            [ToolParam("World position of the corner with the smallest x, y and z. Default: x and z are 0, and y is such that the ground is at height 0.")] Vector3? position = null,
            [ToolParam("Metres from the bottom of the terrain up to the flat ground: so deep can a valley be. Default: a quarter of size.y.")] float? baseHeight = null)
        {
            TerrainAccess.RequireModules();
            var extent = size ?? DefaultSize;
            CheckSize(extent, heightmapResolution);
            var ground = baseHeight ?? extent.y * DefaultBase;
            CheckBase(ground, extent.y);
            var corner = position ?? new Vector3(0, -ground, 0);
            if (!(Math.Abs(corner.x) <= TerrainOperations.MaxLength && Math.Abs(corner.y) <= TerrainOperations.MaxLength && Math.Abs(corner.z) <= TerrainOperations.MaxLength))
            {
                throw Invalid($"'position' must be from {Text(-TerrainOperations.MaxLength)} to {Text(TerrainOperations.MaxLength)} on each axis.");
            }

            var target = AssetPaths.ResolveNew(path);
            if (!target.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
            {
                throw Invalid($"The file of a terrain must have the extension '{Extension}', but the path is '{path}'.");
            }

            var watch = Stopwatch.StartNew();
            var data = MakeData(extent, heightmapResolution, ground);
            context.Files.RegisterCreated(target);
            AssetDatabase.CreateAsset(data, target);
            if (!AssetDatabase.Contains(data))
            {
                Object.DestroyImmediate(data);
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not create '{target}'.", "The reason is in the Unity console.");
            }

            var go = Terrain.CreateTerrainGameObject(data);
            Undo.RegisterCreatedObjectUndo(go, "Create terrain");
            go.name = Path.GetFileNameWithoutExtension(target);
            go.transform.position = corner;
            var terrain = go.GetComponent<Terrain>();
            var pipeline = GraphicsSettings.currentRenderPipeline;
            if (pipeline != null && pipeline.defaultTerrainMaterial != null)
            {
                // The material of the built-in pipeline would be drawn in pink.
                terrain.materialTemplate = pipeline.defaultTerrainMaterial;
            }

            SceneAccess.MarkDirty(go);
            ToolLog.Trace(
                $"Terrain {target} created, request {context.RequestId}: size {extent}, {heightmapResolution} samples, at {corner}, ground {Text(ground)} m above the bottom, "
                + $"material {(terrain.materialTemplate == null ? "none" : terrain.materialTemplate.name)}, {watch.ElapsedMilliseconds} ms.");
            return new CreatedTerrain
            {
                Terrain = ComponentTools.RefOf(context, go),
                Path = ScenePaths.Of(go.transform),
                Asset = AssetQueryTools.Describe(target),
                Position = corner,
                Size = extent,
                HeightmapResolution = heightmapResolution,
                SampleSpacing = Math.Max(extent.x, extent.z) / (heightmapResolution - 1),
                GroundHeight = corner.y + ground,
                LowestHeight = corner.y,
                HighestHeight = corner.y + extent.y
            };
        }

        [BridgeTool(
            "sculpt_terrain",
            "Shapes the relief of a terrain with a list of operations, done one after the other: hills, mountains, valleys, plateaus, flat building sites, smoothing, terraces. "
            + "Later ones work on the result of those before them, so put flat places last. Places are in world metres. Trees and grass stay on the ground and move up and down with it. The answer has the seed: "
            + "the same operations with the same seed and base Flat give the same relief again. 'clampedLow' and 'clampedHigh' count the samples that were cut off at the bottom and at the top of the terrain. "
            + "When the user changes the heights meanwhile, the command is refused and the work of the user stays. analyze_terrain and sample_terrain measure the result.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false)]
        public static async Task<SculptedTerrain> SculptTerrain(
            ToolContext context,
            [ToolParam(TerrainText)] string terrain,
            [ToolParam("The operations in their order, 1 to 50. What an operation does not take is refused.")] List<TerrainOperation> operations,
            [ToolParam("Only this rectangle may change; the relief is cut at its edges. Default: the whole terrain.")] TerrainRegion? region = null,
            [ToolParam("Decides where the hills of noise and the gullies of mountains lie. Default: a random one, which is in the answer.")] int? seed = null,
            [ToolParam("What to start with: Current is the relief that is there, Flat removes it first, in 'region' only.")] SculptBase @base = SculptBase.Current,
            [ToolParam("For base Flat: metres from the bottom of the terrain up to the flat ground. Default: a quarter of the height of the terrain, as in create_terrain.")]
            float? baseHeight = null)
        {
            var target = TerrainAccess.FindEditable(context, terrain);
            TerrainOperations.Check(operations);
            if (baseHeight != null && @base != SculptBase.Flat)
            {
                throw Invalid("'baseHeight' is only for base Flat.");
            }

            var ground = baseHeight ?? target.Size.y * DefaultBase;
            CheckBase(ground, target.Size.y);
            var rect = TerrainSamples.Of(region, target.Position, target.Size, target.Resolution);
            var chosenSeed = seed ?? new System.Random().Next();
            var reference = ComponentTools.RefOf(context, target.Terrain.gameObject);

            // With the samples around the region: smoothing looks at them.
            var window = rect.Grow(1, target.Resolution);
            var heights = target.Data.GetHeights(window.Column, window.Row, window.Columns, window.Rows);
            var plan = new SculptPlan
            {
                Operations = operations, Seed = chosenSeed, FlatHeight = @base == SculptBase.Flat ? ground : (float?)null, Rect = rect, Window = window,
                Position = target.Position, Size = target.Size, Resolution = target.Resolution
            };

            context.ReportProgress(0.05f, "Calculating the relief");
            var watch = Stopwatch.StartNew();
            var token = context.CancellationToken;
            var relief = await Task.Run(() => plan.Calculate(heights, token), token);
            var calculationMs = watch.ElapsedMilliseconds;

            watch.Restart();
            target.RequireSame();
            context.ReportChange(ScenePaths.Of(target.Terrain.transform) ?? reference.Name, $"heights {Text(relief.OldMin)} to {Text(relief.OldMax)} m", $"heights {Text(relief.Min)} to {Text(relief.Max)} m");
            var writer = new TerrainWriter(context, target, rect, relief.Before, relief.Heights);
            await writer.WriteAsync();

            var warnings = WarningsOf(operations, relief, target);
            target.WarnOfOthers(warnings);
            if (writer.HasForeignChanges)
            {
                warnings.Add("Something else of the terrain, such as its textures or trees, was changed in the editor at the same time and is saved together with the heights. "
                             + "undo_operation would take it back too, but keeps a copy of the file.");
            }

            ToolLog.Trace(
                $"Terrain {target.Path} sculpted, request {context.RequestId}: seed {chosenSeed}, base {@base}, {operations.Count} operations "
                + $"({string.Join(", ", operations.Zip(relief.Changed, (o, n) => $"{o.Kind} {n}"))}), samples {rect.Columns}x{rect.Rows} from {rect.Column},{rect.Row}, "
                + $"clamped {relief.ClampedLow} low and {relief.ClampedHigh} high, calculated in {calculationMs} ms, written in {watch.ElapsedMilliseconds} ms.");
            return new SculptedTerrain
            {
                Terrain = reference,
                Asset = target.Path,
                Seed = chosenSeed,
                Region = TerrainSamples.ToRegion(rect, target.Position, target.Size, target.Resolution),
                Samples = rect.Columns * rect.Rows,
                MinHeight = relief.Min,
                MaxHeight = relief.Max,
                ClampedLow = relief.ClampedLow,
                ClampedHigh = relief.ClampedHigh,
                CalculationMs = calculationMs,
                WriteMs = watch.ElapsedMilliseconds,
                Warnings = warnings.Count > 0 ? warnings : null
            };
        }

        // ----- helpers -----

        private static void CheckSize(Vector3 size, int resolution)
        {
            if (!(size.x >= 1 && size.x <= MaxSide && size.z >= 1 && size.z <= MaxSide && size.y >= 1 && size.y <= MaxRise))
            {
                throw Invalid($"'size' must be from 1 to {Text(MaxSide)} m along x and z, and from 1 to {Text(MaxRise)} m in y, got {Text(size.x)}, {Text(size.y)}, {Text(size.z)}.");
            }

            if (!Resolutions.Contains(resolution))
            {
                throw Invalid($"'heightmapResolution' must be one of {string.Join(", ", Resolutions)}, got {resolution}.");
            }
        }

        private static void CheckBase(float ground, float height)
        {
            if (!(ground >= 0 && ground <= height))
            {
                throw Invalid($"'baseHeight' must be from 0 to {Text(height)}, the height of the terrain, got {Text(ground)}.");
            }
        }

        private static TerrainData MakeData(Vector3 size, int resolution, float ground)
        {
            // The size last: a new resolution changes it.
            var data = new TerrainData { heightmapResolution = resolution };
            data.size = size;
            // As the menu of Unity does. Without it a terrain takes no grass.
            data.SetDetailResolution(1024, 32);
            // The default of Unity, said here because the thickness of grass depends on it.
            data.SetDetailScatterMode(DetailScatterMode.CoverageMode);
            if (data.heightmapResolution != resolution || data.size != size)
            {
                var got = $"{data.heightmapResolution} samples and the size {data.size}";
                Object.DestroyImmediate(data);
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity made a terrain with {got} instead. Nothing was created.", "Try another size or resolution.");
            }

            if (ground > 0)
            {
                var heights = new float[resolution, resolution];
                var value = ground / size.y;
                for (var row = 0; row < resolution; row++)
                {
                    for (var column = 0; column < resolution; column++)
                    {
                        heights[row, column] = value;
                    }
                }

                data.SetHeights(0, 0, heights);
            }

            return data;
        }

        private static List<string> WarningsOf(List<TerrainOperation> operations, Relief relief, TerrainTarget target)
        {
            var warnings = new List<string>();
            for (var i = 0; i < operations.Count; i++)
            {
                if (relief.Changed[i] == 0)
                {
                    warnings.Add($"{TerrainOperations.NameOf(i + 1, operations[i].Kind)} changed nothing: it lies outside of the terrain or of 'region', is smaller than the distance "
                                 + "between two samples, or the ground has that shape already.");
                }
            }

            if (relief.ClampedLow > 0)
            {
                warnings.Add($"{relief.ClampedLow} samples were cut off at the bottom of the terrain, at height {Text(target.Position.y)}, and are flat there. "
                             + "Start with higher ground (base Flat with a greater baseHeight), or make the valleys less deep.");
            }

            if (relief.ClampedHigh > 0)
            {
                warnings.Add($"{relief.ClampedHigh} samples were cut off at the top of the terrain, at height {Text(target.Position.y + target.Size.y)}, and are flat there. "
                             + "Make the mountains lower, or create a terrain with a greater size.y.");
            }

            return warnings;
        }

        private static string Text(float value)
        {
            return value.ToString("0.##", CultureInfo.InvariantCulture);
        }

        private static ToolException Invalid(string message)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message + " Nothing was changed.");
        }

        /// <summary>What a background thread needs to know of the terrain: it may not ask Unity.</summary>
        private sealed class SculptPlan
        {
            public List<TerrainOperation> Operations { get; set; } = new List<TerrainOperation>();

            public int Seed { get; set; }

            /// <summary>Metres above the bottom; null to start with the present relief.</summary>
            public float? FlatHeight { get; set; }

            public SampleRect Rect { get; set; }

            public SampleRect Window { get; set; }

            public Vector3 Position { get; set; }

            public Vector3 Size { get; set; }

            public int Resolution { get; set; }

            /// <param name="window">The heights of <see cref="Window"/> from 0 to 1.</param>
            public Relief Calculate(float[,] window, CancellationToken token)
            {
                var metres = new float[Window.Rows, Window.Columns];
                for (var row = 0; row < Window.Rows; row++)
                {
                    for (var column = 0; column < Window.Columns; column++)
                    {
                        metres[row, column] = Position.y + window[row, column] * Size.y;
                    }
                }

                var firstColumn = Rect.Column - Window.Column;
                var firstRow = Rect.Row - Window.Row;
                var grid = new HeightGrid(metres)
                {
                    Column0 = Window.Column, Row0 = Window.Row, OriginX = Position.x, OriginZ = Position.z,
                    StepX = Size.x / (Resolution - 1), StepZ = Size.z / (Resolution - 1),
                    FirstColumn = firstColumn, EndColumn = firstColumn + Rect.Columns, FirstRow = firstRow, EndRow = firstRow + Rect.Rows
                };
                var (oldMin, oldMax) = HeightmapOperations.Range(grid);
                if (FlatHeight != null)
                {
                    HeightmapOperations.Fill(grid, Position.y + FlatHeight.Value);
                }

                var changed = HeightmapOperations.Apply(grid, Operations, Seed, token);
                var (low, high) = HeightmapOperations.Clamp(grid, Position.y, Position.y + Size.y);
                var (min, max) = HeightmapOperations.Range(grid);
                // For the whole terrain the arrays are used again: each takes 16 MB for the largest map.
                var isWhole = Rect.Columns == Window.Columns && Rect.Rows == Window.Rows;
                var before = isWhole ? window : new float[Rect.Rows, Rect.Columns];
                var after = isWhole ? grid.Heights : new float[Rect.Rows, Rect.Columns];
                for (var row = 0; row < Rect.Rows; row++)
                {
                    for (var column = 0; column < Rect.Columns; column++)
                    {
                        before[row, column] = window[firstRow + row, firstColumn + column];
                        after[row, column] = (grid.Heights[firstRow + row, firstColumn + column] - Position.y) / Size.y;
                    }
                }

                return new Relief(before, after, changed) { OldMin = oldMin, OldMax = oldMax, Min = min, Max = max, ClampedLow = low, ClampedHigh = high };
            }
        }

        private sealed class Relief
        {
            public Relief(float[,] before, float[,] heights, List<int> changed)
            {
                Before = before;
                Heights = heights;
                Changed = changed;
            }

            /// <summary>The samples of the region, from 0 to 1, as they were.</summary>
            public float[,] Before { get; }

            public float[,] Heights { get; }

            /// <summary>How many samples each operation has changed.</summary>
            public List<int> Changed { get; }

            public float OldMin { get; set; }

            public float OldMax { get; set; }

            public float Min { get; set; }

            public float Max { get; set; }

            public int ClampedLow { get; set; }

            public int ClampedHigh { get; set; }
        }
    }
}
