using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Tests;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools.RuleTiles;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.Tilemaps;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools.RuleTiles.Tests
{
    /// <summary>Rule Tiles through the real dispatcher, painted on a map in an empty scene.</summary>
    public sealed class RuleTileToolsTests
    {
        private const string Folder = "Assets/AiBridgeRuleTileTests";
        private const string Ground = Folder + "/Ground.asset";
        private const string PrefsKey = "UnityAiBridge.tests.ruletile";
        private const string Create = "create_rule_tile";
        private const string Map = "/Grid/Ground";

        private DispatcherHarness _bridge;
        private int _number;
        private Tilemap _map;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeRuleTileTests");
            Undo.ClearAll();
            var tools = TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(RuleTileTools) || m.DeclaringType == typeof(TilemapTools))
                .Select(m => (m, m.GetCustomAttribute<BridgeToolAttribute>())).ToList();
            _bridge = new DispatcherHarness(PrefsKey, tools, Path.GetDirectoryName(Application.dataPath), recordChanges: true);
            _number = 0;
            Ok("create_tilemap", new { name = "Ground" });
            _map = GameObject.Find(Map).GetComponent<Tilemap>();
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        [Test]
        public void A_rectangle_gets_its_corners_and_edges_turned_to_each_side()
        {
            var data = Ok(Create, new
            {
                path = Ground, center = MakeSprite("Center"), edges = MakeSprite("Edge"), outerCorners = MakeSprite("Outer"), innerCorners = MakeSprite("Inner"), fallback = MakeSprite("Lone")
            });

            Assert.That((string)data["path"], Is.EqualTo(Ground));
            Assert.That(data["rules"].Select(r => (string)r["role"]), Is.EqualTo(new[] { "outerCorner", "edge", "innerCorner", "center" }));
            Assert.That((string)data["default"], Does.StartWith(Folder + "/Lone.png"));
            Assert.That((string)data["note"], Does.Not.Contain("edges").And.Not.Contain("Inner corners"));
            Assert.That(data["rules"].Select(r => (bool)r["rotated"]), Is.EqualTo(new[] { true, true, true, false }));
            Assert.That(data["rules"].Select(r => ((string)r["sprite"]).Split('#')[0]),
                Is.EqualTo(new[] { "Outer", "Edge", "Inner", "Center" }.Select(n => Folder + "/" + n + ".png")));
            Paint(0, 0, 4, 3);

            // Five cells wide, four high: (0, 0) is the bottom left corner.
            Assert.That(Cell(0, 3), Is.EqualTo(("Outer", 0)));
            Assert.That(Cell(4, 3), Is.EqualTo(("Outer", 270)));
            Assert.That(Cell(4, 0), Is.EqualTo(("Outer", 180)));
            Assert.That(Cell(0, 0), Is.EqualTo(("Outer", 90)));
            for (var x = 1; x <= 3; x++)
            {
                Assert.That(Cell(x, 3), Is.EqualTo(("Edge", 0)), "top");
                Assert.That(Cell(x, 0), Is.EqualTo(("Edge", 180)), "bottom");
                Assert.That(Cell(x, 1), Is.EqualTo(("Center", 0)));
                Assert.That(Cell(x, 2), Is.EqualTo(("Center", 0)));
            }

            for (var y = 1; y <= 2; y++)
            {
                Assert.That(Cell(0, y), Is.EqualTo(("Edge", 90)), "left");
                Assert.That(Cell(4, y), Is.EqualTo(("Edge", 270)), "right");
            }

            _map.SetTile(new Vector3Int(10, 10, 0), AssetDatabase.LoadAssetAtPath<RuleTile>(Ground));
            Assert.That(Cell(10, 10), Is.EqualTo(("Lone", 0)), "a lone tile fits no rule");
        }

        [Test]
        public void The_corner_inside_of_a_room_with_a_wing_gets_the_inner_corner()
        {
            Ok(Create, new { path = Ground, center = MakeSprite("Center"), edges = MakeSprite("Edge"), outerCorners = MakeSprite("Outer"), innerCorners = MakeSprite("Inner") });
            // Six wide and two high, with a wing of three on the left that goes two cells higher.
            Paint(0, 0, 5, 1);
            Paint(0, 2, 2, 3);

            Assert.That(Cell(2, 1), Is.EqualTo(("Inner", 270)), "only the cell up and to the right is empty");
            Assert.That(Cell(2, 2), Is.EqualTo(("Edge", 270)));
            Assert.That(Cell(3, 1), Is.EqualTo(("Edge", 0)));
            Assert.That(Cell(5, 1), Is.EqualTo(("Outer", 270)));
            Assert.That(Cell(1, 1), Is.EqualTo(("Center", 0)));

            _map.ClearAllTiles();
            var plain = Folder + "/NoInner.asset";
            Ok(Create, new { path = plain, center = MakeSprite("Center"), edges = MakeSprite("Edge"), outerCorners = MakeSprite("Outer") });
            Paint(0, 0, 5, 1, plain);
            Paint(0, 2, 2, 3, plain);

            Assert.That(Cell(2, 1), Is.EqualTo(("Center", 0)), "without innerCorners");
        }

        [Test]
        public void Another_tile_next_to_a_rule_tile_counts_as_empty()
        {
            Ok(Create, new { path = Ground, center = MakeSprite("Center"), edges = MakeSprite("Edge"), outerCorners = MakeSprite("Outer") });
            Ok("create_tiles", new { sprites = new[] { MakeSprite("Rock") }, folder = Folder });
            Paint(0, 0, 3, 2);

            Paint(0, 3, 3, 3, Folder + "/Rock.asset");

            Assert.That(Cell(1, 2), Is.EqualTo(("Edge", 0)), "the top of the area stays an edge");
            Assert.That(Cell(0, 2), Is.EqualTo(("Outer", 0)));
        }

        [Test]
        public void Without_edges_the_edges_show_the_fallback()
        {
            var data = Ok(Create, new { path = Ground, center = MakeSprite("Center"), outerCorners = MakeSprite("Outer"), fallback = MakeSprite("Lone") });

            Assert.That(data["rules"].Select(r => (string)r["role"]), Is.EqualTo(new[] { "outerCorner", "center" }));
            Assert.That((string)data["note"], Does.Contain("/Lone.png").And.Contain(": edges, ").And.Contain("Inner corners show the center sprite"));
            Paint(0, 0, 4, 3);

            Assert.That(Cell(2, 3), Is.EqualTo(("Lone", 0)));
            Assert.That(Cell(0, 1), Is.EqualTo(("Lone", 0)));
            Assert.That(Cell(0, 3), Is.EqualTo(("Outer", 0)));
            Assert.That(Cell(2, 2), Is.EqualTo(("Center", 0)));

            var center = Ok(Create, new { path = Folder + "/Plain.asset", center = MakeSprite("Center") });

            Assert.That((string)center["default"], Does.StartWith(Folder + "/Center.png"));
            Assert.That((string)center["note"], Does.Contain("outer corners and edges"));
            var plain = AssetDatabase.LoadAssetAtPath<RuleTile>(Folder + "/Plain.asset");
            Assert.That(plain.m_DefaultSprite.name, Is.EqualTo("Center"));
            Assert.That(plain.m_TilingRules, Has.Count.EqualTo(1));
        }

        [Test]
        public void Wrong_sprites_and_paths_make_no_file()
        {
            var center = MakeSprite("Center");
            var plain = Folder + "/Plain.png";
            TileTestSprites.WritePicture(plain);
            AssetDatabase.ImportAsset(plain);
            Ok(Create, new { path = Folder + "/Taken.asset", center });

            Fails(new { path = Ground, center, edges = plain }, "has no Sprite");
            Fails(new { path = Ground, center = Folder + "/Missing.png" }, "There is no asset", ErrorCodes.ObjectNotFound);
            Fails(new { path = Folder + "/Ground.tile", center }, "must end with .asset");
            Fails(new { path = Folder + "/Nowhere/Ground.asset", center }, "does not exist");
            Fails(new { path = Folder + "/Taken.asset", center }, "already exists", ErrorCodes.AssetExists);

            Fails(new { path = Ground, center, outerCorners = plain }, "has no Sprite");
            Fails(new { path = Ground, center, innerCorners = plain }, "has no Sprite");
            Fails(new { path = Ground, center, fallback = plain }, "has no Sprite");

            Assert.That(AssetDatabase.AssetPathExists(Ground), Is.False);
        }

        [Test]
        public void Undoing_the_call_removes_the_file()
        {
            var id = "r" + (_number + 1);
            Ok(Create, new { path = Ground, center = MakeSprite("Center") });

            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(id, false, false);
            AssetDatabase.Refresh();

            Assert.That(report.Problems, Is.Null);
            Assert.That(File.Exists(Ground), Is.False);
            Assert.That(AssetDatabase.AssetPathExists(Ground), Is.False);
        }

        [Test]
        public void The_tool_is_built_in_and_wins_over_a_tool_of_the_project_with_its_name()
        {
            var real = TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(RuleTileTools)).Select(m => (m, m.GetCustomAttribute<BridgeToolAttribute>())).Single();
            var foreign = (typeof(Game.LevelTools).GetMethod(nameof(Game.LevelTools.Make)), new BridgeToolAttribute(Create, "Test tool"));
            // By the full name alone the tool of the project would be the first one.
            Assert.That(string.CompareOrdinal(typeof(Game.LevelTools).FullName, typeof(RuleTileTools).FullName), Is.LessThan(0));

            LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex(@"Tool 'create_rule_tile' \(Game\.LevelTools\.Make\).*already taken"));
            var registry = ToolRegistry.Build(new[] { foreign, real });

            Assert.That(registry.TryGet(Create, out var tool), Is.True);
            Assert.That(tool.Method.DeclaringType, Is.EqualTo(typeof(RuleTileTools)));
            Assert.That((real.Item2.Access, real.Item2.Modes, real.Item2.Category), Is.EqualTo((AccessLevel.AssetWrite, ToolModes.Edit, "Tilemap")));
            Assert.That(ToolRegistry.Build(BatchTests.AllTools()).TryGet(Create, out _), Is.True, "among all tools of the editor");
        }

        // Paints the Rule Tile through paint_tiles, from min to max, both included.
        private void Paint(int xMin, int yMin, int xMax, int yMax, string tile = Ground)
        {
            Ok("paint_tiles", new { target = Map, ops = new[] { new { kind = "rect", tile, from = new { x = xMin, y = yMin }, to = new { x = xMax, y = yMax } } } });
        }

        // The sprite that the cell shows and how far it is turned, in degrees counterclockwise.
        private (string, int) Cell(int x, int y)
        {
            var cell = new Vector3Int(x, y, 0);
            var sprite = _map.GetSprite(cell);
            var angle = Mathf.RoundToInt(_map.GetTransformMatrix(cell).rotation.eulerAngles.z);
            return (sprite != null ? sprite.name : null, ((angle % 360) + 360) % 360);
        }

        private static string MakeSprite(string name)
        {
            return TileTestSprites.Make(Folder, name);
        }

        private JToken Ok(string tool, object args)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.True, result.Error?.Message + " " + result.Error?.Hint);
            return result.Data;
        }

        private void Fails(object args, string text, string code = ErrorCodes.InvalidArguments)
        {
            var result = Call(Create, args);
            Assert.That(result.Ok, Is.False, $"{JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            Assert.That(result.Error.Message, Does.Contain(text));
        }

        private ResultMessage Call(string tool, object args)
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue("r" + ++_number, tool, JObject.FromObject(args));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            return _bridge.Results.Last();
        }
    }
}

namespace Game
{
    /// <summary>A tool of a project that has taken the name of a tool of the bridge.</summary>
    internal static class LevelTools
    {
        public static UnityAiBridge.Sdk.ToolResult Make() => UnityAiBridge.Sdk.ToolResult.Ok();
    }
}
