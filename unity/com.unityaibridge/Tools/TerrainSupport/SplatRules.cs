#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using Newtonsoft.Json;
using UnityAiBridge.Sdk;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>A band of values with soft edges, for the rules that paint and plant: heights in metres, slopes in degrees.</summary>
    public sealed class TerrainRange
    {
        [ToolParam("The lowest value that counts. Default: none, nothing is cut off below.")]
        public float? Min { get; set; }

        [ToolParam("The highest value that counts. Default: none, nothing is cut off above.")]
        public float? Max { get; set; }

        [ToolParam("The width of the soft edge, centred on min and on max: at the edge itself the rule has half of its weight. 0 is a hard edge. Default: 5.")]
        public float? Falloff { get; set; }
    }

    /// <summary>Patches that thin out a rule.</summary>
    public sealed class TerrainNoise
    {
        [JsonRequired]
        [ToolParam("The distance between patches, metres.")]
        public float Scale { get; set; }

        [ToolParam("Layers of ever finer detail, 1 to 8. Default: 2.")]
        public int? Octaves { get; set; }

        [ToolParam("From above 0 to 1: how much the patches take away from the rule. 1 leaves holes in it, 0.3 only thins it. Default: 1.")]
        public float? Amount { get; set; }
    }

    public sealed class TerrainPaintRule
    {
        [JsonRequired]
        [ToolParam("The layer that the rule puts on, as its index in the layers of the terrain: 0 is the first.")]
        public int Layer { get; set; }

        [ToolParam("Only at these world heights (y), metres. Default: at any height.")]
        public TerrainRange? Height { get; set; }

        [ToolParam("Only at these slopes, degrees: 0 is flat ground, 90 a wall. Default: at any slope.")]
        public TerrainRange? Slope { get; set; }

        [ToolParam("Patches that thin the rule out, so that its edge is not a clean line. Default: none.")]
        public TerrainNoise? Noise { get; set; }

        [ToolParam("From above 0 to 1: how much of the layer replaces what lies under it where the rule fully applies. Default: 1.")]
        public float? Strength { get; set; }
    }

    public sealed class TerrainLayerSpec
    {
        [ToolParam("A layer that the terrain has now, by its index in get_terrain_info: it stays with its painting and all its settings. With 'diffuse', 'normal' or 'tileSize' only these change.")]
        public int? Index { get; set; }

        [ToolParam("In the place of 'index': a TerrainLayer file that is there, a .terrainlayer path or a guid.")]
        public string? Asset { get; set; }

        [ToolParam("The texture of the colours: an asset path such as Assets/Textures/Grass.png, or a guid. Needed without 'index' and 'asset'; it then means the layer of the terrain that has this texture, or a new one.")]
        public string? Diffuse { get; set; }

        [ToolParam("The normal map of the layer, an asset path or a guid; an empty text takes it away. Default: as in the layer that is there, none in a new one.")]
        public string? Normal { get; set; }

        [ToolParam("The size that one copy of the texture covers on the ground, metres, a square. Default: as in the layer that is there, 15 in a new one.")]
        public float? TileSize { get; set; }
    }

    /// <summary>Everything that a background thread needs to know of the surface of a terrain. Heights are from 0 to 1, indexed <c>[row, column]</c>.</summary>
    internal sealed class SplatSurface
    {
        private readonly float[,] _heights;
        private readonly SampleRect _window;
        private readonly int _resolution;
        private readonly Vector3 _position;
        private readonly Vector3 _size;

        /// <param name="heights">The samples of <paramref name="window"/>.</param>
        public SplatSurface(float[,] heights, SampleRect window, int resolution, Vector3 position, Vector3 size)
        {
            _heights = heights;
            _window = window;
            _resolution = resolution;
            _position = position;
            _size = size;
        }

        /// <summary>The height samples that the cells need, with those around them that the slope looks at.</summary>
        public static SampleRect WindowFor(SampleRect cells, int alphaResolution, int resolution)
        {
            var (column, columns) = Span(cells.Column, cells.Columns, alphaResolution, resolution);
            var (row, rows) = Span(cells.Row, cells.Rows, alphaResolution, resolution);
            return new SampleRect(column, row, columns, rows);
        }

        /// <summary>The height of the ground at a place, in world metres.</summary>
        public float Height(double x, double z)
        {
            return _position.y + Sample(U(x), V(z)) * _size.y;
        }

        /// <summary>The slope of the ground at a place, in degrees, looked at over one sample to each side.</summary>
        public float Slope(double x, double z)
        {
            double u = U(x), v = V(z);
            double u0 = Math.Max(u - 1, 0), u1 = Math.Min(u + 1, _resolution - 1), v0 = Math.Max(v - 1, 0), v1 = Math.Min(v + 1, _resolution - 1);
            var stepX = _size.x / (_resolution - 1);
            var stepZ = _size.z / (_resolution - 1);
            var gx = (Sample(u1, v) - Sample(u0, v)) * _size.y / ((u1 - u0) * stepX);
            var gz = (Sample(u, v1) - Sample(u, v0)) * _size.y / ((v1 - v0) * stepZ);
            return (float)(Math.Atan(Math.Sqrt(gx * gx + gz * gz)) * 180 / Math.PI);
        }

        private double U(double x)
        {
            return (x - _position.x) / _size.x * (_resolution - 1);
        }

        private double V(double z)
        {
            return (z - _position.z) / _size.z * (_resolution - 1);
        }

        private float Sample(double u, double v)
        {
            u = Math.Min(Math.Max(u, 0), _resolution - 1);
            v = Math.Min(Math.Max(v, 0), _resolution - 1);
            var column = Math.Min((int)u, _resolution - 2);
            var row = Math.Min((int)v, _resolution - 2);
            var fx = (float)(u - column);
            var fz = (float)(v - row);
            column -= _window.Column;
            row -= _window.Row;
            var near = _heights[row, column] + (_heights[row, column + 1] - _heights[row, column]) * fx;
            var far = _heights[row + 1, column] + (_heights[row + 1, column + 1] - _heights[row + 1, column]) * fx;
            return near + (far - near) * fz;
        }

        // The cell centres lie at (cell + 0.5) / cells of the way across the terrain.
        private static (int First, int Count) Span(int first, int count, int alphaResolution, int resolution)
        {
            var low = (first + 0.5) / alphaResolution * (resolution - 1);
            var high = (first + count - 0.5) / alphaResolution * (resolution - 1);
            var start = Math.Max((int)Math.Floor(low) - 1, 0);
            var end = Math.Min((int)Math.Floor(high) + 2, resolution - 1);
            return (start, end - start + 1);
        }
    }

    /// <summary>What a calculation of weights has found.</summary>
    internal sealed class SplatResult
    {
        public SplatResult(float[,,] weights, int[] ruleCells)
        {
            Weights = weights;
            RuleCells = ruleCells;
        }

        /// <summary>For every cell of the region, the weight of each layer, indexed <c>[row, column, layer]</c>. The weights of a cell add up to 1.</summary>
        public float[,,] Weights { get; }

        /// <summary>For every rule, in how many cells it had some weight.</summary>
        public int[] RuleCells { get; }
    }

    /// <summary>The weights of the layers of a terrain, from rules. Pure functions, without any API of Unity that a background thread may not use.</summary>
    internal static class SplatRules
    {
        public const int MaxRules = 50;
        public const int MaxLayers = 16;
        public const float DefaultFalloff = 5;
        public const float DefaultTileSize = 15;

        private const int MaxOctaves = 8;
        private const float Reaches = 1e-3f;

        /// <exception cref="ToolException">A rule is not complete, points at a layer that is not there, or a value is out of range.</exception>
        public static void Check(IReadOnlyList<TerrainPaintRule?>? rules, int layers)
        {
            if (rules == null || rules.Count == 0 || rules.Count > MaxRules)
            {
                throw Invalid($"'rules' must have from 1 to {MaxRules} rules, got {rules?.Count ?? 0}.");
            }

            for (var i = 0; i < rules.Count; i++)
            {
                var rule = rules[i];
                var name = "Rule " + (i + 1);
                var problem = rule == null ? name + " is empty."
                    : rule.Layer < 0 || rule.Layer >= layers ? FormattableString.Invariant($"{name}: 'layer' must be from 0 to {layers - 1}, the terrain has {layers} layers, got {rule.Layer}.")
                    : Strength(rule.Strength) is { } strength ? $"{name}: {strength}"
                    : RangeProblem(rule.Height, "height") is { } height ? $"{name}: {height}"
                    : RangeProblem(rule.Slope, "slope") is { } slope ? $"{name}: {slope}"
                    : NoiseProblem(rule.Noise) is { } noise ? $"{name}: {noise}"
                    : null;
                if (problem != null)
                {
                    throw Invalid(problem);
                }
            }
        }

        /// <summary>How much of a rule is there at a place, from 0 to its strength.</summary>
        /// <param name="noise">What the noise of the rule gives there, from -1 to 1; not looked at without a noise.</param>
        public static float Weight(TerrainPaintRule rule, float height, float slope, float noise)
        {
            return Weight(rule.Height, rule.Slope, rule.Noise, rule.Strength, height, slope, noise);
        }

        /// <summary>The same for the rules that plant: they have no layer.</summary>
        public static float Weight(TerrainRange? heights, TerrainRange? slopes, TerrainNoise? patches, float? strength, float height, float slope, float noise)
        {
            var weight = strength ?? 1;
            if (heights != null)
            {
                weight *= Band(height, heights);
            }

            if (slopes != null && weight > 0)
            {
                weight *= Band(slope, slopes);
            }

            if (patches != null && weight > 0)
            {
                // Noise rarely reaches the ends of its range, so it is stretched a little.
                var patch = Math.Min(Math.Max(0.5f + 0.9f * noise, 0), 1);
                weight *= 1 - (patches.Amount ?? 1) * patch;
            }

            return weight;
        }

        /// <summary>1 inside of a band, 0 well outside of it, and a smooth step between them that is centred on each edge.</summary>
        public static float Band(float value, TerrainRange range)
        {
            var falloff = range.Falloff ?? DefaultFalloff;
            var weight = 1f;
            if (range.Min != null)
            {
                weight = Math.Min(weight, Step(value - range.Min.Value, falloff));
            }

            if (range.Max != null)
            {
                weight = Math.Min(weight, Step(range.Max.Value - value, falloff));
            }

            return weight;
        }

        /// <summary>The weights of the layers in the cells of a region.</summary>
        /// <param name="existing">What the cells have now, <c>[row, column, layer]</c>, for rules that paint over it; null starts every cell with the first layer.</param>
        /// <exception cref="OperationCanceledException">Cancelled; nothing is written yet.</exception>
        public static SplatResult Calculate(
            SplatSurface surface, SampleRect cells, int alphaResolution, Vector3 position, Vector3 size, IReadOnlyList<TerrainPaintRule> rules, int layers, int seed,
            float[,,]? existing, CancellationToken token)
        {
            var weights = new float[cells.Rows, cells.Columns, layers];
            var current = new float[layers];
            var ruleCells = new int[rules.Count];
            var needsHeight = false;
            var needsSlope = false;
            foreach (var rule in rules)
            {
                needsHeight |= rule.Height != null;
                needsSlope |= rule.Slope != null;
            }

            var noiseSeeds = new int[rules.Count];
            for (var i = 0; i < rules.Count; i++)
            {
                noiseSeeds[i] = unchecked(seed * 31 + i);
            }

            for (var row = 0; row < cells.Rows; row++)
            {
                token.ThrowIfCancellationRequested();
                var z = position.z + (cells.Row + row + 0.5) / alphaResolution * size.z;
                for (var column = 0; column < cells.Columns; column++)
                {
                    var x = position.x + (cells.Column + column + 0.5) / alphaResolution * size.x;
                    var height = needsHeight ? surface.Height(x, z) : 0;
                    var slope = needsSlope ? surface.Slope(x, z) : 0;
                    for (var layer = 0; layer < layers; layer++)
                    {
                        current[layer] = existing == null ? (layer == 0 ? 1 : 0) : existing[row, column, layer];
                    }

                    Normalize(current);
                    for (var i = 0; i < rules.Count; i++)
                    {
                        var rule = rules[i];
                        var noise = rule.Noise == null ? 0 : HeightmapOperations.Fractal((float)x, (float)z, rule.Noise.Scale, rule.Noise.Octaves ?? 2, noiseSeeds[i]);
                        var weight = Weight(rule, height, slope, noise);
                        if (weight <= 0)
                        {
                            continue;
                        }

                        ruleCells[i] += weight >= Reaches ? 1 : 0;
                        for (var layer = 0; layer < layers; layer++)
                        {
                            current[layer] *= 1 - weight;
                        }

                        current[rule.Layer] += weight;
                    }

                    Normalize(current);
                    for (var layer = 0; layer < layers; layer++)
                    {
                        weights[row, column, layer] = current[layer];
                    }
                }
            }

            return new SplatResult(weights, ruleCells);
        }

        /// <summary>Makes the weights of one cell add up to 1. A cell that has none gets the first layer.</summary>
        public static void Normalize(float[] weights)
        {
            float sum = 0;
            foreach (var weight in weights)
            {
                sum += weight;
            }

            if (!(sum > 1e-6f))
            {
                Array.Clear(weights, 0, weights.Length);
                weights[0] = 1;
                return;
            }

            for (var i = 0; i < weights.Length; i++)
            {
                weights[i] /= sum;
            }
        }

        /// <summary>The weights for a new order of layers: each keeps its place on the ground, a new one has none.</summary>
        /// <param name="map">For each new layer the index of the same layer among the old ones, or -1.</param>
        public static float[,,] Remap(float[,,] old, IReadOnlyList<int> map)
        {
            var rows = old.GetLength(0);
            var columns = old.GetLength(1);
            var weights = new float[rows, columns, map.Count];
            var cell = new float[map.Count];
            for (var row = 0; row < rows; row++)
            {
                for (var column = 0; column < columns; column++)
                {
                    for (var layer = 0; layer < map.Count; layer++)
                    {
                        cell[layer] = map[layer] < 0 ? 0 : old[row, column, map[layer]];
                    }

                    // What belonged to a layer that is gone goes to the others, in proportion; with none left, to the first.
                    Normalize(cell);
                    for (var layer = 0; layer < map.Count; layer++)
                    {
                        weights[row, column, layer] = cell[layer];
                    }
                }
            }

            return weights;
        }

        /// <summary>The share of the area that each layer takes, from 0 to 1.</summary>
        public static double[] Shares(float[,,] weights)
        {
            var layers = weights.GetLength(2);
            var shares = new double[layers];
            var cells = (double)weights.GetLength(0) * weights.GetLength(1);
            for (var row = 0; row < weights.GetLength(0); row++)
            {
                for (var column = 0; column < weights.GetLength(1); column++)
                {
                    for (var layer = 0; layer < layers; layer++)
                    {
                        shares[layer] += weights[row, column, layer];
                    }
                }
            }

            for (var layer = 0; layer < layers; layer++)
            {
                shares[layer] /= Math.Max(cells, 1);
            }

            return shares;
        }

        /// <summary>In how many cells each layer shows.</summary>
        public static int[] CellsOfLayers(float[,,] weights)
        {
            // Unity keeps a weight in 8 bits.
            const float Visible = 1f / 255;
            var cells = new int[weights.GetLength(2)];
            for (var row = 0; row < weights.GetLength(0); row++)
            {
                for (var column = 0; column < weights.GetLength(1); column++)
                {
                    for (var layer = 0; layer < cells.Length; layer++)
                    {
                        cells[layer] += weights[row, column, layer] >= Visible ? 1 : 0;
                    }
                }
            }

            return cells;
        }

        /// <summary>The cells of the weight map whose centres lie in a region. Without a region, all of them.</summary>
        /// <exception cref="ToolException">No cell lies in the region.</exception>
        public static SampleRect Cells(TerrainRegion? region, Vector3 position, Vector3 size, int alphaResolution, string map = "texture map")
        {
            return FindCells(region, position, size, alphaResolution) ?? throw new ToolException(
                ToolErrorCodes.InvalidArguments,
                $"No cell of the {map} of the terrain lies in 'region'. Nothing was changed.",
                FormattableString.Invariant($"The terrain covers x from {position.x} to {position.x + size.x} and z from {position.z} to {position.z + size.z}, ")
                + FormattableString.Invariant($"with a cell every {size.x / alphaResolution:0.###} m along x and {size.z / alphaResolution:0.###} m along z."));
        }

        /// <returns>Null when no cell lies in the region: it is smaller than a cell, or not over the terrain.</returns>
        /// <exception cref="ToolException">The region is not a rectangle.</exception>
        public static SampleRect? FindCells(TerrainRegion? region, Vector3 position, Vector3 size, int alphaResolution)
        {
            if (region == null)
            {
                return new SampleRect(0, 0, alphaResolution, alphaResolution);
            }

            if (region.ProblemOf("region") is { } problem)
            {
                throw Invalid(problem);
            }

            var (column, columns) = Cover(region.X - (double)position.x, region.Width, size.x, alphaResolution);
            var (row, rows) = Cover(region.Z - (double)position.z, region.Length, size.z, alphaResolution);
            return columns <= 0 || rows <= 0 ? (SampleRect?)null : new SampleRect(column, row, columns, rows);
        }

        /// <summary>The place that the cells take, for the answer.</summary>
        public static TerrainRegion ToRegion(SampleRect cells, Vector3 position, Vector3 size, int alphaResolution)
        {
            var cellX = size.x / alphaResolution;
            var cellZ = size.z / alphaResolution;
            return new TerrainRegion { X = position.x + cells.Column * cellX, Z = position.z + cells.Row * cellZ, Width = cells.Columns * cellX, Length = cells.Rows * cellZ };
        }

        /// <returns>Null when the layers can be made.</returns>
        public static string? LayersProblem(IReadOnlyList<TerrainLayerSpec?>? layers)
        {
            if (layers == null || layers.Count == 0 || layers.Count > MaxLayers)
            {
                return $"'layers' must have from 1 to {MaxLayers} layers, got {layers?.Count ?? 0}.";
            }

            for (var i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                var name = "Layer " + i;
                var problem = layer == null ? name + " is empty."
                    : layer.Index != null && layer.Asset != null ? name + ": give 'index' or 'asset', not both."
                    : layer.Diffuse == null && layer.Index == null && layer.Asset == null ? name + " needs 'diffuse', 'index' or 'asset'."
                    : layer.Diffuse != null && string.IsNullOrWhiteSpace(layer.Diffuse) ? name + ": 'diffuse' is empty."
                    : layer.TileSize != null && !(layer.TileSize > 0 && layer.TileSize <= TerrainOperations.MaxLength)
                        ? FormattableString.Invariant($"{name}: 'tileSize' must be above 0 and at most {TerrainOperations.MaxLength}, got {layer.TileSize}.")
                        : null;
                if (problem != null)
                {
                    return problem;
                }
            }

            return null;
        }

        private static (int First, int Count) Cover(double start, double length, double size, int cells)
        {
            // Without the tolerance a region that ends on a centre would lose the cell to rounding.
            const double Tolerance = 1e-3;
            var cell = size / cells;
            var first = Math.Max(Math.Ceiling(start / cell - 0.5 - Tolerance), 0);
            var last = Math.Min(Math.Floor((start + length) / cell - 0.5 + Tolerance), cells - 1);
            return last < first ? (0, 0) : ((int)first, (int)(last - first) + 1);
        }

        // 0 below the edge, 1 above it, 0.5 on it; a hard edge when there is no falloff.
        private static float Step(float inside, float falloff)
        {
            if (!(falloff > 0))
            {
                return inside >= 0 ? 1 : 0;
            }

            var t = inside / falloff + 0.5f;
            return t <= 0 ? 0 : t >= 1 ? 1 : t * t * (3 - 2 * t);
        }

        private static string? Strength(float? strength)
        {
            return strength == null || (strength > 0 && strength <= 1) ? null : FormattableString.Invariant($"'strength' must be above 0 and at most 1, got {strength}.");
        }

        internal static string? RangeProblem(TerrainRange? range, string name)
        {
            if (range == null)
            {
                return null;
            }

            const float Max = TerrainOperations.MaxLength;
            return range.Min != null && !(Math.Abs(range.Min.Value) <= Max) ? FormattableString.Invariant($"'{name}.min' must be from {-Max} to {Max}, got {range.Min}.")
                : range.Max != null && !(Math.Abs(range.Max.Value) <= Max) ? FormattableString.Invariant($"'{name}.max' must be from {-Max} to {Max}, got {range.Max}.")
                : range.Min != null && range.Max != null && range.Min > range.Max ? FormattableString.Invariant($"'{name}.min' ({range.Min}) is above '{name}.max' ({range.Max}).")
                : range.Falloff != null && !(range.Falloff >= 0 && range.Falloff <= Max) ? FormattableString.Invariant($"'{name}.falloff' must be from 0 to {Max}, got {range.Falloff}.")
                : null;
        }

        internal static string? NoiseProblem(TerrainNoise? noise)
        {
            return noise == null ? null
                : !(noise.Scale > 0 && noise.Scale <= TerrainOperations.MaxLength) ? FormattableString.Invariant($"'noise.scale' must be above 0 and at most {TerrainOperations.MaxLength}, got {noise.Scale}.")
                : noise.Octaves != null && (noise.Octaves < 1 || noise.Octaves > MaxOctaves) ? $"'noise.octaves' must be from 1 to {MaxOctaves}, got {noise.Octaves}."
                : noise.Amount != null && !(noise.Amount > 0 && noise.Amount <= 1) ? FormattableString.Invariant($"'noise.amount' must be above 0 and at most 1, got {noise.Amount}.")
                : null;
        }

        private static ToolException Invalid(string message)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message + " Nothing was changed.");
        }
    }
}
