using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEngine;
using UnityEngine.TerrainTools;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>What the user has made by hand stays: layers that no texture names, strokes that wait on the graphics card, other terrains with the same data.</summary>
    [Category("Slow")]
    public class TerrainUserWorkTests : TerrainBridgeTestBase
    {
        private static readonly object Hill = new { kind = "mountain", center = P(100, 100), radius = 80, height = 60, roughness = 0 };

        [TearDown]
        public void TearDownWriter()
        {
            // As Unity does when the button of the mouse is released. Otherwise it would look for the terrain of this test at the next save.
            PaintContext.ApplyDelayedActions();
            TerrainWriter.Written = null;
            TerrainWriter.BudgetMs = 40;
        }

        // ----- layers -----

        [UnityTest]
        public IEnumerator Layers_that_are_named_stay_as_they_are_and_keep_their_painting()
        {
            yield return Small();
            var (meadow, bare) = UserLayers();
            var files = new[] { File.ReadAllBytes(meadow), File.ReadAllBytes(bare) };

            yield return Ok("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { asset = bare }, new { index = 0 }, new { diffuse = Texture("Sand", Color.yellow) } } });

            Assert.That(Load().terrainLayers.Take(2).Select(AssetDatabase.GetAssetPath), Is.EqualTo(new[] { bare, meadow }));
            Assert.That(Halves(), Is.EqualTo((0, 1)), "The painting moved with the layers.");
            Assert.That(Result.Data["layers"].Select(l => (int?)l["previousIndex"]), Is.EqualTo(new int?[] { 1, 0, null }));
            Assert.That(Result.Data["layers"].Select(l => (bool)l["reused"]), Is.EqualTo(new[] { true, true, false }));
            Assert.That(((float)Result.Data["layers"][1]["tileSize"], (float)Result.Data["layers"][1]["tileSizeZ"]), Is.EqualTo((10f, 20f)));
            Assert.That(new[] { File.ReadAllBytes(meadow), File.ReadAllBytes(bare) }, Is.EqualTo(files));
            Assert.That(Result.Data["warnings"], Is.Null);
        }

        [UnityTest]
        public IEnumerator A_texture_finds_its_layer_whatever_else_the_user_has_set_in_it()
        {
            yield return Small();
            var (meadow, _) = UserLayers();

            yield return Ok("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { diffuse = Texture("Meadow", Color.green) }, new { index = 1 } } });

            Assert.That(AssetDatabase.GetAssetPath(Load().terrainLayers[0]), Is.EqualTo(meadow), "Not a new one with the default tile size.");
            Assert.That(Halves(), Is.EqualTo((1, 0)));
        }

        [UnityTest]
        public IEnumerator A_changed_layer_is_a_new_file_that_keeps_the_painting_and_the_rest_of_the_settings()
        {
            yield return Small();
            var (meadow, bare) = UserLayers();
            var files = new[] { File.ReadAllBytes(meadow), File.ReadAllBytes(bare) };
            var before = Weights();

            yield return Ok("set_terrain_layers", new
            {
                terrain = "/Island",
                layers = new object[] { new { diffuse = Texture("Meadow", Color.green), tileSize = 30 }, new { index = 1, diffuse = Texture("Rock", Color.gray), normal = Texture("RockN", Color.blue, true) } }
            });

            var layers = Load().terrainLayers;
            Assert.That(Weights(), Is.EqualTo(before));
            Assert.That(layers.Select(AssetDatabase.GetAssetPath).Intersect(new[] { meadow, bare }), Is.Empty);
            Assert.That((layers[0].tileSize, layers[0].metallic), Is.EqualTo((new Vector2(30, 30), 0.5f)), "What was not given comes from the old layer.");
            Assert.That((layers[1].diffuseTexture != null, layers[1].normalMapTexture != null, layers[1].tileSize), Is.EqualTo((true, true, new Vector2(7, 7))));
            Assert.That(new[] { File.ReadAllBytes(meadow), File.ReadAllBytes(bare) }, Is.EqualTo(files), "Another terrain may use these files.");
            var count = Directory.GetFiles(Folder, "*.terrainlayer").Length;

            yield return Ok("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { index = 0, tileSize = 30 }, new { index = 1, normal = "" } } });
            Assert.That(Load().terrainLayers[0], Is.EqualTo(layers[0]), "Nothing changes in it.");
            Assert.That(Load().terrainLayers[1].normalMapTexture, Is.Null);
            yield return Ok("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { index = 0 }, new { index = 1, normal = Folder + "/RockN.png" } } });
            Assert.That(Load().terrainLayers[1], Is.EqualTo(layers[1]), "The file is there already.");
            Assert.That(Directory.GetFiles(Folder, "*.terrainlayer").Length, Is.EqualTo(count + 1));
            Assert.That(Weights(), Is.EqualTo(before));
        }

        [UnityTest]
        public IEnumerator A_layer_that_holds_ground_is_removed_only_when_the_call_says_so()
        {
            yield return Small();
            UserLayers();
            var file = File.ReadAllBytes(Island);
            var layers = new object[] { new { index = 0 } };

            yield return Fails("set_terrain_layers", new { terrain = "/Island", layers }, "layer 1 (Bare) with 50% of the ground");

            Assert.That(Result.Error.Hint, Does.Contain("removePainted").And.Contain("index"));
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
            Assert.That(Halves(), Is.EqualTo((1, 0)));

            yield return Ok("set_terrain_layers", new { terrain = "/Island", layers, removePainted = true });
            Assert.That(Result.Data["warnings"][0].ToString(), Does.Contain("old layer 1 (Bare) had 50%"));

            yield return Ok("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { index = 0 }, new { diffuse = Texture("Sand", Color.yellow) } } });
            yield return Ok("set_terrain_layers", new { terrain = "/Island", layers });
            Assert.That(Load().terrainLayers.Length, Is.EqualTo(1), "A layer without ground goes without a question.");
        }

        [UnityTest]
        public IEnumerator A_layer_that_has_lost_its_file_gets_a_new_one_and_keeps_its_ground()
        {
            yield return Small();
            var (_, bare) = UserLayers();
            AssetDatabase.DeleteAsset(bare);
            Assert.That(Load().terrainLayers[1] == null, Is.True);

            yield return Fails("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { index = 0 }, new { index = 1 } } }, "has lost its file");
            yield return Ok("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { index = 0 }, new { index = 1, diffuse = Texture("Rock", Color.gray) } } });

            Assert.That(Halves(), Is.EqualTo((1, 0)));
        }

        [UnityTest]
        public IEnumerator Layers_that_are_named_wrongly_are_refused()
        {
            yield return Small();
            var (meadow, _) = UserLayers();
            var file = File.ReadAllBytes(Island);

            yield return Fails("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { index = 2 } } }, "'index' must be from 0 to 1");
            yield return Fails("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { index = 0, asset = meadow } } }, "give 'index' or 'asset', not both");
            yield return Fails("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { tileSize = 3 } } }, "needs 'diffuse', 'index' or 'asset'");
            yield return Fails("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { asset = Island } } }, "is not a TerrainLayer");
            yield return Fails("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { index = 0 }, new { asset = meadow }, new { index = 1 } } }, "Layers 0 and 1 are the same layer");

            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
        }

        [UnityTest]
        public IEnumerator Info_tells_the_file_and_the_whole_size_of_a_layer()
        {
            yield return Small();
            var (meadow, bare) = UserLayers();

            yield return Ok("get_terrain_info", new { terrain = "/Island" });

            var layers = Result.Data["layers"];
            Assert.That(layers.Select(l => (string)l["asset"]), Is.EqualTo(new[] { meadow, bare }));
            Assert.That(((float)layers[0]["tileSize"], (float)layers[0]["tileSizeZ"]), Is.EqualTo((10f, 20f)));
        }

        // ----- several terrains with the same data -----

        [UnityTest]
        public IEnumerator Every_tool_that_changes_the_data_names_the_other_terrains_that_show_it()
        {
            yield return Small();
            Object.Instantiate(Find().gameObject).name = "Twin";
            var pine = GameObject.CreatePrimitive(PrimitiveType.Cube);
            PrefabUtility.SaveAsPrefabAsset(pine, Folder + "/Pine.prefab");
            Object.DestroyImmediate(pine);
            var calls = new (string Tool, object Args)[]
            {
                ("get_terrain_info", new { terrain = "/Island" }),
                ("sculpt_terrain", new { terrain = "/Island", operations = new[] { Hill }, seed = 1 }),
                ("set_terrain_layers", new { terrain = "/Island", layers = new[] { new { diffuse = Texture("Grass", Color.green) } } }),
                ("paint_terrain", new { terrain = "/Island", rules = new[] { new { layer = 0 } } }),
                ("scatter_trees", new { terrain = "/Island", prefabs = new[] { new { prefab = Folder + "/Pine.prefab" } }, density = 10 }),
                ("scatter_details", new { terrain = "/Island", prefabOrTexture = Texture("Weed", Color.green) }),
                ("clear_vegetation", new { terrain = "/Island" })
            };

            foreach (var (tool, args) in calls)
            {
                yield return Ok(tool, args);
                Assert.That(Result.Data["warnings"]?.Select(w => (string)w), Has.Some.Contains("/Twin"), tool);
            }

            Object.DestroyImmediate(GameObject.Find("Twin"));
            yield return Ok("paint_terrain", new { terrain = "/Island", rules = new[] { new { layer = 0 } } });
            Assert.That(Result.Data["warnings"], Is.Null);
        }

        // ----- strokes that are still on the graphics card -----

        [UnityTest]
        public IEnumerator A_stroke_of_textures_right_before_the_command_survives_the_command_and_its_undo()
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");
            BrushTexture(40, 40);
            Assert.That(TextureAt(50, 50), Is.EqualTo(0), "Unity reads it back from the graphics card later.");

            yield return PaintRules(new object[] { new { layer = 1 } }, new { x = 0, z = 0, width = 100, length = 200 }, keepExisting: true);
            Assert.That(TextureAt(50, 50), Is.EqualTo(1).Within(0.01f));
            Assert.That(TextureAt(150, 50), Is.EqualTo(0));

            Revert(Result.RequestId);
            Assert.That((TextureAt(50, 50) > 0.9f, TextureAt(20, 150) < 0.1f), Is.EqualTo((true, true)), "The stroke is in the copy, the painting of the command is gone.");
        }

        [UnityTest]
        public IEnumerator A_stroke_during_the_calculation_refuses_the_command_and_stays([Values("textures", "heights")] string what)
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");
            yield return null;

            Start("paint_terrain", new { terrain = "/Island", rules = new object[] { new { layer = 0 } }, seed = 1 });
            Assert.That(Bridge.Results.Last(), Is.SameAs(Result), "It is still calculating.");
            if (what == "textures")
            {
                BrushTexture(40, 40);
            }
            else
            {
                BrushHeight(40, 40, 0.6f);
            }

            yield return Finish();

            Refused("while the command was calculating", ToolErrorCodes.WrongEditorState);
            Assert.That(what == "textures" ? TextureAt(50, 50) : HeightAt(50, 50), Is.GreaterThan(0.55f));
        }

        [UnityTest]
        public IEnumerator A_stroke_of_heights_before_or_during_the_sculpting_is_seen()
        {
            yield return Small();
            BrushHeight(40, 40, 0.6f);
            Assert.That(HeightAt(50, 50), Is.EqualTo(0.25f).Within(0.01f), "Unity reads it back from the graphics card later.");
            var far = new object[] { new { kind = "plateau", center = P(150, 150), radius = 10, height = 50, falloff = 5 } };

            yield return Ok("sculpt_terrain", new { terrain = "/Island", operations = far, seed = 1 });
            Assert.That(HeightAt(50, 50), Is.EqualTo(0.6f).Within(0.01f));

            Start("sculpt_terrain", new { terrain = "/Island", operations = new[] { Hill }, seed = 1 });
            BrushHeight(40, 40, 0.4f);
            yield return Finish();
            Refused("was calculating", ToolErrorCodes.WrongEditorState);
            Assert.That(HeightAt(50, 50), Is.EqualTo(0.4f).Within(0.01f));

            TerrainWriter.BudgetMs = 0;
            TerrainWriter.Written = rows =>
            {
                TerrainWriter.Written = null;
                BrushHeight(150, 20, 0.7f);
            };
            yield return Fails("sculpt_terrain", new { terrain = "/Island", operations = new[] { Hill }, seed = 1 }, "was writing", ToolErrorCodes.WrongEditorState);
            Assert.That(HeightAt(160, 30), Is.EqualTo(0.7f).Within(0.01f));
            Assert.That(HeightAt(100, 100), Is.EqualTo(0.25f).Within(0.01f), "The command is taken back.");
        }

        [UnityTest]
        public IEnumerator A_stroke_of_textures_while_the_heights_are_written_is_saved_and_an_undo_copies_it()
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");
            TerrainWriter.BudgetMs = 0;
            TerrainWriter.Written = rows =>
            {
                TerrainWriter.Written = null;
                BrushTexture(40, 40);
            };

            yield return Ok("sculpt_terrain", new { terrain = "/Island", operations = new[] { Hill }, seed = 1 });

            Assert.That(TextureAt(50, 50), Is.GreaterThan(0.9f));
            Assert.That(Result.Data["warnings"]?.Select(w => (string)w), Has.Some.Contains("saved together with the heights"));
            Assert.That(Revert(Result.RequestId).ReplacedFiles.Count, Is.EqualTo(1));
        }

        // ----- another resolution in the meantime -----

        [UnityTest]
        public IEnumerator Another_resolution_of_a_map_during_the_calculation_is_refused([Values("textures", "grass", "mode")] string what)
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");

            Start("scatter_details", new { terrain = "/Island", prefabOrTexture = Texture("Weed", Color.green), seed = 1 });
            Assert.That(Bridge.Results.Last(), Is.SameAs(Result), "It is still calculating.");
            switch (what)
            {
                case "textures":
                    Load().alphamapResolution = 256;
                    break;
                case "grass":
                    Load().SetDetailResolution(512, 32);
                    break;
                default:
                    Load().SetDetailScatterMode(DetailScatterMode.InstanceCountMode);
                    break;
            }

            yield return Finish();

            Refused("was changed", ToolErrorCodes.WrongEditorState);
            Assert.That(Load().detailPrototypes, Is.Empty);
        }

        // ----- plants on ground that moves -----

        [UnityTest]
        public IEnumerator Trees_and_grass_follow_the_ground_when_it_is_sculpted_and_when_that_is_undone()
        {
            yield return Small();
            var pine = GameObject.CreatePrimitive(PrimitiveType.Cube);
            PrefabUtility.SaveAsPrefabAsset(pine, Folder + "/Pine.prefab");
            Object.DestroyImmediate(pine);
            yield return Ok("scatter_trees", new { terrain = "/Island", prefabs = new[] { new { prefab = Folder + "/Pine.prefab" } }, density = 50, seed = 1 });
            yield return Ok("scatter_details", new { terrain = "/Island", prefabOrTexture = Texture("Weed", Color.green), density = 1, seed = 1 });
            Check(25);

            yield return Ok("sculpt_terrain", new { terrain = "/Island", operations = new[] { Hill }, seed = 1 });
            Check(80);

            Revert(Result.RequestId);
            Check(25);

            void Check(float top)
            {
                var data = Load();
                Assert.That(data.treeInstances.Max(t => t.position.y) * 100, Is.EqualTo(top).Within(6));
                foreach (var tree in data.treeInstances)
                {
                    Assert.That(tree.position.y * 100, Is.EqualTo(data.GetInterpolatedHeight(tree.position.x, tree.position.z)).Within(0.1f));
                }

                // The middle of the terrain, where the hill is.
                var patch = data.detailResolution / data.detailResolutionPerPatch / 2;
                var grass = data.ComputeDetailInstanceTransforms(patch, patch, 0, 1, out _);
                Assert.That(grass, Is.Not.Empty);
                Assert.That(grass.Average(g => g.posY), Is.EqualTo(data.GetInterpolatedHeight(0.5f, 0.5f)).Within(6));
            }
        }

        // ----- helpers -----

        // Two layers that the user has made in the Inspector. The left half of the ground has the second one, which has no texture.
        private static (string Meadow, string Bare) UserLayers()
        {
            var meadow = new TerrainLayer { diffuseTexture = AssetDatabase.LoadAssetAtPath<Texture2D>(Texture("Meadow", Color.green)), tileSize = new Vector2(10, 20), metallic = 0.5f };
            var bare = new TerrainLayer { tileSize = new Vector2(7, 7), specular = Color.red };
            AssetDatabase.CreateAsset(meadow, Folder + "/Meadow.terrainlayer");
            AssetDatabase.CreateAsset(bare, Folder + "/Bare.terrainlayer");
            var data = Load();
            data.terrainLayers = new[] { meadow, bare };
            var resolution = data.alphamapResolution;
            var weights = new float[resolution, resolution, 2];
            for (var row = 0; row < resolution; row++)
            {
                for (var column = 0; column < resolution; column++)
                {
                    weights[row, column, column < resolution / 2 ? 1 : 0] = 1;
                }
            }

            data.SetAlphamaps(0, 0, weights);
            AssetDatabase.SaveAssetIfDirty(data);
            return (Folder + "/Meadow.terrainlayer", Folder + "/Bare.terrainlayer");
        }

        // The layers on the left and on the right half.
        private static (int Left, int Right) Halves()
        {
            var weights = Weights();
            return (Dominant(weights, 50, 100), Dominant(weights, 150, 100));
        }

        // A square of 20 m, as the brush of the editor paints it: on the graphics card, while the button is held.
        private static void BrushTexture(float x, float z)
        {
            var paint = TerrainPaintUtility.BeginPaintTexture(Find(), new Rect(x, z, 20, 20), Load().terrainLayers[1]);
            RenderTexture.active = paint.destinationRenderTexture;
            GL.Clear(false, true, Color.white);
            TerrainPaintUtility.EndPaintTexture(paint, "Brush");
        }

        private static void BrushHeight(float x, float z, float height)
        {
            Find().drawInstanced = true;
            var paint = TerrainPaintUtility.BeginPaintHeightmap(Find(), new Rect(x, z, 20, 20));
            RenderTexture.active = paint.destinationRenderTexture;
            // The map keeps the heights in the lower half of its range.
            GL.Clear(false, true, new Color(height / 2, 0, 0, 0));
            TerrainPaintUtility.EndPaintHeightmap(paint, "Brush");
        }

        private static float TextureAt(float x, float z)
        {
            var resolution = Load().alphamapResolution;
            return Load().GetAlphamaps((int)(x / 200 * resolution), (int)(z / 200 * resolution), 1, 1)[0, 0, 1];
        }

        private static float HeightAt(float x, float z)
        {
            return At((int)(x / 200 * 128), (int)(z / 200 * 128));
        }
    }
}
