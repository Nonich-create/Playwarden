using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playwarden.Editor.Tests.Dispatching;
using Playwarden.Protocol;
using Playwarden.Sdk;
using Playwarden.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Tilemaps;
using Object = UnityEngine.Object;

namespace Playwarden.Editor.Tests
{
    /// <summary>Ways over tile maps through the real dispatcher. The maps are drawn as rows, the highest y first.</summary>
    public class TilePathToolsTests
    {
        private const string PrefsKey = "Playwarden.tests.tilepath";
        private const string Find = "find_tile_path";
        private const string CreateMap = "create_tilemap";
        private const string Walls = "/Grid/Walls";
        private const string Floor = "/Grid/Floor";

        private DispatcherHarness _bridge;
        private Tile _wall;
        private Tile _decor;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Undo.ClearAll();
            _bridge = new DispatcherHarness(PrefsKey, Candidates(), Path.GetDirectoryName(Application.dataPath));
            _wall = NewTile("Wall", Tile.ColliderType.Grid);
            _decor = NewTile("Decor", Tile.ColliderType.None);
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Object.DestroyImmediate(_wall);
            Object.DestroyImmediate(_decor);
            Undo.ClearAll();
        }

        [Test]
        public void The_tool_only_reads()
        {
            var tool = Candidates().Select(c => c.Item2).Single(a => a.Name == Find);

            Assert.That((tool.Access, tool.Modes), Is.EqualTo((AccessLevel.ReadOnly, ToolModes.Any)));
        }

        [Test]
        public void A_straight_way_lists_its_cells_and_their_centres()
        {
            Draw(NewMap("Walls"), "..#");

            var data = Ok(new { from = At(0, -2), to = At(4, -2), walls = new[] { Walls } });

            Assert.That((bool)data["found"], Is.True);
            Assert.That(CellsOf(data), Is.EqualTo(new[] { (0, -2), (1, -2), (2, -2), (3, -2), (4, -2) }));
            Assert.That((float)data["length"], Is.EqualTo(4f));
            Assert.That((int)data["visited"], Is.EqualTo(5));
            Assert.That(Vector(data["points"][0]), Is.EqualTo(new Vector3(0.5f, -1.5f, 0)));
            Assert.That(data["points"].Count(), Is.EqualTo(5));
            Assert.That(data["closest"], Is.Null);
            Assert.That(data["closestPoint"], Is.Null);
            Assert.That(data["totalCells"], Is.Null);
        }

        [Test]
        public void A_way_to_the_start_is_one_cell()
        {
            Draw(NewMap("Walls"), "..#");

            var data = Ok(new { from = At(0, 0), to = At(0, 0), walls = new[] { Walls } });

            Assert.That(CellsOf(data), Is.EqualTo(new[] { (0, 0) }));
            Assert.That((float)data["length"], Is.Zero);
        }

        [Test]
        public void A_wall_is_walked_around()
        {
            Draw(
                NewMap("Walls"),
                "..#..",
                "..#..",
                "..#..",
                "..#..",
                "..#..");

            var data = Ok(new { from = At(0, 2), to = At(4, 2), walls = new[] { Walls } });

            var cells = CellsOf(data);
            Assert.That((float)data["length"], Is.EqualTo(10f));
            Assert.That(cells, Has.Length.EqualTo(11));
            Assert.That(cells.First(), Is.EqualTo((0, 2)));
            Assert.That(cells.Last(), Is.EqualTo((4, 2)));
            Assert.That(cells.Where(c => c.Item1 == 2).Select(c => c.Item2), Is.All.Matches<int>(y => y < 0 || y > 4));
            for (var i = 1; i < cells.Length; i++)
            {
                Assert.That(Math.Abs(cells[i].Item1 - cells[i - 1].Item1) + Math.Abs(cells[i].Item2 - cells[i - 1].Item2), Is.EqualTo(1));
            }
        }

        [Test]
        public void A_closed_room_gives_the_cell_nearest_to_the_goal()
        {
            Draw(
                NewMap("Walls"),
                "#####",
                "#...#",
                "#...#",
                "#...#",
                "#####");

            var data = Ok(new { from = At(2, 2), to = At(7, 2), walls = new[] { Walls } });

            Assert.That((bool)data["found"], Is.False);
            Assert.That(data["cells"], Is.Empty);
            Assert.That(data["points"], Is.Empty);
            Assert.That((float)data["length"], Is.Zero);
            Assert.That((int)data["visited"], Is.EqualTo(9));
            Assert.That(((int)data["closest"]["x"], (int)data["closest"]["y"]), Is.EqualTo((3, 2)));
            Assert.That(Vector(data["closestPoint"]), Is.EqualTo(new Vector3(3.5f, 2.5f, 0)));
        }

