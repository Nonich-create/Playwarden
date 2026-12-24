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
    /// <summary>The weights of the texture layers: functions without any asset.</summary>
    public class SplatRulesTests
    {
        private const int Resolution = 33;
        private const int Cells = 64;
        private static readonly Vector3 Position = new Vector3(10, 5, -20);
        private static readonly Vector3 Size = new Vector3(100, 100, 100);

        [Test]
        public void Band_is_one_inside_half_on_an_edge_and_nothing_well_outside([Values(0f, 4f)] float falloff)
        {
            var range = new TerrainRange { Min = 10, Max = 20, Falloff = falloff };

            Assert.That(SplatRules.Band(15, range), Is.EqualTo(1f));
            Assert.That(SplatRules.Band(5, range), Is.EqualTo(0f));
            Assert.That(SplatRules.Band(25, range), Is.EqualTo(0f));
            Assert.That(SplatRules.Band(10, range), Is.EqualTo(falloff == 0 ? 1f : 0.5f));
            Assert.That(SplatRules.Band(20, range), Is.EqualTo(falloff == 0 ? 1f : 0.5f));
            Assert.That(SplatRules.Band(9.99f, range), Is.EqualTo(falloff == 0 ? 0f : 0.5f).Within(falloff == 0 ? 0 : 0.01f));
        }

        [Test]
        public void Soft_edge_goes_down_smoothly_and_is_centred_on_the_edge()
        {
            var range = new TerrainRange { Max = 20, Falloff = 10 };

            var steps = Enumerable.Range(0, 11).Select(i => SplatRules.Band(15 + i, range)).ToList();

            Assert.That(steps[0], Is.EqualTo(1f));
            Assert.That(steps[10], Is.EqualTo(0f));
            Assert.That(steps[5], Is.EqualTo(0.5f).Within(1e-5f));
            Assert.That(steps, Is.Ordered.Descending);
            Assert.That(steps.Count(s => s > 0 && s < 1), Is.GreaterThan(5));
        }

        [Test]
        public void A_rule_without_conditions_applies_everywhere_with_its_strength()
        {
            Assert.That(SplatRules.Weight(new TerrainPaintRule(), 1000, 90, 0), Is.EqualTo(1f));
            Assert.That(SplatRules.Weight(new TerrainPaintRule { Strength = 0.4f }, -1000, 0, 0), Is.EqualTo(0.4f));
        }

        [Test]
        public void Conditions_of_a_rule_multiply_and_noise_thins_it_out()
        {
            var steep = new TerrainPaintRule { Slope = new TerrainRange { Min = 30, Falloff = 0 }, Height = new TerrainRange { Max = 50, Falloff = 0 } };

            Assert.That(SplatRules.Weight(steep, 10, 40, 0), Is.EqualTo(1f));
            Assert.That(SplatRules.Weight(steep, 10, 20, 0), Is.EqualTo(0f), "Too gentle.");
            Assert.That(SplatRules.Weight(steep, 60, 40, 0), Is.EqualTo(0f), "Too high.");

            var patchy = new TerrainPaintRule { Noise = new TerrainNoise { Scale = 10, Amount = 0.5f } };
            Assert.That(SplatRules.Weight(patchy, 0, 0, -1), Is.EqualTo(1f), "The low end of the noise takes nothing away.");
            Assert.That(SplatRules.Weight(patchy, 0, 0, 1), Is.EqualTo(0.5f), "The high end takes half with amount 0.5.");
            Assert.That(SplatRules.Weight(new TerrainPaintRule { Noise = new TerrainNoise { Scale = 10 } }, 0, 0, 1), Is.EqualTo(0f));
        }

        [Test]
        public void Surface_gives_height_and_slope_in_world_units()
        {
            var surface = KinkedRamp();

            Assert.That(surface.Slope(Position.x + 20, Position.z + 50), Is.EqualTo(0f).Within(0.01f));
            Assert.That(surface.Slope(Position.x + 80, Position.z + 50), Is.EqualTo(45f).Within(0.05f));
            Assert.That(surface.Height(Position.x + 20, Position.z + 50), Is.EqualTo(Position.y).Within(0.01f));
            Assert.That(surface.Height(Position.x + 80, Position.z + 50), Is.EqualTo(Position.y + 30).Within(0.01f));
            Assert.That(surface.Height(Position.x + 100, Position.z + 100), Is.EqualTo(Position.y + 50).Within(0.01f), "The far corner.");
            Assert.That(surface.Height(Position.x - 5, Position.z - 5), Is.EqualTo(Position.y).Within(0.01f), "Outside it stays at the edge.");
        }

        [Test]
        public void Slope_rule_paints_steep_cells_and_leaves_the_first_layer_on_flat_ones()
        {
            var rules = new List<TerrainPaintRule> { new TerrainPaintRule { Layer = 1, Slope = new TerrainRange { Min = 30, Falloff = 0 } } };

            var result = Calculate(rules, 2);

            Assert.That(result.Weights[10, 5, 0], Is.EqualTo(1f), "Flat.");
            Assert.That(result.Weights[10, 5, 1], Is.EqualTo(0f));
            Assert.That(result.Weights[10, 60, 1], Is.EqualTo(1f), "Steep.");
            Assert.That(result.RuleCells[0], Is.InRange(20 * Cells, 32 * Cells));
        }

        [Test]
        public void A_point_that_no_rule_reaches_gets_the_first_layer_and_the_rule_is_told_to_reach_nothing()
        {
            var rules = new List<TerrainPaintRule> { new TerrainPaintRule { Layer = 2, Height = new TerrainRange { Min = 1000 } } };

            var result = Calculate(rules, 3);

            Assert.That(result.RuleCells, Is.EqualTo(new[] { 0 }));
            foreach (var row in new[] { 0, 31, 63 })
            {
                Assert.That(result.Weights[row, 7, 0], Is.EqualTo(1f));
            }
        }

        [Test]
        public void Later_rules_lie_over_earlier_ones_and_blend_by_strength()
        {
            var rules = new List<TerrainPaintRule>
            {
                new TerrainPaintRule { Layer = 1 },
                new TerrainPaintRule { Layer = 2, Strength = 0.25f }
            };

            var result = Calculate(rules, 3);

            Assert.That((result.Weights[3, 3, 0], result.Weights[3, 3, 1], result.Weights[3, 3, 2]), Is.EqualTo((0f, 0.75f, 0.25f)));
        }

        [Test]
        public void Weights_of_every_cell_add_up_to_one_with_soft_edges_and_noise()
        {
            var rules = new List<TerrainPaintRule>
            {
                new TerrainPaintRule { Layer = 1, Height = new TerrainRange { Min = 15, Falloff = 40 }, Noise = new TerrainNoise { Scale = 12, Amount = 0.6f } },
                new TerrainPaintRule { Layer = 2, Slope = new TerrainRange { Min = 20, Falloff = 30 }, Strength = 0.8f },
                new TerrainPaintRule { Layer = 3, Noise = new TerrainNoise { Scale = 7, Octaves = 3 }, Strength = 0.5f }
            };

            var weights = Calculate(rules, 4, seed: 9).Weights;

            var worst = 0f;
            for (var row = 0; row < Cells; row++)
            {
                for (var column = 0; column < Cells; column++)
                {
                    var sum = 0f;
                    for (var layer = 0; layer < 4; layer++)
                    {
                        Assert.That(weights[row, column, layer], Is.InRange(0f, 1f));
                        sum += weights[row, column, layer];
                    }

                    worst = Math.Max(worst, Math.Abs(sum - 1));
                }
            }

            Assert.That(worst, Is.LessThan(1e-5f));
        }

        [Test]
        public void Rules_that_paint_over_what_is_there_start_from_it_and_make_it_whole()
        {
            var existing = new float[Cells, Cells, 3];
            for (var row = 0; row < Cells; row++)
            {
                for (var column = 0; column < Cells; column++)
                {
                    // Not 1 in sum, and in some cells none at all.
                    existing[row, column, 1] = column < 32 ? 0.2f : 0;
                    existing[row, column, 2] = column < 32 ? 0.2f : 0;
                }
            }

            var weights = Calculate(new List<TerrainPaintRule> { new TerrainPaintRule { Layer = 0, Height = new TerrainRange { Min = 1000 } } }, 3, existing: existing).Weights;

            Assert.That((weights[0, 0, 0], weights[0, 0, 1], weights[0, 0, 2]), Is.EqualTo((0f, 0.5f, 0.5f)));
            Assert.That((weights[0, 50, 0], weights[0, 50, 1], weights[0, 50, 2]), Is.EqualTo((1f, 0f, 0f)), "A cell with nothing gets the first layer.");
        }

        [Test]
        public void Noise_follows_the_seed_and_makes_patches()
        {
            var rules = new List<TerrainPaintRule> { new TerrainPaintRule { Layer = 1, Noise = new TerrainNoise { Scale = 15 } } };

            var first = Calculate(rules, 2, seed: 4).Weights;
            var again = Calculate(rules, 2, seed: 4).Weights;
            var other = Calculate(rules, 2, seed: 5).Weights;

            Assert.That(again, Is.EqualTo(first));
            Assert.That(other, Is.Not.EqualTo(first));
            var share = SplatRules.Shares(first)[1];
            Assert.That(share, Is.InRange(0.2, 0.8));
            var halves = first.Cast<float>().Count(w => w > 0.05f && w < 0.95f);
            Assert.That(halves, Is.GreaterThan(Cells), "The edges of patches are soft.");
        }

        [Test]
        public void Cancelled_calculation_stops()
        {
            var cancelled = new CancellationTokenSource();
            cancelled.Cancel();

            Assert.That(() => Calculate(new List<TerrainPaintRule> { new TerrainPaintRule() }, 2, token: cancelled.Token), Throws.InstanceOf<OperationCanceledException>());
        }

        [Test]
        public void Remap_keeps_the_places_of_layers_that_stay_and_gives_the_rest_to_them()
        {
            var old = new float[1, 3, 3];
            Set(old, 0, 0.5f, 0.3f, 0.2f);
            Set(old, 1, 0, 1, 0);
            Set(old, 2, 0, 0, 1);

            var kept = SplatRules.Remap(old, new[] { 0, 2 });
            Assert.That(kept[0, 0, 0], Is.EqualTo(0.5f / 0.7f).Within(1e-6f), "The share of the removed layer goes to the others in proportion.");
            Assert.That(kept[0, 0, 1], Is.EqualTo(0.2f / 0.7f).Within(1e-6f));
            Assert.That((kept[0, 1, 0], kept[0, 1, 1]), Is.EqualTo((1f, 0f)), "Where only the removed layer was, the first one takes over.");
            Assert.That((kept[0, 2, 0], kept[0, 2, 1]), Is.EqualTo((0f, 1f)));

            var moved = SplatRules.Remap(old, new[] { 2, -1, 1 });
            Assert.That((moved[0, 2, 0], moved[0, 2, 1], moved[0, 2, 2]), Is.EqualTo((1f, 0f, 0f)), "The layer is the same one on a new place.");
            Assert.That((moved[0, 1, 0], moved[0, 1, 2]), Is.EqualTo((0f, 1f)));
            Assert.That(moved[0, 0, 1], Is.EqualTo(0f), "A new layer has no weight.");
        }

        [Test]
        public void Shares_are_the_mean_weights_and_add_up_to_one()
        {
            var weights = new float[2, 2, 3];
            Set(weights, 0, 1, 0, 0);
            Set(weights, 1, 0.5f, 0.5f, 0);
            Set(weights, 2, 0, 0, 1);
            Set(weights, 3, 0, 1, 0);

            var shares = SplatRules.Shares(weights);

            Assert.That(shares, Is.EqualTo(new[] { 0.375, 0.375, 0.25 }).Within(1e-6));
        }

        [Test]
        public void Cells_of_a_region_are_those_with_their_centres_inside_and_the_rest_is_cut_off()
        {
            // 64 cells of 1.5625 m; the centre of cell n is at 1.5625 * (n + 0.5) from the corner.
            var half = SplatRules.Cells(new TerrainRegion { X = 10, Z = -20, Width = 50, Length = 100 }, Position, Size, Cells);
            Assert.That((half.Column, half.Row, half.Columns, half.Rows), Is.EqualTo((0, 0, 32, 64)));

            var middle = SplatRules.Cells(new TerrainRegion { X = 60, Z = 30, Width = 20, Length = 10 }, Position, Size, Cells);
            Assert.That((middle.Column, middle.Row, middle.Columns, middle.Rows), Is.EqualTo((32, 32, 13, 6)));

            var cut = SplatRules.Cells(new TerrainRegion { X = -500, Z = -500, Width = 2000, Length = 2000 }, Position, Size, Cells);
            Assert.That((cut.Column, cut.Row, cut.Columns, cut.Rows), Is.EqualTo((0, 0, 64, 64)));

            Assert.That(SplatRules.Cells(null, Position, Size, Cells).Columns, Is.EqualTo(64));
            var region = SplatRules.ToRegion(half, Position, Size, Cells);
            Assert.That((region.X, region.Z, region.Width, region.Length), Is.EqualTo((10f, -20f, 50f, 100f)));
        }

        [Test]
        public void Region_without_a_cell_or_outside_is_refused()
        {
            var outside = Assert.Throws<ToolException>(() => SplatRules.Cells(new TerrainRegion { X = 500, Z = 0, Width = 10, Length = 10 }, Position, Size, Cells));
            Assert.That(outside.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(outside.Message, Does.Contain("No cell"));
            Assert.That(outside.Hint, Does.Contain("a cell every 1.563 m").Or.Contain("a cell every 1.562 m"));

            // Between two centres.
            Assert.That(() => SplatRules.Cells(new TerrainRegion { X = 10.9f, Z = 0, Width = 0.6f, Length = 10 }, Position, Size, Cells), Throws.TypeOf<ToolException>());
            Assert.That(() => SplatRules.Cells(new TerrainRegion { X = 10, Z = 0, Width = 0, Length = 10 }, Position, Size, Cells), Throws.TypeOf<ToolException>());
        }

        [Test]
        public void Rules_that_cannot_be_used_are_refused_with_the_number_of_the_rule()
        {
            Refuse(null, "from 1 to 50 rules, got 0");
            Refuse(new List<TerrainPaintRule>(), "from 1 to 50 rules, got 0");
            Refuse(Enumerable.Repeat(new TerrainPaintRule(), 51).ToList(), "got 51");
            Refuse(new List<TerrainPaintRule> { null }, "Rule 1 is empty");
            Refuse(Rule(new TerrainPaintRule { Layer = 3 }), "Rule 1: 'layer' must be from 0 to 2, the terrain has 3 layers, got 3");
            Refuse(Rule(new TerrainPaintRule { Layer = -1 }), "got -1");
            Refuse(Rule(new TerrainPaintRule { Strength = 0 }), "'strength' must be above 0 and at most 1, got 0");
            Refuse(Rule(new TerrainPaintRule { Strength = 1.5f }), "got 1.5");
            Refuse(Rule(new TerrainPaintRule { Strength = float.NaN }), "got NaN");
            Refuse(Rule(new TerrainPaintRule { Height = new TerrainRange { Min = 5, Max = 1 } }), "'height.min' (5) is above 'height.max' (1)");
            Refuse(Rule(new TerrainPaintRule { Slope = new TerrainRange { Min = float.NaN } }), "'slope.min'");
            Refuse(Rule(new TerrainPaintRule { Slope = new TerrainRange { Falloff = -1 } }), "'slope.falloff' must be from 0");
            Refuse(Rule(new TerrainPaintRule { Noise = new TerrainNoise { Scale = 0 } }), "'noise.scale' must be above 0");
            Refuse(Rule(new TerrainPaintRule { Noise = new TerrainNoise { Scale = 5, Octaves = 9 } }), "'noise.octaves' must be from 1 to 8, got 9");
            Refuse(Rule(new TerrainPaintRule { Noise = new TerrainNoise { Scale = 5, Amount = 0 } }), "'noise.amount' must be above 0 and at most 1");
            Refuse(new List<TerrainPaintRule> { new TerrainPaintRule(), new TerrainPaintRule { Layer = 7 } }, "Rule 2: 'layer'");

            Assert.That(() => SplatRules.Check(new List<TerrainPaintRule> { new TerrainPaintRule { Layer = 2, Height = new TerrainRange { Min = 1, Max = 1 } } }, 3), Throws.Nothing);
        }

        [Test]
        public void Layers_that_cannot_be_made_are_told()
        {
            Assert.That(SplatRules.LayersProblem(new List<TerrainLayerSpec> { new TerrainLayerSpec { Diffuse = "Assets/a.png" } }), Is.Null);
            Assert.That(SplatRules.LayersProblem(null), Does.Contain("from 1 to 16 layers"));
            Assert.That(SplatRules.LayersProblem(new List<TerrainLayerSpec>()), Does.Contain("got 0"));
            Assert.That(SplatRules.LayersProblem(Enumerable.Repeat(new TerrainLayerSpec { Diffuse = "a" }, 17).ToList()), Does.Contain("got 17"));
            Assert.That(SplatRules.LayersProblem(new List<TerrainLayerSpec> { null }), Is.EqualTo("Layer 0 is empty."));
            Assert.That(SplatRules.LayersProblem(new List<TerrainLayerSpec> { new TerrainLayerSpec { Diffuse = " " } }), Is.EqualTo("Layer 0: 'diffuse' is empty."));
            Assert.That(SplatRules.LayersProblem(new List<TerrainLayerSpec> { new TerrainLayerSpec { Index = 0 }, new TerrainLayerSpec { Asset = "b" } }), Is.Null);
            Assert.That(SplatRules.LayersProblem(new List<TerrainLayerSpec> { new TerrainLayerSpec { TileSize = 4 } }), Is.EqualTo("Layer 0 needs 'diffuse', 'index' or 'asset'."));
            Assert.That(SplatRules.LayersProblem(new List<TerrainLayerSpec> { new TerrainLayerSpec { Index = 0, Asset = "b" } }), Does.Contain("not both"));
            Assert.That(SplatRules.LayersProblem(new List<TerrainLayerSpec> { new TerrainLayerSpec { Diffuse = "a" }, new TerrainLayerSpec { Diffuse = "a", TileSize = 0 } }), Does.StartWith("Layer 1: 'tileSize' must be above 0"));
        }

        // ----- helpers -----

        private static List<TerrainPaintRule> Rule(TerrainPaintRule rule)
        {
            return new List<TerrainPaintRule> { rule };
        }

        private static void Refuse(List<TerrainPaintRule> rules, string text)
        {
            var error = Assert.Throws<ToolException>(() => SplatRules.Check(rules, 3));
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(error.Message, Does.Contain(text).And.EndWith("Nothing was changed."));
        }

        private static void Set(float[,,] weights, int cell, params float[] layers)
        {
            var columns = weights.GetLength(1);
            for (var layer = 0; layer < layers.Length; layer++)
            {
                weights[cell / columns, cell % columns, layer] = layers[layer];
            }
        }

        // Flat up to 50 m from the corner, then a ramp of 45 degrees. 100 x 100 m, 33 samples, at a place that is not the origin.
        private static SplatSurface KinkedRamp()
        {
            var heights = new float[Resolution, Resolution];
            var step = Size.x / (Resolution - 1);
            for (var row = 0; row < Resolution; row++)
            {
                for (var column = 0; column < Resolution; column++)
                {
                    heights[row, column] = Math.Max(column * step - 50, 0) / Size.y;
                }
            }

            return new SplatSurface(heights, new SampleRect(0, 0, Resolution, Resolution), Resolution, Position, Size);
        }

        private static SplatResult Calculate(List<TerrainPaintRule> rules, int layers, int seed = 0, float[,,] existing = null, CancellationToken token = default)
        {
            return SplatRules.Calculate(KinkedRamp(), new SampleRect(0, 0, Cells, Cells), Cells, Position, Size, rules, layers, seed, existing, token);
        }
    }
}
