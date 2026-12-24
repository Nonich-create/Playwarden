using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Unity.Collections;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tests.Components;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Tilemaps;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>Colliders, bodies, queries, layer tables and the simulation through the real dispatcher.</summary>
    public class PhysicsToolsTests
    {
        private const string Folder = "Assets/AiBridgePhysicsTests";
        private const string PrefsKey = "UnityAiBridge.tests.physics";
        private static readonly string[] SettingsFiles = { "ProjectSettings/DynamicsManager.asset", "ProjectSettings/Physics2DSettings.asset" };

        private DispatcherHarness _bridge;
        private Dictionary<string, byte[]> _settings;
        private int _previews;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgePhysicsTests");
            Undo.ClearAll();
            _settings = SettingsFiles.Where(f => File.Exists(Full(f))).ToDictionary(f => f, f => File.ReadAllBytes(Full(f)));
            _bridge = new DispatcherHarness(PrefsKey, Candidates(), ProjectRoot());
            _bridge.Policy.SetLevel(AccessLevel.ProjectSettingsWrite, true);
            _previews = EditorSceneManager.previewSceneCount;
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            PhysicsSandbox.Stepped = null;
            PhysicsTools.TimeLimit = TimeSpan.FromSeconds(10);
            _bridge.Dispose();
            var changed = _settings.Where(s => !File.ReadAllBytes(Full(s.Key)).SequenceEqual(s.Value)).Select(s => s.Key).ToList();
            changed.ForEach(f => File.WriteAllBytes(Full(f), _settings[f]));
            SettingsMemory.Reload(ProjectRoot(), changed);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        // ----- simulate_physics -----

        [Test]
        public void A_cube_above_the_floor_is_shown_lying_and_the_scene_has_no_trace_of_it()
        {
            Floor();
            var cube = Body("Crate", new Vector3(0, 3, 0));
            var child = new GameObject("Label").transform;
            child.SetParent(cube.transform, false);
            child.localPosition = Vector3.up;
            SaveScene("Main");
            Undo.RecordObject(cube.transform, "Turn");
            cube.transform.position = new Vector3(0, 4, 0);
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            EditorSceneManager.SaveOpenScenes();
            var mode = Physics.simulationMode;
            var count = Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None).Length;

            Ok("simulate_physics", new { seconds = 5 }, out var data);

            var body = data["bodies"].Single();
            Assert.That((string)body["path"], Is.EqualTo("/Crate"));
            Assert.That((float)body["position"]["y"], Is.EqualTo(0.5f).Within(0.02f));
            Assert.That((bool)body["sleeping"], Is.True);
            Assert.That(body["falling"], Is.Null);
            Assert.That((float)body["moved"], Is.EqualTo(2.5f).Within(0.02f));
            Assert.That((float)data["settledAt"], Is.InRange(0.5f, 4f));
            Assert.That((bool)data["kept"], Is.False);
            var contact = data["contacts"].Single();
            Assert.That(((string)contact["a"]["name"], (string)contact["b"]["name"], (bool)contact["trigger"]), Is.EqualTo(("Crate", "Floor", false)));
            Assert.That((float)contact["time"], Is.EqualTo(Mathf.Sqrt(2 * 2.5f / 9.81f)).Within(0.06f));
            Assert.That(data["warnings"], Is.Null);

            Assert.That(cube.transform.position, Is.EqualTo(new Vector3(0, 3, 0)));
            Assert.That(child.localPosition, Is.EqualTo(Vector3.up));
            Assert.That(cube.GetComponent<Rigidbody>().linearVelocity, Is.EqualTo(Vector3.zero));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False, "The scene is not marked as changed.");
            Assert.That(Physics.simulationMode, Is.EqualTo(mode));
            Assert.That(EditorSceneManager.previewSceneCount, Is.EqualTo(_previews));
            Assert.That(Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None).Length, Is.EqualTo(count));
            Undo.PerformRedo();
            Assert.That(cube.transform.position.y, Is.EqualTo(4f), "What the user could redo can still be redone.");
        }

        [Test]
        public void The_copy_moves_as_the_scene_itself_would()
        {
            var floor = Floor();
            floor.transform.rotation = Quaternion.Euler(0, 0, 7);
            var parent = new GameObject("Room").transform;
            parent.SetPositionAndRotation(new Vector3(2, 1, -1), Quaternion.Euler(10, 30, 5));
            parent.localScale = new Vector3(1.5f, 0.7f, 1);
            var crates = Enumerable.Range(0, 4).Select(i => Body("Crate" + i, new Vector3((3 * i) - 8, 2 + (0.4f * i), 0))).ToList();
            crates[1].transform.SetParent(parent, true);
            var ball = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            ball.name = "Ball";
            ball.transform.position = new Vector3(4, 4, 0);
            ball.AddComponent<Rigidbody>().mass = 3;
            var hinge = ball.AddComponent<HingeJoint>();
            hinge.connectedBody = crates[3].GetComponent<Rigidbody>();
            var bodies = crates.Append(ball).ToList();

            Ok("simulate_physics", new { seconds = 1 }, out var data);

            var mode = Physics.simulationMode;
            Physics.simulationMode = SimulationMode.Script;
            try
            {
                Physics.SyncTransforms();
                for (var i = 0; i < Mathf.RoundToInt(1 / UnityEngine.Time.fixedDeltaTime); i++)
                {
                    Physics.Simulate(UnityEngine.Time.fixedDeltaTime);
                }
            }
            finally
            {
                Physics.simulationMode = mode;
            }

            foreach (var body in bodies)
            {
                var shown = Vector(data["bodies"].Single(b => (string)b["object"]["name"] == body.name)["position"]);
                Assert.That(Vector3.Distance(shown, body.transform.position), Is.LessThan(0.005f), $"{body.name}: {shown} and {body.transform.position}");
                Assert.That((float)data["bodies"].Single(b => (string)b["object"]["name"] == body.name)["moved"], Is.GreaterThan(0.1f));
            }
        }

        [Test]
        public void What_falls_through_is_told()
        {
            var floor = Floor();
            floor.GetComponent<Collider>().enabled = false;
            Body("Crate", new Vector3(0, 3, 0));

            Ok("simulate_physics", new { seconds = 2 }, out var data);

            Assert.That((bool)data["bodies"][0]["falling"], Is.True);
            Assert.That((float)data["bodies"][0]["position"]["y"], Is.LessThan(-10));
            Assert.That((float)data["bodies"][0]["speed"], Is.EqualTo(19.6f).Within(0.5f));
            Assert.That(data["settledAt"], Is.Null);
            Assert.That((float)data["seconds"], Is.EqualTo(2f).Within(0.001f));
            Assert.That((string)data["warnings"].Single(), Does.Contain("Still falling").And.Contain("/Crate"));
        }

        [Test]
        public void A_2D_body_falls_on_a_2D_floor_and_stays_in_the_scene()
        {
            var floor = new GameObject("Floor2D");
            floor.AddComponent<BoxCollider2D>().size = new Vector2(20, 1);
            var hero = new GameObject("Hero");
            hero.transform.position = new Vector3(0, 3, 7);
            hero.AddComponent<CircleCollider2D>().radius = 0.5f;
            var body = hero.AddComponent<Rigidbody2D>();
            var coin = new GameObject("Coin");
            coin.transform.position = new Vector3(0, 2, 0);
            coin.AddComponent<CircleCollider2D>().isTrigger = true;
            SaveScene("Main2D");

            Ok("simulate_physics", new { seconds = 5 }, out var data);

            var shown = data["bodies"].Single();
            Assert.That((float)shown["position"]["y"], Is.EqualTo(1f).Within(0.03f));
            Assert.That((float)shown["position"]["z"], Is.EqualTo(7f), "2D physics leaves the depth alone.");
            Assert.That((bool)shown["sleeping"], Is.True);
            var contacts = data["contacts"].Select(c => ((string)c["a"]["name"], (string)c["b"]["name"], (bool)c["trigger"])).ToList();
            Assert.That(contacts, Is.EqualTo(new[] { ("Hero", "Coin", true), ("Hero", "Floor2D", false) }));
            Assert.That(hero.transform.position, Is.EqualTo(new Vector3(0, 3, 7)));
            Assert.That(body.linearVelocity, Is.EqualTo(Vector2.zero));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
        }

        [Test]
        public void A_tilemap_holds_a_body()
        {
            var tile = ScriptableObject.CreateInstance<Tile>();
            tile.sprite = SpriteOf(null);
            tile.colliderType = Tile.ColliderType.Grid;
            AssetDatabase.CreateAsset(tile, Folder + "/Ground.asset");
            var grid = new GameObject("Grid", typeof(Grid));
            var map = new GameObject("Ground", typeof(Tilemap), typeof(TilemapRenderer), typeof(TilemapCollider2D));
            map.transform.SetParent(grid.transform, false);
            for (var x = -3; x < 3; x++)
            {
                map.GetComponent<Tilemap>().SetTile(new Vector3Int(x, 0, 0), tile);
            }

            var hero = new GameObject("Hero");
            hero.transform.position = new Vector3(0.4f, 3, 0);
            hero.AddComponent<BoxCollider2D>().size = Vector2.one;
            hero.AddComponent<Rigidbody2D>();

            Ok("simulate_physics", new { seconds = 4 }, out var data);

            Assert.That((float)data["bodies"][0]["position"]["y"], Is.EqualTo(1.5f).Within(0.03f), "The tiles are from 0 to 1.");
            Assert.That((string)data["contacts"][0]["b"]["name"], Is.EqualTo("Ground"));
        }

        [Test]
        public void A_trigger_on_the_way_is_a_contact_and_stops_nothing()
        {
            Floor();
            Body("Crate", new Vector3(0, 5, 0));
            var zone = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            zone.name = "Zone";
            zone.transform.position = new Vector3(0, 2.5f, 0);
            zone.GetComponent<Collider>().isTrigger = true;
            // Its box is touched, the ball in it is not.
            var beside = Object.Instantiate(zone, new Vector3(0.9f, 3, 0.9f), Quaternion.identity);
            beside.name = "Beside";

            Ok("simulate_physics", new { seconds = 5 }, out var data);

            Assert.That(data["contacts"].Select(c => ((string)c["a"]["name"], (string)c["b"]["name"], (bool)c["trigger"])), Is.EqualTo(new[] { ("Crate", "Zone", true), ("Crate", "Floor", false) }));
            Assert.That((float)data["bodies"][0]["position"]["y"], Is.EqualTo(0.5f).Within(0.02f));
        }

        [Test]
        public void With_targets_the_other_bodies_stand_still_and_hold_them()
        {
            var shelf = Body("Shelf", new Vector3(0, 2, 0));
            Body("Vase", new Vector3(0, 4, 0));
            Body("Stone", new Vector3(5, 4, 0));

            Ok("simulate_physics", new { seconds = 5, targets = new[] { "/Vase" } }, out var data);

            Assert.That((string)data["bodies"].Single()["path"], Is.EqualTo("/Vase"));
            Assert.That((float)data["bodies"][0]["position"]["y"], Is.EqualTo(3f).Within(0.02f), "On the shelf, which floats in the air.");
            Assert.That((string)data["contacts"].Single()["b"]["id"], Is.EqualTo(IdOf(shelf)));
        }

        [Test]
        public void Joints_hold_in_the_copy_and_break_only_there()
        {
            var hook = new GameObject("Hook").AddComponent<Rigidbody>();
            hook.isKinematic = true;
            var lamp = Body("Lamp", new Vector3(0, -2, 0));
            var strong = lamp.AddComponent<FixedJoint>();
            strong.connectedBody = hook;
            var weight = Body("Weight", new Vector3(9, -2, 0));
            weight.GetComponent<Rigidbody>().mass = 1000;
            var weak = weight.AddComponent<FixedJoint>();
            weak.connectedBody = hook;
            weak.breakForce = 1;

            Ok("simulate_physics", new { seconds = 1 }, out var data);

            float Moved(string name) => (float)data["bodies"].Single(b => (string)b["object"]["name"] == name)["moved"];
            Assert.That(Moved("Lamp"), Is.LessThan(0.05f));
            Assert.That(Moved("Weight"), Is.GreaterThan(4));
            Assert.That(string.Join("|", data["warnings"]), Does.Contain("Joints that broke").And.Contain("/Weight"));
            Assert.That(weak != null && weak.connectedBody == hook, Is.True);
            Assert.That(strong.connectedBody, Is.SameAs(hook));
        }

        [Test]
        public void An_articulation_falls_as_a_whole_or_stands_still_when_it_was_not_asked_for()
        {
            Floor();
            var arm = Cube("Arm", new Vector3(0, 3, 0));
            arm.AddComponent<ArticulationBody>();
            var hand = Cube("Hand", new Vector3(1, 3, 0));
            hand.transform.SetParent(arm.transform, true);
            hand.AddComponent<ArticulationBody>().jointType = ArticulationJointType.FixedJoint;
            Body("Crate", new Vector3(0, 5, 0));
            float Height(JToken data, string name) => (float)data["bodies"].Single(b => (string)b["object"]["name"] == name)["position"]["y"];

            Ok("simulate_physics", new { seconds = 5 }, out var all);
            Ok("simulate_physics", new { seconds = 5, targets = new[] { "/Crate" } }, out var one);

            Assert.That(Height(all, "Arm"), Is.EqualTo(0.5f).Within(0.05f));
            Assert.That(Height(all, "Hand"), Is.EqualTo(0.5f).Within(0.05f));
            Assert.That(Height(one, "Crate"), Is.EqualTo(4f).Within(0.02f), "It lies on the arm in the air.");
            Assert.That(one["bodies"].Count(), Is.EqualTo(1));
        }

        [Test]
        public void A_trigger_sees_only_the_layers_that_it_collides_with()
        {
            var crate = Body("Crate", new Vector3(0, 3, 0));
            crate.layer = LayerMask.NameToLayer("Water");
            var blind = Cube("Blind", Vector3.zero).GetComponent<Collider>();
            blind.isTrigger = true;
            blind.excludeLayers = 1 << crate.layer;
            Cube("Seeing", Vector3.zero).GetComponent<Collider>().isTrigger = true;

            Ok("simulate_physics", new { seconds = 2 }, out var data);

            Assert.That(data["contacts"].Select(c => (string)c["b"]["name"]), Is.EqualTo(new[] { "Seeing" }));
        }

        [Test]
        public void Scripts_of_the_game_do_not_run_and_listeners_of_the_project_hear_nothing()
        {
            Floor();
            var crate = Body("Crate", new Vector3(0, 1, 0));
            crate.AddComponent<UiScriptProbe>();
            var heard = 0;
            void Listen(PhysicsScene scene, NativeArray<ContactPairHeader>.ReadOnly pairs) => heard++;
            Physics.ContactEvent += Listen;
            try
            {
                UiScriptProbe.Calls = 0;

                Ok("simulate_physics", new { seconds = 2 }, out var data);

                Assert.That(data["contacts"].Count(), Is.EqualTo(1));
                Assert.That(UiScriptProbe.Calls, Is.Zero);
                Assert.That(heard, Is.Zero);
                var listeners = (Delegate)typeof(Physics).GetField("ContactEvent", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
                Assert.That(listeners.GetInvocationList().Length, Is.EqualTo(1), "The listener of the project is back, and the one of the tool is gone.");
            }
            finally
            {
                Physics.ContactEvent -= Listen;
            }
        }

        [Test]
        public void An_exception_in_the_middle_leaves_nothing_behind([Values("simulate_physics", "settle_physics")] string tool)
        {
            Floor();
            var cube = Body("Crate", new Vector3(0, 3, 0));
            SaveScene("Broken");
            PhysicsSandbox.Stepped = step =>
            {
                if (step == 20)
                {
                    throw new InvalidOperationException("On purpose.");
                }
            };
            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true;

            var result = Call(tool, new { seconds = 5 });

            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = false;
            Assert.That(result.Ok, Is.False);
            RequireUntouched(cube);
            PhysicsSandbox.Stepped = null;
            Ok("simulate_physics", new { seconds = 5 }, out var data);
            Assert.That((bool)data["bodies"][0]["sleeping"], Is.True, "The next call works.");
        }

        [Test]
        public void A_cancelled_call_ends_at_the_next_step()
        {
            Floor();
            var cube = Body("Crate", new Vector3(0, 100, 0));
            SaveScene("Cancelled");
            var last = 0;
            PhysicsSandbox.Stepped = step =>
            {
                last = step;
                if (step == 5)
                {
                    _bridge.Dispatcher.Cancel("r1");
                }
            };

            var result = Call("settle_physics", new { seconds = 30 });

            Assert.That(result.Ok, Is.False);
            Assert.That(result.Error.Code, Is.EqualTo(ErrorCodes.Cancelled));
            Assert.That(last, Is.InRange(5, 1000), "Of 1500 steps.");
            RequireUntouched(cube);
        }

        [Test]
        public void The_limit_of_real_time_gives_a_part_and_keeps_nothing()
        {
            var cube = Body("Crate", new Vector3(0, 3, 0));
            SaveScene("Late");
            PhysicsTools.TimeLimit = TimeSpan.FromMilliseconds(30);
            PhysicsSandbox.Stepped = _ => System.Threading.Thread.Sleep(10);

            Ok("simulate_physics", new { seconds = 30 }, out var data);
            Fails("settle_physics", new { seconds = 30 }, ErrorCodes.ToolFailed, "Nothing was changed");

            Assert.That((float)data["seconds"], Is.InRange(0.01f, 0.2f));
            Assert.That(string.Join("|", data["warnings"]), Does.Contain("at that moment"));
            RequireUntouched(cube);
        }

        [Test]
        public void Two_open_scenes_are_one_world_and_both_stay_as_they_are()
        {
            Floor();
            SaveScene("First");
            var second = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            var cube = Body("Crate", new Vector3(0, 3, 0));
            SceneManager.MoveGameObjectToScene(cube, second);
            EditorSceneManager.SaveScene(second, Folder + "/Second.unity");
            EditorSceneManager.SaveOpenScenes();

            Ok("simulate_physics", new { seconds = 5 }, out var data);

            Assert.That((float)data["bodies"][0]["position"]["y"], Is.EqualTo(0.5f).Within(0.02f));
            Assert.That(SceneManager.GetSceneAt(0).isDirty || SceneManager.GetSceneAt(1).isDirty, Is.False);
            Ok("settle_physics", new { seconds = 5 }, out _);
            Assert.That(SceneManager.GetSceneAt(0).isDirty, Is.False, "Nothing in it has moved.");
            Assert.That(SceneManager.GetSceneAt(1).isDirty, Is.True);
        }

        [Test]
        public void Many_bodies_for_the_longest_time_stay_below_the_limit()
        {
            Floor().transform.localScale = new Vector3(100, 1, 100);
            for (var i = 0; i < 400; i++)
            {
                Body("Crate" + i, new Vector3((i % 10) * 1.1f, 1 + (i / 100 * 1.5f), (i / 10 % 10) * 1.1f));
            }

            var watch = System.Diagnostics.Stopwatch.StartNew();
            Ok("simulate_physics", new { seconds = 30, limit = 5 }, out var data);
            Debug.Log($"400 bodies: {watch.ElapsedMilliseconds} ms, {data["seconds"]} s simulated, {data["contactsTotal"]} contacts.");

            Assert.That(data["bodies"].Count(), Is.EqualTo(5));
            Assert.That((int)data["bodiesTotal"], Is.EqualTo(400));
            Assert.That(data["contacts"].Count(), Is.EqualTo(5));
            Assert.That(watch.Elapsed.TotalSeconds, Is.LessThan(15));
        }

        [Test]
        public void A_wrong_request_for_a_simulation_is_refused()
        {
            Floor();
            var still = Body("Still", Vector3.up);
            still.GetComponent<Rigidbody>().isKinematic = true;

            Fails("simulate_physics", new { seconds = 31 }, ErrorCodes.InvalidArguments, "'seconds'");
            Fails("simulate_physics", new { seconds = -1 }, ErrorCodes.InvalidArguments, "'seconds'");
            Fails("simulate_physics", new { targets = new string[0] }, ErrorCodes.InvalidArguments, "'targets'");
            Fails("simulate_physics", new { targets = new[] { "/Floor" } }, ErrorCodes.InvalidArguments, "no active Rigidbody");
            Ok("simulate_physics", new { targets = new[] { "/Still" } }, out var data);
            Assert.That(string.Join("|", data["warnings"]), Does.Contain("Kinematic or static").And.Contain("/Still"));
            Assert.That(data["bodies"], Is.Empty);
        }

        // ----- settle_physics -----

        [Test]
        public void Settling_moves_the_objects_and_one_undo_brings_them_back()
        {
            Floor();
            var cube = Body("Crate", new Vector3(0, 3, 0));
            cube.transform.rotation = Quaternion.Euler(0, 0, 30);
            var rider = Body("Rider", new Vector3(0, 6, 0));
            rider.transform.SetParent(cube.transform, true);
            SaveScene("Settle");
            var places = new[] { cube, rider }.Select(o => (o.transform.position, o.transform.rotation)).ToList();

            var id = Ok("settle_physics", new { seconds = 10 }, out var data);

            Assert.That((bool)data["kept"], Is.True);
            foreach (var go in new[] { cube, rider })
            {
                var shown = data["bodies"].Single(b => (string)b["object"]["name"] == go.name);
                Assert.That(Vector3.Distance(go.transform.position, Vector(shown["position"])), Is.LessThan(0.001f), go.name);
            }

            Assert.That(cube.transform.position.y, Is.EqualTo(0.5f).Within(0.03f));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.True);
            Revert(id);
            Assert.That(Vector3.Distance(cube.transform.position, places[0].position), Is.LessThan(0.0001f));
            Assert.That(Vector3.Distance(rider.transform.position, places[1].position), Is.LessThan(0.0001f));
            Assert.That(Quaternion.Angle(cube.transform.rotation, places[0].rotation), Is.LessThan(0.01f));
        }

        [Test]
        public void A_dry_run_of_settling_shows_the_end_and_leaves_the_scene()
        {
            Floor();
            var cube = Body("Crate", new Vector3(0, 3, 0));

            _bridge.Enqueue("dry", "settle_physics", new JObject { ["seconds"] = 5 }, dryRun: true);
            _bridge.Update(2);

            var result = _bridge.Results.Single(r => r.RequestId == "dry");
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            Assert.That(cube.transform.position, Is.EqualTo(new Vector3(0, 3, 0)));
        }

        [Test]
        public void Simulating_needs_no_right_to_write_and_settling_does()
        {
            Floor();
            var cube = Body("Crate", new Vector3(0, 3, 0));
            _bridge.Policy.SetLevel(AccessLevel.SceneWrite, false);

            Ok("simulate_physics", new { seconds = 1 }, out _);
            Assert.That(Assert.Throws<ToolException>(() => Call("settle_physics", new { seconds = 1 })).Code, Is.EqualTo(ErrorCodes.AccessDenied));

            Assert.That(cube.transform.position.y, Is.EqualTo(3f));
            var tools = Candidates().Select(c => c.Item2).ToDictionary(t => t.Name, t => t.Access);
            Assert.That(tools, Is.EquivalentTo(new Dictionary<string, AccessLevel>
            {
                ["add_collider"] = AccessLevel.SceneWrite, ["set_rigidbody"] = AccessLevel.SceneWrite, ["settle_physics"] = AccessLevel.SceneWrite,
                ["physics_query"] = AccessLevel.ReadOnly, ["simulate_physics"] = AccessLevel.ReadOnly, ["set_layer_collisions"] = AccessLevel.ProjectSettingsWrite
            }));
        }

        // ----- physics_query -----

        [Test]
        public void A_ray_finds_the_floor_below_also_right_after_a_move_and_one_that_misses_finds_nothing()
        {
            var floor = Floor();
            var origin = new { x = 1, y = 5, z = 0 };
            var down = new { x = 0, y = -3, z = 0 };
            Ok("physics_query", new { kind = "Ray", origin, direction = down }, out var first);
            floor.transform.position += Vector3.down;

            Ok("physics_query", new { kind = "Ray", origin, direction = down }, out var moved);
            Ok("physics_query", new { kind = "Ray", origin, direction = new { x = 0, y = 1, z = 0 } }, out var up);
            Ok("physics_query", new { kind = "Ray", origin, direction = down, distance = 4 }, out var shorter);

            var hit = first["hits"].Single();
            Assert.That(((string)hit["path"], (string)hit["collider"], (string)hit["layer"], (bool)hit["trigger"]), Is.EqualTo(("/Floor", "BoxCollider", "Default", false)));
            Assert.That(Vector3.Distance(Vector(hit["point"]), new Vector3(1, 0, 0)), Is.LessThan(0.001f));
            Assert.That(Vector3.Distance(Vector(hit["normal"]), Vector3.up), Is.LessThan(0.001f));
            Assert.That((float)hit["distance"], Is.EqualTo(5f).Within(0.001f));
            Assert.That((float)moved["hits"].Single()["distance"], Is.EqualTo(6f).Within(0.001f), "The floor is where the scene has it now.");
            Assert.That((int)up["total"], Is.Zero);
            Assert.That(up["hits"], Is.Empty);
            Assert.That(shorter["hits"], Is.Empty);
        }

        [Test]
        public void Boxes_spheres_and_overlaps_see_what_a_ray_passes()
        {
            Floor();
            var post = Cube("Post", new Vector3(0.8f, 2, 0));
            post.layer = LayerMask.NameToLayer("Water");
            var zone = Cube("Zone", new Vector3(0, 3, 0));
            zone.GetComponent<Collider>().isTrigger = true;
            var origin = new { x = 0, y = 5, z = 0 };
            var down = new { x = 0, y = -1, z = 0 };
            string[] Names(JToken data) => data["hits"].Select(h => (string)h["object"]["name"]).ToArray();

            Ok("physics_query", new { kind = "Ray", origin, direction = down }, out var ray);
            Ok("physics_query", new { kind = "Box", origin, direction = down, size = new { x = 1, y = 0.1, z = 1 }, triggers = false }, out var box);
            Ok("physics_query", new { kind = "Sphere", origin, direction = down, size = 1, layers = new[] { "Water" } }, out var sphere);
            Ok("physics_query", new { kind = "Overlap", origin = new { x = 0, y = 2, z = 0 }, size = 1.2 }, out var overlap);
            Ok("physics_query", new { kind = "Overlap", origin = new { x = 0.8, y = 2, z = 0 } }, out var point);
            Ok("physics_query", new { kind = "Sphere", origin = new { x = 0, y = 3, z = 0 }, direction = down, size = 0.5 }, out var inside);
            Ok("physics_query", new { kind = "Ray", origin = new { x = 0, y = 3, z = 0 }, direction = down }, out var rayInside);
            Ok("physics_query", new { kind = "Ray", origin, direction = down, limit = 1 }, out var page);
            Ok("physics_query", new { kind = "Ray", origin, direction = down, limit = 1, cursor = (string)page["nextCursor"] }, out var rest);

            Assert.That(Names(ray), Is.EqualTo(new[] { "Zone", "Floor" }));
            Assert.That(Names(box), Is.EqualTo(new[] { "Post", "Floor" }));
            Assert.That(Names(sphere), Is.EqualTo(new[] { "Post" }));
            Assert.That(Names(overlap), Is.EquivalentTo(new[] { "Post", "Zone" }));
            Assert.That(Names(point), Is.EqualTo(new[] { "Post" }));
            Assert.That((bool)inside["hits"][0]["atStart"], Is.True);
            Assert.That(inside["hits"][0]["point"], Is.Null);
            Assert.That(Names(rayInside), Is.EqualTo(new[] { "Floor" }));
            Assert.That((string)rayInside["note"], Does.Contain("'Zone'"));
            Assert.That(((int)page["total"], Names(page).Single(), Names(rest).Single()), Is.EqualTo((2, "Zone", "Floor")));
            Assert.That(rest["nextCursor"], Is.Null);
        }

        [Test]
        public void The_2D_queries_see_only_2D_colliders()
        {
            Floor();
            var wall = new GameObject("Wall2D");
            wall.transform.position = new Vector3(4, 0, 5);
            wall.AddComponent<BoxCollider2D>().size = new Vector2(1, 10);

            Ok("physics_query", new { kind = "Ray2D", origin = new { x = 0, y = 0, z = 0 }, direction = new { x = 1, y = 0, z = 0 } }, out var ray);
            Ok("physics_query", new { kind = "Overlap2D", origin = new { x = 4, y = 1, z = 0 } }, out var point);
            Ok("physics_query", new { kind = "Overlap2D", origin = new { x = 3, y = 1, z = 0 }, size = new { x = 1.2, y = 1 } }, out var box);
            Ok("physics_query", new { kind = "Overlap2D", origin = new { x = 0, y = 0, z = 0 }, size = 1 }, out var empty);

            Assert.That((string)ray["hits"].Single()["path"], Is.EqualTo("/Wall2D"));
            Assert.That((float)ray["hits"][0]["distance"], Is.EqualTo(3.5f).Within(0.01f));
            Assert.That((float)ray["hits"][0]["normal"]["x"], Is.EqualTo(-1f).Within(0.01f));
            Assert.That((string)point["hits"].Single()["collider"], Is.EqualTo("BoxCollider2D"));
            Assert.That((float)box["hits"].Single()["distance"], Is.EqualTo(0.5f).Within(0.02f));
            Assert.That(empty["hits"], Is.Empty);
        }

        [Test]
        public void A_wrong_query_is_refused()
        {
            var origin = new { x = 0, y = 0, z = 0 };
            var down = new { x = 0, y = -1, z = 0 };
            Fails("physics_query", new { kind = "Ray", origin }, ErrorCodes.InvalidArguments, "'direction'");
            Fails("physics_query", new { kind = "Ray2D", origin, direction = new { x = 0, y = 0, z = 1 } }, ErrorCodes.InvalidArguments, "X and Y");
            Fails("physics_query", new { kind = "Box", origin, direction = down }, ErrorCodes.InvalidArguments, "'size'");
            Fails("physics_query", new { kind = "Sphere", origin, direction = down, size = new { x = 1, y = 1, z = 1 } }, ErrorCodes.InvalidArguments, "'size'");
            Fails("physics_query", new { kind = "Box", origin, direction = down, size = -1 }, ErrorCodes.InvalidArguments, "above 0");
            Fails("physics_query", new { kind = "Overlap", origin, direction = down }, ErrorCodes.InvalidArguments, "does not move");
            Fails("physics_query", new { kind = "Ray", origin, direction = down, distance = 0 }, ErrorCodes.InvalidArguments, "'distance'");
            Fails("physics_query", new { kind = "Ray", origin, direction = down, layers = new[] { "NoSuchLayer" } }, ErrorCodes.InvalidArguments, "NoSuchLayer");
        }

        // ----- add_collider -----

        [TestCase(PrimitiveType.Cube, 1f, "Box")]
        [TestCase(PrimitiveType.Sphere, 1f, "Sphere")]
        [TestCase(PrimitiveType.Capsule, 1f, "Capsule")]
        [TestCase(PrimitiveType.Cylinder, 1f, "ConvexMesh")]
        [TestCase(PrimitiveType.Plane, 1f, "Mesh")]
        [TestCase(PrimitiveType.Sphere, 3f, "ConvexMesh")]
        public void Auto_takes_the_shape_of_the_mesh(PrimitiveType primitive, float stretch, string shape)
        {
            var go = GameObject.CreatePrimitive(primitive);
            go.name = "Thing";
            Object.DestroyImmediate(go.GetComponent<Collider>());
            go.transform.localScale = new Vector3(2, 2 * stretch, 2);
            var shown = go.GetComponent<Renderer>().bounds;

            var id = Ok("add_collider", new { targets = new[] { "/Thing" } }, out var data);

            Assert.That((string)data["added"].Single()["shape"], Is.EqualTo(shape), (string)data["added"][0]["reason"]);
            Assert.That(data["warnings"], Is.Null);
            var collider = go.GetComponent<Collider>();
            Physics.SyncTransforms();
            Assert.That(Vector3.Distance(collider.bounds.center, shown.center), Is.LessThan(0.02f));
            Assert.That(Vector3.Distance(collider.bounds.size, shown.size), Is.LessThan(0.05f), $"{collider.bounds.size} for {shown.size}");
            Revert(id);
            Assert.That(go.GetComponent<Collider>() == null, Is.True);
        }

        [Test]
        public void A_scaled_figure_gets_a_collider_of_the_size_it_is_shown()
        {
            var go = new GameObject("Figure");
            var bone = new GameObject("Bone").transform;
            bone.SetParent(go.transform, false);
            var mesh = Object.Instantiate(Resources.GetBuiltinResource<Mesh>("Cube.fbx"));
            mesh.boneWeights = Enumerable.Repeat(new BoneWeight { boneIndex0 = 0, weight0 = 1 }, mesh.vertexCount).ToArray();
            mesh.bindposes = new[] { Matrix4x4.identity };
            var skinned = go.AddComponent<SkinnedMeshRenderer>();
            skinned.sharedMesh = mesh;
            skinned.bones = new[] { bone };
            skinned.rootBone = bone;
            go.transform.position = new Vector3(1, 2, 3);
            go.transform.localScale = new Vector3(2, 3, 4);
            // The figure stands otherwise than the mesh was made: one up and twice as high.
            bone.localPosition = Vector3.up;
            bone.localScale = new Vector3(1, 2, 1);
            var baked = new Mesh();
            skinned.BakeMesh(baked, true);
            Assert.That(Vector3.Distance(baked.bounds.size, new Vector3(1, 2, 1)), Is.LessThan(0.01f), "With useScale Unity takes the scale of the object out of the points; without it they keep it.");
            Object.DestroyImmediate(baked);

            Ok("add_collider", new { targets = new[] { "/Figure" } }, out var data);

            Assert.That((string)data["added"].Single()["shape"], Is.EqualTo("Box"), (string)data["added"][0]["reason"]);
            var box = go.GetComponent<BoxCollider>();
            Physics.SyncTransforms();
            Assert.That(Vector3.Distance(box.bounds.size, new Vector3(2, 6, 4)), Is.LessThan(0.01f), box.bounds.size.ToString());
            Assert.That(Vector3.Distance(box.bounds.center, new Vector3(1, 5, 3)), Is.LessThan(0.01f), box.bounds.center.ToString());
            Object.DestroyImmediate(mesh);
        }

        [Test]
        public void A_mesh_with_hollows_is_taken_as_it_is_until_something_moves_it()
        {
            var go = new GameObject("Bowl", typeof(MeshFilter), typeof(MeshRenderer));
            go.GetComponent<MeshFilter>().sharedMesh = Corner();

            Ok("add_collider", new { targets = new[] { "/Bowl" } }, out var still);
            Object.DestroyImmediate(go.GetComponent<Collider>());
            Ok("add_collider", new { targets = new[] { "/Bowl" }, isTrigger = true }, out var trigger);
            Assert.That(go.GetComponent<MeshCollider>().isTrigger && go.GetComponent<MeshCollider>().convex, Is.True);
            Object.DestroyImmediate(go.GetComponent<Collider>());
            go.AddComponent<Rigidbody>();
            Ok("add_collider", new { targets = new[] { "/Bowl" } }, out var moving);
            Fails("add_collider", new { targets = new[] { "/Bowl" }, shape = "Mesh" }, ErrorCodes.InvalidArguments, "convex");

            Assert.That(new[] { still, trigger, moving }.Select(d => (string)d["added"][0]["shape"]), Is.EqualTo(new[] { "Mesh", "ConvexMesh", "ConvexMesh" }));
        }

        [Test]
        public void Auto_takes_the_outline_of_a_sprite()
        {
            SpriteObject("Square", null);
            SpriteObject("Coin", (x, y) => new Vector2(x - 31.5f, y - 31.5f).magnitude < 32);
            var spike = SpriteObject("Spike", (x, y) => x + y < 64);
            spike.GetComponent<SpriteRenderer>().flipX = true;

            SpriteObject("Nut", (x, y) => Mathf.Abs(y - 31.5f) < 27.7f && (Mathf.Abs(x - 31.5f) * 0.866f) + (Mathf.Abs(y - 31.5f) * 0.5f) < 27.7f);

            Ok("add_collider", new { targets = new[] { "/Square", "/Coin", "/Spike", "/Nut" } }, out var data);

            Assert.That(data["added"].Select(a => (string)a["shape"]), Is.EqualTo(new[] { "Box2D", "Circle2D", "Polygon2D", "Polygon2D" }), data.ToString());
            Assert.That(GameObject.Find("Square").GetComponent<BoxCollider2D>().size, Is.EqualTo(new Vector2(8, 8)));
            Assert.That(GameObject.Find("Coin").GetComponent<CircleCollider2D>().radius, Is.EqualTo(4f).Within(0.05f));
            Physics2D.SyncTransforms();
            Assert.That(spike.GetComponent<Collider2D>().OverlapPoint(new Vector2(3, -3)), Is.True, "The corner is on the right: the sprite is drawn mirrored.");
            Assert.That(spike.GetComponent<Collider2D>().OverlapPoint(new Vector2(-3, 3)), Is.False);
        }

        [Test]
        public void An_object_that_shows_nothing_gets_a_box_around_what_is_below_it()
        {
            var house = new GameObject("House");
            house.transform.position = new Vector3(10, 0, 0);
            house.transform.rotation = Quaternion.Euler(0, 90, 0);
            foreach (var x in new[] { -2f, 2f })
            {
                var wall = Cube("Wall", Vector3.zero);
                wall.transform.SetParent(house.transform, false);
                wall.transform.localPosition = new Vector3(x, 1, 0);
            }

            new GameObject("Nothing");

            Ok("add_collider", new { targets = new[] { "/House" } }, out _);
            Fails("add_collider", new { targets = new[] { "/Nothing" } }, ErrorCodes.InvalidArguments, "shows no mesh");
            Fails("add_collider", new { targets = new[] { "/House" }, shape = "Mesh" }, ErrorCodes.InvalidArguments, "no mesh");

            var box = house.GetComponent<BoxCollider>();
            Assert.That(Vector3.Distance(box.center, new Vector3(0, 1, 0)), Is.LessThan(0.001f));
            Assert.That(Vector3.Distance(box.size, new Vector3(5, 1, 1)), Is.LessThan(0.001f));
        }

        [Test]
        public void One_object_never_gets_both_kinds_of_physics()
        {
            Cube("Solid", Vector3.zero);
            var flat = SpriteObject("Flat", null);
            flat.AddComponent<BoxCollider2D>();

            Fails("add_collider", new { targets = new[] { "/Solid" }, shape = "Box2D" }, ErrorCodes.InvalidArguments, "do not see each other");
            Fails("add_collider", new { targets = new[] { "/Flat" }, shape = "Box" }, ErrorCodes.InvalidArguments, "do not see each other");
            Fails("set_rigidbody", new { target = "/Solid", mode2D = true }, ErrorCodes.InvalidArguments, "3D physics");
            Fails("set_rigidbody", new { target = "/Flat", mode2D = false }, ErrorCodes.InvalidArguments, "2D physics");
            Fails("add_collider", new { targets = new[] { "/Flat", "/Solid" }, shape = "Box2D" }, ErrorCodes.InvalidArguments, "Nothing was changed");

            Assert.That(flat.GetComponents<Collider2D>().Length, Is.EqualTo(1), "Not even the first of two targets is changed when the second is refused.");
        }

        [Test]
        public void A_physics_material_is_set_and_one_of_the_other_kind_is_refused()
        {
            AssetDatabase.CreateAsset(new PhysicsMaterial("Ice") { dynamicFriction = 0 }, Folder + "/Ice.physicMaterial");
            AssetDatabase.CreateAsset(new PhysicsMaterial2D("Ice2D"), Folder + "/Ice2D.physicsMaterial2D");
            var cube = Cube("Solid", Vector3.zero);

            Fails("add_collider", new { targets = new[] { "/Solid" }, physicsMaterial = Folder + "/Ice2D.physicsMaterial2D" }, ErrorCodes.InvalidArguments, "3D collider");
            Ok("add_collider", new { targets = new[] { "/Solid" }, physicsMaterial = Folder + "/Ice.physicMaterial" }, out var data);

            var colliders = cube.GetComponents<BoxCollider>();
            Assert.That(colliders.Last().sharedMaterial.name, Is.EqualTo("Ice"));
            Assert.That((string)data["warnings"].Single(), Does.Contain("already had BoxCollider"));
        }

        // ----- set_rigidbody -----

        [Test]
        public void A_body_is_added_then_changed_and_the_undo_takes_both_back()
        {
            var cube = Cube("Crate", Vector3.zero);

            var add = Ok("set_rigidbody", new { target = "/Crate", mass = 5, constraints = new[] { "FreezeRotationX", "FreezePositionY" } }, out var added);
            var change = Ok("set_rigidbody", new { target = "/Crate", isKinematic = true, useGravity = false, constraints = new[] { "None" } }, out var changed);

            var body = cube.GetComponent<Rigidbody>();
            Assert.That(((bool)added["added"], (string)added["component"]), Is.EqualTo((true, "Rigidbody")));
            Assert.That(added["constraints"].Select(c => (string)c), Is.EqualTo(new[] { "FreezePositionY", "FreezeRotationX" }));
            Assert.That(changed["constraints"], Is.Empty);
            Assert.That(added["warnings"], Is.Null);
            Assert.That((bool)changed["added"], Is.False);
            Assert.That((body.mass, body.isKinematic, body.useGravity, body.constraints), Is.EqualTo((5f, true, false, RigidbodyConstraints.None)));
            Revert(change);
            Assert.That((body.isKinematic, body.useGravity, body.constraints), Is.EqualTo((false, true, RigidbodyConstraints.FreezePositionY | RigidbodyConstraints.FreezeRotationX)));
            Revert(add);
            Assert.That(cube.GetComponent<Rigidbody>() == null, Is.True);
        }

        [Test]
        public void A_sprite_gets_a_2D_body_and_what_is_missing_is_told()
        {
            var hero = SpriteObject("Hero", null);
            var hollow = new GameObject("Bowl", typeof(MeshFilter), typeof(MeshCollider));
            hollow.GetComponent<MeshCollider>().sharedMesh = Corner();

            Ok("set_rigidbody", new { target = "/Hero", mass = 2, useGravity = false, constraints = new[] { "FreezeRotation" } }, out var data);
            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true;
            Ok("set_rigidbody", new { target = "/Bowl" }, out var bowl);
            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = false;
            Fails("set_rigidbody", new { target = "/Hero", constraints = new[] { "FreezePositionZ" } }, ErrorCodes.InvalidArguments, "not for 2D");
            Fails("set_rigidbody", new { target = "/Hero", mass = 0 }, ErrorCodes.InvalidArguments, "'mass'");

            var body = hero.GetComponent<Rigidbody2D>();
            Assert.That((body.mass, body.gravityScale, body.constraints), Is.EqualTo((2f, 0f, RigidbodyConstraints2D.FreezeRotation)));
            Assert.That((string)data["component"], Is.EqualTo("Rigidbody2D"));
            Assert.That((string)data["warnings"].Single(), Does.Contain("2D collider"));
            Assert.That((string)bowl["warnings"].Single(), Does.Contain("not convex"));
        }

        [Test]
        public void A_prefab_file_gets_its_collider_and_body()
        {
            var source = GameObject.CreatePrimitive(PrimitiveType.Cube);
            Object.DestroyImmediate(source.GetComponent<Collider>());
            PrefabUtility.SaveAsPrefabAsset(source, Folder + "/Crate.prefab");
            _bridge.Policy.SetLevel(AccessLevel.AssetWrite, true);

            Ok("add_collider", new { targets = new[] { Folder + "/Crate.prefab" } }, out _);
            Ok("set_rigidbody", new { target = Folder + "/Crate.prefab", mass = 3 }, out var data);

            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(Folder + "/Crate.prefab");
            Assert.That(prefab.GetComponent<BoxCollider>().size, Is.EqualTo(Vector3.one));
            Assert.That(prefab.GetComponent<Rigidbody>().mass, Is.EqualTo(3f));
            Assert.That(data["path"], Is.Null);
            Fails("simulate_physics", new { targets = new[] { Folder + "/Crate.prefab" } }, ErrorCodes.InvalidArguments, "is an asset");
        }

        // ----- set_layer_collisions -----

        [Test]
        public void Each_table_of_layers_is_written_works_in_the_simulation_and_comes_back([Values] bool mode2D)
        {
            var file = SettingsFiles[mode2D ? 1 : 0];
            var saved = File.ReadAllText(Full(file));
            int water = LayerMask.NameToLayer("Water"), ui = LayerMask.NameToLayer("UI");
            bool Ignored(bool flat) => flat ? Physics2D.GetIgnoreLayerCollision(water, ui) : Physics.GetIgnoreLayerCollision(water, ui);
            GameObject floor, crate;
            if (mode2D)
            {
                floor = new GameObject("Floor");
                floor.AddComponent<BoxCollider2D>().size = new Vector2(20, 1);
                crate = new GameObject("Crate");
                crate.transform.position = new Vector3(0, 3, 0);
                crate.AddComponent<BoxCollider2D>();
                crate.AddComponent<Rigidbody2D>();
            }
            else
            {
                floor = Floor();
                crate = Body("Crate", new Vector3(0, 3, 0));
            }

            floor.layer = water;
            crate.layer = ui;

            var id = Ok("set_layer_collisions", new { pairs = new[] { new { a = "UI", b = "Water", collide = false } }, mode2D }, out var data);
            Ok("simulate_physics", new { seconds = 3 }, out var through);

            var pair = data["pairs"].Single();
            Assert.That(((string)pair["a"], (string)pair["b"], (bool)pair["collide"], (bool)pair["before"]), Is.EqualTo(("Water", "UI", false, true)));
            Assert.That((string)data["file"], Is.EqualTo(file));
            Assert.That(Ignored(mode2D), Is.True);
            Assert.That(Ignored(!mode2D), Is.False, "The other table is not touched.");
            Assert.That(File.ReadAllText(Full(file)), Is.Not.EqualTo(saved));
            Assert.That((bool)through["bodies"][0]["falling"], Is.True);
            Assert.That(through["contacts"], Is.Empty);

            Revert(id);

            Assert.That(Ignored(mode2D), Is.False);
            Assert.That(File.ReadAllText(Full(file)), Is.EqualTo(saved));
            Ok("simulate_physics", new { seconds = 3 }, out var held);
            Assert.That(held["bodies"][0]["falling"], Is.Null);
        }

        [Test]
        public void A_table_of_layers_that_is_asked_for_wrongly_stays()
        {
            var saved = File.ReadAllText(Full(SettingsFiles[0]));

            Fails("set_layer_collisions", new { pairs = new object[0] }, ErrorCodes.InvalidArguments, "'pairs'");
            Fails("set_layer_collisions", new { pairs = new[] { new { a = "UI", b = "NoSuchLayer", collide = false } } }, ErrorCodes.InvalidArguments, "NoSuchLayer");
            Fails("set_layer_collisions", new { pairs = new[] { new { a = "UI", b = "Water", collide = false }, new { a = "Water", b = "UI", collide = true } } }, ErrorCodes.InvalidArguments, "both");

            Assert.That(File.ReadAllText(Full(SettingsFiles[0])), Is.EqualTo(saved));
        }

        // ----- helpers -----

        private static List<(MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(PhysicsTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private void RequireUntouched(GameObject cube)
        {
            Assert.That(cube.transform.position.y, Is.EqualTo(cube.transform.position.y > 50 ? 100f : 3f));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
            Assert.That(EditorSceneManager.previewSceneCount, Is.EqualTo(_previews));
            Assert.That(typeof(Physics).GetField("ContactEvent", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null), Is.Null);
        }

        private static GameObject Floor()
        {
            var floor = Cube("Floor", new Vector3(0, -0.5f, 0));
            floor.transform.localScale = new Vector3(20, 1, 20);
            return floor;
        }

        private static GameObject Cube(string name, Vector3 position)
        {
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.name = name;
            cube.transform.position = position;
            return cube;
        }

        private static GameObject Body(string name, Vector3 position)
        {
            var cube = Cube(name, position);
            cube.AddComponent<Rigidbody>();
            return cube;
        }

        // 8 units wide. Unity makes the outline from the pixels that are not transparent, as it does for an imported picture.
        private static Sprite SpriteOf(Func<int, int, bool> filled)
        {
            var texture = new Texture2D(64, 64, TextureFormat.RGBA32, false);
            texture.SetPixels32(Enumerable.Range(0, 64 * 64).Select(i => new Color32(255, 255, 255, filled == null || filled(i % 64, i / 64) ? (byte)255 : (byte)0)).ToArray());
            texture.Apply();
            return Sprite.Create(texture, new Rect(0, 0, 64, 64), new Vector2(0.5f, 0.5f), 8, 0, SpriteMeshType.Tight, Vector4.zero, true);
        }

        private static GameObject SpriteObject(string name, Func<int, int, bool> filled)
        {
            var go = new GameObject(name);
            go.AddComponent<SpriteRenderer>().sprite = SpriteOf(filled);
            return go;
        }

        // Two blocks that form an L.
        private static Mesh Corner()
        {
            var cube = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
            var mesh = new Mesh { name = "Corner" };
            mesh.CombineMeshes(new[]
            {
                new CombineInstance { mesh = cube, transform = Matrix4x4.Scale(new Vector3(4, 1, 1)) },
                new CombineInstance { mesh = cube, transform = Matrix4x4.TRS(new Vector3(-1.5f, 2, 0), Quaternion.identity, new Vector3(1, 3, 1)) }
            });
            return mesh;
        }

        private static void SaveScene(string name)
        {
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/" + name + ".unity");
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
        }

        private static string ProjectRoot()
        {
            return Path.GetDirectoryName(Application.dataPath);
        }

        private static string Full(string file)
        {
            return Path.Combine(ProjectRoot(), file);
        }

        private static Vector3 Vector(JToken value)
        {
            return new Vector3((float)value["x"], (float)value["y"], (float)value["z"]);
        }

        private string IdOf(GameObject go)
        {
            Ok("physics_query", new { kind = "Overlap", origin = new { go.transform.position.x, go.transform.position.y, go.transform.position.z } }, out var data);
            return (string)data["hits"].Single()["object"]["id"];
        }

        private ResultMessage Call(string tool, object args)
        {
            var id = "r" + ++_number;
            _bridge.Enqueue(id, tool, args as JObject ?? JObject.FromObject(args));
            _bridge.Update(2);
            return _bridge.Results.Single(r => r.RequestId == id);
        }

        private string Ok(string tool, object args, out JToken data)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            data = result.Data;
            return result.RequestId;
        }

        private void Fails(string tool, object args, string code, string text)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.False, $"{tool} {JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            Assert.That(result.Error.Message, Does.Contain(text));
        }

        // As undo_operation does it.
        private void Revert(string requestId)
        {
            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(requestId, false, false);
            AssetDatabase.Refresh();
            Assert.That(report.Problems, Is.Null);
        }
    }
}
