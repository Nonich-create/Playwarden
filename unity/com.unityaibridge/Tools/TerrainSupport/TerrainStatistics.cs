#nullable enable

using System;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>A place on the ground with its height.</summary>
    public sealed class TerrainSpot
    {
        public float X { get; set; }

        public float Z { get; set; }

        /// <summary>World height, metres.</summary>
        public float Height { get; set; }
    }

    /// <summary>What the heights of an area of a terrain say. Pure functions: no API of Unity.</summary>
    internal sealed class TerrainStatistics
    {
        /// <summary>The upper edges of the slope bands, degrees. The last band has no upper edge.</summary>
        public static readonly float[] BandEdges = { 5, 15, 30, 45 };

        public float MinHeight { get; private set; }

        public float MaxHeight { get; private set; }

        public TerrainSpot Lowest { get; private set; } = new TerrainSpot();

        public TerrainSpot Highest { get; private set; } = new TerrainSpot();

        public double AverageSlope { get; private set; }

        public float MaxSlope { get; private set; }

        /// <summary>Samples at or below the slope that was asked for.</summary>
        public double WalkableRatio { get; private set; }

        /// <summary>How many samples lie in each band of <see cref="BandEdges"/>.</summary>
        public int[] Bands { get; } = new int[BandEdges.Length + 1];

        public int Samples { get; private set; }

        /// <param name="heights">The samples of <paramref name="window"/>, from 0 to 1, indexed [row, column]; the window holds <paramref name="rect"/> and the samples around it.</param>
        /// <param name="maxSlope">Degrees; a sample with a slope up to it counts as walkable.</param>
        public static TerrainStatistics Measure(float[,] heights, SampleRect window, SampleRect rect, int resolution, Vector3 position, Vector3 size, float maxSlope)
        {
            var result = new TerrainStatistics { MinHeight = float.MaxValue, MaxHeight = float.MinValue };
            var stepX = size.x / (resolution - 1);
            var stepZ = size.z / (resolution - 1);
            double slopeSum = 0;
            var walkable = 0;
            for (var row = rect.Row; row < rect.Row + rect.Rows; row++)
            {
                var r0 = Math.Max(row - 1, 0);
                var r1 = Math.Min(row + 1, resolution - 1);
                for (var column = rect.Column; column < rect.Column + rect.Columns; column++)
                {
                    var c0 = Math.Max(column - 1, 0);
                    var c1 = Math.Min(column + 1, resolution - 1);
                    var h = position.y + heights[row - window.Row, column - window.Column] * size.y;
                    if (h < result.MinHeight)
                    {
                        result.MinHeight = h;
                        result.Lowest = new TerrainSpot { X = position.x + column * stepX, Z = position.z + row * stepZ, Height = h };
                    }

                    if (h > result.MaxHeight)
                    {
                        result.MaxHeight = h;
                        result.Highest = new TerrainSpot { X = position.x + column * stepX, Z = position.z + row * stepZ, Height = h };
                    }

                    var gx = (heights[row - window.Row, c1 - window.Column] - heights[row - window.Row, c0 - window.Column]) * size.y / ((c1 - c0) * stepX);
                    var gz = (heights[r1 - window.Row, column - window.Column] - heights[r0 - window.Row, column - window.Column]) * size.y / ((r1 - r0) * stepZ);
                    var slope = (float)(Math.Atan(Math.Sqrt((double)gx * gx + (double)gz * gz)) * 180 / Math.PI);
                    slopeSum += slope;
                    result.MaxSlope = Math.Max(result.MaxSlope, slope);
                    if (slope <= maxSlope)
                    {
                        walkable++;
                    }

                    var band = 0;
                    while (band < BandEdges.Length && slope >= BandEdges[band])
                    {
                        band++;
                    }

                    result.Bands[band]++;
                }
            }

            result.Samples = rect.Columns * rect.Rows;
            result.AverageSlope = slopeSum / Math.Max(result.Samples, 1);
            result.WalkableRatio = walkable / (double)Math.Max(result.Samples, 1);
            return result;
        }
    }
}
