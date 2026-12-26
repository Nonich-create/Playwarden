using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Audio;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>The tools of sound through the real dispatcher.</summary>
    public class AudioToolsTests
    {
        internal const string Folder = "Assets/AiBridgeAudioTests";
        internal const string Clip = Folder + "/Tone.wav";
        internal const string Mixer = Folder + "/Main.mixer";
        private const string PrefsKey = "UnityAiBridge.tests.audio";

        private DispatcherHarness _bridge;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeAudioTests");
            WriteTone(Clip);
            new GameObject("Engine");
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
        public void An_object_without_a_source_gets_one_with_the_given_values()
        {
            CreateMixer("SFX");

            Ok(
                new
                {
                    target = "/Engine", clip = Clip, volume = 0.5f, pitch = 1.5f, loop = true, playOnAwake = false,
                    spatialBlend = 1f, minDistance = 2f, maxDistance = 40f, mixerGroup = Mixer + ":SFX"
                },
                out var data);

            var source = GameObject.Find("/Engine").GetComponent<AudioSource>();
            Assert.That(source.clip, Is.EqualTo(AssetDatabase.LoadAssetAtPath<AudioClip>(Clip)));
            Assert.That((source.volume, source.pitch, source.loop, source.playOnAwake), Is.EqualTo((0.5f, 1.5f, true, false)));
            Assert.That((source.spatialBlend, source.minDistance, source.maxDistance), Is.EqualTo((1f, 2f, 40f)));
            Assert.That(source.outputAudioMixerGroup.name, Is.EqualTo("SFX"));
            Assert.That((bool)data["created"], Is.True);
            Assert.That((string)data["target"]["name"], Is.EqualTo("Engine"));
            Assert.That((string)data["changes"]["clip"]["after"], Is.EqualTo(Clip));
            Assert.That((string)data["changes"]["mixerGroup"]["after"], Is.EqualTo(Mixer + ":SFX"));
            Assert.That(data["changes"].Children<JProperty>().Count(), Is.EqualTo(9));
        }

        [Test]
        public void A_present_source_is_changed_only_in_what_is_given()
        {
            var source = GameObject.Find("/Engine").AddComponent<AudioSource>();
            source.volume = 0.25f;
            source.pitch = 2;

            Ok(new { target = "/Engine", volume = 0.75f }, out var data);

            Assert.That((bool)data["created"], Is.False);
            Assert.That((source.volume, source.pitch), Is.EqualTo((0.75f, 2f)));
            Assert.That(data["changes"].Children<JProperty>().Select(p => p.Name), Is.EqualTo(new[] { "volume" }));
            Assert.That((float)data["changes"]["volume"]["before"], Is.EqualTo(0.25f));
            Assert.That(GameObject.Find("/Engine").GetComponents<AudioSource>(), Has.Length.EqualTo(1));
        }

        [TestCase(800f, 900f)]
        [TestCase(0.1f, 0.5f)]
        public void Both_distances_can_move_past_the_present_ones(float min, float max)
        {
            var source = GameObject.Find("/Engine").AddComponent<AudioSource>();
            source.maxDistance = 20;
            source.minDistance = 10;

            Ok(new { target = "/Engine", minDistance = min, maxDistance = max }, out _);

            Assert.That((source.minDistance, source.maxDistance), Is.EqualTo((min, max)));
        }

        [Test]
        public void A_clip_of_another_type_and_wrong_values_add_nothing()
        {
            AssetDatabase.CreateAsset(new Material(Shader.Find("Standard")), Folder + "/Red.mat");

            Fails(new { target = "/Engine", clip = Folder + "/Red.mat" }, "not a AudioClip");
            Fails(new { target = "/Engine", clip = Folder + "/Nothing.wav" }, "no asset", ErrorCodes.ObjectNotFound);
            Fails(new { target = "/Engine", volume = 2 }, "'volume'");
            Fails(new { target = "/Engine", pitch = -4 }, "'pitch'");
            Fails(new { target = "/Engine", spatialBlend = -1 }, "'spatialBlend'");
            Fails(new { target = "/Engine", minDistance = -1 }, "'minDistance'");
            Fails(new { target = "/Engine", minDistance = 600 }, "'maxDistance'");
            Fails(new { target = "/Engine", minDistance = 5, maxDistance = 5 }, "'maxDistance'");

            Assert.That(GameObject.Find("/Engine").GetComponent<AudioSource>(), Is.Null);
        }

        [Test]
        public void A_group_that_is_not_found_is_refused_with_the_groups_of_the_mixer()
        {
            CreateMixer("SFX");

            var error = Fails(new { target = "/Engine", volume = 0.5f, mixerGroup = Mixer + ":Music" }, "no group 'Music'");
            Assert.That(error.Hint, Does.Contain("Master/SFX"));
            Fails(new { target = "/Engine", mixerGroup = Mixer }, "not a group");
            Fails(new { target = "/Engine", mixerGroup = Clip + ":SFX" }, "not a AudioMixer");

            Assert.That(GameObject.Find("/Engine").GetComponent<AudioSource>(), Is.Null);
        }

        [Test]
        public void A_name_of_two_groups_is_refused_and_a_path_tells_them_apart()
        {
            CreateMixer("Cars/Engine", "World/Engine");

            var error = Fails(new { target = "/Engine", mixerGroup = Mixer + ":Engine" }, "2 groups");
            Assert.That(error.Hint, Does.Contain("Master/Cars/Engine").And.Contain("Master/World/Engine"));

            Ok(new { target = "/Engine", mixerGroup = Mixer + ":World/Engine" }, out _);

            var group = GameObject.Find("/Engine").GetComponent<AudioSource>().outputAudioMixerGroup;
            var world = AssetDatabase.LoadAssetAtPath<AudioMixer>(Mixer).FindMatchingGroups("World/Engine").Single();
            Assert.That(group, Is.EqualTo(world));
        }

        [Test]
        public void A_source_of_an_object_with_two_is_given_by_its_id()
        {
            var engine = GameObject.Find("/Engine");
            engine.AddComponent<AudioSource>();
            var skid = engine.AddComponent<AudioSource>();

            var error = Fails(new { target = "/Engine", volume = 0.5f }, "has 2 AudioSources");
            var id = new ObjectResolver(EditorSession.Id).GetId(skid);
            Assert.That(error.Hint, Does.Contain(id));

            Ok(new { target = id, volume = 0.5f }, out var data);

            Assert.That((bool)data["created"], Is.False);
            Assert.That((string)data["source"], Is.EqualTo(id));
            Assert.That(engine.GetComponents<AudioSource>().Select(s => s.volume), Is.EqualTo(new[] { 1f, 0.5f }));
            Fails(new { target = Clip }, "neither an object nor an AudioSource");
        }

        [Test]
        public void The_group_in_the_answer_can_be_given_back()
        {
            CreateMixer("Cars/Engine", "World/Engine", "SFX");

            Ok(new { target = "/Engine", mixerGroup = Mixer + ":World/Engine" }, out var data);
            Assert.That((string)data["changes"]["mixerGroup"]["after"], Is.EqualTo(Mixer + ":Master/World/Engine"));
            Ok(new { target = "/Engine", mixerGroup = (string)data["changes"]["mixerGroup"]["after"] }, out _);
            Ok(new { target = "/Engine", mixerGroup = Mixer + ":SFX" }, out var unique);

            Assert.That((string)unique["changes"]["mixerGroup"]["after"], Is.EqualTo(Mixer + ":SFX"), "A name of one group stays short.");
        }

        [Test]
        public void One_undo_returns_the_values_of_a_present_source()
        {
            CreateMixer("SFX");
            var source = GameObject.Find("/Engine").AddComponent<AudioSource>();
            source.volume = 0.25f;
            Undo.ClearAll();

            var id = Ok(new { target = "/Engine", clip = Clip, volume = 0.75f, minDistance = 3f, maxDistance = 30f, mixerGroup = Mixer + ":SFX" }, out _);
            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(id, false, false);

            Assert.That(report.Problems, Is.Null);
            Assert.That(source.clip == null, Is.True, "clip");
            Assert.That(source.outputAudioMixerGroup == null, Is.True, "mixerGroup");
            Assert.That(source.volume, Is.EqualTo(0.25f));
            Assert.That((source.minDistance, source.maxDistance), Is.EqualTo((1f, 500f)));
        }

        [Test]
        public void A_dry_run_tells_the_changes_and_leaves_nothing()
        {
            _bridge.Enqueue("dry", "set_audio_source", JObject.FromObject(new { target = "/Engine", clip = Clip, volume = 0.5f }), dryRun: true);
            _bridge.Update(3);

            var result = _bridge.Results.Single();
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            Assert.That(result.DryRun, Is.True);
            Assert.That((bool)result.Data["created"], Is.True);
            Assert.That((float)result.Data["changes"]["volume"]["after"], Is.EqualTo(0.5f));
            Assert.That(GameObject.Find("/Engine").GetComponent<AudioSource>(), Is.Null);
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
        }

        [Test]
        public void One_undo_removes_the_new_source()
        {
            var id = Ok(new { target = "/Engine", clip = Clip, loop = true }, out _);

            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(id, false, false);

            Assert.That(report.Problems, Is.Null);
            Assert.That(GameObject.Find("/Engine").GetComponent<AudioSource>(), Is.Null);
        }

        [Test]
        public void Distances_that_do_not_fit_the_present_ones_change_nothing()
        {
            var source = GameObject.Find("/Engine").AddComponent<AudioSource>();
            source.maxDistance = 20;
            source.minDistance = 10;

            Fails(new { target = "/Engine", maxDistance = 5 }, "'maxDistance'");
            Fails(new { target = "/Engine", minDistance = 30 }, "'maxDistance'");
            Fails(new { target = "/Engine", maxDistance = 0 }, "'maxDistance'");
            Fails(new { target = "/Engine", spatialBlend = 2 }, "'spatialBlend'");
            Fails(new { target = "/Engine", volume = -0.1f }, "'volume'");
            Fails(new { target = "/Engine", pitch = 3.1f }, "'pitch'");

            Assert.That((source.minDistance, source.maxDistance, source.volume), Is.EqualTo((10f, 20f, 1f)));
        }

        [Test]
        public void The_limits_of_the_values_are_accepted()
        {
            Ok(new { target = "/Engine", volume = 0, pitch = -3, spatialBlend = 0, minDistance = 0 }, out _);
            var source = GameObject.Find("/Engine").GetComponent<AudioSource>();
            Assert.That((source.volume, source.pitch, source.minDistance), Is.EqualTo((0f, -3f, 0f)));

            Ok(new { target = "/Engine", volume = 1, pitch = 3, spatialBlend = 1 }, out _);
            Assert.That((source.volume, source.pitch, source.spatialBlend), Is.EqualTo((1f, 3f, 1f)));
        }

        [Test]
        public void The_answer_tells_the_clip_and_the_group_that_were_there()
        {
            CreateMixer("SFX", "Music");
            Ok(new { target = "/Engine", clip = Clip, mixerGroup = Mixer + ":SFX" }, out var first);

            Ok(new { target = "/Engine", clip = Clip, mixerGroup = Mixer + ":Music" }, out var second);

            Assert.That(first["changes"]["clip"]["before"].Type, Is.EqualTo(JTokenType.Null));
            Assert.That(first["changes"]["mixerGroup"]["before"].Type, Is.EqualTo(JTokenType.Null));
            Assert.That((string)second["changes"]["clip"]["before"], Is.EqualTo(Clip));
            Assert.That((string)second["changes"]["mixerGroup"]["before"], Is.EqualTo(Mixer + ":SFX"));
        }

        [Test]
        public void A_source_in_a_prefab_file_leaves_the_scene_alone_and_can_be_undone()
        {
            const string path = Folder + "/Car.prefab";
            var car = new GameObject("Car");
            PrefabUtility.SaveAsPrefabAsset(car, path);
            Object.DestroyImmediate(car);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var target = path + "#/Car";
            var bytes = File.ReadAllBytes(path);

            // A dry run is an undo, and it does not reach a prefab file.
            _bridge.Enqueue("dry", "set_audio_source", JObject.FromObject(new { target, clip = Clip }), dryRun: true);
            _bridge.Update(3);
            Assert.That(_bridge.Results.Single().Error?.Message, Does.Contain("A dry run works only with objects of open scenes"));
            Fails(new { target, volume = 2 }, "'volume'");
            _bridge.Policy.SetLevel(AccessLevel.AssetWrite, false);
            try
            {
                Assert.That(Call(new { target, clip = Clip }).Ok, Is.False, "A change of a prefab file needs the right to change assets.");
            }
            finally
            {
                _bridge.Policy.SetLevel(AccessLevel.AssetWrite, true);
            }

            Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes), "Neither a dry run nor a refusal writes the file.");

            var id = Ok(new { target, clip = Clip, volume = 0.5f }, out var data);

            var saved = AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponent<AudioSource>();
            Assert.That((saved.clip, saved.volume), Is.EqualTo((AssetDatabase.LoadAssetAtPath<AudioClip>(Clip), 0.5f)));
            Assert.That((string)data["source"], Does.StartWith(path + "#"));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.Zero);

            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(id, false, false);
            AssetDatabase.Refresh();

            Assert.That(report.Problems, Is.Null);
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponent<AudioSource>(), Is.Null);
        }

        [Test]
        public void The_tool_is_for_edit_mode_and_the_right_to_change_the_scene()
        {
            var tool = Candidates().Single(c => c.Item2.Name == "set_audio_source").Item2;

            Assert.That((tool.Modes, tool.Access, tool.SupportsDryRun), Is.EqualTo((ToolModes.Edit, AccessLevel.SceneWrite, true)));
        }

        [Test]
        public void The_state_of_sound_is_refused_outside_the_game()
        {
            Fails(new { }, "get_audio_state", ErrorCodes.WrongEditorState, "get_audio_state");
            var error = Assert.Throws<ToolException>(() => new AudioStateCompletion().TryComplete(null, new JObject(), out _));
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
        }

        [Test]
        public void The_state_of_sound_only_reads_the_running_game_and_takes_a_while()
        {
            var tool = Candidates().Single(c => c.Item2.Name == "get_audio_state").Item2;

            Assert.That(
                (tool.Modes, tool.Access, tool.UsesUndo, tool.AllowInBatch),
                Is.EqualTo((ToolModes.Play, AccessLevel.ReadOnly, false, false)));
        }

        // ----- helpers -----

        internal static List<(MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(AudioTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        /// <summary>One second of a 440 Hz sine, 16 bit mono.</summary>
        internal static void WriteTone(string path)
        {
            const int rate = 44100;
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                writer.Write(new[] { 'R', 'I', 'F', 'F' });
                writer.Write(36 + rate * 2);
                writer.Write(new[] { 'W', 'A', 'V', 'E', 'f', 'm', 't', ' ' });
                writer.Write(16);
                writer.Write((short)1);
                writer.Write((short)1);
                writer.Write(rate);
                writer.Write(rate * 2);
                writer.Write((short)2);
                writer.Write((short)16);
                writer.Write(new[] { 'd', 'a', 't', 'a' });
                writer.Write(rate * 2);
                for (var i = 0; i < rate; i++)
                {
                    writer.Write((short)(Math.Sin(2 * Math.PI * 440 * i / rate) * 16000));
                }
            }

            AssetDatabase.ImportAsset(path);
        }

        // Unity has no public way to make a mixer; the tests use the classes of its window.
        internal static void CreateMixer(params string[] paths)
        {
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var type = typeof(UnityEditor.Editor).Assembly.GetType("UnityEditor.Audio.AudioMixerController", true);
            var controller = type.GetMethod("CreateMixerControllerAtPath", any).Invoke(null, new object[] { Mixer });
            var master = type.GetProperty("masterGroup", any).GetValue(controller);
            var made = new Dictionary<string, object> { [""] = master };
            foreach (var path in paths)
            {
                var parent = "";
                foreach (var name in path.Split('/'))
                {
                    var key = parent + "/" + name;
                    if (!made.TryGetValue(key, out var group))
                    {
                        group = type.GetMethod("CreateNewGroup", any).Invoke(controller, new object[] { name, false });
                        type.GetMethod("AddChildToParent", any).Invoke(controller, new[] { group, made[parent] });
                        made[key] = group;
                    }

                    parent = key;
                }
            }

            EditorUtility.SetDirty((Object)controller);
            AssetDatabase.SaveAssetIfDirty((Object)controller);
        }

        private ResultMessage Call(object args, string tool = "set_audio_source")
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue("r" + ++_number, tool, JObject.FromObject(args));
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

        private ErrorInfo Fails(object args, string text, string code = ErrorCodes.InvalidArguments, string tool = "set_audio_source")
        {
            var result = Call(args, tool);
            Assert.That(result.Ok, Is.False, $"{JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            Assert.That(result.Error.Message, Does.Contain(text));
            return result.Error;
        }
    }

    /// <summary>
    /// <c>get_audio_state</c> in a real game. The test enters Play Mode from Edit Mode, and the domain is kept. The levels need
    /// sound to be mixed: without a sound output the tests of the signal are skipped.
    /// </summary>
    public class AudioStateToolsTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.audio.state";

        private DispatcherHarness _bridge;
        private bool _optionsEnabled;
        private EnterPlayModeOptions _options;
        private int _number;
        private Object[] _gameWindows;

        [SetUp]
        public void SetUp()
        {
            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _options = EditorSettings.enterPlayModeOptions;
            _gameWindows = GameWindows();
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(AudioToolsTests.Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeAudioTests");
            AudioToolsTests.WriteTone(AudioToolsTests.Clip);
            _bridge = new DispatcherHarness(PrefsKey, AudioToolsTests.Candidates());
            _number = 0;
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (EditorApplication.isPlaying)
            {
                EditorApplication.isPaused = false;
                yield return new ExitPlayMode();
            }

            _bridge.Dispose();
            // Entering Play Mode opens a Game window, in batch mode too, and tests that run later expect none.
            foreach (EditorWindow window in GameWindows().Except(_gameWindows))
            {
                window.Close();
            }

            EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
            EditorSettings.enterPlayModeOptions = _options;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(AudioToolsTests.Folder);
            Undo.ClearAll();
        }

        [UnityTest]
        public IEnumerator Playing_sources_come_with_their_levels_the_loudest_first()
        {
            AudioToolsTests.CreateMixer("SFX");
            Ear();
            var engine = Source("Engine");
            engine.outputAudioMixerGroup = AssetDatabase.LoadAssetAtPath<AudioMixer>(AudioToolsTests.Mixer).FindMatchingGroups("SFX").Single();
            Source("Right").panStereo = 1;
            Source("Silent").volume = 0;
            var far = Source("Far");
            far.spatialBlend = 1;
            far.rolloffMode = AudioRolloffMode.Linear;
            far.maxDistance = 5;
            far.transform.position = new Vector3(100, 0, 0);
            Source("Stopped");
            yield return new EnterPlayMode(false);
            yield return RequireSound();
            foreach (var name in new[] { "Engine", "Right", "Silent", "Far", "Stopped" })
            {
                Play(name);
            }

            GameObject.Find("Stopped").GetComponent<AudioSource>().Stop();
            yield return Wait(0.3);

            // Nothing has asked these sources for their output before: the first answer of Unity would be silence.
            var state = new Answer();
            yield return Call(new { }, state);

            var rows = (JArray)state.Data["sources"];
            Assert.That(rows.Select(r => (string)r["object"]["name"]).Take(2), Is.EquivalentTo(new[] { "Engine", "Right" }));
            Assert.That(rows.Select(r => (string)r["object"]["name"]), Is.EquivalentTo(new[] { "Engine", "Right", "Silent", "Far" }));
            Assert.That(((int)state.Data["total"], (int)state.Data["listeners"]), Is.EqualTo((4, 1)));
            Assert.That((bool)state.Data["muted"], Is.EqualTo(EditorUtility.audioMasterMute));
            Assert.That(state.Data["warning"], Is.Null);

            var row = Row(state, "Engine");
            // The sine of the clip has 16000 of 32767, and Unity gives each of two speakers 0.707 of a mono sound in the middle:
            // 0.345 at the top and 0.244 on average. On other speakers the share of each is another one.
            Assert.That((float)row["peak"], Is.InRange(0.1f, 0.52f));
            Assert.That((float)row["rms"], Is.InRange(0.05f, 0.4f));
            Assert.That((string)row["clip"], Is.EqualTo(AudioToolsTests.Clip));
            Assert.That((string)row["mixerGroup"], Is.EqualTo(AudioToolsTests.Mixer + ":SFX"));
            Assert.That(((float)row["volume"], (float)row["spatialBlend"]), Is.EqualTo((1f, 0f)));
            Assert.That((float)row["time"], Is.GreaterThan(0));
            Assert.That((float)Row(state, "Far")["spatialBlend"], Is.EqualTo(1));
            Assert.That((float)Row(state, "Silent")["volume"], Is.Zero);
            Assert.That((float)Row(state, "Right")["rms"], Is.GreaterThan(0.05f), "All channels of the speakers are measured.");
            Assert.That((float)Row(state, "Silent")["rms"], Is.Zero);
            Assert.That((float)Row(state, "Silent")["peak"], Is.Zero);
            Assert.That((float)Row(state, "Far")["rms"], Is.Zero, "Out of the range of the 3D sound.");

            var first = new Answer();
            yield return Call(new { limit = 1 }, first);

            Assert.That(((JArray)first.Data["sources"]).Count, Is.EqualTo(1));
            Assert.That((int)first.Data["total"], Is.EqualTo(4));
            Assert.That((float)first.Data["sources"][0]["rms"], Is.GreaterThan(0.05f));
        }

        [UnityTest]
        public IEnumerator A_source_that_has_only_just_started_has_no_level_yet()
        {
            Ear();
            Source("Engine");
            Source("Late");
            Source("Delayed");
            yield return new EnterPlayMode(false);
            yield return RequireSound();
            Play("Engine");
            // Unity calls it playing at once, but it gives no sound for a minute.
            GameObject.Find("Delayed").GetComponent<AudioSource>().PlayDelayed(60);
            var state = new Answer();

            var pending = Call(new { }, state);
            Assert.That(pending.MoveNext(), Is.True, "The answer waits for the mixer.");
            Play("Late");
            do
            {
                yield return pending.Current;
            }
            while (pending.MoveNext());

            Assert.That((float?)Row(state, "Engine")["rms"], Is.GreaterThan(0), "The source that played before is measured.");
            foreach (var name in new[] { "Late", "Delayed" })
            {
                Assert.That(Row(state, name)["rms"], Is.Null, name);
                Assert.That(Row(state, name)["peak"], Is.Null, name);
            }

            Assert.That((int)state.Data["total"], Is.EqualTo(3));
            Assert.That(
                state.Data["sources"].Skip(1).Select(r => (string)r["object"]["name"]), Is.EquivalentTo(new[] { "Late", "Delayed" }),
                "An unknown level comes last.");
        }

        [UnityTest]
        public IEnumerator The_number_of_listeners_other_than_one_is_warned_of()
        {
            Source("Engine");
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var none = new Answer();
            yield return Call(new { }, none);

            new GameObject("Ear").AddComponent<AudioListener>();
            new GameObject("Second").AddComponent<AudioListener>();
            var two = new Answer();
            yield return Call(new { }, two);

            Assert.That(((int)none.Data["listeners"], (int)none.Data["total"]), Is.EqualTo((0, 0)));
            Assert.That((JArray)none.Data["sources"], Is.Empty);
            Assert.That((string)none.Data["warning"], Does.Contain("no enabled AudioListener"));
            Assert.That((int)two.Data["listeners"], Is.EqualTo(2));
            Assert.That((string)two.Data["warning"], Does.Contain("2 enabled AudioListeners"));
        }

        [UnityTest]
        public IEnumerator A_paused_game_and_sound_that_the_game_turned_off_are_told()
        {
            Ear();
            Source("Engine");
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            Play("Engine");
            var volume = AudioListener.volume;
            var off = new Answer();
            var paused = new Answer();
            try
            {
                AudioListener.volume = 0;
                yield return Call(new { }, off);
                AudioListener.volume = volume;
                EditorApplication.isPaused = true;
                yield return Updates(3);
                yield return Call(new { }, paused);
            }
            finally
            {
                AudioListener.volume = volume;
                EditorApplication.isPaused = false;
            }

            Assert.That((string)off.Data["warning"], Does.Contain("AudioListener.volume is 0"));
            Assert.That((int)paused.Data["total"], Is.Zero);
            Assert.That((string)paused.Data["warning"], Does.Contain("paused"));
        }

        [UnityTest]
        public IEnumerator The_mute_of_the_editor_and_a_listener_that_is_off_are_told()
        {
            Ear();
            new GameObject("Off").AddComponent<AudioListener>().enabled = false;
            var hidden = new GameObject("Hidden");
            hidden.AddComponent<AudioListener>();
            hidden.SetActive(false);
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var muted = EditorUtility.audioMasterMute;
            var answer = new Answer();
            try
            {
                EditorUtility.audioMasterMute = !muted;
                yield return Call(new { }, answer);
                Assert.That((bool)answer.Data["muted"], Is.EqualTo(!muted));
                EditorUtility.audioMasterMute = muted;
                yield return Call(new { }, answer);
                Assert.That((bool)answer.Data["muted"], Is.EqualTo(muted));
            }
            finally
            {
                EditorUtility.audioMasterMute = muted;
            }

            Assert.That((int)answer.Data["listeners"], Is.EqualTo(1));
            Assert.That(answer.Data["warning"], Is.Null);
        }

        [UnityTest]
        public IEnumerator A_paused_listener_leaves_only_the_sources_that_ignore_it()
        {
            Ear();
            Source("Engine");
            Source("Music");
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var answer = new Answer();
            var paused = AudioListener.pause;
            // Not serialized: set in the running game.
            GameObject.Find("Music").GetComponent<AudioSource>().ignoreListenerPause = true;
            try
            {
                AudioListener.pause = true;
                Play("Engine");
                GameObject.Find("Engine").GetComponent<AudioSource>().Pause();
                Play("Music");
                yield return Updates(3);
                yield return Call(new { }, answer);
            }
            finally
            {
                AudioListener.pause = paused;
            }

            Assert.That(answer.Data["sources"].Select(r => (string)r["object"]["name"]).ToArray(), Is.EqualTo(new[] { "Music" }));
            Assert.That((string)answer.Data["warning"], Does.Contain("AudioListener.pause is on"));
        }

        [UnityTest]
        public IEnumerator A_source_that_only_plays_one_shots_is_listed_without_a_clip()
        {
            Ear();
            Source("Horn").clip = null;
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            GameObject.Find("Horn").GetComponent<AudioSource>().PlayOneShot(AssetDatabase.LoadAssetAtPath<AudioClip>(AudioToolsTests.Clip));
            var answer = new Answer();

            yield return Call(new { }, answer);

            Assert.That((int)answer.Data["total"], Is.EqualTo(1));
            Assert.That(Row(answer, "Horn")["clip"], Is.Null);
        }

        [UnityTest]
        public IEnumerator The_levels_wait_for_the_mixer_and_are_unknown_when_it_stands()
        {
            Ear();
            Source("Engine");
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            Play("Engine");
            var context = new ToolContext("r1", new ObjectResolver(EditorSession.Id), null, null, null, null, default);
            var id = context.Objects.GetId(GameObject.Find("Engine").GetComponent<AudioSource>());
            // A time of the mixer that it has not reached: as in an editor where it stands.
            JObject State(double secondsAgo) => JObject.FromObject(new
            {
                sources = new[] { id },
                dspTime = AudioSettings.dspTime + 3600,
                startedAt = DateTime.UtcNow.AddSeconds(-secondsAgo).Ticks,
                limit = 50
            });

            Assert.That(AudioTools.TryReadAudio(context, State(0), out var early), Is.False);
            Assert.That(early, Is.Null);
            Assert.That(AudioTools.TryReadAudio(context, State(5), out var late), Is.True);

            var state = (AudioState)late.Data;
            Assert.That(state.Warning, Does.Contain("No sound was mixed"));
            Assert.That(state.Sources.Single().Rms, Is.Null);
            Assert.That(state.Sources.Single().Peak, Is.Null);
        }

        [UnityTest]
        public IEnumerator A_wrong_limit_is_refused()
        {
            yield return new EnterPlayMode(false);
            foreach (var limit in new[] { 0, 501 })
            {
                var answer = new Answer();
                yield return Call(new { limit }, answer, false);

                Assert.That(answer.Result.Error?.Code, Is.EqualTo(ErrorCodes.InvalidArguments));
                Assert.That(answer.Result.Error.Message, Does.Contain("'limit'"));
            }
        }

        // ----- helpers -----

        private static Object[] GameWindows()
        {
            return Resources.FindObjectsOfTypeAll(typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView"));
        }

        private sealed class Answer
        {
            public ResultMessage Result;

            public JToken Data => Result.Data;
        }

        private IEnumerator Call(object args, Answer answer, bool ok = true)
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue("r" + ++_number, "get_audio_state", JObject.FromObject(args));
            var end = EditorApplication.timeSinceStartup + 10;
            while (true)
            {
                _bridge.Update(1);
                if (_bridge.Results.Count > before)
                {
                    break;
                }

                Assert.That(EditorApplication.timeSinceStartup, Is.LessThan(end), "No answer.");
                yield return null;
            }

            answer.Result = _bridge.Results.Last();
            Assert.That(answer.Result.Ok, Is.EqualTo(ok), answer.Result.Error?.Message);
        }

        private static JToken Row(Answer state, string name)
        {
            return state.Data["sources"].Single(r => (string)r["object"]["name"] == name);
        }

        private static void Ear()
        {
            new GameObject("Ear").AddComponent<AudioListener>();
        }

        private static AudioSource Source(string name)
        {
            var source = new GameObject(name).AddComponent<AudioSource>();
            source.clip = AssetDatabase.LoadAssetAtPath<AudioClip>(AudioToolsTests.Clip);
            source.loop = true;
            source.playOnAwake = false;
            return source;
        }

        private static void Play(string name)
        {
            GameObject.Find(name).GetComponent<AudioSource>().Play();
        }

        // Asks Unity itself, with a source of its own: the sources of a test are first asked by the tool.
        private static IEnumerator RequireSound()
        {
            var probe = new GameObject("Probe").AddComponent<AudioSource>();
            probe.clip = AssetDatabase.LoadAssetAtPath<AudioClip>(AudioToolsTests.Clip);
            probe.loop = true;
            probe.Play();
            var samples = new float[1024];
            var end = EditorApplication.timeSinceStartup + 2;
            do
            {
                probe.GetOutputData(samples, 0);
                yield return null;
            }
            while (samples.All(s => s == 0) && EditorApplication.timeSinceStartup < end);

            probe.Stop();
            Object.Destroy(probe.gameObject);
            if (Application.isBatchMode && samples.All(s => s == 0))
            {
                Assert.Ignore("No sound is mixed in batch mode here: run tools/test-unity.ps1 -Platform EditMode -Windowed.");
            }

            yield return null;
        }

        private static IEnumerator Wait(double seconds)
        {
            var end = EditorApplication.timeSinceStartup + seconds;
            while (EditorApplication.timeSinceStartup < end)
            {
                yield return null;
            }
        }

        private static IEnumerator Updates(int count)
        {
            for (var i = 0; i < count; i++)
            {
                yield return null;
            }
        }
    }
}
