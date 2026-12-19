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
    /// <summary>get_terrain_info, analyze_terrain and sample_terrain on real terrain assets.</summary>
    public class TerrainAnalysisToolsTests : TerrainBridgeTestBase
    {
        private static readonly object Hill = new { kind = "mountain", center = P(100, 100), radius = 80, height = 60, roughness = 0 };

        // ----- helpers -----

        // 200 x 300 x 200 m, 129 samples, rising by exactly one metre per metre along x: 45 degrees. The user has brushed it and has not saved: the file is flat.
        private IEnumerator Ramp(bool alongZ = false)
        {
            yield return Ok("create_terrain", new { path = Island, size = V(200, 300, 200), heightmapResolution = 129, position = V(0, 0, 0) });
            var heights = new float[129, 129];
            for (var row = 0; row < 129; row++)
            {
                for (var column = 0; column < 129; column++)
                {
                    heights[row, column] = (10 + (alongZ ? row : column) * (200f / 128)) / 300f;
                }
            }

            Load().SetHeights(0, 0, heights);
        }

        private IEnumerator Marked()
        {
            yield return Small();
            yield return SetLayers("Grass", "Rock");
            yield return Ok("sculpt_terrain", new { terrain = "/Island", operations = new[] { Hill }, seed = 1 });
            yield return PaintRules(new object[] { new { layer = 0 }, new { layer = 1, height = new { min = 40, falloff = 0 } } });
        }

        private static string Tree(string name = "Pine", float height = 1)
        {
            var path = $"{Folder}/{name}.prefab";
            if (!File.Exists(path))
            {
                var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
                go.name = name;
                go.transform.localScale = new Vector3(height / 3, height, height / 3);
                go.AddComponent<LODGroup>().SetLODs(new[] { new LOD(0.01f, new[] { go.GetComponent<Renderer>() }) });
                PrefabUtility.SaveAsPrefabAsset(go, path);
                UnityEngine.Object.DestroyImmediate(go);
            }

            return path;
        }

        private static JToken Sampled(JToken data, int index)
        {
            return data["points"][index];
        }

        // ----- the tools -----

        [Test]
        public void Tools_only_read_and_work_in_every_mode()
        {
            var tools = Candidates().Where(c => c.Item1.DeclaringType == typeof(TerrainAnalysisTools)).ToDictionary(c => c.Item2.Name, c => c.Item2);

            Assert.That(tools.Keys, Is.EquivalentTo(new[] { "get_terrain_info", "analyze_terrain", "sample_terrain" }));
            Assert.That(tools.Values.Select(t => (t.Access, t.Modes, t.Category)), Is.All.EqualTo((AccessLevel.ReadOnly, ToolModes.Any, "Terrain")));
            Assert.That(Bridge.Invoker.Find("sample_terrain").ToDescriptor().InputSchema["required"].Values<string>(), Is.EquivalentTo(new[] { "terrain", "points" }));
            Assert.That(Bridge.Invoker.Find("analyze_terrain").ToDescriptor().InputSchema["required"].Values<string>(), Is.EqualTo(new[] { "terrain" }));
        }

        [UnityTest]
        public IEnumerator A_flat_terrain_has_one_height_no_slope_and_all_of_it_is_walkable()
        {
            yield return Small();

            yield return Ok("analyze_terrain", new { terrain = "/Island" });

            var data = Result.Data;
            Assert.That((float)data["minHeight"], Is.EqualTo(25).Within(0.01f));
            Assert.That((float)data["maxHeight"], Is.EqualTo(25).Within(0.01f));
            Assert.That((double)data["averageSlope"], Is.EqualTo(0).Within(0.001));
            Assert.That((float)data["steepestSlope"], Is.EqualTo(0).Within(0.001f));
            Assert.That((double)data["walkableRatio"], Is.EqualTo(1));
            Assert.That((int)data["samples"], Is.EqualTo(129 * 129));
            Assert.That(data["slopeBands"].Select(b => (double)b["share"]), Is.EqualTo(new[] { 1.0, 0, 0, 0, 0 }));
            Assert.That(data["layerShares"], Is.Empty);
            Assert.That(data["warnings"][0].ToString(), Does.Contain("no texture layers"));

            yield return Ok("get_terrain_info", new { terrain = "/Island" });

            data = Result.Data;
            Assert.That((float)data["minHeight"], Is.EqualTo(25).Within(0.01f));
            Assert.That((float)data["size"]["x"], Is.EqualTo(200));
            Assert.That((int)data["heightmapResolution"], Is.EqualTo(129));
            Assert.That((float)data["sampleSpacing"], Is.EqualTo(200f / 128).Within(0.0001f));
            Assert.That(data["layers"], Is.Empty);
            Assert.That((int)data["vegetation"]["trees"], Is.EqualTo(0));
            Assert.That(data["asset"].ToString(), Is.EqualTo(Island));
        }

        [UnityTest]
        public IEnumerator A_slope_of_45_degrees_is_measured_and_walkable_depends_on_the_limit()
        {
            yield return Ramp();

            yield return Ok("analyze_terrain", new { terrain = "/Island", maxSlope = 30 });

            var data = Result.Data;
            Assert.That((double)data["averageSlope"], Is.EqualTo(45).Within(0.5));
            Assert.That((float)data["steepestSlope"], Is.EqualTo(45).Within(0.7f));
            Assert.That((double)data["walkableRatio"], Is.EqualTo(0), "Nothing here is as gentle as 30.");
            Assert.That((float)data["minHeight"], Is.EqualTo(10).Within(0.1f));
            Assert.That((float)data["maxHeight"], Is.EqualTo(210).Within(0.1f));
            Assert.That((float)data["lowest"]["x"], Is.EqualTo(0).Within(0.01f));
            Assert.That((float)data["highest"]["x"], Is.EqualTo(200).Within(0.01f));
            var bands = data["slopeBands"].Select(b => (double)b["share"]).ToArray();
            Assert.That(bands[3] + bands[4], Is.EqualTo(1).Within(1e-9), "30 to 45 or steeper.");
            Assert.That(bands[0] + bands[1] + bands[2], Is.EqualTo(0).Within(1e-9));

            yield return Ok("analyze_terrain", new { terrain = "/Island", maxSlope = 50 });
            Assert.That((double)Result.Data["walkableRatio"], Is.EqualTo(1));
        }

        [UnityTest]
        public IEnumerator A_slope_along_z_counts_as_much_as_one_along_x()
        {
            yield return Ramp(true);

            yield return Ok("analyze_terrain", new { terrain = "/Island" });

            Assert.That((double)Result.Data["averageSlope"], Is.EqualTo(45).Within(0.5));
            Assert.That((float)Result.Data["highest"]["z"], Is.EqualTo(200).Within(0.01f));

            yield return Ok("sample_terrain", new { terrain = "/Island", points = new[] { P(100, 100) } });
            Assert.That((float)Sampled(Result.Data, 0)["slope"], Is.EqualTo(45).Within(0.7f));
        }

        [UnityTest]
        public IEnumerator Info_shows_the_heights_that_are_not_saved_and_changes_nothing()
        {
            yield return Ramp();
            var file = File.ReadAllBytes(Island);
            var before = Bridge.Results.Count;

            yield return Ok("get_terrain_info", new { terrain = "/Island" });

            Assert.That((float)Result.Data["maxHeight"], Is.EqualTo(210).Within(0.1f), "The brush of the user is seen, though the file is flat.");
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file), "A tool that reads must not save.");
            Assert.That(Load().GetHeights(0, 0, 1, 1)[0, 0], Is.EqualTo(10f / 300).Within(1e-4f), "The brush of the user stays.");
        }

        [UnityTest]
        public IEnumerator A_region_is_measured_alone_and_a_region_outside_is_refused()
        {
            yield return Ramp();

            yield return Ok("analyze_terrain", new { terrain = "/Island", region = new { x = 0, z = 0, width = 50, length = 200 } });

            Assert.That((float)Result.Data["maxHeight"], Is.EqualTo(60).Within(0.1f));
            Assert.That((float)Result.Data["region"]["width"], Is.EqualTo(50).Within(1.6f));
            Assert.That((int)Result.Data["samples"], Is.LessThan(129 * 129 / 3));

            yield return Fails("analyze_terrain", new { terrain = "/Island", region = new { x = 900, z = 900, width = 10, length = 10 } }, "No height sample");
            yield return Fails("analyze_terrain", new { terrain = "/Island", maxSlope = 0 }, "'maxSlope' must be above 0");
            yield return Fails("analyze_terrain", new { terrain = "/Island", maxSlope = 91 }, "got 91");
            yield return Fails("analyze_terrain", new { terrain = "/Missing" }, "/Missing", ToolErrorCodes.ObjectNotFound);
        }

        [UnityTest]
        public IEnumerator A_region_smaller_than_the_cells_of_the_maps_is_measured_without_their_shares()
        {
            // A height sample every 3 m, and the centres of the cells of the other maps far from them.
            yield return Ok("create_terrain", new { path = Island, size = V(96, 100, 96), heightmapResolution = 33, position = V(0, 0, 0) });
            Load().alphamapResolution = 16;
            Load().SetDetailResolution(16, 8);
            yield return SetLayers("Grass");
            yield return Ok("scatter_details", new { terrain = "/Island", prefabOrTexture = Texture("Weed", Color.green), density = 1 });

            yield return Ok("analyze_terrain", new { terrain = "/Island", region = new { x = 11.5f, z = 11.5f, width = 1, length = 1 } });

            Assert.That((int)Result.Data["samples"], Is.EqualTo(1));
            Assert.That((float)Result.Data["maxHeight"], Is.EqualTo(25).Within(0.01f));
            Assert.That(Result.Data["layerShares"][0]["share"], Is.Null);
            Assert.That((int)Result.Data["vegetation"]["detailPrototypes"][0]["cells"], Is.EqualTo(0));
            Assert.That(Result.Data["warnings"].Select(w => (string)w), Has.Some.Contains("no cell of the texture map").And.Some.Contains("no cell of the detail map"));
        }

        [UnityTest]
        public IEnumerator Layer_shares_add_up_and_follow_the_painted_rules()
        {
            yield return Marked();

            yield return Ok("analyze_terrain", new { terrain = "/Island" });

            var shares = Result.Data["layerShares"].Select(l => (double)l["share"]).ToArray();
            Assert.That(shares, Has.Length.EqualTo(2));
            Assert.That(shares.Sum(), Is.EqualTo(1).Within(0.01));
            Assert.That(shares[1], Is.InRange(0.01, 0.6), "Rock lies only above 40 m: on the hill.");
            Assert.That(shares[0], Is.GreaterThan(shares[1]));
            Assert.That(Result.Data["layerShares"][1]["name"].ToString(), Does.Contain("Rock"));

            // The corner has no hill: only grass.
            yield return Ok("analyze_terrain", new { terrain = "/Island", region = new { x = 0, z = 0, width = 20, length = 20 } });
            Assert.That((double)Result.Data["layerShares"][1]["share"], Is.EqualTo(0).Within(0.001));
        }

        [UnityTest]
        public IEnumerator Trees_and_grass_are_counted_by_prototype_and_by_region()
        {
            yield return Small();
            var data = Load();
            data.treePrototypes = new[] { new TreePrototype { prefab = AssetDatabase.LoadAssetAtPath<GameObject>(Tree()) } };
            data.SetTreeInstances(
                new[] { 0.1f, 0.2f, 0.9f }.Select(x => new TreeInstance { position = new Vector3(x, 0.25f, 0.5f), widthScale = 1, heightScale = 1, color = Color.white, lightmapColor = Color.white }).ToArray(), false);

            yield return Ok("get_terrain_info", new { terrain = "/Island" });

            Assert.That((int)Result.Data["vegetation"]["trees"], Is.EqualTo(3));
            Assert.That((int)Result.Data["vegetation"]["treePrototypes"][0]["count"], Is.EqualTo(3));
            Assert.That(Result.Data["vegetation"]["treePrototypes"][0]["prefab"].ToString(), Does.EndWith("Pine.prefab"));

            yield return Ok("analyze_terrain", new { terrain = "/Island", region = new { x = 0, z = 0, width = 100, length = 200 } });

            Assert.That((int)Result.Data["vegetation"]["trees"], Is.EqualTo(2), "Those at x 20 and 40.");
        }

        [UnityTest]
        public IEnumerator Places_give_height_slope_and_layer_and_those_outside_are_marked()
        {
            yield return Marked();
            var points = new object[] { P(5, 5), P(100, 100), P(500, 50), P(-1, 50), P(200, 200) };

            yield return Ok("sample_terrain", new { terrain = "/Island", points });

            var data = Result.Data;
            Assert.That(data["points"], Has.Count.EqualTo(5));
            Assert.That((int)data["outside"], Is.EqualTo(2));
            Assert.That((bool)Sampled(data, 0)["inside"], Is.True);
            Assert.That((float)Sampled(data, 0)["height"], Is.EqualTo(25).Within(0.5f));
            Assert.That((float)Sampled(data, 0)["slope"], Is.LessThan(2));
            Assert.That((int)Sampled(data, 0)["dominantLayer"]["index"], Is.EqualTo(0));
            Assert.That((float)Sampled(data, 1)["height"], Is.EqualTo(85).Within(1f), "The top of the hill: 25 and 60.");
            Assert.That((int)Sampled(data, 1)["dominantLayer"]["index"], Is.EqualTo(1));
            Assert.That(Sampled(data, 1)["dominantLayer"]["name"].ToString(), Does.Contain("Rock"));
            Assert.That((float)Sampled(data, 1)["dominantLayer"]["weight"], Is.GreaterThan(0.5f));
            foreach (var outside in new[] { 2, 3 })
            {
                Assert.That((bool)Sampled(data, outside)["inside"], Is.False);
                Assert.That(Sampled(data, outside)["height"] == null || Sampled(data, outside)["height"].Type == JTokenType.Null, Is.True);
                Assert.That(Sampled(data, outside)["dominantLayer"] == null || Sampled(data, outside)["dominantLayer"].Type == JTokenType.Null, Is.True);
            }

            Assert.That((bool)Sampled(data, 4)["inside"], Is.True, "The far edge is on the terrain.");
            Assert.That(data["warnings"][0].ToString(), Does.Contain("2 of 5 places are not over the terrain"));
        }

        [UnityTest]
        public IEnumerator A_terrain_without_layers_has_no_dominant_layer_and_says_so()
        {
            yield return Ramp();

            yield return Ok("sample_terrain", new { terrain = "/Island", points = new[] { P(100, 100) } });

            var point = Sampled(Result.Data, 0);
            Assert.That((float)point["height"], Is.EqualTo(110).Within(0.5f));
            Assert.That((float)point["slope"], Is.EqualTo(45).Within(0.7f));
            Assert.That(point["dominantLayer"] == null || point["dominantLayer"].Type == JTokenType.Null, Is.True);
            Assert.That(Result.Data["warnings"][0].ToString(), Does.Contain("no texture layers"));
        }

        [UnityTest]
        public IEnumerator Bad_points_are_refused()
        {
            yield return Small();

            yield return Fails("sample_terrain", new { terrain = "/Island", points = new object[0] }, "from 1 to 500 places, got 0");
            yield return Fails("sample_terrain", new { terrain = "/Island", points = Enumerable.Range(0, 501).Select(i => P(i % 200, 1)).ToArray() }, "got 501");
            yield return Ok("sample_terrain", new { terrain = "/Island", points = Enumerable.Range(0, 500).Select(i => P(i % 200, 1)).ToArray() });
            Assert.That(Result.Data["points"], Has.Count.EqualTo(500));
            var ex = Assert.Throws<ToolException>(() => Start("sample_terrain", new { terrain = "/Island", points = new[] { new { x = 1 } } }));
            Assert.That(ex.Message, Does.Contain("points[0].z' is required"));
            yield return Fails("sample_terrain", new { terrain = "/Missing", points = new[] { P(1, 1) } }, "/Missing", ToolErrorCodes.ObjectNotFound);
        }

        // One picture of a whole scene, and the numbers that the tools give for what it shows. Run with -Filter Whole_scene; the picture goes to UAB_TERRAIN_PICTURES.
        [UnityTest]
        [Explicit("Makes a picture of a whole landscape for a person to look at.")]
        public IEnumerator Whole_scene_shows_a_mountain_a_valley_and_a_site_without_trees()
        {
            var site = new { x = 150, z = 600, width = 160, length = 160 };
            var siteAndMargin = new { x = 130, z = 580, width = 200, length = 200 };
            yield return Ok("create_terrain", new { path = Island, size = V(1000, 400, 1000), heightmapResolution = 513, position = V(0, -100, 0), baseHeight = 100 });
            yield return Ok("sculpt_terrain", new
            {
                terrain = "/Island",
                seed = 5,
                operations = new object[]
                {
                    new { kind = "noise", scale = 220, octaves = 3, amplitude = 14 },
                    new { kind = "mountain", center = P(740, 700), radius = 320, height = 240, roughness = 0.35f },
                    new { kind = "valley", points = new[] { P(0, 380), P(450, 330), P(1000, 430) }, width = 110, depth = 45 },
                    new { kind = "flatten", rect = site, height = 6, falloff = 30 }
                }
            });
            yield return Ok("set_terrain_layers", new { terrain = "/Island", layers = new object[] { new { diffuse = Texture("Grass", new Color(0.25f, 0.6f, 0.2f)) }, new { diffuse = Texture("Rock", new Color(0.45f, 0.43f, 0.4f)) } } });
            yield return PaintRules(new object[] { new { layer = 0 }, new { layer = 1, slope = new { min = 28, falloff = 8 } } }, null, 5);
            var rules = new { slope = new { max = 22, falloff = 4 }, layers = new[] { 0 }, exclude = new[] { siteAndMargin } };
            yield return Ok("scatter_trees", new { terrain = "/Island", prefabs = new object[] { new { prefab = Tree("Pine", 18) } }, density = 25, minDistance = 6, rules, seed = 5 });
            yield return Ok("scatter_details", new { terrain = "/Island", prefabOrTexture = Texture("Weed", Color.green), rules, density = 0.6f, seed = 5 });

            // Sampled over the whole ground: where it is steep there is rock, where it is gentle there is grass.
            var grid = (from i in Enumerable.Range(0, 40) from j in Enumerable.Range(0, 40) select P(12 + i * 25f, 12 + j * 25f)).Take(500).ToArray();
            yield return Ok("sample_terrain", new { terrain = "/Island", points = grid });
            var points = Result.Data["points"].ToList();
            var steep = points.Where(p => (float)p["slope"] > 35).ToList();
            var gentle = points.Where(p => (float)p["slope"] < 20).ToList();
            Assert.That(steep.Count, Is.GreaterThan(20), "The mountain has steep flanks.");
            Assert.That(gentle.Count, Is.GreaterThan(100));
            Assert.That(steep.Select(p => (int)p["dominantLayer"]["index"]), Is.All.EqualTo(1), "Rock on steep ground.");
            Assert.That(gentle.Select(p => (int)p["dominantLayer"]["index"]), Is.All.EqualTo(0), "Grass on gentle ground.");

            // The samples on the edge look one step outside, where the ground falls away.
            yield return Ok("analyze_terrain", new { terrain = "/Island", region = new { x = 155, z = 605, width = 150, length = 150 } });
            Assert.That((float)Result.Data["steepestSlope"], Is.LessThan(0.5f), "The site is flat.");
            yield return Ok("analyze_terrain", new { terrain = "/Island", region = site });
            Assert.That((int)Result.Data["vegetation"]["trees"], Is.EqualTo(0), "No tree on the site.");
            Assert.That(Result.Data["vegetation"]["detailPrototypes"][0]["cells"].Value<int>(), Is.EqualTo(0), "No grass on the site.");

            yield return Ok("analyze_terrain", new { terrain = "/Island" });
            Assert.That((float)Result.Data["maxHeight"], Is.GreaterThan(150), "A mountain.");
            Assert.That((float)Result.Data["minHeight"], Is.LessThan(-20), "A valley below the ground.");
            Assert.That((int)Result.Data["vegetation"]["trees"], Is.GreaterThan(100));
            TestContext.Out.WriteLine(Result.Data.ToString());

            var directory = Environment.GetEnvironmentVariable("UAB_TERRAIN_PICTURES") ?? Path.GetFullPath(Path.Combine(Application.dataPath, "../../../artifacts/terrain"));
            Directory.CreateDirectory(directory);
            var sun = new GameObject("Sun");
            sun.AddComponent<Light>().type = LightType.Directional;
            sun.transform.rotation = Quaternion.Euler(45, -35, 0);
            Find().detailObjectDistance = 600;
            var png = SceneRenderer.WithCamera(camera =>
            {
                SceneRenderer.Frame(camera, SceneRenderer.BoundsOf(Find().gameObject).Value, 200, 32, 1.5f, false);
                camera.backgroundColor = new Color(0.55f, 0.7f, 0.9f);
                camera.clearFlags = CameraClearFlags.SolidColor;
                return SceneRenderer.Render(camera, 1200, 800);
            });
            File.WriteAllBytes(Path.Combine(directory, "whole-scene.png"), png);
            Assert.That(png.Length, Is.GreaterThan(10000));
        }

        [UnityTest]
        public IEnumerator An_object_that_is_not_a_terrain_is_refused()
        {
            yield return Small();
            new GameObject("Plain");

            yield return Fails("get_terrain_info", new { terrain = "/Plain" }, "not a terrain");
        }
    }
}
