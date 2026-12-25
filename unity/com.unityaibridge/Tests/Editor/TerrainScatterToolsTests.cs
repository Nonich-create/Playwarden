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
using UnityEngine.TestTools.Utils;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>scatter_trees, scatter_details, clear_vegetation and place_on_terrain on real terrain assets, with the dispatcher, the file copies and undo.</summary>
    [Category("Slow")]
    public class TerrainScatterToolsTests : TerrainBridgeTestBase
    {
        // The terrain of Small() is 200 x 100 x 200 m at 0, 0, 0.
        private const float Side = 200;
        private const float Tall = 100;

        private static readonly object Mountain = new { kind = "mountain", center = new { x = 100, z = 100 }, radius = 80, height = 60, roughness = 0 };

        // ----- helpers -----

        private static string Tree(string name = "Pine", bool hasLod = true, bool hasMesh = true)
        {
            var path = $"{Folder}/{name}.prefab";
            if (!File.Exists(path))
            {
                var go = hasMesh ? GameObject.CreatePrimitive(PrimitiveType.Cube) : new GameObject(name);
                go.name = name;
                if (hasLod)
                {
                    go.AddComponent<LODGroup>().SetLODs(new[] { new LOD(0.01f, new[] { go.GetComponent<Renderer>() }) });
                }

                PrefabUtility.SaveAsPrefabAsset(go, path);
                UnityEngine.Object.DestroyImmediate(go);
            }

            return path;
        }

        private static readonly Vector3EqualityComparer Near = new Vector3EqualityComparer(0.01f);

        private IEnumerator Plant(float density, float minDistance = 0, int seed = 1, object rules = null, object region = null, string[] prefabs = null)
        {
            var list = (prefabs ?? new[] { Tree() }).Select(p => (object)new { prefab = p }).ToArray();
            return Ok("scatter_trees", new { terrain = "/Island", prefabs = list, density, rules, minDistance, seed, region });
        }

        private IEnumerator Grow(string asset, object rules = null, float density = 0.5f, object region = null, int seed = 1)
        {
            return Ok("scatter_details", new { terrain = "/Island", prefabOrTexture = asset, rules, density, region, seed });
        }

        private IEnumerator Sculpt(params object[] operations)
        {
            return Ok("sculpt_terrain", new { terrain = "/Island", operations, seed = 1 });
        }

        private static TreeInstance[] Trees()
        {
            return Load().treeInstances;
        }

        private static (double X, double Z) World(TreeInstance tree)
        {
            return (tree.position.x * (double)Side, tree.position.z * (double)Side);
        }

        private static double Between((double X, double Z) a, (double X, double Z) b)
        {
            return Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Z - b.Z, 2));
        }

        private static string Key(TreeInstance tree)
        {
            return $"{tree.position.x:R} {tree.position.y:R} {tree.position.z:R} {tree.prototypeIndex} {tree.widthScale:R} {tree.rotation:R}";
        }

        private static int[,] Grass(int layer)
        {
            var resolution = Load().detailResolution;
            return Load().GetDetailLayer(0, 0, resolution, resolution, layer);
        }

        private static int Count(int[,] layer)
        {
            return layer.Cast<int>().Count(n => n > 0);
        }

        private static GameObject Thing(string name, float x, float y, float z)
        {
            var go = new GameObject(name);
            go.transform.position = new Vector3(x, y, z);
            return go;
        }

        // The user has hand-made a tree that is not saved.
        private static TreeInstance UserTree()
        {
            var data = Load();
            data.treePrototypes = new[] { new TreePrototype { prefab = AssetDatabase.LoadAssetAtPath<GameObject>(Tree("Birch")) } };
            var mine = new TreeInstance { position = new Vector3(0.5f, 0.25f, 0.5f), prototypeIndex = 0, widthScale = 1, heightScale = 1, color = Color.white, lightmapColor = Color.white };
            data.SetTreeInstances(new[] { mine }, false);
            return mine;
        }

        // ----- the tools -----

        [Test]
        public void Tools_have_the_levels_and_modes_of_their_work()
        {
            var tools = Candidates().Where(c => c.Item1.DeclaringType == typeof(TerrainScatterTools)).ToDictionary(c => c.Item2.Name, c => c.Item2);

            Assert.That(tools.Keys, Is.EquivalentTo(new[] { "scatter_trees", "scatter_details", "clear_vegetation", "place_on_terrain" }));
            foreach (var name in new[] { "scatter_trees", "scatter_details", "clear_vegetation" })
            {
                Assert.That((tools[name].Access, tools[name].Modes, tools[name].Category, tools[name].UsesUndo), Is.EqualTo((AccessLevel.AssetWrite, ToolModes.Edit, "Terrain", false)), name);
            }

            Assert.That(tools["clear_vegetation"].Destructive, Is.True, "It removes the work of the user.");
            Assert.That((tools["place_on_terrain"].Access, tools["place_on_terrain"].Modes, tools["place_on_terrain"].UsesUndo), Is.EqualTo((AccessLevel.SceneWrite, ToolModes.Any, true)));
        }

        [Test]
        public void The_rules_are_described_to_the_agent_with_what_they_take()
        {
            var trees = Bridge.Invoker.Find("scatter_trees").ToDescriptor().InputSchema;

            Assert.That(trees["required"].Values<string>(), Is.EquivalentTo(new[] { "terrain", "prefabs", "density" }));
            Assert.That(trees["properties"]["rules"]["properties"].Children<JProperty>().Select(p => p.Name), Is.EquivalentTo(new[] { "height", "slope", "noise", "layers", "exclude" }));
            Assert.That(trees["properties"]["rules"]["properties"]["exclude"]["items"]["required"].Values<string>(), Is.EquivalentTo(new[] { "x", "z", "width", "length" }));
            var prefab = trees["properties"]["prefabs"]["items"];
            Assert.That(prefab["required"].Values<string>(), Is.EqualTo(new[] { "prefab" }));
            Assert.That(prefab["properties"].Children<JProperty>().Select(p => p.Name), Is.EquivalentTo(new[] { "prefab", "weight", "minScale", "maxScale" }));
            var details = Bridge.Invoker.Find("scatter_details").ToDescriptor().InputSchema;
            Assert.That(details["required"].Values<string>(), Is.EquivalentTo(new[] { "terrain", "prefabOrTexture" }));
            Assert.That(Bridge.Invoker.Find("place_on_terrain").ToDescriptor().InputSchema["required"].Values<string>(), Is.EqualTo(new[] { "targets" }));
        }

        // ----- scatter_trees -----

        [UnityTest]
        public IEnumerator Trees_are_planted_on_the_ground_and_the_answer_counts_them()
        {
            yield return Small();

            yield return Plant(100);

            var data = Load();
            var trees = data.treeInstances;
            Assert.That((int)Result.Data["candidates"], Is.InRange(350, 450), "4 hectares at 100 to the hectare.");
            Assert.That((int)Result.Data["placed"], Is.EqualTo(trees.Length));
            Assert.That((int)Result.Data["treesTotal"], Is.EqualTo(trees.Length));
            Assert.That(trees.Length, Is.InRange(350, 450));
            var use = Result.Data["trees"][0];
            Assert.That(((string)use["prefab"], (int)use["prototype"], (bool)use["added"], (int)use["placed"]), Is.EqualTo((Tree(), 0, true, trees.Length)));
            Assert.That(data.treePrototypes.Select(p => AssetDatabase.GetAssetPath(p.prefab)), Is.EqualTo(new[] { Tree() }));
            Assert.That(Result.Data["warnings"], Is.Null);
            Assert.That(trees.All(t => t.widthScale >= 0.8f && t.widthScale <= 1.2f && t.heightScale == t.widthScale), Is.True);
            Assert.That(trees.All(t => t.color == Color.white && t.lightmapColor == Color.white), Is.True, "Otherwise Unity draws the tree black.");
            Assert.That(trees.All(t => t.position.x >= 0 && t.position.x < 1 && t.position.z >= 0 && t.position.z < 1), Is.True);
            Assert.That(trees.All(t => Math.Abs(t.position.y - 0.25f) < 0.001f), Is.True, "They stand on the flat ground at 25 m.");
            Assert.That(trees.Select(t => t.rotation).Distinct().Count(), Is.GreaterThan(100), "Each is turned its own way.");
            Assert.That(EditorUtility.IsDirty(data), Is.False, "It is saved.");
            AssetDatabase.ImportAsset(Island, ImportAssetOptions.ForceUpdate);
            Assert.That(Load().treeInstanceCount, Is.EqualTo(trees.Length));
        }

        [UnityTest]
        public IEnumerator Trees_stand_on_the_slopes_of_the_relief_at_the_height_that_unity_gives()
        {
            yield return Small();
            yield return Sculpt(Mountain);

            yield return Plant(50);

            var data = Load();
            var heights = Trees().Select(t => data.GetInterpolatedHeight(t.position.x, t.position.z) - t.position.y * Tall).ToList();
            Assert.That(Trees().Length, Is.GreaterThan(150));
            Assert.That(heights.Max(h => Math.Abs(h)), Is.LessThan(0.3f));
            Assert.That(Trees().Max(t => t.position.y), Is.GreaterThan(0.7f), "Some are on the mountain.");
        }

        [UnityTest]
        public IEnumerator A_prefab_is_added_to_the_terrain_once_and_the_trees_that_were_there_stay_as_they_were()
        {
            yield return Small();
            yield return Plant(50, seed: 1);
            var first = Trees().Select(Key).ToList();

            yield return Plant(50, seed: 2);
            Assert.That((bool)Result.Data["trees"][0]["added"], Is.False);
            Assert.That(Load().treePrototypes.Length, Is.EqualTo(1));
            Assert.That(Trees().Take(first.Count).Select(Key), Is.EqualTo(first), "The old trees are untouched, and still first.");
            Assert.That(Trees().Length, Is.GreaterThan(first.Count + 100));

            yield return Plant(50, seed: 3, prefabs: new[] { Tree("Oak"), Tree() });
            var uses = Result.Data["trees"];
            Assert.That(uses.Select(u => ((string)u["prefab"], (int)u["prototype"], (bool)u["added"])), Is.EqualTo(new[] { (Tree("Oak"), 1, true), (Tree(), 0, false) }), "In the order of the list.");
            Assert.That(Load().treePrototypes.Length, Is.EqualTo(2));
            Assert.That(Trees().Count(t => t.prototypeIndex == 1), Is.EqualTo((int)uses[0]["placed"]));
            Assert.That(uses.Sum(u => (int)u["placed"]), Is.EqualTo((int)Result.Data["placed"]));
        }

        [UnityTest]
        public IEnumerator Trees_are_chosen_by_their_weights_and_sized_by_their_scales()
        {
            yield return Small();
            yield return Ok("scatter_trees", new
            {
                terrain = "/Island",
                prefabs = new object[] { new { prefab = Tree("Oak"), weight = 3, minScale = 2, maxScale = 3 }, new { prefab = Tree("Fir"), weight = 1, minScale = 0.5, maxScale = 0.5 } },
                density = 200,
                seed = 1
            });

            var trees = Trees();
            var oaks = trees.Where(t => t.prototypeIndex == 0).ToList();
            var firs = trees.Where(t => t.prototypeIndex == 1).ToList();
            Assert.That(oaks.Count / (double)trees.Length, Is.InRange(0.7, 0.8));
            Assert.That(oaks.All(t => t.widthScale >= 2 && t.widthScale <= 3), Is.True);
            Assert.That(firs.All(t => t.widthScale == 0.5f), Is.True);
        }

        [UnityTest]
        public IEnumerator The_same_seed_gives_the_same_forest_and_the_seed_that_was_told_repeats_it()
        {
            yield return Small();
            yield return Sculpt(Mountain);
            var rules = new { slope = new { max = 25, falloff = 10 }, noise = new { scale = 30 } };
            yield return Plant(80, 2, seed: 9, rules: rules);
            var first = Trees().Select(Key).ToList();
            Assert.That(first.Count, Is.GreaterThan(40));
            Assert.That((int)Result.Data["seed"], Is.EqualTo(9));
            yield return Ok("clear_vegetation", new { terrain = "/Island" });

            yield return Plant(80, 2, seed: 9, rules: rules);
            Assert.That(Trees().Select(Key), Is.EqualTo(first));
            yield return Ok("clear_vegetation", new { terrain = "/Island" });
            yield return Plant(80, 2, seed: 10, rules: rules);
            Assert.That(Trees().Select(Key), Is.Not.EqualTo(first));
            yield return Ok("clear_vegetation", new { terrain = "/Island" });

            yield return Ok("scatter_trees", new { terrain = "/Island", prefabs = new object[] { new { prefab = Tree() } }, density = 80, minDistance = 2, rules });
            var chosen = (int)Result.Data["seed"];
            var drawn = Trees().Select(Key).ToList();
            yield return Ok("clear_vegetation", new { terrain = "/Island" });
            yield return Plant(80, 2, seed: chosen, rules: rules);
            Assert.That(Trees().Select(Key), Is.EqualTo(drawn), "The seed that was told repeats the forest.");
        }

        [UnityTest]
        public IEnumerator The_minimum_distance_holds_against_the_trees_that_are_there_already_and_among_the_new_ones()
        {
            yield return Small();
            yield return Plant(60, seed: 1);
            var old = Trees().ToList();

            yield return Plant(60, minDistance: 8, seed: 2);

            var added = Trees().Skip(old.Count).ToList();
            Assert.That(Trees().Take(old.Count).Select(Key), Is.EqualTo(old.Select(Key)));
            Assert.That(added.Count, Is.GreaterThan(20));
            foreach (var tree in added)
            {
                Assert.That(old.Min(o => Between(World(o), World(tree))), Is.GreaterThanOrEqualTo(8 - 0.001), "To the old trees.");
            }

            for (var i = 0; i < added.Count; i++)
            {
                for (var j = i + 1; j < added.Count; j++)
                {
                    Assert.That(Between(World(added[i]), World(added[j])), Is.GreaterThanOrEqualTo(8 - 0.001), "Among the new ones.");
                }
            }

            Assert.That((int)Result.Data["rejected"]["distance"], Is.GreaterThan(0));
        }

        [UnityTest]
        public IEnumerator Zero_distance_is_no_limit_and_a_distance_is_kept()
        {
            yield return Small();
            var square = new { x = 50, z = 50, width = 20, length = 20 };

            yield return Plant(10000, region: square);
            var close = Trees().Select(World).ToList();
            var nearest = close.Min(a => close.Where(b => !b.Equals(a)).Min(b => Between(a, b)));
            Assert.That(close.Count, Is.GreaterThan(300));
            Assert.That(nearest, Is.LessThan(0.5), "Control: the places do come close.");
            Assert.That((int)Result.Data["rejected"]["distance"], Is.EqualTo(0));

            yield return Ok("clear_vegetation", new { terrain = "/Island" });
            yield return Plant(10000, minDistance: 0.8f, region: square);
            var apart = Trees().Select(World).ToList();
            Assert.That(apart.Count, Is.GreaterThan(100));
            Assert.That(apart.Min(a => apart.Where(b => !b.Equals(a)).Min(b => Between(a, b))), Is.GreaterThanOrEqualTo(0.8 - 0.001));
            Assert.That(apart.All(p => p.X >= 50 && p.X < 70 && p.Z >= 50 && p.Z < 70), Is.True, "Only the region.");
            Assert.That(Result.Data["warnings"][0].ToString(), Does.Contain("'minDistance' held back"));
        }

        [UnityTest]
        public IEnumerator The_rules_by_slope_and_height_keep_the_trees_where_the_ground_fits()
        {
            yield return Small();
            yield return Sculpt(Mountain);

            yield return Plant(200, rules: new { slope = new { max = 15, falloff = 0 } });
            var data = Load();
            var gentle = Trees();
            Assert.That(gentle.Length, Is.GreaterThan(50));
            Assert.That(gentle.Max(t => data.GetSteepness(t.position.x, t.position.z)), Is.LessThan(15 + 4), "Unity measures the slope a little differently.");
            Assert.That((int)Result.Data["rejected"]["rules"], Is.GreaterThan(50));

            yield return Ok("clear_vegetation", new { terrain = "/Island" });
            yield return Plant(200);
            Assert.That(Trees().Max(t => data.GetSteepness(t.position.x, t.position.z)), Is.GreaterThan(25), "Control: without the rule trees stand on steep ground.");

            yield return Ok("clear_vegetation", new { terrain = "/Island" });
            yield return Plant(200, rules: new { height = new { min = 45, falloff = 0 } });
            Assert.That(Trees().Length, Is.GreaterThan(20));
            Assert.That(Trees().Min(t => t.position.y * Tall), Is.GreaterThanOrEqualTo(45 - 0.5f));
        }

        [UnityTest]
        public IEnumerator Rules_on_layers_plant_only_where_the_layers_are_painted()
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");
            yield return PaintRules(new object[] { new { layer = 1 } }, new { x = 0, z = 0, width = 100, length = 200 });

            yield return Plant(100, rules: new { layers = new[] { 0 } });
            Assert.That(Trees().Length, Is.GreaterThan(100));
            Assert.That(Trees().Min(t => World(t).X), Is.GreaterThanOrEqualTo(99), "Not on the rock.");

            yield return Ok("clear_vegetation", new { terrain = "/Island" });
            yield return Plant(100, rules: new { layers = new[] { 1 } });
            Assert.That(Trees().Length, Is.GreaterThan(100));
            Assert.That(Trees().Max(t => World(t).X), Is.LessThanOrEqualTo(101), "Only on the rock.");

            yield return Ok("clear_vegetation", new { terrain = "/Island" });
            yield return Plant(100, rules: new { layers = new[] { 0, 1 } });
            Assert.That(Trees().Max(t => World(t).X) - Trees().Min(t => World(t).X), Is.GreaterThan(190), "Both layers: everywhere.");
        }

        [UnityTest]
        public IEnumerator No_tree_stands_in_an_excluded_site_but_does_without_the_rule()
        {
            yield return Small();
            yield return Sculpt(Mountain, new { kind = "flatten", rect = new { x = 70, z = 70, width = 60, length = 60 }, height = 45, falloff = 10 });
            var site = new { x = 70, z = 70, width = 60, length = 60 };
            bool Inside(TreeInstance t) => World(t).X >= 70 && World(t).X <= 130 && World(t).Z >= 70 && World(t).Z <= 130;

            yield return Plant(150);
            Assert.That(Trees().Count(Inside), Is.GreaterThan(30), "Control: trees do grow on the site.");

            yield return Ok("clear_vegetation", new { terrain = "/Island" });
            yield return Plant(150, rules: new { exclude = new[] { site } });
            Assert.That(Trees().Length, Is.GreaterThan(300));
            Assert.That(Trees().Count(Inside), Is.EqualTo(0));
            Assert.That((int)Result.Data["rejected"]["excluded"], Is.GreaterThan(30));
        }

        [UnityTest]
        public IEnumerator More_places_than_one_call_may_try_are_refused_with_a_hint()
        {
            yield return Small();
            var file = File.ReadAllBytes(Island);

            yield return Fails("scatter_trees", new { terrain = "/Island", prefabs = new object[] { new { prefab = Tree() } }, density = 20000 }, "at most 50000", ToolErrorCodes.TerrainLimitExceeded);

            Assert.That(Result.Error.Hint, Does.Contain("'region'"));
            Assert.That(Load().treeInstanceCount, Is.EqualTo(0));
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
            Assert.That(ToolErrorCodes.TerrainLimitExceeded, Is.EqualTo(ErrorCodes.TerrainLimitExceeded));
            Assert.That(ErrorCodes.TerrainLimitExceeded, Is.EqualTo("TERRAIN_LIMIT_EXCEEDED"));
        }

        [UnityTest]
        public IEnumerator A_region_makes_a_dense_forest_possible_and_the_answer_warns_after_20000_trees()
        {
            yield return Small();

            yield return Plant(22000, region: new { x = 0, z = 0, width = 100, length = 100 });

            Assert.That((int)Result.Data["placed"], Is.GreaterThan(20000));
            Assert.That(Load().treeInstanceCount, Is.EqualTo((int)Result.Data["treesTotal"]));
            Assert.That(Result.Data["warnings"][0].ToString(), Does.Contain("can lower the frame rate"));
            Assert.That((double)Result.Data["region"]["width"], Is.EqualTo(100).Within(0.01));
        }

        [UnityTest]
        public IEnumerator Wrong_arguments_are_refused_and_change_nothing()
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");
            var file = File.ReadAllBytes(Island);
            var pine = new object[] { new { prefab = Tree() } };

            yield return Fails("scatter_trees", new { terrain = "/Island", prefabs = pine, density = 0 }, "'density' must be above 0");
            yield return Fails("scatter_trees", new { terrain = "/Island", prefabs = pine, density = 10, minDistance = -1 }, "'minDistance' must be from 0");
            yield return Fails("scatter_trees", new { terrain = "/Island", prefabs = new object[0], density = 10 }, "'prefabs' must have from 1 to 20 trees, got 0");
            yield return Fails("scatter_trees", new { terrain = "/Island", prefabs = Enumerable.Range(0, 21).Select(i => pine[0]).ToArray(), density = 10 }, "got 21");
            yield return Fails("scatter_trees", new { terrain = "/Island", prefabs = new object[] { new { prefab = Tree(), minScale = 2, maxScale = 1 } }, density = 10 }, "'minScale' (2) is above 'maxScale' (1)");
            yield return Fails("scatter_trees", new { terrain = "/Island", prefabs = new object[] { new { prefab = Tree(), weight = 0 } }, density = 10 }, "'weight' must be above 0");
            yield return Fails("scatter_trees", new { terrain = "/Island", prefabs = new object[] { new { prefab = Texture("Grass", Color.green) } }, density = 10 }, "which is not a prefab or a model");
            yield return Fails("scatter_trees", new { terrain = "/Island", prefabs = new object[] { new { prefab = Folder + "/None.prefab" } }, density = 10 }, "None.prefab", ToolErrorCodes.ObjectNotFound);
            yield return Fails("scatter_trees", new { terrain = "/Island", prefabs = new object[] { pine[0], pine[0] }, density = 10 }, "is in the list twice");
            yield return Fails("scatter_trees", new { terrain = "/Island", prefabs = pine, density = 10, region = new { x = 900, z = 900, width = 10, length = 10 } }, "'region' is not over the terrain");
            yield return Fails("scatter_trees", new { terrain = "/Island", prefabs = pine, density = 10, rules = new { layers = new[] { 2 } } }, "'rules.layers' must be from 0 to 1");
            yield return Fails("scatter_trees", new { terrain = "/Island", prefabs = pine, density = 10, rules = new { slope = new { min = 9, max = 1 } } }, "'rules.slope.min'");
            yield return Fails("scatter_trees", new { terrain = "/Missing", prefabs = pine, density = 10 }, "/Missing", ToolErrorCodes.ObjectNotFound);

            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
            Assert.That(Load().treeInstanceCount, Is.EqualTo(0));
            Assert.That(Load().treePrototypes, Is.Empty);
        }

        [UnityTest]
        public IEnumerator A_tree_without_a_lod_group_is_told_and_one_without_a_mesh_too()
        {
            yield return Small();

            yield return Plant(5, prefabs: new[] { Tree("Bush", hasLod: false) });
            Assert.That(Result.Data["warnings"][0].ToString(), Does.Contain("has no LODGroup: Unity draws only the MeshRenderer of its root"));
            Assert.That(Load().treeInstanceCount, Is.GreaterThan(0), "It is planted all the same.");

            yield return Plant(5, prefabs: new[] { Tree("Ghost", hasLod: false, hasMesh: false) });
            Assert.That(Result.Data["warnings"][0].ToString(), Does.Contain("so Unity draws nothing of it"));
        }

        [UnityTest]
        public IEnumerator Nothing_to_plant_is_told_and_changes_nothing()
        {
            yield return Small();
            var file = File.ReadAllBytes(Island);

            yield return Plant(50, rules: new { height = new { min = 5000, falloff = 0 } });

            Assert.That((int)Result.Data["placed"], Is.EqualTo(0));
            Assert.That(Result.Data["warnings"][0].ToString(), Does.StartWith("No tree was placed: of "));
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
            Assert.That(Load().treePrototypes, Is.Empty, "A prefab that has no tree is not added.");
        }

        [UnityTest]
        public IEnumerator Undo_of_planting_brings_back_the_trees_the_prototypes_and_the_file()
        {
            yield return Small();
            yield return Plant(50, seed: 1);
            var before = Trees().Select(Key).ToList();
            var file = File.ReadAllBytes(Island);
            yield return Plant(50, seed: 2, prefabs: new[] { Tree("Oak") });
            Assert.That(Trees().Length, Is.GreaterThan(before.Count));
            Assert.That(Load().treePrototypes.Length, Is.EqualTo(2));

            Revert(Result.RequestId);

            Assert.That(Trees().Select(Key), Is.EqualTo(before));
            Assert.That(Load().treePrototypes.Length, Is.EqualTo(1));
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
        }

        [UnityTest]
        public IEnumerator Trees_and_heights_of_the_user_that_were_not_saved_survive_the_command_and_its_undo()
        {
            yield return Small();
            var mine = UserTree();
            var painted = Brush(5, 5, 0.75f);
            Assert.That(EditorUtility.IsDirty(Load()), Is.True);

            yield return Plant(50, prefabs: new[] { Tree("Oak") });
            Assert.That(Trees()[0].position, Is.EqualTo(mine.position).Using(Near), "The user's tree is still first and untouched.");
            Assert.That(Trees().Length, Is.GreaterThan(100));
            Assert.That(Load().treePrototypes.Length, Is.EqualTo(2));
            Assert.That(At(5, 5), Is.EqualTo(painted));

            Revert(Result.RequestId);

            Assert.That(Trees().Length, Is.EqualTo(1));
            Assert.That(Trees()[0].position, Is.EqualTo(mine.position).Using(Near));
            Assert.That(Load().treePrototypes.Length, Is.EqualTo(1));
            Assert.That(At(5, 5), Is.EqualTo(painted));
        }

        [UnityTest]
        public IEnumerator Changes_of_the_user_during_the_calculation_refuse_the_command_and_stay([Values("heights", "trees", "layers")] string what)
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");
            var file = File.ReadAllBytes(Island);
            var rules = new { layers = new[] { 1 } };

            Start("scatter_trees", new { terrain = "/Island", prefabs = new object[] { new { prefab = Tree() } }, density = 100, rules, seed = 1 });
            Assert.That(Bridge.Results.Last(), Is.SameAs(Result), "It is still calculating.");
            var data = Load();
            switch (what)
            {
                case "heights":
                    Brush(70, 70, 0.9f);
                    break;
                case "trees":
                    UserTree();
                    break;
                default:
                    var weights = data.GetAlphamaps(10, 10, 1, 1);
                    weights[0, 0, 0] = 0.25f;
                    weights[0, 0, 1] = 0.75f;
                    data.SetAlphamaps(10, 10, weights);
                    break;
            }

            yield return Finish();

            Refused("were changed in the editor, such as by the user with a brush, while the command was calculating. Nothing was changed, and the change is kept.", ToolErrorCodes.WrongEditorState);
            Assert.That(EditorUtility.IsDirty(data), Is.True, "It is still unsaved work of the user.");
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
            Assert.That(Trees().Length, Is.EqualTo(what == "trees" ? 1 : 0), "No tree of the command.");
        }

        [UnityTest]
        public IEnumerator Cancelling_the_calculation_of_grass_changes_nothing()
        {
            yield return Small();
            var file = File.ReadAllBytes(Island);
            // Many fine noises: the calculation of a million cells takes long enough to be cancelled while it runs.
            // The few places of trees are done before there is time to cancel; their sampler is tested alone.
            var rules = new { noise = new { scale = 2, octaves = 8 } };

            Start("scatter_details", new { terrain = "/Island", prefabOrTexture = Texture("Grass", Color.green), rules });
            Bridge.Dispatcher.Cancel(LastRequestId);
            yield return Finish();

            Refused("was cancelled", ErrorCodes.Cancelled);
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
            Assert.That(EditorUtility.IsDirty(Load()), Is.False);
            Assert.That((Load().treeInstanceCount, Load().detailPrototypes.Length), Is.EqualTo((0, 0)));
        }

        [UnityTest]
        public IEnumerator A_save_that_is_refused_brings_the_old_trees_back()
        {
            yield return Small();
            yield return Plant(20, seed: 1);
            var before = Trees().Select(Key).ToList();
            var file = File.ReadAllBytes(Island);
            RefusedSave.Path = Island;

            yield return Fails("scatter_trees", new { terrain = "/Island", prefabs = new object[] { new { prefab = Tree("Oak") } }, density = 50 }, "Unity could not save", ToolErrorCodes.ToolFailed);

            RefusedSave.Path = null;
            Assert.That(Trees().Select(Key), Is.EqualTo(before));
            Assert.That(Load().treePrototypes.Length, Is.EqualTo(1));
            Assert.That(EditorUtility.IsDirty(Load()), Is.False);
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
        }

        // ----- scatter_details -----

        [UnityTest]
        public IEnumerator Grass_grows_on_gentle_ground_only_and_the_answer_counts_its_cells()
        {
            yield return Small();
            yield return Sculpt(Mountain);
            var grass = Texture("Grass", Color.green);

            yield return Grow(grass, new { slope = new { max = 12, falloff = 0 } });

            var data = Load();
            Assert.That(data.detailPrototypes.Length, Is.EqualTo(1));
            Assert.That((data.detailPrototypes[0].usePrototypeMesh, AssetDatabase.GetAssetPath(data.detailPrototypes[0].prototypeTexture)), Is.EqualTo((false, grass)));
            Assert.That(((int)Result.Data["prototype"], (bool)Result.Data["added"]), Is.EqualTo((0, true)));
            var layer = Grass(0);
            var resolution = data.detailResolution;
            Assert.That((int)Result.Data["cells"], Is.EqualTo(resolution * resolution));
            Assert.That((int)Result.Data["plantedCells"], Is.EqualTo(Count(layer)));
            Assert.That(Count(layer), Is.InRange(resolution * resolution / 10, resolution * resolution * 9 / 10));
            var checkedGentle = 0;
            var checkedSteep = 0;
            for (var row = 3; row < resolution; row += 29)
            {
                for (var column = 3; column < resolution; column += 29)
                {
                    var steep = data.GetSteepness((column + 0.5f) / resolution, (row + 0.5f) / resolution);
                    if (steep < 8)
                    {
                        Assert.That(layer[row, column], Is.InRange(127, 128), $"Gentle at {column}, {row}: {steep} degrees.");
                        checkedGentle++;
                    }
                    else if (steep > 16)
                    {
                        Assert.That(layer[row, column], Is.EqualTo(0), $"Steep at {column}, {row}: {steep} degrees.");
                        checkedSteep++;
                    }
                }
            }

            Assert.That((checkedGentle > 100, checkedSteep > 50), Is.EqualTo((true, true)), $"{checkedGentle} gentle and {checkedSteep} steep cells were looked at.");
            Assert.That(EditorUtility.IsDirty(data), Is.False, "It is saved.");
            AssetDatabase.ImportAsset(Island, ImportAssetOptions.ForceUpdate);
            Assert.That(Count(Grass(0)), Is.EqualTo(Count(layer)));
        }

        [UnityTest]
        public IEnumerator The_same_seed_gives_the_same_grass()
        {
            yield return Small();
            var rules = new { noise = new { scale = 15 } };
            var grass = Texture("Grass", Color.green);

            yield return Grow(grass, rules, seed: 4);
            var first = Grass(0);
            Assert.That((int)Result.Data["seed"], Is.EqualTo(4));
            Assert.That(Count(first), Is.InRange(1000, Load().detailResolution * Load().detailResolution - 1000), "The noise leaves holes.");

            yield return Grow(grass, rules, seed: 4);
            Assert.That(Grass(0), Is.EqualTo(first));
            Assert.That((bool)Result.Data["added"], Is.False);
            yield return Grow(grass, rules, seed: 5);
            Assert.That(Grass(0), Is.Not.EqualTo(first));
        }

        [UnityTest]
        public IEnumerator The_thickest_grass_is_the_most_that_the_mode_of_the_terrain_takes([Values] DetailScatterMode mode)
        {
            yield return Small();
            Assert.That(Load().detailScatterMode, Is.EqualTo(DetailScatterMode.CoverageMode), "As the menu of Unity makes it.");
            Load().SetDetailScatterMode(mode);
            var most = mode == DetailScatterMode.CoverageMode ? 255 : 16;

            yield return Grow(Texture("Grass", Color.green), density: 1);
            Assert.That(Grass(0).Cast<int>().Distinct(), Is.EqualTo(new[] { most }));
            Assert.That(Load().ComputeDetailInstanceTransforms(3, 3, 0, 1, out _).Length, Is.GreaterThan(5), "Unity draws some.");

            yield return Grow(Texture("Grass", Color.green), density: 0.5f);
            Assert.That(Grass(0).Cast<int>().Average(), Is.EqualTo(most * 0.5).Within(0.1));

            yield return Grow(Texture("Grass", Color.green), density: 0.001f);
            Assert.That(Grass(0).Cast<int>().Average(), Is.EqualTo(most * 0.001).Within(most * 0.0002), "Thin grass stands in some cells, not in none.");
            Assert.That(Result.Data["warnings"], Is.Null);
        }

        [UnityTest]
        public IEnumerator Grass_that_is_too_thin_for_a_small_place_blames_the_density()
        {
            yield return Small();

            yield return Grow(Texture("Grass", Color.green), density: 1e-7f, region: new { x = 0, z = 0, width = 2, length = 2 });

            Assert.That((int)Result.Data["plantedCells"], Is.EqualTo(0));
            Assert.That(Result.Data["warnings"][0].ToString(), Does.Contain("'density'").And.Not.Contain("change the rules"));
        }

        [UnityTest]
        public IEnumerator A_detail_is_added_once_and_the_other_grass_and_the_other_cells_stay()
        {
            yield return Small();
            var a = Texture("GrassA", Color.green);
            var b = Texture("GrassB", Color.yellow);
            yield return Grow(a, density: 1);
            var resolution = Load().detailResolution;
            Assert.That(Grass(0).Cast<int>().All(n => n == 255), Is.True);

            yield return Grow(b, density: 0.25f, region: new { x = 0, z = 0, width = 100, length = 200 });
            Assert.That(((int)Result.Data["prototype"], (bool)Result.Data["added"]), Is.EqualTo((1, true)));
            Assert.That(Load().detailPrototypes.Length, Is.EqualTo(2));
            Assert.That(Grass(0).Cast<int>().All(n => n == 255), Is.True, "The first grass is not touched.");
            var second = Grass(1);
            Assert.That(second[10, 10], Is.InRange(63, 64));
            Assert.That(second[10, resolution - 10], Is.EqualTo(0), "Outside of the region.");
            Assert.That(Count(second), Is.EqualTo(resolution * resolution / 2));
            Assert.That((int)Result.Data["cells"], Is.EqualTo(resolution * resolution / 2));
            Assert.That((double)Result.Data["region"]["width"], Is.EqualTo(100).Within(0.5));

            yield return Grow(a, density: 0.5f, region: new { x = 100, z = 0, width = 100, length = 200 });
            Assert.That(((int)Result.Data["prototype"], (bool)Result.Data["added"]), Is.EqualTo((0, false)));
            Assert.That(Load().detailPrototypes.Length, Is.EqualTo(2));
            var first = Grass(0);
            Assert.That(first[10, 10], Is.EqualTo(255));
            Assert.That(first[10, resolution - 10], Is.InRange(127, 128), "The cells of the region are written again, the others stay.");
            Assert.That(Count(Grass(1)), Is.EqualTo(resolution * resolution / 2), "The other grass is not touched.");
        }

        [UnityTest]
        public IEnumerator A_prefab_with_a_mesh_is_a_detail_too()
        {
            yield return Small();
            var rock = Tree("Rock", hasLod: false);

            yield return Grow(rock, density: 0.3f);

            var prototype = Load().detailPrototypes[0];
            Assert.That((prototype.usePrototypeMesh, AssetDatabase.GetAssetPath(prototype.prototype)), Is.EqualTo((true, rock)));
            Assert.That(Grass(0)[5, 5], Is.InRange(76, 77));
        }

        [UnityTest]
        public IEnumerator Grass_keeps_out_of_excluded_sites_and_layers_that_are_not_asked_for()
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");
            yield return PaintRules(new object[] { new { layer = 1 } }, new { x = 0, z = 0, width = 100, length = 200 });

            yield return Grow(Texture("Grass", Color.green), new { layers = new[] { 0 }, exclude = new[] { new { x = 150, z = 0, width = 50, length = 200 } } }, density: 1);

            var layer = Grass(0);
            var resolution = Load().detailResolution;
            Assert.That((layer[resolution / 2, resolution / 8], layer[resolution / 2, resolution * 5 / 8], layer[resolution / 2, resolution * 7 / 8]), Is.EqualTo((0, 255, 0)), "Rock, grass, the excluded strip.");
        }

        [UnityTest]
        public IEnumerator No_grass_where_no_rule_reaches_adds_no_detail()
        {
            yield return Small();
            var file = File.ReadAllBytes(Island);

            yield return Grow(Texture("Grass", Color.green), new { height = new { min = 5000, falloff = 0 } });

            Assert.That((int)Result.Data["plantedCells"], Is.EqualTo(0));
            Assert.That((int)Result.Data["prototype"], Is.EqualTo(-1));
            Assert.That(Result.Data["warnings"][0].ToString(), Does.Contain("The terrain was not changed"));
            Assert.That(Load().detailPrototypes, Is.Empty);
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));

            yield return Grow(Texture("Grass", Color.green));
            yield return Grow(Texture("Grass", Color.green), new { height = new { min = 5000, falloff = 0 } });
            Assert.That(Result.Data["warnings"][0].ToString(), Does.Contain("The grass that was in the region is gone"));
            Assert.That(Count(Grass(0)), Is.EqualTo(0));
        }

        [UnityTest]
        public IEnumerator Wrong_details_are_refused_and_change_nothing()
        {
            yield return Small();
            var file = File.ReadAllBytes(Island);
            var grass = Texture("Grass", Color.green);

            yield return Fails("scatter_details", new { terrain = "/Island", prefabOrTexture = grass, density = 0 }, "'density' must be above 0 and at most 1");
            yield return Fails("scatter_details", new { terrain = "/Island", prefabOrTexture = grass, density = 1.5f }, "got 1.5");
            yield return Fails("scatter_details", new { terrain = "/Island", prefabOrTexture = Island }, "which is neither a texture nor a prefab");
            yield return Fails("scatter_details", new { terrain = "/Island", prefabOrTexture = Tree("Empty", hasLod: false, hasMesh: false) }, "has no MeshFilter with a mesh");
            yield return Fails("scatter_details", new { terrain = "/Island", prefabOrTexture = grass, region = new { x = 900, z = 900, width = 10, length = 10 } }, "No cell of the detail map");
            yield return Fails("scatter_details", new { terrain = "/Island", prefabOrTexture = grass, rules = new { layers = new[] { 0 } } }, "has no texture layers");
            yield return Fails("scatter_details", new { terrain = "/Island", prefabOrTexture = Folder + "/None.png" }, "None.png", ToolErrorCodes.ObjectNotFound);

            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
            Assert.That(Load().detailPrototypes, Is.Empty);
        }

        [UnityTest]
        public IEnumerator Undo_of_grass_brings_back_the_old_grass_and_the_prototypes()
        {
            yield return Small();
            yield return Grow(Texture("GrassA", Color.green), density: 1);
            var before = Grass(0);
            var file = File.ReadAllBytes(Island);
            yield return Grow(Texture("GrassB", Color.yellow), density: 1);
            var second = LastRequestId;
            yield return Grow(Texture("GrassA", Color.green), density: 0.25f);
            Assert.That(Grass(0)[1, 1], Is.InRange(63, 64));

            Revert(Result.RequestId);
            Assert.That(Grass(0), Is.EqualTo(before));
            Assert.That(Load().detailPrototypes.Length, Is.EqualTo(2));

            Revert(second);
            Assert.That(Load().detailPrototypes.Length, Is.EqualTo(1));
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
        }

        [UnityTest]
        public IEnumerator A_change_of_the_user_during_the_grass_calculation_refuses_the_command_and_stays([Values("heights", "grass")] string what)
        {
            yield return Small();
            var grass = Texture("Grass", Color.green);
            yield return Grow(grass, density: 1);
            var file = File.ReadAllBytes(Island);

            Start("scatter_details", new { terrain = "/Island", prefabOrTexture = grass, density = 0.5f, seed = 1 });
            Assert.That(Bridge.Results.Last(), Is.SameAs(Result), "It is still calculating.");
            if (what == "heights")
            {
                Brush(70, 70, 0.9f);
            }
            else
            {
                Load().SetDetailLayer(10, 10, 0, new[,] { { 3 } });
            }

            yield return Finish();

            Refused("were changed in the editor, such as by the user with a brush, while the command was calculating. Nothing was changed, and the change is kept.", ToolErrorCodes.WrongEditorState);
            Assert.That(EditorUtility.IsDirty(Load()), Is.True);
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
            Assert.That(Grass(0)[50, 50], Is.EqualTo(255), "Not the new grass.");
            if (what == "grass")
            {
                Assert.That(Grass(0)[10, 10], Is.EqualTo(3));
            }
        }

        // ----- clear_vegetation -----

        [UnityTest]
        public IEnumerator Clearing_a_region_removes_the_trees_and_the_grass_in_it_and_keeps_the_prototypes()
        {
            yield return Small();
            yield return Plant(100);
            yield return Grow(Texture("Grass", Color.green), density: 1);
            var trees = Trees();
            var inside = trees.Count(t => World(t).X <= 100);
            Assert.That(inside, Is.InRange(100, trees.Length - 100));

            yield return Ok("clear_vegetation", new { terrain = "/Island", region = new { x = 0, z = 0, width = 100, length = 200 } });

            var resolution = Load().detailResolution;
            Assert.That((int)Result.Data["treesRemoved"], Is.EqualTo(inside));
            Assert.That((int)Result.Data["treesLeft"], Is.EqualTo(trees.Length - inside));
            Assert.That(Trees().All(t => World(t).X > 100), Is.True);
            Assert.That((int)Result.Data["grassCellsCleared"], Is.EqualTo(resolution * resolution / 2));
            var layer = Grass(0);
            Assert.That((layer[10, 10], layer[10, resolution - 10]), Is.EqualTo((0, 255)));
            Assert.That(Count(layer), Is.EqualTo(resolution * resolution / 2));
            Assert.That((Load().treePrototypes.Length, Load().detailPrototypes.Length), Is.EqualTo((1, 1)), "The kinds stay.");
            Assert.That(EditorUtility.IsDirty(Load()), Is.False);
        }

        [UnityTest]
        public IEnumerator Clearing_without_a_region_clears_all_and_the_flags_pick_what()
        {
            yield return Small();
            yield return Plant(100);
            yield return Grow(Texture("Grass", Color.green), density: 1);
            var count = Trees().Length;

            yield return Ok("clear_vegetation", new { terrain = "/Island", trees = false });
            Assert.That(((int)Result.Data["treesRemoved"], Trees().Length), Is.EqualTo((0, count)));
            Assert.That(Count(Grass(0)), Is.EqualTo(0));

            yield return Ok("clear_vegetation", new { terrain = "/Island", details = false });
            Assert.That(((int)Result.Data["treesRemoved"], (int)Result.Data["treesLeft"], Trees().Length), Is.EqualTo((count, 0, 0)));
            Assert.That(Result.Data["warnings"], Is.Null);
        }

        [UnityTest]
        public IEnumerator Clearing_where_nothing_grows_says_so_and_does_not_touch_the_file()
        {
            yield return Small();
            var file = File.ReadAllBytes(Island);

            yield return Ok("clear_vegetation", new { terrain = "/Island" });

            Assert.That(Result.Data["warnings"][0].ToString(), Does.StartWith("There were no trees and no grass"));
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
            yield return Plant(20);
            yield return Ok("clear_vegetation", new { terrain = "/Island", region = new { x = 1000, z = 1000, width = 10, length = 10 } });
            Assert.That((int)Result.Data["treesRemoved"], Is.EqualTo(0), "Outside of the terrain.");
        }

        [UnityTest]
        public IEnumerator Undo_of_clearing_brings_the_trees_and_the_grass_back()
        {
            yield return Small();
            yield return Plant(60);
            yield return Grow(Texture("Grass", Color.green), density: 1);
            var trees = Trees().Select(Key).ToList();
            var grass = Grass(0);
            var file = File.ReadAllBytes(Island);
            yield return Ok("clear_vegetation", new { terrain = "/Island" });
            Assert.That(Trees(), Is.Empty);

            Revert(Result.RequestId);

            Assert.That(Trees().Select(Key), Is.EqualTo(trees));
            Assert.That(Grass(0), Is.EqualTo(grass));
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
        }

        [UnityTest]
        public IEnumerator A_wrong_clearing_is_refused()
        {
            yield return Small();

            yield return Fails("clear_vegetation", new { terrain = "/Island", trees = false, details = false }, "'trees' and 'details' are both false");
            yield return Fails("clear_vegetation", new { terrain = "/Island", region = new { x = 0, z = 0, width = 0, length = 5 } }, "'region.width'");
            yield return Fails("clear_vegetation", new { terrain = "/Missing" }, "/Missing", ToolErrorCodes.ObjectNotFound);
        }

        // ----- place_on_terrain -----

        [UnityTest]
        public IEnumerator Objects_are_put_on_the_ground_below_them_with_the_offset_of_the_terrain_counted()
        {
            yield return Ok("create_terrain", new { path = Island, size = V(200, 100, 200), heightmapResolution = 129, position = V(0, 30, 0) });
            var rock = Thing("Rock", 50, 500, 60);
            var pine = Thing("Pine", 150, -20, 90);

            yield return Ok("place_on_terrain", new { targets = new[] { "/Rock", "/Pine" }, offset = 2 });

            Assert.That(rock.transform.position, Is.EqualTo(new Vector3(50, 57, 60)).Using(Near), "The ground is at 55: 30 for the terrain and 25 above its bottom.");
            Assert.That(pine.transform.position, Is.EqualTo(new Vector3(150, 57, 90)).Using(Near));
            var placed = Result.Data["placed"];
            Assert.That(placed.Select(p => (string)p["terrain"]), Is.All.EqualTo("/Island"));
            Assert.That(placed.Select(p => (float)p["from"]["y"]), Is.EqualTo(new[] { 500f, -20f }));
            Assert.That(placed.Select(p => (float)p["to"]["y"]), Is.All.EqualTo(57f).Within(0.01f), "The heightmap has 16 bits.");
            Assert.That(placed.Select(p => (float)p["slope"]), Is.All.LessThan(0.1f));
            Assert.That(Find().SampleHeight(rock.transform.position) + 30, Is.EqualTo(55f).Within(0.01f));
        }

        [UnityTest]
        public IEnumerator Objects_follow_the_slope_when_asked_and_stay_upright_when_not()
        {
            yield return Small();
            yield return Sculpt(Mountain);
            var upright = Thing("Upright", 60, 300, 100);
            var tilted = Thing("Tilted", 60, 300, 100);
            tilted.transform.rotation = Quaternion.Euler(0, 40, 0);

            yield return Ok("place_on_terrain", new { targets = new[] { "/Upright" } });
            var rotation = upright.transform.rotation;
            yield return Ok("place_on_terrain", new { targets = new[] { "/Tilted" }, alignToNormal = true });

            var normal = Load().GetInterpolatedNormal(60 / Side, 100 / Side);
            Assert.That(Vector3.Angle(Vector3.up, normal), Is.GreaterThan(10), "The place is on a slope.");
            Assert.That(upright.transform.rotation, Is.EqualTo(rotation));
            Assert.That(Vector3.Angle(upright.transform.up, Vector3.up), Is.EqualTo(0).Within(0.01f));
            Assert.That(Vector3.Angle(tilted.transform.up, normal), Is.LessThan(0.5f));
            Assert.That((float)Result.Data["placed"][0]["slope"], Is.EqualTo(Vector3.Angle(Vector3.up, normal)).Within(0.01f));
            Assert.That(Mathf.Abs(Vector3.SignedAngle(Vector3.forward, Vector3.ProjectOnPlane(tilted.transform.forward, Vector3.up), Vector3.up)), Is.EqualTo(40).Within(15), "It keeps its heading, about.");
            Assert.That(tilted.transform.position.y, Is.EqualTo(upright.transform.position.y).Within(0.001f));
        }

        [UnityTest]
        public IEnumerator A_child_stands_on_the_ground_whether_it_is_named_before_its_parent_or_after_it([Values(true, false)] bool childFirst)
        {
            yield return Small();
            yield return Sculpt(Mountain);
            var camp = Thing("Camp", 60, 300, 100);
            var tent = Thing("Tent", 75, 310, 110);
            tent.transform.SetParent(camp.transform);

            yield return Ok("place_on_terrain", new { targets = childFirst ? new[] { "/Camp/Tent", "/Camp" } : new[] { "/Camp", "/Camp/Tent" }, alignToNormal = true });

            foreach (var (go, x, z, index) in new[] { (camp, 60f, 100f, childFirst ? 1 : 0), (tent, 75f, 110f, childFirst ? 0 : 1) })
            {
                Assert.That(go.transform.position, Is.EqualTo(new Vector3(x, Find().SampleHeight(new Vector3(x, 0, z)), z)).Using(Near), go.name);
                Assert.That(Vector3.Angle(go.transform.up, Load().GetInterpolatedNormal(x / Side, z / Side)), Is.LessThan(0.5f), go.name);
                var placed = Result.Data["placed"][index];
                Assert.That((string)placed["object"]["name"], Is.EqualTo(go.name), "In the order of the call.");
                Assert.That((float)placed["to"]["y"], Is.EqualTo(go.transform.position.y).Within(0.001f));
            }

            Revert(Result.RequestId);
            Assert.That(tent.transform.position, Is.EqualTo(new Vector3(75, 310, 110)).Using(Near));
        }

        [UnityTest]
        public IEnumerator A_prefab_file_is_not_put_on_the_ground()
        {
            yield return Small();
            var pine = Tree();
            var file = File.ReadAllBytes(pine);

            yield return Fails("place_on_terrain", new { targets = new[] { pine } }, "is an asset");

            Assert.That(File.ReadAllBytes(pine), Is.EqualTo(file));
        }

        [UnityTest]
        public IEnumerator Undo_of_placing_puts_the_objects_back_as_they_were()
        {
            yield return Small();
            yield return Sculpt(Mountain);
            var rock = Thing("Rock", 60, 300, 100);
            rock.transform.rotation = Quaternion.Euler(10, 20, 30);
            var rotation = rock.transform.rotation;

            yield return Ok("place_on_terrain", new { targets = new[] { "/Rock" }, alignToNormal = true });
            Assert.That(rock.transform.position.y, Is.LessThan(100));

            Revert(Result.RequestId);

            Assert.That(rock.transform.position, Is.EqualTo(new Vector3(60, 300, 100)).Using(Near));
            Assert.That(Quaternion.Angle(rock.transform.rotation, rotation), Is.LessThan(0.01f));
        }

        [UnityTest]
        public IEnumerator An_object_over_no_terrain_stops_the_call_and_nothing_moves()
        {
            yield return Small();
            var good = Thing("Good", 50, 300, 50);
            Thing("Lost", 500, 300, 50);

            yield return Fails("place_on_terrain", new { targets = new[] { "/Good", "/Lost" } }, "'/Lost' is at x 500, z 50, which is over no terrain");

            Assert.That(Result.Error.Hint, Does.Contain("Terrains of the open scenes: /Island (x 0 to 200, z 0 to 200)"));
            Assert.That(good.transform.position, Is.EqualTo(new Vector3(50, 300, 50)).Using(Near));
        }

        [UnityTest]
        public IEnumerator Wrong_targets_are_refused_and_nothing_moves()
        {
            var rock = Thing("Rock", 50, 300, 50);
            yield return Fails("place_on_terrain", new { targets = new[] { "/Rock" } }, "The open scenes have no active terrain");
            yield return Small();

            yield return Fails("place_on_terrain", new { targets = new[] { "/Nothing" } }, "/Nothing", ToolErrorCodes.ObjectNotFound);
            yield return Fails("place_on_terrain", new { targets = new string[0] }, "'targets' must have from 1 to 1000 objects, got 0");
            yield return Fails("place_on_terrain", new { targets = new[] { "/Rock", "/Rock" } }, "is given twice");
            yield return Fails("place_on_terrain", new { targets = new[] { "/Island" } }, "is a terrain");
            yield return Fails("place_on_terrain", new { targets = new[] { "/Rock" }, offset = 2000000 }, "'offset' must be from");

            Assert.That(rock.transform.position, Is.EqualTo(new Vector3(50, 300, 50)).Using(Near));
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
