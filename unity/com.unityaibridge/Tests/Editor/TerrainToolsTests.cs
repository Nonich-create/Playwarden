using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>The terrain tools go through the real dispatcher and change real assets, so that failures, cancelling and undo are real too.</summary>
    public class TerrainToolsTests
    {
        private const string Folder = "Assets/AiBridgeTerrainTests";
        private const string PrefsKey = "UnityAiBridge.tests.terrain";
        private const string Island = Folder + "/Island.asset";
        private const int TimeoutMs = 60000;

        private DispatcherHarness _bridge;
        private int _number;
        private ResultMessage _result;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeTerrainTests");
            Undo.ClearAll();
            _bridge = new DispatcherHarness(PrefsKey, Candidates(), Path.GetDirectoryName(Application.dataPath), true);
            _number = 0;
            _result = null;
        }

        [TearDown]
        public void TearDown()
        {
            TerrainWriter.Written = null;
            TerrainWriter.BudgetMs = 40;
            RefusedSave.Path = null;
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        [Test]
        public void Tools_have_the_levels_and_modes_of_their_work()
        {
            var tools = Candidates().ToDictionary(c => c.Item2.Name, c => c.Item2);

            Assert.That(tools.Keys, Is.EquivalentTo(new[] { "create_terrain", "sculpt_terrain" }));
            Assert.That(tools.Values.Select(t => (t.Access, t.Modes, t.Category)), Is.All.EqualTo((AccessLevel.AssetWrite, ToolModes.Edit, "Terrain")));
            Assert.That(tools["create_terrain"].UsesUndo, Is.True, "The object in the scene.");
            Assert.That(tools["sculpt_terrain"].UsesUndo, Is.False, "With a group of Undo a step of the user in the meantime would forbid to bring the file back.");
        }

        [Test]
        public void Operations_are_described_to_the_agent_with_what_they_take()
        {
            var schema = _bridge.Invoker.Find("sculpt_terrain").ToDescriptor().InputSchema;

            var operation = schema["properties"]["operations"]["items"];
            Assert.That(operation["properties"]["kind"]["enum"].Values<string>(), Is.EqualTo(new[] { "Noise", "Mountain", "Valley", "Plateau", "Flatten", "Smooth", "Terrace" }));
            Assert.That(operation["required"].Values<string>(), Is.EqualTo(new[] { "kind" }));
            Assert.That(schema["properties"]["base"]["enum"].Values<string>(), Is.EqualTo(new[] { "Current", "Flat" }));
            Assert.That(schema["required"].Values<string>(), Is.EquivalentTo(new[] { "terrain", "operations" }));
        }

        // ----- create_terrain -----

        [UnityTest]
        public IEnumerator New_terrain_is_flat_with_its_ground_at_height_0_and_is_whole_on_the_disk()
        {
            yield return Ok("create_terrain", new { path = Island });

            var data = _result.Data;
            Assert.That((string)data["path"], Is.EqualTo("/Island"));
            Assert.That((string)data["asset"]["path"], Is.EqualTo(Island));
            Assert.That(((float)data["groundHeight"], (float)data["lowestHeight"], (float)data["highestHeight"]), Is.EqualTo((0f, -150f, 450f)));
            Assert.That((float)data["sampleSpacing"], Is.EqualTo(1000f / 512).Within(0.001f));
            var terrain = Find();
            Assert.That(terrain.terrainData, Is.SameAs(Load()));
            Assert.That(terrain.terrainData.heightmapResolution, Is.EqualTo(513));
            Assert.That(terrain.terrainData.size, Is.EqualTo(new Vector3(1000, 600, 1000)));
            Assert.That(terrain.transform.position, Is.EqualTo(new Vector3(0, -150, 0)));
            Assert.That(World(terrain, 10, 990), Is.EqualTo(0f).Within(0.02f));
            Assert.That(terrain.materialTemplate, Is.Not.Null);
            Assert.That(terrain.gameObject.scene.isDirty, Is.True);
            Physics.SyncTransforms();
            Assert.That(Physics.Raycast(new Vector3(500, 100, 500), Vector3.down, out var hit, 1000), Is.True, "It has a collider.");
            Assert.That(hit.point.y, Is.EqualTo(0f).Within(0.02f));

            AssetDatabase.ImportAsset(Island, ImportAssetOptions.ForceUpdate);
            Assert.That(Load().GetHeight(100, 100), Is.EqualTo(150f).Within(0.02f));
        }

        [UnityTest]
        public IEnumerator Terrain_gets_the_given_size_place_and_ground()
        {
            foreach (var resolution in new[] { 33, 65, 129, 257 })
            {
                yield return Ok("create_terrain", new
                {
                    path = $"{Folder}/T{resolution}.asset", size = V(200, 50, 300), heightmapResolution = resolution, position = V(-100, 10, 20), baseHeight = 5
                });

                var terrain = Find("T" + resolution);
                Assert.That(terrain.terrainData.heightmapResolution, Is.EqualTo(resolution));
                Assert.That(terrain.terrainData.size, Is.EqualTo(new Vector3(200, 50, 300)));
                Assert.That(terrain.transform.position, Is.EqualTo(new Vector3(-100, 10, 20)));
                Assert.That((float)_result.Data["groundHeight"], Is.EqualTo(15f));
                Assert.That(World(terrain, 0, 100), Is.EqualTo(15f).Within(0.01f));
            }
        }

        [UnityTest]
        public IEnumerator Undo_of_a_new_terrain_takes_the_object_and_the_file()
        {
            yield return Ok("create_terrain", new { path = Island });

            Revert(_result.RequestId);

            Assert.That(Object.FindObjectsByType<Terrain>(FindObjectsSortMode.None), Is.Empty);
            Assert.That(File.Exists(Island) || File.Exists(Island + ".meta") || AssetDatabase.AssetPathExists(Island), Is.False);
        }

        [UnityTest]
        public IEnumerator Wrong_new_terrain_is_refused_and_leaves_nothing()
        {
            yield return Fails("create_terrain", new { path = Island, heightmapResolution = 512 }, "'heightmapResolution' must be one of 33, 65, 129, 257, 513, 1025, 2049, got 512");
            yield return Fails("create_terrain", new { path = Island, heightmapResolution = 4097 }, "got 4097");
            yield return Fails("create_terrain", new { path = Island, size = V(0, 100, 100) }, "'size' must be");
            yield return Fails("create_terrain", new { path = Island, size = V(100, 100, 100), baseHeight = 101 }, "'baseHeight' must be from 0 to 100");
            yield return Fails("create_terrain", new { path = Island, position = V(0, 2e6f, 0) }, "'position' must be");
            yield return Fails("create_terrain", new { path = Folder + "/Island.terrain" }, "must have the extension '.asset'");
            yield return Fails("create_terrain", new { path = Folder + "/None/Island.asset" }, "does not exist");

            Assert.That(AssetDatabase.FindAssets("", new[] { Folder }), Is.Empty);
            Assert.That(Object.FindObjectsByType<Terrain>(FindObjectsSortMode.None), Is.Empty);
            Assert.That(Resources.FindObjectsOfTypeAll<TerrainData>().Where(d => !EditorUtility.IsPersistent(d)), Is.Empty);
        }

        [UnityTest]
        public IEnumerator Taken_path_is_refused_and_its_asset_stays()
        {
            AssetDatabase.CreateAsset(new Material(Shader.Find("Standard")), Island);

            yield return Fails("create_terrain", new { path = Island }, "already exists", ToolErrorCodes.AssetExists);

            Assert.That(AssetDatabase.LoadMainAssetAtPath(Island), Is.InstanceOf<Material>());
            Assert.That(Object.FindObjectsByType<Terrain>(FindObjectsSortMode.None), Is.Empty);
        }

        [Test]
        public void Project_without_the_modules_of_terrains_is_refused()
        {
            Assert.That(() => TerrainAccess.RequireModules(), Throws.Nothing);
            var error = Assert.Throws<ToolException>(() => TerrainAccess.RequireModules(m => m != "com.unity.modules.terrainphysics"));
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(error.Message, Does.Contain("does not include com.unity.modules.terrainphysics"));
            Assert.That(() => TerrainAccess.RequireModules(_ => false), Throws.InstanceOf<ToolException>().With.Message.Contains("com.unity.modules.terrain and com.unity.modules.terrainphysics"));

            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(TerrainWriter).Assembly);
            Assert.That(package.dependencies.Select(d => d.name), Is.SupersetOf(new[] { "com.unity.modules.terrain", "com.unity.modules.terrainphysics" }));
        }

        // ----- the shape -----

        [UnityTest]
        public IEnumerator One_call_builds_a_mountain_a_valley_and_a_flat_site_on_new_ground()
        {
            yield return Ok("create_terrain", new { path = Island });

            yield return Ok("sculpt_terrain", new { terrain = "/Island", operations = Landscape(), seed = 7 });

            var data = _result.Data;
            var terrain = Find();
            Assert.That((int)data["seed"], Is.EqualTo(7));
            Assert.That(((int)data["clampedLow"], (int)data["clampedHigh"]), Is.EqualTo((0, 0)), "The valley fits under the ground of a new terrain.");
            Assert.That(data["warnings"], Is.Null);
            Assert.That((int)data["samples"], Is.EqualTo(513 * 513));
            Assert.That(World(terrain, 300, 650), Is.InRange(230f, 260f), "The peak.");
            Assert.That(World(terrain, 600, 150), Is.InRange(-70f, -45f), "The bottom of the valley.");
            for (var x = 700; x <= 850; x += 25)
            {
                for (var z = 600; z <= 750; z += 25)
                {
                    Assert.That(World(terrain, x, z), Is.EqualTo(20f).Within(0.02f), $"The site at {x}, {z}.");
                }
            }

            Assert.That((float)data["maxHeight"], Is.EqualTo(All(terrain).Max() * 600 - 150).Within(0.05f));
            Assert.That((float)data["minHeight"], Is.EqualTo(All(terrain).Min() * 600 - 150).Within(0.05f));
            Assert.That(Physics.Raycast(new Vector3(775, 1000, 675), Vector3.down, out var hit, 2000), Is.True);
            Assert.That(hit.point.y, Is.EqualTo(20f).Within(0.02f), "The collider has the new relief.");

            Assert.That(EditorUtility.IsDirty(terrain.terrainData), Is.False, "It is saved.");
            var saved = All(terrain);
            AssetDatabase.ImportAsset(Island, ImportAssetOptions.ForceUpdate);
            Assert.That(All(Find()), Is.EqualTo(saved));
        }

        [UnityTest]
        public IEnumerator The_same_seed_on_flat_ground_gives_the_same_relief_whatever_was_there()
        {
            yield return Small();
            yield return Sculpt(Hills(), seed: 5, flat: true);
            var first = All(Find());

            yield return Sculpt(Hills(), seed: 5);
            Assert.That(All(Find()).SequenceEqual(first), Is.False, "On the present ground the hills add up.");

            yield return Sculpt(Hills(), seed: 5, flat: true);
            Assert.That(All(Find()), Is.EqualTo(first));

            yield return Sculpt(Hills(), seed: 6, flat: true);
            Assert.That(All(Find()).SequenceEqual(first), Is.False);
        }

        [UnityTest]
        public IEnumerator A_seed_that_was_not_given_is_told_and_repeats_the_relief()
        {
            yield return Small();
            yield return Ok("sculpt_terrain", new { terrain = "/Island", operations = Hills(), @base = "flat" });
            var seed = (int)_result.Data["seed"];
            var first = All(Find());

            yield return Ok("sculpt_terrain", new { terrain = "/Island", operations = Hills(), @base = "flat" });
            Assert.That((int)_result.Data["seed"], Is.Not.EqualTo(seed));
            Assert.That(All(Find()).SequenceEqual(first), Is.False);

            yield return Sculpt(Hills(), seed, true);
            Assert.That(All(Find()), Is.EqualTo(first));
        }

        [UnityTest]
        public IEnumerator Base_height_decides_how_deep_a_valley_can_be()
        {
            yield return Small();
            var valley = new object[] { new { kind = "valley", points = new[] { P(0, 100), P(200, 100) }, width = 80, depth = 30 } };

            yield return Ok("sculpt_terrain", new { terrain = "/Island", operations = valley, @base = "flat", baseHeight = 10 });
            Assert.That((int)_result.Data["clampedLow"], Is.GreaterThan(100));
            Assert.That(_result.Data["warnings"].Single().Value<string>(), Does.Contain("cut off at the bottom of the terrain, at height 0"));
            Assert.That(World(Find(), 100, 100), Is.EqualTo(0f));
            Assert.That(World(Find(), 100, 10), Is.EqualTo(10f).Within(0.01f));

            yield return Ok("sculpt_terrain", new { terrain = "/Island", operations = valley, @base = "flat", baseHeight = 40 });
            Assert.That((int)_result.Data["clampedLow"], Is.Zero);
            Assert.That(World(Find(), 100, 100), Is.EqualTo(10f).Within(0.01f));

            yield return Ok("sculpt_terrain", new { terrain = "/Island", operations = new object[] { new { kind = "mountain", center = P(100, 100), radius = 50, height = 500 } } });
            Assert.That((int)_result.Data["clampedHigh"], Is.GreaterThan(0));
            Assert.That(_result.Data["warnings"].Single().Value<string>(), Does.Contain("at height 100"));
        }

        [UnityTest]
        public IEnumerator Nothing_outside_of_the_region_changes()
        {
            yield return Small();
            yield return Sculpt(Hills(), seed: 1);
            var before = Find().terrainData.GetHeights(0, 0, 129, 129);

            yield return Ok("sculpt_terrain", new
            {
                terrain = "/Island", operations = Hills().Append(new { kind = "smooth", iterations = 3 }), seed = 2, @base = "flat", region = new { x = 50, z = 100, width = 50, length = 500 }
            });

            var region = _result.Data["region"];
            Assert.That(((float)region["x"], (float)region["z"], (float)region["width"], (float)region["length"]), Is.EqualTo((50f, 100f, 50f, 100f)), "It ends where the terrain ends.");
            var after = Find().terrainData.GetHeights(0, 0, 129, 129);
            for (var row = 0; row < 129; row++)
            {
                for (var column = 0; column < 129; column++)
                {
                    var inside = column >= 32 && column <= 64 && row >= 64;
                    if (!inside)
                    {
                        Assert.That(after[row, column], Is.EqualTo(before[row, column]), $"row {row}, column {column}");
                    }
                }
            }

            Assert.That(after[100, 50], Is.Not.EqualTo(before[100, 50]));
        }

        [UnityTest]
        public IEnumerator Operation_without_an_effect_is_told()
        {
            yield return Small();

            yield return Ok("sculpt_terrain", new
            {
                terrain = "/Island", operations = new object[] { new { kind = "noise", scale = 50, amplitude = 5 }, new { kind = "mountain", center = P(1000, 1000), radius = 50, height = 20 } }
            });

            Assert.That(_result.Data["warnings"].Single().Value<string>(), Does.StartWith("Operation 2 (mountain) changed nothing"));
        }

        [UnityTest]
        public IEnumerator Wrong_call_is_refused_before_anything_changes()
        {
            yield return Small();
            new GameObject("Empty");
            var loose = Terrain.CreateTerrainGameObject(new TerrainData { heightmapResolution = 33 });
            loose.name = "Loose";
            var none = new GameObject("None").AddComponent<Terrain>();
            var noise = new object[] { new { kind = "noise", scale = 50, amplitude = 5 } };
            var before = File.ReadAllBytes(Island);

            yield return Fails("sculpt_terrain", new { terrain = "/Empty", operations = noise }, "an object without a Terrain component");
            Assert.That(_result.Error.Hint, Does.Contain("/Island"));
            yield return Fails("sculpt_terrain", new { terrain = Island, operations = noise }, "is a TerrainData, not a terrain");
            yield return Fails("sculpt_terrain", new { terrain = "/Loose", operations = noise }, "is not in an asset file");
            yield return Fails("sculpt_terrain", new { terrain = "/None", operations = noise }, "has no terrain data");
            yield return Fails("sculpt_terrain", new { terrain = "/Island", operations = new object[0] }, "got 0");
            yield return Fails("sculpt_terrain", new { terrain = "/Island", operations = new object[] { new { kind = "terrace" } } }, "'steps' is missing");
            yield return Fails("sculpt_terrain", new { terrain = "/Island", operations = noise, baseHeight = 5 }, "only for base Flat");
            yield return Fails("sculpt_terrain", new { terrain = "/Island", operations = noise, @base = "flat", baseHeight = 500 }, "'baseHeight' must be from 0 to 100");
            yield return Fails("sculpt_terrain", new { terrain = "/Island", operations = noise, region = new { x = 900, z = 0, width = 10, length = 10 } }, "No height sample");
            File.SetAttributes(Island, FileAttributes.ReadOnly);
            try
            {
                yield return Fails("sculpt_terrain", new { terrain = "/Island", operations = noise }, "read-only on the disk", ToolErrorCodes.ToolFailed);
            }
            finally
            {
                File.SetAttributes(Island, FileAttributes.Normal);
            }

            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(before));
            Assert.That(EditorUtility.IsDirty(Load()), Is.False);
            Assert.That(none.terrainData, Is.Null);
        }

        // ----- undo -----

        [UnityTest]
        public IEnumerator Undo_takes_back_the_last_of_two_changes_and_then_the_first()
        {
            yield return Small();
            var flat = All(Find());
            yield return Sculpt(Hills(), seed: 1);
            var first = All(Find());
            var firstId = _result.RequestId;
            yield return Sculpt(Hills(), seed: 2);
            Assert.That(All(Find()).SequenceEqual(first), Is.False);

            Revert(_result.RequestId);
            Assert.That(All(Find()), Is.EqualTo(first));
            Assert.That(EditorUtility.IsDirty(Load()), Is.False);

            Revert(firstId);
            Assert.That(All(Find()), Is.EqualTo(flat));
        }

        [UnityTest]
        public IEnumerator After_an_undo_the_open_terrain_looks_collides_and_measures_as_before()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                Assert.Ignore("The editor runs without graphics.");
            }

            yield return Small();
            new GameObject("Sun") { transform = { rotation = Quaternion.Euler(40, 30, 0) } }.AddComponent<Light>().type = LightType.Directional;
            yield return Sculpt(Hills(), seed: 1);
            var before = Picture();

            yield return Sculpt(Hills(), seed: 2);
            Assert.That(Difference(before, Picture()), Is.GreaterThan(5), "The other relief looks different.");
            Revert(_result.RequestId);

            Assert.That(Difference(before, Picture()), Is.LessThan(0.5));
            var terrain = Find();
            Assert.That(Physics.Raycast(new Vector3(100, 1000, 100), Vector3.down, out var hit, 2000), Is.True);
            Assert.That(hit.point.y, Is.EqualTo(World(terrain, 100, 100)).Within(0.02f));
        }

        [UnityTest]
        public IEnumerator Painting_that_was_not_saved_before_the_command_survives_the_command_and_its_undo()
        {
            yield return Small();
            var painted = Paint(5, 5, 0.75f);
            Assert.That(EditorUtility.IsDirty(Load()), Is.True);

            yield return Ok("sculpt_terrain", new { terrain = "/Island", operations = Hills(), seed = 1, region = new { x = 100, z = 100, width = 50, length = 50 } });
            Assert.That(At(5, 5), Is.EqualTo(painted));

            Revert(_result.RequestId);
            Assert.That(At(5, 5), Is.EqualTo(painted));
            Assert.That(At(70, 70), Is.EqualTo(At(0, 0)), "The hills are gone.");
        }

        [UnityTest]
        public IEnumerator History_tells_the_file_and_the_heights()
        {
            yield return Small();
            yield return Sculpt(new object[] { new { kind = "mountain", center = P(100, 100), radius = 50, height = 30, roughness = 0 } });
            var id = _result.RequestId;
            _bridge.Update(4);

            var entry = JObject.FromObject(_bridge.Entry(id));

            Assert.That(entry.ToString(), Does.Contain(Island).And.Contain("\"/Island\"").And.Contain("heights 25 to 25 m -> heights 25 to 55 m"));
        }

        // ----- somebody else in the meantime -----

        [UnityTest]
        public IEnumerator Painting_during_the_calculation_refuses_the_command_and_stays()
        {
            yield return Small();
            var before = All(Find());
            var file = File.ReadAllBytes(Island);

            Start("sculpt_terrain", new { terrain = "/Island", operations = Hills(), seed = 1 });
            Assert.That(_bridge.Results.Last(), Is.SameAs(_result), "It is still calculating.");
            var painted = Paint(5, 5, 0.75f);
            yield return Finish();

            Refused("were changed in the editor, such as by the user with a brush, while the command was calculating. Nothing was changed, and the change is kept.", ToolErrorCodes.WrongEditorState);
            Assert.That(At(5, 5), Is.EqualTo(painted));
            Assert.That(All(Find()).Zip(before, (a, b) => a != b).Count(d => d), Is.EqualTo(1));
            Assert.That(EditorUtility.IsDirty(Load()), Is.True, "It is still unsaved work of the user.");
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
        }

        [UnityTest]
        public IEnumerator Work_that_the_user_saves_during_the_calculation_stays_in_the_file()
        {
            yield return Small();

            Start("sculpt_terrain", new { terrain = "/Island", operations = Hills(), seed = 1 });
            var painted = Paint(5, 5, 0.75f);
            AssetDatabase.SaveAssets();
            var file = File.ReadAllBytes(Island);
            yield return Finish();

            Refused("was calculating", ToolErrorCodes.WrongEditorState);
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
            Assert.That(At(5, 5), Is.EqualTo(painted));
        }

        [UnityTest]
        public IEnumerator Painting_while_the_heights_are_written_takes_the_command_back_and_stays([Values(10, 100)] int row)
        {
            yield return Small();
            yield return Sculpt(Hills(), seed: 3);
            var before = All(Find());
            var file = File.ReadAllBytes(Island);
            var stroke = 0f;
            TerrainWriter.BudgetMs = 0;
            TerrainWriter.Written = rows =>
            {
                if (rows == 64)
                {
                    // A brush adds to what is there: row 10 has the new relief already, row 100 has the old one.
                    var was = At(20, row);
                    stroke = Paint(20, row, was + 0.1f) - was;
                }
            };

            yield return Fails("sculpt_terrain", new { terrain = "/Island", operations = Hills(), seed = 4 }, "while the command was writing. The command is taken back", ToolErrorCodes.WrongEditorState);

            var after = All(Find());
            Assert.That(after[row * 129 + 20], Is.EqualTo(before[row * 129 + 20] + stroke).Within(0.0001f), "The stroke is on the old relief.");
            Assert.That(after.Where((h, i) => h != before[i]).Count(), Is.EqualTo(1), "Everything else is as before.");
            Assert.That(EditorUtility.IsDirty(Load()), Is.True);
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
        }

        [UnityTest]
        public IEnumerator Painting_after_the_last_part_is_noticed_too()
        {
            yield return Small();
            var before = All(Find());
            TerrainWriter.BudgetMs = 0;
            TerrainWriter.Written = rows =>
            {
                if (rows == 129)
                {
                    Paint(20, 10, At(20, 10) + 0.1f);
                }
            };

            yield return Fails("sculpt_terrain", new { terrain = "/Island", operations = Hills(), seed = 4 }, "was writing", ToolErrorCodes.WrongEditorState);

            Assert.That(All(Find()).Where((h, i) => h != before[i]).Count(), Is.EqualTo(1));
        }

        [UnityTest]
        public IEnumerator Undo_of_the_user_while_the_heights_are_written_stays_what_it_is()
        {
            yield return Small();
            var flat = All(Find());
            Undo.RegisterCompleteObjectUndo(Load(), "Raise");
            Paint(20, 10, 0.8f);
            Undo.IncrementCurrentGroup();
            TerrainWriter.BudgetMs = 0;
            TerrainWriter.Written = rows =>
            {
                if (rows == 64)
                {
                    Undo.PerformUndo();
                }
            };

            yield return Fails("sculpt_terrain", new { terrain = "/Island", operations = Hills(), seed = 4 }, "was writing", ToolErrorCodes.WrongEditorState);

            Assert.That(All(Find()).Zip(flat, (a, b) => Math.Abs(a - b)).Max(), Is.LessThan(0.0001f), "His stroke is undone, and nothing of the command is left.");
        }

        [UnityTest]
        public IEnumerator Textures_painted_while_the_heights_are_written_are_kept_and_an_undo_copies_them()
        {
            yield return Small();
            var layer = new TerrainLayer();
            AssetDatabase.CreateAsset(layer, Folder + "/Rock.terrainlayer");
            TerrainWriter.BudgetMs = 0;
            TerrainWriter.Written = rows =>
            {
                if (rows == 64)
                {
                    Load().terrainLayers = new[] { layer };
                    EditorUtility.SetDirty(Load());
                }
            };

            yield return Sculpt(Hills(), seed: 4);

            Assert.That(_result.Data["warnings"].Single().Value<string>(), Does.Contain("changed in the editor at the same time"));
            Assert.That(Load().terrainLayers, Is.EqualTo(new[] { layer }));
            Assert.That(EditorUtility.IsDirty(Load()), Is.False);
            var file = File.ReadAllBytes(Island);

            var report = Revert(_result.RequestId);

            Assert.That(Load().terrainLayers, Is.Empty);
            Assert.That(report.ReplacedFiles.Single().Path, Is.EqualTo(Island));
            Assert.That(File.ReadAllBytes(report.ReplacedFiles.Single().KeptIn), Is.EqualTo(file), "The work of the user is in the copy.");
        }

        [UnityTest]
        public IEnumerator Terrain_that_is_moved_or_closed_during_the_calculation_is_refused()
        {
            yield return Small();
            var before = File.ReadAllBytes(Island);

            Start("sculpt_terrain", new { terrain = "/Island", operations = Hills() });
            Find().transform.position += Vector3.right;
            yield return Finish();
            Refused("it was moved", ToolErrorCodes.WrongEditorState);

            Start("sculpt_terrain", new { terrain = "/Island", operations = Hills() });
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            yield return Finish();
            Refused("its scene was closed", ToolErrorCodes.WrongEditorState);

            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(before));
        }

        // ----- cancelling and failing -----

        [UnityTest]
        public IEnumerator Cancelling_in_the_middle_of_the_writing_brings_the_old_relief_back()
        {
            yield return Small();
            yield return Sculpt(Hills(), seed: 3);
            var before = All(Find());
            var file = File.ReadAllBytes(Island);
            var half = false;
            var locks = ReloadLocks();
            TerrainWriter.BudgetMs = 0;
            TerrainWriter.Written = rows =>
            {
                half = !All(Find()).SequenceEqual(before);
                // The user saves the project at the worst moment.
                AssetDatabase.SaveAssets();
                Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file), "Nobody saves a half-written relief.");
                _bridge.Dispatcher.Cancel("r" + _number);
            };

            yield return Fails("sculpt_terrain", new { terrain = "/Island", operations = Hills(), seed = 4 }, "was cancelled", ErrorCodes.Cancelled);

            Assert.That(half, Is.True, "Something was written.");
            Assert.That(All(Find()), Is.EqualTo(before));
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
            Assert.That(EditorUtility.IsDirty(Load()), Is.False, "Nothing is left that would pass for work of the user.");

            Assert.That(ReloadLocks(), Is.EqualTo(locks));

            TerrainWriter.Written = null;
            yield return Sculpt(Hills(), seed: 4);
            Assert.That(All(Find()).SequenceEqual(before), Is.False, "The next command works.");
            Assert.That(ReloadLocks(), Is.EqualTo(locks));
        }

        [UnityTest]
        public IEnumerator Cancelling_the_calculation_changes_nothing()
        {
            yield return Small();
            var file = File.ReadAllBytes(Island);

            Start("sculpt_terrain", new { terrain = "/Island", operations = Enumerable.Repeat(new { kind = "smooth", iterations = 50 }, 50) });
            _bridge.Dispatcher.Cancel("r" + _number);
            yield return Finish();

            Refused("was cancelled", ErrorCodes.Cancelled);
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
            Assert.That(EditorUtility.IsDirty(Load()), Is.False);
        }

        [UnityTest]
        public IEnumerator Refused_save_brings_the_old_relief_back()
        {
            yield return Small();
            var before = All(Find());
            var file = File.ReadAllBytes(Island);
            RefusedSave.Path = Island;

            yield return Fails("sculpt_terrain", new { terrain = "/Island", operations = Hills() }, "Unity could not save", ToolErrorCodes.ToolFailed);

            RefusedSave.Path = null;
            Assert.That(All(Find()), Is.EqualTo(before));
            Assert.That(EditorUtility.IsDirty(Load()), Is.False);
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
        }

        [UnityTest]
        public IEnumerator Work_that_cannot_be_saved_before_the_command_refuses_it_and_stays()
        {
            yield return Small();
            var painted = Paint(5, 5, 0.75f);
            RefusedSave.Path = Island;

            yield return Fails("sculpt_terrain", new { terrain = "/Island", operations = Hills() }, "are not saved", ToolErrorCodes.WrongEditorState);

            Assert.That(At(5, 5), Is.EqualTo(painted));
            Assert.That(At(70, 70), Is.EqualTo(At(0, 0)));
            Assert.That(EditorUtility.IsDirty(Load()), Is.True);
        }

        [UnityTest]
        public IEnumerator Reload_of_the_scripts_is_held_up_and_one_that_comes_all_the_same_finds_the_old_relief()
        {
            yield return Small();
            var before = All(Find());
            var locks = ReloadLocks();
            int during = 0, afterwards = 0;
            float[] atReload = null;
            var called = 0;
            TerrainWriter.BudgetMs = 0;
            TerrainWriter.Written = rows =>
            {
                called++;
                during = ReloadLocks();
                // As Unity does right before it unloads the domain, but only for the writer.
                foreach (var handler in Handlers().Where(h => h.Target is TerrainWriter))
                {
                    handler();
                }

                atReload = All(Find());
                afterwards = ReloadLocks();
            };

            yield return Fails("sculpt_terrain", new { terrain = "/Island", operations = Hills() }, "begun to reload scripts while the heights were being written", ToolErrorCodes.WrongEditorState);

            Assert.That((during, afterwards, ReloadLocks()), Is.EqualTo((locks + 1, locks, locks)), "Held up while it writes; the next domain must not inherit the lock.");
            Assert.That(called, Is.EqualTo(1), "Nothing is written after that.");
            Assert.That(atReload, Is.EqualTo(before));
            Assert.That(All(Find()), Is.EqualTo(before));
            Assert.That(Handlers().Any(h => h.Target is TerrainWriter), Is.False);
        }

        [UnityTest]
        public IEnumerator Reload_right_after_the_save_leaves_the_new_relief()
        {
            yield return Small();
            var before = All(Find());
            var file = File.ReadAllBytes(Island);
            TerrainWriter.BudgetMs = 0;

            Start("sculpt_terrain", new { terrain = "/Island", operations = Hills(), seed = 1 });
            var watch = Stopwatch.StartNew();
            while (File.ReadAllBytes(Island).SequenceEqual(file))
            {
                Assert.That(watch.ElapsedMilliseconds, Is.LessThan(TimeoutMs), "Nothing is saved.");
                yield return null;
            }

            var written = All(Find());
            var writers = Handlers().Where(h => h.Target is TerrainWriter).ToList();
            Assert.That(writers, Has.Count.EqualTo(1), "The writer waits for one more update.");
            writers[0]();
            yield return Finish();

            Assert.That(_result.Ok, Is.True, _result.Error?.Message);
            Assert.That(All(Find()), Is.EqualTo(written));
            Assert.That(written.SequenceEqual(before), Is.False);
            Assert.That(EditorUtility.IsDirty(Load()), Is.False, "The memory is as the file.");
        }

        // ----- the editor stays alive -----

        [UnityTest]
        [Explicit("Tells how long the largest map holds the editor. The time depends on the machine.")]
        public IEnumerator Largest_map_does_not_hold_the_editor()
        {
            yield return Ok("create_terrain", new { path = Island, heightmapResolution = 2049 });
            for (var i = 0; i < 4; i++)
            {
                yield return null;
                _bridge.Update();
            }

            var longest = 0L;
            var updates = 0;
            var watch = Stopwatch.StartNew();
            void Tick()
            {
                longest = Math.Max(longest, watch.ElapsedMilliseconds);
                updates++;
                watch.Restart();
            }

            EditorApplication.update += Tick;
            try
            {
                yield return Ok("sculpt_terrain", new { terrain = "/Island", operations = Landscape(), seed = 7 });
                for (var i = 0; i < 4; i++)
                {
                    yield return null;
                    _bridge.Update();
                }

                yield return null;
            }
            finally
            {
                EditorApplication.update -= Tick;
            }

            Console.WriteLine($"Terrain 2049: calculated in {_result.Data["calculationMs"]} ms, written in {_result.Data["writeMs"]} ms, {updates} updates, the longest pause {longest} ms.");
            Assert.That(longest, Is.LessThan(500));
        }

        // ----- helpers -----

        // Refuses to save a file, as a version control system may do.
        private sealed class RefusedSave : AssetModificationProcessor
        {
            public static string Path { get; set; }

            private static string[] OnWillSaveAssets(string[] paths)
            {
                return paths.Where(p => p != Path).ToArray();
            }
        }

        private static object[] Landscape()
        {
            return new object[]
            {
                new { kind = "noise", scale = 250, amplitude = 12, octaves = 5 },
                new { kind = "mountain", center = P(300, 650), radius = 280, height = 250, roughness = 0.6 },
                new { kind = "valley", points = new[] { P(0, 250), P(350, 200), P(600, 150), P(1000, 220) }, width = 180, depth = 60 },
                new { kind = "smooth", strength = 0.4, iterations = 2 },
                new { kind = "flatten", rect = new { x = 700, z = 600, width = 150, length = 150 }, height = 20, falloff = 60 }
            };
        }

        private static object[] Hills()
        {
            return new object[] { new { kind = "noise", scale = 60, amplitude = 10 }, new { kind = "mountain", center = P(60, 60), radius = 50, height = 30 } };
        }

        private static object P(float x, float z)
        {
            return new { x, z };
        }

        private static object V(float x, float y, float z)
        {
            return new { x, y, z };
        }

        // 200 x 100 x 200 m, 129 samples, the bottom at 0 and the ground at 25.
        private IEnumerator Small()
        {
            return Ok("create_terrain", new { path = Island, size = V(200, 100, 200), heightmapResolution = 129, position = V(0, 0, 0) });
        }

        private IEnumerator Sculpt(object[] operations, int seed = 0, bool flat = false)
        {
            return Ok("sculpt_terrain", new { terrain = "/Island", operations, seed, @base = flat ? "flat" : "current" });
        }

        private static TerrainData Load()
        {
            return AssetDatabase.LoadAssetAtPath<TerrainData>(Island);
        }

        private static Terrain Find(string name = "Island")
        {
            return GameObject.Find(name).GetComponent<Terrain>();
        }

        private static float World(Terrain terrain, float x, float z)
        {
            return terrain.SampleHeight(new Vector3(x, 0, z)) + terrain.transform.position.y;
        }

        private static float[] All(Terrain terrain)
        {
            var resolution = terrain.terrainData.heightmapResolution;
            return terrain.terrainData.GetHeights(0, 0, resolution, resolution).Cast<float>().ToArray();
        }

        private static float At(int column, int row)
        {
            return Load().GetHeights(column, row, 1, 1)[0, 0];
        }

        // As a brush of the user with the size of one sample. Gives what Unity has made of the height.
        private static float Paint(int column, int row, float height)
        {
            Load().SetHeights(column, row, new[,] { { height } });
            return At(column, row);
        }

        private static Color32[] Picture()
        {
            return SceneRenderer.WithCamera(camera =>
            {
                SceneRenderer.Frame(camera, SceneRenderer.BoundsOf(Find().gameObject).Value, 30, 40, 1, false);
                var picture = SceneRenderer.Capture(camera, 200, 200);
                var pixels = picture.GetPixels32();
                Object.DestroyImmediate(picture);
                return pixels;
            });
        }

        private static double Difference(Color32[] a, Color32[] b)
        {
            return a.Zip(b, (x, y) => Math.Abs(x.r - y.r) + Math.Abs(x.g - y.g) + Math.Abs(x.b - y.b)).Average();
        }

        // How many locks hold the reload of the scripts; the test runner has one itself. The editor does nothing until they are all back.
        private static int ReloadLocks()
        {
            var canReload = (Func<bool>)typeof(EditorApplication)
                .GetMethod("CanReloadAssemblies", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, null, Type.EmptyTypes, null)!.CreateDelegate(typeof(Func<bool>));
            var locks = 0;
            while (!canReload() && locks < 100)
            {
                EditorApplication.UnlockReloadAssemblies();
                locks++;
            }

            for (var i = 0; i < locks; i++)
            {
                EditorApplication.LockReloadAssemblies();
            }

            return locks;
        }

        // Who is called before a reload. Unity keeps the handlers in private structs, one within the other.
        private static List<AssemblyReloadEvents.AssemblyReloadCallback> Handlers()
        {
            var found = new List<AssemblyReloadEvents.AssemblyReloadCallback>();
            var field = typeof(AssemblyReloadEvents).GetField("m_BeforeAssemblyReloadEvent", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null, "This version of Unity keeps the handlers in another place.");
            Collect(field!.GetValue(null), 0);
            return found;

            void Collect(object holder, int depth)
            {
                if (holder is AssemblyReloadEvents.AssemblyReloadCallback callback)
                {
                    found.Add(callback);
                }
                else if (holder is IEnumerable items && !(holder is string))
                {
                    foreach (var item in items)
                    {
                        Collect(item, depth + 1);
                    }
                }
                else if (holder != null && !(holder is Delegate) && depth < 6 && !holder.GetType().IsPrimitive && !(holder is string))
                {
                    foreach (var part in holder.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
                    {
                        Collect(part.GetValue(holder), depth + 1);
                    }
                }
            }
        }

        private static List<(MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(TerrainTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        // Until the tool gives the editor back.
        private void Start(string tool, object args)
        {
            _result = _bridge.Results.LastOrDefault();
            // The record of the command before this one waits for the events of Unity.
            _bridge.Update(4);
            _bridge.Enqueue("r" + ++_number, tool, JObject.FromObject(args), TimeoutMs);
            _bridge.Update();
        }

        private IEnumerator Finish()
        {
            var watch = Stopwatch.StartNew();
            while (_bridge.Results.All(r => r.RequestId != "r" + _number))
            {
                Assert.That(watch.ElapsedMilliseconds, Is.LessThan(TimeoutMs), "No answer.");
                yield return null;
                _bridge.Update();
            }

            _result = _bridge.Results.Last();
        }

        private IEnumerator Call(string tool, object args)
        {
            Start(tool, args);
            var rest = Finish();
            while (rest.MoveNext())
            {
                yield return rest.Current;
            }
        }

        private IEnumerator Ok(string tool, object args)
        {
            var call = Call(tool, args);
            while (call.MoveNext())
            {
                yield return call.Current;
            }

            Assert.That(_result.Ok, Is.True, _result.Error?.Message + " " + _result.Error?.Hint);
        }

        private IEnumerator Fails(string tool, object args, string text, string code = ToolErrorCodes.InvalidArguments)
        {
            var call = Call(tool, args);
            while (call.MoveNext())
            {
                yield return call.Current;
            }

            Refused(text, code);
        }

        private void Refused(string text, string code)
        {
            Assert.That(_result.Ok, Is.False, "It should fail.");
            Assert.That(_result.Error.Message, Does.Contain(text));
            Assert.That(_result.Error.Code, Is.EqualTo(code), _result.Error.Message);
        }

        // As undo_operation does it.
        private UndoReport Revert(string requestId)
        {
            _bridge.Update(4);
            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(requestId, false, false);
            AssetDatabase.Refresh();
            Assert.That(report.Problems, Is.Null);
            return report;
        }
    }
}
