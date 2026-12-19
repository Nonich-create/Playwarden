#nullable enable

using System;
using Newtonsoft.Json;
using UnityAiBridge.Sdk;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>A rectangle on the ground, in world metres.</summary>
    public sealed class TerrainRegion
    {
        [JsonRequired]
        [ToolParam("World x of the corner with the smallest x and z, metres.")]
        public float X { get; set; }

        [JsonRequired]
        [ToolParam("World z of that corner, metres.")]
        public float Z { get; set; }

        [JsonRequired]
        [ToolParam("Size along x, metres.")]
        public float Width { get; set; }

        [JsonRequired]
        [ToolParam("Size along z, metres.")]
        public float Length { get; set; }

        /// <returns>Null when the rectangle is usable.</returns>
        internal string? ProblemOf(string name)
        {
            const float Max = TerrainOperations.MaxLength;
            return !(Math.Abs(X) <= Max && Math.Abs(Z) <= Max) ? FormattableString.Invariant($"'{name}.x' and '{name}.z' must be from {-Max} to {Max}, got {X} and {Z}.")
                : !(Width > 0 && Width <= Max && Length > 0 && Length <= Max)
                    ? FormattableString.Invariant($"'{name}.width' and '{name}.length' must be above 0 and at most {Max}, got {Width} and {Length}.")
                    : null;
        }
    }

    /// <summary>Samples of a heightmap: columns go along x, rows along z.</summary>
    internal readonly struct SampleRect
    {
        public SampleRect(int column, int row, int columns, int rows)
        {
            Column = column;
            Row = row;
            Columns = columns;
            Rows = rows;
        }

        public int Column { get; }

        public int Row { get; }

        public int Columns { get; }

        public int Rows { get; }

        /// <summary>With the samples around it, as far as the map goes.</summary>
        public SampleRect Grow(int by, int resolution)
        {
            var column = Math.Max(Column - by, 0);
            var row = Math.Max(Row - by, 0);
            return new SampleRect(column, row, Math.Min(Column + Columns + by, resolution) - column, Math.Min(Row + Rows + by, resolution) - row);
        }
    }

    /// <summary>The way from world metres to the samples of a heightmap. The first and the last sample lie on the edges of the terrain.</summary>
    internal static class TerrainSamples
    {
        /// <param name="region">Null for the whole terrain. What lies outside of the terrain is cut off.</param>
        /// <param name="position">The corner of the terrain. Its rotation and scale do not count: Unity draws a terrain without them.</param>
        /// <exception cref="ToolException">No sample lies in the region.</exception>
        public static SampleRect Of(TerrainRegion? region, Vector3 position, Vector3 size, int resolution)
        {
            if (region == null)
            {
                return new SampleRect(0, 0, resolution, resolution);
            }

            if (region.ProblemOf("region") is { } problem)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, problem + " Nothing was changed.");
            }

            var (column, columns) = Range(region.X - (double)position.x, region.Width, size.x, resolution);
            var (row, rows) = Range(region.Z - (double)position.z, region.Length, size.z, resolution);
            if (columns <= 0 || rows <= 0)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    "No height sample of the terrain lies in 'region'. Nothing was changed.",
                    FormattableString.Invariant($"The terrain covers x from {position.x} to {position.x + size.x} and z from {position.z} to {position.z + size.z}, ")
                    + FormattableString.Invariant($"with a sample every {size.x / (resolution - 1):0.###} m along x and {size.z / (resolution - 1):0.###} m along z."));
            }

            return new SampleRect(column, row, columns, rows);
        }

        /// <summary>The place that the samples take, for the answer.</summary>
        public static TerrainRegion ToRegion(SampleRect rect, Vector3 position, Vector3 size, int resolution)
        {
            var stepX = size.x / (resolution - 1);
            var stepZ = size.z / (resolution - 1);
            return new TerrainRegion
            {
                X = position.x + rect.Column * stepX, Z = position.z + rect.Row * stepZ,
                Width = (rect.Columns - 1) * stepX, Length = (rect.Rows - 1) * stepZ
            };
        }

        private static (int First, int Count) Range(double start, double length, double size, int resolution)
        {
            // Without the tolerance a region that ends on a sample would lose it to rounding.
            const double Tolerance = 1e-3;
            var step = size / (resolution - 1);
            var first = Math.Max(Math.Ceiling(start / step - Tolerance), 0);
            var last = Math.Min(Math.Floor((start + length) / step + Tolerance), resolution - 1);
            return last < first ? (0, 0) : ((int)first, (int)(last - first) + 1);
        }
    }
}
