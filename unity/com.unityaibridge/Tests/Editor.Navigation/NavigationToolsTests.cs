using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Unity.AI.Navigation;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools.Navigation;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.AI;

namespace UnityAiBridge.Tools.Navigation.Tests
{
    /// <summary>A floor of 20 x 20 m in a saved scene; calls go through the real dispatcher.</summary>
    public sealed class NavigationToolsTests
    {
        private const string Folder = "Assets/AiBridgeNavTests";
        private const string Scene = Folder + "/Level.unity";
        private const string Data = Folder + "/Level/NavMesh-NavMesh Surface.asset";
        private const string PrefsKey = "UnityAiBridge.tests.navigation";

        private DispatcherHarness _bridge;
        private int _number;
        private ResultMessage _result;

        private string LastRequestId => "r" + _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeNavTests");
            Box("Floor", new Vector3(0, -0.5f, 0), new Vector3(20, 1, 20));
            EditorSceneManager.SaveScene(EditorSceneManager.GetActiveScene(), Scene);
            Undo.ClearAll();
            var tools = TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(NavigationTools) || m.DeclaringType == typeof(NavMeshBakeTools))
                .Select(m => (m, m.GetCustomAttribute<BridgeToolAttribute>())).ToList();
            _bridge = new DispatcherHarness(PrefsKey, tools, Path.GetDirectoryName(Application.dataPath), true);
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
            Assert.That(NavMesh.CalculateTriangulation().indices, Is.Empty, "A NavMesh is left in use.");
        }

        [Test]
        public void Bake_and_straight_path()
        {
            var baked = Ok("bake_navmesh", new { });

            Assert.That((string)baked["data"], Is.EqualTo(Data));
            Assert.That((bool)baked["createdSurface"], Is.True);
            Assert.That((bool)baked["createdData"], Is.True);
            Assert.That((float)baked["area"], Is.InRange(300f, 400f));
            var surface = Object.FindFirstObjectByType<NavMeshSurface>();
            Assert.That(AssetDatabase.GetAssetPath(surface.navMeshData), Is.EqualTo(Data));
            Assert.That(EditorSceneManager.GetActiveScene().isDirty, Is.True);

            var path = Ok("find_nav_path", new { from = V(-8, 1, 0), to = V(8, 0, 0) });

            Assert.That((string)path["status"], Is.EqualTo("complete"), path.ToString());
            Assert.That((float)path["length"], Is.EqualTo(16f).Within(0.3f));
            Assert.That(path["corners"].Count(), Is.EqualTo(2));
        }

        [Test]
        public void Wall_is_walked_around_and_a_closed_wall_gives_a_partial_path_into_the_same_asset()
        {
            var wall = Box("Wall", new Vector3(0, 1.5f, -3), new Vector3(1, 3, 14));
            Ok("bake_navmesh", new { });
            var guid = AssetDatabase.AssetPathToGUID(Data);

            var around = Ok("find_nav_path", new { from = V(-8, 0, -3), to = V(8, 0, -3) });

            Assert.That((string)around["status"], Is.EqualTo("complete"), around.ToString());
            Assert.That((float)around["length"], Is.GreaterThan(20f));
            Assert.That(around["corners"].Count(), Is.GreaterThan(2));

            wall.transform.position = new Vector3(0, 1.5f, 0);
            wall.transform.localScale = new Vector3(1, 3, 22);
            var again = Ok("bake_navmesh", new { });

            Assert.That((bool)again["createdData"], Is.False);
            Assert.That((bool)again["createdSurface"], Is.False);
            Assert.That((string)again["data"], Is.EqualTo(Data));
            Assert.That(AssetDatabase.AssetPathToGUID(Data), Is.EqualTo(guid));
            var cut = Ok("find_nav_path", new { from = "/Floor", to = V(8, 0, 0) });
            Assert.That((string)cut["status"], Is.Not.EqualTo("complete"), cut.ToString());
            var partial = Ok("find_nav_path", new { from = V(-8, 0, 0), to = V(8, 0, 0) });
            Assert.That((string)partial["status"], Is.EqualTo("partial"), partial.ToString());
            Assert.That((float)partial["corners"].Last["x"], Is.LessThan(0f));
        }

        [Test]
        public void Places_off_the_NavMesh_are_told_apart()
        {
            var none = Ok("find_nav_path", new { from = V(0, 0, 0), to = V(5, 0, 0) });
            Assert.That((string)none["status"], Is.EqualTo("startOffMesh"));
            Assert.That((string)none["note"], Does.Contain("bake_navmesh"));

            Ok("bake_navmesh", new { });

            Assert.That((string)Ok("find_nav_path", new { from = V(0, 0, 0), to = V(30, 0, 0) })["status"], Is.EqualTo("endOffMesh"));
            Assert.That((string)Ok("find_nav_path", new { from = V(0, 4, 0), to = V(5, 0, 0) })["status"], Is.EqualTo("startOffMesh"));
            var near = Ok("find_nav_path", new { from = V(10.3f, 0, 0), to = V(5, 0, 0) });
            Assert.That((string)near["status"], Is.EqualTo("complete"), near.ToString());
            Assert.That((float)near["startDistance"], Is.GreaterThan(0.3f));
        }

        [Test]
        public void Undo_of_a_second_bake_puts_the_asset_and_the_NavMesh_back()
        {
            Ok("bake_navmesh", new { });
            var before = File.ReadAllBytes(Data);
            Box("Wall", new Vector3(0, 1.5f, 0), new Vector3(1, 3, 22));
            Ok("bake_navmesh", new { });
            Assert.That(File.ReadAllBytes(Data), Is.Not.EqualTo(before));

            Revert(LastRequestId);

            Assert.That(File.ReadAllBytes(Data), Is.EqualTo(before));
            var path = Ok("find_nav_path", new { from = V(-8, 0, 0), to = V(8, 0, 0) });
            Assert.That((string)path["status"], Is.EqualTo("complete"), path.ToString());
        }

        [Test]
        public void Undo_of_the_first_bake_removes_the_surface_the_asset_and_the_folder()
        {
            Ok("bake_navmesh", new { });

            Revert(LastRequestId);

            Assert.That(Object.FindFirstObjectByType<NavMeshSurface>(), Is.Null);
            Assert.That(File.Exists(Data), Is.False);
            Assert.That(AssetDatabase.IsValidFolder(Folder + "/Level"), Is.False);
            Assert.That(NavMesh.CalculateTriangulation().indices, Is.Empty);
        }

        [Test]
        public void Undo_of_the_user_takes_the_NavMesh_out_of_use()
        {
            var go = new GameObject("Walk");
            go.AddComponent<NavMeshSurface>();
            Ok("bake_navmesh", new { surface = "/Walk" });
            Assert.That(NavMesh.CalculateTriangulation().indices, Is.Not.Empty);

            Undo.PerformUndo();

            Assert.That(go.GetComponent<NavMeshSurface>().navMeshData, Is.Null);
            Assert.That(NavMesh.CalculateTriangulation().indices, Is.Empty);
        }

        [Test]
        public void An_undo_of_something_else_leaves_the_NavMesh_in_use_as_it_is()
        {
            Ok("bake_navmesh", new { });
            var surface = Object.FindFirstObjectByType<NavMeshSurface>();
            var before = InstanceOf(surface);
            var floor = GameObject.Find("Floor");
            Undo.IncrementCurrentGroup();
            Undo.RecordObject(floor, "Rename");
            floor.name = "Ground";
            Undo.FlushUndoRecordObjects();

            Undo.PerformUndo();

            Assert.That(floor.name, Is.EqualTo("Floor"));
            Assert.That(InstanceOf(surface), Is.EqualTo(before), "The data of the surface was not taken out and put in again.");
            Assert.That(NavMesh.CalculateTriangulation().indices, Is.Not.Empty);
        }

        [Test]
        public void Data_that_another_surface_uses_is_left_alone()
        {
            Ok("bake_navmesh", new { });
            var first = Object.FindFirstObjectByType<NavMeshSurface>();
            var second = new GameObject("Second").AddComponent<NavMeshSurface>();
            second.navMeshData = first.navMeshData;
            second.enabled = false;
            second.enabled = true;
            var before = File.ReadAllBytes(Data);

            var baked = Ok("bake_navmesh", new { surface = "/Second" });

            Assert.That((string)baked["data"], Is.EqualTo(Folder + "/Level/NavMesh-Second.asset"));
            Assert.That(File.ReadAllBytes(Data), Is.EqualTo(before));
            Fails("bake_navmesh", new { }, ToolErrorCodes.AmbiguousObject, "/Second");
        }

        [Test]
        public void Collect_and_refusals()
        {
            var holder = new GameObject("Holder");
            var baked = Ok("bake_navmesh", new { surface = "/Holder", collect = "children", agentType = "Humanoid" });
            Assert.That((int)baked["triangles"], Is.Zero);
            Assert.That((string)baked["collect"], Is.EqualTo("children"));
            Assert.That((string)baked["note"], Does.Contain("Nothing can be walked on"));

            Fails("bake_navmesh", new { agentType = "Giant" }, ToolErrorCodes.InvalidArguments, "no agent type");
            Fails("find_nav_path", new { from = 5, to = V(0, 0, 0) }, ToolErrorCodes.InvalidArguments, "'from'");

            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Fails("bake_navmesh", new { }, ToolErrorCodes.WrongEditorState, "never been saved");
            Assert.That(Object.FindFirstObjectByType<NavMeshSurface>(), Is.Null);
        }

        [Test]
        public void Agent_is_added_changed_and_taken_away_by_undo()
        {
            var go = new GameObject("Hero");
            var added = Ok("set_nav_agent", new { target = "/Hero", values = new { speed = 6, stoppingDistance = 0.5, agentType = "Humanoid" } });

            var agent = go.GetComponent<NavMeshAgent>();
            Assert.That(agent.speed, Is.EqualTo(6));
            Assert.That(agent.stoppingDistance, Is.EqualTo(0.5f));
            Assert.That((bool)added["added"], Is.True);
            Assert.That((bool)added["onNavMesh"], Is.False);
            var first = LastRequestId;

            Ok("bake_navmesh", new { });
            var changed = Ok("set_nav_agent", new { target = "/Hero", values = new { radius = 0.3 } });

            Assert.That((bool)changed["added"], Is.False);
            Assert.That((bool)changed["onNavMesh"], Is.True);
            Assert.That(agent.speed, Is.EqualTo(6), "What is not given stays.");
            Assert.That(agent.radius, Is.EqualTo(0.3f));
            Fails("set_nav_agent", new { target = "/Hero", values = new { speed = -1 } }, ToolErrorCodes.InvalidArguments, "speed");
            Assert.That(agent.speed, Is.EqualTo(6));

            var other = new GameObject("Other");
            Ok("set_nav_agent", new { target = "/Other" });
            Revert(LastRequestId);
            Assert.That(other.GetComponent<NavMeshAgent>(), Is.Null);
            Assert.That(first, Is.Not.Null);
        }

        private static GameObject Box(string name, Vector3 position, Vector3 scale)
        {
            var box = GameObject.CreatePrimitive(PrimitiveType.Cube);
            box.name = name;
            box.transform.position = position;
            box.transform.localScale = scale;
            return box;
        }

        private static object V(float x, float y, float z)
        {
            return new { x, y, z };
        }

        private ResultMessage Call(string tool, object args)
        {
            // The record of the command before this one waits for the events of Unity.
            _bridge.Update(4);
            _bridge.Enqueue("r" + ++_number, tool, JObject.FromObject(args));
            _bridge.Update();
            return _result = _bridge.Results.Single(r => r.RequestId == LastRequestId);
        }

        private JToken Ok(string tool, object args)
        {
            Call(tool, args);
            Assert.That(_result.Ok, Is.True, _result.Error?.Message + " " + _result.Error?.Hint);
            return _result.Data;
        }

        private void Fails(string tool, object args, string code, string text)
        {
            Call(tool, args);
            Assert.That(_result.Ok, Is.False, "It should fail.");
            Assert.That(_result.Error.Message, Does.Contain(text));
            Assert.That(_result.Error.Code, Is.EqualTo(code), _result.Error.Message);
        }

        // A new one each time the surface puts its data into use.
        private static object InstanceOf(NavMeshSurface surface)
        {
            return typeof(NavMeshSurface).GetProperty("navMeshDataInstance", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(surface);
        }

        private void Revert(string requestId)
        {
            _bridge.Update(4);
            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(requestId, false, false);
            AssetDatabase.Refresh();
            Assert.That(report.Problems, Is.Null);
        }
    }
}
