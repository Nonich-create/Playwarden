using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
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
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.Tilemaps;
using Object = UnityEngine.Object;

namespace Playwarden.Editor.Tests
{
    /// <summary>Tile maps and tiles through the real dispatcher.</summary>
    [Category("Slow")]
    public class TilemapToolsTests
    {
        private const string Folder = "Assets/PlaywardenTilemapTests";
        private const string Tiles = Folder + "/Tiles";
        private const string PrefsKey = "Playwarden.tests.tilemap";
        private const string CreateMap = "create_tilemap";
        private const string CreateTiles = "create_tiles";
        private const string Paint = "paint_tiles";
        private const string Read = "get_tilemap";
        private const string Map = "/Grid/Ground";

        private DispatcherHarness _bridge;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "PlaywardenTilemapTests");
            AssetDatabase.CreateFolder(Folder, "Tiles");
            Undo.ClearAll();
            _bridge = new DispatcherHarness(PrefsKey, Candidates(), Path.GetDirectoryName(Application.dataPath), recordChanges: true);
            _number = 0;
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
        public void A_new_map_comes_with_its_grid_and_one_undo_removes_both()
        {
            var data = Ok(CreateMap, new { name = "Ground", sortingOrder = 3 });

            var map = GameObject.Find("/Grid/Ground");
            Assert.That(map.GetComponent<Tilemap>(), Is.Not.Null);
            Assert.That(map.GetComponent<TilemapRenderer>().sortingOrder, Is.EqualTo(3));
            Assert.That(map.GetComponent<Collider2D>(), Is.Null);
            Assert.That((Vector2)map.transform.parent.GetComponent<Grid>().cellSize, Is.EqualTo(Vector2.one));
            Assert.That((bool)data["gridCreated"], Is.True);
            Assert.That((string)data["path"], Is.EqualTo("/Grid/Ground"));
            Assert.That((string)data["collider"], Is.EqualTo("none"));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.True);

            Undo.PerformUndo();

