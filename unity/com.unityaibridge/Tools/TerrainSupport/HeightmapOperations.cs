#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace UnityAiBridge.Tools
{
    /// <summary>A part of a heightmap as world heights in metres, indexed <c>[row, column]</c>: rows go along z, columns along x.</summary>
    internal sealed class HeightGrid
    {
        /// <param name="heights">The grid changes this array, or replaces it.</param>
        public HeightGrid(float[,] heights)
        {
            Heights = heights;
            EndColumn = heights.GetLength(1);
            EndRow = heights.GetLength(0);
        }

        public float[,] Heights { get; set; }

        /// <summary>The place of the sample [0, 0] in the whole map. A place is always counted from the corner of the terrain, so it does not depend on the part.</summary>
        public int Column0 { get; set; }

        public int Row0 { get; set; }

        /// <summary>World position of the corner of the terrain.</summary>
        public float OriginX { get; set; }

        public float OriginZ { get; set; }

        /// <summary>Metres between samples.</summary>
        public float StepX { get; set; } = 1;

        public float StepZ { get; set; } = 1;

        /// <summary>The samples that may change: from First to before End. Those around them are only read.</summary>
        public int FirstColumn { get; set; }

        public int EndColumn { get; set; }

        public int FirstRow { get; set; }

        public int EndRow { get; set; }

        public float X(int column)
        {
            return (float)(OriginX + (double)(Column0 + column) * StepX);
        }

        public float Z(int row)
        {
            return (float)(OriginZ + (double)(Row0 + row) * StepZ);
        }
    }

    /// <summary>
    /// Shapes of the ground. Pure functions over an array, without any API of Unity, for background threads. The same grid, operations and seed
    /// always give the same heights: every sample is calculated on its own, whatever thread does it.
    /// </summary>
    internal static class HeightmapOperations
    {
        private const float DefaultFalloff = 0.3f;

        /// <summary>Does the operations one after the other.</summary>
        /// <param name="operations">Checked with <see cref="TerrainOperations.Check"/>.</param>
        /// <returns>How many samples each operation has changed.</returns>
        /// <exception cref="OperationCanceledException">Cancelled; the grid is half done.</exception>
        public static List<int> Apply(HeightGrid grid, IReadOnlyList<TerrainOperation> operations, int seed, CancellationToken cancellationToken)
        {
            var changed = new List<int>();
            for (var i = 0; i < operations.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Two equal operations must not give the same hills twice.
                changed.Add(Apply(grid, operations[i], unchecked((int)Mix((uint)seed, (uint)i)), cancellationToken));
            }

            return changed;
        }

        /// <summary>Keeps the heights that may change between two limits.</summary>
        /// <returns>How many samples were below and above.</returns>
        public static (int Low, int High) Clamp(HeightGrid grid, float low, float high)
        {
            // Less than any heightmap can tell apart.
            var tolerance = Math.Max((high - low) * 1e-5f, 1e-4f);
            int below = 0, above = 0;
            for (var row = grid.FirstRow; row < grid.EndRow; row++)
            {
                for (var column = grid.FirstColumn; column < grid.EndColumn; column++)
                {
                    var height = grid.Heights[row, column];
                    below += height < low - tolerance ? 1 : 0;
                    above += height > high + tolerance ? 1 : 0;
                    grid.Heights[row, column] = Math.Min(Math.Max(height, low), high);
                }
            }

            return (below, above);
        }

        /// <summary>Gives every sample that may change the same height.</summary>
        public static void Fill(HeightGrid grid, float height)
        {
            for (var row = grid.FirstRow; row < grid.EndRow; row++)
            {
                for (var column = grid.FirstColumn; column < grid.EndColumn; column++)
                {
                    grid.Heights[row, column] = height;
                }
            }
        }

        /// <summary>The lowest and the highest of the samples that may change.</summary>
        public static (float Min, float Max) Range(HeightGrid grid)
        {
            var min = float.MaxValue;
            var max = float.MinValue;
            for (var row = grid.FirstRow; row < grid.EndRow; row++)
            {
                for (var column = grid.FirstColumn; column < grid.EndColumn; column++)
                {
                    min = Math.Min(min, grid.Heights[row, column]);
                    max = Math.Max(max, grid.Heights[row, column]);
                }
            }

            return (min, max);
        }

        private static int Apply(HeightGrid grid, TerrainOperation o, int seed, CancellationToken token)
        {
            switch (o.Kind)
            {
                case TerrainOperationKind.Noise:
                    return Noise(grid, o.Scale!.Value, o.Octaves ?? 4, o.Amplitude!.Value, seed, token);
                case TerrainOperationKind.Mountain:
                    return Mountain(grid, o.Center!, o.Radius!.Value, o.Height!.Value, o.Roughness ?? 0.5f, seed, token);
                case TerrainOperationKind.Valley:
                    return Valley(grid, o.Points!, o.Width!.Value, o.Depth!.Value, token);
                case TerrainOperationKind.Plateau:
                    return Plateau(grid, o.Center!, o.Radius!.Value, o.Height!.Value, o.Falloff ?? o.Radius.Value * DefaultFalloff, token);
                case TerrainOperationKind.Flatten:
                    return Flatten(grid, o.Rect!, o.Height, o.Falloff ?? Math.Min(o.Rect!.Width, o.Rect.Length) * DefaultFalloff, token);
                case TerrainOperationKind.Smooth:
                    return Smooth(grid, o.Strength ?? 0.5f, o.Iterations ?? 5, token);
                case TerrainOperationKind.Terrace:
                    return Terrace(grid, o.Steps!.Value, token);
                default:
                    throw new ArgumentOutOfRangeException(nameof(o), o.Kind, "Unknown operation.");
            }
        }

        // ----- shapes -----

        private static int Noise(HeightGrid grid, float scale, int octaves, float amplitude, int seed, CancellationToken token)
        {
            return ForEach(grid, token, (x, z, height) => height + amplitude * Fractal(x, z, scale, octaves, seed));
        }

        private static int Mountain(HeightGrid grid, TerrainPoint center, float radius, float height, float roughness, int seed, CancellationToken token)
        {
            return ForEach(grid, center.X - radius, center.X + radius, center.Z - radius, center.Z + radius, token, (x, z, old) =>
            {
                // 1 at the peak, 0 at the foot.
                var t = 1 - Distance(x, z, center.X, center.Z) / radius;
                if (t <= 0)
                {
                    return old;
                }

                if (roughness > 0)
                {
                    // The outline is bent, but neither the peak nor the foot moves.
                    t = Math.Max(t + roughness * 1.4f * t * (1 - t) * Fractal(x, z, radius * 0.6f, 3, seed), 0);
                }

                // Round at the top, with a wide foot.
                var rise = Lerp(Smoothstep(t), Smoothstep(t * t), 0.5f);
                if (roughness > 0)
                {
                    // Gullies: deep on the slopes, none at the peak.
                    var gully = Math.Abs(Fractal(x, z, radius * 0.4f, 4, seed + 1));
                    rise *= 1 - Math.Min(roughness * gully * (1 - t * t * t * t), 0.9f);
                }

                return old + height * rise;
            });
        }

        private static int Valley(HeightGrid grid, List<TerrainPoint> points, float width, float depth, CancellationToken token)
        {
            var half = width / 2;
            float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
            foreach (var point in points)
            {
                minX = Math.Min(minX, point.X);
                maxX = Math.Max(maxX, point.X);
                minZ = Math.Min(minZ, point.Z);
                maxZ = Math.Max(maxZ, point.Z);
            }

            return ForEach(grid, minX - half, maxX + half, minZ - half, maxZ + half, token, (x, z, old) =>
            {
                var distance = Distance(x, z, points[0].X, points[0].Z);
                for (var i = 1; i < points.Count; i++)
                {
                    distance = Math.Min(distance, DistanceToSegment(x, z, points[i - 1], points[i]));
                }

                // The middle third is the flat bottom.
                return distance >= half ? old : old - depth * Smoothstep(Math.Min((1 - distance / half) * 1.5f, 1));
            });
        }

        private static int Plateau(HeightGrid grid, TerrainPoint center, float radius, float height, float falloff, CancellationToken token)
        {
            var reach = radius + falloff;
            return ForEach(grid, center.X - reach, center.X + reach, center.Z - reach, center.Z + reach, token, (x, z, old) =>
                Level(old, height, Distance(x, z, center.X, center.Z) - radius, falloff));
        }

        private static int Flatten(HeightGrid grid, TerrainRegion rect, float? height, float falloff, CancellationToken token)
        {
            var maxX = rect.X + rect.Width;
            var maxZ = rect.Z + rect.Length;
            var target = height ?? Average(grid, rect.X, maxX, rect.Z, maxZ);
            return ForEach(grid, rect.X - falloff, maxX + falloff, rect.Z - falloff, maxZ + falloff, token, (x, z, old) =>
            {
                var dx = Math.Max(Math.Max(rect.X - x, x - maxX), 0);
                var dz = Math.Max(Math.Max(rect.Z - z, z - maxZ), 0);
                return Level(old, target, Distance(dx, dz, 0, 0), falloff);
            });
        }

        // The height of a flat place and of the slope around it.
        private static float Level(float old, float height, float outside, float falloff)
        {
            return outside <= 0 ? height
                : outside >= falloff ? old
                : Lerp(height, old, Smoothstep(outside / falloff));
        }

        private static int Smooth(HeightGrid grid, float strength, int iterations, CancellationToken token)
        {
            // Two arrays in turns: a sample must not see its neighbours half smoothed. The samples that are only read are in both.
            var spare = (float[,])grid.Heights.Clone();
            var lastRow = spare.GetLength(0) - 1;
            var lastColumn = spare.GetLength(1) - 1;
            // Counted in the last round, which reaches the farthest.
            var total = 0;
            for (var i = 0; i < iterations; i++)
            {
                var from = grid.Heights;
                var to = spare;
                var isLast = i == iterations - 1;
                ForRows(grid.FirstRow, grid.EndRow, token, row =>
                {
                    var changed = 0;
                    var up = Math.Max(row - 1, 0);
                    var down = Math.Min(row + 1, lastRow);
                    for (var column = grid.FirstColumn; column < grid.EndColumn; column++)
                    {
                        var left = Math.Max(column - 1, 0);
                        var right = Math.Min(column + 1, lastColumn);
                        var average = (from[up, left] + from[up, right] + from[down, left] + from[down, right]
                                       + 2 * (from[up, column] + from[down, column] + from[row, left] + from[row, right])
                                       + 4 * from[row, column]) / 16;
                        to[row, column] = Lerp(from[row, column], average, strength);
                        changed += to[row, column] != from[row, column] ? 1 : 0;
                    }

                    if (isLast)
                    {
                        Interlocked.Add(ref total, changed);
                    }
                });
                grid.Heights = to;
                spare = from;
            }

            return total;
        }

        private static int Terrace(HeightGrid grid, int steps, CancellationToken token)
        {
            var (min, max) = Range(grid);
            var range = max - min;
            if (range < 0.001f)
            {
                return 0;
            }

            return ForEach(grid, token, (x, z, old) =>
            {
                var t = Math.Min(Math.Max((old - min) / range, 0), 1) * steps;
                var step = Math.Min((float)Math.Floor(t), steps - 1);
                // Flat for the most part of a step, then a steep rise to the next one.
                return min + (step + Smoothstep(Math.Max((t - step - 0.7f) / 0.3f, 0))) / steps * range;
            });
        }

        private static float Average(HeightGrid grid, float minX, float maxX, float minZ, float maxZ)
        {
            double sum = 0;
            var count = 0;
            var (firstColumn, endColumn) = Columns(grid, minX, maxX);
            var (firstRow, endRow) = Rows(grid, minZ, maxZ);
            for (var row = firstRow; row < endRow; row++)
            {
                for (var column = firstColumn; column < endColumn; column++)
                {
                    sum += grid.Heights[row, column];
                    count++;
                }
            }

            // A rectangle between the samples or outside of the grid: the nearest one tells the height.
            return count > 0
                ? (float)(sum / count)
                : grid.Heights[Math.Min(firstRow, grid.EndRow - 1), Math.Min(firstColumn, grid.EndColumn - 1)];
        }

        // ----- the samples -----

        private static int ForEach(HeightGrid grid, CancellationToken token, Func<float, float, float, float> change)
        {
            return ForEach(grid, float.NegativeInfinity, float.PositiveInfinity, float.NegativeInfinity, float.PositiveInfinity, token, change);
        }

        // Calls the function with x, z and the height of every sample in the rectangle.
        private static int ForEach(
            HeightGrid grid, float minX, float maxX, float minZ, float maxZ, CancellationToken token, Func<float, float, float, float> change)
        {
            var (firstColumn, endColumn) = Columns(grid, minX, maxX);
            var (firstRow, endRow) = Rows(grid, minZ, maxZ);
            var heights = grid.Heights;
            var total = 0;
            ForRows(firstRow, endRow, token, row =>
            {
                var changed = 0;
                var z = grid.Z(row);
                for (var column = firstColumn; column < endColumn; column++)
                {
                    var old = heights[row, column];
                    var height = change(grid.X(column), z, old);
                    if (height != old)
                    {
                        heights[row, column] = height;
                        changed++;
                    }
                }

                Interlocked.Add(ref total, changed);
            });
            return total;
        }

        private static (int First, int End) Columns(HeightGrid grid, float min, float max)
        {
            return Within(min, max, grid.OriginX + (double)grid.Column0 * grid.StepX, grid.StepX, grid.FirstColumn, grid.EndColumn);
        }

        private static (int First, int End) Rows(HeightGrid grid, float min, float max)
        {
            return Within(min, max, grid.OriginZ + (double)grid.Row0 * grid.StepZ, grid.StepZ, grid.FirstRow, grid.EndRow);
        }

        private static (int First, int End) Within(double min, double max, double origin, double step, int first, int end)
        {
            var from = Math.Min(Math.Max(Math.Ceiling((min - origin) / step), first), end);
            var to = Math.Min(Math.Max(Math.Floor((max - origin) / step) + 1, from), end);
            return ((int)from, (int)to);
        }

        private static void ForRows(int first, int end, CancellationToken token, Action<int> action)
        {
            // One core stays free for the editor.
            var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Max(Environment.ProcessorCount - 1, 1) };
            Parallel.For(first, end, options, action);
        }

        // ----- noise and numbers -----

        /// <summary>Noise of several octaves, from -1 to 1. It depends only on the place and on the seed.</summary>
        internal static float Fractal(float x, float z, float scale, int octaves, int seed)
        {
            double frequency = 1.0 / scale;
            float sum = 0, weight = 1, weights = 0;
            for (var octave = 0; octave < octaves; octave++)
            {
                sum += weight * Gradient(x * frequency, z * frequency, Mix((uint)seed, (uint)octave));
                weights += weight;
                weight *= 0.5f;
                frequency *= 2;
            }

            return sum / weights;
        }

        // Gradient noise on a grid with the side 1.
        private static float Gradient(double x, double z, uint seed)
        {
            var column = Math.Floor(x);
            var row = Math.Floor(z);
            var dx = (float)(x - column);
            var dz = (float)(z - row);
            var ix = unchecked((uint)(long)column);
            var iz = unchecked((uint)(long)row);
            var u = Fade(dx);
            var near = Lerp(Corner(ix, iz, seed, dx, dz), Corner(unchecked(ix + 1), iz, seed, dx - 1, dz), u);
            var far = Lerp(Corner(ix, unchecked(iz + 1), seed, dx, dz - 1), Corner(unchecked(ix + 1), unchecked(iz + 1), seed, dx - 1, dz - 1), u);
            // Without the factor the noise reaches only the half of the root of 2.
            return Math.Min(Math.Max(Lerp(near, far, Fade(dz)) * 1.4142135f, -1), 1);
        }

        private static float Corner(uint ix, uint iz, uint seed, float dx, float dz)
        {
            const float Diagonal = 0.70710677f;
            switch (Mix(Mix(seed, ix), iz) & 7)
            {
                case 0: return dx;
                case 1: return -dx;
                case 2: return dz;
                case 3: return -dz;
                case 4: return (dx + dz) * Diagonal;
                case 5: return (dx - dz) * Diagonal;
                case 6: return (-dx + dz) * Diagonal;
                default: return (-dx - dz) * Diagonal;
            }
        }

        // Spreads the bits of both numbers over the result.
        private static uint Mix(uint a, uint b)
        {
            unchecked
            {
                var h = (a ^ (b * 0x9E3779B1u)) + 0x7F4A7C15u;
                h = (h ^ (h >> 16)) * 0x85EBCA6Bu;
                h = (h ^ (h >> 13)) * 0xC2B2AE35u;
                return h ^ (h >> 16);
            }
        }

        private static float Fade(float t)
        {
            return t * t * t * (t * (t * 6 - 15) + 10);
        }

        private static float Smoothstep(float t)
        {
            return t * t * (3 - 2 * t);
        }

        private static float Lerp(float a, float b, float t)
        {
            return a + (b - a) * t;
        }

        private static float Distance(float x, float z, float otherX, float otherZ)
        {
            return (float)Math.Sqrt((x - otherX) * (x - otherX) + (z - otherZ) * (z - otherZ));
        }

        private static float DistanceToSegment(float x, float z, TerrainPoint a, TerrainPoint b)
        {
            var dx = b.X - a.X;
            var dz = b.Z - a.Z;
            var length = dx * dx + dz * dz;
            var t = length <= 0 ? 0 : Math.Min(Math.Max(((x - a.X) * dx + (z - a.Z) * dz) / length, 0), 1);
            return Distance(x, z, a.X + t * dx, a.Z + t * dz);
        }
    }
}
