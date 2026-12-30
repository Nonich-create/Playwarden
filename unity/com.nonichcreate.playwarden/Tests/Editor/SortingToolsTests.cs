using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playwarden.Editor.Journal;
using Playwarden.Editor.Tests.Dispatching;
using Playwarden.Protocol;
using Playwarden.Sdk;
using Playwarden.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Tilemaps;
using Object = UnityEngine.Object;

namespace Playwarden.Editor.Tests
{
    /// <summary>The order that get_draw_order tells, checked by hand and against pictures of a camera.</summary>
    public class SortingToolsTests
    {
        private const string Folder = "Assets/PlaywardenSortingTests";
        private const string PrefsKey = "Playwarden.tests.sorting";
        private const string TagFile = "ProjectSettings/TagManager.asset";
        private const string GraphicsFile = "ProjectSettings/GraphicsSettings.asset";
        private const string Tool = "get_draw_order";

        private readonly List<Object> _made = new List<Object>();
        private DispatcherHarness _bridge;
        private TestPipeline _pipeline;
        private TransparencySortMode _oldMode;
        private Vector3 _oldAxis;
        private byte[] _tags;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Undo.ClearAll();
            _oldMode = GraphicsSettings.transparencySortMode;
            _oldAxis = GraphicsSettings.transparencySortAxis;
            _tags = File.ReadAllBytes(Full(TagFile));
            _bridge = new DispatcherHarness(PrefsKey, Candidates(typeof(SortingTools), typeof(SettingsTools), typeof(TilemapTools)), ProjectRoot());
            _bridge.Policy.SetLevel(AccessLevel.ProjectSettingsWrite, true);
            _number = 0;

            // Left by a run that was stopped.
            AssetDatabase.DeleteAsset(Folder);
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            _pipeline?.Dispose();
            _pipeline = null;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            _made.ForEach(Object.DestroyImmediate);
            _made.Clear();
            AssetDatabase.DeleteAsset(Folder);
            GraphicsSettings.transparencySortMode = _oldMode;
            GraphicsSettings.transparencySortAxis = _oldAxis;
            if (!SettingsSections.Differs(GraphicsFile))
            {
                // As in the file again: not unsaved work of the user.
                AssetDatabase.LoadAllAssetsAtPath(GraphicsFile).Where(o => o != null).ToList().ForEach(EditorUtility.ClearDirty);
            }

            if (!File.ReadAllBytes(Full(TagFile)).SequenceEqual(_tags))
            {
                File.WriteAllBytes(Full(TagFile), _tags);
                SettingsMemory.Reload(ProjectRoot(), new List<string> { TagFile });
            }

            Undo.ClearAll();
        }

        [Test]
        public void The_tool_only_reads_and_works_in_any_mode()
        {
            var tool = Candidates(typeof(SortingTools)).Single().Item2;

            Assert.That((tool.Name, tool.Access, tool.Modes), Is.EqualTo((Tool, AccessLevel.ReadOnly, ToolModes.Any)));
        }

        [Test]
        public void Layers_go_before_orders_and_orders_before_depth()
        {
            Ok("set_settings", new { name = "TagsAndLayers", values = new { addSortingLayers = new[] { "PlaywardenHeroes" } } });
            Ok("create_tilemap", new { name = "Ground", sortingLayer = "PlaywardenHeroes", sortingOrder = -9 });
            Sprite("Near", Color.red, new Vector3(0, 0, -5));
            Sprite("Over", Color.red, new Vector3(0, 0, 5), 1);
            Sprite("Far", Color.red, new Vector3(0, 0, 3));

            var data = Ok(Tool, new { });

            Assert.That(Paths(data), Is.EqualTo(new[] { "/Far", "/Near", "/Over", "/Grid/Ground" }));
            Assert.That(data["layers"].Select(l => (string)l), Is.EqualTo(SortingLayer.layers.Select(l => l.name)));
            Assert.That((string)data["layers"].Last(), Is.EqualTo("PlaywardenHeroes"));
            Assert.That(data["items"].Select(i => (string)i["layer"]), Is.EqualTo(new[] { "Default", "Default", "Default", "PlaywardenHeroes" }));
            Assert.That(data["items"].Select(i => (int)i["order"]), Is.EqualTo(new[] { 0, 0, 1, -9 }));
            Assert.That((float)data["items"][0]["depth"], Is.EqualTo(3f).Within(0.001f));
            Assert.That((float)data["items"][1]["depth"], Is.EqualTo(-5f).Within(0.001f));
            Assert.That((string)data["items"][1]["id"], Is.Not.Empty);
            Assert.That((string)data["source"], Is.EqualTo("GraphicsSettings"));
            Assert.That((int)data["total"], Is.EqualTo(4));
            Assert.That(data["nextCursor"], Is.Null);
            Assert.That(data["camera"], Is.Null);
        }

        [Test]
        public void The_custom_axis_of_the_Graphics_settings_puts_the_lower_sprite_on_top()
        {
            SetAxis(new Vector3(0, 1, 0));
            Sprite("Low", Color.red, new Vector3(0, -1, 9));
            Sprite("High", Color.red, new Vector3(0, 1, -9));

            var data = Ok(Tool, new { });

            Assert.That(Paths(data), Is.EqualTo(new[] { "/High", "/Low" }));
            Assert.That((string)data["sortMode"], Is.EqualTo("customAxis"));
            Assert.That(((float)data["sortAxis"]["x"], (float)data["sortAxis"]["y"], (float)data["sortAxis"]["z"]), Is.EqualTo((0f, 1f, 0f)));
            Assert.That((string)data["source"], Is.EqualTo("GraphicsSettings"));
            Assert.That((float)data["items"][0]["depth"], Is.EqualTo(1f).Within(0.001f));
        }

