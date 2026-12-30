using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playwarden.Editor.Journal;
using Playwarden.Editor.Objects;
using Playwarden.Editor.Tests.Dispatching;
using Playwarden.Protocol;
using Playwarden.Sdk;
using Playwarden.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Playwarden.Editor.Tests
{
    /// <summary>Effects of particles through the real dispatcher, in the Built-in Render Pipeline and in URP.</summary>
    public class ParticleToolsTests
    {
        private const string Folder = "Assets/PlaywardenParticleTests";
        private const string PrefsKey = "Playwarden.tests.particles";
        private const int Side = 128;
        private const string Create = "create_particle_effect";
        private const string Capture = "capture_particles";

        private DispatcherHarness _bridge;
        private TestPipeline _pipeline;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "PlaywardenParticleTests");
            Undo.ClearAll();
            _bridge = new DispatcherHarness(PrefsKey, Candidates(), Path.GetDirectoryName(Application.dataPath), recordChanges: true);
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            ParticleTools.AfterSimulate = null;
            _pipeline?.Dispose();
            _pipeline = null;
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        [TestCase("sparks", ParticleSystemShapeType.Cone, true)]
        [TestCase("smoke", ParticleSystemShapeType.Cone, true)]
        [TestCase("fire", ParticleSystemShapeType.Cone, true)]
        [TestCase("dust", ParticleSystemShapeType.Box, true)]
        [TestCase("explosion", ParticleSystemShapeType.Sphere, false)]
        [TestCase("magic", ParticleSystemShapeType.Circle, true)]
        [TestCase("Rain", ParticleSystemShapeType.Box, true)]
        public void Each_preset_makes_an_effect_that_sends_particles(string preset, ParticleSystemShapeType shape, bool loop)
        {
            Ok(new { name = "Effect", preset, position = new { x = 1, y = 2, z = 3 } }, out var data);

            var go = GameObject.Find("/Effect");
            var system = go.GetComponent<ParticleSystem>();
            Assert.That(go.transform.position, Is.EqualTo(new Vector3(1, 2, 3)));
            Assert.That(system.shape.shapeType, Is.EqualTo(shape));
            Assert.That(system.main.loop, Is.EqualTo(loop));
            Assert.That(go.GetComponent<ParticleSystemRenderer>().sharedMaterial, Is.EqualTo(BuiltInMaterial()));
            Assert.That((string)data["preset"], Is.EqualTo(preset.ToLowerInvariant()));
            Assert.That((bool)data["loop"], Is.EqualTo(loop));
            Assert.That((float)data["rate"], Is.EqualTo(system.emission.rateOverTime.constant));
            Assert.That((int)data["maxParticles"], Is.EqualTo(system.main.maxParticles));
            Assert.That((string)data["path"], Is.EqualTo("/Effect"));
            Assert.That(data["warnings"], Is.Null);

            // Within the shortest life of the burst of an explosion.
            system.Simulate(0.3f, true, true);
            Assert.That(system.particleCount, Is.GreaterThan(0));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.True);
        }

        [Test]
        public void Given_values_go_over_those_of_the_preset()
        {
            Ok(new { name = "Green", preset = "sparks", colors = new[] { "#00FF00", "#0000FF00" }, size = new[] { 0.5f, 1f }, rate = 5, shape = "Edge" }, out var data);

            var go = GameObject.Find("/Green");
            var system = go.GetComponent<ParticleSystem>();
            var gradient = system.colorOverLifetime.color.gradient;
            Assert.That(system.colorOverLifetime.enabled, Is.True);
            Assert.That(gradient.colorKeys.Select(k => (k.color.g, k.color.b, k.time)), Is.EqualTo(new[] { (1f, 0f, 0f), (0f, 1f, 1f) }));
            Assert.That(gradient.alphaKeys.Select(k => k.alpha), Is.EqualTo(new[] { 1f, 0f }));
            Assert.That((system.main.startSize.mode, system.main.startSize.constantMin, system.main.startSize.constantMax), Is.EqualTo((ParticleSystemCurveMode.TwoConstants, 0.5f, 1f)));
            Assert.That(system.emission.rateOverTime.constant, Is.EqualTo(5));
            Assert.That(system.shape.shapeType, Is.EqualTo(ParticleSystemShapeType.SingleSidedEdge));
            // What was not given stays as the preset has it.
            Assert.That(system.main.gravityModifier.constant, Is.EqualTo(1));
            Assert.That(go.GetComponent<ParticleSystemRenderer>().renderMode, Is.EqualTo(ParticleSystemRenderMode.Stretch));
            Assert.That(data["colors"].Values<string>(), Is.EqualTo(new[] { "#00FF00FF", "#0000FF00" }));
            Assert.That((float)data["size"]["min"], Is.EqualTo(0.5f));
            Assert.That((string)data["shape"], Is.EqualTo("edge"));

            Ok(new { name = "Plain", size = 2, lifetime = 3 }, out var plain);
            var main = GameObject.Find("/Plain").GetComponent<ParticleSystem>().main;
            Assert.That((main.startSize.mode, main.startSize.constant, main.startLifetime.constant), Is.EqualTo((ParticleSystemCurveMode.Constant, 2f, 3f)));
            Assert.That(plain["preset"], Is.Null);
            Assert.That((float)plain["rate"], Is.EqualTo(10), "As a new ParticleSystem of Unity.");
        }

        [Test]
        public void Every_value_goes_over_the_preset()
        {
            Ok(
                new
                {
                    name = "Smoke", preset = "smoke", duration = 3f, loop = false, rate = 7, burst = 4, lifetime = new[] { 1f, 2f },
                    speed = 0, size = 0.25f, gravity = 0.5f, maxParticles = 77
                },
                out var data);

            var main = GameObject.Find("/Smoke").GetComponent<ParticleSystem>().main;
            var system = GameObject.Find("/Smoke").GetComponent<ParticleSystem>();
            Assert.That((main.duration, main.loop, main.maxParticles), Is.EqualTo((3f, false, 77)));
            Assert.That((main.startLifetime.constantMin, main.startLifetime.constantMax), Is.EqualTo((1f, 2f)));
            Assert.That((main.startSpeed.mode, main.startSpeed.constant), Is.EqualTo((ParticleSystemCurveMode.Constant, 0f)));
            Assert.That((main.startSize.constant, main.gravityModifier.constant), Is.EqualTo((0.25f, 0.5f)));
            Assert.That(system.emission.rateOverTime.constant, Is.EqualTo(7));
            Assert.That(system.emission.GetBurst(0).count.constant, Is.EqualTo(4));
            Assert.That(((float)data["duration"], (bool)data["loop"], (int)data["burst"], (int)data["maxParticles"]), Is.EqualTo((3f, false, 4, 77)));
            Assert.That(((float)data["lifetime"]["min"], (float)data["lifetime"]["max"], (float)data["speed"]["max"]), Is.EqualTo((1f, 2f, 0f)));
        }

        [Test]
        public void Dust_lies_flat_on_the_ground()
        {
            Ok(new { name = "Dust", preset = "dust" }, out _);

            var system = GameObject.Find("/Dust").GetComponent<ParticleSystem>();
            system.Simulate(5, true, true);
            var particles = new ParticleSystem.Particle[system.particleCount];
            Assert.That(system.GetParticles(particles), Is.GreaterThan(5));
            var spread = new Vector3(
                particles.Max(p => p.position.x) - particles.Min(p => p.position.x),
                particles.Max(p => p.position.y) - particles.Min(p => p.position.y),
                particles.Max(p => p.position.z) - particles.Min(p => p.position.z));
            Assert.That(spread.y, Is.LessThan(Math.Max(spread.x, spread.z)), spread.ToString());
        }

        [Test]
        public void A_cone_sends_particles_up_and_rain_falls()
        {
            Ok(new { name = "Fire", preset = "fire", gravity = 0 }, out _);
            Ok(new { name = "Rain", preset = "rain", position = new { x = 20, y = 10, z = 0 } }, out _);

            Assert.That(MeanHeight("/Fire", 0.5f), Is.GreaterThan(0.15f));
            Assert.That(MeanHeight("/Rain", 0.5f), Is.LessThan(-1));
        }

        [Test]
        public void Wrong_values_create_nothing()
        {
            Assert.That(Fails(new { name = "E", preset = "snow" }, "no preset 'snow'").Hint, Does.Contain("sparks").And.Contain("rain"));
            Fails(new { name = "E", shape = "star" }, "no shape 'star'");
            Fails(new { name = "E", shape = "2" }, "no shape '2'");
            Fails(new { name = "E", shape = "cone, sphere" }, "no shape 'cone, sphere'");            Fails(new { name = "E", colors = new string[0] }, "'colors'");
            Fails(new { name = "E", colors = Enumerable.Repeat("#FFFFFF", 9).ToArray() }, "'colors'");
            Fails(new { name = "E", colors = "#FFFFFF" }, "'colors'");
            Fails(new { name = "E", colors = new[] { "#FFFFFF", "pink" } }, "colors[1]");
            Fails(new { name = "E", size = new[] { 2, 1 } }, "'size'");
            Fails(new { name = "E", size = new[] { 1, 2, 3 } }, "'size'");
            Fails(new { name = "E", lifetime = 0 }, "'lifetime'");
            Fails(new { name = "E", speed = -1 }, "'speed'");
            Fails(new { name = "E", duration = 0.01f }, "'duration'");
            Fails(new { name = "E", maxParticles = 0 }, "'maxParticles'");
            Fails(new { name = "E", gravity = 200 }, "'gravity'");
            Fails(new { name = "E", preset = "sparks", rate = 0 }, "sends no particles");
            Fails(new { name = " " }, "'name'");
            Fails(new { name = "E", parent = "/Nothing" }, "", ErrorCodes.ObjectNotFound);

            Assert.That(SceneManager.GetActiveScene().rootCount, Is.Zero);
        }

        [Test]
        public void Too_few_places_for_the_particles_are_warned_of()
        {
            Ok(new { name = "Boom", preset = "explosion", burst = 500 }, out var data);

            Assert.That((string)data["warnings"].Single(), Does.Contain("'maxParticles' (100)"));
        }

        [Test]
        public void A_dry_run_tells_the_values_and_leaves_nothing()
        {
            _bridge.Enqueue("dry", "create_particle_effect", JObject.FromObject(new { name = "Fire", preset = "fire" }), dryRun: true);
            _bridge.Update(3);

            var result = _bridge.Results.Single();
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            Assert.That(result.DryRun, Is.True);
            Assert.That((string)result.Data["preset"], Is.EqualTo("fire"));
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.Zero);
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
        }

        [Test]
        public void One_undo_removes_the_effect()
        {
            new GameObject("Car");
            var id = Ok(new { name = "Sparks", preset = "sparks", parent = "/Car", position = new { x = 0, y = 1, z = 0 } }, out var data);
            Assert.That((string)data["path"], Is.EqualTo("/Car/Sparks"));

            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(id, false, false);

            Assert.That(report.Problems, Is.Null);
            Assert.That(GameObject.Find("/Car").transform.childCount, Is.Zero);
            Assert.That(Object.FindObjectsByType<ParticleSystem>(FindObjectsSortMode.None), Is.Empty);
        }

        [Test]
        public void A_prefab_made_from_the_effect_keeps_its_material()
        {
            Ok(new { name = "Sparks", preset = "sparks" }, out _);
            var path = Folder + "/Sparks.prefab";
            PrefabUtility.SaveAsPrefabAsset(GameObject.Find("/Sparks"), path);
            Object.DestroyImmediate(GameObject.Find("/Sparks"));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);

            var material = AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponent<ParticleSystemRenderer>().sharedMaterial;
            Assert.That(material, Is.EqualTo(BuiltInMaterial()));
            Assert.That(EditorUtility.IsPersistent(material), Is.True);
        }

        [TestCase("BuiltIn")]
        [TestCase("URP")]
        [TestCase("URP2D")]
        public void Sparks_are_seen_in_the_pipeline_and_not_magenta(string pipelineName)
        {
            _pipeline = TestPipeline.Use(pipelineName);
            var expected = pipelineName == "URP2D"
                ? AssetDatabase.LoadAssetAtPath<Material>("Packages/com.unity.render-pipelines.universal/Runtime/Materials/ParticlesUnlit.mat")
                : _pipeline != null ? _pipeline.Asset.defaultParticleMaterial : BuiltInMaterial();
            Assert.That(expected, Is.Not.Null);
            Assert.That(PipelineInfo.Current().ParticleObjection(expected.shader), Is.Null);

            Ok(new { name = "Sparks", preset = "sparks" }, out var data);

            var go = GameObject.Find("/Sparks");
            Assert.That(go.GetComponent<ParticleSystemRenderer>().sharedMaterial, Is.EqualTo(expected));
            Assert.That((string)data["shader"], Is.EqualTo(expected.shader.name));
            go.GetComponent<ParticleSystem>().Simulate(0.4f, true, true);
            var (lit, magenta) = Look(go);
            Assert.That(magenta, Is.Zero);
            Assert.That(lit, Is.GreaterThan(10), "The sparks are seen.");
        }

        [TestCase("BuiltIn", -90f)]
        [TestCase("URP2D", 0f)]
        public void A_circle_faces_the_camera_only_in_a_2D_project(string pipelineName, float angle)
        {
            _pipeline = TestPipeline.Use(pipelineName);

            Ok(new { name = "Ring", rate = 10, shape = "circle" }, out _);

            Assert.That(GameObject.Find("/Ring").GetComponent<ParticleSystem>().shape.rotation.x, Is.EqualTo(angle).Within(0.01f));
        }

        [Test]
        public void Only_a_shader_for_particles_of_the_pipeline_is_accepted()
        {
            var builtIn = PipelineInfo.Current();
            Assert.That(builtIn.ParticleObjection(Shader.Find("Standard")), Does.Contain("not one for particles"));
            Assert.That(builtIn.ParticleObjection(BuiltInMaterial().shader), Is.Null);

            _pipeline = TestPipeline.Use("URP");
            Assert.That(PipelineInfo.Current().ParticleObjection(Shader.Find("Standard")), Does.Contain("magenta"));
            Assert.That(PipelineInfo.Current().ParticleObjection(_pipeline.Asset.defaultParticleMaterial.shader), Is.Null);
        }

        [Test]
        public void The_tool_is_for_edit_mode_and_can_be_tried()
        {
            var tool = Candidates().Single(c => c.Item2.Name == "create_particle_effect").Item2;

            Assert.That((tool.Modes, tool.Access, tool.SupportsDryRun, tool.Category), Is.EqualTo((ToolModes.Edit, AccessLevel.SceneWrite, true, "Rendering")));
        }

        [Test]
        public void Three_moments_give_three_pictures_with_more_and_more_particles()
        {
            Ok(new { name = "Stream", rate = 50, lifetime = 5, speed = 1, colors = new[] { "#FFFFFF" } }, out _);
            var result = Call(new { target = "/Stream", times = new[] { 0.2f, 0.6f, 1.2f } }, Capture);

            Assert.That(result.Ok, Is.True, result.Error?.Message);
            var data = result.Data;
            var counts = data["moments"].Select(m => (int)m["particles"]).ToList();
            Assert.That(data["moments"].Select(m => (float)m["time"]), Is.EqualTo(new[] { 0.2f, 0.6f, 1.2f }));
            Assert.That(counts[0], Is.GreaterThan(0));
            Assert.That(counts[1], Is.GreaterThan(counts[0]));
            Assert.That(counts[2], Is.GreaterThan(counts[1]));
            Assert.That(((int)data["columns"], (int)data["rows"], (int)data["systems"]), Is.EqualTo((2, 2, 1)));
            Assert.That(data["camera"], Is.Null);
            Assert.That(data["note"], Is.Null);

            var picture = Picture(result);
            try
            {
                Assert.That((picture.width, picture.height), Is.EqualTo(((int)data["width"], (int)data["height"])));
                var tileWidth = picture.width / 2;
                var tileHeight = picture.height / 2;
                // Three pictures in reading order, the fourth place empty; each picture has white particles.
                Assert.That(Bright(picture, 0, tileHeight, tileWidth, tileHeight), Is.GreaterThan(10), "#1");
                Assert.That(Bright(picture, tileWidth, tileHeight, tileWidth, tileHeight), Is.GreaterThan(Bright(picture, 0, tileHeight, tileWidth, tileHeight)), "#2");
                Assert.That(Bright(picture, 0, 0, tileWidth, tileHeight), Is.GreaterThan(10), "#3");
                Assert.That(Bright(picture, tileWidth, 0, tileWidth, tileHeight), Is.Zero, "No fourth picture.");
            }
            finally
            {
                Object.DestroyImmediate(picture);
            }
        }

        [Test]
        public void The_default_moments_are_three()
        {
            Ok(new { name = "Sparks", preset = "sparks" }, out _);

            Ok(new { target = "/Sparks" }, out var data, Capture);

            Assert.That(data["moments"].Select(m => (float)m["time"]), Is.EqualTo(new[] { 0.1f, 0.5f, 1f }));
        }

        [Test]
        public void The_effect_the_scene_and_undo_stay_as_they_were()
        {
            Ok(new { name = "Fire", preset = "fire" }, out _);
            var system = GameObject.Find("/Fire").GetComponent<ParticleSystem>();
            system.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            system.useAutoRandomSeed = false;
            system.randomSeed = 1234;
            system.useAutoRandomSeed = true;
            var playing = system.isPlaying;
            var scene = SceneManager.GetActiveScene();
            Assert.That(EditorSceneManager.SaveScene(scene, Folder + "/Scene.unity"), Is.True);
            var undoGroup = Undo.GetCurrentGroup();
            var previews = EditorSceneManager.previewSceneCount;
            var systems = Resources.FindObjectsOfTypeAll<ParticleSystem>().Length;

            Ok(new { target = "/Fire", times = new[] { 0.5f, 2f } }, out _, Capture);

            Assert.That(system.useAutoRandomSeed, Is.True);
            Assert.That(system.randomSeed, Is.EqualTo(1234u));
            Assert.That(system.isPlaying, Is.EqualTo(playing));
            Assert.That(system.particleCount, Is.Zero);
            Assert.That(scene.isDirty, Is.False, "The scene is not marked as changed.");
            Assert.That(Undo.GetCurrentGroup(), Is.EqualTo(undoGroup), "No step of the undo.");
            Assert.That(EditorSceneManager.previewSceneCount, Is.EqualTo(previews), "The scene of the copy is closed.");
            Assert.That(Resources.FindObjectsOfTypeAll<ParticleSystem>().Length, Is.EqualTo(systems), "The copy is gone.");
        }

        [Test]
        public void A_failure_in_the_middle_leaves_nothing_behind()
        {
            Ok(new { name = "Fire", preset = "fire" }, out _);
            var system = GameObject.Find("/Fire").GetComponent<ParticleSystem>();
            var scene = SceneManager.GetActiveScene();
            Assert.That(EditorSceneManager.SaveScene(scene, Folder + "/Scene.unity"), Is.True);
            var seed = system.randomSeed;
            var undoGroup = Undo.GetCurrentGroup();
            var previews = EditorSceneManager.previewSceneCount;
            var systems = Resources.FindObjectsOfTypeAll<ParticleSystem>().Length;
            var moments = new List<int>();
            ParticleTools.AfterSimulate = i =>
            {
                moments.Add(i);
                if (i == 1)
                {
                    throw new InvalidOperationException("Test failure.");
                }
            };

            LogAssert.Expect(LogType.Error, new Regex("Tool 'capture_particles' failed"));
            var result = Call(new { target = "/Fire", times = new[] { 0.5f, 1f, 2f } }, Capture);

            Assert.That(result.Ok, Is.False);
            Assert.That(moments, Is.EqualTo(new[] { 0, 1 }));
            Assert.That(system.randomSeed, Is.EqualTo(seed));
            Assert.That(system.isPlaying, Is.False);
            Assert.That(scene.isDirty, Is.False);
            Assert.That(Undo.GetCurrentGroup(), Is.EqualTo(undoGroup));
            Assert.That(EditorSceneManager.previewSceneCount, Is.EqualTo(previews));
            Assert.That(Resources.FindObjectsOfTypeAll<ParticleSystem>().Length, Is.EqualTo(systems));
        }

        [Test]
        public void A_sub_emitter_of_the_copy_is_the_copy_of_the_child()
        {
            Ok(new { name = "Rocket", rate = 20, lifetime = 1 }, out _);
            Ok(new { name = "Trail", parent = "/Rocket", rate = 0, burst = 3, lifetime = 0.5f }, out _);
            var rocket = GameObject.Find("/Rocket").GetComponent<ParticleSystem>();
            var trail = GameObject.Find("/Rocket/Trail").GetComponent<ParticleSystem>();
            var sub = rocket.subEmitters;
            sub.enabled = true;
            sub.AddSubEmitter(trail, ParticleSystemSubEmitterType.Birth, ParticleSystemSubEmitterProperties.InheritNothing);

            Ok(new { target = "/Rocket", times = new[] { 0.5f } }, out var data, Capture);

            Assert.That((int)data["systems"], Is.EqualTo(2));
            Assert.That((int)data["moments"][0]["particles"], Is.GreaterThan(15), "The parent and the sub-emitter of the copy send particles.");
            Assert.That(data["note"], Is.Null);
            Assert.That(rocket.subEmitters.GetSubEmitterSystem(0), Is.SameAs(trail));
            Assert.That(trail.particleCount, Is.Zero, "The child in the scene is not simulated.");
        }

        [Test]
        public void A_camera_of_the_scene_gives_its_view()
        {
            Ok(new { name = "Ball", rate = 50, lifetime = 5, speed = 1, size = 0.5f, colors = new[] { "#FFFFFF" } }, out _);
            var go = new GameObject("View", typeof(Camera));
            go.transform.SetPositionAndRotation(new Vector3(0, 1, -6), Quaternion.identity);
            var view = go.GetComponent<Camera>();
            view.clearFlags = CameraClearFlags.SolidColor;
            view.backgroundColor = Color.black;
            view.aspect = 1;

            var result = Call(new { target = "/Ball", times = new[] { 0.5f }, camera = "/View", maxSize = 128 }, Capture);

            Assert.That(result.Ok, Is.True, result.Error?.Message);
            Assert.That((string)result.Data["camera"], Is.EqualTo("View"));
            var picture = Picture(result);
            try
            {
                Assert.That(Bright(picture, 0, 0, picture.width, picture.height), Is.GreaterThan(5));
            }
            finally
            {
                Object.DestroyImmediate(picture);
            }

            // Turned away, the camera sees no sparks.
            go.transform.rotation = Quaternion.Euler(0, 180, 0);
            result = Call(new { target = "/Ball", times = new[] { 0.5f }, camera = "/View", maxSize = 128 }, Capture);
            picture = Picture(result);
            try
            {
                Assert.That(Bright(picture, 0, 0, picture.width, picture.height), Is.LessThan(5));
            }
            finally
            {
                Object.DestroyImmediate(picture);
            }
        }

        [TestCase("BuiltIn")]
        [TestCase("URP")]
        public void The_pictures_show_the_particles_in_the_pipeline(string pipelineName)
        {
            _pipeline = TestPipeline.Use(pipelineName);
            Ok(new { name = "Sparks", preset = "sparks" }, out _);
            // The same sparks at every run: the seed of a new effect is random, and a few small sparks may come out too few pixels.
            var system = GameObject.Find("/Sparks").GetComponent<ParticleSystem>();
            system.useAutoRandomSeed = false;
            system.randomSeed = 7;

            var result = Call(new { target = "/Sparks", times = new[] { 0.4f }, maxSize = 512 }, Capture);

            Assert.That(result.Ok, Is.True, result.Error?.Message);
            var picture = Picture(result);
            try
            {
                var pixels = picture.GetPixels32();
                Assert.That(pixels.Count(p => p.r > 200 && p.b > 200 && p.g < 60), Is.Zero, "Not magenta.");
                Assert.That(pixels.Count(p => p.r > 150 && p.r > p.b + 60), Is.GreaterThan(5), "The orange sparks are seen.");
            }
            finally
            {
                Object.DestroyImmediate(picture);
            }
        }

        [Test]
        public void Wrong_targets_and_moments_are_refused()
        {
            new GameObject("Empty");
            Ok(new { name = "Sparks", preset = "sparks" }, out _);

            Assert.That(Fails(new { target = "/Empty" }, "has no ParticleSystem", tool: Capture).Hint, Does.Contain("create_particle_effect"));
            Fails(new { target = "/Nothing" }, "", ErrorCodes.ObjectNotFound, Capture);
            Fails(new { target = "/Sparks", times = Enumerable.Repeat(1f, 10).ToArray() }, "at most 9", tool: Capture);
            Fails(new { target = "/Sparks", times = new[] { -1f } }, "outside of 0 to 60", tool: Capture);
            Fails(new { target = "/Sparks", times = new[] { 61f } }, "outside of 0 to 60", tool: Capture);
            Fails(new { target = "/Sparks", maxSize = 10 }, "'maxSize'", tool: Capture);
            Fails(new { target = "/Sparks", camera = "/Empty" }, "has no camera", tool: Capture);
        }

        [Test]
        public void The_capture_is_read_only_and_for_edit_mode()
        {
            var tool = Candidates().Single(c => c.Item2.Name == Capture).Item2;

            Assert.That((tool.Modes, tool.Access, tool.SupportsDryRun, tool.Category), Is.EqualTo((ToolModes.Edit, AccessLevel.ReadOnly, false, "Rendering")));
        }

        // ----- the place of the copy -----

        [TestCase(true)]
        [TestCase(false)]
        public void A_scaled_parent_does_not_grow_an_effect_that_takes_only_its_own_scale(bool sceneCamera)
        {
            Ok(new { name = "Cloud", rate = 40, lifetime = 5, speed = 0, size = 0.3f, colors = new[] { "#FFFFFF" } }, out _);
            // The same places of the particles each time: how many of them overlap changes the count of bright pixels.
            var seeded = GameObject.Find("/Cloud").GetComponent<ParticleSystem>();
            seeded.useAutoRandomSeed = false;
            seeded.randomSeed = 1;
            var view = sceneCamera ? BlackCamera(new Vector3(0, 0, -10)) : null;
            var alone = BrightOf("/Cloud", view);

            var parent = new GameObject("Big").transform;
            parent.localScale = Vector3.one * 10;
            var effect = GameObject.Find("/Cloud").transform;
            effect.SetParent(parent, false);

            var below = BrightOf("/Big/Cloud", view);

            Assert.That(alone, Is.GreaterThan(50));
            Assert.That(below, Is.InRange(alone * 0.8f, alone * 1.2f), "As in the game: the scaling mode 'Local' leaves the scale of parents out.");

            var main = effect.GetComponent<ParticleSystem>().main;
            main.scalingMode = ParticleSystemScalingMode.Hierarchy;
            if (sceneCamera)
            {
                Assert.That(BrightOf("/Big/Cloud", view), Is.GreaterThan(alone * 3), "The scaling mode 'Hierarchy' takes it in.");
            }
        }

        [Test]
        public void An_effect_under_a_moved_and_turned_parent_is_shown_where_it_is()
        {
            var parent = new GameObject("Car").transform;
            parent.SetPositionAndRotation(new Vector3(30, 5, 0), Quaternion.Euler(0, 90, 0));
            Ok(new { name = "Puff", parent = "/Car", rate = 40, lifetime = 5, speed = 0, size = 0.3f, colors = new[] { "#FFFFFF" } }, out _);
            var there = BlackCamera(new Vector3(30, 5, -10));

            Assert.That(BrightOf("/Car/Puff", there), Is.GreaterThan(50), "Local space.");
            var main = GameObject.Find("/Car/Puff").GetComponent<ParticleSystem>().main;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            Assert.That(BrightOf("/Car/Puff", there), Is.GreaterThan(50), "World space.");

            there.transform.position = new Vector3(0, 0, -10);
            Assert.That(BrightOf("/Car/Puff", there), Is.LessThan(5), "Nothing at the origin.");
        }

        [Test]
        public void References_to_objects_outside_of_the_effect_are_left_out_and_told()
        {
            Ok(new { name = "Rocket", rate = 20, lifetime = 1 }, out _);
            Ok(new { name = "Far", rate = 0, burst = 3, lifetime = 1 }, out _);
            var rocket = GameObject.Find("/Rocket").GetComponent<ParticleSystem>();
            var far = GameObject.Find("/Far").GetComponent<ParticleSystem>();
            var sub = rocket.subEmitters;
            sub.enabled = true;
            sub.AddSubEmitter(far, ParticleSystemSubEmitterType.Birth, ParticleSystemSubEmitterProperties.InheritNothing);

            Ok(new { target = "/Rocket", times = new[] { 0.5f } }, out var data, Capture);

            Assert.That((int)data["systems"], Is.EqualTo(1));
            Assert.That((string)data["note"], Does.StartWith("1 references"));
            Assert.That(far.particleCount, Is.Zero, "The system outside is not simulated.");
            Assert.That(rocket.subEmitters.GetSubEmitterSystem(0), Is.SameAs(far), "The effect keeps its reference.");
        }

        [Test]
        public void Systems_of_children_are_shown_however_the_tree_is_made()
        {
            // No ParticleSystem on the root nor between the two systems, and all of it below an inactive object.
            var off = new GameObject("Off");
            var root = new GameObject("Root").transform;
            root.SetParent(off.transform);
            Ok(new { name = "Outer", parent = "/Off/Root", rate = 20, lifetime = 5 }, out _);
            var middle = new GameObject("Middle").transform;
            middle.SetParent(root.Find("Outer"), false);
            Ok(new { name = "Inner", parent = "/Off/Root/Outer/Middle", rate = 20, lifetime = 5 }, out _);
            off.SetActive(false);
            root.gameObject.SetActive(false);

            var result = Call(new { target = Id(root.gameObject), times = new[] { 1f } }, Capture);

            Assert.That(result.Ok, Is.True, result.Error?.Message);
            Assert.That((int)result.Data["systems"], Is.EqualTo(2));
            Assert.That((int)result.Data["moments"][0]["particles"], Is.InRange(36, 42), "Both send their 20.");
            Assert.That(root.gameObject.activeSelf, Is.False);
        }

        [Test]
        public void An_inactive_child_of_the_effect_sends_nothing()
        {
            Ok(new { name = "Outer", rate = 20, lifetime = 5 }, out _);
            Ok(new { name = "Inner", parent = "/Outer", rate = 20, lifetime = 5 }, out _);
            GameObject.Find("/Outer/Inner").SetActive(false);

            Ok(new { target = "/Outer", times = new[] { 1f } }, out var data, Capture);

            Assert.That((int)data["moments"][0]["particles"], Is.InRange(18, 21));
        }

        [Test]
        public void An_effect_in_the_middle_of_its_run_keeps_its_particles_and_time()
        {
            Ok(new { name = "Fire", preset = "fire" }, out _);
            var system = GameObject.Find("/Fire").GetComponent<ParticleSystem>();
            system.Simulate(1, true, true);
            var (count, time, paused) = (system.particleCount, system.time, system.isPaused);
            Assert.That(count, Is.GreaterThan(0));

            Ok(new { target = "/Fire", times = new[] { 0.2f, 1.7f } }, out _, Capture);

            Assert.That((system.particleCount, system.time, system.isPaused), Is.EqualTo((count, time, paused)));
        }

        [Test]
        public void Moments_without_particles_are_told()
        {
            Ok(new { name = "Slow", rate = 1 }, out _);

            Ok(new { target = "/Slow", times = new[] { 0f } }, out var data, Capture);

            Assert.That((int)data["moments"][0]["particles"], Is.Zero);
            Assert.That((string)data["note"], Does.StartWith("No particle is alive"));
        }

        [Test]
        public void No_moments_are_the_default_ones_and_the_limits_are_accepted()
        {
            Ok(new { name = "Sparks", preset = "sparks" }, out _);

            Ok(new { target = "/Sparks", times = new float[0] }, out var none, Capture);
            Ok(new { target = "/Sparks", times = new[] { 0f, 60f }, maxSize = 128 }, out var ends, Capture);

            Assert.That(none["moments"].Select(m => (float)m["time"]), Is.EqualTo(new[] { 0.1f, 0.5f, 1f }));
            Assert.That(ends["moments"].Select(m => (float)m["time"]), Is.EqualTo(new[] { 0f, 60f }));
        }

        [Test]
        public void An_asset_of_a_prefab_is_not_captured_but_an_object_in_prefab_mode_is()
        {
            Ok(new { name = "Sparks", preset = "sparks" }, out _);
            var path = Folder + "/Sparks.prefab";
            PrefabUtility.SaveAsPrefabAsset(GameObject.Find("/Sparks"), path);

            Fails(new { target = path }, "is an asset", tool: Capture);

            var stage = PrefabStageUtility.OpenPrefab(path);
            try
            {
                Ok(new { target = Id(stage.prefabContentsRoot), times = new[] { 0.4f } }, out var data, Capture);
                Assert.That((int)data["moments"][0]["particles"], Is.GreaterThan(0));
            }
            finally
            {
                StageUtility.GoToMainStage();
            }
        }

        // ----- create -----

        [Test]
        public void The_position_is_a_world_one_and_without_it_the_effect_is_at_its_parent()
        {
            var car = new GameObject("Car").transform;
            car.SetPositionAndRotation(new Vector3(10, 0, 0), Quaternion.Euler(0, 90, 0));
            car.localScale = Vector3.one * 2;

            Ok(new { name = "Set", parent = "/Car", position = new { x = 1, y = 2, z = 3 } }, out _);
            Ok(new { name = "Left", parent = "/Car" }, out _);

            Assert.That(Vector3.Distance(car.Find("Set").position, new Vector3(1, 2, 3)), Is.LessThan(0.001f));
            Assert.That(car.Find("Left").localPosition, Is.EqualTo(Vector3.zero));
        }

        [Test]
        public void An_effect_in_a_prefab_file_leaves_the_scene_alone_and_can_be_undone()
        {
            var path = EmptyPrefab();
            var bytes = File.ReadAllBytes(path);

            // A dry run is an undo, and it does not reach a prefab file.
            _bridge.Enqueue("dry", Create, JObject.FromObject(new { name = "Dust", preset = "dust", parent = path + "#/Car" }), dryRun: true);
            _bridge.Update(3);
            Assert.That(_bridge.Results.Single().Error?.Message, Does.Contain("A dry run works only with objects of open scenes"));
            Fails(new { name = "Dust", size = 0, parent = path + "#/Car" }, "'size'");
            _bridge.Policy.SetLevel(AccessLevel.AssetWrite, false);
            try
            {
                var refused = Call(new { name = "Dust", parent = path + "#/Car" });
                Assert.That(refused.Ok, Is.False, "A change of a prefab file needs the right to change assets.");
            }
            finally
            {
                _bridge.Policy.SetLevel(AccessLevel.AssetWrite, true);
            }

            Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes), "Neither a dry run nor a refusal writes the file.");

            var id = Ok(new { name = "Dust", preset = "dust", parent = path + "#/Car" }, out var data);

            var saved = AssetDatabase.LoadAssetAtPath<GameObject>(path).transform.Find("Dust");
            Assert.That(saved.GetComponent<ParticleSystem>().shape.shapeType, Is.EqualTo(ParticleSystemShapeType.Box));
            Assert.That(saved.GetComponent<ParticleSystemRenderer>().sharedMaterial, Is.EqualTo(BuiltInMaterial()));
            Assert.That((string)data["object"]["id"], Does.StartWith(path + "#"));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.Zero);

            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(id, false, false);
            AssetDatabase.Refresh();

            Assert.That(report.Problems, Is.Null);
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(path).transform.childCount, Is.Zero);
        }

        [Test]
        public void A_stream_of_more_particles_than_places_is_warned_of()
        {
            Ok(new { name = "Full", rate = 100, lifetime = 5, maxParticles = 10 }, out var data);
            Ok(new { name = "Fits", rate = 2, lifetime = 5, maxParticles = 10 }, out var fits);

            Assert.That((string)data["warnings"].Single(), Does.Contain("fewer than 'rate'"));
            Assert.That(fits["warnings"], Is.Null);
        }

        [TestCase("sparks", true, 0.5f, true, 0)]
        [TestCase("smoke", true, 3f, false, 0)]
        [TestCase("fire", true, 0.2f, false, 0)]
        [TestCase("dust", false, 1f, false, 0)]
        [TestCase("explosion", true, 1.5f, false, 60)]
        [TestCase("magic", true, 0.3f, false, 0)]
        [TestCase("rain", true, 1f, true, 0)]
        public void A_preset_has_its_own_modules(string preset, bool world, float endSize, bool stretched, int burst)
        {
            Ok(new { name = "Effect", preset }, out _);

            var system = GameObject.Find("/Effect").GetComponent<ParticleSystem>();
            var renderer = system.GetComponent<ParticleSystemRenderer>();
            Assert.That(system.main.simulationSpace, Is.EqualTo(world ? ParticleSystemSimulationSpace.World : ParticleSystemSimulationSpace.Local));
            Assert.That(system.sizeOverLifetime.enabled, Is.EqualTo(!Mathf.Approximately(endSize, 1)));
            if (system.sizeOverLifetime.enabled)
            {
                Assert.That(system.sizeOverLifetime.size.curve.Evaluate(1), Is.EqualTo(endSize).Within(0.001f));
            }

            Assert.That(renderer.renderMode, Is.EqualTo(stretched ? ParticleSystemRenderMode.Stretch : ParticleSystemRenderMode.Billboard));
            var turned = preset == "smoke" || preset == "fire" || preset == "dust" || preset == "explosion";
            Assert.That(system.main.startRotation.mode, Is.EqualTo(turned ? ParticleSystemCurveMode.TwoConstants : ParticleSystemCurveMode.Constant));
            Assert.That(system.emission.burstCount == 0 ? 0 : (int)system.emission.GetBurst(0).count.constant, Is.EqualTo(burst));
        }

        [Test]
        public void A_value_given_once_does_not_stay_in_the_preset()
        {
            Ok(new { name = "First", preset = "sparks", colors = new[] { "#00FF00" }, rate = 1 }, out _);

            Ok(new { name = "Second", preset = "sparks" }, out var data);

            Assert.That((float)data["rate"], Is.EqualTo(40));
            Assert.That(data["colors"].Values<string>().First(), Is.EqualTo("#FFF4C0FF"));
        }

        [Test]
        public void Values_at_and_beyond_the_limits()
        {
            Ok(new { name = "Least", duration = 0.05f, maxParticles = 1, gravity = -100, speed = 0 }, out _);
            Ok(new { name = "Most", duration = 1000, maxParticles = 100000, gravity = 100, lifetime = 1000, colors = new[] { new { r = 1, g = 0.5f, b = 0, a = 1 } } }, out var most);

            Assert.That(most["colors"].Values<string>().Single(), Is.EqualTo("#FF8000FF"));
            Fails(new { name = "E", duration = 1001 }, "'duration'");
            Fails(new { name = "E", rate = -1 }, "'rate'");
            Fails(new { name = "E", burst = 100001 }, "'burst'");
            Fails(new { name = "E", maxParticles = 100001 }, "'maxParticles'");
            Fails(new { name = "E", lifetime = 1001 }, "'lifetime'");
            Fails(new { name = "E", size = "big" }, "'size'");
        }

        [Test]
        public void A_missing_unfit_or_broken_material_is_refused()
        {
            var pipeline = PipelineInfo.Current();

            var none = Assert.Throws<ToolException>(() => pipeline.RequireParticleMaterial(null));
            var material = new Material(Shader.Find("Standard"));
            try
            {
                var unfit = Assert.Throws<ToolException>(() => pipeline.RequireParticleMaterial(material));
                Assert.That((unfit.Code, none.Code), Is.EqualTo((ToolErrorCodes.WrongPipelineShader, ToolErrorCodes.WrongPipelineShader)));
                Assert.That(unfit.Message, Does.Contain("not one for particles"));
                Assert.That(none.Message, Does.Contain("no default material"));
            }
            finally
            {
                Object.DestroyImmediate(material);
            }

            var path = Folder + "/BrokenParticles.shader";
            File.WriteAllText(path, "Shader \"Tests/BrokenParticles\" { SubShader { Pass { Nonsense } } }");
            LogAssert.ignoreFailingMessages = true;
            try
            {
                AssetDatabase.ImportAsset(path);
                var shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
                Assert.That(pipeline.ParticleObjection(shader), Does.Contain("does not compile"));
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }
        }

        // ----- helpers -----

        private static string Id(Object target)
        {
            return new ObjectResolver(EditorSession.Id).GetId(target);
        }

        private static string EmptyPrefab()
        {
            const string path = Folder + "/Car.prefab";
            var car = new GameObject("Car");
            PrefabUtility.SaveAsPrefabAsset(car, path);
            Object.DestroyImmediate(car);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            return path;
        }

        private static Camera BlackCamera(Vector3 position)
        {
            var camera = new GameObject("View", typeof(Camera)).GetComponent<Camera>();
            camera.transform.position = position;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = Color.black;
            camera.aspect = 1;
            return camera;
        }

        // The bright pixels of one moment, through the camera of the scene or the temporary one.
        private int BrightOf(string target, Camera view)
        {
            var result = Call(new { target, times = new[] { 2f }, camera = view != null ? "/" + view.name : null, maxSize = 256 }, Capture);
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            var picture = Picture(result);
            try
            {
                return Bright(picture, 0, 0, picture.width, picture.height);
            }
            finally
            {
                Object.DestroyImmediate(picture);
            }
        }


        private static Texture2D Picture(ResultMessage result)
        {
            Assert.That(result.Images, Is.Not.Null.And.Count.EqualTo(1));
            var texture = new Texture2D(2, 2);
            Assert.That(texture.LoadImage(Convert.FromBase64String(result.Images[0].Base64)), Is.True);
            return texture;
        }

        // Bright pixels in a part of the picture, whose rows go from the bottom up. The labels of the grid are left out: they are in the top left corner.
        private static int Bright(Texture2D picture, int x, int y, int width, int height)
        {
            var pixels = picture.GetPixels32();
            var count = 0;
            for (var row = y; row < y + height - 40; row++)
            {
                for (var column = x; column < x + width; column++)
                {
                    var p = pixels[row * picture.width + column];
                    if (p.r + p.g + p.b > 450)
                    {
                        count++;
                    }
                }
            }

            return count;
        }

        internal static List<(MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(ParticleTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private static Material BuiltInMaterial()
        {
            return AssetDatabase.GetBuiltinExtraResource<Material>("Default-ParticleSystem.mat");
        }

        // The height of the particles above the object after some time.
        private static float MeanHeight(string path, float seconds)
        {
            var go = GameObject.Find(path);
            var system = go.GetComponent<ParticleSystem>();
            system.Simulate(seconds, true, true);
            var particles = new ParticleSystem.Particle[system.particleCount];
            Assert.That(system.GetParticles(particles), Is.GreaterThan(0));
            return particles.Average(p => p.position.y) - go.transform.position.y;
        }

        // Pixels that are not the black background, and magenta ones, of a picture of the object alone.
        private static (int Lit, int Magenta) Look(GameObject go)
        {
            return SceneRenderer.WithCamera(camera =>
            {
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.black;
                var bounds = SceneRenderer.BoundsOf(go) ?? new Bounds(go.transform.position, Vector3.one * 2);
                SceneRenderer.Frame(camera, bounds, 0, 10, 1, false);
                var picture = SceneRenderer.Capture(camera, Side, Side);
                try
                {
                    var pixels = picture.GetPixels32();
                    return (pixels.Count(p => p.r + p.g + p.b > 60), pixels.Count(p => p.r > 200 && p.b > 200 && p.g < 60));
                }
                finally
                {
                    Object.DestroyImmediate(picture);
                }
            });
        }

        private ResultMessage Call(object args, string tool = Create)
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue("r" + ++_number, tool, JObject.FromObject(args));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            return _bridge.Results.Last();
        }

        private string Ok(object args, out JToken data, string tool = Create)
        {
            var result = Call(args, tool);
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            data = result.Data;
            return result.RequestId;
        }

        private ErrorInfo Fails(object args, string text, string code = ErrorCodes.InvalidArguments, string tool = Create)
        {
            var result = Call(args, tool);
            Assert.That(result.Ok, Is.False, $"{JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            Assert.That(result.Error.Message, Does.Contain(text));
            return result.Error;
        }
    }
}
