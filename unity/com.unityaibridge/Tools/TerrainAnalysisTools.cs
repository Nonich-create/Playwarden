#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    public sealed class TerrainLayerReport
    {
        public int Index { get; set; }

        public string Name { get; set; } = "";

        /// <summary>The TerrainLayer file; null when it is missing.</summary>
        public string? Asset { get; set; }

        /// <summary>The asset path of the colour texture; null when the layer has none.</summary>
        public string? Diffuse { get; set; }

        public string? Normal { get; set; }

        /// <summary>Metres that one copy of the texture covers along x.</summary>
        public float TileSize { get; set; }

        /// <summary>The same along z.</summary>
        public float TileSizeZ { get; set; }

        /// <summary>The share of the area that the layer covers, from 0 to 1. Only in analyze_terrain, and only when a cell of the texture map lies in the region.</summary>
        public double? Share { get; set; }
    }

    public sealed class TreePrototypeInfo
    {
        public int Index { get; set; }

        public string Prefab { get; set; } = "";

        public int Count { get; set; }
    }

    public sealed class DetailPrototypeInfo
    {
        public int Index { get; set; }

        /// <summary>The prefab or the texture of the grass.</summary>
        public string Asset { get; set; } = "";

        /// <summary>The cells of the detail map where it grows.</summary>
        public int Cells { get; set; }
    }

    public sealed class VegetationInfo
    {
        public int Trees { get; set; }

        public List<TreePrototypeInfo> TreePrototypes { get; set; } = new List<TreePrototypeInfo>();

        public int DetailResolution { get; set; }

        public List<DetailPrototypeInfo> DetailPrototypes { get; set; } = new List<DetailPrototypeInfo>();
    }

    public sealed class SlopeBand
    {
        /// <summary>From this slope, degrees.</summary>
        public float From { get; set; }

        /// <summary>Up to this slope; null for the last band.</summary>
        public float? To { get; set; }

        public double Share { get; set; }
    }

    public sealed class TerrainInfo
    {
        public ObjectRef Terrain { get; set; } = new ObjectRef();

        public string Asset { get; set; } = "";

        /// <summary>The corner with the smallest x, y and z.</summary>
        public Vector3 Position { get; set; }

        public Vector3 Size { get; set; }

        public int HeightmapResolution { get; set; }

        public float SampleSpacing { get; set; }

        /// <summary>World heights, metres, of what the terrain is now, saved or not.</summary>
        public float MinHeight { get; set; }

        public float MaxHeight { get; set; }

        public TerrainSpot Lowest { get; set; } = new TerrainSpot();

        public TerrainSpot Highest { get; set; } = new TerrainSpot();

        /// <summary>Degrees.</summary>
        public double AverageSlope { get; set; }

        public float MaxSlope { get; set; }

        public int AlphamapResolution { get; set; }

        public List<TerrainLayerReport> Layers { get; set; } = new List<TerrainLayerReport>();

        public VegetationInfo Vegetation { get; set; } = new VegetationInfo();

        public List<string>? Warnings { get; set; }
    }

    public sealed class TerrainAnalysis
    {
        public ObjectRef Terrain { get; set; } = new ObjectRef();

        /// <summary>What was measured: 'region' without what lies outside of the terrain, or the whole terrain.</summary>
        public TerrainRegion Region { get; set; } = new TerrainRegion();

        public int Samples { get; set; }

        public float MinHeight { get; set; }

        public float MaxHeight { get; set; }

        public TerrainSpot Lowest { get; set; } = new TerrainSpot();

        public TerrainSpot Highest { get; set; } = new TerrainSpot();

        /// <summary>Degrees.</summary>
        public double AverageSlope { get; set; }

        public float SteepestSlope { get; set; }

        /// <summary>The slope up to which ground counts as walkable, degrees.</summary>
        public float MaxSlope { get; set; }

        /// <summary>The share of the samples with a slope up to 'maxSlope', from 0 to 1.</summary>
        public double WalkableRatio { get; set; }

        public List<SlopeBand> SlopeBands { get; set; } = new List<SlopeBand>();

        /// <summary>The texture layers with the share of the measured area that each covers; empty when the terrain has none.</summary>
        public List<TerrainLayerReport> LayerShares { get; set; } = new List<TerrainLayerReport>();

        /// <summary>The trees and the grass in 'region' as it was given.</summary>
        public VegetationInfo Vegetation { get; set; } = new VegetationInfo();

        public long Ms { get; set; }

        public List<string>? Warnings { get; set; }
    }

    public sealed class TerrainLayerAt
    {
        public int Index { get; set; }

        public string Name { get; set; } = "";

        /// <summary>The weight of the layer at the place, from 0 to 1.</summary>
        public float Weight { get; set; }
    }

    public sealed class TerrainSample
    {
        public float X { get; set; }

        public float Z { get; set; }

        /// <summary>False when the place is not over the terrain: nothing else is given for it.</summary>
        public bool Inside { get; set; }

        /// <summary>World height, metres.</summary>
        public float? Height { get; set; }

        /// <summary>Degrees, as the rules of paint_terrain and scatter_trees see it.</summary>
        public float? Slope { get; set; }

        /// <summary>The layer with the greatest weight; null when the terrain has no layers.</summary>
        public TerrainLayerAt? DominantLayer { get; set; }
    }

    public sealed class SampledTerrain
    {
        public ObjectRef Terrain { get; set; } = new ObjectRef();

        public List<TerrainSample> Points { get; set; } = new List<TerrainSample>();

        public int Outside { get; set; }

        public List<string>? Warnings { get; set; }
    }

    /// <summary>Numbers about a terrain, by which the agent corrects what it has built.</summary>
    public static class TerrainAnalysisTools
    {
        internal const int MaxPoints = 500;
        private const string Category = "Terrain";
        private const float DefaultMaxSlope = 30;
        private const int StripRows = 128;

        [BridgeTool(
            "get_terrain_info",
            "Describes a terrain: where it is and how big, the range of its heights and slopes, its texture layers (the index is what the rules of paint_terrain and scatter_trees use), "
            + "and its trees and grass. What is not saved yet is included. analyze_terrain measures an area.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static TerrainInfo GetTerrainInfo(ToolContext context, [ToolParam(TerrainTools.TerrainText)] string terrain)
        {
            var target = TerrainAccess.Find(context, terrain);
            var data = target.Data;
            var whole = new SampleRect(0, 0, target.Resolution, target.Resolution);
            var stats = TerrainStatistics.Measure(
                data.GetHeights(0, 0, target.Resolution, target.Resolution), whole, whole, target.Resolution, target.Position, target.Size, DefaultMaxSlope);
            var warnings = new List<string>();
            var layers = LayersOf(data);
            if (layers.Count == 0)
            {
                warnings.Add("The terrain has no texture layers: set_terrain_layers adds them.");
            }

            target.WarnOfOthers(warnings);

            var info = new TerrainInfo
            {
                Terrain = ComponentTools.RefOf(context, target.Terrain.gameObject),
                Asset = target.Path,
                Position = target.Position,
                Size = target.Size,
                HeightmapResolution = target.Resolution,
                SampleSpacing = Math.Max(target.Size.x, target.Size.z) / (target.Resolution - 1),
                MinHeight = stats.MinHeight,
                MaxHeight = stats.MaxHeight,
                Lowest = stats.Lowest,
                Highest = stats.Highest,
                AverageSlope = Math.Round(stats.AverageSlope, 2),
                MaxSlope = stats.MaxSlope,
                AlphamapResolution = data.alphamapResolution,
                Layers = layers,
                Vegetation = VegetationOf(target, null, warnings),
                Warnings = warnings.Count > 0 ? warnings : null
            };
            ToolLog.Trace($"Terrain {target.Path} described, request {context.RequestId}: heights {Text(stats.MinHeight)} to {Text(stats.MaxHeight)}, {layers.Count} layers, {info.Vegetation.Trees} trees.");
            return info;
        }

        [BridgeTool(
            "analyze_terrain",
            "Measures a terrain or a rectangle of it: the lowest and the highest place, the average and the steepest slope, the share of ground that is gentle enough to walk on, "
            + "the share of each texture layer, and the trees and grass. Use it after sculpt_terrain, paint_terrain and scatter_trees to check what they have made. "
            + "What is not saved yet is included.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static TerrainAnalysis AnalyzeTerrain(
            ToolContext context,
            [ToolParam(TerrainTools.TerrainText)] string terrain,
            [ToolParam("The slope in degrees up to which ground is walkable, above 0 and up to 90. Default: 30.")] float maxSlope = DefaultMaxSlope,
            [ToolParam("Only this rectangle, world metres. Default: the whole terrain.")] TerrainRegion? region = null)
        {
            if (!(maxSlope > 0 && maxSlope <= 90))
            {
                throw Invalid(FormattableString.Invariant($"'maxSlope' must be above 0 and at most 90 degrees, got {maxSlope}."));
            }

            var target = TerrainAccess.Find(context, terrain);
            var data = target.Data;
            var watch = Stopwatch.StartNew();
            var rect = TerrainSamples.Of(region, target.Position, target.Size, target.Resolution);
            var window = rect.Grow(1, target.Resolution);
            var stats = TerrainStatistics.Measure(
                data.GetHeights(window.Column, window.Row, window.Columns, window.Rows), window, rect, target.Resolution, target.Position, target.Size, maxSlope);
            var measured = TerrainSamples.ToRegion(rect, target.Position, target.Size, target.Resolution);

            var warnings = new List<string>();
            var layers = LayersOf(data);
            if (layers.Count == 0)
            {
                warnings.Add("The terrain has no texture layers, so there are no layer shares: set_terrain_layers adds them.");
            }
            else if (!(SplatRules.FindCells(region, target.Position, target.Size, data.alphamapResolution) is { } cells))
            {
                warnings.Add(FormattableString.Invariant(
                    $"'region' is so small that no cell of the texture map has its centre in it, so there are no layer shares. A cell is {target.Size.x / data.alphamapResolution:0.##} x {target.Size.z / data.alphamapResolution:0.##} m. sample_terrain tells the layer at a place."));
            }
            else
            {
                var shares = ShareOf(data, cells, layers.Count);
                for (var i = 0; i < layers.Count; i++)
                {
                    layers[i].Share = Math.Round(shares[i], 4);
                }
            }

            var analysis = new TerrainAnalysis
            {
                Terrain = ComponentTools.RefOf(context, target.Terrain.gameObject),
                Region = measured,
                Samples = stats.Samples,
                MinHeight = stats.MinHeight,
                MaxHeight = stats.MaxHeight,
                Lowest = stats.Lowest,
                Highest = stats.Highest,
                AverageSlope = Math.Round(stats.AverageSlope, 2),
                SteepestSlope = stats.MaxSlope,
                MaxSlope = maxSlope,
                WalkableRatio = Math.Round(stats.WalkableRatio, 4),
                SlopeBands = BandsOf(stats),
                LayerShares = layers,
                Vegetation = VegetationOf(target, region, warnings),
                Warnings = warnings.Count > 0 ? warnings : null
            };
            analysis.Ms = watch.ElapsedMilliseconds;
            ToolLog.Trace(
                $"Terrain {target.Path} analyzed, request {context.RequestId}: {stats.Samples} samples, slope up to {Text(maxSlope)} is {Text((float)(stats.WalkableRatio * 100))} % of them, "
                + $"{layers.Count} layers, {analysis.Vegetation.Trees} trees, {analysis.Ms} ms.");
            return analysis;
        }

        [BridgeTool(
            "sample_terrain",
            "Asks the ground at up to 500 places: its height, its slope and the texture layer that shows. Places that are not over the terrain are marked 'inside': false. "
            + "To see whether a building site is flat or a path is walkable, sample a few places on it.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static SampledTerrain SampleTerrain(
            ToolContext context,
            [ToolParam(TerrainTools.TerrainText)] string terrain,
            [ToolParam("The places: world x and z, metres. 1 to 500.")] List<TerrainPoint> points)
        {
            if (points == null || points.Count == 0 || points.Count > MaxPoints)
            {
                throw Invalid($"'points' must have from 1 to {MaxPoints} places, got {points?.Count ?? 0}.");
            }

            for (var i = 0; i < points.Count; i++)
            {
                if (points[i] == null || float.IsNaN(points[i].X) || float.IsInfinity(points[i].X) || float.IsNaN(points[i].Z) || float.IsInfinity(points[i].Z))
                {
                    throw Invalid($"'points[{i}]' must have a finite x and z.");
                }
            }

            var target = TerrainAccess.Find(context, terrain);
            var data = target.Data;
            var position = target.Position;
            var size = target.Size;
            var inside = points.Select(p => p.X >= position.x && p.X <= position.x + size.x && p.Z >= position.z && p.Z <= position.z + size.z).ToList();
            var result = new SampledTerrain { Terrain = ComponentTools.RefOf(context, target.Terrain.gameObject), Outside = inside.Count(i => !i) };
            var layers = LayersOf(data);
            var surface = Surface(target, points, inside);
            var alpha = data.alphamapResolution;
            for (var i = 0; i < points.Count; i++)
            {
                var sample = new TerrainSample { X = points[i].X, Z = points[i].Z, Inside = inside[i] };
                if (inside[i])
                {
                    sample.Height = surface!.Height(points[i].X, points[i].Z);
                    sample.Slope = surface.Slope(points[i].X, points[i].Z);
                    if (layers.Count > 0)
                    {
                        var column = Math.Min((int)((points[i].X - position.x) / size.x * alpha), alpha - 1);
                        var row = Math.Min((int)((points[i].Z - position.z) / size.z * alpha), alpha - 1);
                        var weights = data.GetAlphamaps(column, row, 1, 1);
                        var best = 0;
                        for (var layer = 1; layer < Math.Min(layers.Count, weights.GetLength(2)); layer++)
                        {
                            if (weights[0, 0, layer] > weights[0, 0, best])
                            {
                                best = layer;
                            }
                        }

                        sample.DominantLayer = new TerrainLayerAt { Index = best, Name = layers[best].Name, Weight = weights[0, 0, best] };
                    }
                }

                result.Points.Add(sample);
            }

            var warnings = new List<string>();
            if (result.Outside > 0)
            {
                warnings.Add($"{result.Outside} of {points.Count} places are not over the terrain, which covers x from {Text(position.x)} to {Text(position.x + size.x)} and z from {Text(position.z)} to {Text(position.z + size.z)}.");
            }

            if (layers.Count == 0)
            {
                warnings.Add("The terrain has no texture layers, so there is no 'dominantLayer': set_terrain_layers adds them.");
            }

            result.Warnings = warnings.Count > 0 ? warnings : null;
            ToolLog.Trace($"Terrain {target.Path} sampled, request {context.RequestId}: {points.Count} places, {result.Outside} outside.");
            return result;
        }

        // ----- helpers -----

        // The heights around the places that are over the terrain, enough for height and slope there.
        private static SplatSurface? Surface(TerrainTarget target, List<TerrainPoint> points, List<bool> inside)
        {
            var resolution = target.Resolution;
            int minColumn = int.MaxValue, maxColumn = int.MinValue, minRow = int.MaxValue, maxRow = int.MinValue;
            for (var i = 0; i < points.Count; i++)
            {
                if (!inside[i])
                {
                    continue;
                }

                var u = (points[i].X - (double)target.Position.x) / target.Size.x * (resolution - 1);
                var v = (points[i].Z - (double)target.Position.z) / target.Size.z * (resolution - 1);
                minColumn = Math.Min(minColumn, (int)Math.Floor(u));
                maxColumn = Math.Max(maxColumn, (int)Math.Floor(u));
                minRow = Math.Min(minRow, (int)Math.Floor(v));
                maxRow = Math.Max(maxRow, (int)Math.Floor(v));
            }

            if (minColumn == int.MaxValue)
            {
                return null;
            }

            // One sample before and two after: the slope looks one sample to each side, the height two cells of a square.
            var column = Math.Max(minColumn - 2, 0);
            var row = Math.Max(minRow - 2, 0);
            var window = new SampleRect(column, row, Math.Min(maxColumn + 3, resolution - 1) - column + 1, Math.Min(maxRow + 3, resolution - 1) - row + 1);
            return new SplatSurface(target.Data.GetHeights(window.Column, window.Row, window.Columns, window.Rows), window, resolution, target.Position, target.Size);
        }

        private static List<TerrainLayerReport> LayersOf(TerrainData data)
        {
            var result = new List<TerrainLayerReport>();
            var layers = data.terrainLayers;
            for (var i = 0; i < layers.Length; i++)
            {
                var layer = layers[i];
                string? PathOf(UnityEngine.Object? asset) => asset != null && AssetDatabase.GetAssetPath(asset) is { Length: > 0 } path ? path : null;
                result.Add(new TerrainLayerReport
                {
                    Index = i,
                    Name = layer != null ? layer.name : "(missing)",
                    Asset = PathOf(layer),
                    Diffuse = layer != null ? PathOf(layer.diffuseTexture) : null,
                    Normal = layer != null ? PathOf(layer.normalMapTexture) : null,
                    TileSize = layer != null ? layer.tileSize.x : 0,
                    TileSizeZ = layer != null ? layer.tileSize.y : 0
                });
            }

            return result;
        }

        // The area that each layer covers, from the weight map read in strips: the largest map would take hundreds of MB at once.
        private static double[] ShareOf(TerrainData data, SampleRect cells, int layers)
        {
            var sums = new double[layers];
            for (var first = 0; first < cells.Rows; first += StripRows)
            {
                var rows = Math.Min(StripRows, cells.Rows - first);
                var strip = data.GetAlphamaps(cells.Column, cells.Row + first, cells.Columns, rows);
                var count = Math.Min(layers, strip.GetLength(2));
                for (var row = 0; row < rows; row++)
                {
                    for (var column = 0; column < cells.Columns; column++)
                    {
                        for (var layer = 0; layer < count; layer++)
                        {
                            sums[layer] += strip[row, column, layer];
                        }
                    }
                }
            }

            var total = (double)cells.Columns * cells.Rows;
            return sums.Select(s => s / Math.Max(total, 1)).ToArray();
        }

        /// <param name="area">Null for the whole terrain.</param>
        private static VegetationInfo VegetationOf(TerrainTarget target, TerrainRegion? area, List<string> warnings)
        {
            var data = target.Data;
            var info = new VegetationInfo { DetailResolution = data.detailResolution };
            var trees = data.treeInstances;
            var prototypes = data.treePrototypes;
            var counts = new int[prototypes.Length];
            var total = 0;
            foreach (var tree in trees)
            {
                if (area != null)
                {
                    var x = target.Position.x + tree.position.x * (double)target.Size.x;
                    var z = target.Position.z + tree.position.z * (double)target.Size.z;
                    if (x < area.X || x > (double)area.X + area.Width || z < area.Z || z > (double)area.Z + area.Length)
                    {
                        continue;
                    }
                }

                total++;
                if (tree.prototypeIndex >= 0 && tree.prototypeIndex < counts.Length)
                {
                    counts[tree.prototypeIndex]++;
                }
            }

            info.Trees = total;
            for (var i = 0; i < prototypes.Length; i++)
            {
                info.TreePrototypes.Add(new TreePrototypeInfo { Index = i, Prefab = prototypes[i].prefab == null ? "(missing)" : AssetDatabase.GetAssetPath(prototypes[i].prefab), Count = counts[i] });
            }

            var details = data.detailPrototypes;
            var resolution = data.detailResolution;
            if (details.Length > 0 && resolution > 0)
            {
                var cells = SplatRules.FindCells(area, target.Position, target.Size, resolution);
                if (cells == null)
                {
                    warnings.Add(FormattableString.Invariant(
                        $"'region' is so small that no cell of the detail map has its centre in it, so its grass is not counted. A cell is {target.Size.x / resolution:0.##} x {target.Size.z / resolution:0.##} m."));
                }

                for (var i = 0; i < details.Length; i++)
                {
                    var covered = cells is { } c ? Covered(data.GetDetailLayer(c.Column, c.Row, c.Columns, c.Rows, i)) : 0;
                    var asset = details[i].usePrototypeMesh ? (UnityEngine.Object?)details[i].prototype : details[i].prototypeTexture;
                    info.DetailPrototypes.Add(new DetailPrototypeInfo { Index = i, Asset = asset == null ? "(missing)" : AssetDatabase.GetAssetPath(asset), Cells = covered });
                }
            }

            return info;
        }

        private static int Covered(int[,] layer)
        {
            var covered = 0;
            for (var row = 0; row < layer.GetLength(0); row++)
            {
                for (var column = 0; column < layer.GetLength(1); column++)
                {
                    covered += layer[row, column] > 0 ? 1 : 0;
                }
            }

            return covered;
        }

        private static List<SlopeBand> BandsOf(TerrainStatistics stats)
        {
            var edges = TerrainStatistics.BandEdges;
            var bands = new List<SlopeBand>();
            for (var i = 0; i <= edges.Length; i++)
            {
                bands.Add(new SlopeBand { From = i == 0 ? 0 : edges[i - 1], To = i < edges.Length ? edges[i] : (float?)null, Share = Math.Round(stats.Bands[i] / (double)Math.Max(stats.Samples, 1), 4) });
            }

            return bands;
        }

        private static string Text(float value)
        {
            return value.ToString("0.##", CultureInfo.InvariantCulture);
        }

        private static ToolException Invalid(string message)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message);
        }
    }
}