        [TestCase(10, 5, 15)]
        [TestCase(-6, -3, 9)]
        public void A_goal_outside_of_the_walls_is_reached(int x, int y, int length)
        {
            Draw(NewMap("Walls"), ".#");

            var data = Ok(new { from = At(0, 0), to = At(x, y), walls = new[] { Walls } });

            Assert.That((float)data["length"], Is.EqualTo((float)length));
            Assert.That(CellsOf(data).Last(), Is.EqualTo((x, y)));
        }

        [Test]
        public void A_gap_in_the_floor_is_walked_around()
        {
            Draw(
                NewMap("Floor"),
                "#####",
                "##.##",
                "##.##");

            var data = Ok(new { from = At(0, 0), to = At(4, 0), floors = new[] { Floor } });

            Assert.That((float)data["length"], Is.EqualTo(8f));
            Assert.That(CellsOf(data), Does.Contain((2, 2)));
            Fails(new { from = At(0, 0), to = At(2, 0), floors = new[] { Floor } }, "'to', the cell 2, 0 of the layer z = 0, is blocked: no map of 'floors'");
            Fails(new { from = At(9, 9), to = At(0, 0), floors = new[] { Floor } }, "'from'");
        }

        [Test]
        public void A_cell_of_any_floor_map_can_be_walked_on()
        {
            Draw(NewMap("Floor"), "##.##");
            var both = new[] { Floor, "/Grid/Bridge" };

            var split = Ok(new { from = At(0, 0), to = At(4, 0), floors = new[] { Floor } });
            Draw(NewMap("Bridge"), "..#..");
            var joined = Ok(new { from = At(0, 0), to = At(4, 0), floors = both });

            Assert.That((bool)split["found"], Is.False);
            Assert.That(((int)split["closest"]["x"], (int)split["closest"]["y"]), Is.EqualTo((1, 0)));
            Assert.That((float)joined["length"], Is.EqualTo(4f));
        }

        [Test]
        public void A_wall_on_a_floor_blocks()
        {
            Draw(
                NewMap("Floor"),
                "###",
                "###",
                "###");
            Draw(
                NewMap("Walls"),
                "...",
                ".#.",
                ".#.");

            var data = Ok(new { from = At(0, 0), to = At(2, 0), walls = new[] { Walls }, floors = new[] { Floor } });

            Assert.That((float)data["length"], Is.EqualTo(6f));
            Fails(new { from = At(1, 0), to = At(2, 0), walls = new[] { Walls }, floors = new[] { Floor } }, "a tile of the wall map 'Walls'");
        }

        [TestCase(3, 3, 4.2426f, 4)]
        [TestCase(3, 1, 3.4142f, 4)]
        public void Diagonal_steps_shorten_a_way(int x, int y, float length, int count)
        {
            Draw(NewMap("Walls"), "......#");

            var data = Ok(new { from = At(0, 1), to = At(x, 1 + y), walls = new[] { Walls }, diagonal = true });

            Assert.That((float)data["length"], Is.EqualTo(length).Within(0.001f));
            Assert.That(CellsOf(data), Has.Length.EqualTo(count));
        }

        [Test]
        public void A_diagonal_step_does_not_cut_the_corner_of_a_wall()
        {
            Draw(NewMap("Walls"), ".#");

            var data = Ok(new { from = At(0, 0), to = At(1, 1), walls = new[] { Walls }, diagonal = true });

            Assert.That(CellsOf(data), Is.EqualTo(new[] { (0, 0), (0, 1), (1, 1) }));
            Assert.That((float)data["length"], Is.EqualTo(2f));
        }

        [Test]
        public void A_diagonal_step_does_not_squeeze_between_two_walls()
        {
            Draw(
                NewMap("Walls"),
                "#.",
                ".#");

            var data = Ok(new { from = At(0, 0), to = At(1, 1), walls = new[] { Walls }, diagonal = true });

            Assert.That((float)data["length"], Is.EqualTo(6f));
            Assert.That(CellsOf(data), Has.No.Member((1, 0)).And.No.Member((0, 1)));
        }

