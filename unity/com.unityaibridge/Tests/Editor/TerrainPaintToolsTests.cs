using System;
using System.Collections;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>set_terrain_layers and paint_terrain on real terrain assets, with the dispatcher, the file copies and undo.</summary>
    [Category("Slow")]
    public class TerrainPaintToolsTests : TerrainBridgeTestBase
    {
        private static string Layer(string name)
        {
            return $"{Folder}/Island_{name}.terrainlayer";
        }

        private static int LayerFiles()
        {
            return Directory.GetFiles(Folder, "*.terrainlayer").Length;
        }

        [Test]
        public void Tools_have_the_levels_and_modes_of_their_work()
        {
            var tools = Candidates().Where(c => c.Item1.DeclaringType == typeof(TerrainPaintTools)).ToDictionary(c => c.Item2.Name, c => c.Item2);

            Assert.That(tools.Keys, Is.EquivalentTo(new[] { "set_terrain_layers", "paint_terrain" }));
            Assert.That(tools.Values.Select(t => (t.Access, t.Modes, t.Category, t.UsesUndo)), Is.All.EqualTo((AccessLevel.AssetWrite, ToolModes.Edit, "Terrain", false)));
        }

        [Test]
        public void Rules_are_described_to_the_agent_with_what_they_take()
        {
            var schema = Bridge.Invoker.Find("paint_terrain").ToDescriptor().InputSchema;

            var rule = schema["properties"]["rules"]["items"]["properties"];
            Assert.That(rule.Children<JProperty>().Select(p => p.Name), Is.EquivalentTo(new[] { "layer", "height", "slope", "noise", "strength" }));
            Assert.That(rule["height"]["properties"].Children<JProperty>().Select(p => p.Name), Is.EquivalentTo(new[] { "min", "max", "falloff" }));
            Assert.That(schema["required"].Values<string>(), Is.EquivalentTo(new[] { "terrain", "rules" }));
            var layers = Bridge.Invoker.Find("set_terrain_layers").ToDescriptor().InputSchema["properties"]["layers"]["items"];
            Assert.That(layers["required"]?.Values<string>() ?? new string[0], Is.Empty, "A layer may be named by its index alone.");
            Assert.That(layers["properties"].Children<JProperty>().Select(p => p.Name), Is.EquivalentTo(new[] { "index", "asset", "diffuse", "normal", "tileSize" }));
        }

        // ----- set_terrain_layers -----

        [UnityTest]
        public IEnumerator Layers_are_made_next_to_the_terrain_and_the_first_one_covers_the_ground()
        {
            yield return Small();

            yield return Ok("set_terrain_layers", new
            {
                terrain = "/Island",
                layers = new object[] { new { diffuse = Texture("Grass", Color.green) }, new { diffuse = Texture("Rock", Color.gray), normal = Texture("RockN", Color.blue, true), tileSize = 8 } }
            });

            var layers = Result.Data["layers"];
            Assert.That(layers.Select(l => (string)l["asset"]), Is.EqualTo(new[] { Layer("Grass"), Layer("Rock") }));
            Assert.That(layers.Select(l => (bool)l["reused"]), Is.All.False);
            Assert.That(layers.Select(l => (double)l["share"]), Is.EqualTo(new[] { 1.0, 0.0 }));
            Assert.That((float)layers[0]["tileSize"], Is.EqualTo(15f));
            Assert.That((float)layers[1]["tileSize"], Is.EqualTo(8f));
            Assert.That((string)layers[1]["normal"], Is.EqualTo(Folder + "/RockN.png"));
            Assert.That(Result.Data["warnings"], Is.Null);
            var data = Load();
            Assert.That(data.terrainLayers.Select(AssetDatabase.GetAssetPath), Is.EqualTo(new[] { Layer("Grass"), Layer("Rock") }));
            Assert.That(data.terrainLayers[1].normalMapTexture, Is.Not.Null);
            Assert.That(data.terrainLayers[1].tileSize, Is.EqualTo(new Vector2(8, 8)));
            Assert.That(data.alphamapLayers, Is.EqualTo(2));
            var weights = Weights();
            Assert.That(Dominant(weights, 5, 5) + Dominant(weights, 100, 100) + Dominant(weights, 195, 195), Is.EqualTo(0));
            Assert.That(weights[200, 300, 0], Is.EqualTo(1f).Within(0.01f));
            Assert.That(EditorUtility.IsDirty(data), Is.False, "It is saved.");
            AssetDatabase.ImportAsset(Island, ImportAssetOptions.ForceUpdate);
            Assert.That(Load().terrainLayers.Length, Is.EqualTo(2));
        }

        [UnityTest]
        public IEnumerator Layers_that_are_there_already_are_used_again_not_copied()
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");
            var first = Load().terrainLayers.ToArray();

            yield return SetLayers("Grass", "Rock");

            Assert.That(Result.Data["layers"].Select(l => (bool)l["reused"]), Is.All.True);
            Assert.That(Load().terrainLayers, Is.EqualTo(first));
            Assert.That(LayerFiles(), Is.EqualTo(2));
        }

        [UnityTest]
        public IEnumerator A_layer_with_another_tile_size_is_a_new_layer_next_to_the_old_one()
        {
            yield return Small();
            yield return SetLayers("Grass");

            yield return Ok("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { diffuse = Texture("Grass", Color.green), tileSize = 30 } } });

            Assert.That((bool)Result.Data["layers"][0]["reused"], Is.False);
            Assert.That((string)Result.Data["layers"][0]["asset"], Is.EqualTo(Folder + "/Island_Grass 1.terrainlayer"));
            Assert.That(LayerFiles(), Is.EqualTo(2), "The old file is not deleted: something else may use it.");
        }

        [UnityTest]
        public IEnumerator Layers_that_stay_keep_their_place_and_what_a_removed_one_had_goes_to_the_others()
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock", "Sand");
            // The left half is rock, the lower right quarter is sand, the upper right quarter stays grass.
            yield return PaintRules(new object[] { new { layer = 1 } }, new { x = 0, z = 0, width = 100, length = 200 });
            yield return PaintRules(new object[] { new { layer = 2 } }, new { x = 100, z = 0, width = 100, length = 100 }, keepExisting: true);
            var weights = Weights();
            Assert.That((Dominant(weights, 50, 50), Dominant(weights, 150, 50), Dominant(weights, 150, 150)), Is.EqualTo((1, 2, 0)));

            yield return Ok("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { diffuse = Texture("Grass", Color.green) }, new { diffuse = Texture("Sand", Color.green) } }, removePainted = true });

            weights = Weights();
            Assert.That(weights.GetLength(2), Is.EqualTo(2));
            Assert.That((Dominant(weights, 50, 50), Dominant(weights, 150, 50), Dominant(weights, 150, 150)), Is.EqualTo((0, 1, 0)), "Rock is gone; its place is the first layer.");
            Assert.That(Result.Data["layers"].Select(l => (double)l["share"]), Is.EqualTo(new[] { 0.75, 0.25 }).Within(0.01));
            Assert.That(Result.Data["warnings"][0].ToString(), Does.Contain("old layer 1 (Island_Rock) had 50%"));
            Assert.That(Result.Data["layers"].Select(l => (bool)l["reused"]), Is.All.True);

            yield return SetLayers("Grass", "Sand", "Rock");

            weights = Weights();
            Assert.That(Result.Data["layers"].Select(l => (bool)l["reused"]), Is.All.True, "The file of the removed layer was still there.");
            Assert.That(Result.Data["layers"].Select(l => (double)l["share"]).Last(), Is.EqualTo(0.0), "A new layer has none until it is painted.");
            Assert.That(Dominant(weights, 150, 50), Is.EqualTo(1));
        }

        [UnityTest]
        public IEnumerator A_new_order_moves_the_weights_with_their_layers()
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");
            yield return PaintRules(new object[] { new { layer = 1 } }, new { x = 0, z = 0, width = 100, length = 200 });

            yield return SetLayers("Rock", "Grass");

            var weights = Weights();
            Assert.That((Dominant(weights, 50, 50), Dominant(weights, 150, 50)), Is.EqualTo((0, 1)), "The left half is rock, which is the first layer now.");
        }

        [UnityTest]
        public IEnumerator Undo_of_new_layers_takes_back_the_files_the_layers_and_the_weights()
        {
            yield return Small();
            var file = File.ReadAllBytes(Island);
            yield return SetLayers("Grass", "Rock");
            Assert.That(LayerFiles(), Is.EqualTo(2));

            Revert(Result.RequestId);

            Assert.That(LayerFiles(), Is.EqualTo(0));
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
            Assert.That(Load().terrainLayers, Is.Empty);
            Assert.That(Load().alphamapLayers, Is.EqualTo(0));
        }

        [UnityTest]
        public IEnumerator Undo_of_a_removed_layer_brings_the_old_weights_back()
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");
            yield return PaintRules(new object[] { new { layer = 1 } }, new { x = 0, z = 0, width = 100, length = 200 });
            var painted = Weights();
            yield return Ok("set_terrain_layers", new { terrain = "/Island", layers = new[] { new { index = 0 } }, removePainted = true });
            Assert.That(Weights().GetLength(2), Is.EqualTo(1));

            Revert(Result.RequestId);

            var back = Weights();
            Assert.That(back.GetLength(2), Is.EqualTo(2));
            Assert.That(back, Is.EqualTo(painted));
            Assert.That(Dominant(back, 50, 50), Is.EqualTo(1));
        }

        [UnityTest]
        public IEnumerator Wrong_layers_are_refused_and_leave_everything_as_it_was()
        {
            yield return Small();
            yield return SetLayers("Grass");
            var file = File.ReadAllBytes(Island);
            var grass = Texture("Grass", Color.green);

            yield return Fails("set_terrain_layers", new { terrain = "/Island", layers = new object[0] }, "'layers' must have from 1 to 16 layers, got 0");
            yield return Fails("set_terrain_layers", new { terrain = "/Island", layers = Enumerable.Range(0, 17).Select(i => (object)new { diffuse = grass, tileSize = 1 + i }).ToArray() }, "got 17");
            yield return Fails("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { diffuse = Island } } }, "is '" + Island + "', which is not a texture");
            yield return Fails("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { diffuse = grass, normal = Island } } }, "'normal' is");
            yield return Fails("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { diffuse = grass, tileSize = 0 } } }, "'tileSize' must be above 0");
            yield return Fails("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { diffuse = grass }, new { diffuse = grass } } }, "Layers 0 and 1 have the same textures");
            yield return Fails("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { diffuse = Folder + "/None.png" } } }, "None.png", ToolErrorCodes.ObjectNotFound);

            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
            Assert.That(LayerFiles(), Is.EqualTo(1));
            Assert.That(Load().terrainLayers.Length, Is.EqualTo(1));
        }

        [UnityTest]
        public IEnumerator A_normal_map_that_is_not_imported_as_one_is_told()
        {
            yield return Small();

            yield return Ok("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { diffuse = Texture("Grass", Color.green), normal = Texture("Flat", Color.blue) } } });

            Assert.That(Result.Data["warnings"][0].ToString(), Does.Contain("is not imported as a normal map"));
        }

        // ----- paint_terrain -----

        [UnityTest]
        public IEnumerator Rules_by_slope_and_height_agree_with_what_unity_measures()
        {
            yield return Small();
            yield return Ok("sculpt_terrain", new { terrain = "/Island", operations = new object[] { new { kind = "plateau", center = P(100, 100), radius = 30, height = 85, falloff = 45 } }, seed = 1 });
            yield return SetLayers("Grass", "Rock", "Snow");

            yield return PaintRules(new object[] { new { layer = 2, height = new { min = 70, falloff = 0 } }, new { layer = 1, slope = new { min = 25, falloff = 0 } } });

            var weights = Weights();
            var data = Load();
            var terrain = Find();
            var counts = new int[3];
            for (var x = 3f; x < 200; x += 5)
            {
                for (var z = 3f; z < 200; z += 5)
                {
                    var steep = data.GetSteepness(x / 200, z / 200);
                    var height = terrain.SampleHeight(new Vector3(x, 0, z));
                    // Close to an edge Unity and the rule may be a little apart.
                    if (Math.Abs(steep - 25) < 6 || Math.Abs(height - 70) < 2)
                    {
                        continue;
                    }

                    var expected = steep > 25 ? 1 : height > 70 ? 2 : 0;
                    Assert.That(Dominant(weights, x, z), Is.EqualTo(expected), $"At {x}, {z}: slope {steep}, height {height}.");
                    counts[expected]++;
                }
            }

            Assert.That(counts.All(c => c > 20), Is.True, "Every layer was looked at: " + string.Join(", ", counts));
            Assert.That(Result.Data["layers"].Select(l => (double)l["share"]).Sum(), Is.EqualTo(1.0).Within(0.001));
            Assert.That((string)Result.Data["layers"][1]["name"], Is.EqualTo("Island_Rock"));
            Assert.That(Result.Data["warnings"], Is.Null);
        }

        [UnityTest]
        public IEnumerator Same_seed_gives_the_same_painting_and_the_seed_is_told()
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");
            var rules = new object[] { new { layer = 1, noise = new { scale = 20 } } };

            yield return PaintRules(rules, seed: 5);
            var first = Weights();
            Assert.That((int)Result.Data["seed"], Is.EqualTo(5));
            var share = (double)Result.Data["layers"][1]["share"];
            Assert.That(share, Is.InRange(0.2, 0.8));
            yield return PaintRules(rules, seed: 5);
            Assert.That(Weights(), Is.EqualTo(first));
            Assert.That((int)Result.Data["changedCells"], Is.EqualTo(0));
            yield return PaintRules(rules, seed: 6);
            Assert.That(Weights(), Is.Not.EqualTo(first));

            yield return Ok("paint_terrain", new { terrain = "/Island", rules });
            var chosen = (int)Result.Data["seed"];
            var drawn = Weights();
            yield return PaintRules(rules, seed: chosen);
            Assert.That(Weights(), Is.EqualTo(drawn), "The seed that was told repeats the painting.");
        }

        [UnityTest]
        public IEnumerator Only_the_region_changes_and_the_answer_tells_which_cells_it_took()
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");
            yield return PaintRules(new object[] { new { layer = 1 } });
            Assert.That(Dominant(Weights(), 10, 10), Is.EqualTo(1));
            var cells = (int)Result.Data["cells"];
            Assert.That(cells, Is.EqualTo(512 * 512));

            yield return PaintRules(new object[] { new { layer = 0 } }, new { x = 50, z = 50, width = 100, length = 100 });

            var weights = Weights();
            Assert.That((Dominant(weights, 100, 100), Dominant(weights, 40, 100), Dominant(weights, 160, 100), Dominant(weights, 100, 160), Dominant(weights, 100, 40)), Is.EqualTo((0, 1, 1, 1, 1)));
            var region = Result.Data["region"];
            Assert.That((float)region["x"], Is.EqualTo(50f).Within(0.4f));
            Assert.That((float)region["z"], Is.EqualTo(50f).Within(0.4f));
            Assert.That((float)region["width"], Is.EqualTo(100f).Within(0.4f));
            Assert.That((float)region["length"], Is.EqualTo(100f).Within(0.4f));
            Assert.That((int)Result.Data["cells"], Is.EqualTo(256 * 256));
            Assert.That((int)Result.Data["changedCells"], Is.EqualTo(256 * 256));
            Assert.That(Result.Data["layers"].Select(l => (double)l["share"]), Is.EqualTo(new[] { 1.0, 0.0 }), "The shares are those of the region.");
        }

        [UnityTest]
        public IEnumerator A_region_starts_with_the_first_layer_unless_the_rules_paint_over_what_is_there()
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");
            yield return PaintRules(new object[] { new { layer = 1 } });
            var nowhere = new object[] { new { layer = 1, height = new { min = 5000, falloff = 0 } } };

            yield return PaintRules(nowhere, new { x = 0, z = 0, width = 100, length = 200 }, keepExisting: true);
            Assert.That(Dominant(Weights(), 50, 50), Is.EqualTo(1), "Nothing is reached, nothing changes.");
            Assert.That((int)Result.Data["changedCells"], Is.EqualTo(0));
            Assert.That(Result.Data["warnings"][0].ToString(), Does.StartWith("Rule 1 applied nowhere in the region"));

            yield return PaintRules(nowhere, new { x = 0, z = 0, width = 100, length = 200 });
            Assert.That((Dominant(Weights(), 50, 50), Dominant(Weights(), 150, 50)), Is.EqualTo((0, 1)), "The region was reset to the first layer.");
        }

        [UnityTest]
        public IEnumerator Soft_edges_blend_two_layers()
        {
            yield return Small();
            yield return Ok("sculpt_terrain", new { terrain = "/Island", operations = new object[] { new { kind = "mountain", center = P(100, 100), radius = 90, height = 60, roughness = 0 } }, seed = 1 });
            yield return SetLayers("Grass", "Rock");

            yield return PaintRules(new object[] { new { layer = 1, height = new { min = 45, falloff = 20 } } });

            var weights = Weights();
            var between = 0;
            foreach (var cell in Enumerable.Range(0, 512 * 512 / 16))
            {
                var weight = weights[cell / 128 * 4, cell % 128 * 4, 1];
                between += weight > 0.1f && weight < 0.9f ? 1 : 0;
            }

            Assert.That(between, Is.GreaterThan(200));
        }

        [UnityTest]
        public IEnumerator Painting_that_cannot_be_done_is_refused_and_changes_nothing()
        {
            yield return Small();
            var file = File.ReadAllBytes(Island);

            yield return Fails("paint_terrain", new { terrain = "/Island", rules = new object[] { new { layer = 0 } } }, "The terrain has no texture layers");
            Assert.That(Result.Error.Hint, Does.Contain("set_terrain_layers"));

            yield return SetLayers("Grass", "Rock");
            file = File.ReadAllBytes(Island);
            yield return Fails("paint_terrain", new { terrain = "/Island", rules = new object[] { new { layer = 2 } } }, "'layer' must be from 0 to 1");
            yield return Fails("paint_terrain", new { terrain = "/Island", rules = new object[0] }, "from 1 to 50 rules");
            yield return Fails("paint_terrain", new { terrain = "/Island", rules = new object[] { new { layer = 1 } }, region = new { x = 900, z = 900, width = 10, length = 10 } }, "No cell of the texture map");
            yield return Fails("paint_terrain", new { terrain = "/Island", rules = new object[] { new { layer = 1, height = new { min = 9, max = 1 } } } }, "is above 'height.max'");
            yield return Fails("paint_terrain", new { terrain = "/Missing", rules = new object[] { new { layer = 1 } } }, "/Missing", ToolErrorCodes.ObjectNotFound);

            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
            Assert.That(Dominant(Weights(), 100, 100), Is.EqualTo(0));
        }

        [UnityTest]
        public IEnumerator Undo_of_painting_brings_the_old_painting_back()
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");
            yield return PaintRules(new object[] { new { layer = 1 } }, new { x = 0, z = 0, width = 100, length = 200 });
            var before = Weights();
            var file = File.ReadAllBytes(Island);
            yield return PaintRules(new object[] { new { layer = 1 } });
            Assert.That(Dominant(Weights(), 150, 50), Is.EqualTo(1));

            Revert(Result.RequestId);

            Assert.That(Weights(), Is.EqualTo(before));
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
            Assert.That(Dominant(Weights(), 150, 50), Is.EqualTo(0));
        }

        [UnityTest]
        public IEnumerator Painting_that_was_not_saved_before_the_command_survives_the_command_and_its_undo()
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");
            var painted = Brush(5, 5, 0.75f);
            Assert.That(EditorUtility.IsDirty(Load()), Is.True);

            yield return PaintRules(new object[] { new { layer = 1 } });
            Assert.That(At(5, 5), Is.EqualTo(painted));

            Revert(Result.RequestId);
            Assert.That(At(5, 5), Is.EqualTo(painted));
            Assert.That(Dominant(Weights(), 100, 100), Is.EqualTo(0));
        }

        [UnityTest]
        public IEnumerator Changes_of_the_user_during_the_calculation_refuse_the_command_and_stay([Values("heights", "textures", "layers")] string what)
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");
            var file = File.ReadAllBytes(Island);

            Start("paint_terrain", new { terrain = "/Island", rules = new object[] { new { layer = 1 } }, seed = 1 });
            Assert.That(Bridge.Results.Last(), Is.SameAs(Result), "It is still calculating.");
            var data = Load();
            float painted = 0;
            switch (what)
            {
                case "heights":
                    // Between the cells of the region and the samples that the slope looks at: the whole terrain is the region.
                    painted = Brush(70, 70, 0.9f);
                    break;
                case "textures":
                    var weights = data.GetAlphamaps(10, 10, 1, 1);
                    weights[0, 0, 0] = 0.25f;
                    weights[0, 0, 1] = 0.75f;
                    data.SetAlphamaps(10, 10, weights);
                    break;
                default:
                    data.terrainLayers = data.terrainLayers.Reverse().ToArray();
                    break;
            }

            yield return Finish();

            Refused("were changed in the editor, such as by the user with a brush, while the command was calculating. Nothing was changed, and the change is kept.", ToolErrorCodes.WrongEditorState);
            Assert.That(EditorUtility.IsDirty(data), Is.True, "It is still unsaved work of the user.");
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
            switch (what)
            {
                case "heights":
                    Assert.That(At(70, 70), Is.EqualTo(painted));
                    break;
                case "textures":
                    Assert.That(Weights()[10, 10, 1], Is.EqualTo(0.75f).Within(0.01f));
                    Assert.That(Dominant(Weights(), 150, 150), Is.EqualTo(0), "Nothing else was painted.");
                    break;
                default:
                    Assert.That(Load().terrainLayers.Select(l => l.name), Is.EqualTo(new[] { "Island_Rock", "Island_Grass" }));
                    break;
            }
        }

        [UnityTest]
        public IEnumerator Cancelling_the_calculation_changes_nothing()
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");
            var file = File.ReadAllBytes(Island);

            Start("paint_terrain", new { terrain = "/Island", rules = new object[] { new { layer = 1 } } });
            Bridge.Dispatcher.Cancel(LastRequestId);
            yield return Finish();

            Refused("was cancelled", ErrorCodes.Cancelled);
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
            Assert.That(EditorUtility.IsDirty(Load()), Is.False);
            Assert.That(Dominant(Weights(), 100, 100), Is.EqualTo(0));
        }

        [UnityTest]
        public IEnumerator A_save_that_is_refused_brings_the_old_painting_back()
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");
            var before = Weights();
            var file = File.ReadAllBytes(Island);
            RefusedSave.Path = Island;

            yield return Fails("paint_terrain", new { terrain = "/Island", rules = new object[] { new { layer = 1 } } }, "Unity could not save", ToolErrorCodes.ToolFailed);

            RefusedSave.Path = null;
            Assert.That(Weights(), Is.EqualTo(before));
            Assert.That(EditorUtility.IsDirty(Load()), Is.False);
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
        }

        // ----- the editor stays alive -----

        [UnityTest]
        [Explicit("Tells how long big maps hold the editor and how much memory they take. The numbers depend on the machine.")]
        public IEnumerator Big_maps_hold_the_editor_for_a_short_time_only()
        {
            yield return Small();
            Load().alphamapResolution = 2048;
            Load().SetDetailResolution(2048, 32);
            yield return SetLayers("A", "B", "C", "D");
            yield return Measured("paint_terrain", new { terrain = "/Island", rules = new object[] { new { layer = 1, noise = new { scale = 30 } }, new { layer = 2, noise = new { scale = 20 } }, new { layer = 3, noise = new { scale = 10 } } } });
            foreach (var name in new[] { "A", "B", "C", "D" })
            {
                yield return Ok("scatter_details", new { terrain = "/Island", prefabOrTexture = Texture(name, Color.green), density = 1 });
            }

            yield return Measured("clear_vegetation", new { terrain = "/Island" });
        }

        private IEnumerator Measured(string tool, object args)
        {
            for (var i = 0; i < 4; i++)
            {
                yield return null;
                Bridge.Update();
            }

            var longest = 0L;
            var before = GC.GetTotalMemory(true);
            var most = before;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            void Tick()
            {
                longest = Math.Max(longest, watch.ElapsedMilliseconds);
                most = Math.Max(most, GC.GetTotalMemory(false));
                watch.Restart();
            }

            EditorApplication.update += Tick;
            try
            {
                yield return Ok(tool, args);
                yield return null;
                yield return null;
            }
            finally
            {
                EditorApplication.update -= Tick;
            }

            Console.WriteLine($"{tool}: calculated in {Result.Data["calculationMs"]} ms, written in {Result.Data["writeMs"]} ms, the longest pause {longest} ms, managed memory up by {(most - before) / 1000000} MB at most.");
            Assert.That(longest, Is.LessThan(3000));
        }

        // Refuses to save a file, as a version control system may do.
        private sealed class RefusedSave : AssetModificationProcessor
        {
            public static string Path { get; set; }

            private static string[] OnWillSaveAssets(string[] paths)
            {
                return paths.Where(p => p != Path).ToArray();
            }
        }
    }
}
