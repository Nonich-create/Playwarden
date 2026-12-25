using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>Lights, the environment, baking and cameras through the real dispatcher, in the Built-in Render Pipeline and in URP.</summary>
    [Category("Slow")]
    public class LightingToolsTests
    {
        private const string Folder = "Assets/AiBridgeLightTests";
        private const string PrefsKey = "UnityAiBridge.tests.lighting";
        private const string PackageScene = "Packages/com.unityaibridge/AiBridgeBakeTest.unity";

        private DispatcherHarness _bridge;
        private TestPipeline _pipeline;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeLightTests");
            Undo.ClearAll();
            LightBakeWatcher.Forget();
            // The tests run in the editor, which the tool would take for a project that is busy.
            ProjectActivity.Override = () => null;
            _bridge = new DispatcherHarness(PrefsKey, Candidates(), Path.GetDirectoryName(Application.dataPath));
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            ProjectActivity.Override = null;
            LightingTools.StartBake = () => Lightmapping.BakeAsync();
            if (Lightmapping.isRunning)
            {
                Lightmapping.Cancel();
            }

            _pipeline?.Dispose();
            _pipeline = null;
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.DeleteAsset(PackageScene);
            Undo.ClearAll();
        }

        // ----- set_light -----

        [Test]
        public void A_new_light_is_made_with_its_values_and_the_undo_removes_it([Values("BuiltIn", "URP")] string pipeline)
        {
            _pipeline = TestPipeline.Use(pipeline);

            var id = Ok("set_light", new { type = "Spot", color = "#FF8000", intensity = 2.5, range = 7, spotAngle = 45, shadows = "Soft", position = new { x = 1, y = 2, z = 3 } }, out var data);

            var light = Object.FindObjectsByType<Light>(FindObjectsSortMode.None).Single();
            Assert.That((bool)data["created"], Is.True);
            Assert.That((string)data["component"], Is.EqualTo("Light"));
            Assert.That((string)data["type"], Is.EqualTo("Spot"));
            Assert.That(light.type, Is.EqualTo(LightType.Spot));
            Assert.That(light.color, Is.EqualTo(Rgb(255, 128, 0)).Using(ColorComparer));
            Assert.That((light.intensity, light.range, light.spotAngle, light.shadows), Is.EqualTo((2.5f, 7f, 45f, LightShadows.Soft)));
            Assert.That(light.transform.position, Is.EqualTo(new Vector3(1, 2, 3)));
            Assert.That(data["warnings"], Is.Null);
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.True);

            Revert(id);

            Assert.That(Object.FindObjectsByType<Light>(FindObjectsSortMode.None), Is.Empty);
        }

        [Test]
        public void A_light_that_is_there_changes_only_what_is_given_and_a_value_without_a_meaning_is_told()
        {
            var sun = new GameObject("Sun").AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.intensity = 1.5f;
            sun.color = Color.yellow;

            var id = Ok("set_light", new { target = "/Sun", intensity = 0.5, range = 20, spotAngle = 30 }, out var data);

            Assert.That((bool)data["created"], Is.False);
            Assert.That((sun.intensity, sun.color, sun.type), Is.EqualTo((0.5f, Color.yellow, LightType.Directional)));
            Assert.That(data["warnings"].Select(w => (string)w).ToList(), Has.Count.EqualTo(2));
            Assert.That((string)data["warnings"][0], Does.Contain("'range' is ignored"));
            Revert(id);
            Assert.That(sun.intensity, Is.EqualTo(1.5f));
        }

        [Test]
        public void A_light_that_is_asked_for_wrongly_is_refused_before_anything_is_made()
        {
            Fails("set_light", new { intensity = -1 }, ErrorCodes.InvalidArguments, "'intensity'");
            Fails("set_light", new { spotAngle = 200 }, ErrorCodes.InvalidArguments, "'spotAngle'");
            Fails("set_light", new { color = "not a colour" }, ErrorCodes.InvalidArguments, "colour");
            Fails("set_light", new { type = "Global" }, ErrorCodes.InvalidArguments, "2D renderer");

            Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(0));
        }

        [Test]
        public void An_area_light_is_baked_and_it_says_so_when_it_is_not()
        {
            Ok("set_light", new { type = "Area" }, out var made);
            Ok("set_light", new { type = "Area", mode = "Realtime", target = (string)made["object"]["id"] }, out var changed);

            Assert.That((string)made["mode"], Is.EqualTo("Baked"));
            Assert.That(made["warnings"], Is.Null);
            Assert.That((string)changed["warnings"][0], Does.Contain("until it is baked"));
        }

        [Test]
        public void The_2D_renderer_gets_Light2D_and_not_Light([Values("point", "spot", "global")] string kind)
        {
            _pipeline = TestPipeline.Use("URP2D");
            var type = kind == "global" ? "Directional" : kind == "spot" ? "Spot" : "Point";

            var id = Ok("set_light", new { type, color = "#00FF00", intensity = 0.7, range = 6, spotAngle = 60, shadows = "Hard" }, out var data);

            var go = Object.FindObjectsByType<Transform>(FindObjectsSortMode.None).Single().gameObject;
            var light = Light2DAccess.On(go);
            Assert.That(light, Is.Not.Null);
            Assert.That(go.GetComponent<Light>(), Is.Null);
            Assert.That((string)data["component"], Is.EqualTo("Light2D"));
            Assert.That((string)data["type"], Is.EqualTo(kind == "global" ? "Global" : kind == "spot" ? "Spot" : "Point"));
            Assert.That(Light2DAccess.Get<object>(light, "lightType").ToString(), Is.EqualTo(kind == "global" ? "Global" : "Point"));
            Assert.That(Light2DAccess.Get<float>(light, "intensity"), Is.EqualTo(0.7f));
            Assert.That(Light2DAccess.Get<Color>(light, "color"), Is.EqualTo(Rgb(0, 255, 0)).Using(ColorComparer));
            Assert.That(Light2DAccess.Get<bool>(light, "shadowsEnabled"), Is.True);
            if (kind != "global")
            {
                Assert.That(Light2DAccess.Get<float>(light, "pointLightOuterRadius"), Is.EqualTo(6f));
                Assert.That(Light2DAccess.Get<float>(light, "pointLightOuterAngle"), Is.EqualTo(kind == "spot" ? 60f : 360f));
            }

            Assert.That(data["range"] != null, Is.EqualTo(kind != "global"));
            if (kind != "global")
            {
                // The light must reach as far as it says in the same frame, or a picture taken at once shows it dark.
                var sphere = (BoundingSphere)light.GetType().GetProperty("boundingSphere", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(light);
                Assert.That(sphere.radius, Is.EqualTo(6f));
            }

            Revert(id);
            Assert.That(Object.FindObjectsByType<Transform>(FindObjectsSortMode.None), Is.Empty);
        }

        [Test]
        public void A_Light2D_that_is_there_is_changed_in_place()
        {
            _pipeline = TestPipeline.Use("URP2D");
            Ok("set_light", new { type = "Point", intensity = 1 }, out var made);

            var id = Ok("set_light", new { target = (string)made["object"]["id"], intensity = 3, range = 9, name = "Lamp" }, out var data);

            Assert.That((bool)data["created"], Is.False);
            Assert.That((string)data["object"]["name"], Is.EqualTo("Lamp"));
            Assert.That((float)data["intensity"], Is.EqualTo(3f));
            Assert.That((float)data["range"], Is.EqualTo(9f));
            Revert(id);
            Assert.That(Light2DAccess.Get<float>(Light2DAccess.On(GameObject.Find("Point Light 2D")), "intensity"), Is.EqualTo(1f));
        }

        [Test]
        public void A_2D_spot_light_stays_a_spot_gets_its_angle_and_turns_into_a_point_light()
        {
            _pipeline = TestPipeline.Use("URP2D");
            Ok("set_light", new { type = "Spot", spotAngle = 60 }, out var made);
            var id = (string)made["object"]["id"];
            var light = Light2DAccess.On(Object.FindObjectsByType<Transform>(FindObjectsSortMode.None).Single().gameObject);

            Ok("set_light", new { target = id, spotAngle = 30 }, out var changed);

            Assert.That(changed["warnings"], Is.Null);
            Assert.That((string)changed["type"], Is.EqualTo("Spot"));
            Assert.That(Light2DAccess.Get<float>(light, "pointLightOuterAngle"), Is.EqualTo(30f));

            Ok("set_light", new { type = "Spot", name = "Torch" }, out var plain);

            Assert.That((string)plain["type"], Is.EqualTo("Spot"));
            Assert.That((float)plain["spotAngle"], Is.EqualTo(30f), "As a new Spot light of Unity.");

            Ok("set_light", new { target = id, type = "Point" }, out var round);

            Assert.That((string)round["type"], Is.EqualTo("Point"));
            Assert.That(Light2DAccess.Get<float>(light, "pointLightOuterAngle"), Is.EqualTo(360f));
        }

        [Test]
        public void An_Area_light_is_refused_in_2D_and_a_Light_in_a_2D_project_is_called_unused()
        {
            _pipeline = TestPipeline.Use("URP2D");
            var lamp = new GameObject("Lamp").AddComponent<Light>();

            Fails("set_light", new { type = "Area" }, ErrorCodes.InvalidArguments, "no Area light");
            Ok("set_light", new { target = "/Lamp", intensity = 2 }, out var data);

            Assert.That(lamp.intensity, Is.EqualTo(2f));
            Assert.That((string)data["warnings"][0], Does.Contain("Light2D"));
        }

        // ----- set_environment -----

        [Test]
        public void Fog_is_set_and_the_undo_takes_it_away()
        {
            RenderSettings.fog = false;
            var scene = SceneManager.GetActiveScene();

            var id = Ok("set_environment", new { fog = new { color = "#808080", mode = "ExponentialSquared", density = 0.05 } }, out var data);

            Assert.That(RenderSettings.fog, Is.True, "Any value of the fog switches it on.");
            Assert.That((RenderSettings.fogMode, RenderSettings.fogDensity), Is.EqualTo((FogMode.ExponentialSquared, 0.05f)));
            Assert.That(RenderSettings.fogColor, Is.EqualTo(Rgb(128, 128, 128)).Using(ColorComparer));
            Assert.That((bool)data["fog"]["enabled"], Is.True);
            Assert.That(data["changed"].Select(c => (string)c), Is.EqualTo(new[] { "fog" }));
            Assert.That(scene.isDirty, Is.True);

            Revert(id);

            Assert.That(RenderSettings.fog, Is.False);
            Assert.That(RenderSettings.fogDensity, Is.Not.EqualTo(0.05f));
        }

        [Test]
        public void Ambient_skybox_and_sun_are_set_together_and_checked_before_the_first_is_written()
        {
            var sun = new GameObject("Sun").AddComponent<Light>();
            sun.type = LightType.Directional;
            var sky = new Material(Shader.Find("Skybox/Procedural"));
            AssetDatabase.CreateAsset(sky, Folder + "/Sky.mat");
            var before = RenderSettings.ambientMode;

            Fails("set_environment", new { skybox = Folder + "/Sky.mat", ambient = new { color = "nope" } }, ErrorCodes.InvalidArguments, "colour");
            Fails("set_environment", new { fog = new { start = 50, end = 10 } }, ErrorCodes.InvalidArguments, "'fog.end'");
            Assert.That(RenderSettings.skybox, Is.Not.SameAs(sky), "Nothing was written.");

            var id = Ok("set_environment", new { skybox = Folder + "/Sky.mat", ambient = new { skyColor = "#0000FF", equatorColor = "#00FF00", groundColor = "#FF0000", intensity = 1.5 }, sun = "/Sun" }, out var data);

            Assert.That(RenderSettings.skybox, Is.SameAs(AssetDatabase.LoadAssetAtPath<Material>(Folder + "/Sky.mat")));
            Assert.That(RenderSettings.ambientMode, Is.EqualTo(AmbientMode.Trilight));
            Assert.That(RenderSettings.ambientIntensity, Is.EqualTo(1.5f));
            Assert.That(RenderSettings.sun, Is.SameAs(sun));
            Assert.That((string)data["skybox"], Is.EqualTo(Folder + "/Sky.mat"));
            Assert.That(data["changed"].Select(c => (string)c), Is.EqualTo(new[] { "skybox", "ambient", "sun" }));

            Revert(id);
            Assert.That(RenderSettings.ambientMode, Is.EqualTo(before));
            Assert.That(new SerializedObject(LightingTools.RenderSettingsObject()).FindProperty("m_Sun").objectReferenceValue, Is.Null, "Unity itself looks for a sun when none is set.");
        }

        [Test]
        public void The_sun_must_be_a_light_of_the_active_scene_and_the_settings_change_only_in_Edit_Mode()
        {
            var lamp = new GameObject("Lamp").AddComponent<Light>();
            lamp.type = LightType.Directional;
            PrefabUtility.SaveAsPrefabAsset(lamp.gameObject, Folder + "/Lamp.prefab");
            Object.DestroyImmediate(lamp.gameObject);
            Assert.That(EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Main.unity"), Is.True);
            var other = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            var far = new GameObject("FarSun");
            far.AddComponent<Light>().type = LightType.Directional;
            SceneManager.MoveGameObjectToScene(far, other);
            SceneManager.SetActiveScene(SceneManager.GetSceneByPath(Folder + "/Main.unity"));
            var before = RenderSettings.sun;

            Fails("set_environment", new { sun = Folder + "/Lamp.prefab" }, ErrorCodes.InvalidArguments, "active scene");
            Fails("set_environment", new { sun = "/FarSun" }, ErrorCodes.InvalidArguments, "active scene");

            Assert.That(RenderSettings.sun, Is.SameAs(before));
            var tool = Candidates().Single(c => c.Item2.Name == "set_environment").Item2;
            Assert.That(tool.Modes, Is.EqualTo(ToolModes.Edit), "Unity refuses to mark a scene changed in Play Mode.");
        }

        // ----- set_camera -----

        [Test]
        public void A_new_3D_camera_is_perspective_and_tagged_as_the_main_one()
        {
            var id = Ok("set_camera", new { fov = 40, clipping = new { near = 0.5, far = 200 }, background = "#102030", cullingMask = new[] { "Default", "UI" } }, out var data);

            var camera = Object.FindObjectsByType<Camera>(FindObjectsSortMode.None).Single();
            Assert.That(camera.orthographic, Is.False);
            Assert.That((camera.fieldOfView, camera.nearClipPlane, camera.farClipPlane), Is.EqualTo((40f, 0.5f, 200f)));
            Assert.That(camera.clearFlags, Is.EqualTo(CameraClearFlags.SolidColor));
            Assert.That(camera.backgroundColor, Is.EqualTo(Rgb(16, 32, 48)).Using(ColorComparer));
            Assert.That(camera.cullingMask, Is.EqualTo((1 << LayerMask.NameToLayer("Default")) | (1 << LayerMask.NameToLayer("UI"))));
            Assert.That(camera.CompareTag("MainCamera"), Is.True);
            Assert.That(data["cullingMask"].Select(l => (string)l), Is.EqualTo(new[] { "Default", "UI" }));
            Assert.That(data["background"].ToString(), Is.EqualTo("#102030FF"));

            Revert(id);
            Assert.That(Object.FindObjectsByType<Camera>(FindObjectsSortMode.None), Is.Empty);
        }

        [Test]
        public void A_new_camera_of_the_2D_renderer_is_orthographic_and_looks_at_the_plane_of_the_sprites()
        {
            _pipeline = TestPipeline.Use("URP2D");

            Ok("set_camera", new { }, out var data);

            var camera = Object.FindObjectsByType<Camera>(FindObjectsSortMode.None).Single();
            Assert.That(camera.orthographic, Is.True);
            Assert.That(camera.orthographicSize, Is.EqualTo(5f));
            Assert.That(camera.transform.position, Is.EqualTo(new Vector3(0, 0, -10)));
            Assert.That(camera.clearFlags, Is.EqualTo(CameraClearFlags.SolidColor));
            Assert.That((string)data["projection"], Is.EqualTo("Orthographic"));
            Fails("set_camera", new { target = (string)data["object"]["id"], fov = 30 }, ErrorCodes.InvalidArguments, "orthographic");
        }

        [Test]
        public void A_camera_that_is_there_changes_only_what_is_given_and_an_object_without_one_gets_one()
        {
            var go = new GameObject("Eye");
            var camera = go.AddComponent<Camera>();
            camera.fieldOfView = 70;
            var empty = new GameObject("Empty");

            var id = Ok("set_camera", new { target = "/Eye", projection = "Orthographic", orthographicSize = 3.5, background = "skybox" }, out var data);
            Ok("set_camera", new { target = "/Empty", position = new { x = 0, y = 0, z = -4 } }, out var added);

            Assert.That((bool)data["created"], Is.False);
            Assert.That((camera.orthographic, camera.orthographicSize, camera.fieldOfView, camera.clearFlags), Is.EqualTo((true, 3.5f, 70f, CameraClearFlags.Skybox)));
            Assert.That(empty.GetComponent<Camera>(), Is.Not.Null);
            Assert.That((bool)added["created"], Is.False, "The object was there.");
            Assert.That(empty.transform.position, Is.EqualTo(new Vector3(0, 0, -4)));
            Revert("r2");
            Assert.That(empty.GetComponent<Camera>() == null, Is.True, "The camera that the call added is gone.");
            Revert(id);
            Assert.That((camera.orthographic, camera.fieldOfView, camera.clearFlags), Is.EqualTo((false, 70f, CameraClearFlags.Skybox)));
            Assert.That(camera.orthographicSize, Is.Not.EqualTo(3.5f));
        }

        [Test]
        public void The_camera_turns_to_an_object_without_moving()
        {
            var ball = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            ball.name = "Ball";
            ball.transform.position = new Vector3(10, 0, 10);

            Ok("set_camera", new { position = new { x = 0, y = 0, z = 0 }, lookAt = "/Ball" }, out var data);

            var camera = Object.FindObjectsByType<Camera>(FindObjectsSortMode.None).Single();
            Assert.That(camera.transform.position, Is.EqualTo(Vector3.zero));
            Assert.That(Vector3.Angle(camera.transform.forward, new Vector3(10, 0, 10)), Is.LessThan(0.01f));
        }

        [Test]
        public void Three_objects_far_apart_come_into_the_picture([Values("Perspective", "Orthographic")] string projection, [Values(1.0f, 2.2f)] float aspect)
        {
            var objects = new[] { Cube("A", new Vector3(-8, 0, 0)), Cube("B", new Vector3(6, 4, 12)), Cube("C", new Vector3(0, -3, -5)) };
            objects[2].transform.localScale = new Vector3(2, 6, 2);

            var camera = FrameWith(new { projection, frame = new[] { "/A", "/B", "/C" } }, aspect, out var data);

            Assert.That((bool)data["framed"], Is.True);
            foreach (var cube in objects)
            {
                foreach (var corner in Corners(cube.GetComponent<Renderer>().bounds))
                {
                    var view = camera.WorldToViewportPoint(corner);
                    Assert.That(view.x, Is.InRange(-0.001f, 1.001f), cube.name + " " + view);
                    Assert.That(view.y, Is.InRange(-0.001f, 1.001f), cube.name + " " + view);
                    Assert.That(view.z, Is.GreaterThan(camera.nearClipPlane));
                    Assert.That(view.z, Is.LessThan(camera.farClipPlane));
                }
            }

            var all = objects.Select(o => o.GetComponent<Renderer>().bounds).Aggregate((a, b) => { a.Encapsulate(b); return a; });
            var center = camera.WorldToViewportPoint(all.center);
            Assert.That((center.x, center.y), Is.EqualTo((0.5f, 0.5f)).Using(new TupleComparer(0.02f)), "The group is in the middle.");
        }

        [Test]
        public void Framing_widens_the_far_plane_when_the_objects_are_beyond_it()
        {
            Cube("Near", new Vector3(0, 0, 0));
            Cube("Far", new Vector3(0, 0, 5000));

            var camera = FrameWith(new { frame = new[] { "/Near", "/Far" }, clipping = new { near = 0.3, far = 100 } }, 1.78f, out var data);

            Assert.That((bool)data["framed"], Is.True);
            Assert.That(camera.farClipPlane, Is.GreaterThan(5000));
            Assert.That((string)data["warnings"][0], Does.Contain("far clipping plane"));
        }

        [Test]
        public void Framing_a_sprite_of_the_2D_renderer_with_the_2D_camera()
        {
            _pipeline = TestPipeline.Use("URP2D");
            var sprite = new GameObject("Hero").AddComponent<SpriteRenderer>();
            sprite.sprite = Sprite.Create(new Texture2D(8, 8), new Rect(0, 0, 8, 8), new Vector2(0.5f, 0.5f), 1);
            sprite.transform.position = new Vector3(30, 20, 0);

            var camera = FrameWith(new { projection = "Orthographic", frame = new[] { "/Hero" } }, 1.78f, out var data);

            Assert.That((bool)data["framed"], Is.True, data.ToString());
            Assert.That(camera.orthographic, Is.True);
            Assert.That(camera.transform.position.x, Is.EqualTo(30f).Within(0.01f));
            Assert.That(camera.transform.rotation, Is.EqualTo(Quaternion.identity));
        }

        [Test]
        public void A_camera_that_is_asked_for_wrongly_is_refused_before_anything_is_made()
        {
            Fails("set_camera", new { fov = 0 }, ErrorCodes.InvalidArguments, "'fov'");
            Fails("set_camera", new { clipping = new { near = 5, far = 1 } }, ErrorCodes.InvalidArguments, "'clipping.far'");
            Fails("set_camera", new { frame = new string[0] }, ErrorCodes.InvalidArguments, "'frame'");
            Fails("set_camera", new { frame = new[] { "/Nothing" } }, ErrorCodes.ObjectNotFound, "Nothing");
            Fails("set_camera", new { cullingMask = new[] { "NoSuchLayer" } }, ErrorCodes.InvalidArguments, "NoSuchLayer");

            Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(0));
        }

        // ----- bake_lighting -----

        [Test]
        public void A_scene_that_is_not_saved_is_not_baked()
        {
            Fails("bake_lighting", new { }, ErrorCodes.SceneDirty, "save");

            Assert.That(Lightmapping.isRunning, Is.False);
        }

        [Test]
        public void A_bake_that_Unity_does_not_start_is_a_failure_and_the_files_stay_as_they_were()
        {
            SaveTinyScene();
            var scenePath = SceneManager.GetActiveScene().path;
            var before = File.ReadAllText(scenePath);
            LightingTools.StartBake = () => false;

            Fails("bake_lighting", new { }, ErrorCodes.ToolFailed, "did not start");

            Assert.That(File.ReadAllText(scenePath), Is.EqualTo(before));
        }

        [Test]
        public void What_Unity_says_ends_the_wait_a_cancel_is_a_failure_and_a_bake_without_a_result_is_told()
        {
            Lightmapping.lightingDataAsset = null;
            var state = JObject.FromObject(new { scene = "Assets/X.unity", startedAt = DateTime.UtcNow.Ticks, before = "", existing = new string[0] });
            var completion = new LightBakeCompletion();
            try
            {
                SessionState.SetString("UnityAiBridge.bake.outcome", LightBakeWatcher.Cancelled);

                var cancelled = Assert.Throws<ToolException>(() => completion.TryComplete(null, state, out _));

                Assert.That(cancelled.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
                Assert.That(cancelled.Message, Does.Contain("cancelled"));

                LightBakeWatcher.Forget();
                state["idleSince"] = DateTime.UtcNow.AddMinutes(-1).Ticks;
                var lost = Assert.Throws<ToolException>(() => completion.TryComplete(null, state, out _));
                Assert.That(lost.Message, Does.Contain("without a result"));
            }
            finally
            {
                LightBakeWatcher.Forget();
            }
        }

        [UnityTest]
        public IEnumerator A_bake_that_the_agent_cancels_is_stopped_in_Unity()
        {
            SaveTinyScene(heavy: true);

            _bridge.Enqueue("bake1", "bake_lighting", new JObject());
            _bridge.Update(2);
            Assert.That(Lightmapping.isRunning, Is.True, "The bake has started.");
            _bridge.Dispatcher.Cancel("bake1");
            _bridge.Update(3);
            var stopped = EditorApplication.timeSinceStartup + 60;
            while (Lightmapping.isRunning && EditorApplication.timeSinceStartup < stopped)
            {
                _bridge.Update();
                yield return null;
            }

            var answer = _bridge.Results.Single(r => r.RequestId == "bake1");
            Assert.That(Lightmapping.isRunning, Is.False, "Lightmapping.Cancel stopped it.");
            Assert.That(answer.Ok, Is.False);
            Assert.That(answer.Error.Code, Is.EqualTo(ErrorCodes.Cancelled));
        }

        // A tiny scene really bakes once; the time goes into the message.
        [UnityTest]
        public IEnumerator A_tiny_scene_is_baked_and_the_data_is_next_to_it()
        {
            SaveTinyScene();
            var scenePath = SceneManager.GetActiveScene().path;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var start = DateTime.UtcNow;

            _bridge.Enqueue("bake2", "bake_lighting", new JObject());
            var limit = EditorApplication.timeSinceStartup + 240;
            while (!_bridge.Results.Any(r => r.RequestId == "bake2") && EditorApplication.timeSinceStartup < limit)
            {
                _bridge.Update();
                yield return null;
            }

            var answer = _bridge.Results.SingleOrDefault(r => r.RequestId == "bake2");
            Assert.That(answer, Is.Not.Null, "The bake did not end in four minutes.");
            Assert.That(answer.Ok, Is.True, answer.Error?.Message);
            Debug.Log($"The tiny bake took {watch.Elapsed.TotalSeconds:F1} s: {answer.Data}");
            Assert.That((string)answer.Data["lightingData"], Does.StartWith(Folder + "/Bake/"));
            Assert.That(AssetDatabase.LoadAssetAtPath<LightingDataAsset>((string)answer.Data["lightingData"]), Is.Not.Null);
            Assert.That(File.GetLastWriteTimeUtc((string)answer.Data["lightingData"]), Is.GreaterThanOrEqualTo(start), "A bake writes its data, so that it can be told from old data.");
            Assert.That((int)answer.Data["lightmaps"], Is.GreaterThan(0));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False, "The scene was saved with its data.");
            Assert.That(File.Exists(Path.Combine(Path.GetDirectoryName(Application.dataPath), scenePath)), Is.True);

            Revert("bake2");
            Assert.That(AssetDatabase.IsValidFolder(Folder + "/Bake"), Is.False, "The data that the call made is taken away.");
        }

        // Unity bakes all open scenes together and writes into each of them, so the tool takes only one.
        [Test]
        public void Unity_bakes_the_open_scenes_together_so_the_tool_bakes_only_one()
        {
            SaveTinyScene();
            var first = SceneManager.GetActiveScene();
            var second = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            var block = GameObject.CreatePrimitive(PrimitiveType.Cube);
            block.name = "Far";
            block.transform.position = new Vector3(5, 0, 0);
            GameObjectUtility.SetStaticEditorFlags(block, StaticEditorFlags.ContributeGI);
            SceneManager.MoveGameObjectToScene(block, second);
            Assert.That(EditorSceneManager.SaveScene(second, Folder + "/Second.unity"), Is.True);
            var before = (File.ReadAllText(first.path), File.ReadAllText(second.path));
            LightingTools.StartBake = () => false;

            Fails("bake_lighting", new { }, ErrorCodes.WrongEditorState, "2 scenes are open");

            Assert.That((File.ReadAllText(first.path), File.ReadAllText(second.path)), Is.EqualTo(before));
            Assert.That(_bridge.Store.Files.GetChanges("r1"), Is.Empty);

            Assert.That(Lightmapping.Bake(), Is.True);

            var data = AssetDatabase.GetAssetPath(Lightmapping.lightingDataAsset);
            Debug.Log($"A bake of two scenes: data '{data}', dirty {first.isDirty} and {second.isDirty}, lightmap of the second {block.GetComponent<Renderer>().lightmapIndex}, "
                      + $"files {string.Join(", ", LightingTools.FilesIn(Folder + "/Bake").Concat(LightingTools.FilesIn(Folder + "/Second")))}.");
            Assert.That(block.GetComponent<Renderer>().lightmapIndex, Is.GreaterThanOrEqualTo(0), "The objects of both scenes are baked.");
            Assert.That((first.isDirty, second.isDirty), Is.EqualTo((true, true)), "Both scenes are changed.");
            Assert.That(data, Does.StartWith(Path.ChangeExtension(SceneManager.GetActiveScene().path, null) + "/"), "The data of both is next to the active one.");
        }

        [Test]
        public void Baking_needs_the_right_to_change_the_scene_and_a_scene_of_the_project()
        {
            SaveTinyScene();
            var scenePath = SceneManager.GetActiveScene().path;
            var before = File.ReadAllText(scenePath);
            LightingTools.StartBake = () => false;
            _bridge.Policy.SetLevel(AccessLevel.SceneWrite, false);

            Fails("bake_lighting", new { }, ErrorCodes.AccessDenied, "SceneWrite");

            Assert.That(File.ReadAllText(scenePath), Is.EqualTo(before));
            Assert.That(_bridge.Store.Files.GetChanges("r1"), Is.Empty);
            _bridge.Policy.SetLevel(AccessLevel.SceneWrite, true);
            // Unity opens no scene of a package from a registry: the package of the bridge is the one from another folder.
            Assert.That(EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), PackageScene), Is.True);

            Fails("bake_lighting", new { }, ErrorCodes.InvalidArguments, "installed from another place");

            Assert.That(_bridge.Store.Files.GetChanges("r2"), Is.Empty);
        }

        // Neither an end nor a cancel: only data that was written after the start counts as the result.
        [UnityTest]
        public IEnumerator A_bake_without_news_succeeds_only_with_data_written_after_the_start()
        {
            SaveTinyScene();
            var scene = SceneManager.GetActiveScene();
            Assert.That(Lightmapping.Bake(), Is.True);
            Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
            var dataPath = AssetDatabase.GetAssetPath(Lightmapping.lightingDataAsset);
            var full = Path.Combine(Path.GetDirectoryName(Application.dataPath), dataPath);
            File.SetLastWriteTimeUtc(full, DateTime.UtcNow.AddMinutes(-5));
            LightingTools.StartBake = () => true;

            _bridge.Enqueue("stale", "bake_lighting", new JObject());
            yield return WaitFor("stale", 20);

            var stale = _bridge.Results.Single(r => r.RequestId == "stale");
            Assert.That(stale.Ok, Is.False, "Old data is no result.");
            Assert.That(stale.Error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
            Assert.That(stale.Error.Message, Does.Contain("without a result"));

            LightingTools.StartBake = () =>
            {
                File.SetLastWriteTimeUtc(full, DateTime.UtcNow.AddSeconds(1));
                return true;
            };
            _bridge.Enqueue("fresh", "bake_lighting", new JObject());
            yield return WaitFor("fresh", 20);

            var fresh = _bridge.Results.Single(r => r.RequestId == "fresh");
            Assert.That(fresh.Ok, Is.True, fresh.Error?.Message);
            Assert.That((string)fresh.Data["lightingData"], Is.EqualTo(dataPath));
        }

        // The bake runs for a while, and the user goes on working: the scene of the bake is saved with that work, and the undo keeps a copy of it.
        [UnityTest]
        public IEnumerator Work_in_the_scene_during_the_bake_is_saved_and_kept_by_the_undo()
        {
            SaveTinyScene();
            var scene = SceneManager.GetActiveScene();
            var scenePath = scene.path;

            _bridge.Enqueue("bake3", "bake_lighting", new JObject());
            _bridge.Update(2);
            Assert.That(Lightmapping.isRunning, Is.True, "The bake has started.");
            var work = new GameObject("UserWork");
            Undo.RegisterCreatedObjectUndo(work, "User work");
            EditorSceneManager.MarkSceneDirty(scene);
            yield return WaitFor("bake3", 240);

            var answer = _bridge.Results.Single(r => r.RequestId == "bake3");
            Assert.That(answer.Ok, Is.True, answer.Error?.Message);
            Assert.That((string)answer.Data["note"], Does.Contain("during the bake"));
            Assert.That(scene.isDirty, Is.False);
            Assert.That(File.ReadAllText(scenePath), Does.Contain("UserWork"));

            var report = Revert("bake3");

            Assert.That(File.ReadAllText(scenePath), Does.Not.Contain("UserWork"), "The scene is as it was before the call.");
            var kept = report.ReplacedFiles?.SingleOrDefault(f => f.Path == scenePath);
            Assert.That(kept, Is.Not.Null, "The work of the user is kept.");
            Assert.That(File.ReadAllText(kept.KeptIn), Does.Contain("UserWork"));
        }

        // The user opens another scene next to it and makes it active: the scene of the bake is saved, the other one is left alone.
        [UnityTest]
        public IEnumerator The_end_of_the_bake_saves_its_own_scene_and_not_the_active_one()
        {
            SaveTinyScene();
            var baked = SceneManager.GetActiveScene();
            LightingTools.StartBake = () => true;

            _bridge.Enqueue("bake4", "bake_lighting", new JObject());
            _bridge.Update(2);
            new GameObject("WorkInBake");
            EditorSceneManager.MarkSceneDirty(baked);
            var other = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            Assert.That(EditorSceneManager.SaveScene(other, Folder + "/Other.unity"), Is.True);
            SceneManager.SetActiveScene(other);
            new GameObject("WorkInOther");
            EditorSceneManager.MarkSceneDirty(other);
            SessionState.SetString("UnityAiBridge.bake.outcome", LightBakeWatcher.Completed);
            yield return WaitFor("bake4", 20);

            var answer = _bridge.Results.Single(r => r.RequestId == "bake4");
            Assert.That(answer.Ok, Is.True, answer.Error?.Message);
            Assert.That((string)answer.Data["scene"], Is.EqualTo(baked.path));
            Assert.That(baked.isDirty, Is.False);
            Assert.That(File.ReadAllText(baked.path), Does.Contain("WorkInBake"));
            Assert.That(other.isDirty, Is.True, "The other scene is not saved.");
            Assert.That(File.ReadAllText(other.path), Does.Not.Contain("WorkInOther"));
        }

        // ----- pictures for the one who looks at them -----

        [Test]
        public void Pictures_of_a_lamp_a_2D_light_and_a_framed_camera([Values("BuiltIn", "URP", "URP2D")] string pipeline)
        {
            var folder = Environment.GetEnvironmentVariable("UAB_LIGHT_PICTURES");
            if (string.IsNullOrEmpty(folder))
            {
                Assert.Ignore("Only when UAB_LIGHT_PICTURES names a folder.");
            }

            Directory.CreateDirectory(folder);
            _pipeline = TestPipeline.Use(pipeline);
            var tag = $"{pipeline}-{PlayerSettings.colorSpace}";
            if (pipeline == "URP2D")
            {
                var texture = new Texture2D(16, 16);
                texture.SetPixels(Enumerable.Range(0, 256).Select(i => (i / 16 + i % 16) % 4 < 2 ? Color.white : new Color(0.6f, 0.6f, 0.7f)).ToArray());
                texture.Apply();
                texture.filterMode = FilterMode.Point;
                var material = new Material(Shader.Find("Universal Render Pipeline/2D/Sprite-Lit-Default"));
                for (var i = 0; i < 3; i++)
                {
                    var sprite = new GameObject("Sprite" + i).AddComponent<SpriteRenderer>();
                    sprite.sprite = Sprite.Create(texture, new Rect(0, 0, 16, 16), new Vector2(0.5f, 0.5f), 4);
                    sprite.sharedMaterial = material;
                    sprite.transform.position = new Vector3(i * 5 - 5, 0, 0);
                }

                Ok("set_light", new { type = "Global", intensity = 0.15, color = "#8080FF" }, out _);
                Ok("set_light", new { type = "Point", intensity = 1.5, range = 6, color = "#FFB060", position = new { x = -4, y = 1, z = 0 } }, out _);
                Ok("set_camera", new { background = "#101018", frame = new[] { "/Sprite0", "/Sprite1", "/Sprite2" } }, out var data);
                Assert.That((bool)data["framed"], Is.True);
                File.WriteAllBytes(Path.Combine(folder, $"light2d-{tag}.png"), Render(960, 400));
                return;
            }

            var floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
            floor.name = "Floor";
            floor.transform.localScale = new Vector3(2, 1, 2);
            for (var i = 0; i < 3; i++)
            {
                var ball = GameObject.CreatePrimitive(i == 1 ? PrimitiveType.Cube : PrimitiveType.Sphere);
                ball.name = "Thing" + i;
                ball.transform.position = new Vector3(i * 3 - 3, 0.5f, i * 2);
            }

            Ok("set_environment", new { ambient = new { color = "#101018" }, fog = new { enabled = false } }, out _);
            Ok("set_light", new { type = "Point", color = "#FFB060", intensity = 8, range = 12, shadows = "Soft", position = new { x = -1, y = 2.5, z = 0 } }, out _);
            Ok("set_camera", new { background = "#0A0A10", frame = new[] { "/Thing0", "/Thing1", "/Thing2" } }, out var framed);
            Assert.That((bool)framed["framed"], Is.True);
            File.WriteAllBytes(Path.Combine(folder, $"lamp-{tag}.png"), Render(960, 400));
        }

        // ----- helpers -----

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(LightingTools) || m.DeclaringType == typeof(CameraTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private static readonly Func<Color, Color, bool> ColorMatch = (a, b) => Mathf.Abs(a.r - b.r) < 0.01f && Mathf.Abs(a.g - b.g) < 0.01f && Mathf.Abs(a.b - b.b) < 0.01f && Mathf.Abs(a.a - b.a) < 0.01f;

        private static Color Rgb(int r, int g, int b)
        {
            return new Color(r / 255f, g / 255f, b / 255f, 1);
        }

        private static IEqualityComparer<Color> ColorComparer => new ColorCompare();

        private sealed class ColorCompare : IEqualityComparer<Color>
        {
            public bool Equals(Color a, Color b) => ColorMatch(a, b);

            public int GetHashCode(Color color) => 0;
        }

        private sealed class TupleComparer : IEqualityComparer<(float, float)>
        {
            private readonly float _tolerance;

            public TupleComparer(float tolerance) => _tolerance = tolerance;

            public bool Equals((float, float) a, (float, float) b) => Mathf.Abs(a.Item1 - b.Item1) <= _tolerance && Mathf.Abs(a.Item2 - b.Item2) <= _tolerance;

            public int GetHashCode((float, float) value) => 0;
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

        private void Fails(string tool, object args, string code, string text)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.False, $"{tool} {JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            Assert.That(result.Error.Message, Does.Contain(text));
        }

        // As undo_operation does it.
        private UndoReport Revert(string requestId)
        {
            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(requestId, false, false);
            AssetDatabase.Refresh();
            Assert.That(report.Problems, Is.Null);
            return report;
        }

        private IEnumerator WaitFor(string requestId, double seconds)
        {
            var limit = EditorApplication.timeSinceStartup + seconds;
            while (!_bridge.Results.Any(r => r.RequestId == requestId) && EditorApplication.timeSinceStartup < limit)
            {
                _bridge.Update();
                yield return null;
            }

            Assert.That(_bridge.Results.Any(r => r.RequestId == requestId), Is.True, $"No answer to {requestId} in {seconds} s.");
        }

        private static GameObject Cube(string name, Vector3 position)
        {
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.name = name;
            cube.transform.position = position;
            return cube;
        }

        // The aspect of a camera that nothing draws is that of the Game view, so the tests set the one they want.
        private Camera FrameWith(object arguments, float aspect, out JToken data)
        {
            var camera = new GameObject("Camera").AddComponent<Camera>();
            camera.aspect = aspect;
            var json = JObject.FromObject(arguments);
            json["target"] = "/Camera";
            Ok("set_camera", json, out data);
            return camera;
        }

        private static IEnumerable<Vector3> Corners(Bounds bounds)
        {
            for (var i = 0; i < 8; i++)
            {
                yield return bounds.center + Vector3.Scale(bounds.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
            }
        }

        // A scene on disk with one light that is baked and one cube that takes it. 'heavy' makes the bake long enough to be cancelled.
        private static void SaveTinyScene(bool heavy = false)
        {
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.name = "Block";
            GameObjectUtility.SetStaticEditorFlags(cube, StaticEditorFlags.ContributeGI);
            var floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
            floor.name = "Ground";
            floor.transform.position = new Vector3(0, -0.5f, 0);
            GameObjectUtility.SetStaticEditorFlags(floor, StaticEditorFlags.ContributeGI);
            var sun = new GameObject("Sun").AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.lightmapBakeType = LightmapBakeType.Baked;
            sun.transform.rotation = Quaternion.Euler(50, 30, 0);
            var scene = SceneManager.GetActiveScene();
            Assert.That(EditorSceneManager.SaveScene(scene, Folder + "/Bake.unity"), Is.True);

            var settings = new LightingSettings
            {
                lightmapper = LightingSettings.Lightmapper.ProgressiveCPU,
                lightmapResolution = heavy ? 40 : 2,
                lightmapMaxSize = heavy ? 1024 : 32,
                directSampleCount = heavy ? 4096 : 4,
                indirectSampleCount = heavy ? 4096 : 4,
                environmentSampleCount = heavy ? 4096 : 4,
                maxBounces = 1,
                filteringMode = LightingSettings.FilterMode.None,
                denoiserTypeDirect = LightingSettings.DenoiserType.None,
                denoiserTypeIndirect = LightingSettings.DenoiserType.None,
                denoiserTypeAO = LightingSettings.DenoiserType.None
            };
            AssetDatabase.CreateAsset(settings, Folder + "/Settings.lighting");
            Lightmapping.lightingSettings = settings;
            Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
        }

        // The picture of the camera that set_camera has made: the renderer takes a camera of its own, which gets the same values.
        private static byte[] Render(int width, int height)
        {
            var mine = Object.FindObjectsByType<Camera>(FindObjectsSortMode.None).Single();
            return SceneRenderer.WithCamera(camera =>
            {
                camera.transform.SetPositionAndRotation(mine.transform.position, mine.transform.rotation);
                camera.orthographic = mine.orthographic;
                camera.orthographicSize = mine.orthographicSize;
                camera.fieldOfView = mine.fieldOfView;
                camera.nearClipPlane = mine.nearClipPlane;
                camera.farClipPlane = mine.farClipPlane;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = mine.backgroundColor;
                return SceneRenderer.Render(camera, width, height);
            });
        }
    }
}