        [TestCase(true, "orthographic")]
        [TestCase(false, "perspective")]
        public void The_default_mode_measures_from_the_camera_of_the_scene(bool orthographic, string kind)
        {
            GraphicsSettings.transparencySortMode = TransparencySortMode.Default;
            var camera = new GameObject("Eye").AddComponent<Camera>();
            camera.orthographic = orthographic;
            camera.transform.position = new Vector3(0, 0, -10);
            Sprite("Aside", Color.red, new Vector3(8, 0, 0));
            Sprite("Center", Color.red, new Vector3(0, 0, 1));

            var data = Ok(Tool, new { });

            Assert.That((string)data["sortMode"], Is.EqualTo("default"));
            Assert.That((string)data["camera"]["name"], Is.EqualTo("Eye"));
            Assert.That(data["sortAxis"] != null, Is.EqualTo(orthographic));
            Assert.That(Paths(data), Is.EqualTo(orthographic ? new[] { "/Center", "/Aside" } : new[] { "/Aside", "/Center" }), kind);
            Assert.That((float)data["items"].Single(i => (string)i["path"] == "/Center")["depth"], Is.EqualTo(11f).Within(0.001f));
        }

        [Test]
        public void The_main_camera_is_taken_and_depth_is_along_its_view()
        {
            GraphicsSettings.transparencySortMode = TransparencySortMode.Orthographic;
            new GameObject("Other").AddComponent<Camera>();
            var camera = new GameObject("Eye") { tag = "MainCamera" }.AddComponent<Camera>();
            camera.orthographic = false;
            camera.transform.SetPositionAndRotation(new Vector3(-10, 0, 0), Quaternion.Euler(0, 90, 0));
            Sprite("Close", Color.red, new Vector3(1, 0, 9));
            Sprite("Distant", Color.red, new Vector3(5, 0, -9));

            var data = Ok(Tool, new { });

            Assert.That((string)data["sortMode"], Is.EqualTo("orthographic"));
            Assert.That((string)data["camera"]["name"], Is.EqualTo("Eye"));
            Assert.That((float)data["sortAxis"]["x"], Is.EqualTo(1f).Within(0.001f), "the mode counts, not the projection of the camera");
            Assert.That(Paths(data), Is.EqualTo(new[] { "/Distant", "/Close" }));
            Assert.That((float)data["items"][1]["depth"], Is.EqualTo(11f).Within(0.001f));
        }

        [Test]
        public void Without_a_camera_the_perspective_mode_measures_along_z()
        {
            GraphicsSettings.transparencySortMode = TransparencySortMode.Perspective;
            Sprite("Near", Color.red, new Vector3(50, 0, -1));
            Sprite("Far", Color.red, new Vector3(0, 0, 1));

            var data = Ok(Tool, new { });

            Assert.That(Paths(data), Is.EqualTo(new[] { "/Far", "/Near" }));
            Assert.That(data["camera"], Is.Null);
            Assert.That((float)data["sortAxis"]["z"], Is.EqualTo(1f));
        }

        [Test]
        public void The_sorting_fudge_of_an_effect_makes_it_farther()
        {
            SetAxis(new Vector3(0, 1, 0));
            Sprite("Hero", Color.red, new Vector3(0, 1, 0));
            var effect = new GameObject("Effect").AddComponent<ParticleSystem>().GetComponent<ParticleSystemRenderer>();
            effect.sharedMaterial = Keep(new Material(Shader.Find("Sprites/Default")));

            Assert.That(Paths(Ok(Tool, new { })), Is.EqualTo(new[] { "/Hero", "/Effect" }));
            effect.sortingFudge = 100;

            Assert.That(Paths(Ok(Tool, new { })), Is.EqualTo(new[] { "/Effect", "/Hero" }));
        }

