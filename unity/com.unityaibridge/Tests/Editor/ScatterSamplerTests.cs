using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEngine;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>The places of plants as pure functions: no terrain, no Unity objects.</summary>
    public class ScatterSamplerTests
    {
        private static readonly ScatterArea Square = new ScatterArea(0, 0, 200, 200);
        private static readonly IReadOnlyList<(double X, double Z)> NoOthers = new List<(double X, double Z)>();

        private static ScatterOutcome Run(
            ScatterArea area, double density, double minDistance = 0, int seed = 1, Func<double, double, bool> excluded = null, Func<double, double, float> weight = null,
            IReadOnlyList<(double X, double Z)> existing = null)
        {
            return ScatterSampler.Sample(area, density, minDistance, seed, excluded ?? ((x, z) => false), weight ?? ((x, z) => 1f), existing ?? NoOthers, CancellationToken.None);
        }

        private static double Closest(IReadOnlyList<ScatterPoint> points)
        {
            var closest = double.MaxValue;
            for (var i = 0; i < points.Count; i++)
            {
                for (var j = i + 1; j < points.Count; j++)
                {
                    closest = Math.Min(closest, Math.Sqrt(Math.Pow(points[i].X - points[j].X, 2) + Math.Pow(points[i].Z - points[j].Z, 2)));
                }
            }

            return closest;
        }

        [Test]
        public void The_same_seed_gives_the_same_points_and_another_seed_other_ones()
        {
            var first = Run(Square, 100, 2, 7).Points;
            var again = Run(Square, 100, 2, 7).Points;
            var other = Run(Square, 100, 2, 8).Points;

            Assert.That(first.Count, Is.GreaterThan(300));
            Assert.That(again.Select(p => (p.X, p.Z, p.Pick, p.Size, p.Turn)), Is.EqualTo(first.Select(p => (p.X, p.Z, p.Pick, p.Size, p.Turn))));
            Assert.That(other.Select(p => (p.X, p.Z)), Is.Not.EqualTo(first.Select(p => (p.X, p.Z))));
        }

        [Test]
        public void The_density_is_how_many_places_are_tried_to_the_hectare()
        {
            var outcome = Run(Square, 250);

            // 4 hectares. A place at the edge that falls outside is not tried.
            Assert.That(outcome.Candidates, Is.InRange(900, 1100));
            Assert.That(outcome.Points.Count, Is.EqualTo(outcome.Candidates), "Nothing took a place away.");
            Assert.That(outcome.ByRules + outcome.ByDistance + outcome.ByExclusion, Is.EqualTo(0));
            Assert.That(outcome.Points.All(p => p.X >= 0 && p.X < 200 && p.Z >= 0 && p.Z < 200), Is.True);
            Assert.That(outcome.Points.All(p => p.Pick >= 0 && p.Pick < 1 && p.Size >= 0 && p.Size < 1 && p.Turn >= 0 && p.Turn < 1), Is.True);
        }

        [Test]
        public void The_places_are_spread_evenly_not_in_clumps()
        {
            var points = Run(Square, 250).Points;

            // One in each square of the net, 6.3 m wide: every quarter of the area has about a quarter of the points.
            var quarters = new[] { 0, 0, 0, 0 };
            foreach (var p in points)
            {
                quarters[(p.X < 100 ? 0 : 1) + (p.Z < 100 ? 0 : 2)]++;
            }

            Assert.That(quarters, Is.All.InRange(points.Count / 4 - 40, points.Count / 4 + 40));
        }

        [Test]
        public void The_minimum_distance_holds_between_the_points()
        {
            var outcome = Run(Square, 150, 4);

            Assert.That(outcome.Points.Count, Is.GreaterThan(200));
            Assert.That(Closest(outcome.Points), Is.GreaterThanOrEqualTo(4));
            Assert.That(outcome.ByDistance, Is.GreaterThan(0), "The density asks for more than the distance allows.");
            Assert.That(outcome.Points.Count + outcome.ByDistance, Is.EqualTo(outcome.Candidates));
        }

        [Test]
        public void Without_a_distance_the_points_may_stand_close_and_with_one_they_may_not()
        {
            var area = new ScatterArea(0, 0, 20, 20);

            Assert.That(Closest(Run(area, 10000).Points), Is.LessThan(0.5), "Control: the places do come close.");
            Assert.That(Closest(Run(area, 10000, 0.8).Points), Is.GreaterThanOrEqualTo(0.8));
        }

        [Test]
        public void The_distance_holds_also_against_the_points_that_are_there_already_even_just_outside_of_the_area()
        {
            var existing = new List<(double X, double Z)>();
            for (var x = -10; x <= 210; x += 5)
            {
                existing.Add((x, 100));
                existing.Add((x, 40.5));
            }

            var outcome = Run(Square, 200, 3, 3, existing: existing);

            Assert.That(outcome.Points.Count, Is.GreaterThan(300));
            foreach (var p in outcome.Points)
            {
                Assert.That(existing.Min(e => Math.Sqrt(Math.Pow(e.X - p.X, 2) + Math.Pow(e.Z - p.Z, 2))), Is.GreaterThanOrEqualTo(3), $"At {p.X}, {p.Z}.");
            }

            // Old ones every 5 m: nothing fits into the 2 m strip on their line, as the nearest is at most 2.5 m along it.
            Assert.That(outcome.Points.Count(p => Math.Abs(p.Z - 100) < 1), Is.EqualTo(0), "Nothing stands on the line of the old ones.");
            Assert.That(Run(Square, 200, 3, 3).Points.Count(p => Math.Abs(p.Z - 100) < 1), Is.GreaterThan(2), "Control: without them it does.");
            Assert.That(Run(Square, 200, 0, 3, existing: existing).Points.Count(p => Math.Abs(p.Z - 100) < 1), Is.GreaterThan(2), "Without a distance they are not looked at.");
        }

        [Test]
        public void The_rules_take_places_away_by_chance_and_by_the_weight()
        {
            var half = Run(Square, 250, weight: (x, z) => x < 100 ? 0f : 1f);
            var thin = Run(Square, 250, weight: (x, z) => 0.5f);
            var all = Run(Square, 250);

            Assert.That(half.Points.Any(p => p.X < 100), Is.False);
            Assert.That(half.Points.Count, Is.InRange(all.Points.Count * 0.4, all.Points.Count * 0.6));
            Assert.That(half.ByRules, Is.EqualTo(half.Candidates - half.Points.Count));
            Assert.That(thin.Points.Count, Is.InRange(all.Points.Count * 0.4, all.Points.Count * 0.6));
        }

        [Test]
        public void Excluded_places_get_no_point_and_are_counted()
        {
            var outcome = Run(Square, 250, excluded: (x, z) => x >= 50 && x <= 150 && z >= 50 && z <= 150);

            Assert.That(outcome.Points.Any(p => p.X >= 50 && p.X <= 150 && p.Z >= 50 && p.Z <= 150), Is.False);
            Assert.That(outcome.ByExclusion, Is.InRange(200, 300));
            Assert.That(Run(Square, 250).Points.Any(p => p.X >= 50 && p.X <= 150 && p.Z >= 50 && p.Z <= 150), Is.True, "Control.");
        }

        [Test]
        public void A_point_does_not_depend_on_the_area_it_was_asked_in()
        {
            var inner = new ScatterArea(37.5, 62.25, 111, 140);

            var whole = Run(Square, 300, seed: 5).Points.Where(p => inner.Contains(p.X, p.Z)).Select(p => (p.X, p.Z)).OrderBy(p => p).ToList();
            var part = Run(inner, 300, seed: 5).Points.Select(p => (p.X, p.Z)).OrderBy(p => p).ToList();

            Assert.That(part.Count, Is.GreaterThan(50));
            Assert.That(part, Is.EqualTo(whole), "Planting in parts gives the forest of planting at once.");
        }

        [Test]
        public void The_number_of_places_is_known_before_any_is_calculated()
        {
            Assert.That(ScatterSampler.CandidateCount(Square, 250), Is.EqualTo(32 * 32));
            Assert.That(ScatterSampler.CandidateCount(new ScatterArea(0, 0, 1000, 1000), 500), Is.EqualTo(224 * 224));
            Assert.That(ScatterSampler.CandidateCount(Square, 20000), Is.GreaterThan(ScatterSampler.MaxCandidates));
            Assert.That(ScatterSampler.CandidateCount(Square, 10000), Is.LessThanOrEqualTo(ScatterSampler.MaxCandidates));
            Assert.That(() => Run(Square, 20000), Throws.TypeOf<ArgumentOutOfRangeException>(), "The sampler does not do what the tool refuses.");
        }

        [Test]
        public void A_cancelled_calculation_throws_and_gives_nothing()
        {
            var token = new CancellationTokenSource();
            token.Cancel();

            Assert.That(() => ScatterSampler.Sample(Square, 100, 0, 1, (x, z) => false, (x, z) => 1f, NoOthers, token.Token), Throws.InstanceOf<OperationCanceledException>());
        }

        [Test]
        public void An_area_is_the_region_cut_to_the_terrain()
        {
            var size = new Vector3(200, 100, 200);

            var whole = ScatterArea.Of(null, new Vector3(10, 0, 20), size);
            var cut = ScatterArea.Of(new TerrainRegion { X = -50, Z = 100, Width = 100, Length = 500 }, new Vector3(10, 0, 20), size);

            Assert.That((whole.MinX, whole.MinZ, whole.MaxX, whole.MaxZ), Is.EqualTo((10.0, 20.0, 210.0, 220.0)));
            Assert.That((cut.MinX, cut.MinZ, cut.MaxX, cut.MaxZ), Is.EqualTo((10.0, 100.0, 50.0, 220.0)));
            var outside = Assert.Throws<ToolException>(() => ScatterArea.Of(new TerrainRegion { X = 500, Z = 0, Width = 10, Length = 10 }, Vector3.zero, size));
            Assert.That(outside.Message, Does.Contain("not over the terrain"));
            Assert.That(outside.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.Throws<ToolException>(() => ScatterArea.Of(new TerrainRegion { X = 0, Z = 0, Width = -1, Length = 10 }, Vector3.zero, size));
        }

        [Test]
        public void The_samples_of_an_area_hold_the_points_and_the_slope_around_them()
        {
            var size = new Vector3(200, 100, 200);
            var area = new ScatterArea(51, 51, 53, 53);

            var samples = area.Samples(Vector3.zero, size, 101);
            var cells = area.Cells(Vector3.zero, size, 100);

            // A sample every 2 m: the area lies between the samples 25 and 27; two more on each side.
            Assert.That((samples.Column, samples.Columns), Is.EqualTo((23, 7)));
            Assert.That((cells.Column, cells.Columns), Is.EqualTo((25, 2)));
            var whole = new ScatterArea(0, 0, 200, 200).Samples(Vector3.zero, size, 101);
            Assert.That((whole.Column, whole.Columns, whole.Row, whole.Rows), Is.EqualTo((0, 101, 0, 101)));
        }

        // ----- grass -----

        private static ScatterField Flat(TerrainScatterRules rules, int seed = 1)
        {
            var heights = new float[129, 129];
            for (var row = 0; row < 129; row++)
            {
                for (var column = 0; column < 129; column++)
                {
                    heights[row, column] = 0.5f;
                }
            }

            return new ScatterField(new SplatSurface(heights, new SampleRect(0, 0, 129, 129), 129, Vector3.zero, new Vector3(200, 100, 200)), rules, seed, null);
        }

        [Test]
        public void Grass_counts_follow_the_weight_the_density_and_the_exclusions()
        {
            var rules = new TerrainScatterRules { Exclude = new List<TerrainRegion> { new TerrainRegion { X = 0, Z = 0, Width = 100, Length = 200 } } };
            var cells = new SampleRect(0, 0, 100, 100);

            var grid = ScatterSampler.DetailCounts(Flat(rules), cells, 100, Vector3.zero, new Vector3(200, 100, 200), 0.5f, 16, 1, CancellationToken.None);

            Assert.That(grid.Counts[10, 80], Is.EqualTo(8));
            Assert.That(grid.Counts[10, 20], Is.EqualTo(0), "Excluded.");
            Assert.That(grid.Planted, Is.EqualTo(50 * 100));
            var full = ScatterSampler.DetailCounts(Flat(null), cells, 100, Vector3.zero, new Vector3(200, 100, 200), 1f, 16, 1, CancellationToken.None);
            Assert.That(full.Counts.Cast<int>().Max(), Is.EqualTo(16));
        }

        [Test]
        public void Thin_grass_stands_in_some_cells_that_the_seed_chooses_whatever_the_region_is()
        {
            var size = new Vector3(200, 100, 200);
            int[,] Grow(SampleRect cells, int seed) => ScatterSampler.DetailCounts(Flat(null), cells, 100, Vector3.zero, size, 0.001f, 16, seed, CancellationToken.None).Counts;

            var all = Grow(new SampleRect(0, 0, 100, 100), 1);

            Assert.That(all.Cast<int>().Sum(), Is.InRange(100, 220), "0.016 of 10000 cells.");
            Assert.That(Grow(new SampleRect(0, 0, 100, 100), 1), Is.EqualTo(all));
            Assert.That(Grow(new SampleRect(0, 0, 100, 100), 2), Is.Not.EqualTo(all));
            var part = Grow(new SampleRect(40, 20, 50, 30), 1);
            Assert.That(Enumerable.Range(0, 1500).All(i => part[i / 50, i % 50] == all[20 + i / 50, 40 + i % 50]), Is.True);
        }

        [Test]
        public void Grass_by_height_is_where_the_ground_is_in_the_band()
        {
            var inside = new TerrainScatterRules { Height = new TerrainRange { Min = 40, Max = 60, Falloff = 0 } };
            var outside = new TerrainScatterRules { Height = new TerrainRange { Min = 60, Falloff = 0 } };
            var cells = new SampleRect(0, 0, 50, 50);

            // The flat ground is at 50 m.
            Assert.That(ScatterSampler.DetailCounts(Flat(inside), cells, 50, Vector3.zero, new Vector3(200, 100, 200), 1f, 16, 1, CancellationToken.None).Planted, Is.EqualTo(2500));
            Assert.That(ScatterSampler.DetailCounts(Flat(outside), cells, 50, Vector3.zero, new Vector3(200, 100, 200), 1f, 16, 1, CancellationToken.None).Planted, Is.EqualTo(0));
        }

        [Test]
        public void The_rules_are_checked_against_the_layers_of_the_terrain()
        {
            Assert.That(new TerrainScatterRules().Problem(0), Is.Null);
            Assert.That(new TerrainScatterRules { Layers = new List<int> { 2 } }.Problem(2), Does.Contain("'rules.layers' must be from 0 to 1"));
            Assert.That(new TerrainScatterRules { Layers = new List<int> { 0 } }.Problem(0), Does.Contain("has no texture layers"));
            Assert.That(new TerrainScatterRules { Layers = new List<int> { 1 } }.Problem(2), Is.Null);
            Assert.That(new TerrainScatterRules { Slope = new TerrainRange { Min = 9, Max = 1 } }.Problem(1), Does.Contain("'rules.slope.min'"));
            Assert.That(new TerrainScatterRules { Noise = new TerrainNoise { Scale = 0 } }.Problem(1), Does.Contain("'rules.noise.scale'"));
            Assert.That(new TerrainScatterRules { Exclude = new List<TerrainRegion> { new TerrainRegion { X = 0, Z = 0, Width = 0, Length = 4 } } }.Problem(1), Does.Contain("'rules.exclude[0].width'"));
            Assert.That(new TerrainScatterRules { Exclude = Enumerable.Range(0, 101).Select(i => new TerrainRegion { X = i, Z = 0, Width = 1, Length = 1 }).ToList() }.Problem(1), Does.Contain("up to 100"));
        }
    }
}
