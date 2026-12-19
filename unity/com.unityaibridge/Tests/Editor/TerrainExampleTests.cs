using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>The example of docs/terrain.md is called as it is written there; only the folder of the assets is another one.</summary>
    public class TerrainExampleTests : TerrainBridgeTestBase
    {
        [UnityTest]
        public IEnumerator The_island_of_the_documentation_can_be_built_as_it_is_written()
        {
            var document = Path.GetFullPath(Path.Combine(Application.dataPath, "../../../docs/terrain.md"));
            if (!File.Exists(document))
            {
                Assert.Ignore("The package is not in its repository.");
            }

            foreach (var name in new[] { "Grass", "Rock", "Snow", "GrassBlade" })
            {
                Texture(name, Color.green);
            }

            var tree = GameObject.CreatePrimitive(PrimitiveType.Cube);
            tree.AddComponent<LODGroup>().SetLODs(new[] { new LOD(0.01f, new[] { tree.GetComponent<Renderer>() }) });
            PrefabUtility.SaveAsPrefabAsset(tree, Folder + "/Pine.prefab");
            UnityEngine.Object.DestroyImmediate(tree);

            var block = Regex.Match(File.ReadAllText(document).Replace("\r", ""), "```json\n(.*?)```", RegexOptions.Singleline).Groups[1].Value;
            block = block.Replace("Assets/Terrain/", Folder + "/").Replace("Assets/Trees/", Folder + "/");
            var calls = Regex.Matches(block, @"^([a-z_]+)\s+(\{.*?)(?=^[a-z_]+\s+\{|\z)", RegexOptions.Multiline | RegexOptions.Singleline).Cast<Match>()
                .Select(m => (Tool: m.Groups[1].Value, Args: JObject.Parse(m.Groups[2].Value))).ToList();
            Assert.That(calls.Select(c => c.Tool), Is.EqualTo(new[] { "create_terrain", "sculpt_terrain", "set_terrain_layers", "paint_terrain", "scatter_trees", "scatter_details", "analyze_terrain" }));
            var sand = new { x = 215, z = 265, width = 70, length = 70 };

            foreach (var (tool, args) in calls)
            {
                yield return Ok(tool, args);
                Assert.That(Result.Data["warnings"], Is.Null, tool);
                if (tool == "scatter_trees" || tool == "scatter_details")
                {
                    Assert.That((int)(Result.Data["placed"] ?? Result.Data["plantedCells"]), Is.GreaterThan(1000), tool);
                }
            }

            Assert.That(Result.Data["layerShares"].Select(l => (double)l["share"]), Is.All.GreaterThan(0.001), "Grass, rock and snow.");
            Assert.That((float)Result.Data["maxHeight"], Is.GreaterThan(180));
            yield return Ok("analyze_terrain", new { terrain = "/Island", region = sand });
            Assert.That((float)Result.Data["steepestSlope"], Is.LessThan(1), "The site is flat.");
            Assert.That((float)Result.Data["maxHeight"], Is.EqualTo(12).Within(0.1f));
            Assert.That(((int)Result.Data["vegetation"]["trees"], (int)Result.Data["vegetation"]["detailPrototypes"][0]["cells"]), Is.EqualTo((0, 0)), "Nothing grows on the site.");
        }
    }
}