        [Test]
        public void With_colliders_only_decoration_does_not_block()
        {
            var map = NewMap("Walls");
            Draw(
                map,
                "..+..",
                "..+..",
                "..+..");
            var all = new { from = At(0, 1), to = At(4, 1), walls = new[] { Walls } };
            var solid = new { from = At(0, 1), to = At(4, 1), walls = new[] { Walls }, collidersOnly = true };

            Assert.That((float)Ok(all)["length"], Is.EqualTo(8f));
            Assert.That((float)Ok(solid)["length"], Is.EqualTo(4f));

            map.SetTile(new Vector3Int(2, 1, 0), _wall);

            Assert.That((float)Ok(all)["length"], Is.EqualTo(8f));
            Assert.That((float)Ok(solid)["length"], Is.EqualTo(6f));
        }

        [Test]
        public void Colliders_only_does_not_change_floors()
        {
            Draw(NewMap("Floor"), "++++");

            var data = Ok(new { from = At(0, 0), to = At(3, 0), floors = new[] { Floor }, collidersOnly = true });

            Assert.That((float)data["length"], Is.EqualTo(3f));
        }

        [Test]
        public void An_isometric_layer_is_searched_by_its_z_and_points_lead_back_to_the_cells()
        {
            Ok(CreateMap, new { name = "Walls", layout = "isometric" });
            var map = GameObject.Find(Walls).GetComponent<Tilemap>();
            for (var y = 0; y < 5; y++)
            {
                map.SetTile(new Vector3Int(2, y, 1), _wall);
            }

            var ground = Ok(new { from = At(0, 2), to = At(4, 2), walls = new[] { Walls } });
            var upper = Ok(new { from = At(0, 2), to = At(4, 2), walls = new[] { Walls }, z = 1 });

            Assert.That((float)ground["length"], Is.EqualTo(4f));
            Assert.That((float)upper["length"], Is.EqualTo(10f));
            var cells = CellsOf(upper);
            for (var i = 0; i < cells.Length; i++)
            {
                // With the usual anchor of the tiles it is the place where the map draws them.
                var centre = map.GetCellCenterWorld(new Vector3Int(cells[i].Item1, cells[i].Item2, 1));
                Assert.That(Vector3.Distance(Vector(upper["points"][i]), centre), Is.LessThan(0.001f));
            }

            var again = Ok(new { from = new { point = upper["points"].First }, to = new { point = upper["points"].Last }, walls = new[] { Walls }, z = 1 });

            Assert.That(CellsOf(again), Is.EqualTo(cells));

            var last = Vector(upper["points"].Last);
            again = Ok(new { from = At(0, 2), to = new { point = new { last.x, last.y, z = 7f } }, walls = new[] { Walls }, z = 1 });

            Assert.That(CellsOf(again).Last(), Is.EqualTo((4, 2)), "the z of a position does not matter");
        }

        [Test]
        public void On_another_layer_floors_walls_and_colliders_are_of_that_layer()
        {
            var floor = NewMap("Floor");
            var map = NewMap("Walls");
            for (var x = 0; x < 5; x++)
            {
                floor.SetTile(new Vector3Int(x, 0, 1), _decor);
            }

            map.SetTile(new Vector3Int(1, 0, 1), _decor);
            map.SetTile(new Vector3Int(4, 0, 1), _wall);
            map.SetTile(new Vector3Int(2, 0, 0), _wall);
            var walls = new[] { Walls };
            var floors = new[] { Floor };

            var data = Ok(new { from = At(0, 0), to = At(3, 0), walls, floors, collidersOnly = true, z = 1 });

            Assert.That((float)data["length"], Is.EqualTo(3f));
            Assert.That((bool)Ok(new { from = At(0, 0), to = At(3, 0), walls, floors, z = 1 })["found"], Is.False);
            Fails(new { from = At(0, 0), to = At(4, 0), walls, floors, collidersOnly = true, z = 1 }, "'to', the cell 4, 0 of the layer z = 1, is blocked: it has a tile of the wall map 'Walls'");
            Fails(new { from = At(0, 0), to = At(3, 0), walls, floors }, "'from', the cell 0, 0 of the layer z = 0, is blocked: no map of 'floors'");
        }

