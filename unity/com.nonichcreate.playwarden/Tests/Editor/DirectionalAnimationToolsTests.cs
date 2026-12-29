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
using UnityEditor.Animations;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Playwarden.Editor.Tests
{
    /// <summary>
    /// create_directional_animations goes through the real dispatcher, with sprites of a sheet that slice_sprite_sheet has cut. The last test
    /// enters Play Mode from Edit Mode and keeps the domain, as AnimationPlayModeTests does.
    /// </summary>
    public class DirectionalAnimationToolsTests
    {
        private const string Folder = "Assets/PlaywardenDirectionalTests";
        private const string PrefsKey = "Playwarden.tests.directional";
        private const string Tool = "create_directional_animations";
        private const string Sheet = Folder + "/Hero.png";
        private const string Controller = Folder + "/Hero.controller";

        private static readonly string[] Four = { "S", "W", "N", "E" };
        private static readonly string[] Eight = { "S", "SW", "W", "NW", "N", "NE", "E", "SE" };

        private bool _optionsEnabled;
        private EnterPlayModeOptions _options;
        private DispatcherHarness _bridge;
        private Object[] _gameWindows;
        private int _number;
        private string _lastId;

        [SetUp]
        public void SetUp()
        {
            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _options = EditorSettings.enterPlayModeOptions;
            _gameWindows = GameWindows();
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "PlaywardenDirectionalTests");
            Undo.ClearAll();
            _bridge = new DispatcherHarness(
                PrefsKey,
                Candidates(typeof(DirectionalAnimationTools), typeof(SpriteSheetTools), typeof(AnimatorTools), typeof(AnimationPreviewTools)),
                ProjectRoot());
            _number = 0;
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (EditorApplication.isPlaying)
            {
                yield return new ExitPlayMode();
            }

            _bridge?.Dispose();
            _bridge = null;
            // Entering Play Mode opens a Game window, also in batch mode, and it stays.
            foreach (EditorWindow window in GameWindows().Except(_gameWindows))
            {
                window.Close();
            }

            EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
            EditorSettings.enterPlayModeOptions = _options;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        [Test]
        public void The_tool_writes_assets_and_works_in_edit_mode()
        {
            var tool = Candidates(typeof(DirectionalAnimationTools)).Single().Item2;

            Assert.That((tool.Name, tool.Access, tool.Modes, tool.UsesUndo), Is.EqualTo((Tool, AccessLevel.AssetWrite, ToolModes.Edit, false)));
        }

        [Test]
        public void Four_directions_make_a_clip_of_sprites_for_every_action_and_direction()
        {
            MakeSheet();

            var data = Ok(Tool, Args(Four, Action("Idle", Four, 0, true), Action("Attack", Four, 1, false)));

            var expected = new[] { "Idle", "Attack" }.SelectMany(a => Four.Select(d => $"{Folder}/{a}_{d}.anim")).ToList();
            Assert.That(data["clips"].Select(c => (string)c), Is.EqualTo(expected));
            Assert.That((string)data["controller"], Is.EqualTo(Controller));
            Assert.That(data["parameters"].Select(p => (string)p), Is.EqualTo(new[] { "DirX", "DirY", "Action" }));
            for (var action = 0; action < 2; action++)
            {
                for (var side = 0; side < Four.Length; side++)
                {
                    var path = expected[action * Four.Length + side];
                    var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
                    var binding = AnimationUtility.GetObjectReferenceCurveBindings(clip).Single();
                    Assert.That((binding.path, binding.type, binding.propertyName), Is.EqualTo(("", typeof(SpriteRenderer), "m_Sprite")), path);
                    Assert.That(AnimationUtility.GetCurveBindings(clip), Is.Empty, path);
                    var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                    var first = action * 16 + side * 2;
                    Assert.That(keys.Select(k => k.value.name), Is.EqualTo(new[] { "Hero_" + first, "Hero_" + (first + 1) }), path);
                    Assert.That(keys.Select(k => k.time), Is.EqualTo(new[] { 0f, 1f / 12 }).Within(1e-4f), path);
                    Assert.That(clip.frameRate, Is.EqualTo(12f), path);
                    Assert.That(clip.length, Is.EqualTo(2f / 12).Within(1e-4f), path);
                    Assert.That(clip.isLooping, Is.EqualTo(action == 0), path);
                }
            }
        }

        [Test]
        public void The_controller_has_a_blend_tree_per_action_and_picks_it_by_the_number()
        {
            MakeSheet();

            Ok(Tool, Args(Four, Action("Idle", Four, 0, true), Action("Walk", Four, 1, true)));

            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(Controller);
            Assert.That(controller.parameters.Select(p => (p.name, p.type)), Is.EqualTo(new[]
            {
                ("DirX", AnimatorControllerParameterType.Float), ("DirY", AnimatorControllerParameterType.Float), ("Action", AnimatorControllerParameterType.Int)
            }));
            var machine = controller.layers.Single().stateMachine;
            Assert.That(machine.states.Select(s => s.state.name), Is.EqualTo(new[] { "Idle", "Walk" }));
            Assert.That(machine.defaultState.name, Is.EqualTo("Idle"));
            var tree = (BlendTree)machine.states[1].state.motion;
            Assert.That((tree.blendType, tree.blendParameter, tree.blendParameterY), Is.EqualTo((BlendTreeType.SimpleDirectional2D, "DirX", "DirY")));
            Assert.That(tree.children.Select(c => (c.motion.name, c.position)), Is.EqualTo(new[]
            {
                ("Walk_S", new Vector2(0, -1)), ("Walk_W", new Vector2(-1, 0)), ("Walk_N", new Vector2(0, 1)), ("Walk_E", new Vector2(1, 0))
            }));
            Assert.That(
                machine.anyStateTransitions.Select(t => (t.destinationState.name, t.conditions.Single().parameter, t.conditions.Single().mode, t.conditions.Single().threshold)),
                Is.EqualTo(new[] { ("Idle", "Action", AnimatorConditionMode.Equals, 0f), ("Walk", "Action", AnimatorConditionMode.Equals, 1f) }));
            Assert.That(
                machine.anyStateTransitions.Select(t => (t.duration, t.hasExitTime, t.canTransitionToSelf)),
                Is.All.EqualTo((0f, false, false)));
        }

        [Test]
        public void Eight_directions_and_two_actions_give_sixteen_clips_that_validate()
        {
            MakeSheet();

            var data = Ok(Tool, Args(Eight, Action("Idle", Eight, 0, true), Action("Walk", Eight, 1, true)));

            Assert.That(data["clips"].Count(), Is.EqualTo(16));
            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(Controller);
            Assert.That((string)data["controller"], Is.EqualTo(Controller));
            Assert.That(controller.layers[0].stateMachine.states.Select(s => s.state.name), Is.EqualTo(new[] { "Idle", "Walk" }));
            var tree = (BlendTree)controller.layers[0].stateMachine.states[0].state.motion;
            Assert.That(tree.children.Select(c => (c.motion.name, c.position)), Is.EqualTo(new[]
            {
                ("Idle_S", new Vector2(0, -1)), ("Idle_SW", new Vector2(-0.707f, -0.707f)), ("Idle_W", new Vector2(-1, 0)), ("Idle_NW", new Vector2(-0.707f, 0.707f)),
                ("Idle_N", new Vector2(0, 1)), ("Idle_NE", new Vector2(0.707f, 0.707f)), ("Idle_E", new Vector2(1, 0)), ("Idle_SE", new Vector2(0.707f, -0.707f))
            }));
            new GameObject("Hero").AddComponent<SpriteRenderer>();
            Ok("set_animator", new { target = "/Hero", controller = Controller });
            var check = Ok("validate_animation", new { target = "/Hero" });
            Assert.That((bool)check["ok"], Is.True, check.ToString());
        }

        [Test]
        public void The_frame_rate_sets_the_times_of_the_frames()
        {
            MakeSheet();
            var args = Args(Four, Action("Idle", Four, 0, true));
            args["frameRate"] = 4;
            // Without 'loop' a clip plays once; the folder may be written with backslashes and a slash at its end.
            ((JObject)args["actions"][0]).Remove("loop");
            args["folder"] = Folder.Replace('/', '\\') + "\\";

            var data = Ok(Tool, args);

            Assert.That((string)data["clips"][0], Is.EqualTo(Folder + "/Idle_S.anim"));
            Assert.That(AssetDatabase.LoadAssetAtPath<AnimationClip>(Folder + "/Idle_N.anim").isLooping, Is.False);

            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(Folder + "/Idle_N.anim");
            var binding = AnimationUtility.GetObjectReferenceCurveBindings(clip).Single();
            Assert.That(AnimationUtility.GetObjectReferenceCurve(clip, binding).Select(k => k.time), Is.EqualTo(new[] { 0f, 0.25f }).Within(1e-4f));
            Assert.That((clip.frameRate, clip.length), Is.EqualTo((4f, 0.5f)));
        }

        // ----- refusals -----

        [Test]
        public void A_direction_without_sprites_creates_nothing()
        {
            MakeSheet();

            var missing = Args(Four, Action("Idle", Four, 0, true), Action("Walk", new[] { "S", "W", "N" }, 1, true));
            Fails(missing, ErrorCodes.InvalidArguments, "no sprites for: E");

            var empty = Args(Four, Action("Idle", Four, 0, true));
            empty["actions"][0]["frames"]["W"] = new JArray();
            Fails(empty, ErrorCodes.InvalidArguments, "no sprites for: W");

            Fails(Args(Four, Action("Idle", Eight, 0, true)), ErrorCodes.InvalidArguments, "unknown directions: SW, NW, NE, SE");
            Fails(Args(Eight, Action("Idle", Four, 0, true)), ErrorCodes.InvalidArguments, "no sprites for: SW, NW, NE, SE");
            NothingWasCreated();
        }

        [Test]
        public void Wrong_arguments_create_nothing()
        {
            MakeSheet();

            var six = Args(Four, Action("Idle", Four, 0, true));
            six["directions"] = 6;
            Fails(six, ErrorCodes.InvalidArguments, "4 or 8");

            var still = Args(Four, Action("Idle", Four, 0, true));
            still["frameRate"] = 0;
            Fails(still, ErrorCodes.InvalidArguments, "frameRate");

            Fails(Args(Four), ErrorCodes.InvalidArguments, "'actions' is empty");
            foreach (var name in new[] { "", " Walk", "Walk.Fast", "Moves/Walk" })
            {
                Fails(Args(Four, Action("Idle", Four, 0, true), Action(name, Four, 1, true)), ErrorCodes.InvalidArguments, "actions[1]");
            }

            foreach (var name in new[] { "Any", "Entry", "Exit" })
            {
                Fails(Args(Four, Action(name, Four, 0, true)), ErrorCodes.InvalidArguments, $"cannot be named '{name}'");
            }

            Fails(Args(Four, Action("Walk", Four, 0, true), Action("walk", Four, 1, true)), ErrorCodes.InvalidArguments, "given twice");
            Fails(Args(Four, Action("Walk:Fast", Four, 0, true)), ErrorCodes.InvalidArguments, "cannot be the path of an asset");

            var other = Args(Four, Action("Idle", Four, 0, true));
            other["controller"] = Folder + "/Hero.asset";
            Fails(other, ErrorCodes.InvalidArguments, ".controller");

            var nowhere = Args(Four, Action("Idle", Four, 0, true));
            nowhere["folder"] = Folder + "/Missing";
            Fails(nowhere, ErrorCodes.InvalidArguments, "does not exist");
            nowhere["folder"] = Folder;
            nowhere["controller"] = Folder + "/Missing/Hero.controller";
            Fails(nowhere, ErrorCodes.InvalidArguments, "does not exist");
            NothingWasCreated();
        }

        [Test]
        public void A_sprite_that_is_not_there_creates_nothing()
        {
            MakeSheet();
            var args = Args(Four, Action("Idle", Four, 0, true), Action("Walk", Four, 1, true));
            args["actions"][1]["frames"]["E"][1] = Sheet + "#Hero_99";

            Fails(args, ErrorCodes.ObjectNotFound, "actions[1].frames.E[1]");

            // The sheet itself does not say which of its sprites is meant.
            args["actions"][1]["frames"]["E"][1] = Sheet;
            Fails(args, ErrorCodes.AmbiguousObject, "actions[1].frames.E[1]");

            AssetDatabase.CreateAsset(new Material(Shader.Find("Sprites/Default")), Folder + "/Mat.mat");
            args["actions"][1]["frames"]["E"][1] = Folder + "/Mat.mat";
            Fails(args, ErrorCodes.ObjectNotFound, "has no Sprite");

            NothingWasCreated();
        }

        [Test]
        public void A_taken_path_is_refused_before_the_first_file()
        {
            MakeSheet();
            var last = Folder + "/Walk_E.anim";
            AssetDatabase.CreateAsset(new AnimationClip(), last);
            var bytes = File.ReadAllBytes(Full(last));
            var args = Args(Four, Action("Idle", Four, 0, true), Action("Walk", Four, 1, true));

            Fails(args, ErrorCodes.AssetExists, last);

            Assert.That(Directory.GetFiles(Full(Folder), "*.anim").Select(Path.GetFileName), Is.EqualTo(new[] { "Walk_E.anim" }));
            Assert.That(File.Exists(Full(Controller)), Is.False);
            Assert.That(File.ReadAllBytes(Full(last)), Is.EqualTo(bytes));

            AssetDatabase.DeleteAsset(last);
            AssetDatabase.CreateAsset(new AnimatorController(), Controller);

            Fails(args, ErrorCodes.AssetExists, Controller);

            Assert.That(Directory.GetFiles(Full(Folder), "*.anim"), Is.Empty);
        }

        [Test]
        public void A_controller_that_cannot_be_saved_leaves_no_clips_behind()
        {
            MakeSheet();
            RefusedSave.Path = Controller;
            try
            {
                Fails(Args(Four, Action("Idle", Four, 0, true)), "TOOL_FAILED", "could not save");
            }
            finally
            {
                RefusedSave.Path = null;
            }

            NothingWasCreated();
            Assert.That(Directory.GetFiles(Full(Folder), "*.anim.meta"), Is.Empty);
        }

        // ----- undo -----

        [Test]
        public void Undo_removes_the_clips_and_the_controller()
        {
            MakeSheet();
            Ok(Tool, Args(Four, Action("Idle", Four, 0, true)));
            Assert.That(Directory.GetFiles(Full(Folder), "*.anim").Length, Is.EqualTo(4));

            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(_lastId, false, false);
            AssetDatabase.Refresh();

            Assert.That(report.Problems, Is.Null);
            NothingWasCreated();
        }

        // ----- in the game -----

        [UnityTest]
        public IEnumerator The_direction_and_the_action_pick_the_sprite_in_the_game()
        {
            MakeSheet();
            Ok(Tool, Args(Four, Action("Idle", Four, 0, true, 1), Action("Walk", Four, 1, true, 1)));
            new GameObject("Hero").AddComponent<SpriteRenderer>();
            Ok("set_animator", new { target = "/Hero", controller = Controller });
            _bridge.Dispose();
            _bridge = null;

            yield return new EnterPlayMode(false);

            var hero = GameObject.Find("Hero");
            var animator = hero.GetComponent<Animator>();
            var renderer = hero.GetComponent<SpriteRenderer>();
            // Not the first direction: that one could show without the parameters as well.
            animator.SetFloat("DirY", 1);
            var shown = Shows(renderer, "Hero_4");
            while (shown.MoveNext())
            {
                yield return shown.Current;
            }

            animator.SetFloat("DirY", 0);
            animator.SetFloat("DirX", -1);
            animator.SetInteger("Action", 1);
            shown = Shows(renderer, "Hero_18");
            while (shown.MoveNext())
            {
                yield return shown.Current;
            }
        }

        // The Animator takes the parameters with its next updates.
        private static IEnumerator Shows(SpriteRenderer renderer, string sprite)
        {
            var start = Time.time;
            for (var i = 0; i < 3000 && Time.time - start < 0.5f; i++)
            {
                yield return null;
            }

            Assert.That(renderer.sprite == null ? null : renderer.sprite.name, Is.EqualTo(sprite));
        }

        // Refuses to save a file, as a version control system may do.
        private sealed class RefusedSave : AssetModificationProcessor
        {
            public static string Path { get; set; }

            private static string[] OnWillSaveAssets(string[] paths)
            {
                return paths.Where(p => p != Path).ToArray();
            }
        }

        // Eight columns and four rows of cells of 4x4, so the sprites are Hero_0 to Hero_31 row by row.
        private void MakeSheet()
        {
            var texture = new Texture2D(32, 16, TextureFormat.RGBA32, false);
            texture.SetPixels32(Enumerable.Range(0, 32 * 16).Select(i => new Color32((byte)(i % 32 * 8), (byte)(i / 32 * 16), 40, 255)).ToArray());
            File.WriteAllBytes(Full(Sheet), texture.EncodeToPNG());
            Object.DestroyImmediate(texture);
            AssetDatabase.ImportAsset(Sheet);
            Ok("slice_sprite_sheet", new { texture = Sheet, grid = new { columns = 8, rows = 4 } });
        }

        // The sprites of an action follow those of the action before it: 16 per action, 2 per direction.
        private static JObject Action(string name, string[] directions, int number, bool loop, int count = 2)
        {
            var frames = new JObject();
            for (var side = 0; side < directions.Length; side++)
            {
                frames[directions[side]] = new JArray(Enumerable.Range(number * 16 + side * 2, count).Select(i => Sheet + "#Hero_" + i));
            }

            return new JObject { ["name"] = name, ["loop"] = loop, ["frames"] = frames };
        }

        private static JObject Args(string[] directions, params JObject[] actions)
        {
            return new JObject { ["folder"] = Folder, ["controller"] = Controller, ["directions"] = directions.Length, ["actions"] = new JArray(actions.Cast<object>().ToArray()) };
        }

        private static void NothingWasCreated()
        {
            Assert.That(Directory.GetFiles(Full(Folder), "*.anim"), Is.Empty);
            Assert.That(Directory.GetFiles(Full(Folder), "*.controller"), Is.Empty);
        }

        private static Object[] GameWindows()
        {
            var type = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
            return Resources.FindObjectsOfTypeAll(type);
        }

        private JToken Ok(string tool, object args)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.True, result.Error?.Message + " " + result.Error?.Hint);
            return result.Data;
        }

        private void Fails(JObject args, string code, string text)
        {
            var result = Call(Tool, args);
            Assert.That(result.Ok, Is.False, args + " should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            Assert.That(result.Error.Message, Does.Contain(text));
        }

        private ResultMessage Call(string tool, object args)
        {
            var before = _bridge.Results.Count;
            _lastId = "a" + ++_number;
            _bridge.Enqueue(_lastId, tool, args as JObject ?? JObject.FromObject(args));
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