            Assert.That(SceneManager.GetActiveScene().GetRootGameObjects(), Is.Empty);
        }

        [Test]
        public void A_second_map_goes_into_the_given_grid()
        {
            Ok(CreateMap, new { name = "Ground", cellSize = new { x = 2, y = 0.5f } });
            var data = Ok(CreateMap, new { name = "Walls", parent = "/Grid" });

            var grid = GameObject.Find("/Grid");
            Assert.That(Object.FindObjectsByType<Grid>(FindObjectsSortMode.None), Has.Length.EqualTo(1));
            Assert.That(grid.transform.Cast<Transform>().Select(t => t.name), Is.EqualTo(new[] { "Ground", "Walls" }));
            Assert.That((bool)data["gridCreated"], Is.False);
            Assert.That(((float)data["cellSize"]["x"], (float)data["cellSize"]["y"]), Is.EqualTo((2f, 0.5f)));

            Fails(CreateMap, new { name = "Other", parent = "/Grid", cellSize = new { x = 1, y = 1 } }, "has cells of 2 x 0.5");
            Fails(CreateMap, new { name = "Other", parent = "/Grid/Ground" }, "has no Grid itself");
            Assert.That(grid.transform.childCount, Is.EqualTo(2));
        }

        [Test]
        public void A_parent_without_a_grid_gets_one_below_it()
        {
            var level = new GameObject("Level");

            Ok(CreateMap, new { name = "Ground", parent = "/Level" });

            Assert.That(level.transform.Find("Grid/Ground").GetComponent<Tilemap>(), Is.Not.Null);
        }

        [Test]
        public void Wrong_values_create_nothing()
        {
            Fails(CreateMap, new { name = " " }, "'name'");
            Fails(CreateMap, new { name = "Map", cellSize = new { x = 0, y = 1 } }, "'cellSize'");
            Fails(CreateMap, new { name = "Map", sortingLayer = "Nowhere" }, "no sorting layer 'Nowhere'");
            Fails(CreateMap, new { name = "Map", sortingOrder = 40000 }, "'sortingOrder'");

            Assert.That(SceneManager.GetActiveScene().GetRootGameObjects(), Is.Empty);
        }

        [TestCase("tiles", false)]
        [TestCase("composite", true)]
        public void A_map_gets_the_asked_collider(string collider, bool composite)
        {
            var tile = MakeTiles("Floor")[0];
            Ok(CreateMap, new { name = "Ground", collider });

            var map = GameObject.Find("/Grid/Ground");
            var tiles = map.GetComponent<TilemapCollider2D>();
            Assert.That(tiles, Is.Not.Null);
            Assert.That(map.GetComponent<CompositeCollider2D>() != null, Is.EqualTo(composite));
            Assert.That(map.GetComponent<Rigidbody2D>() != null, Is.EqualTo(composite));
            Assert.That(tiles.compositeOperation, Is.EqualTo(composite ? Collider2D.CompositeOperation.Merge : Collider2D.CompositeOperation.None));
            if (composite)
            {
                Assert.That(map.GetComponent<Rigidbody2D>().bodyType, Is.EqualTo(RigidbodyType2D.Static));
                Fill(map.GetComponent<Tilemap>(), tile, 4);
                tiles.ProcessTilemapChanges();
                map.GetComponent<CompositeCollider2D>().GenerateGeometry();
                Assert.That(map.GetComponent<CompositeCollider2D>().pathCount, Is.GreaterThan(0));
            }
        }

        [Test]
        public void Three_sprites_give_three_tiles()
        {
            var sprites = new[] { MakeSprite("Grass"), MakeSprite("Stone"), MakeSprite("Sand") };

            var data = Ok(CreateTiles, new { sprites, folder = Tiles + "/", colliderType = "grid" });

            var paths = data["tiles"].Select(t => (string)t["path"]).ToArray();
            Assert.That(paths, Is.EqualTo(new[] { Tiles + "/Grass.asset", Tiles + "/Stone.asset", Tiles + "/Sand.asset" }));
            for (var i = 0; i < 3; i++)
            {
                var tile = AssetDatabase.LoadAssetAtPath<Tile>(paths[i]);
                Assert.That(tile.sprite, Is.EqualTo(AssetDatabase.LoadAssetAtPath<Sprite>(sprites[i])));
                Assert.That(tile.colliderType, Is.EqualTo(Tile.ColliderType.Grid));
                Assert.That((string)data["tiles"][i]["sprite"], Does.StartWith(sprites[i]));
            }
        }

        [Test]
        public void Something_else_than_a_sprite_makes_no_tile()
        {
            var good = MakeSprite("Grass");
            var plain = Folder + "/Plain.png";
            TileTestSprites.WritePicture(plain);
            AssetDatabase.ImportAsset(plain);

            Fails(CreateTiles, new { sprites = new[] { good, plain }, folder = Tiles }, "has no Sprite");
            Fails(CreateTiles, new { sprites = new[] { good, Folder + "/Missing.png" }, folder = Tiles }, "There is no asset", ErrorCodes.ObjectNotFound);
            Fails(CreateTiles, new { sprites = new[] { good, good }, folder = Tiles }, "Two sprites");
            Fails(CreateTiles, new { sprites = new string[0], folder = Tiles }, "'sprites' is empty");
            Fails(CreateTiles, new { sprites = new[] { good }, folder = Folder + "/Nowhere" }, "does not exist");

            Assert.That(AssetDatabase.FindAssets("t:Tile", new[] { Folder }), Is.Empty);
        }

        [Test]
        public void A_taken_path_stops_the_call_before_any_file()
        {
            var sprites = new[] { MakeSprite("Grass"), MakeSprite("Stone") };
            Ok(CreateTiles, new { sprites = new[] { sprites[1] }, folder = Tiles });

            Fails(CreateTiles, new { sprites, folder = Tiles }, "already exists", ErrorCodes.AssetExists);

            Assert.That(AssetDatabase.AssetPathExists(Tiles + "/Grass.asset"), Is.False);
        }

        [Test]
        public void The_tools_are_declared()
        {
            var tools = Candidates().ToDictionary(c => c.Item2.Name, c => c.Item2);

            Assert.That((tools[CreateMap].Modes, tools[CreateMap].Access), Is.EqualTo((ToolModes.Edit, AccessLevel.SceneWrite)));
            Assert.That((tools[CreateTiles].Modes, tools[CreateTiles].Access), Is.EqualTo((ToolModes.Edit, AccessLevel.AssetWrite)));
            Assert.That((tools[Paint].Modes, tools[Paint].Access, tools[Paint].SupportsDryRun), Is.EqualTo((ToolModes.Edit, AccessLevel.SceneWrite, true)));
            Assert.That((tools[Read].Modes, tools[Read].Access), Is.EqualTo((ToolModes.Any, AccessLevel.ReadOnly)));
        }

        [Test]
        public void Each_operation_paints_its_cells()
        {
            var map = NewMap();
            var wall = Tiles + "/Wall.asset";
            var floor = Tiles + "/Floor.asset";
            MakeTiles("Wall", "Floor");

            var data = Ok(Paint, new
            {
                target = Map,
                ops = new object[]
                {
                    new { kind = "set", tile = wall, cells = new[] { new { x = 0, y = 0 }, new { x = 2, y = 0 } } },
                    new { kind = "rect", tile = floor, from = new { x = 2, y = 3 }, to = new { x = 0, y = 2 } },
                    new { kind = "line", tile = wall, from = new { x = 0, y = 5 }, to = new { x = 3, y = 7 } },
                    new { kind = "clear", cells = new[] { new { x = 0, y = 0 } } }
                }
            });

            Assert.That(Name(map, 0, 0), Is.Null, "set, then clear in the same call");
            Assert.That(Name(map, 2, 0), Is.EqualTo("Wall"));
            Assert.That(Cells(map, 0, 2, 2, 3).All(n => n == "Floor"), Is.True);
            Assert.That((Name(map, 0, 5), Name(map, 3, 7)), Is.EqualTo(("Wall", "Wall")));
            Assert.That(Cells(map, 0, 5, 3, 7).Count(n => n == "Wall"), Is.EqualTo(4), "one cell for each step of x");
            Assert.That((int)data["changed"], Is.EqualTo(11));
            Assert.That((int)data["cells"], Is.EqualTo(13));
            Assert.That(Area(data["bounds"]), Is.EqualTo((0, 0, 3, 7)));

            data = Ok(Paint, new { target = Map, ops = new[] { new { kind = "clear", from = new { x = 0, y = 2 }, to = new { x = 3, y = 7 } } } });

            Assert.That(Cells(map, 0, 2, 3, 7).All(n => n == null), Is.True);
            Assert.That((int)data["changed"], Is.EqualTo(10));
            Assert.That(Area(data["bounds"]), Is.EqualTo((2, 0, 2, 0)));
        }

        [Test]
        public void A_rect_outline_and_a_fill_in_one_call_make_a_room()
        {
            var map = NewMap();
            MakeTiles("Wall", "Floor");

            var data = Ok(Paint, new
            {
                target = Map,
                ops = new object[]
                {
                    new { kind = "rect", tile = Tiles + "/Wall.asset", from = new { x = 0, y = 0 }, to = new { x = 4, y = 3 }, outline = true },
                    new { kind = "fill", tile = Tiles + "/Floor.asset", from = new { x = 2, y = 1 } }
                }
            });

            Assert.That(Cells(map, 1, 1, 3, 2).All(n => n == "Floor"), Is.True, "the middle");
            Assert.That(Cells(map, 0, 0, 4, 3).Count(n => n == "Wall"), Is.EqualTo(14), "the walls");
            Assert.That(Cells(map, -2, -2, 6, 5).Count(n => n != null), Is.EqualTo(20), "nothing outside");
            Assert.That((int)data["changed"], Is.EqualTo(20));
        }

        [Test]
        public void A_fill_without_walls_stops_one_cell_past_the_tiles()
        {
            var map = NewMap();
            var tiles = MakeTiles("Wall", "Floor");
            map.SetTile(new Vector3Int(0, 0, 0), tiles[0]);
            map.SetTile(new Vector3Int(3, 2, 0), tiles[0]);
            var floor = Tiles + "/Floor.asset";

            var data = Ok(Paint, new { target = Map, ops = new[] { new { kind = "fill", tile = floor, from = new { x = 1, y = 1 } } } });

            // The tiles span 0..3 x 0..2: the fill covers -1..4 x -1..3 but the two walls.
            Assert.That((int)data["changed"], Is.EqualTo(28));
            Assert.That(Cells(map, -1, -1, 4, 3).Count(n => n == "Floor"), Is.EqualTo(28));
            Assert.That(Cells(map, -3, -3, 6, 5).Count(n => n != null), Is.EqualTo(30));
            Assert.That(Area(data["bounds"]), Is.EqualTo((-1, -1, 4, 3)));

            Fails(Paint, new { target = Map, ops = new[] { new { kind = "fill", tile = floor, from = new { x = 9, y = 9 } } } }, "outside of the map");
            map.ClearAllTiles();
            Fails(Paint, new { target = Map, ops = new[] { new { kind = "fill", tile = floor, from = new { x = 0, y = 0 } } } }, "has no tiles");
        }

        [Test]
        public void A_large_map_without_an_area_shows_its_top_left_part()
        {
            var map = NewMap();
            MakeTiles("Wall", "Floor");
            Ok(Paint, new
            {
                target = Map,
                ops = new object[]
                {
                    new { kind = "rect", tile = Tiles + "/Floor.asset", from = new { x = 0, y = 0 }, to = new { x = 149, y = 119 } },
                    new { kind = "set", tile = Tiles + "/Wall.asset", cells = new[] { new { x = 0, y = 119 }, new { x = 100, y = 119 }, new { x = 0, y = 0 } } }
                }
            });

            var data = Ok(Read, new { target = Map });

            Assert.That((bool)data["truncated"], Is.True);
            Assert.That(Area(data["area"]), Is.EqualTo((0, 20, 99, 119)));
            Assert.That(Area(data["bounds"]), Is.EqualTo((0, 0, 149, 119)));
            var rows = data["map"].Select(r => (string)r).ToArray();
            Assert.That(rows, Has.Length.EqualTo(100));
            Assert.That(rows.All(r => r.Length == 100), Is.True);
            Assert.That(rows[0], Is.EqualTo("W" + new string('F', 99)));
            Assert.That(rows.Skip(1).All(r => r == new string('F', 100)), Is.True);
            Assert.That((int)data["total"], Is.EqualTo(150 * 120));
            Assert.That(data["counts"].Select(c => ((string)c["tile"], (int)c["count"])), Is.EqualTo(new[] { (Tiles + "/Floor.asset", 17997), (Tiles + "/Wall.asset", 3) }));

            Fails(Read, new { target = Map, area = new { min = new { x = 0, y = 0 }, max = new { x = 100, y = 5 } } }, "at most 100 x 100");
            var part = Ok(Read, new { target = Map, area = new { min = new { x = 99, y = 118 }, max = new { x = 101, y = 120 } } });
            Assert.That((bool)part["truncated"], Is.False);
            Assert.That(part["map"].Select(r => (string)r), Is.EqualTo(new[] { "...", "FWF", "FFF" }));
        }

        [Test]
        public void More_kinds_of_tiles_than_letters_need_a_legend()
        {
            var map = NewMap();
            var wall = MakeTiles("Wall")[0];
            var made = Enumerable.Range(0, 62).Select(i =>
            {
                var tile = ScriptableObject.CreateInstance<Tile>();
                tile.name = "T" + i;
                return tile;
            }).ToList();
            try
            {
                for (var i = 0; i < made.Count; i++)
                {
                    map.SetTile(new Vector3Int(i, 0, 0), made[i]);
                }

                map.SetTile(new Vector3Int(-1, 0, 0), wall);

                Fails(Read, new { target = Map }, "63 kinds of tiles");

                // A part with fewer kinds is shown with symbols for its tiles only.
                var part = Ok(Read, new { target = Map, area = new { min = new { x = -1, y = 0 }, max = new { x = 1, y = 0 } } });
                Assert.That(((JObject)part["legend"]).Count, Is.EqualTo(3));
                Assert.That(((string)part["map"][0]).Distinct().Count(), Is.EqualTo(3));
                Assert.That((string)part["legend"][((string)part["map"][0])[0].ToString()], Is.EqualTo(Tiles + "/Wall.asset"));
                Assert.That((int)part["total"], Is.EqualTo(63), "counts are of the whole map");

                var legend = new Dictionary<string, string> { ["#"] = Tiles + "/Wall.asset" };
                var data = Ok(Read, new { target = Map, legend });

                var row = (string)data["map"][0];
                Assert.That(row[0], Is.EqualTo('#'));
                Assert.That(row.Skip(1).Distinct().Count(), Is.EqualTo(62));
                Assert.That(row, Does.Not.Contain("."));
                Assert.That((string)data["legend"]["#"], Is.EqualTo(Tiles + "/Wall.asset"));
                Assert.That((string)data["legend"]["T"], Is.Not.Null, "the first letter of the first name");

                Fails(Read, new { target = Map, legend = new Dictionary<string, string> { ["."] = Tiles + "/Wall.asset" } }, "must be one character");
                Fails(Read, new { target = Map, legend = new Dictionary<string, string> { ["ab"] = Tiles + "/Wall.asset" } }, "must be one character");
            }
            finally
            {
                map.ClearAllTiles();
                made.ForEach(Object.DestroyImmediate);
            }
        }

        [Test]
        public void The_map_in_symbols_matches_the_tiles_cell_by_cell()
        {
            var map = NewMap();
            var tiles = MakeTiles("Wall", "Water", "Floor");
            var random = new System.Random(7);
            for (var y = 0; y < 12; y++)
            {
                for (var x = 0; x < 20; x++)
                {
                    var pick = random.Next(4);
                    map.SetTile(new Vector3Int(x - 5, y - 3, 0), pick < 3 ? tiles[pick] : null);
                }
            }

            var data = Ok(Read, new { target = Map, area = new { min = new { x = -6, y = -4 }, max = new { x = 15, y = 9 } } });

            var legend = ((JObject)data["legend"]).Properties().ToDictionary(p => p.Name[0], p => (string)p.Value);
            Assert.That(legend, Is.EqualTo(new Dictionary<char, string> { ['F'] = Tiles + "/Floor.asset", ['W'] = Tiles + "/Wall.asset", ['X'] = Tiles + "/Water.asset" }));
            var rows = data["map"].Select(r => (string)r).ToArray();
            Assert.That(rows, Has.Length.EqualTo(14));
            for (var row = 0; row < rows.Length; row++)
            {
                for (var column = 0; column < rows[row].Length; column++)
                {
                    var tile = map.GetTile(new Vector3Int(column - 6, 9 - row, 0));
                    var symbol = rows[row][column];
                    Assert.That(symbol == '.' ? null : legend[symbol], Is.EqualTo(tile != null ? AssetDatabase.GetAssetPath(tile) : null), $"row {row}, column {column}");
                }
            }

            Assert.That((int)data["total"], Is.EqualTo(data["counts"].Sum(c => (int)c["count"])));
            Assert.That((int)data["total"], Is.EqualTo(rows.Sum(r => r.Count(c => c != '.'))));
            Assert.That((bool)data["truncated"], Is.False);
        }

        [Test]
        public void An_empty_map_shows_no_rows()
        {
            NewMap();

            var data = Ok(Read, new { target = Map });

            Assert.That(data["bounds"], Is.Null);
            Assert.That(data["map"], Is.Empty);
            Assert.That((int)data["total"], Is.Zero);
        }

        [Test]
        public void A_call_over_a_limit_changes_nothing()
        {
            var map = NewMap();
            MakeTiles("Wall");
            var wall = Tiles + "/Wall.asset";
            var set = new { kind = "set", tile = wall, cells = new[] { new { x = 0, y = 0 } } };

            Fails(Paint, new { target = Map, ops = new object[] { set, new { kind = "rect", tile = wall, from = new { x = 0, y = 0 }, to = new { x = 999, y = 99 } } } }, "goes over 100000 cells");
            Fails(Paint, new { target = Map, ops = Enumerable.Repeat<object>(set, 101).ToArray() }, "more than 100");
            Fails(Paint, new { target = Map, ops = new object[] { set, new { kind = "line", tile = wall, from = new { x = 0, y = 0 }, to = new { x = 200000, y = 0 } } } }, "goes over 100000 cells");

            Assert.That(map.GetUsedTilesCount(), Is.Zero);
            Ok(Paint, new { target = Map, ops = new object[] { new { kind = "rect", tile = wall, from = new { x = 0, y = 0 }, to = new { x = 999, y = 99 } } } });
            Assert.That(map.GetTile(new Vector3Int(999, 99, 0)), Is.Not.Null, "exactly the limit");
        }

        [Test]
        public void Wrong_operations_change_nothing()
        {
            var map = NewMap();
            MakeTiles("Wall");
            var wall = Tiles + "/Wall.asset";
            var sprite = Folder + "/Wall.png";
            var cells = new[] { new { x = 0, y = 0 } };
            new GameObject("Plain");

            Fails(Paint, new { target = Map, ops = new object[] { new { kind = "set", tile = sprite, cells } } }, "is not a tile");
            Fails(Paint, new { target = Map, ops = new object[] { new { kind = "set", cells } } }, "ops[0]: set needs 'tile'");
            Fails(Paint, new { target = Map, ops = new object[] { new { kind = "set", tile = wall } } }, "set needs 'cells'");
            Fails(Paint, new { target = Map, ops = new object[] { new { kind = "clear", tile = wall, cells } } }, "clear takes no 'tile'");
            Fails(Paint, new { target = Map, ops = new object[] { new { kind = "rect", tile = wall, from = new { x = 0, y = 0 } } } }, "needs 'from' and 'to'");
            Fails(Paint, new { target = Map, ops = new object[] { new { kind = "set", tile = wall, cells }, new { kind = "line", tile = wall, from = new { x = 0, y = 0 }, to = new { x = 1, y = 1 }, outline = true } } }, "ops[1]: 'outline'");
            Fails(Paint, new { target = Map, ops = new object[0] }, "'ops' is empty");
            Fails(Paint, new { target = "/Plain", ops = new object[] { new { kind = "set", tile = wall, cells } } }, "has no Tilemap");
            Fails(Read, new { target = "/Plain" }, "has no Tilemap");

            Assert.That(map.GetUsedTilesCount(), Is.Zero);
        }

        [Test]
        public void One_undo_removes_the_whole_call()
        {
            var map = NewMap();
            MakeTiles("Wall", "Floor");
            Ok(Paint, new { target = Map, ops = new[] { new { kind = "set", tile = Tiles + "/Wall.asset", cells = new[] { new { x = 1, y = 1 } } } } });

            var id = "r" + (_number + 1);
            Ok(Paint, new
            {
                target = Map,
                ops = new object[]
                {
                    new { kind = "rect", tile = Tiles + "/Floor.asset", from = new { x = 0, y = 0 }, to = new { x = 5, y = 5 } },
                    new { kind = "line", tile = Tiles + "/Wall.asset", from = new { x = 0, y = 0 }, to = new { x = 5, y = 0 } },
                    new { kind = "clear", cells = new[] { new { x = 5, y = 5 } } }
                }
            });
            Assert.That(Cells(map, 0, 0, 5, 5).Count(n => n != null), Is.EqualTo(35));

            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(id, false, false);

            Assert.That(report.Problems, Is.Null);
            Assert.That(Cells(map, -1, -1, 6, 6).Count(n => n != null), Is.EqualTo(1));
            Assert.That(Name(map, 1, 1), Is.EqualTo("Wall"));
        }

        [Test]
        public void A_dry_run_tells_the_change_and_leaves_the_map()
        {
            var map = NewMap();
            MakeTiles("Wall");
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Level.unity");
            var ops = new[] { new { kind = "rect", tile = Tiles + "/Wall.asset", from = new { x = 0, y = 0 }, to = new { x = 3, y = 2 } } };

            _bridge.Enqueue("dry", Paint, JObject.FromObject(new { target = Map, ops }), dryRun: true);
            _bridge.Update(3);

            var result = _bridge.Results.Last();
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            Assert.That(result.DryRun, Is.True);
            Assert.That((int)result.Data["changed"], Is.EqualTo(12));
            Assert.That(map.GetUsedTilesCount(), Is.Zero);
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
        }

        [Test]
        public void Cells_far_from_zero_are_refused()
        {
            var map = NewMap();
            MakeTiles("Wall");
            var wall = Tiles + "/Wall.asset";

            Fails(Paint, new { target = Map, ops = new[] { new { kind = "rect", tile = wall, from = new { x = int.MaxValue - 1, y = 0 }, to = new { x = int.MaxValue, y = 0 } } } }, "farther than 1000000");
            Fails(Paint, new { target = Map, ops = new[] { new { kind = "rect", tile = wall, from = new { x = int.MinValue, y = int.MinValue }, to = new { x = int.MaxValue, y = int.MaxValue } } } }, "farther than 1000000");
            Fails(Paint, new { target = Map, ops = new[] { new { kind = "clear", from = new { x = 0, y = 0 }, to = new { x = 0, y = int.MaxValue } } } }, "farther than 1000000");
            Fails(Paint, new { target = Map, ops = new[] { new { kind = "set", tile = wall, cells = new[] { new { x = -1000001, y = 0 } } } } }, "farther than 1000000");
            Fails(Read, new { target = Map, area = new { min = new { x = int.MaxValue - 5, y = 0 }, max = new { x = int.MaxValue, y = 0 } } }, "at most 1000000 from 0");

            Assert.That(map.GetUsedTilesCount(), Is.Zero);
            Ok(Paint, new { target = Map, ops = new[] { new { kind = "set", tile = wall, cells = new[] { new { x = -1000000, y = 1000000 } } } } });
            Assert.That(Name(map, -1000000, 1000000), Is.EqualTo("Wall"), "exactly the limit");
        }

        [Test]
        public void A_fill_after_a_clear_sees_the_map_without_the_cleared_cells()
        {
            var map = NewMap();
            var tiles = MakeTiles("Wall", "Floor");
            map.SetTile(new Vector3Int(0, 0, 0), tiles[0]);
            map.SetTile(new Vector3Int(10, 10, 0), tiles[0]);
            var floor = Tiles + "/Floor.asset";

            var data = Ok(Paint, new
            {
                target = Map,
                ops = new object[]
                {
                    new { kind = "clear", cells = new[] { new { x = 10, y = 10 } } },
                    new { kind = "fill", tile = floor, from = new { x = 1, y = 1 } }
                }
            });

            // Only the wall at 0, 0 is left: the fill covers -1..1 x -1..1 but the wall.
            Assert.That(Cells(map, -1, -1, 1, 1).Count(n => n == "Floor"), Is.EqualTo(8));
            Assert.That(Cells(map, -3, -3, 12, 12).Count(n => n == "Floor"), Is.EqualTo(8));
            Assert.That((int)data["changed"], Is.EqualTo(9), "eight floors and the cleared wall");

            map.ClearAllTiles();
            map.SetTile(new Vector3Int(0, 0, 0), tiles[0]);
            Fails(Paint, new
            {
                target = Map,
                ops = new object[] { new { kind = "clear", cells = new[] { new { x = 0, y = 0 } } }, new { kind = "fill", tile = floor, from = new { x = 0, y = 0 } } }
            }, "ops[1]: the map has no tiles");
            Assert.That(Name(map, 0, 0), Is.EqualTo("Wall"));
        }

        [Test]
        public void A_fill_repaints_only_the_connected_cells_of_the_same_tile()
        {
            var map = NewMap();
            MakeTiles("Wall", "Floor", "Water");
            var floor = Tiles + "/Floor.asset";
            var water = Tiles + "/Water.asset";
            Ok(Paint, new
            {
                target = Map,
                ops = new object[]
                {
                    new { kind = "rect", tile = Tiles + "/Wall.asset", from = new { x = 0, y = 0 }, to = new { x = 4, y = 4 }, outline = true },
                    new { kind = "rect", tile = floor, from = new { x = 1, y = 1 }, to = new { x = 3, y = 3 } },
                    new { kind = "set", tile = floor, cells = new[] { new { x = 8, y = 2 } } }
                }
            });

            var data = Ok(Paint, new { target = Map, ops = new[] { new { kind = "fill", tile = water, from = new { x = 2, y = 2 } } } });

            Assert.That((int)data["changed"], Is.EqualTo(9));
            Assert.That(Cells(map, 1, 1, 3, 3).All(n => n == "Water"), Is.True);
            Assert.That(Cells(map, 0, 0, 4, 4).Count(n => n == "Wall"), Is.EqualTo(16), "the walls stay");
            Assert.That(Name(map, 8, 2), Is.EqualTo("Floor"), "the floor that does not touch it stays");

            data = Ok(Paint, new { target = Map, ops = new[] { new { kind = "fill", tile = water, from = new { x = 2, y = 2 } } } });
            Assert.That((int)data["changed"], Is.Zero, "the same tile again");
        }

        [Test]
        public void A_fill_over_the_limit_changes_nothing()
        {
            var map = NewMap();
            var tiles = MakeTiles("Wall", "Floor");
            map.SetTile(new Vector3Int(0, 0, 0), tiles[0]);
            map.SetTile(new Vector3Int(1000, 1000, 0), tiles[0]);

            Fails(Paint, new { target = Map, ops = new[] { new { kind = "fill", tile = Tiles + "/Floor.asset", from = new { x = 1, y = 1 } } } }, "goes over 100000 cells");

            Assert.That(Count(map), Is.EqualTo(2));
        }

        [Test]
        public void Operations_with_fields_of_another_kind_are_refused()
        {
            var map = NewMap();
            MakeTiles("Wall");
            var wall = Tiles + "/Wall.asset";
            var cells = new[] { new { x = 0, y = 0 } };
            var from = new { x = 0, y = 0 };
            var to = new { x = 2, y = 0 };

            Fails(Paint, new { target = Map, ops = new object[] { new { kind = "rect", tile = wall, from, to, cells } } }, "rect takes 'from' and 'to', not 'cells'");
            Fails(Paint, new { target = Map, ops = new object[] { new { kind = "line", tile = wall, from, to, cells } } }, "line takes 'from' and 'to', not 'cells'");
            Fails(Paint, new { target = Map, ops = new object[] { new { kind = "set", tile = wall, cells, from, to } } }, "set takes 'cells'");
            Fails(Paint, new { target = Map, ops = new object[] { new { kind = "fill", tile = wall, from, to } } }, "fill takes only 'from'");
            Fails(Paint, new { target = Map, ops = new object[] { new { kind = "fill", tile = wall } } }, "fill needs 'from'");
            Fails(Paint, new { target = Map, ops = new object[] { new { kind = "clear" } } }, "clear needs 'cells' or 'from' and 'to'");
            Fails(Paint, new { target = Map, ops = new object[] { new { kind = "clear", from } } }, "needs 'from' and 'to'");
            Fails(Paint, new { target = Map, ops = new object[] { new { kind = "set", tile = Tiles + "/Missing.asset", cells } } }, "There is no asset", ErrorCodes.ObjectNotFound);

            Assert.That(map.GetUsedTilesCount(), Is.Zero);
        }

        [Test]
        public void A_line_has_one_cell_for_each_step_of_its_longer_side()
        {
            var map = NewMap();
            MakeTiles("Wall");
            var wall = Tiles + "/Wall.asset";

            Ok(Paint, new { target = Map, ops = new[] { new { kind = "line", tile = wall, from = new { x = 1, y = 6 }, to = new { x = 0, y = 0 } } } });

            // A steep line from the top down: one cell in each row, from x = 1 to x = 0 without a gap.
            var xs = Enumerable.Range(0, 7).Select(y => Enumerable.Range(-1, 4).Where(x => Name(map, x, y) == "Wall").ToArray()).ToArray();
            Assert.That(xs.All(row => row.Length == 1), Is.True);
            Assert.That((xs[0][0], xs[6][0]), Is.EqualTo((0, 1)));
            Assert.That(xs.Select(row => row[0]), Is.Ordered, "x only grows with y");
            Assert.That(Cells(map, -1, -1, 2, 7).Count(n => n != null), Is.EqualTo(7));

            map.ClearAllTiles();
            Ok(Paint, new { target = Map, ops = new[] { new { kind = "line", tile = wall, from = new { x = 3, y = 3 }, to = new { x = 3, y = 3 } } } });
            Assert.That(Count(map), Is.EqualTo(1));
            Assert.That(Name(map, 3, 3), Is.EqualTo("Wall"));
        }

        [Test]
        public void Hexagonal_maps_are_refused()
        {
            var grid = new GameObject("Hex", typeof(Grid));
            grid.GetComponent<Grid>().cellLayout = GridLayout.CellLayout.Hexagon;
            var map = new GameObject("Ground");
            map.transform.SetParent(grid.transform, false);
            map.AddComponent<Tilemap>();
            MakeTiles("Wall");

            Fails(Paint, new { target = "/Hex/Ground", ops = new[] { new { kind = "set", tile = Tiles + "/Wall.asset", cells = new[] { new { x = 0, y = 0 } } } } }, "cell layout Hexagon");
            Fails(Read, new { target = "/Hex/Ground" }, "cell layout Hexagon");
            Fails(CreateMap, new { name = "Walls", parent = "/Hex" }, "cell layout Hexagon");
            Fails(CreateMap, new { name = "Walls", parent = "/Hex", layout = "isometric" }, "cell layout Hexagon");

            Assert.That(map.GetComponent<Tilemap>().GetUsedTilesCount(), Is.Zero);
            Assert.That(grid.transform.childCount, Is.EqualTo(1));
        }

        [TestCase("isometric", GridLayout.CellLayout.Isometric, "CustomAxis (0, 1, 0)")]
        [TestCase("isometricZAsY", GridLayout.CellLayout.IsometricZAsY, "CustomAxis (0, 1, -0.26)")]
        public void An_isometric_map_gets_diamond_cells_and_sorts_tile_by_tile(string layout, GridLayout.CellLayout expected, string axis)
        {
            var data = Ok(CreateMap, new { name = "Ground", layout });

            var grid = GameObject.Find("/Grid").GetComponent<Grid>();
            var map = GameObject.Find(Map).GetComponent<Tilemap>();
            var renderer = map.GetComponent<TilemapRenderer>();
            Assert.That(grid.cellLayout, Is.EqualTo(expected));
            Assert.That(grid.cellSize, Is.EqualTo(new Vector3(1, 0.5f, 1)), "as the isometric tile maps of Unity's menu");
            Assert.That(renderer.mode, Is.EqualTo(TilemapRenderer.Mode.Individual));
            Assert.That(renderer.sortOrder, Is.EqualTo(TilemapRenderer.SortOrder.TopRight));
            Assert.That((string)data["layout"], Is.EqualTo(layout));
            Assert.That((string)data["renderMode"], Is.EqualTo("individual"));
            Assert.That((string)data["sortHint"], Does.Contain(axis).And.Contain("set_settings").And.Contain("Renderer2DData"));

            // A step along x of the cells goes right and up on the screen.
            var step = map.GetCellCenterWorld(new Vector3Int(1, 0, 0)) - map.GetCellCenterWorld(Vector3Int.zero);
            Assert.That(step.x, Is.EqualTo(0.5f).Within(0.001f));
            Assert.That(step.y, Is.EqualTo(0.25f).Within(0.001f));
            if (expected == GridLayout.CellLayout.IsometricZAsY)
            {
                Assert.That(map.GetCellCenterWorld(new Vector3Int(0, 0, 1)).y, Is.GreaterThan(map.GetCellCenterWorld(Vector3Int.zero).y), "a higher tile is higher on screen");
            }
        }

        [Test]
        public void A_rectangular_map_needs_no_sort_hint()
        {
            var data = Ok(CreateMap, new { name = "Ground" });

            Assert.That((string)data["layout"], Is.EqualTo("rectangle"));
            Assert.That((string)data["renderMode"], Is.EqualTo("chunk"));
            Assert.That(data["sortHint"], Is.Null);
            Assert.That(GameObject.Find(Map).GetComponent<TilemapRenderer>().mode, Is.EqualTo(TilemapRenderer.Mode.Chunk));
            Assert.That(GameObject.Find("/Grid").GetComponent<Grid>().cellLayout, Is.EqualTo(GridLayout.CellLayout.Rectangle));
        }

        [Test]
        public void The_asked_render_mode_and_cell_size_win_over_those_of_the_layout()
        {
            new GameObject("Level");

            var rectangle = Ok(CreateMap, new { name = "Ground", renderMode = "individual" });
            var isometric = Ok(CreateMap, new { name = "Iso", parent = "/Level", layout = "isometric", renderMode = "chunk", cellSize = new { x = 2, y = 1 } });

            Assert.That((string)rectangle["renderMode"], Is.EqualTo("individual"));
            Assert.That(GameObject.Find(Map).GetComponent<TilemapRenderer>().mode, Is.EqualTo(TilemapRenderer.Mode.Individual));
            Assert.That((string)isometric["renderMode"], Is.EqualTo("chunk"));
            var renderer = GameObject.Find("/Level/Grid/Iso").GetComponent<TilemapRenderer>();
            Assert.That((renderer.mode, renderer.sortOrder), Is.EqualTo((TilemapRenderer.Mode.Chunk, TilemapRenderer.SortOrder.TopRight)));
            Assert.That(((float)isometric["cellSize"]["x"], (float)isometric["cellSize"]["y"]), Is.EqualTo((2f, 1f)));
            Assert.That((string)isometric["sortHint"], Does.Contain("must be individual"));
        }

        [Test]
        public void The_sort_hint_of_a_map_with_height_follows_the_cells_of_its_grid()
        {
            var first = Ok(CreateMap, new { name = "Ground", layout = "isometricZAsY", cellSize = new { x = 2, y = 1 } });
            var grid = GameObject.Find("/Grid").GetComponent<Grid>();

            Assert.That(grid.cellSize, Is.EqualTo(new Vector3(2, 1, 1)), "a cell size keeps the height of the layers");
            Assert.That((string)first["sortHint"], Does.Contain("CustomAxis (0, 1, -0.51)").And.Not.Contain("does not raise"));

            grid.cellSize = new Vector3(1, 0.5f, 0);
            var second = Ok(CreateMap, new { name = "Walls", parent = "/Grid" });

            Assert.That((string)second["layout"], Is.EqualTo("isometricZAsY"));
            Assert.That((string)second["sortHint"], Does.Contain("CustomAxis (0, 1, -0.26)").And.Contain("does not raise a tile"));
        }

        [Test]
        public void A_given_grid_keeps_its_layout()
        {
            Ok(CreateMap, new { name = "Ground", layout = "isometric" });

            var walls = Ok(CreateMap, new { name = "Walls", parent = "/Grid" });
            var same = Ok(CreateMap, new { name = "Roofs", parent = "/Grid", layout = "isometric" });
            Fails(CreateMap, new { name = "Other", parent = "/Grid", layout = "rectangle" }, "has the cell layout Isometric");
            Fails(CreateMap, new { name = "Other", parent = "/Grid", layout = "isometricZAsY" }, "has the cell layout Isometric");

            Assert.That((string)walls["layout"], Is.EqualTo("isometric"));
            Assert.That((string)walls["renderMode"], Is.EqualTo("individual"));
            Assert.That((string)walls["sortHint"], Does.Contain("CustomAxis (0, 1, 0)"));
            Assert.That((bool)same["gridCreated"], Is.False);
            Assert.That(GameObject.Find("/Grid").transform.childCount, Is.EqualTo(3));
        }

        [Test]
        public void An_isometric_map_with_tiles_only_on_z_1_is_painted_and_read()
        {
            Ok(CreateMap, new { name = "Ground", layout = "isometric" });
            var map = GameObject.Find(Map).GetComponent<Tilemap>();
            MakeTiles("Wall", "Floor");

            var painted = Ok(Paint, new
            {
                target = Map,
                ops = new object[]
                {
                    new { kind = "rect", tile = Tiles + "/Floor.asset", from = new { x = 0, y = 0 }, to = new { x = 9, y = 9 }, z = 1 },
                    new { kind = "set", tile = Tiles + "/Wall.asset", cells = new[] { new { x = 0, y = 9 } }, z = 1 }
                }
            });
            var data = Ok(Read, new { target = Map, z = 1 });
            var ground = Ok(Read, new { target = Map });

            Assert.That((int)painted["changed"], Is.EqualTo(100));
            Assert.That(Area(painted["bounds"]), Is.EqualTo((0, 0, 9, 9)));
            Assert.That(NameAt(map, 0, 9, 1), Is.EqualTo("Wall"));
            Assert.That(NameAt(map, 0, 9, 0), Is.Null);
            Assert.That((int)data["total"], Is.EqualTo(100));
            Assert.That(Area(data["bounds"]), Is.EqualTo((0, 0, 9, 9)));
            Assert.That(Area(data["area"]), Is.EqualTo((0, 0, 9, 9)));
            var rows = data["map"].Select(r => (string)r).ToArray();
            Assert.That(rows, Has.Length.EqualTo(10));
            Assert.That(rows[0], Is.EqualTo("W" + new string('F', 9)));
            Assert.That(rows.Skip(1).All(r => r == new string('F', 10)), Is.True);
            Assert.That((int)ground["total"], Is.Zero);
            Assert.That(ground["bounds"], Is.Null);
            Assert.That(ground["map"], Is.Empty);
            Assert.That(ground["otherLayers"].Select(l => (int)l), Is.EqualTo(new[] { 1 }), "an empty layer does not look like an empty map");
            Assert.That(data["otherLayers"], Is.Null);
        }

        [Test]
        public void Each_layer_is_painted_and_filled_by_itself_and_one_undo_removes_all()
        {
            var map = NewMap();
            var tiles = MakeTiles("Wall", "Floor");
            map.SetTile(new Vector3Int(20, 20, 0), tiles[0]);
            var wall = Tiles + "/Wall.asset";
            var floor = Tiles + "/Floor.asset";

            var id = "r" + (_number + 1);
            var data = Ok(Paint, new
            {
                target = Map,
                ops = new object[]
                {
                    new { kind = "rect", tile = wall, from = new { x = 0, y = 0 }, to = new { x = 3, y = 3 }, outline = true, z = 2 },
                    new { kind = "fill", tile = floor, from = new { x = 1, y = 1 }, z = 2 },
                    new { kind = "set", tile = floor, cells = new[] { new { x = 1, y = 1 } } }
                }
            });

            Assert.That((int)data["changed"], Is.EqualTo(17), "12 walls and 4 floors on z = 2, one floor on z = 0");
            Assert.That(NameAt(map, 1, 1, 2), Is.EqualTo("Floor"));
            Assert.That(NameAt(map, 0, 0, 2), Is.EqualTo("Wall"));
            Assert.That(NameAt(map, 1, 1, 0), Is.EqualTo("Floor"));
            Assert.That(NameAt(map, 0, 0, 0), Is.Null);
            Assert.That(Area(data["bounds"]), Is.EqualTo((0, 0, 20, 20)), "the tiles of both painted layers");

            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(id, false, false);

            Assert.That(report.Problems, Is.Null);
            Assert.That(NameAt(map, 1, 1, 2), Is.Null);
            Assert.That(NameAt(map, 0, 0, 2), Is.Null);
            Assert.That(NameAt(map, 1, 1, 0), Is.Null);
            Assert.That(NameAt(map, 20, 20, 0), Is.EqualTo("Wall"));

            var above = Ok(Paint, new { target = Map, ops = new[] { new { kind = "set", tile = wall, cells = new[] { new { x = 2, y = 3 } }, z = 2 } } });
            Assert.That(Area(above["bounds"]), Is.EqualTo((2, 3, 2, 3)), "only the painted layer, not the tiles of z = 0");
        }

        [Test]
        public void A_fill_on_a_layer_without_tiles_has_no_border()
        {
            var map = NewMap();
            MakeTiles("Wall", "Floor");
            var wall = Tiles + "/Wall.asset";

            Fails(Paint, new
            {
                target = Map,
                ops = new object[]
                {
                    new { kind = "rect", tile = wall, from = new { x = 0, y = 0 }, to = new { x = 3, y = 3 }, outline = true },
                    new { kind = "fill", tile = Tiles + "/Floor.asset", from = new { x = 1, y = 1 }, z = -1 }
                }
            }, "ops[1]: the layer z = -1 of the map has no tiles");

            Assert.That(map.GetUsedTilesCount(), Is.Zero);
        }

        [Test]
        public void A_layer_far_from_zero_is_refused()
        {
            var map = NewMap();
            MakeTiles("Wall");
            var wall = Tiles + "/Wall.asset";
            var cells = new[] { new { x = 0, y = 0 } };

            Fails(Paint, new { target = Map, ops = new object[] { new { kind = "set", tile = wall, cells }, new { kind = "set", tile = wall, cells, z = 1000001 } } }, "ops[1]: z 1000001 is farther than 1000000");
            Fails(Paint, new { target = Map, ops = new[] { new { kind = "set", tile = wall, cells, z = int.MinValue } } }, "farther than 1000000");
            Fails(Read, new { target = Map, z = -1000001 }, "'z' must be at most 1000000");
            Assert.That(map.GetUsedTilesCount(), Is.Zero);

            Ok(Paint, new { target = Map, ops = new[] { new { kind = "set", tile = wall, cells, z = 1000000 } } });
            Assert.That((int)Ok(Read, new { target = Map, z = 1000000 })["total"], Is.EqualTo(1), "exactly the limit");
        }

        [Test]
        public void A_sprite_given_by_its_guid_as_a_tile_is_a_wrong_argument()
        {
            NewMap();
            MakeTiles("Wall");
            var guid = AssetDatabase.AssetPathToGUID(Folder + "/Wall.png");

            Fails(Paint, new { target = Map, ops = new[] { new { kind = "set", tile = guid, cells = new[] { new { x = 0, y = 0 } } } } }, "is not a tile");
            Fails(Paint, new { target = Map, ops = new[] { new { kind = "set", tile = Folder + "/Wall.png#Wall", cells = new[] { new { x = 0, y = 0 } } } } }, "is not a tile");
            Fails(Read, new { target = Map, legend = new Dictionary<string, string> { ["#"] = guid } }, "is not a tile");
            Fails(CreateTiles, new { sprites = new[] { AssetDatabase.AssetPathToGUID(Tiles + "/Wall.asset") }, folder = Folder }, "has no Sprite");
        }

        [Test]
        public void Too_many_sprites_make_no_tile()
        {
            var sprite = MakeSprite("Grass");

            Fails(CreateTiles, new { sprites = Enumerable.Repeat(sprite, 501).ToArray(), folder = Tiles }, "more than 500");

            Assert.That(AssetDatabase.FindAssets("t:Tile", new[] { Folder }), Is.Empty);
        }

        [Test]
        public void Undoing_create_tiles_removes_the_files()
        {
            var sprites = new[] { MakeSprite("Grass"), MakeSprite("Stone") };
            var id = "r" + (_number + 1);
            Ok(CreateTiles, new { sprites, folder = Tiles });

            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(id, false, false);
            AssetDatabase.Refresh();

            Assert.That(report.Problems, Is.Null);
            Assert.That(File.Exists(Tiles + "/Grass.asset") || File.Exists(Tiles + "/Stone.asset"), Is.False);
            Assert.That(AssetDatabase.AssetPathExists(Tiles + "/Grass.asset"), Is.False);
            Assert.That(AssetDatabase.AssetPathExists(Tiles + "/Stone.asset"), Is.False);
        }

        [Test]
        public void A_map_in_a_prefab_file_is_painted_and_read()
        {
            MakeTiles("Wall");
            var path = Folder + "/Level.prefab";
            var level = new GameObject("Level");
            var grid = new GameObject("Grid", typeof(Grid));
            grid.transform.SetParent(level.transform, false);
            new GameObject("Ground", typeof(Tilemap), typeof(TilemapRenderer)).transform.SetParent(grid.transform, false);
            PrefabUtility.SaveAsPrefabAsset(level, path);
            Object.DestroyImmediate(level);
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Level.unity");
            var target = path + "#/Level/Grid/Ground";

            var data = Ok(Paint, new { target, ops = new[] { new { kind = "rect", tile = Tiles + "/Wall.asset", from = new { x = 0, y = 0 }, to = new { x = 2, y = 1 } } } });

            Assert.That((int)data["changed"], Is.EqualTo(6));
            var saved = AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponentInChildren<Tilemap>();
            Assert.That(Count(saved), Is.EqualTo(6));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False, "the open scene is not changed");
            var view = Ok(Read, new { target });
            Assert.That(view["map"].Select(r => (string)r), Is.EqualTo(new[] { "WWW", "WWW" }));
            var map = Ok(CreateMap, new { name = "Walls", parent = path + "#/Level/Grid" });
            Assert.That((bool)map["gridCreated"], Is.False);
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(path).transform.Find("Grid/Walls"), Is.Not.Null);
            var detail = Ok(CreateMap, new { name = "Detail", parent = path + "#/Level" });
            Assert.That((bool)detail["gridCreated"], Is.True);
            // Both Grids are children of the root and have the same name.
            var grids = AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponentsInChildren<Grid>();
            Assert.That(grids.Select(g => string.Join(",", g.transform.Cast<Transform>().Select(t => t.name))), Is.EqualTo(new[] { "Ground,Walls", "Detail" }));
            Assert.That(SceneManager.GetActiveScene().GetRootGameObjects(), Is.Empty, "nothing is made in the open scene");
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
        }

        [Test]
        public void A_prefab_file_whose_root_is_the_map_is_painted_and_read()
        {
            MakeTiles("Wall");
            var path = Folder + "/Room.prefab";
            var room = new GameObject("Room", typeof(Tilemap), typeof(TilemapRenderer));
            PrefabUtility.SaveAsPrefabAsset(room, path);
            Object.DestroyImmediate(room);
            var target = path + "#/Room";

            var data = Ok(Paint, new { target, ops = new[] { new { kind = "line", tile = Tiles + "/Wall.asset", from = new { x = 0, y = 0 }, to = new { x = 3, y = 0 } } } });

            Assert.That((int)data["changed"], Is.EqualTo(4));
            Assert.That(Count(AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponent<Tilemap>()), Is.EqualTo(4));
            Assert.That(Ok(Read, new { target })["map"].Select(r => (string)r), Is.EqualTo(new[] { "WWWW" }));
        }

        [Test]
        public void Tiles_painted_on_a_prefab_instance_stay_after_the_scene_is_saved_and_opened()
        {
            MakeTiles("Wall");
            var path = Folder + "/Level.prefab";
            var level = new GameObject("Level");
            var grid = new GameObject("Grid", typeof(Grid));
            grid.transform.SetParent(level.transform, false);
            new GameObject("Ground", typeof(Tilemap), typeof(TilemapRenderer)).transform.SetParent(grid.transform, false);
            PrefabUtility.SaveAsPrefabAsset(level, path);
            Object.DestroyImmediate(level);
            PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(path));
            var scene = Folder + "/Level.unity";
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), scene);

            Ok(Paint, new { target = "/Level/Grid/Ground", ops = new[] { new { kind = "rect", tile = Tiles + "/Wall.asset", from = new { x = 0, y = 0 }, to = new { x = 2, y = 1 } } } });

            var instance = GameObject.Find("/Level");
            Assert.That(PrefabUtility.HasPrefabInstanceAnyOverrides(instance, false), Is.True);
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene());
            EditorSceneManager.OpenScene(scene, OpenSceneMode.Single);
            var map = GameObject.Find("/Level/Grid/Ground").GetComponent<Tilemap>();
            Assert.That(Count(map), Is.EqualTo(6));
            Assert.That(Count(AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponentInChildren<Tilemap>()), Is.Zero, "the prefab file is not changed");
        }

        [Test]
        public void A_map_is_drawn_in_the_given_sorting_layer()
        {
            const string layer = "PlaywardenTilemapLayer";
            var tags = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/TagManager.asset")[0]);
            var layers = tags.FindProperty("m_SortingLayers");
            var index = layers.arraySize;
            layers.InsertArrayElementAtIndex(index);
            layers.GetArrayElementAtIndex(index).FindPropertyRelative("name").stringValue = layer;
            layers.GetArrayElementAtIndex(index).FindPropertyRelative("uniqueID").intValue = 918273645;
            tags.ApplyModifiedPropertiesWithoutUndo();
            try
            {
                var data = Ok(CreateMap, new { name = "Ground", sortingLayer = layer, sortingOrder = -2 });

                var renderer = GameObject.Find(Map).GetComponent<TilemapRenderer>();
                Assert.That(renderer.sortingLayerName, Is.EqualTo(layer));
                Assert.That(renderer.sortingOrder, Is.EqualTo(-2));
                Assert.That((string)data["sortingLayer"], Is.EqualTo(layer));
            }
            finally
            {
                tags.Update();
                layers.DeleteArrayElementAtIndex(index);
                tags.ApplyModifiedPropertiesWithoutUndo();
            }
        }

        [Test]
        public void A_new_map_takes_the_layer_of_its_parent()
        {
            new GameObject("Level") { layer = 5 };

            Ok(CreateMap, new { name = "Ground", parent = "/Level" });

            Assert.That(GameObject.Find("/Level/Grid").layer, Is.EqualTo(5));
            Assert.That(GameObject.Find("/Level/Grid/Ground").layer, Is.EqualTo(5));
        }

        [Test]
        public void A_sprite_of_a_sheet_is_taken_by_its_name()
        {
            var sheet = TileTestSprites.MakeSheet(Folder, "Sheet", "Left", "Right");

            var data = Ok(CreateTiles, new { sprites = new[] { sheet + "#Right" }, folder = Tiles });

            var tile = AssetDatabase.LoadAssetAtPath<Tile>(Tiles + "/Right.asset");
            Assert.That(tile.sprite.name, Is.EqualTo("Right"));
            Assert.That(tile.colliderType, Is.EqualTo(Tile.ColliderType.Sprite), "the default");
            Assert.That((string)data["tiles"][0]["sprite"], Is.EqualTo(sheet + "#Right"));
            Fails(CreateTiles, new { sprites = new[] { sheet }, folder = Tiles }, "2 objects of the type Sprite", ErrorCodes.AmbiguousObject);
            Fails(CreateTiles, new { sprites = new[] { sheet + "#Middle" }, folder = Tiles }, "named 'Middle'", ErrorCodes.ObjectNotFound);
            Assert.That(AssetDatabase.FindAssets("t:Tile", new[] { Folder }), Has.Length.EqualTo(1));
        }

        [Test]
        public void Sprite_names_that_give_no_file_of_their_own_make_no_tile()
        {
            AssetDatabase.CreateFolder(Folder, "Other");
            var upper = MakeSprite("Grass");
            var lower = TileTestSprites.Make(Folder + "/Other", "grass");
            var sheet = TileTestSprites.MakeSheet(Folder, "Sheet", "Under/Ground");

            Fails(CreateTiles, new { sprites = new[] { upper, lower }, folder = Tiles }, "Two sprites");
            Fails(CreateTiles, new { sprites = new[] { upper, sheet }, folder = Tiles }, "cannot be a file name");

            Assert.That(AssetDatabase.FindAssets("t:Tile", new[] { Folder }), Is.Empty);
        }

        [Test]
        public void A_legend_symbol_is_not_given_to_a_second_tile()
        {
            var map = NewMap();
            var tiles = MakeTiles("Wall", "Floor");
            map.SetTile(new Vector3Int(0, 0, 0), tiles[0]);
            map.SetTile(new Vector3Int(1, 0, 0), tiles[1]);
            var wall = Tiles + "/Wall.asset";

            var data = Ok(Read, new { target = Map, legend = new Dictionary<string, string> { ["F"] = wall } });

            Assert.That((string)data["map"][0], Is.EqualTo("FG"), "Floor gets the next free letter");
            Assert.That((string)data["legend"]["G"], Is.EqualTo(Tiles + "/Floor.asset"));
            Fails(Read, new { target = Map, legend = new Dictionary<string, string> { ["#"] = wall, ["@"] = wall } }, "two symbols");
        }

        [TestCase(100, 100, false)]
        [TestCase(150, 3, true)]
        [TestCase(3, 101, true)]
        public void Only_a_map_with_a_side_over_100_is_truncated(int width, int height, bool truncated)
        {
            NewMap();
            MakeTiles("Wall");
            Ok(Paint, new { target = Map, ops = new[] { new { kind = "rect", tile = Tiles + "/Wall.asset", from = new { x = 0, y = 0 }, to = new { x = width - 1, y = height - 1 } } } });

            var data = Ok(Read, new { target = Map });

            Assert.That((bool)data["truncated"], Is.EqualTo(truncated));
            Assert.That(Area(data["area"]), Is.EqualTo((0, Math.Max(0, height - 100), Math.Min(width, 100) - 1, height - 1)));
            Assert.That(data["map"].Count(), Is.EqualTo(Math.Min(height, 100)));
            Assert.That(data["map"].All(r => (string)r == new string('W', Math.Min(width, 100))), Is.True);
        }

        [Test]
        public void An_area_with_max_below_min_is_refused()
        {
            NewMap();

            Fails(Read, new { target = Map, area = new { min = new { x = 1, y = 0 }, max = new { x = 0, y = 0 } } }, "not below 'min'");
            Fails(Read, new { target = Map, area = new { min = new { x = 0, y = 1 }, max = new { x = 0, y = 0 } } }, "not below 'min'");
        }

        [Test]
        public void The_default_layer_does_not_see_the_tiles_of_the_others()
        {
            var map = NewMap();
            var tiles = MakeTiles("Wall", "Floor");
            map.SetTile(new Vector3Int(20, 20, 1), tiles[0]);
            map.SetTile(new Vector3Int(-20, -20, -1), tiles[0]);
            var fill = new { target = Map, ops = new[] { new { kind = "fill", tile = Tiles + "/Floor.asset", from = new { x = 0, y = 0 } } } };

            var empty = Ok(Read, new { target = Map });
            Assert.That((int)empty["total"], Is.Zero);
            Assert.That(empty["bounds"], Is.Null);
            Fails(Paint, fill, "has no tiles");

            map.SetTile(new Vector3Int(1, 0, 0), tiles[0]);
            var view = Ok(Read, new { target = Map });
            Assert.That((int)view["total"], Is.EqualTo(1));
            Assert.That(Area(view["bounds"]), Is.EqualTo((1, 0, 1, 0)));
            Assert.That((int)Ok(Paint, fill)["changed"], Is.EqualTo(8), "the cells next to the only tile of the layer");
            Assert.That(view["otherLayers"].Select(l => (int)l), Is.EqualTo(new[] { -1, 1 }));
            var lower = Ok(Read, new { target = Map, z = -1 });
            Assert.That((int)lower["total"], Is.EqualTo(1));
            Assert.That(Area(lower["bounds"]), Is.EqualTo((-20, -20, -20, -20)));
            Assert.That(lower["map"].Select(r => (string)r), Is.EqualTo(new[] { "W" }));
        }

        [Test]
        public void The_limit_counts_only_the_cells_of_an_outline()
        {
            var map = NewMap();
            MakeTiles("Wall");
            var wall = Tiles + "/Wall.asset";

            var data = Ok(Paint, new { target = Map, ops = new[] { new { kind = "rect", tile = wall, from = new { x = 0, y = 0 }, to = new { x = 999, y = 999 }, outline = true } } });

            Assert.That((int)data["cells"], Is.EqualTo(3996));
            Assert.That((int)data["changed"], Is.EqualTo(3996));

            data = Ok(Paint, new { target = Map, ops = new[] { new { kind = "rect", tile = wall, from = new { x = 0, y = -5 }, to = new { x = 1, y = -2 }, outline = true } } });

            Assert.That((int)data["cells"], Is.EqualTo(8), "an outline two cells wide is the whole rectangle");
        }

        [Test]
        public void Cell_lists_over_the_limit_change_nothing()
        {
            var map = NewMap();
            MakeTiles("Wall");
            var wall = Tiles + "/Wall.asset";
            var many = Enumerable.Range(0, 100001).Select(i => new { x = i, y = 0 }).ToArray();

            Fails(Paint, new { target = Map, ops = new[] { new { kind = "set", tile = wall, cells = many } } }, "goes over 100000 cells");
            Fails(Paint, new { target = Map, ops = new[] { new { kind = "clear", cells = many } } }, "goes over 100000 cells");

            Assert.That(Count(map), Is.Zero);
        }

        [Test]
        public void A_dry_run_on_a_prefab_file_does_not_write_it()
        {
            MakeTiles("Wall");
            var path = Folder + "/Room.prefab";
            var room = new GameObject("Room", typeof(Tilemap), typeof(TilemapRenderer));
            PrefabUtility.SaveAsPrefabAsset(room, path);
            Object.DestroyImmediate(room);
            var before = File.ReadAllBytes(path);
            var ops = new[] { new { kind = "set", tile = Tiles + "/Wall.asset", cells = new[] { new { x = 0, y = 0 } } } };

            _bridge.Enqueue("dry", Paint, JObject.FromObject(new { target = path + "#/Room", ops }), dryRun: true);
            _bridge.Update(3);

            Assert.That(_bridge.Results.Last().DryRun || !_bridge.Results.Last().Ok, Is.True);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
            Assert.That(Count(AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponent<Tilemap>()), Is.Zero);
        }

        [Test]
        public void Lines_clears_and_fills_work_on_their_layer_only()
        {
            var map = NewMap();
            var tiles = MakeTiles("Wall", "Floor");
            var wall = Tiles + "/Wall.asset";
            map.SetTile(new Vector3Int(2, 0, 0), tiles[0]);

            var data = Ok(Paint, new
            {
                target = Map,
                ops = new object[]
                {
                    new { kind = "line", tile = wall, from = new { x = 0, y = 0 }, to = new { x = 4, y = 0 }, z = 2 },
                    new { kind = "set", tile = wall, cells = new[] { new { x = 0, y = 2 } }, z = 2 },
                    new { kind = "clear", from = new { x = 0, y = 2 }, to = new { x = 0, y = 2 }, z = 2 },
                    new { kind = "clear", cells = new[] { new { x = 2, y = 0 } }, z = 2 },
                    new { kind = "fill", tile = Tiles + "/Floor.asset", from = new { x = 2, y = 0 }, z = 2 }
                }
            });

            Assert.That(NameAt(map, 2, 0, 0), Is.EqualTo("Wall"), "the clear was of another layer");
            Assert.That(NameAt(map, 4, 0, 2), Is.EqualTo("Wall"));
            Assert.That(NameAt(map, 0, 2, 2), Is.Null);
            Assert.That(NameAt(map, 2, 0, 2), Is.EqualTo("Floor"), "the cleared cell, between the walls of its layer");
            Assert.That(Area(data["bounds"]), Is.EqualTo((-1, -1, 5, 1)), "the fill goes around the open line, one cell past it; the cleared row does not count");
        }

        [Test]
        public void A_dry_run_on_a_layer_changes_nothing()
        {
            var map = NewMap();
            MakeTiles("Wall");
            var ops = new[] { new { kind = "set", tile = Tiles + "/Wall.asset", cells = new[] { new { x = 0, y = 0 } }, z = 2 } };

            _bridge.Enqueue("dry-layer", Paint, JObject.FromObject(new { target = Map, ops }), dryRun: true);
            _bridge.Update(3);

            Assert.That(_bridge.Results.Last().Ok, Is.True, _bridge.Results.Last().Error?.Message);
            Assert.That(_bridge.Results.Last().DryRun, Is.True);
            Assert.That(NameAt(map, 0, 0, 2), Is.Null);
        }

        [Test]
        public void At_most_50_other_layers_are_named()
        {
            var map = NewMap();
            var tiles = MakeTiles("Wall");
            for (var z = 1; z <= 51; z++)
            {
                map.SetTile(new Vector3Int(0, 0, z), tiles[0]);
            }

            var layers = Ok(Read, new { target = Map })["otherLayers"].Select(l => (int)l);

            Assert.That(layers, Is.EqualTo(Enumerable.Range(1, 50)));
        }

        private Tilemap NewMap()
        {
            Ok(CreateMap, new { name = "Ground" });
            return GameObject.Find(Map).GetComponent<Tilemap>();
        }

        // The cells with a tile; GetUsedTilesCount counts kinds of tiles.
        private static int Count(Tilemap map)
        {
            var bounds = map.cellBounds;
            return bounds.size.x > 0 && bounds.size.y > 0 ? map.GetTilesBlock(bounds).Count(t => t != null) : 0;
        }

        private static string Name(Tilemap map, int x, int y)
        {
            return NameAt(map, x, y, 0);
        }

        private static string NameAt(Tilemap map, int x, int y, int z)
        {
            var tile = map.GetTile(new Vector3Int(x, y, z));
            return tile != null ? tile.name : null;
        }

        private static List<string> Cells(Tilemap map, int xMin, int yMin, int xMax, int yMax)
        {
            var names = new List<string>();
            for (var y = yMin; y <= yMax; y++)
            {
                for (var x = xMin; x <= xMax; x++)
                {
                    names.Add(Name(map, x, y));
                }
            }

            return names;
        }

        private static (int, int, int, int) Area(JToken area)
        {
            return ((int)area["min"]["x"], (int)area["min"]["y"], (int)area["max"]["x"], (int)area["max"]["y"]);
        }

        private static List<(MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(TilemapTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        // A row of tiles from x = 0 in the cells below y = 0.
        private static void Fill(Tilemap map, Tile tile, int count)
        {
            for (var x = 0; x < count; x++)
            {
                map.SetTile(new Vector3Int(x, -1, 0), tile);
            }
        }

        private Tile[] MakeTiles(params string[] names)
        {
            var data = Ok(CreateTiles, new { sprites = names.Select(MakeSprite).ToArray(), folder = Tiles });
            return data["tiles"].Select(t => AssetDatabase.LoadAssetAtPath<Tile>((string)t["path"])).ToArray();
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

        private void Fails(string tool, object args, string text, string code = ErrorCodes.InvalidArguments)
        {
            var result = Call(tool, args);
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