        [Test]
        public void Positions_are_those_of_a_map_that_is_moved_in_its_grid()
        {
            var map = NewMap("Walls");
            Draw(map, "..#");
            map.transform.localPosition = new Vector3(0, 20, 0);

            var data = Ok(new { from = new { point = new { x = 0.5f, y = 21.5f, z = 0 } }, to = At(0, 0), walls = new[] { Walls } });

            Assert.That(CellsOf(data), Is.EqualTo(new[] { (0, 1), (0, 0) }));
            Assert.That(Vector3.Distance(Vector(data["points"].First), new Vector3(0.5f, 21.5f, 0)), Is.LessThan(0.001f));
        }

        [Test]
        public void A_closed_room_of_an_isometric_map_has_no_way_out()
        {
            Ok(CreateMap, new { name = "Walls", layout = "isometric" });
            var map = GameObject.Find(Walls).GetComponent<Tilemap>();
            Draw(
                map,
                "#####",
                "#...#",
                "#...#",
                "#...#",
                "#####");

            var data = Ok(new { from = At(2, 2), to = At(7, 2), walls = new[] { Walls } });

            Assert.That((bool)data["found"], Is.False);
            Assert.That(data["cells"], Is.Empty);
            Assert.That((int)data["visited"], Is.EqualTo(9));
            Assert.That(((int)data["closest"]["x"], (int)data["closest"]["y"]), Is.EqualTo((3, 2)));
            var centre = map.GetCellCenterWorld(new Vector3Int(3, 2, 0));
            Assert.That(Vector3.Distance(Vector(data["closestPoint"]), centre), Is.LessThan(0.001f));
        }

        [Test]
        public void With_z_as_y_the_z_of_a_point_does_not_choose_the_layer()
        {
            Ok(CreateMap, new { name = "Walls", layout = "isometricZAsY" });
            var map = GameObject.Find(Walls).GetComponent<Tilemap>();
            map.SetTile(new Vector3Int(9, 9, 1), _wall);
            var start = map.GetCellCenterWorld(new Vector3Int(0, 2, 1));
            var goal = map.GetCellCenterWorld(new Vector3Int(4, 2, 1));

            var data = Ok(new
            {
                from = new { point = new { x = start.x, y = start.y, z = 0f } },
                to = new { point = new { x = goal.x, y = goal.y, z = 7f } },
                walls = new[] { Walls },
                z = 1
            });

            Assert.That(CellsOf(data).First(), Is.EqualTo((0, 2)));
            Assert.That(CellsOf(data).Last(), Is.EqualTo((4, 2)));
            Assert.That(Vector3.Distance(Vector(data["points"].First), start), Is.LessThan(0.001f));
        }

        [Test]
        public void A_point_is_taken_in_the_place_of_the_grid()
        {
            Draw(NewMap("Walls"), "..#");
            GameObject.Find("/Grid").transform.position = new Vector3(10, 0, 0);

            var data = Ok(new { from = new { point = new { x = 10.2f, y = 2.9f, z = 0 } }, to = At(0, 0), walls = new[] { Walls } });

            Assert.That(CellsOf(data).First(), Is.EqualTo((0, 2)));
            Assert.That(Vector(data["points"].First), Is.EqualTo(new Vector3(10.5f, 2.5f, 0)));
        }

        [Test]
        public void The_search_stops_at_the_limit_and_lists_the_first_500_cells_of_a_way()
        {
            Draw(NewMap("Walls"), ".#");

            // With one cell around them the two ends span 1000 x 1000 cells.
            var data = Ok(new { from = At(0, 0), to = At(997, 997), walls = new[] { Walls } });

            Assert.That((float)data["length"], Is.EqualTo(1994f));
            Assert.That((int)data["totalCells"], Is.EqualTo(1995));
            Assert.That(data["cells"].Count(), Is.EqualTo(500));
            Assert.That(data["points"].Count(), Is.EqualTo(500));
            var cells = CellsOf(data);
            Assert.That(cells[0], Is.EqualTo((0, 0)));
            Assert.That(cells.Skip(1).Zip(cells, (b, a) => Math.Abs(b.Item1 - a.Item1) + Math.Abs(b.Item2 - a.Item2)), Is.All.EqualTo(1));
            Assert.That(Vector(data["points"].First), Is.EqualTo(new Vector3(0.5f, 0.5f, 0)));
            Fails(new { from = At(0, 0), to = At(998, 997), walls = new[] { Walls } }, "1001 x 1000 cells, more than 1000000");
        }

