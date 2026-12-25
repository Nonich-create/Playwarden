using System;
using System.Collections.Generic;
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
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>place_along_path through the real dispatcher, and the curve below it as a pure function.</summary>
    public class PathToolsTests
    {
        private const string Folder = "Assets/AiBridgePathTests";
        private const string PrefsKey = "UnityAiBridge.tests.path";
        private const string Post = Folder + "/Post.prefab";

        private DispatcherHarness _bridge;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgePathTests");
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

        // ----- the curve -----

        [Test]
        public void A_smooth_closed_curve_through_a_circle_is_as_long_as_the_circle_and_goes_through_the_points()
        {
            var points = Enumerable.Range(0, 16).Select(i => Circle(10, i * Mathf.PI * 2 / 16)).ToList();

            var curve = PathCurve.Build(points, true, true);
            var broken = PathCurve.Build(points, true, false);

            Assert.That(curve.Length, Is.EqualTo(2 * Mathf.PI * 10).Within(0.01 * 2 * Mathf.PI * 10));
            Assert.That(broken.Length, Is.LessThan(curve.Length), "Straight parts cut the corners.");
            var all = curve.Frames(Enumerable.Range(0, 2000).Select(i => curve.Length * i / 2000f)).Select(f => f.Position).ToList();
            foreach (var point in points)
            {
                Assert.That(all.Min(p => Vector3.Distance(p, point)), Is.LessThan(0.05f), "The curve goes through every point.");
            }
        }

        [Test]
        public void Repeated_points_are_merged_and_a_closed_path_drops_a_last_point_equal_to_the_first()
        {
            var clean = PathCurve.Clean(new[] { Vector3.zero, new Vector3(0, 0, 0.0005f), new Vector3(5, 0, 0), new Vector3(5, 0, 5), new Vector3(0, 0, 0.0001f) }, true);

            Assert.That(clean, Is.EqualTo(new[] { Vector3.zero, new Vector3(5, 0, 0), new Vector3(5, 0, 5) }));
            Assert.That(PathCurve.Clean(new[] { Vector3.zero, Vector3.right, Vector3.zero }, false), Has.Count.EqualTo(3), "An open path may come back.");
        }

        [Test]
        public void At_a_corner_of_a_broken_line_the_direction_is_that_of_the_part_that_begins_there()
        {
            var curve = PathCurve.Build(new[] { Vector3.zero, new Vector3(4, 0, 0), new Vector3(4, 0, 4) }, false, false);

            Assert.That(curve.At(4).Tangent, Is.EqualTo(Vector3.forward));
            Assert.That(curve.At(3.99f).Tangent, Is.EqualTo(Vector3.right));
            Assert.That(curve.At(8).Tangent, Is.EqualTo(Vector3.forward), "The end takes the last part.");
        }

        // ----- place_along_path -----

        [Test]
        public void A_straight_line_gets_an_object_every_spacing_up_to_its_end_turned_along_it()
        {
            Ok(new { points = new[] { V(0, 0, 0), V(10, 0, 0) }, spacing = 2, primitive = "Cube" }, out var data);

            var holder = GameObject.Find("/Piece Path");
            var pieces = Pieces(holder);
            Assert.That((int)data["count"], Is.EqualTo(6));
            Assert.That((float)data["length"], Is.EqualTo(10).Within(1e-4));
            Assert.That((string)data["parent"]["id"], Is.Not.Empty);
            Assert.That((string)data["parent"]["name"], Is.EqualTo("Piece Path"));
            Assert.That(pieces.Select(p => p.name), Is.EqualTo(Enumerable.Range(1, 6).Select(i => "Piece " + i)));
            Assert.That(pieces.Select(p => p.position.x), Is.EqualTo(new[] { 0f, 2, 4, 6, 8, 10 }).Within(1e-4));
            Assert.That(pieces.All(p => Vector3.Distance(p.forward, Vector3.right) < 1e-4 && Vector3.Distance(p.up, Vector3.up) < 1e-4), Is.True);
            Assert.That((string)data["created"][5]["path"], Is.EqualTo("/Piece Path/Piece 6"));
            Assert.That((float)data["created"][5]["position"]["x"], Is.EqualTo(10).Within(1e-4));
            Assert.That(pieces[0].GetComponent<BoxCollider>(), Is.Not.Null);
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.True);
        }

        [Test]
        public void A_closed_oval_gets_round_length_by_spacing_objects_spread_evenly_without_a_double_at_the_seam([Values(false, true)] bool repeatFirst)
        {
            var points = Enumerable.Range(0, 8).Select(i => Oval(i * Mathf.PI * 2 / 8)).ToList();
            if (repeatFirst)
            {
                points.Add(points[0]);
            }

            Ok(new { points = points.Select(p => V(p.x, p.y, p.z)).ToArray(), closed = true, smooth = true, spacing = 2, primitive = "Cylinder", size = V(0.3f, 0.5f, 0.3f) }, out var data);

            var pieces = Pieces(GameObject.Find("/Piece Path"));
            var length = (float)data["length"];
            Assert.That(pieces, Has.Count.EqualTo(Mathf.RoundToInt(length / 2)));
            Assert.That((int)data["count"], Is.EqualTo(pieces.Count));
            Assert.That((float)data["spacing"], Is.EqualTo(length / pieces.Count).Within(1e-4));
            var gaps = Enumerable.Range(0, pieces.Count).Select(i => Vector3.Distance(pieces[i].position, pieces[(i + 1) % pieces.Count].position)).ToList();
            Assert.That(gaps.Min(), Is.GreaterThan(0.9 * length / pieces.Count), "No two objects at the seam.");
            Assert.That(gaps.Max(), Is.LessThan(1.01 * length / pieces.Count));
            Assert.That(pieces.All(p => p.localScale == new Vector3(0.3f, 0.5f, 0.3f)), Is.True);
        }

        [Test]
        public void Side_moves_to_the_right_of_the_path_and_up_along_the_world_Y()
        {
            Ok(new { points = new[] { V(0, 0, 0), V(0, 0, 4) }, spacing = 4, primitive = "Sphere", side = 2, up = 1 }, out _);
            Ok(new { points = new[] { V(0, 3, 0), V(4, 3, 0) }, spacing = 4, primitive = "Sphere", side = 2, up = 1, name = "East" }, out _);

            Assert.That(Pieces(GameObject.Find("/Piece Path")).Select(p => p.position), Is.EqualTo(new[] { new Vector3(2, 1, 0), new Vector3(2, 1, 4) }).Using(Near));
            Assert.That(Pieces(GameObject.Find("/East Path")).Select(p => p.position), Is.EqualTo(new[] { new Vector3(0, 4, -2), new Vector3(4, 4, -2) }).Using(Near));
        }

        [Test]
        public void A_vertical_part_keeps_the_right_of_the_part_before_and_points_its_Z_axis_up()
        {
            // The second point twice, and a third less than 1 mm from it.
            Ok(new { points = new[] { V(0, 0, 0), V(0, 0, 5), V(0, 0, 5), V(0, 0, 5.0005f), V(0, 5, 5), V(0, 5, 10) }, spacing = 1, primitive = "Cube", side = 1 }, out _);

            var pieces = Pieces(GameObject.Find("/Piece Path"));
            Assert.That(pieces, Has.Count.EqualTo(16));
            var climbing = pieces[7];
            Assert.That(climbing.position, Is.EqualTo(new Vector3(1, 2, 5)).Using(Near));
            Assert.That(climbing.forward, Is.EqualTo(Vector3.up).Using(Near));
            Assert.That(climbing.up, Is.EqualTo(Vector3.back).Using(Near), "It lies on the wall that it climbs.");
            Assert.That(pieces.All(p => p.position.x > 0.999f && p.position.x < 1.001f), Is.True, "Right stays +X all the way.");
            Assert.That(pieces[15].position, Is.EqualTo(new Vector3(1, 5, 10)).Using(Near));
        }

        [Test]
        public void A_prefab_is_placed_as_connected_instances_below_the_given_parent()
        {
            var post = new GameObject("Post", typeof(BoxCollider));
            PrefabUtility.SaveAsPrefabAsset(post, Post);
            Object.DestroyImmediate(post);
            var track = new GameObject("Track");
            track.transform.position = new Vector3(100, 0, 0);

            Ok(new { points = new[] { V(0, 0, 0), V(0, 0, 6) }, spacing = 3, prefab = Post, parent = "/Track", name = "Post" }, out var data);

            var pieces = Pieces(track);
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(Post);
            Assert.That(pieces.Select(p => p.name), Is.EqualTo(new[] { "Post 1", "Post 2", "Post 3" }));
            Assert.That(pieces.All(p => PrefabUtility.IsOutermostPrefabInstanceRoot(p.gameObject) && PrefabUtility.GetCorrespondingObjectFromSource(p.gameObject) == asset), Is.True);
            Assert.That(pieces.Select(p => p.position), Is.EqualTo(new[] { Vector3.zero, new Vector3(0, 0, 3), new Vector3(0, 0, 6) }).Using(Near), "Points are in world space.");
            Assert.That((string)data["parent"]["name"], Is.EqualTo("Track"));
            Assert.That(GameObject.Find("/Post Path"), Is.Null, "No holder is made when there is a parent.");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Align_turns_the_rotation_of_the_prefab_along_the_path_or_keeps_it(bool align)
        {
            var post = new GameObject("Post");
            post.transform.rotation = Quaternion.Euler(90, 0, 0);
            PrefabUtility.SaveAsPrefabAsset(post, Post);
            Object.DestroyImmediate(post);

            Ok(new { points = new[] { V(0, 0, 0), V(4, 0, 0) }, spacing = 4, prefab = Post, align }, out _);

            var expected = align ? Quaternion.Euler(0, 90, 0) * Quaternion.Euler(90, 0, 0) : Quaternion.Euler(90, 0, 0);
            foreach (var piece in Pieces(GameObject.Find("/Piece Path")))
            {
                Assert.That(Quaternion.Angle(piece.rotation, expected), Is.LessThan(0.1f));
            }
        }

        [Test]
        public void Names_and_places_of_prefab_instances_survive_a_save_of_the_scene()
        {
            var post = new GameObject("Post");
            PrefabUtility.SaveAsPrefabAsset(post, Post);
            Object.DestroyImmediate(post);
            const string scene = Folder + "/Track.unity";
            Ok(new { points = new[] { V(0, 0, 0), V(0, 0, 6) }, spacing = 3, prefab = Post, name = "Post", side = 1 }, out _);

            Assert.That(EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), scene), Is.True);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            EditorSceneManager.OpenScene(scene);

            var pieces = Pieces(GameObject.Find("/Post Path"));
            Assert.That(pieces.Select(p => p.name), Is.EqualTo(new[] { "Post 1", "Post 2", "Post 3" }));
            Assert.That(pieces.Select(p => p.position), Is.EqualTo(new[] { new Vector3(1, 0, 0), new Vector3(1, 0, 3), new Vector3(1, 0, 6) }).Using(Near));
        }

        [Test]
        public void One_undo_of_instances_below_an_existing_parent_keeps_the_parent_and_what_it_had()
        {
            var post = new GameObject("Post");
            PrefabUtility.SaveAsPrefabAsset(post, Post);
            Object.DestroyImmediate(post);
            var track = new GameObject("Track");
            new GameObject("Old").transform.SetParent(track.transform);

            var id = Ok(new { points = new[] { V(0, 0, 0), V(0, 0, 6) }, spacing = 3, prefab = Post, parent = "/Track" }, out _);
            Assert.That(track.transform.childCount, Is.EqualTo(4));
            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(id, false, false);

            Assert.That(report.Problems, Is.Null);
            Assert.That(GameObject.Find("/Track").transform.Cast<Transform>().Select(t => t.name), Is.EqualTo(new[] { "Old" }));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Objects_below_a_parent_in_a_prefab_file_are_saved_into_it_and_undone(bool instances)
        {
            var post = new GameObject("Post");
            PrefabUtility.SaveAsPrefabAsset(post, Post);
            Object.DestroyImmediate(post);
            const string prefab = Folder + "/Track.prefab";
            var root = new GameObject("Track");
            PrefabUtility.SaveAsPrefabAsset(root, prefab);
            Object.DestroyImmediate(root);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var points = new[] { V(0, 0, 0), V(0, 0, 6) };
            object args = instances
                ? new { points, spacing = 3, prefab = Post, parent = prefab + "#/Track" }
                : (object)new { points, spacing = 3, primitive = "Cube", parent = prefab + "#/Track" };

            var id = Ok(args, out _);

            var saved = AssetDatabase.LoadAssetAtPath<GameObject>(prefab).transform;
            Assert.That(saved.childCount, Is.EqualTo(3));
            Assert.That(saved.Cast<Transform>().Select(t => t.localPosition.z), Is.EqualTo(new[] { 0f, 3, 6 }).Within(1e-4));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(0));

            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(id, false, false);
            AssetDatabase.Refresh();

            Assert.That(report.Problems, Is.Null);
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(prefab).transform.childCount, Is.EqualTo(0));
        }

        [Test]
        public void A_prefab_cannot_be_placed_into_itself()
        {
            var post = new GameObject("Post");
            PrefabUtility.SaveAsPrefabAsset(post, Post);
            Object.DestroyImmediate(post);
            var before = File.ReadAllText(Post);

            var result = Call(new { points = new[] { V(0, 0, 0), V(0, 0, 6) }, spacing = 3, prefab = Post, parent = Post + "#/Post" });

            Assert.That(result.Ok, Is.False);
            Assert.That(File.ReadAllText(Post), Is.EqualTo(before));
        }

        [Test]
        public void A_smooth_open_path_starts_and_ends_at_its_end_points_and_bulges_between_them()
        {
            Ok(new { points = new[] { V(0, 0, 0), V(5, 0, 5), V(10, 0, 0) }, smooth = true, spacing = 0.1, primitive = "Cube" }, out var data);

            var pieces = Pieces(GameObject.Find("/Piece Path"));
            var length = (float)data["length"];
            Assert.That(length, Is.GreaterThan(2 * Mathf.Sqrt(50)).And.LessThan(20));
            Assert.That(pieces[0].position, Is.EqualTo(Vector3.zero).Using(Near));
            Assert.That(Vector3.Distance(pieces[pieces.Count - 1].position, new Vector3(10, 0, 0)), Is.LessThanOrEqualTo(0.11f));
            Assert.That(pieces.Min(p => Vector3.Distance(p.position, new Vector3(5, 0, 5))), Is.LessThan(0.11f), "Through the middle point.");
        }

        [Test]
        public void The_end_counts_despite_rounding_and_the_limit_may_be_reached()
        {
            // 1 / 0.1f is a little less than 10: without the allowance the object at the end would be lost.
            Ok(new { points = new[] { V(0, 0, 0), V(1, 0, 0) }, spacing = 0.1, primitive = "Cube", limit = 11 }, out var data);
            Ok(new { points = new[] { V(0, 0, 0), V(1, 0, 0), V(1, 0, 1) }, closed = true, spacing = 100, primitive = "Cube", name = "One" }, out var one);

            Assert.That((int)data["count"], Is.EqualTo(11));
            Assert.That((int)one["count"], Is.EqualTo(1));
        }

        [Test]
        public void A_path_that_begins_or_is_all_vertical_has_a_side()
        {
            Ok(new { points = new[] { V(0, 0, 0), V(0, 4, 0) }, spacing = 4, primitive = "Cube", side = 1, name = "Up" }, out _);
            Ok(new { points = new[] { V(0, 0, 0), V(0, 4, 0), V(0, 4, 4) }, spacing = 4, primitive = "Cube", side = 1, name = "Then" }, out _);

            Assert.That(Pieces(GameObject.Find("/Up Path")).Select(p => p.position), Is.EqualTo(new[] { new Vector3(1, 0, 0), new Vector3(1, 4, 0) }).Using(Near));
            Assert.That(Pieces(GameObject.Find("/Then Path")).Select(p => p.position), Is.EqualTo(new[] { new Vector3(1, 0, 0), new Vector3(1, 4, 0), new Vector3(1, 4, 4) }).Using(Near));
        }

        [Test]
        public void A_call_that_is_wrong_is_refused_before_anything_is_made()
        {
            var post = new GameObject("Post");
            PrefabUtility.SaveAsPrefabAsset(post, Post);
            Object.DestroyImmediate(post);
            var line = new[] { V(0, 0, 0), V(100, 0, 0) };

            Fails(new { points = line, spacing = 1, primitive = "Cube", limit = 50 }, "needs 101 objects");
            Fails(new { points = line, spacing = 0.125, primitive = "Cube" }, "needs 801 objects with a spacing of 0.125 m, more than 'limit' 500");
            Fails(new { points = line, spacing = 2, primitive = "Cube", prefab = Post }, "exactly one");
            Fails(new { points = line, spacing = 2 }, "exactly one");
            Fails(new { points = line, spacing = 2, prefab = Post, size = V(1, 1, 1) }, "'size'");
            Fails(new { points = line, spacing = 0.05, primitive = "Cube" }, "'spacing'");
            Fails(new { points = line, spacing = 2, primitive = "Cube", limit = 5000 }, "'limit'");
            Fails(new { points = new[] { V(0, 0, 0), V(0, 0, 0.0001f) }, spacing = 1, primitive = "Cube" }, "at least 2 different points");
            Fails(new { points = new[] { V(0, 0, 0), V(1, 0, 0), V(0, 0, 0) }, closed = true, spacing = 1, primitive = "Cube" }, "at least 3 different points");
            Fails(new { points = line, spacing = 2, prefab = Folder + "/Missing.prefab" }, "Missing.prefab", null);
            Fails(new { points = line, spacing = 2, primitive = "Cube", parent = "/Nobody" }, "Nobody", ErrorCodes.ObjectNotFound);
            Fails(new { points = new[] { V(0, 0, 0), V(2e6f, 0, 0) }, spacing = 1000, primitive = "Cube" }, "'points[1]' is not a position within 1000000 m");
            Fails(new { points = line, spacing = 2, primitive = "Cube", side = 2e6f }, "'side' and 'up' must be within 1000000 m");
            Fails(new { points = line, spacing = 2, primitive = "Cube", size = V(1, 0, 1) }, "each of its parts must be more than 0");

            Fails(new { points = Enumerable.Range(0, 1001).Select(i => V(0, 0, i)).ToArray(), spacing = 2, primitive = "Cube" }, "1001 points");
            Fails(new { points = line, spacing = 2, primitive = "Cube", name = " " }, "cannot be the name");
            Fails(new { points = line, spacing = 2, primitive = "Cube", name = "a/b" }, "cannot be the name");
            Fails(new { points = line, spacing = 2, primitive = "Cube", limit = 0 }, "'limit'");
            Fails(new { points = line, spacing = 1001, primitive = "Cube" }, "'spacing'");
            Fails(new { points = line, spacing = 2, primitive = "Cube", up = -2e6f }, "'side' and 'up'");

            Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(0));
        }

        [Test]
        public void One_undo_removes_every_placed_object_and_the_holder()
        {
            var id = Ok(new { points = new[] { V(0, 0, 0), V(20, 0, 0), V(20, 0, 20) }, spacing = 1, primitive = "Cube" }, out var data);
            Assert.That((int)data["count"], Is.EqualTo(41));
            Assert.That(data["created"].Count(), Is.EqualTo(41));

            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(id, false, false);

            Assert.That(report.Problems, Is.Null);
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(0));
        }

        [Test]
        public void Only_the_first_50_objects_are_listed()
        {
            Ok(new { points = new[] { V(0, 0, 0), V(99, 0, 0) }, spacing = 1, primitive = "Quad" }, out var data);

            Assert.That((int)data["count"], Is.EqualTo(100));
            Assert.That(data["created"].Count(), Is.EqualTo(50));
            Assert.That(GameObject.Find("/Piece Path").transform.childCount, Is.EqualTo(100));
        }

        [Test]
        public void A_dry_run_tells_how_many_and_leaves_nothing()
        {
            _bridge.Enqueue("dry", "place_along_path", JObject.FromObject(new { points = new[] { V(0, 0, 0), V(10, 0, 0) }, spacing = 2, primitive = "Cube" }), dryRun: true);
            _bridge.Update(3);

            var result = _bridge.Results.Single();
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            Assert.That(result.DryRun, Is.True);
            Assert.That((int)result.Data["count"], Is.EqualTo(6));
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(0));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
        }

        [Test]
        public void The_tool_works_in_Edit_Mode_and_can_be_tried()
        {
            var tool = Candidates().Single(c => c.Item2.Name == "place_along_path").Item2;

            Assert.That((tool.Modes, tool.Access, tool.SupportsDryRun), Is.EqualTo((ToolModes.Edit, AccessLevel.SceneWrite, true)));
        }

        // ----- helpers -----

        private static readonly IEqualityComparer<Vector3> Near = new NearVectors();

        private static List<(MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(PathTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private static object V(float x, float y, float z)
        {
            return new { x, y, z };
        }

        private static Vector3 Circle(float radius, float angle)
        {
            return new Vector3(Mathf.Cos(angle) * radius, 0, Mathf.Sin(angle) * radius);
        }

        private static Vector3 Oval(float angle)
        {
            return new Vector3(Mathf.Cos(angle) * 20, 0, Mathf.Sin(angle) * 10);
        }

        private static List<Transform> Pieces(GameObject holder)
        {
            Assert.That(holder, Is.Not.Null);
            return holder.transform.Cast<Transform>().ToList();
        }

        private ResultMessage Call(object args)
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue("r" + ++_number, "place_along_path", JObject.FromObject(args));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            return _bridge.Results.Last();
        }

        private string Ok(object args, out JToken data)
        {
            var result = Call(args);
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            data = result.Data;
            return result.RequestId;
        }

        private void Fails(object args, string text, string code = ErrorCodes.InvalidArguments)
        {
            var result = Call(args);
            Assert.That(result.Ok, Is.False, $"{JObject.FromObject(args)} should fail.");
            if (code != null)
            {
                Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            }

            Assert.That(result.Error.Message, Does.Contain(text));
        }

        private sealed class NearVectors : IEqualityComparer<Vector3>
        {
            public bool Equals(Vector3 a, Vector3 b) => Vector3.Distance(a, b) < 1e-3f;

            public int GetHashCode(Vector3 v) => 0;
        }
    }
}
