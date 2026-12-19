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
    /// <summary>The shapes themselves, on plain arrays: 101 x 101 samples, 10 m apart, so the ground goes from 0 to 1000 m.</summary>
    public class HeightmapOperationsTests
    {
        private const int Size = 101;
        private const float Step = 10;
        private const float Ground = 100;

        // ----- each operation -----

        [Test]
        public void Noise_goes_up_and_down_within_its_amplitude()
        {
            var grid = Flat();

            var changed = Apply(grid, 7, Noise(200, 20));

            var heights = All(grid);
            Assert.That(changed, Is.GreaterThan(Size * Size * 0.9));
            Assert.That(heights.Min(), Is.InRange(Ground - 20, Ground - 5));
            Assert.That(heights.Max(), Is.InRange(Ground + 5, Ground + 20));
            Assert.That(heights.Average(), Is.EqualTo(Ground).Within(5));
            Assert.That(LargestStep(grid), Is.LessThan(5), "It is a relief, not a mess: neighbours are alike.");
        }

        [Test]
        public void Noise_with_more_octaves_is_rougher_and_with_a_smaller_scale_steeper()
        {
            float Steepest(float scale, int octaves)
            {
                var grid = Flat();
                Apply(grid, 7, new TerrainOperation { Kind = TerrainOperationKind.Noise, Scale = scale, Amplitude = 20, Octaves = octaves });
                return LargestStep(grid);
            }

            Assert.That(Steepest(300, 5), Is.GreaterThan(Steepest(300, 1) * 1.2f));
            Assert.That(Steepest(100, 1), Is.GreaterThan(Steepest(300, 1) * 1.5f));
        }

        [TestCase(0f)]
        [TestCase(1f)]
        public void Mountain_has_its_height_at_the_peak_and_ends_at_its_radius(float roughness)
        {
            var grid = Flat();

            Apply(grid, 3, new TerrainOperation { Kind = TerrainOperationKind.Mountain, Center = At(500, 400), Radius = 300, Height = 250, Roughness = roughness });

            Assert.That(Height(grid, 500, 400), Is.EqualTo(Ground + 250).Within(0.01f));
            Assert.That(All(grid).Max(), Is.EqualTo(Ground + 250).Within(0.01f), "Nothing is higher than the peak.");
            Assert.That(All(grid).Min(), Is.EqualTo(Ground), "Nothing is lower than the ground.");
            Assert.That(Height(grid, 600, 400), Is.InRange(Ground + 40, Ground + 240));
            ForEach(grid, (x, z, h) =>
            {
                if (Vector2.Distance(new Vector2(x, z), new Vector2(500, 400)) >= 300)
                {
                    Assert.That(h, Is.EqualTo(Ground), $"{x}, {z} is outside.");
                }
            });
            Assert.That(LargestStep(grid), Is.LessThan(50), "No cliffs.");
        }

        [Test]
        public void Smooth_mountain_is_the_same_on_all_sides_and_a_rough_one_is_not()
        {
            float Difference(float roughness)
            {
                var grid = Flat();
                Apply(grid, 3, new TerrainOperation { Kind = TerrainOperationKind.Mountain, Center = At(500, 500), Radius = 300, Height = 250, Roughness = roughness });
                var ring = new[] { Height(grid, 650, 500), Height(grid, 350, 500), Height(grid, 500, 650), Height(grid, 500, 350) };
                return ring.Max() - ring.Min();
            }

            Assert.That(Difference(0), Is.EqualTo(0).Within(0.01f));
            Assert.That(Difference(1), Is.GreaterThan(5));
        }

        [Test]
        public void Valley_follows_its_line_with_one_depth_also_at_the_bend()
        {
            var grid = Flat();

            Apply(grid, 0, new TerrainOperation
            {
                Kind = TerrainOperationKind.Valley, Points = new List<TerrainPoint> { At(200, 200), At(200, 600), At(800, 600) }, Width = 120, Depth = 50
            });

            foreach (var (x, z) in new[] { (200, 200), (200, 400), (200, 600), (500, 600), (800, 600) })
            {
                Assert.That(Height(grid, x, z), Is.EqualTo(Ground - 50).Within(0.01f), $"{x}, {z}");
            }

            Assert.That(All(grid).Min(), Is.EqualTo(Ground - 50).Within(0.01f), "Where two parts of the line meet, it is not deeper.");
            Assert.That(Height(grid, 250, 400), Is.InRange(Ground - 49, Ground - 1), "The side is a slope.");
            Assert.That(Height(grid, 260, 400), Is.EqualTo(Ground), "The edge.");
            Assert.That(Height(grid, 500, 300), Is.EqualTo(Ground));
        }

        [Test]
        public void Valley_with_one_point_is_a_round_hollow()
        {
            var grid = Flat();

            Apply(grid, 0, new TerrainOperation { Kind = TerrainOperationKind.Valley, Points = new List<TerrainPoint> { At(500, 500) }, Width = 200, Depth = 30 });

            Assert.That(Height(grid, 500, 500), Is.EqualTo(Ground - 30).Within(0.01f));
            Assert.That(Height(grid, 550, 500), Is.EqualTo(Height(grid, 500, 450)).Within(0.01f));
            Assert.That(Height(grid, 600, 500), Is.EqualTo(Ground));
        }

        [Test]
        public void Plateau_is_flat_at_its_height_and_slopes_down_around_it()
        {
            var grid = Flat();
            Apply(grid, 1, Noise(200, 20));
            var before = (float[,])grid.Heights.Clone();

            Apply(grid, 0, new TerrainOperation { Kind = TerrainOperationKind.Plateau, Center = At(500, 500), Radius = 200, Height = 180, Falloff = 100 });

            ForEach(grid, (x, z, h) =>
            {
                var distance = Vector2.Distance(new Vector2(x, z), new Vector2(500, 500));
                var old = before[(int)(z / Step), (int)(x / Step)];
                if (distance <= 200)
                {
                    Assert.That(h, Is.EqualTo(180f), $"{x}, {z} is on top.");
                }
                else if (distance >= 300)
                {
                    Assert.That(h, Is.EqualTo(old), $"{x}, {z} is outside.");
                }
                else
                {
                    Assert.That(h, Is.InRange(old - 0.01f, 180.01f), $"{x}, {z} is on the slope.");
                }
            });
            Assert.That(Height(grid, 750, 500), Is.EqualTo((180 + before[50, 75]) / 2).Within(0.1f), "The middle of the slope.");
        }

        [Test]
        public void Flat_place_has_the_given_height_or_the_average_of_what_was_there()
        {
            var given = Flat();
            Apply(given, 0, Flatten(130, 0));
            Assert.That(Height(given, 400, 400), Is.EqualTo(130f));
            Assert.That(Height(given, 600, 500), Is.EqualTo(130f), "The far corner belongs to it.");
            Assert.That(Height(given, 390, 400), Is.EqualTo(Ground), "Without a falloff the edge is a cliff.");

            var slope = Flat();
            ForEachIndex((row, column) => slope.Heights[row, column] = column * Step);
            Apply(slope, 0, Flatten(null, 50));
            Assert.That(Height(slope, 400, 400), Is.EqualTo(500f).Within(0.01f), "The middle of a slope from 400 to 600.");
            Assert.That(Height(slope, 600, 500), Is.EqualTo(500f).Within(0.01f));
            Assert.That(Height(slope, 375, 450), Is.InRange(376f, 499f));
            Assert.That(Height(slope, 350, 450), Is.EqualTo(350f));
        }

        [Test]
        public void Smoothing_takes_the_edges_off_and_keeps_the_amount_of_ground()
        {
            float StepAfter(float strength, int iterations, out float average)
            {
                var grid = Flat();
                Apply(grid, 0, Flatten(130, 0));
                var changed = Apply(grid, 0, new TerrainOperation { Kind = TerrainOperationKind.Smooth, Strength = strength, Iterations = iterations });
                Assert.That(changed, Is.GreaterThan(0).And.LessThan(Size * Size));
                average = All(grid).Average();
                return LargestStep(grid);
            }

            var once = StepAfter(0.5f, 1, out _);
            var often = StepAfter(0.5f, 10, out var mean);
            var strong = StepAfter(1, 10, out _);

            Assert.That(once, Is.LessThan(30));
            Assert.That(often, Is.LessThan(once));
            Assert.That(strong, Is.LessThan(often));
            Assert.That(mean, Is.EqualTo(Ground + 30f * 21 * 11 / (Size * Size)).Within(0.01f));
        }

        [Test]
        public void Terraces_leave_few_heights_between_the_lowest_and_the_highest()
        {
            var grid = Flat();
            ForEachIndex((row, column) => grid.Heights[row, column] = column);

            Apply(grid, 0, new TerrainOperation { Kind = TerrainOperationKind.Terrace, Steps = 4 });

            Assert.That((All(grid).Min(), All(grid).Max()), Is.EqualTo((0f, 100f)));
            foreach (var level in new[] { 0f, 25f, 50f, 75f })
            {
                Assert.That(Enumerable.Range(0, Size).Count(c => Math.Abs(grid.Heights[0, c] - level) < 0.001f), Is.GreaterThanOrEqualTo(17), $"The step at {level}.");
            }

            Assert.That(Enumerable.Range(1, Size - 1).All(c => grid.Heights[0, c] >= grid.Heights[0, c - 1]), Is.True, "It never goes down on the way up.");
        }

        [Test]
        public void Flat_ground_has_no_terraces_and_a_shape_outside_changes_nothing()
        {
            var grid = Flat();

            Assert.That(Apply(grid, 0, new TerrainOperation { Kind = TerrainOperationKind.Terrace, Steps = 4 }), Is.Zero);
            Assert.That(Apply(grid, 0, new TerrainOperation { Kind = TerrainOperationKind.Mountain, Center = At(5000, 0), Radius = 100, Height = 10 }), Is.Zero);
            Assert.That(Apply(grid, 0, new TerrainOperation { Kind = TerrainOperationKind.Flatten, Rect = new TerrainRegion { X = -500, Z = 0, Width = 100, Length = 10 }, Falloff = 0 }), Is.Zero);
            Assert.That(All(grid), Is.All.EqualTo(Ground));
        }

        // ----- the whole -----

        [Test]
        public void Operations_work_on_the_result_of_those_before_them()
        {
            var last = Flat();
            Apply(last, 0, Mountain(), Flatten(130, 20));
            var first = Flat();
            Apply(first, 0, Flatten(130, 20), Mountain());

            Assert.That(Height(last, 500, 450), Is.EqualTo(130f), "The place is cut into the mountain.");
            Assert.That(Height(first, 500, 450), Is.GreaterThan(200f), "The mountain buries the place.");
        }

        [Test]
        public void The_same_seed_gives_the_same_heights_and_another_one_others()
        {
            float[] Make(int seed)
            {
                var grid = Flat();
                Apply(grid, seed, Noise(150, 30), Mountain(), new TerrainOperation { Kind = TerrainOperationKind.Smooth });
                return All(grid);
            }

            var first = Make(42);

            Assert.That(Make(42), Is.EqualTo(first));
            Assert.That(Make(43).SequenceEqual(first), Is.False);
            Assert.That(Make(-42).SequenceEqual(first), Is.False);
        }

        [Test]
        public void Two_equal_noises_in_one_list_are_not_the_same_hills()
        {
            var once = Flat();
            Apply(once, 5, Noise(200, 20));
            var twice = Flat();
            Apply(twice, 5, Noise(200, 20), Noise(200, 20));

            var doubled = All(once).Zip(All(twice), (a, b) => Math.Abs(2 * (a - Ground) - (b - Ground))).Max();
            Assert.That(doubled, Is.GreaterThan(5));
        }

        [Test]
        public void A_part_of_the_map_gets_the_same_heights_as_in_the_whole()
        {
            var operations = new[] { Noise(150, 30), Mountain(), Flatten(130, 40), new TerrainOperation { Kind = TerrainOperationKind.Valley, Points = new List<TerrainPoint> { At(0, 0), At(900, 700) }, Width = 90, Depth = 20 } };
            var whole = Flat();
            Apply(whole, 11, operations);
            var part = new HeightGrid(new float[31, 41]) { Column0 = 30, Row0 = 25, StepX = Step, StepZ = Step, FirstColumn = 1, EndColumn = 40, FirstRow = 2, EndRow = 30 };
            for (var row = 0; row < 31; row++)
            {
                for (var column = 0; column < 41; column++)
                {
                    part.Heights[row, column] = Ground;
                }
            }

            Apply(part, 11, operations);

            for (var row = 0; row < 31; row++)
            {
                for (var column = 0; column < 41; column++)
                {
                    var inside = row >= 2 && row < 30 && column >= 1 && column < 40;
                    Assert.That(part.Heights[row, column], Is.EqualTo(inside ? whole.Heights[25 + row, 30 + column] : Ground), $"row {row}, column {column}");
                }
            }
        }

        [Test]
        public void Smoothing_a_part_looks_at_the_ground_around_it_and_leaves_it()
        {
            var grid = Flat();
            ForEachIndex((row, column) => grid.Heights[row, column] = column < 50 ? 0 : 100);
            grid.FirstColumn = 50;
            grid.EndColumn = 60;

            Apply(grid, 0, new TerrainOperation { Kind = TerrainOperationKind.Smooth, Strength = 1, Iterations = 3 });

            Assert.That(grid.Heights[10, 49], Is.EqualTo(0f));
            Assert.That(grid.Heights[10, 50], Is.InRange(30f, 80f));
            Assert.That(grid.Heights[10, 60], Is.EqualTo(100f));
        }

        [Test]
        public void Clamping_counts_what_it_cuts_off()
        {
            var grid = Flat();
            grid.Heights[0, 0] = -5;
            grid.Heights[0, 1] = -0.5f;
            grid.Heights[0, 2] = 700;
            grid.Heights[0, 3] = 600;

            Assert.That(HeightmapOperations.Clamp(grid, 0, 600), Is.EqualTo((2, 1)));
            Assert.That(new[] { grid.Heights[0, 0], grid.Heights[0, 1], grid.Heights[0, 2], grid.Heights[0, 3], grid.Heights[0, 4] }, Is.EqualTo(new[] { 0f, 0f, 600f, 600f, Ground }));
        }

        [Test]
        public void Cancelled_calculation_stops()
        {
            using (var source = new CancellationTokenSource())
            {
                source.Cancel();

                Assert.That(() => HeightmapOperations.Apply(Flat(), new[] { Noise(200, 20) }, 1, source.Token), Throws.InstanceOf<OperationCanceledException>());
            }
        }

        // ----- what is refused -----

        private static IEnumerable<TestCaseData> Wrong()
        {
            TestCaseData Case(string name, string expected, TerrainOperation operation) => new TestCaseData(operation, expected).SetName("Wrong_operation_is_refused: " + name);
            yield return Case("noise without scale", "Operation 1 (noise): 'scale' is missing", new TerrainOperation { Amplitude = 1 });
            yield return Case("noise without amplitude", "'amplitude' is missing", new TerrainOperation { Scale = 10 });
            yield return Case("noise NaN", "'amplitude' must be above 0", new TerrainOperation { Scale = 10, Amplitude = float.NaN });
            yield return Case("noise octaves", "'octaves' must be from 1 to 8, got 9", new TerrainOperation { Scale = 10, Amplitude = 1, Octaves = 9 });
            yield return Case("member of another kind", "it has no 'radius', 'height'. It takes scale, octaves, amplitude", new TerrainOperation { Scale = 10, Amplitude = 1, Radius = 3, Height = 2 });
            yield return Case("mountain center", "(mountain): 'center' is missing", new TerrainOperation { Kind = TerrainOperationKind.Mountain, Radius = 3, Height = 2 });
            yield return Case("mountain height", "'height' must be above 0", new TerrainOperation { Kind = TerrainOperationKind.Mountain, Center = At(0, 0), Radius = 3, Height = -2 });
            yield return Case("mountain roughness", "'roughness' must be from 0 to 1, got 1.5", new TerrainOperation { Kind = TerrainOperationKind.Mountain, Center = At(0, 0), Radius = 3, Height = 2, Roughness = 1.5f });
            yield return Case("valley points", "'points' is missing", new TerrainOperation { Kind = TerrainOperationKind.Valley, Width = 3, Depth = 2 });
            yield return Case("valley null point", "'points[1]' is missing", new TerrainOperation { Kind = TerrainOperationKind.Valley, Points = new List<TerrainPoint> { At(0, 0), null }, Width = 3, Depth = 2 });
            yield return Case("valley infinite point", "'points[0].z' must be from", new TerrainOperation { Kind = TerrainOperationKind.Valley, Points = new List<TerrainPoint> { At(0, float.PositiveInfinity) }, Width = 3, Depth = 2 });
            yield return Case("valley many points", "'points' has 101 points", new TerrainOperation { Kind = TerrainOperationKind.Valley, Points = Enumerable.Repeat(At(0, 0), 101).ToList(), Width = 3, Depth = 2 });
            yield return Case("plateau height", "(plateau): 'height' is missing", new TerrainOperation { Kind = TerrainOperationKind.Plateau, Center = At(0, 0), Radius = 3 });
            yield return Case("plateau falloff", "'falloff' must be from 0", new TerrainOperation { Kind = TerrainOperationKind.Plateau, Center = At(0, 0), Radius = 3, Height = 1, Falloff = -1 });
            yield return Case("flatten rect", "'rect' is missing", new TerrainOperation { Kind = TerrainOperationKind.Flatten });
            yield return Case("flatten empty rect", "'rect.width' and 'rect.length' must be above 0", new TerrainOperation { Kind = TerrainOperationKind.Flatten, Rect = new TerrainRegion { Width = 0, Length = 5 } });
            yield return Case("smooth strength", "'strength' must be above 0", new TerrainOperation { Kind = TerrainOperationKind.Smooth, Strength = 0 });
            yield return Case("smooth iterations", "'iterations' must be from 1 to 50", new TerrainOperation { Kind = TerrainOperationKind.Smooth, Iterations = 51 });
            yield return Case("terrace steps", "'steps' is missing", new TerrainOperation { Kind = TerrainOperationKind.Terrace });
            yield return Case("terrace one step", "'steps' must be from 2 to 100", new TerrainOperation { Kind = TerrainOperationKind.Terrace, Steps = 1 });
        }

        [TestCaseSource(nameof(Wrong))]
        public void Wrong_operation_is_refused(TerrainOperation operation, string expected)
        {
            var error = Assert.Throws<ToolException>(() => TerrainOperations.Check(new[] { operation }));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(error.Message, Does.Contain(expected));
        }

        [Test]
        public void Number_of_operations_is_limited()
        {
            Assert.That(() => TerrainOperations.Check(new List<TerrainOperation>()), Throws.InstanceOf<ToolException>().With.Message.Contains("got 0"));
            Assert.That(() => TerrainOperations.Check(Enumerable.Repeat(Noise(10, 1), 51).ToList()), Throws.InstanceOf<ToolException>().With.Message.Contains("got 51"));
            Assert.That(() => TerrainOperations.Check(new TerrainOperation[] { null }), Throws.InstanceOf<ToolException>().With.Message.Contains("Operation 1 is null"));
            Assert.That(() => TerrainOperations.Check(Enumerable.Repeat(Noise(10, 1), 50).ToList()), Throws.Nothing);
        }

        // ----- regions -----

        [Test]
        public void Region_takes_the_samples_in_it_and_is_cut_at_the_terrain()
        {
            var corner = new Vector3(-100, 5, 50);
            var size = new Vector3(320, 10, 160);

            (int, int, int, int) Samples(float x, float z, float width, float length)
            {
                var rect = TerrainSamples.Of(new TerrainRegion { X = x, Z = z, Width = width, Length = length }, corner, size, 33);
                return (rect.Column, rect.Row, rect.Columns, rect.Rows);
            }

            Assert.That(Samples(-100, 50, 320, 160), Is.EqualTo((0, 0, 33, 33)));
            Assert.That(Samples(-80, 60, 20, 10), Is.EqualTo((2, 2, 3, 3)), "10 m between columns, 5 m between rows, with both edges.");
            Assert.That(Samples(-79, 61, 18, 8), Is.EqualTo((3, 3, 1, 1)));
            Assert.That(Samples(-500, -500, 5000, 5000), Is.EqualTo((0, 0, 33, 33)));
            Assert.That(Samples(210, 200, 5000, 5000), Is.EqualTo((31, 30, 2, 3)));

            var back = TerrainSamples.ToRegion(new SampleRect(2, 2, 3, 3), corner, size, 33);
            Assert.That((back.X, back.Z, back.Width, back.Length), Is.EqualTo((-80f, 60f, 20f, 10f)));

            foreach (var outside in new[] { new TerrainRegion { X = 300, Z = 60, Width = 10, Length = 10 }, new TerrainRegion { X = -79, Z = 60, Width = 8, Length = 10 } })
            {
                Assert.That(() => TerrainSamples.Of(outside, corner, size, 33), Throws.InstanceOf<ToolException>().With.Message.Contains("No height sample"));
            }

            Assert.That(() => TerrainSamples.Of(new TerrainRegion { Width = -1, Length = 1 }, corner, size, 33), Throws.InstanceOf<ToolException>().With.Message.Contains("'region.width'"));
        }

        // ----- helpers -----

        private static HeightGrid Flat()
        {
            var grid = new HeightGrid(new float[Size, Size]) { StepX = Step, StepZ = Step };
            HeightmapOperations.Fill(grid, Ground);
            return grid;
        }

        // The number of samples that the last one has changed.
        private static int Apply(HeightGrid grid, int seed, params TerrainOperation[] operations)
        {
            TerrainOperations.Check(operations);
            return HeightmapOperations.Apply(grid, operations, seed, CancellationToken.None).Last();
        }

        private static TerrainPoint At(float x, float z)
        {
            return new TerrainPoint { X = x, Z = z };
        }

        private static TerrainOperation Noise(float scale, float amplitude)
        {
            return new TerrainOperation { Kind = TerrainOperationKind.Noise, Scale = scale, Amplitude = amplitude };
        }

        private static TerrainOperation Mountain()
        {
            return new TerrainOperation { Kind = TerrainOperationKind.Mountain, Center = At(500, 450), Radius = 300, Height = 200, Roughness = 0.5f };
        }

        private static TerrainOperation Flatten(float? height, float falloff)
        {
            return new TerrainOperation
            {
                Kind = TerrainOperationKind.Flatten, Rect = new TerrainRegion { X = 400, Z = 400, Width = 200, Length = 100 }, Height = height, Falloff = falloff
            };
        }

        private static float Height(HeightGrid grid, float x, float z)
        {
            return grid.Heights[Mathf.RoundToInt(z / Step), Mathf.RoundToInt(x / Step)];
        }

        private static float[] All(HeightGrid grid)
        {
            return grid.Heights.Cast<float>().ToArray();
        }

        private static float LargestStep(HeightGrid grid)
        {
            var largest = 0f;
            ForEachIndex((row, column) =>
            {
                if (column > 0)
                {
                    largest = Math.Max(largest, Math.Abs(grid.Heights[row, column] - grid.Heights[row, column - 1]));
                }
            });
            return largest;
        }

        private static void ForEachIndex(Action<int, int> action)
        {
            for (var row = 0; row < Size; row++)
            {
                for (var column = 0; column < Size; column++)
                {
                    action(row, column);
                }
            }
        }

        private static void ForEach(HeightGrid grid, Action<float, float, float> action)
        {
            ForEachIndex((row, column) => action(column * Step, row * Step, grid.Heights[row, column]));
        }
    }
}