        [Test]
        public void A_closed_goal_in_a_field_of_the_largest_size_is_told()
        {
            var map = NewMap("Walls");
            foreach (var (x, y) in new[] { (995, 996), (997, 996), (996, 995), (996, 997) })
            {
                map.SetTile(new Vector3Int(x, y, 0), _wall);
            }

            var data = Ok(new { from = At(0, 0), to = At(996, 996), walls = new[] { Walls } });

            // The whole field without the four walls and the goal.
            Assert.That((bool)data["found"], Is.False);
            Assert.That((int)data["visited"], Is.EqualTo((1000 * 1000) - 5));
        }

        [Test]
        public void Maps_moved_against_each_other_are_matched_by_cells_and_positions_are_of_the_first_floor()
        {
            var floor = NewMap("Floor");
            Draw(floor, "###");
            floor.transform.localPosition = new Vector3(0, 20, 0);
            var walls = NewMap("Walls");
            Draw(walls, ".#.");
            walls.transform.localPosition = new Vector3(0, 40, 0);

            Fails(new { from = At(0, 0), to = At(1, 0), walls = new[] { Walls }, floors = new[] { Floor } }, "a tile of the wall map 'Walls'");
            var data = Ok(new { from = new { point = new { x = 0.5f, y = 20.5f, z = 0 } }, to = At(0, 0), walls = new[] { Walls }, floors = new[] { Floor } });

            Assert.That(CellsOf(data), Is.EqualTo(new[] { (0, 0) }));
            Assert.That(Vector3.Distance(Vector(data["points"].First), new Vector3(0.5f, 20.5f, 0)), Is.LessThan(0.001f));
        }

        [Test]
        public void Each_of_several_wall_maps_blocks_and_colliders_only_counts_in_each()
        {
            Draw(NewMap("Walls"), "..#..", ".....");
            Draw(NewMap("Props"), ".....", "..+..");
            var walls = new[] { Walls, "/Grid/Props" };

            var all = Ok(new { from = At(0, 0), to = At(4, 0), walls });
            var solid = Ok(new { from = At(0, 0), to = At(4, 0), walls, collidersOnly = true });

            // Both rows are closed in the column 2, so the way goes around it below or above.
            Assert.That((float)all["length"], Is.EqualTo(6f));
            Assert.That((float)solid["length"], Is.EqualTo(4f));
        }

        [Test]
        public void Without_a_way_the_closest_cell_is_found_also_with_diagonal_steps()
        {
            Draw(
                NewMap("Walls"),
                "#####",
                "#...#",
                "#...#",
                "#...#",
                "#####");

            var data = Ok(new { from = At(1, 1), to = At(7, 2), walls = new[] { Walls }, diagonal = true });

            Assert.That((bool)data["found"], Is.False);
            Assert.That((int)data["visited"], Is.EqualTo(9));
            Assert.That(((int)data["closest"]["x"], (int)data["closest"]["y"]), Is.EqualTo((3, 2)));
        }

