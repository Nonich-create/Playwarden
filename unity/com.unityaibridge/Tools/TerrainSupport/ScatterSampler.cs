#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using UnityAiBridge.Sdk;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>A rectangle of the ground in world metres: from its smallest x and z up to, but not including, its largest.</summary>
    internal readonly struct ScatterArea
    {
        public ScatterArea(double minX, double minZ, double maxX, double maxZ)
        {
            MinX = minX;
            MinZ = minZ;
            MaxX = maxX;
            MaxZ = maxZ;
        }

        public double MinX { get; }

        public double MinZ { get; }

        public double MaxX { get; }

        public double MaxZ { get; }

        public double Width => MaxX - MinX;

        public double Length => MaxZ - MinZ;

        public bool Contains(double x, double z)
        {
            return x >= MinX && x < MaxX && z >= MinZ && z < MaxZ;
        }

        /// <summary>The region cut to the terrain, or the whole terrain.</summary>
        /// <exception cref="ToolException">The region is wrong, or it is not over the terrain.</exception>
        public static ScatterArea Of(TerrainRegion? region, Vector3 position, Vector3 size)
        {
            double minX = position.x, maxX = (double)position.x + size.x, minZ = position.z, maxZ = (double)position.z + size.z;
            if (region == null)
            {
                return new ScatterArea(minX, minZ, maxX, maxZ);
            }

            if (region.ProblemOf("region") is { } problem)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, problem + " Nothing was changed.");
            }

            var area = new ScatterArea(Math.Max(minX, region.X), Math.Max(minZ, region.Z), Math.Min(maxX, (double)region.X + region.Width), Math.Min(maxZ, (double)region.Z + region.Length));
            if (!(area.Width > 0 && area.Length > 0))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    "'region' is not over the terrain. Nothing was changed.",
                    FormattableString.Invariant($"The terrain covers x from {minX} to {maxX} and z from {minZ} to {maxZ}."));
            }

            return area;
        }

        /// <summary>The height samples that the area and the slope at its edges need.</summary>
        public SampleRect Samples(Vector3 position, Vector3 size, int resolution)
        {
            var (column, columns) = Between(MinX - position.x, MaxX - position.x, size.x, resolution - 1, 2, resolution - 1, true);
            var (row, rows) = Between(MinZ - position.z, MaxZ - position.z, size.z, resolution - 1, 2, resolution - 1, true);
            return new SampleRect(column, row, columns, rows);
        }

        /// <summary>The cells of a map across the terrain that the area touches.</summary>
        public SampleRect Cells(Vector3 position, Vector3 size, int cells)
        {
            var (column, columns) = Between(MinX - position.x, MaxX - position.x, size.x, cells, 0, cells - 1, false);
            var (row, rows) = Between(MinZ - position.z, MaxZ - position.z, size.z, cells, 0, cells - 1, false);
            return new SampleRect(column, row, columns, rows);
        }

        public TerrainRegion ToRegion()
        {
            return new TerrainRegion { X = (float)MinX, Z = (float)MinZ, Width = (float)Width, Length = (float)Length };
        }

        // Indices from the one at "from" to the one at "to", with a margin, kept inside of the map.
        private static (int First, int Count) Between(double from, double to, double size, int steps, int margin, int last, bool roundUp)
        {
            var first = Math.Min(Math.Max((int)Math.Floor(from / size * steps) - margin, 0), last);
            var scaled = to / size * steps;
            var end = Math.Min(Math.Max((int)(roundUp ? Math.Ceiling(scaled) : Math.Floor(scaled)) + margin, first), last);
            return (first, end - first + 1);
        }
    }

    /// <summary>One place for a plant, and the random numbers from 0 to 1 that decide which plant it is, how big, and how it is turned.</summary>
    internal readonly struct ScatterPoint
    {
        public ScatterPoint(double x, double z, double pick, double size, double turn)
        {
            X = x;
            Z = z;
            Pick = pick;
            Size = size;
            Turn = turn;
        }

        public double X { get; }

        public double Z { get; }

        public double Pick { get; }

        public double Size { get; }

        public double Turn { get; }
    }

    /// <summary>The plants of every cell of a detail map, <c>[row, column]</c>.</summary>
    internal sealed class DetailGrid
    {
        public DetailGrid(int[,] counts, int planted, int reached)
        {
            Counts = counts;
            Planted = planted;
            Reached = reached;
        }

        public int[,] Counts { get; }

        /// <summary>The cells that got at least one plant.</summary>
        public int Planted { get; }

        /// <summary>The cells that the rules take at all.</summary>
        public int Reached { get; }
    }

    internal sealed class ScatterOutcome
    {
        public List<ScatterPoint> Points { get; } = new List<ScatterPoint>();

        /// <summary>The places that were tried.</summary>
        public int Candidates { get; set; }

        public int ByRules { get; set; }

        public int ByDistance { get; set; }

        public int ByExclusion { get; set; }
    }

    /// <summary>
    /// Places for plants: one candidate in each square of a net, as big as the density asks, at a random spot in it; the candidates come in a random order
    /// and stay or fall away by the rules and by the distance to those that are there. A pure function of the seed, the area and the rules: no API of Unity that a background thread may not use.
    /// </summary>
    internal static class ScatterSampler
    {
        /// <summary>The most places that one call may try.</summary>
        public const int MaxCandidates = 50000;

        private const double Hectare = 10000;

        /// <summary>How many places the density asks for in an area, at most: the squares of the net that touch it.</summary>
        public static double CandidateCount(ScatterArea area, double density)
        {
            var side = Side(density);
            var (_, columns) = Span(area.MinX, area.MaxX, side);
            var (_, rows) = Span(area.MinZ, area.MaxZ, side);
            return (double)columns * rows;
        }

        /// <param name="isExcluded">True for a place where nothing may grow.</param>
        /// <param name="weight">From 0 to 1: how much the rules take a place. A place stays with this chance.</param>
        /// <param name="existing">Plants that are there already, in world metres; a new one keeps its distance from them too.</param>
        /// <exception cref="OperationCanceledException">Cancelled; nothing is changed.</exception>
        public static ScatterOutcome Sample(
            ScatterArea area, double density, double minDistance, int seed, Func<double, double, bool> isExcluded, Func<double, double, float> weight,
            IReadOnlyList<(double X, double Z)> existing, CancellationToken token)
        {
            if (CandidateCount(area, density) > MaxCandidates)
            {
                throw new ArgumentOutOfRangeException(nameof(density), "More than " + MaxCandidates + " places.");
            }

            var side = Side(density);
            var (first, columns) = Span(area.MinX, area.MaxX, side);
            var (firstRow, rows) = Span(area.MinZ, area.MaxZ, side);
            var order = new long[columns * rows];
            var keys = new ulong[order.Length];
            for (var row = 0; row < rows; row++)
            {
                for (var column = 0; column < columns; column++)
                {
                    var at = row * columns + column;
                    order[at] = at;
                    keys[at] = Hash(seed, first + column, firstRow + row, 0);
                }
            }

            // Not by position: the corner of the area would win every quarrel over a place.
            Array.Sort(keys, order);

            var near = minDistance > 0 ? new DistanceGrid(minDistance) : null;
            if (near != null)
            {
                foreach (var (x, z) in existing)
                {
                    if (x >= area.MinX - minDistance && x <= area.MaxX + minDistance && z >= area.MinZ - minDistance && z <= area.MaxZ + minDistance)
                    {
                        near.Add(x, z);
                    }
                }
            }

            var outcome = new ScatterOutcome();
            for (var i = 0; i < order.Length; i++)
            {
                if ((i & 1023) == 0)
                {
                    token.ThrowIfCancellationRequested();
                }

                var column = first + (int)(order[i] % columns);
                var row = firstRow + (int)(order[i] / columns);
                var px = (column + Unit(seed, column, row, 1)) * side;
                var pz = (row + Unit(seed, column, row, 2)) * side;
                if (!area.Contains(px, pz))
                {
                    continue;
                }

                outcome.Candidates++;
                if (isExcluded(px, pz))
                {
                    outcome.ByExclusion++;
                    continue;
                }

                var w = weight(px, pz);
                if (!(w > 0) || Unit(seed, column, row, 3) >= w)
                {
                    outcome.ByRules++;
                    continue;
                }

                if (near != null && near.IsNear(px, pz))
                {
                    outcome.ByDistance++;
                    continue;
                }

                near?.Add(px, pz);
                outcome.Points.Add(new ScatterPoint(px, pz, Unit(seed, column, row, 4), Unit(seed, column, row, 5), Unit(seed, column, row, 6)));
            }

            return outcome;
        }

        /// <summary>
        /// How much grass each cell of a detail map gets: the weight of its centre times the density, up to `most`. The map holds whole numbers only, and
        /// what is left over decides by chance whether the cell gets one more: so thin grass stands in some cells, where rounding would leave all of them empty.
        /// </summary>
        /// <exception cref="OperationCanceledException">Cancelled; nothing is changed.</exception>
        public static DetailGrid DetailCounts(
            ScatterField field, SampleRect cells, int resolution, Vector3 position, Vector3 size, float density, int most, int seed, CancellationToken token)
        {
            var counts = new int[cells.Rows, cells.Columns];
            var planted = 0;
            var reached = 0;
            for (var row = 0; row < cells.Rows; row++)
            {
                token.ThrowIfCancellationRequested();
                var z = position.z + (cells.Row + row + 0.5) / resolution * size.z;
                for (var column = 0; column < cells.Columns; column++)
                {
                    var x = position.x + (cells.Column + column + 0.5) / resolution * size.x;
                    if (field.IsExcluded(x, z))
                    {
                        continue;
                    }

                    var amount = (double)(field.Weight(x, z) * density * most);
                    reached += amount > 0 ? 1 : 0;
                    var count = (int)amount;
                    count += amount > count && Unit(seed, cells.Column + column, cells.Row + row, 7) < amount - count ? 1 : 0;
                    if (count > 0)
                    {
                        counts[row, column] = Math.Min(count, most);
                        planted++;
                    }
                }
            }

            return new DetailGrid(counts, planted, reached);
        }

        /// <summary>A number from 0 up to, but not including, 1 that depends only on its arguments.</summary>
        public static double Unit(int seed, long column, long row, int salt)
        {
            return (Hash(seed, column, row, salt) >> 11) * (1.0 / (1UL << 53));
        }

        // One place for each hectare divided by the density, in a square.
        private static double Side(double density)
        {
            return Math.Sqrt(Hectare / density);
        }

        private static (int First, int Count) Span(double from, double to, double side)
        {
            var first = Math.Floor(from / side);
            var end = Math.Ceiling(to / side);
            return ((int)first, (int)Math.Min(Math.Max(end - first, 1), int.MaxValue / 2));
        }

        private static ulong Hash(int seed, long column, long row, int salt)
        {
            unchecked
            {
                var h = (ulong)(uint)seed * 0x9E3779B97F4A7C15UL;
                h = Mix(h ^ ((ulong)column * 0xBF58476D1CE4E5B9UL));
                h = Mix(h ^ ((ulong)row * 0x94D049BB133111EBUL));
                return Mix(h ^ ((ulong)(uint)salt * 0xD6E8FEB86659FD93UL));
            }
        }

        private static ulong Mix(ulong z)
        {
            unchecked
            {
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                return z ^ (z >> 31);
            }
        }

        /// <summary>Places in squares as wide as the distance, so that only the squares around a place can hold one that is too near.</summary>
        private sealed class DistanceGrid
        {
            private readonly double _distance;
            private readonly Dictionary<long, List<(double X, double Z)>> _squares = new Dictionary<long, List<(double X, double Z)>>();

            public DistanceGrid(double distance)
            {
                _distance = distance;
            }

            public void Add(double x, double z)
            {
                var key = Key(Cell(x), Cell(z));
                if (!_squares.TryGetValue(key, out var list))
                {
                    list = new List<(double X, double Z)>();
                    _squares[key] = list;
                }

                list.Add((x, z));
            }

            public bool IsNear(double x, double z)
            {
                long cx = Cell(x), cz = Cell(z);
                var limit = _distance * _distance;
                for (var dx = -1; dx <= 1; dx++)
                {
                    for (var dz = -1; dz <= 1; dz++)
                    {
                        if (!_squares.TryGetValue(Key(cx + dx, cz + dz), out var list))
                        {
                            continue;
                        }

                        foreach (var (px, pz) in list)
                        {
                            var ax = px - x;
                            var az = pz - z;
                            if (ax * ax + az * az < limit)
                            {
                                return true;
                            }
                        }
                    }
                }

                return false;
            }

            private long Cell(double value)
            {
                return (long)Math.Floor(value / _distance);
            }

            private static long Key(long x, long z)
            {
                return unchecked((x << 32) ^ (z & 0xFFFFFFFFL));
            }
        }
    }

    /// <summary>How much the rules of planting take a place of the terrain, from 0 to 1. Pure functions over what was copied from the terrain.</summary>
    internal sealed class ScatterField
    {
        private readonly SplatSurface _surface;
        private readonly TerrainScatterRules _rules;
        private readonly int _noiseSeed;
        private readonly LayerShareMap? _layers;
        private readonly List<TerrainRegion> _excluded;

        public ScatterField(SplatSurface surface, TerrainScatterRules? rules, int seed, LayerShareMap? layers)
        {
            _surface = surface;
            _rules = rules ?? new TerrainScatterRules();
            _noiseSeed = unchecked(seed * 31 + 7);
            _layers = layers;
            _excluded = _rules.Exclude ?? new List<TerrainRegion>();
        }

        public bool IsExcluded(double x, double z)
        {
            foreach (var region in _excluded)
            {
                if (x >= region.X && x <= (double)region.X + region.Width && z >= region.Z && z <= (double)region.Z + region.Length)
                {
                    return true;
                }
            }

            return false;
        }

        public float Weight(double x, double z)
        {
            var height = _rules.Height != null ? _surface.Height(x, z) : 0;
            var slope = _rules.Slope != null ? _surface.Slope(x, z) : 0;
            var noise = _rules.Noise == null ? 0 : HeightmapOperations.Fractal((float)x, (float)z, _rules.Noise.Scale, _rules.Noise.Octaves ?? 2, _noiseSeed);
            var weight = SplatRules.Weight(_rules.Height, _rules.Slope, _rules.Noise, null, height, slope, noise);
            return weight > 0 && _layers != null ? weight * _layers.At(x, z) : weight;
        }
    }

    /// <summary>The share of some texture layers on the ground, for the rules that name layers.</summary>
    internal sealed class LayerShareMap
    {
        private readonly float[,] _share;
        private readonly SampleRect _window;
        private readonly int _resolution;
        private readonly Vector3 _position;
        private readonly Vector3 _size;

        /// <param name="share">The sum of the weights of the layers, <c>[row, column]</c>, for the cells of <paramref name="window"/>.</param>
        public LayerShareMap(float[,] share, SampleRect window, int resolution, Vector3 position, Vector3 size)
        {
            _share = share;
            _window = window;
            _resolution = resolution;
            _position = position;
            _size = size;
        }

        public float[,] Share => _share;

        public float At(double x, double z)
        {
            var column = Math.Min(Math.Max((int)Math.Floor((x - _position.x) / _size.x * _resolution), _window.Column), _window.Column + _window.Columns - 1);
            var row = Math.Min(Math.Max((int)Math.Floor((z - _position.z) / _size.z * _resolution), _window.Row), _window.Row + _window.Rows - 1);
            return _share[row - _window.Row, column - _window.Column];
        }
    }
}