        [Test]
        public void A_sorting_group_stands_in_the_order_as_one_renderer()
        {
            SetAxis(new Vector3(0, 1, 0));
            var hero = Group("Hero", new Vector3(0, 0, 0), 2);
            Sprite("Hat", Color.red, new Vector3(0, 5, 0), 50, hero);
            Sprite("Body", Color.red, new Vector3(0, -5, 0), -50, hero);
            Sprite("Below", Color.red, Vector3.zero, 1);
            Sprite("Above", Color.red, Vector3.zero, 3);
            Sprite("Front", Color.red, new Vector3(0, -1, 0), 2);

            var data = Ok(Tool, new { });

            Assert.That(Paths(data), Is.EqualTo(new[] { "/Below", "/Hero/Body", "/Hero/Hat", "/Front", "/Above" }));
            var hat = data["items"][2];
            Assert.That((int)hat["order"], Is.EqualTo(50), "the order of the renderer itself");
            Assert.That(((string)hat["group"]["path"], (int)hat["group"]["order"], (string)hat["group"]["layer"]), Is.EqualTo(("/Hero", 2, "Default")));
            Assert.That((float)hat["depth"], Is.EqualTo(0f).Within(0.001f), "the depth of the group");
            Assert.That(data["items"][0]["group"], Is.Null);
            Assert.That(data["items"].Select(i => i["tied"]), Is.All.Null);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void A_nested_group_stays_in_its_parent_unless_it_is_sorted_at_the_root(bool atRoot)
        {
            var hero = Group("Hero", Vector3.zero, 0);
            Sprite("Cape", Color.red, Vector3.zero, 3, hero);
            Sprite("Glow", Color.red, Vector3.zero, 9, hero);
            var weapon = Group("Weapon", Vector3.zero, 5, hero);
            weapon.GetComponent<SortingGroup>().sortAtRoot = atRoot;
            Sprite("Blade", Color.red, Vector3.zero, 100, weapon);
            Sprite("Outside", Color.red, Vector3.zero, 1);

            var data = Ok(Tool, new { });

            Assert.That(Paths(data), Is.EqualTo(atRoot
                ? new[] { "/Hero/Cape", "/Hero/Glow", "/Outside", "/Hero/Weapon/Blade" }
                : new[] { "/Hero/Cape", "/Hero/Weapon/Blade", "/Hero/Glow", "/Outside" }));
            Assert.That((string)data["items"].Single(i => ((string)i["path"]).EndsWith("Blade"))["group"]["path"], Is.EqualTo(atRoot ? "/Hero/Weapon" : "/Hero"));
        }

        [Test]
        public void A_switched_off_group_does_not_count()
        {
            var hero = Group("Hero", Vector3.zero, 9);
            hero.GetComponent<SortingGroup>().enabled = false;
            Sprite("Body", Color.red, Vector3.zero, 0, hero);
            Sprite("Other", Color.red, Vector3.zero, 1);

            var data = Ok(Tool, new { });

            Assert.That(Paths(data), Is.EqualTo(new[] { "/Hero/Body", "/Other" }));
            Assert.That(data["items"][0]["group"], Is.Null);
        }

        [Test]
        public void A_tie_is_told()
        {
            Sprite("First", Color.red, Vector3.zero);
            Sprite("Second", Color.red, new Vector3(3, 3, 0));
            Sprite("Third", Color.red, new Vector3(0, 0, -1));

            var data = Ok(Tool, new { });

            Assert.That(Paths(data), Is.EqualTo(new[] { "/First", "/Second", "/Third" }));
            Assert.That(data["items"].Select(i => (bool?)i["tied"]), Is.EqualTo(new bool?[] { null, true, null }));
            Assert.That((bool)Ok(Tool, new { limit = 1, cursor = "1" })["items"][0]["tied"], Is.True, "also when the item before it is on another page");
        }

        [Test]
        public void Only_what_is_drawn_is_in_the_order()
        {
            Sprite("Shown", Color.red, Vector3.zero);
            Sprite("Off", Color.red, Vector3.zero).enabled = false;
            Sprite("Hidden", Color.red, Vector3.zero).forceRenderingOff = true;
            Sprite("Inactive", Color.red, Vector3.zero).gameObject.SetActive(false);
            Sprite("Empty", Color.red, Vector3.zero).sprite = null;
            // A mask is not drawn, also with a transparent material.
            var mask = new GameObject("Mask").AddComponent<SpriteMask>();
            mask.sprite = Square(0.5f);
            mask.sharedMaterial = Keep(new Material(Shader.Find("Sprites/Default")) { renderQueue = 3100 });
            GameObject.CreatePrimitive(PrimitiveType.Cube).name = "Opaque";
            GameObject.CreatePrimitive(PrimitiveType.Cube).name = "Glass";
            GameObject.Find("/Glass").GetComponent<Renderer>().sharedMaterial = Keep(new Material(Shader.Find("Sprites/Default")) { renderQueue = 3100 });

            var data = Ok(Tool, new { });

            Assert.That(Paths(data), Is.EqualTo(new[] { "/Shown", "/Glass" }));
            Assert.That(data["items"][0]["queue"], Is.Null);
            Assert.That((int)data["items"][1]["queue"], Is.EqualTo(3100));
        }

        [Test]
        public void Targets_an_area_and_pages_choose_the_items()
        {
            var team = new GameObject("Team");
            Sprite("Left", Color.red, new Vector3(-5, 0, 0), 1, team);
            Sprite("Right", Color.red, new Vector3(5, 0, 0), 2, team);
            Sprite("Other", Color.red, new Vector3(5, 0, 0), 3);

            Assert.That(Paths(Ok(Tool, new { targets = new[] { "/Team", "/Team/Left" } })), Is.EqualTo(new[] { "/Team/Left", "/Team/Right" }));
            Assert.That(Paths(Ok(Tool, new { area = new { min = new { x = 4, y = -1 }, max = new { x = 6, y = 1 } } })), Is.EqualTo(new[] { "/Team/Right", "/Other" }));
            Assert.That(Paths(Ok(Tool, new { targets = new[] { "/Team" }, area = new { min = new { x = 5, y = 0 }, max = new { x = 5, y = 0 } } })), Is.EqualTo(new[] { "/Team/Right" }));
            Assert.That(Paths(Ok(Tool, new { area = new { min = new { x = 40, y = 40 }, max = new { x = 41, y = 41 } } })), Is.Empty);

            var page = Ok(Tool, new { limit = 2 });
            Assert.That(Paths(page), Is.EqualTo(new[] { "/Team/Left", "/Team/Right" }));
            Assert.That(((int)page["total"], (string)page["nextCursor"]), Is.EqualTo((3, "2")));
            page = Ok(Tool, new { limit = 2, cursor = "2" });
            Assert.That(Paths(page), Is.EqualTo(new[] { "/Other" }));
            Assert.That(page["nextCursor"], Is.Null);
        }

        [Test]
        public void Wrong_arguments_are_refused()
        {
            new GameObject("Nothing");

            Fails(new { targets = new string[0] }, "'targets' is empty");
            Fails(new { targets = new[] { "/Nothing" } }, "no renderer that is drawn");
            Fails(new { targets = new[] { "/Missing" } }, "/Missing", ErrorCodes.ObjectNotFound);
            AssetDatabase.CreateFolder("Assets", "PlaywardenSortingTests");
            var prefab = Folder + "/Hero.prefab";
            var hero = new GameObject("Hero", typeof(SpriteRenderer));
            PrefabUtility.SaveAsPrefabAsset(hero, prefab);
            Object.DestroyImmediate(hero);
            Fails(new { targets = new[] { prefab } }, "is an asset");
            Fails(new { area = new { min = new { x = 1, y = 0 }, max = new { x = 0, y = 1 } } }, "'area'");
            Fails(new { limit = 0 }, "'limit'");
        }

        [TestCase("chunk", false)]
        [TestCase("individual", true)]
        public void A_map_that_sorts_each_tile_tells_the_depths_of_its_tiles(string renderMode, bool expected)
        {
            SetAxis(new Vector3(0, 1, 0));
            Ok("create_tilemap", new { name = "Ground", layout = "isometric", renderMode });
            var tile = Keep(ScriptableObject.CreateInstance<Tile>());
            tile.sprite = Square(0.5f);
            var map = GameObject.Find("/Grid/Ground").GetComponent<Tilemap>();
            map.SetTile(Vector3Int.zero, tile);
            map.SetTile(new Vector3Int(6, 6, 0), tile);

            var item = Ok(Tool, new { })["items"].Single();

            Assert.That((string)item["path"], Is.EqualTo("/Grid/Ground"));
            Assert.That(item["tile"], Is.Null);
            Assert.That(item["tileDepths"] != null, Is.EqualTo(expected));
            if (expected)
            {
                Assert.That((float)item["tileDepths"]["min"], Is.LessThanOrEqualTo(map.GetCellCenterWorld(Vector3Int.zero).y));
                Assert.That((float)item["tileDepths"]["max"], Is.GreaterThanOrEqualTo(map.GetCellCenterWorld(new Vector3Int(6, 6, 0)).y));
            }
        }

        [Test]
        public void In_an_area_a_sprite_stands_between_the_tiles_of_a_map()
        {
            SetAxis(new Vector3(0, 1, 0));
            var map = Map("Ground", "isometric", "individual");
            // Their places are 0, 0.25 and 0, 3.25; the pictures are two units high.
            map.SetTile(Vector3Int.zero, ColorTile("Front", Color.red));
            map.SetTile(new Vector3Int(6, 6, 0), ColorTile("Back", Color.blue));
            Sprite("Hero", Color.green, new Vector3(0, 1, 0));

            var all = Ok(Tool, new { area = Area(-0.5f, 0, 0.5f, 3) });
            var top = Ok(Tool, new { area = Area(-0.5f, 3, 0.5f, 3.1f) });
            var gap = Ok(Tool, new { area = Area(-0.5f, 2.1f, 0.5f, 2.2f) });

            Assert.That(Paths(all), Is.EqualTo(new[] { "/Grid/Ground", "/Hero", "/Grid/Ground" }));
            Assert.That((string)all["items"][0]["tile"]["name"], Is.EqualTo("Back"));
            Assert.That(((int)all["items"][0]["tile"]["x"], (int)all["items"][0]["tile"]["y"], (int)all["items"][0]["tile"]["z"]), Is.EqualTo((6, 6, 0)));
            Assert.That((float)all["items"][0]["depth"], Is.EqualTo(3.25f).Within(0.001f));
            Assert.That(all["items"][0]["tileDepths"], Is.Null);
            Assert.That(all["items"][1]["tile"], Is.Null);
            Assert.That((string)all["items"][2]["tile"]["name"], Is.EqualTo("Front"));
            Assert.That((int)all["total"], Is.EqualTo(3));
            Assert.That(top["items"].Select(i => (string)i["tile"]["name"]), Is.EqualTo(new[] { "Back" }));
            Assert.That(Paths(gap), Is.Empty, "the map has no tile there");
        }

        [Test]
        public void In_an_area_a_tall_tile_counts_also_above_the_cells_of_its_map()
        {
            Map("Ground", "isometric", "individual").SetTile(Vector3Int.zero, ColorTile("Tree", Color.red, 0, 4));

            var top = Ok(Tool, new { area = Area(-0.1f, 4, 0.1f, 4.1f) });

            Assert.That(top["items"].Select(i => (string)i["tile"]["name"]), Is.EqualTo(new[] { "Tree" }));
        }

        [Test]
        public void In_an_area_a_chunk_map_is_one_item_and_only_where_it_has_a_tile()
        {
            var map = Map("Ground", "rectangle", "chunk");
            map.SetTile(Vector3Int.zero, ColorTile("Tile", Color.red));
            map.SetTile(new Vector3Int(9, 0, 0), ColorTile("Tile", Color.red));

            var tile = Ok(Tool, new { area = Area(0, 0, 9, 1) });
            var gap = Ok(Tool, new { area = Area(4, 0, 5, 1) });

            Assert.That(Paths(tile), Is.EqualTo(new[] { "/Grid/Ground" }));
            Assert.That(tile["items"][0]["tile"], Is.Null);
            Assert.That(Paths(gap), Is.Empty);
        }

        [Test]
        public void Tiles_of_equal_depth_follow_the_sort_order_of_the_map_and_layers_are_tied()
        {
            SetAxis(new Vector3(0, 1, 0));
            var map = Map("Ground", "isometric", "individual");
            var tile = ColorTile("Tile", Color.red);
            foreach (var cell in new[] { new Vector3Int(0, 0, 1), new Vector3Int(1, 0, 0), new Vector3Int(0, 1, 0), Vector3Int.zero })
            {
                map.SetTile(cell, tile);
            }

            var items = Ok(Tool, new { area = Area(-1, -1, 1, 1) })["items"];

            Assert.That(
                items.Select(i => ((int)i["tile"]["x"], (int)i["tile"]["y"], (int)i["tile"]["z"])),
                Is.EqualTo(new[] { (0, 1, 0), (1, 0, 0), (0, 0, 0), (0, 0, 1) }));
            Assert.That(items.Select(i => (bool?)i["tied"]), Is.EqualTo(new bool?[] { null, null, null, true }));
        }

        [TestCase(TilemapRenderer.SortOrder.TopRight, "1,1 0,1 1,0 0,0", "Red")]
        [TestCase(TilemapRenderer.SortOrder.TopLeft, "0,1 1,1 0,0 1,0", "Green")]
        [TestCase(TilemapRenderer.SortOrder.BottomLeft, "0,0 1,0 0,1 1,1", "Yellow")]
        [TestCase(TilemapRenderer.SortOrder.BottomRight, "1,0 0,0 1,1 0,1", "Blue")]
        public void Each_sort_order_of_a_map_orders_its_tiles_of_equal_depth(TilemapRenderer.SortOrder order, string cells, string top)
        {
            // All tiles are as deep as each other, and all four cover the middle of the picture.
            SetAxis(new Vector3(0, 0, 1));
            var map = Map("Ground", "rectangle", "individual");
            map.GetComponent<TilemapRenderer>().sortOrder = order;
            GameObject.Find("/Grid").transform.position = new Vector3(-1, -1, 0);
            map.SetTile(new Vector3Int(0, 0, 0), ColorTile("Red", Color.red));
            map.SetTile(new Vector3Int(1, 0, 0), ColorTile("Green", Color.green));
            map.SetTile(new Vector3Int(0, 1, 0), ColorTile("Blue", Color.blue));
            map.SetTile(new Vector3Int(1, 1, 0), ColorTile("Yellow", Color.yellow));

            var items = Ok(Tool, new { area = Area(0, 0, 0.05f, 0.05f) })["items"];

            Assert.That(string.Join(" ", items.Select(i => (int)i["tile"]["x"] + "," + (int)i["tile"]["y"])), Is.EqualTo(cells));
            RequireOnTop(top, true);
        }

        [Test]
        public void A_tile_map_in_a_group_is_one_item_also_in_an_area()
        {
            Map("Ground", "isometric", "individual").SetTile(Vector3Int.zero, ColorTile("Tile", Color.red));
            var group = Group("Group", Vector3.zero, 0);
            GameObject.Find("/Grid").transform.SetParent(group.transform, false);

            var all = Ok(Tool, new { })["items"].Single();
            var there = Ok(Tool, new { area = Area(-0.1f, 0, 0.1f, 0.5f) })["items"].Single();
            var elsewhere = Ok(Tool, new { area = Area(10, 10, 11, 11) });

            Assert.That((string)all["group"]["path"], Is.EqualTo("/Group"));
            Assert.That(all["tileDepths"], Is.Null);
            Assert.That((string)there["path"], Is.EqualTo("/Group/Grid/Ground"));
            Assert.That(there["tile"], Is.Null);
            Assert.That(Paths(elsewhere), Is.Empty, "the map has no tile there");
        }

        [Test]
        public void A_map_in_the_SRPBatch_mode_is_one_item_in_the_middle_of_its_bounds()
        {
            SetAxis(new Vector3(0, 1, 0));
            var map = Map("Red", "rectangle", "chunk");
            map.GetComponent<TilemapRenderer>().mode = TilemapRenderer.Mode.SRPBatch;
            // The bounds are 0..7 high, so the map stands at 3.5, above Green, though its tile in the picture is below it.
            map.SetTile(Vector3Int.zero, ColorTile("Tile", Color.red));
            map.SetTile(new Vector3Int(0, 6, 0), ColorTile("Tile", Color.red));
            Sprite("Green", Color.green, new Vector3(0, 0.9f, 0));

            var item = Ok(Tool, new { area = Area(0, 0, 0.1f, 0.1f) })["items"].Single(i => (string)i["path"] == "/Grid/Red");

            Assert.That(item["tileDepths"], Is.Null);
            Assert.That(item["tile"], Is.Null);
            Assert.That((float)item["depth"], Is.EqualTo(3.5f).Within(0.001f));
            RequireOnTop("Green");
        }

        // The tile is drawn two cells above its own, in a Grid that is moved and twice as large.
        [TestCase(-0.5f, "Green")]
        [TestCase(0.5f, "Red")]
        public void The_place_of_a_tile_counts_its_transform_and_that_of_its_grid(float y, string top)
        {
            SetAxis(new Vector3(0, 1, 0));
            var map = Map("Ground", "rectangle", "individual");
            var grid = GameObject.Find("/Grid").transform;
            grid.position = new Vector3(-1, -5, 0);
            grid.localScale = new Vector3(2, 2, 1);
            var tile = ColorTile("Red", Color.red, 0.5f, 1);
            tile.transform = Matrix4x4.Translate(new Vector3(0, 2, 0));
            map.SetTile(Vector3Int.zero, tile);
            // The bounds of a map do not know of the transforms of its tiles: a camera that sees only this place would leave the map out.
            var renderer = map.GetComponent<TilemapRenderer>();
            renderer.detectChunkCullingBounds = TilemapRenderer.DetectChunkCullingBounds.Manual;
            renderer.chunkCullingBounds = new Vector3(5, 5, 0);
            Sprite("Green", Color.green, new Vector3(0, y, 0));

            var own = Ok(Tool, new { area = Area(-0.1f, -4.1f, 0.1f, -3.9f) });
            var item = Ok(Tool, new { area = Area(-0.1f, -0.1f, 0.1f, 0.1f) })["items"].Single(i => i["tile"] != null);

            Assert.That(Paths(own), Is.Empty, "not at the cell of the tile");
            Assert.That((float)item["depth"], Is.EqualTo(0f).Within(0.001f));
            RequireOnTop(top, true);
        }

        [Test]
        public void New_sorting_layers_with_the_2D_renderer_come_with_a_note_about_its_lights()
        {
            var values = new { addSortingLayers = new[] { "PlaywardenHeroes" } };
            Assert.That(Ok("set_settings", new { name = "TagsAndLayers", values })["note"], Is.Null);

            _pipeline = TestPipeline.Use("URP2D");
            values = new { addSortingLayers = new[] { "PlaywardenSky" } };

            Assert.That((string)Ok("set_settings", new { name = "TagsAndLayers", values })["note"], Does.Contain("Light2D"));
        }

        [Test]
        public void URP_with_the_Universal_Renderer_uses_the_axis_of_the_Graphics_settings()
        {
            _pipeline = TestPipeline.Use("URP");
            SetAxis(new Vector3(1, 0, 0));
            Sprite("Left", Color.red, new Vector3(-1, 0, 0));
            Sprite("Right", Color.red, new Vector3(1, 0, 0));

            var data = Ok(Tool, new { });

            Assert.That((string)data["source"], Is.EqualTo("GraphicsSettings"));
            Assert.That(Paths(data), Is.EqualTo(new[] { "/Right", "/Left" }));
        }

        [Test]
        public void The_2D_renderer_of_URP_sorts_an_opaque_material_by_its_layer()
        {
            _pipeline = TestPipeline.Use("URP2D");
            Sprite("Solid", Color.red, Vector3.zero, 1).sharedMaterial = Keep(new Material(Shader.Find("Sprites/Default")) { renderQueue = 2000 });
            Sprite("Usual", Color.red, Vector3.zero);

            Assert.That(Paths(Ok(Tool, new { })), Is.EqualTo(new[] { "/Usual", "/Solid" }));
        }

        [Test]
        public void With_the_2D_renderer_an_opaque_material_is_on_top_by_its_order_in_the_picture()
        {
            _pipeline = TestPipeline.Use("URP2D");
            Sprite("Red", Color.red, new Vector3(0.1f, 0, 0), 1).sharedMaterial = Keep(new Material(Shader.Find("Sprites/Default")) { renderQueue = 2000 });
            Sprite("Green", Color.green, new Vector3(0, 0.1f, 0)).sharedMaterial = Keep(new Material(Shader.Find("Sprites/Default")));

            RequireOnTop("Red");
        }

        [Test]
        public void The_2D_renderer_of_URP_has_its_own_axis_and_its_asset_is_the_source()
        {
            _pipeline = TestPipeline.Use("URP2D");
            SetAxis(new Vector3(1, 0, 0));
            AssetDatabase.CreateFolder("Assets", "PlaywardenSortingTests");
            var path = Folder + "/Renderer.asset";
            using (var pipeline = new SerializedObject(_pipeline.Asset))
            {
                var used = pipeline.FindProperty("m_RendererDataList").GetArrayElementAtIndex(0);
                var renderer = ScriptableObject.CreateInstance(used.objectReferenceValue.GetType());
                using (var data = new SerializedObject(renderer))
                {
                    data.FindProperty("m_TransparencySortMode").intValue = (int)TransparencySortMode.CustomAxis;
                    data.FindProperty("m_TransparencySortAxis").vector3Value = new Vector3(0, 1, -0.26f);
                    data.ApplyModifiedPropertiesWithoutUndo();
                }

                AssetDatabase.CreateAsset(renderer, path);
                used.objectReferenceValue = renderer;
                pipeline.ApplyModifiedPropertiesWithoutUndo();
            }

            Sprite("Low", Color.red, new Vector3(1, -1, 0));
            Sprite("High", Color.red, new Vector3(-1, 1, 0));

            var answer = Ok(Tool, new { });

            Assert.That((string)answer["source"], Is.EqualTo(path));
            Assert.That((string)answer["sortMode"], Is.EqualTo("customAxis"));
            Assert.That((float)answer["sortAxis"]["y"], Is.EqualTo(1f));
            Assert.That((float)answer["sortAxis"]["z"], Is.EqualTo(-0.26f).Within(0.001f));
            Assert.That(Paths(answer), Is.EqualTo(new[] { "/High", "/Low" }), "not by the axis of the Graphics settings");
        }

        // ----- against pictures -----

        [Test]
        public void The_sprite_on_top_in_the_picture_is_the_last_one_by_order_in_the_layer()
        {
            Sprite("Red", Color.red, new Vector3(0.1f, 0, -2), 1);
            Sprite("Green", Color.green, new Vector3(0, 0.1f, 2), 3);
            Sprite("Blue", Color.blue, new Vector3(-0.1f, 0, 0), 2);

            RequireOnTop("Green");
        }

        [Test]
        public void The_sprite_on_top_in_the_picture_is_the_last_one_by_depth()
        {
            Sprite("Red", Color.red, new Vector3(0.1f, 0, 2));
            Sprite("Green", Color.green, new Vector3(0, 0.1f, 0));
            Sprite("Blue", Color.blue, new Vector3(-0.1f, 0, -2));

            RequireOnTop("Blue");
        }

        [Test]
        public void The_sprite_on_top_in_the_picture_is_the_last_one_along_the_custom_axis()
        {
            SetAxis(new Vector3(0, 1, 0));
            Sprite("Red", Color.red, new Vector3(0, -0.2f, 2));
            Sprite("Green", Color.green, new Vector3(0, 0.2f, -2));
            Sprite("Blue", Color.blue, new Vector3(0, 0, 0));

            RequireOnTop("Red");
        }

        [Test]
        public void The_sprite_on_top_in_the_picture_is_the_last_one_with_a_higher_tile_axis()
        {
            // The axis of an isometric grid with Z as Y: a higher z is nearer.
            SetAxis(new Vector3(0, 1, -0.26f));
            Sprite("Red", Color.red, new Vector3(0, 0, 0));
            Sprite("Green", Color.green, new Vector3(0, 0.2f, 1));
            Sprite("Blue", Color.blue, new Vector3(0, 0.2f, 0));

            RequireOnTop("Green");
        }

        [Test]
        public void The_sprite_on_top_in_the_picture_is_the_last_one_with_a_group()
        {
            // By its own order Red would be on top, and by its own depth Blue would be.
            var group = Group("Group", new Vector3(0, 0, 1), 0);
            Sprite("Red", Color.red, new Vector3(0.1f, 0, 0), 10, group);
            Sprite("Blue", Color.blue, new Vector3(-0.1f, 0, -5), 5, group);
            Sprite("Green", Color.green, new Vector3(0, 0.1f, 0));

            RequireOnTop("Green");
        }

        [Test]
        public void Inside_of_a_group_the_order_decides_and_not_the_depth()
        {
            var group = Group("Group", Vector3.zero, 5);
            Sprite("Red", Color.red, new Vector3(0.1f, 0, 2), 2, group);
            Sprite("Blue", Color.blue, new Vector3(-0.1f, 0, -2), 1, group);
            Sprite("Green", Color.green, new Vector3(0, 0.1f, -4), 4);

            RequireOnTop("Red");
        }

        [Test]
        public void The_render_queue_goes_before_the_depth()
        {
            Sprite("Red", Color.red, new Vector3(0.1f, 0, 2)).sharedMaterial = Keep(new Material(Shader.Find("Sprites/Default")) { renderQueue = 3001 });
            Sprite("Green", Color.green, new Vector3(0, 0.1f, 0));
            Sprite("Blue", Color.blue, new Vector3(-0.1f, 0, -2));

            RequireOnTop("Red");
        }

        [Test]
        public void The_order_in_the_layer_goes_before_the_render_queue()
        {
            Sprite("Red", Color.red, new Vector3(0.1f, 0, 0)).sharedMaterial = Keep(new Material(Shader.Find("Sprites/Default")) { renderQueue = 3100 });
            Sprite("Green", Color.green, new Vector3(0, 0.1f, 0), 1);

            RequireOnTop("Green");
        }

        [Test]
        public void An_opaque_material_is_below_whatever_its_order()
        {
            Sprite("Red", Color.red, new Vector3(0.1f, 0, -2), 9).sharedMaterial = Keep(new Material(Shader.Find("Sprites/Default")) { renderQueue = 2000 });
            Sprite("Green", Color.green, new Vector3(0, 0.1f, 0));

            RequireOnTop("Green");
        }

        [Test]
        public void The_layer_of_a_group_counts_and_not_that_of_its_renderers()
        {
            Ok("set_settings", new { name = "TagsAndLayers", values = new { addSortingLayers = new[] { "PlaywardenHeroes" } } });
            var group = Group("Group", Vector3.zero, 0);
            group.GetComponent<SortingGroup>().sortingLayerName = "PlaywardenHeroes";
            Sprite("Red", Color.red, new Vector3(0.1f, 0, 0), 0, group);
            Sprite("Green", Color.green, new Vector3(0, 0.1f, -2), 99);

            var red = Ok(Tool, new { })["items"].Last();

            Assert.That(((string)red["layer"], (string)red["group"]["layer"]), Is.EqualTo(("Default", "PlaywardenHeroes")));
            RequireOnTop("Red");
        }

        [Test]
        public void With_the_2D_renderer_the_picture_follows_its_own_axis()
        {
            _pipeline = TestPipeline.Use("URP2D");
            SetAxis(new Vector3(0, -1, 0));
            using (var pipeline = new SerializedObject(_pipeline.Asset))
            using (var data = new SerializedObject(pipeline.FindProperty("m_RendererDataList").GetArrayElementAtIndex(0).objectReferenceValue))
            {
                data.FindProperty("m_TransparencySortMode").intValue = (int)TransparencySortMode.CustomAxis;
                data.FindProperty("m_TransparencySortAxis").vector3Value = new Vector3(0, 1, 0);
                data.ApplyModifiedPropertiesWithoutUndo();
            }

            // Not lit, so that no light is needed.
            var material = Keep(new Material(Shader.Find("Sprites/Default")));
            Sprite("Red", Color.red, new Vector3(0, -0.2f, 2)).sharedMaterial = material;
            Sprite("Green", Color.green, new Vector3(0, 0.2f, -2)).sharedMaterial = material;

            RequireOnTop("Red");
        }

        [Test]
        public void A_chunk_map_is_sorted_by_the_middle_of_its_bounds()
        {
            // By the tile that is seen, or by the place of its object, the map would be on top.
            SetAxis(new Vector3(0, 1, 0));
            var map = Map("Red", "rectangle", "chunk");
            map.SetTile(Vector3Int.zero, ColorTile("Red", Color.red));
            map.SetTile(new Vector3Int(0, 9, 0), ColorTile("Red", Color.red));
            Sprite("Green", Color.green, new Vector3(0, 0.9f, 0));

            RequireOnTop("Green");
        }

        [TestCase(0.5f, "Red")]
        [TestCase(0.1f, "Green")]
        public void A_sprite_goes_between_the_tiles_of_an_isometric_map(float y, string top)
        {
            // The places of the tiles are 0, 0.25 and 0, 0.75.
            SetAxis(new Vector3(0, 1, 0));
            var map = Map("Ground", "isometric", "individual");
            map.SetTile(Vector3Int.zero, ColorTile("Red", Color.red));
            map.SetTile(new Vector3Int(1, 1, 0), ColorTile("Blue", Color.blue));
            Sprite("Green", Color.green, new Vector3(0, y, 0));

            RequireOnTop(top, true);
        }

        [Test]
        public void A_tile_is_sorted_by_its_place_and_not_by_the_middle_of_its_picture()
        {
            // The place of the tile is 0, 0.25, the middle of its picture 0, 0.75.
            SetAxis(new Vector3(0, 1, 0));
            Map("Ground", "isometric", "individual").SetTile(Vector3Int.zero, ColorTile("Red", Color.red, 0.25f));
            Sprite("Green", Color.green, new Vector3(0, 0.5f, 0));

            RequireOnTop("Red", true);
        }

        [TestCase(1f, 0.5f)]
        [TestCase(2f, 1f)]
        public void Along_the_axis_of_the_sort_hint_a_raised_tile_covers_the_one_below(float width, float height)
        {
            var data = Ok("create_tilemap", new { name = "Ground", layout = "isometricZAsY", cellSize = new { x = width, y = height } });
            var z = Regex.Match((string)data["sortHint"], "CustomAxis \\(0, 1, (-[0-9.]+)\\)").Groups[1].Value;
            SetAxis(new Vector3(0, 1, float.Parse(z, System.Globalization.CultureInfo.InvariantCulture)));
            var map = GameObject.Find("/Grid/Ground").GetComponent<Tilemap>();
            map.SetTile(new Vector3Int(0, 0, 1), ColorTile("Red", Color.red, 0.5f, 4));
            map.SetTile(Vector3Int.zero, ColorTile("Blue", Color.blue, 0.5f, 4));

            RequireOnTop("Red", true);
        }

        [TestCase(SpriteSortPoint.Center, "Green")]
        [TestCase(SpriteSortPoint.Pivot, "Red")]
        public void The_sort_point_of_a_sprite_counts(SpriteSortPoint point, string top)
        {
            // Red stands on y = -0.5 and has its center at 0.5; Green has its center at 0.
            SetAxis(new Vector3(0, 1, 0));
            var red = Sprite("Red", Color.red, new Vector3(0, -0.5f, 0));
            red.sprite = Square(0);
            red.spriteSortPoint = point;
            Sprite("Green", Color.green, Vector3.zero);

            RequireOnTop(top);
        }

        // Red is in a group of order 5 inside of the group of order 0; Green, of order 1, is outside of both.
        [TestCase(false, "Green")]
        [TestCase(true, "Red")]
        public void A_nested_group_sorted_at_the_root_leaves_its_parent_in_the_picture(bool atRoot, string top)
        {
            var outer = Group("Outer", Vector3.zero, 0);
            var inner = Group("Inner", Vector3.zero, 5, outer);
            inner.GetComponent<SortingGroup>().sortAtRoot = atRoot;
            Sprite("Red", Color.red, new Vector3(0.1f, 0, 0), 0, inner);
            Sprite("Green", Color.green, new Vector3(0, 0.1f, 0), 1);

            RequireOnTop(top);
        }

        [Test]
        public void Inside_of_a_group_a_nested_group_stands_by_its_own_order_in_the_picture()
        {
            var outer = Group("Outer", Vector3.zero, 0);
            var inner = Group("Inner", Vector3.zero, 5, outer);
            Sprite("Blue", Color.blue, new Vector3(0.1f, 0, 0), 100, inner);
            Sprite("Red", Color.red, new Vector3(0, 0.1f, 0), 9, outer);

            RequireOnTop("Red");
        }

        [Test]
        public void In_the_perspective_mode_the_distance_from_the_camera_decides_and_not_z()
        {
            GraphicsSettings.transparencySortMode = TransparencySortMode.Perspective;
            var eye = new GameObject("Eye").AddComponent<Camera>();
            eye.orthographic = true;
            eye.transform.position = new Vector3(0, 0, -20);
            // By z Red is the nearer one, by the distance from the camera Green is.
            Sprite("Red", Color.red, new Vector3(0.9f, 0, 0));
            Sprite("Green", Color.green, new Vector3(0, 0, 0.01f));

            RequireOnTop("Green");
        }

        // ----- helpers -----

        // The color in the middle of the picture is that of the last item; the objects, or the tiles in the area of the middle, are called as their colors.
        private void RequireOnTop(string name, bool byTile = false)
        {
            var last = Ok(Tool, byTile ? new { area = Area(0, 0, 0.05f, 0.05f) } : (object)new { })["items"].Last();
            Assert.That((string)last["tile"]?["name"] ?? ((string)last["path"]).Split('/').Last(), Is.EqualTo(name));

            // In Edit Mode groups are brought up to date only with the next frame.
            SortingGroup.UpdateAllSortingGroups();
            var color = SceneRenderer.WithCamera(camera =>
            {
                camera.transform.position = new Vector3(0, 0, -20);
                camera.orthographic = true;
                camera.orthographicSize = 1;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.black;
                var picture = SceneRenderer.Capture(camera, 32, 32);
                try
                {
                    return picture.GetPixel(16, 16);
                }
                finally
                {
                    Object.DestroyImmediate(picture);
                }
            });
            var seen = color.r > 0.8f && color.g < 0.2f && color.b < 0.2f ? "Red" : color.g > 0.8f && color.r < 0.2f && color.b < 0.2f ? "Green"
                : color.b > 0.8f && color.r < 0.2f && color.g < 0.2f ? "Blue" : color.r > 0.8f && color.g > 0.8f && color.b < 0.2f ? "Yellow" : color.ToString();
            Assert.That(seen, Is.EqualTo(name), "the picture");
        }

        private SpriteRenderer Sprite(string name, Color color, Vector3 position, int order = 0, GameObject parent = null)
        {
            var renderer = new GameObject(name).AddComponent<SpriteRenderer>();
            if (parent != null)
            {
                renderer.transform.SetParent(parent.transform, false);
            }

            renderer.transform.position = position;
            renderer.sprite = Square(0.5f);
            renderer.color = color;
            renderer.sortingOrder = order;
            return renderer;
        }

        private static GameObject Group(string name, Vector3 position, int order, GameObject parent = null)
        {
            var group = new GameObject(name).AddComponent<SortingGroup>();
            if (parent != null)
            {
                group.transform.SetParent(parent.transform, false);
            }

            group.transform.position = position;
            group.sortingOrder = order;
            return group.gameObject;
        }

        private static object Area(float xMin, float yMin, float xMax, float yMax)
        {
            return new { min = new { x = xMin, y = yMin }, max = new { x = xMax, y = yMax } };
        }

        private Tilemap Map(string name, string layout, string renderMode)
        {
            Ok("create_tilemap", new { name, layout, renderMode });
            return GameObject.Find("/Grid/" + name).GetComponent<Tilemap>();
        }

        private Tile ColorTile(string name, Color color, float pivot = 0.5f, float size = 2)
        {
            var tile = Keep(ScriptableObject.CreateInstance<Tile>());
            tile.name = name;
            tile.color = color;
            tile.sprite = Square(pivot, size);
            return tile;
        }

        // White, two units on a side if not told otherwise, with the pivot at this height from 0 to 1.
        private Sprite Square(float pivot, float size = 2)
        {
            var texture = Texture2D.whiteTexture;
            return Keep(UnityEngine.Sprite.Create(
                texture, new Rect(0, 0, texture.width, texture.height), new Vector2(0.5f, pivot), texture.width / size, 0, SpriteMeshType.FullRect));
        }

        private T Keep<T>(T made)
            where T : Object
        {
            _made.Add(made);
            return made;
        }

        private static void SetAxis(Vector3 axis)
        {
            GraphicsSettings.transparencySortMode = TransparencySortMode.CustomAxis;
            GraphicsSettings.transparencySortAxis = axis;
        }

        private static string[] Paths(JToken data)
        {
            return data["items"].Select(i => (string)i["path"]).ToArray();
        }

        private JToken Ok(string tool, object args)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.True, result.Error?.Message + " " + result.Error?.Hint);
            return result.Data;
        }

        private void Fails(object args, string text, string code = ErrorCodes.InvalidArguments)
        {
            var result = Call(Tool, args);
            Assert.That(result.Ok, Is.False, $"{JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            Assert.That(result.Error.Message, Does.Contain(text));
        }

        private ResultMessage Call(string tool, object args)
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue("o" + ++_number, tool, JObject.FromObject(args));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            return _bridge.Results.Last();
        }

        private static List<(MethodInfo, BridgeToolAttribute)> Candidates(params Type[] types)
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => types.Contains(m.DeclaringType))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private static string ProjectRoot()
        {
            return Path.GetDirectoryName(Application.dataPath);
        }

        private static string Full(string path)
        {
            return Path.Combine(ProjectRoot(), path);
        }
    }
}