        [Test]
        public void A_way_is_found_over_the_maps_of_a_prefab_file()
        {
            const string folder = "Assets/PlaywardenTilePathTests";
            AssetDatabase.DeleteAsset(folder);
            AssetDatabase.CreateFolder("Assets", "PlaywardenTilePathTests");
            try
            {
                var tile = NewTile("Saved", Tile.ColliderType.Grid);
                AssetDatabase.CreateAsset(tile, folder + "/Saved.asset");
                var room = new GameObject("Room", typeof(Grid));
                var map = new GameObject("Walls", typeof(Tilemap), typeof(TilemapRenderer));
                map.transform.SetParent(room.transform, false);
                map.GetComponent<Tilemap>().SetTile(new Vector3Int(1, 0, 0), tile);
                PrefabUtility.SaveAsPrefabAsset(room, folder + "/Room.prefab");
                Object.DestroyImmediate(room);

                var data = Ok(new { from = At(0, 0), to = At(2, 0), walls = new[] { folder + "/Room.prefab#/Room/Walls" } });

                Assert.That((float)data["length"], Is.EqualTo(4f));
            }
            finally
            {
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void Wrong_places_are_refused()
        {
            Draw(NewMap("Walls"), "..#");
            var walls = new[] { Walls };

            Fails(new { from = At(2, 0), to = At(0, 0), walls }, "'from', the cell 2, 0 of the layer z = 0, is blocked");
            Fails(new { from = At(0, 0), to = At(2, 0), walls }, "'to', the cell 2, 0");
            Fails(new { from = new { }, to = At(0, 0), walls }, "'from' needs 'cell' or 'point'");
            Fails(new { from = At(0, 0), to = new { cell = new { x = 1, y = 0 }, point = new { x = 1, y = 0, z = 0 } }, walls }, "'to' needs 'cell' or 'point'");
            Fails(new { from = At(0, 0), to = At(1000001, 0), walls }, "farther than 1000000");
            Fails(new { from = At(0, 0), to = new { point = new { x = 2000000, y = 0, z = 0 } }, walls }, "farther than 1000000");
            Fails(new { from = At(0, 0), to = At(1000000, 0), walls }, "1000003 x 3 cells, more than 1000000");
            Fails(new { from = At(0, 0), to = At(1, 0), walls, z = 1000001 }, "'z' must be");
        }

        [Test]
        public void Wrong_maps_are_refused()
        {
            NewMap("Walls");
            var other = new GameObject("Other", typeof(Grid));
            new GameObject("Far", typeof(Tilemap)).transform.SetParent(other.transform, false);
            var hex = new GameObject("Hex", typeof(Grid));
            hex.GetComponent<Grid>().cellLayout = GridLayout.CellLayout.Hexagon;
            new GameObject("Cells", typeof(Tilemap)).transform.SetParent(hex.transform, false);
            new GameObject("Lone", typeof(Tilemap));
            var from = At(0, 0);
            var to = At(1, 0);

            Fails(new { from, to }, "Neither 'walls' nor 'floors'");
            Fails(new { from, to, walls = new string[0], floors = new string[0] }, "Neither 'walls' nor 'floors'");
            Fails(new { from, to, walls = new[] { Walls }, floors = new[] { "/Other/Far" } }, "another Grid");
            Fails(new { from, to, walls = new[] { "/Hex/Cells" } }, "Hexagon");
            Fails(new { from, to, walls = new[] { "/Lone" } }, "no Grid above it");
            Fails(new { from, to, walls = new[] { "/Other" } }, "has no Tilemap");
            Fails(new { from, to, walls = new[] { " " } }, "empty entry");
        }

        // A map in the Grid at the root of the scene, which the first one makes.
        private static Tilemap NewMap(string name)
        {
            var grid = GameObject.Find("/Grid");
            if (grid == null)
            {
                grid = new GameObject("Grid", typeof(Grid));
            }

            var map = new GameObject(name, typeof(Tilemap), typeof(TilemapRenderer));
            map.transform.SetParent(grid.transform, false);
            return map.GetComponent<Tilemap>();
        }

        // Cells from 0, 0 at the bottom left: '#' is a wall tile, '+' a tile without a collider, '.' no tile.
        private void Draw(Tilemap map, params string[] rows)
        {
            for (var row = 0; row < rows.Length; row++)
            {
                for (var x = 0; x < rows[row].Length; x++)
                {
                    var symbol = rows[row][x];
                    if (symbol != '.')
                    {
                        map.SetTile(new Vector3Int(x, rows.Length - 1 - row, 0), symbol == '#' ? _wall : _decor);
                    }
                }
            }
        }

        private static Tile NewTile(string name, Tile.ColliderType collider)
        {
            var tile = ScriptableObject.CreateInstance<Tile>();
            tile.name = name;
            tile.colliderType = collider;
            return tile;
        }

        private static object At(int x, int y)
        {
            return new { cell = new { x, y } };
        }

        private static (int, int)[] CellsOf(JToken data)
        {
            return data["cells"].Select(c => ((int)c["x"], (int)c["y"])).ToArray();
        }

        private static Vector3 Vector(JToken value)
        {
            return new Vector3((float)value["x"], (float)value["y"], (float)value["z"]);
        }

        private static List<(MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(TilePathTools) || m.DeclaringType == typeof(TilemapTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private JToken Ok(object args)
        {
            return Ok(Find, args);
        }

        private JToken Ok(string tool, object args)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.True, result.Error?.Message + " " + result.Error?.Hint);
            return result.Data;
        }

        private void Fails(object args, string text)
        {
            var result = Call(Find, args);
            Assert.That(result.Ok, Is.False, $"{JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(ErrorCodes.InvalidArguments), result.Error.Message);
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
