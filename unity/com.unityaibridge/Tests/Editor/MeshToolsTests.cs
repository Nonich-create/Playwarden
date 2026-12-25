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
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>create_mesh through the real dispatcher: the shapes, their files and objects, and a ray into the ramp through physics_query.</summary>
    public class MeshToolsTests
    {
        private const string Folder = "Assets/AiBridgeMeshTests";
        private const string PrefsKey = "UnityAiBridge.tests.mesh";
        private const string Ramp = Folder + "/Ramp.asset";

        private DispatcherHarness _bridge;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeMeshTests");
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
        public void A_wedge_rises_along_z_from_the_ground_to_its_height_and_its_faces_look_outwards()
        {
            Ok("create_mesh", new { path = Ramp, shape = "wedge", size = V(4, 2, 10), uvMeters = 2 }, out var data);

            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(Ramp);
            Assert.That(mesh, Is.Not.Null);
            Assert.That((string)data["asset"], Is.EqualTo(Ramp));
            Assert.That(((int)data["vertices"], (int)data["triangles"]), Is.EqualTo((18, 8)), "3 quads and 2 triangles, each face with its own corners.");
            Assert.That(mesh.bounds.min, Is.EqualTo(new Vector3(-2, 0, 0)).Using(Near));
            Assert.That(mesh.bounds.max, Is.EqualTo(new Vector3(2, 2, 10)).Using(Near));
            Assert.That(Vec(data["bounds"]["size"]), Is.EqualTo(new Vector3(4, 2, 10)).Using(Near));
            Assert.That(mesh.indexFormat, Is.EqualTo(IndexFormat.UInt16));
            AssertOutwards(mesh, Vector3.zero + new Vector3(0, 0.5f, 6.5f));
            var slope = new Vector3(0, 10, -2).normalized;
            Assert.That(mesh.normals.Count(n => Vector3.Distance(n, slope) < 1e-4f), Is.EqualTo(4), "The slope faces up and towards its low end.");
            Assert.That(mesh.normals.Count(n => n == Vector3.down), Is.EqualTo(4));
            Assert.That(mesh.normals.Count(n => n == Vector3.forward), Is.EqualTo(4));
            // The top edge of the slope is its length away from its foot: sqrt(2*2 + 10*10) m, in repeats of 2 m.
            Assert.That(mesh.uv.Max(u => u.y), Is.EqualTo(Mathf.Sqrt(104) / 2).Within(1e-4));
        }

        [Test]
        public void A_cylinder_stands_on_the_origin_with_a_smooth_side_and_flat_ends()
        {
            Ok("create_mesh", new { path = Folder + "/Pillar.asset", shape = "Cylinder", size = V(2, 3, 0), segments = 8 }, out var data);

            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(Folder + "/Pillar.asset");
            Assert.That(((int)data["vertices"], (int)data["triangles"]), Is.EqualTo((18 + 20, 16 + 16)));
            Assert.That(mesh.bounds.min, Is.EqualTo(new Vector3(-1, 0, -1)).Using(Near));
            Assert.That(mesh.bounds.max, Is.EqualTo(new Vector3(1, 3, 1)).Using(Near));
            AssertOutwards(mesh, new Vector3(0, 1.5f, 0));
            var vertices = mesh.vertices;
            var normals = mesh.normals;
            for (var i = 0; i < 18; i++)
            {
                var radial = new Vector3(vertices[i].x, 0, vertices[i].z).normalized;
                Assert.That(normals[i], Is.EqualTo(radial).Using(Near), "The side is smooth: normals point away from the axis.");
            }

            Assert.That(normals.Skip(18).Count(n => n == Vector3.up), Is.EqualTo(10));
            Assert.That(normals.Skip(18).Count(n => n == Vector3.down), Is.EqualTo(10));
            Assert.That(mesh.uv.Max(u => u.x), Is.EqualTo(2 * Mathf.PI).Within(1e-4), "Around the side in meters.");
        }

        [Test]
        public void A_ribbon_follows_its_points_upwards_with_the_texture_along_it()
        {
            Ok("create_mesh", new { path = Folder + "/Road.asset", shape = "ribbon", points = new[] { V(0, 0, 0), V(0, 0, 10), V(0, 0, 10), V(10, 2, 10) }, width = 2, uvMeters = 5 }, out var data);

            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(Folder + "/Road.asset");
            Assert.That(((int)data["vertices"], (int)data["triangles"]), Is.EqualTo((6, 4)), "The repeated point is dropped.");
            Assert.That(mesh.normals.All(n => n == Vector3.up), Is.True);
            AssertFacing(mesh, Vector3.up);
            var vertices = mesh.vertices;
            Assert.That(vertices[0], Is.EqualTo(new Vector3(-1, 0, 0)).Using(Near));
            Assert.That(vertices[1], Is.EqualTo(new Vector3(1, 0, 0)).Using(Near));
            Assert.That(vertices[2], Is.EqualTo(new Vector3(-1, 0, 11)).Using(Near), "The outer edge of the corner keeps the width.");
            Assert.That(vertices[3], Is.EqualTo(new Vector3(1, 0, 9)).Using(Near));
            Assert.That(vertices[5], Is.EqualTo(new Vector3(10, 2, 9)).Using(Near), "The points keep their heights, across it is level.");
            var length = 10 + new Vector2(10, 2).magnitude;
            Assert.That(mesh.uv[5].y, Is.EqualTo(length / 5).Within(1e-4));
            Assert.That(mesh.uv[1].x, Is.EqualTo(2 / 5f).Within(1e-4));
        }

        [Test]
        public void A_closed_ribbon_ends_where_it_starts()
        {
            Ok("create_mesh", new { path = Folder + "/Loop.asset", shape = "ribbon", points = new[] { V(0, 0, 0), V(10, 0, 0), V(10, 0, 10), V(0, 0, 10), V(0, 0, 0) }, width = 1, closed = true }, out var data);

            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(Folder + "/Loop.asset");
            Assert.That(((int)data["vertices"], (int)data["triangles"]), Is.EqualTo((10, 8)), "4 corners and the first again for the seam of the texture.");
            var vertices = mesh.vertices;
            Assert.That(vertices[8], Is.EqualTo(vertices[0]).Using(Near));
            Assert.That(vertices[9], Is.EqualTo(vertices[1]).Using(Near));
            Assert.That(mesh.uv[8].y, Is.EqualTo(40).Within(1e-4));
            Assert.That(vertices[0], Is.EqualTo(new Vector3(0.5f, 0, 0.5f)).Using(Near), "The seam is a corner like the others.");
            Assert.That(vertices[1], Is.EqualTo(new Vector3(-0.5f, 0, -0.5f)).Using(Near));
            AssertFacing(mesh, Vector3.up);
        }

        // Face turns every triangle upwards by itself, so the winding says nothing about the edges: what must hold is that the left
        // column stays left of each part and that the mesh covers the parts to their width.
        [TestCase("left turn", new[] { 0f, 0, 0, 10, -10, 10 }, 6)]
        [TestCase("sharp turn", new[] { 0f, 0, 0, 10, 5, 2 }, 6)]
        [TestCase("back on itself", new[] { 0f, 0, 0, 10, 0, 0 }, 8)]
        [TestCase("almost back", new[] { 0f, 0, 0, 10, 0.5f, 0 }, 8)]
        public void A_ribbon_that_turns_keeps_its_left_edge_left_and_covers_its_parts(string name, float[] xz, int vertexCount)
        {
            var points = Enumerable.Range(0, 3).Select(i => new Vector3(xz[2 * i], 0, xz[(2 * i) + 1])).ToList();

            var mesh = MeshShapes.Ribbon(points, 2, false, 1, 1);
            try
            {
                var vertices = mesh.vertices;
                var triangles = mesh.triangles;
                Assert.That(vertices, Has.Length.EqualTo(vertexCount), name);
                Assert.That(triangles, Has.Length.EqualTo(12), name);
                for (var part = 0; part < 2; part++)
                {
                    var along = (points[part + 1] - points[part]).normalized;
                    var right = Vector3.Cross(Vector3.up, along);
                    // The corners of this part are those of its two triangles; u is 0 on the left edge and 2 on the right one.
                    foreach (var index in triangles.Skip(part * 6).Take(6).Distinct())
                    {
                        var nearest = Vector3.Distance(vertices[index], points[part]) < Vector3.Distance(vertices[index], points[part + 1]) ? part : part + 1;
                        var across = Vector3.Dot(vertices[index] - points[nearest], right);
                        Assert.That(mesh.uv[index].x < 1 ? across : -across, Is.LessThan(0), $"{name}: part {part}, vertex {index} is on the wrong side.");
                    }

                    var middle = (points[part] + points[part + 1]) / 2;
                    foreach (var offset in new[] { -0.4f, 0.4f })
                    {
                        Assert.That(Covers(vertices, triangles.Skip(part * 6).Take(6).ToArray(), middle + (right * offset)), Is.True, $"{name}: part {part} has a hole at {offset} m.");
                    }
                }
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        [Test]
        public void A_ribbon_that_goes_straight_up_lies_across_X_and_strips_split_it_evenly()
        {
            var mesh = MeshShapes.Ribbon(new[] { Vector3.zero, new Vector3(0, 5, 0) }, 3, false, 3, 1);
            try
            {
                Assert.That(mesh.vertices.Take(4), Is.EqualTo(new[] { new Vector3(-1.5f, 0, 0), new Vector3(-0.5f, 0, 0), new Vector3(0.5f, 0, 0), new Vector3(1.5f, 0, 0) }).Using(Near));
                Assert.That(mesh.vertices.Skip(4).All(v => v.y == 5), Is.True);
                Assert.That(mesh.triangles, Has.Length.EqualTo(18));
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        [Test]
        public void The_position_of_an_object_below_a_parent_is_in_world_space()
        {
            var track = new GameObject("Track");
            track.transform.SetPositionAndRotation(new Vector3(100, 0, 0), Quaternion.Euler(0, 90, 0));

            Ok("create_mesh", new { path = Ramp, shape = "wedge", createObject = true, parent = "/Track", position = V(1, 2, 3) }, out var data);

            var go = track.transform.Find("Ramp");
            Assert.That(go, Is.Not.Null);
            Assert.That(go.position, Is.EqualTo(new Vector3(1, 2, 3)).Using(Near));
            Assert.That((string)data["object"]["path"], Is.EqualTo("/Track/Ramp"));
        }

        [Test]
        public void An_object_in_a_prefab_file_needs_no_right_to_change_the_scene_and_leaves_the_scene_alone()
        {
            const string prefab = Folder + "/Track.prefab";
            var root = new GameObject("Track");
            PrefabUtility.SaveAsPrefabAsset(root, prefab);
            Object.DestroyImmediate(root);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            _bridge.Policy.SetLevel(AccessLevel.SceneWrite, false);
            string id;
            try
            {
                id = Ok("create_mesh", new { path = Ramp, shape = "wedge", createObject = true, parent = prefab + "#/Track" }, out _);
            }
            finally
            {
                _bridge.Policy.SetLevel(AccessLevel.SceneWrite, true);
            }

            var saved = AssetDatabase.LoadAssetAtPath<GameObject>(prefab).transform.Find("Ramp");
            Assert.That(saved, Is.Not.Null);
            Assert.That(saved.GetComponent<MeshFilter>().sharedMesh, Is.EqualTo(AssetDatabase.LoadAssetAtPath<Mesh>(Ramp)));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(0));

            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(id, false, false);
            AssetDatabase.Refresh();

            Assert.That(report.Problems, Is.Null);
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(prefab).transform.childCount, Is.EqualTo(0));
            Assert.That(AssetDatabase.AssetPathExists(Ramp), Is.False);
        }

        [Test]
        public void A_ribbon_with_more_than_65535_vertices_gets_32_bit_indices()
        {
            var points = Enumerable.Range(0, 300).Select(i => V(0, 0, i)).ToArray();

            Ok("create_mesh", new { path = Folder + "/Long.asset", shape = "ribbon", points, width = 10, segments = 256 }, out var data);

            Assert.That((int)data["vertices"], Is.EqualTo(300 * 257));
            Assert.That((int)data["triangles"], Is.EqualTo(299 * 256 * 2));
            Resources.UnloadAsset(AssetDatabase.LoadAssetAtPath<Mesh>(Folder + "/Long.asset"));
            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(Folder + "/Long.asset");
            Assert.That(mesh.indexFormat, Is.EqualTo(IndexFormat.UInt32));
            Assert.That(mesh.vertexCount, Is.EqualTo(300 * 257));
            Assert.That(mesh.bounds.size, Is.EqualTo(new Vector3(10, 0, 299)).Using(Near));
        }

        [TestCase("BuiltIn")]
        [TestCase("URP")]
        public void The_object_gets_the_default_material_of_the_pipeline(string pipelineName)
        {
            using var pipeline = TestPipeline.Use(pipelineName);
            var expected = pipeline != null ? pipeline.Asset.defaultMaterial : AssetDatabase.GetBuiltinExtraResource<Material>("Default-Material.mat");
            Assert.That(expected, Is.Not.Null);

            Ok("create_mesh", new { path = Ramp, shape = "Wedge", createObject = true, position = V(1, 2, 3) }, out var data);

            var go = GameObject.Find("/Ramp");
            Assert.That(go, Is.Not.Null);
            Assert.That(go.transform.position, Is.EqualTo(new Vector3(1, 2, 3)));
            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(Ramp);
            Assert.That(go.GetComponent<MeshFilter>().sharedMesh, Is.EqualTo(mesh));
            Assert.That(go.GetComponent<MeshCollider>().sharedMesh, Is.EqualTo(mesh));
            Assert.That(go.GetComponent<MeshRenderer>().sharedMaterial, Is.EqualTo(expected));
            Assert.That((string)data["object"]["path"], Is.EqualTo("/Ramp"));
            Assert.That((string)data["object"]["material"], Is.EqualTo(expected.name));
        }

        [Test]
        public void A_ray_down_over_the_middle_of_the_ramp_hits_the_slope_at_half_its_height()
        {
            Ok("create_mesh", new { path = Ramp, shape = "wedge", size = V(4, 2, 10), createObject = true, name = "Jump", position = V(5, 0, 0) }, out _);
            Physics.SyncTransforms();

            Ok("physics_query", new { kind = "Ray", origin = V(5, 10, 5), direction = V(0, -1, 0) }, out var hits);

            var hit = hits["hits"].First();
            Assert.That((string)hit["path"], Is.EqualTo("/Jump"));
            Assert.That((float)hit["point"]["y"], Is.EqualTo(1).Within(0.01));
            Assert.That((float)hit["normal"]["z"], Is.LessThan(0), "The slope faces the way up to it.");
        }

        [Test]
        public void One_undo_removes_the_file_and_the_object()
        {
            var id = Ok("create_mesh", new { path = Ramp, shape = "wedge", createObject = true }, out _);
            Assert.That(AssetDatabase.AssetPathExists(Ramp), Is.True);

            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(id, false, false);
            AssetDatabase.Refresh();

            Assert.That(report.Problems, Is.Null);
            Assert.That(AssetDatabase.AssetPathExists(Ramp), Is.False);
            Assert.That(File.Exists(Ramp) || File.Exists(Ramp + ".meta"), Is.False);
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(0));
        }

        [Test]
        public void A_call_that_is_wrong_is_refused_before_anything_is_made()
        {
            var line = new[] { V(0, 0, 0), V(0, 0, 5) };
            Ok("create_mesh", new { path = Ramp, shape = "wedge" }, out _);

            Fails(new { path = Ramp, shape = "cylinder" }, "already exists", ErrorCodes.AssetExists);
            Fails(new { path = Folder + "/A.asset", shape = "ribbon", points = new[] { V(0, 0, 0) }, width = 1 }, "at least 2 different points");
            Fails(new { path = Folder + "/A.asset", shape = "ribbon", points = new[] { V(0, 0, 0), V(0, 0, 0.0005f) }, width = 1 }, "at least 2 different points");
            Fails(new { path = Folder + "/A.asset", shape = "ribbon", width = 1 }, "'points'");
            Fails(new { path = Folder + "/A.asset", shape = "ribbon", points = line }, "'width'");
            Fails(new { path = Folder + "/A.asset", shape = "ribbon", points = line, width = 1, size = V(1, 1, 1) }, "'size'");
            Fails(new { path = Folder + "/A.asset", shape = "wedge", points = line }, "only for a ribbon");
            Fails(new { path = Folder + "/A.asset", shape = "wedge", size = V(1, 0, 1) }, "'size'");
            Fails(new { path = Folder + "/A.asset", shape = "cylinder", segments = 2 }, "'segments'");
            Fails(new { path = Folder + "/A.asset", shape = "cylinder", segments = 257 }, "'segments'");
            Fails(new { path = Folder + "/A.mesh", shape = "wedge" }, "extension");
            Fails(new { path = Folder + "/A.asset", shape = "wedge", uvMeters = 0 }, "'uvMeters'");
            Fails(new { path = Folder + "/A.asset", shape = "wedge", name = "Ramp" }, "'createObject'");
            Fails(new { path = Folder + "/A.asset", shape = "wedge", createObject = true, parent = "/Nobody" }, "Nobody", ErrorCodes.ObjectNotFound);
            Fails(new { path = Folder + "/Missing/A.asset", shape = "wedge" }, "does not exist");
            Fails(new { path = Folder + "/A.asset", shape = "ribbon", points = line, width = 0 }, "'width'");
            Fails(new { path = Folder + "/A.asset", shape = "ribbon", points = line, width = 20000 }, "'width'");
            Fails(new { path = Folder + "/A.asset", shape = "ribbon", points = line, width = 1, closed = true }, "at least 3 different points");
            Fails(new { path = Folder + "/A.asset", shape = "ribbon", points = Enumerable.Range(0, 1001).Select(i => V(0, 0, i)).ToArray(), width = 1 }, "1001 points");
            Fails(new { path = Folder + "/A.asset", shape = "ribbon", points = line, width = 1, segments = 0 }, "'segments'");
            Fails(new { path = Folder + "/A.asset", shape = "ribbon", points = line, width = 1, segments = 257 }, "'segments'");
            Fails(new { path = Folder + "/A.asset", shape = "wedge", segments = 8 }, "'segments'");
            Fails(new { path = Folder + "/A.asset", shape = "wedge", width = 1 }, "'width'");
            Fails(new { path = Folder + "/A.asset", shape = "wedge", closed = true }, "'closed'");
            Fails(new { path = Folder + "/A.asset", shape = "wedge", size = V(20000, 1, 1) }, "'size'");
            Fails(new { path = Folder + "/A.asset", shape = "wedge", createObject = true, name = "a/b" }, "'a/b'");

            Assert.That(AssetDatabase.AssetPathExists(Folder + "/A.asset"), Is.False);
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(0));
        }

        [Test]
        public void An_object_in_the_scene_needs_the_right_to_change_the_scene()
        {
            _bridge.Policy.SetLevel(AccessLevel.SceneWrite, false);
            try
            {
                Fails(new { path = Ramp, shape = "wedge", createObject = true }, "SceneWrite", ErrorCodes.AccessDenied);

                Assert.That(AssetDatabase.AssetPathExists(Ramp), Is.False);
                Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(0));
                Ok("create_mesh", new { path = Ramp, shape = "wedge" }, out _);
                Assert.That(AssetDatabase.AssetPathExists(Ramp), Is.True, "Only the asset needs no more than AssetWrite.");
            }
            finally
            {
                _bridge.Policy.SetLevel(AccessLevel.SceneWrite, true);
            }
        }

        [Test]
        public void The_tool_writes_assets_in_Edit_Mode()
        {
            var tool = Candidates().Single(c => c.Item2.Name == "create_mesh").Item2;

            Assert.That((tool.Modes, tool.Access, tool.SupportsDryRun), Is.EqualTo((ToolModes.Edit, AccessLevel.AssetWrite, false)));
        }

        // ----- helpers -----

        private static readonly IEqualityComparer<Vector3> Near = new NearVectors();

        private static List<(MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(MeshTools) || (m.DeclaringType == typeof(PhysicsTools) && m.Name == nameof(PhysicsTools.PhysicsQuery)))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private static object V(float x, float y, float z)
        {
            return new { x, y, z };
        }

        private static Vector3 Vec(JToken token)
        {
            return new Vector3((float)token["x"], (float)token["y"], (float)token["z"]);
        }

        // Every triangle turns its front away from a point inside, and its corners agree with their normals.
        private static void AssertOutwards(Mesh mesh, Vector3 inside)
        {
            var vertices = mesh.vertices;
            var normals = mesh.normals;
            var triangles = mesh.triangles;
            for (var i = 0; i < triangles.Length; i += 3)
            {
                var (a, b, c) = (vertices[triangles[i]], vertices[triangles[i + 1]], vertices[triangles[i + 2]]);
                var front = Vector3.Cross(b - a, c - a);
                Assert.That(Vector3.Dot(front, (a + b + c) / 3 - inside), Is.GreaterThan(0), $"Triangle {i / 3} looks inwards.");
                for (var k = 0; k < 3; k++)
                {
                    Assert.That(Vector3.Dot(front, normals[triangles[i + k]]), Is.GreaterThan(0), $"Triangle {i / 3} is turned against its normals.");
                }
            }
        }

        // A point of the plane XZ lies on one of the triangles.
        private static bool Covers(Vector3[] vertices, int[] triangles, Vector3 point)
        {
            for (var i = 0; i < triangles.Length; i += 3)
            {
                var inside = 0;
                for (var k = 0; k < 3; k++)
                {
                    var from = vertices[triangles[i + k]];
                    var to = vertices[triangles[i + ((k + 1) % 3)]];
                    inside += Vector3.Cross(to - from, point - from).y >= -1e-4f ? 1 : 0;
                }

                if (inside == 3)
                {
                    return true;
                }
            }

            return false;
        }

        private static void AssertFacing(Mesh mesh, Vector3 direction)
        {
            var vertices = mesh.vertices;
            var triangles = mesh.triangles;
            for (var i = 0; i < triangles.Length; i += 3)
            {
                var front = Vector3.Cross(vertices[triangles[i + 1]] - vertices[triangles[i]], vertices[triangles[i + 2]] - vertices[triangles[i]]);
                Assert.That(Vector3.Dot(front, direction), Is.GreaterThan(0), $"Triangle {i / 3} looks the other way.");
            }
        }

        private ResultMessage Call(string tool, object args)
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue("r" + ++_number, tool, JObject.FromObject(args));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            return _bridge.Results.Last();
        }

        private string Ok(string tool, object args, out JToken data)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            data = result.Data;
            return result.RequestId;
        }

        private void Fails(object args, string text, string code = ErrorCodes.InvalidArguments)
        {
            var result = Call("create_mesh", args);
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
