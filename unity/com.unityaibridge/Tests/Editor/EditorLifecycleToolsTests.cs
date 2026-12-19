using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// quit_editor through the real dispatcher. The exit of the editor is played by a fake: a test must not close the editor that runs it.
    /// </summary>
    public class EditorLifecycleToolsTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.lifecycle";
        private const string Folder = "Assets/AiBridgeLifecycleTests";

        private DispatcherHarness _bridge;
        private List<int> _exits;
        private DateTime _now;
        private Action<int> _exit;
        private Func<DateTime> _clock;
        private TimeSpan _delay;
        private Func<OpenUiDocuments.State> _source;
        private Func<string> _activity;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Undo.ClearAll();
            EditorExit.Cancel();
            _exits = new List<int>();
            _now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            _exit = EditorExit.Exit;
            _clock = EditorExit.Now;
            _delay = EditorExit.Delay;
            _source = OpenUiDocuments.Source;
            _activity = ProjectActivity.Override;
            EditorExit.Exit = code => _exits.Add(code);
            EditorExit.Now = () => _now;
            EditorExit.Delay = TimeSpan.FromSeconds(1.5);
            OpenUiDocuments.Source = () => null;
            ProjectActivity.Override = () => null;
            _bridge = new DispatcherHarness(PrefsKey, Candidates());
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Policy.Resume();
            _bridge.Dispose();
            EditorExit.Cancel();
            EditorExit.Exit = _exit;
            EditorExit.Now = _clock;
            EditorExit.Delay = _delay;
            OpenUiDocuments.Source = _source;
            ProjectActivity.Override = _activity;
            StageUtility.GoToMainStage();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        [Test]
        public void Quitting_needs_the_administrative_level_which_is_off_by_default_and_never_runs_in_a_batch()
        {
            var tool = Candidates().Select(c => c.Item2).Single();
            Assert.That(tool.Access, Is.EqualTo(AccessLevel.Administrative));
            Assert.That(tool.Destructive, Is.True);
            Assert.That(tool.AllowInBatch, Is.False);
            Assert.That(tool.Modes, Is.EqualTo(ToolModes.Edit));

            var denied = Assert.Throws<ToolException>(() => _bridge.Enqueue("r0", "quit_editor", new JObject()));

            Assert.That(denied.Code, Is.EqualTo(ToolErrorCodes.AccessDenied));
            Assert.That(EditorExit.IsPending, Is.False);
        }

        [Test]
        public void The_answer_comes_first_and_the_editor_closes_when_the_time_is_up_exactly_once()
        {
            _bridge.Policy.SetLevel(AccessLevel.Administrative, true);

            var data = Ok(new { });

            Assert.That((bool)data["closing"], Is.True);
            Assert.That((double)data["inSeconds"], Is.EqualTo(1.5));
            Assert.That(EditorExit.IsPending, Is.True, "Kept in the session of the editor, so a reload of the scripts does not lose it.");
            Assert.That(_exits, Is.Empty, "The editor has answered before it closes.");
            EditorExit.Tick();
            Assert.That(_exits, Is.Empty, "Not yet.");

            _now += TimeSpan.FromSeconds(2);
            EditorExit.Tick();
            EditorExit.Tick();

            Assert.That(_exits, Is.EqualTo(new[] { 0 }));
            Assert.That(EditorExit.IsPending, Is.False);
        }

        [Test]
        public void A_second_call_while_the_editor_closes_asks_for_nothing_more()
        {
            _bridge.Policy.SetLevel(AccessLevel.Administrative, true);
            Ok(new { });
            _now += TimeSpan.FromSeconds(1);

            var again = Ok(new { });

            Assert.That((bool)again["alreadyClosing"], Is.True);
            Assert.That((double)again["inSeconds"], Is.EqualTo(0.5).Within(0.01), "The time of the first call goes on.");
            _now += TimeSpan.FromSeconds(1);
            EditorExit.Tick();
            EditorExit.Tick();
            Assert.That(_exits, Is.EqualTo(new[] { 0 }));
        }

        [Test]
        public void Emergency_Stop_refuses_it_and_nothing_is_scheduled()
        {
            _bridge.Policy.SetLevel(AccessLevel.Administrative, true);
            _bridge.Policy.Stop("test");

            // Refused on the way in, before the command is queued.
            var error = Assert.Throws<ToolException>(() => _bridge.Enqueue("r0", "quit_editor", new JObject()));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.AgentStopped));
            Assert.That(error.Hint, Does.Contain("Start"));
            Assert.That(EditorExit.IsPending, Is.False);
            _now += TimeSpan.FromSeconds(5);
            EditorExit.Tick();
            Assert.That(_exits, Is.Empty);
        }

        [Test]
        public void Emergency_Stop_between_the_answer_and_the_exit_keeps_the_editor_open()
        {
            _bridge.Policy.SetLevel(AccessLevel.Administrative, true);
            Ok(new { });
            AgentSignals.RaiseStopped();
            _now += TimeSpan.FromSeconds(5);
            EditorExit.Tick();
            Assert.That(EditorExit.IsPending, Is.False);

            // The same when only the state is there, such as after a reload of the scripts.
            var stopped = AgentSignals.IsStopped;
            Ok(new { });
            _now += TimeSpan.FromSeconds(5);
            AgentSignals.IsStopped = () => true;
            try
            {
                EditorExit.Tick();
            }
            finally
            {
                AgentSignals.IsStopped = stopped;
            }

            EditorExit.Tick();
            Assert.That(_exits, Is.Empty, "Start does not bring the exit back.");
        }

        [Test]
        public void Change_of_the_packages_that_waits_stops_it()
        {
            _bridge.Policy.SetLevel(AccessLevel.Administrative, true);
            ProjectActivity.Override = ProjectChange.Describe;
            ProjectChange.Begin("r7", "the packages are being changed", TimeSpan.FromMinutes(1));
            try
            {
                Fails(new { }, ToolErrorCodes.WrongEditorState, "packages are being changed, request r7");
            }
            finally
            {
                ProjectChange.Clear();
            }
        }

        [Test]
        public void A_scene_with_unsaved_changes_stops_it_and_the_answer_names_the_scene()
        {
            _bridge.Policy.SetLevel(AccessLevel.Administrative, true);
            new GameObject("Unsaved work");
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());

            var error = Fails(new { }, ToolErrorCodes.SceneDirty, "unsaved changes");

            Assert.That(error.Message, Does.Contain("never saved"));
            Assert.That(error.Hint, Does.Contain("save_scene"));
            Assert.That(EditorExit.IsPending, Is.False);
        }

        [Test]
        public void A_prefab_with_unsaved_changes_in_Prefab_Mode_stops_it()
        {
            _bridge.Policy.SetLevel(AccessLevel.Administrative, true);
            AssetDatabase.CreateFolder("Assets", "AiBridgeLifecycleTests");
            var go = new GameObject("Tree");
            PrefabUtility.SaveAsPrefabAsset(go, Folder + "/Tree.prefab");
            Object.DestroyImmediate(go);
            var stage = PrefabStageUtility.OpenPrefab(Folder + "/Tree.prefab");
            new GameObject("Branch").transform.SetParent(stage.prefabContentsRoot.transform);
            EditorSceneManager.MarkSceneDirty(stage.scene);

            var error = Fails(new { }, ToolErrorCodes.SceneDirty, Folder + "/Tree.prefab");

            Assert.That(error.Message, Does.Contain("Prefab Mode"));
            Assert.That(EditorExit.IsPending, Is.False);
        }

        [Test]
        public void An_asset_with_changes_that_are_not_saved_stops_it()
        {
            _bridge.Policy.SetLevel(AccessLevel.Administrative, true);
            AssetDatabase.CreateFolder("Assets", "AiBridgeLifecycleTests");
            var material = new Material(Shader.Find("Hidden/InternalErrorShader"));
            AssetDatabase.CreateAsset(material, Folder + "/Wood.mat");
            AssetDatabase.SaveAssets();
            Assert.That(UnsavedAssets.Find(p => p.StartsWith(Folder)), Is.Empty, "The asset is saved: nothing in the way yet.");
            material.color = Color.red;
            EditorUtility.SetDirty(material);

            var error = Fails(new { }, ToolErrorCodes.SceneDirty, Folder + "/Wood.mat");

            Assert.That(error.Hint, Does.Contain("ask the user").Or.Contain("Ask the user"));
            Assert.That(EditorExit.IsPending, Is.False);
        }

        [Test]
        public void A_document_of_UI_Builder_with_unsaved_changes_stops_it_and_so_does_one_that_cannot_be_read()
        {
            _bridge.Policy.SetLevel(AccessLevel.Administrative, true);
            var state = new OpenUiDocuments.State { Unsaved = true };
            state.Documents.Add("Assets/Menu.uxml");
            OpenUiDocuments.Source = () => state;

            Fails(new { }, ToolErrorCodes.SceneDirty, "Assets/Menu.uxml");

            OpenUiDocuments.Source = () => new OpenUiDocuments.State { Problem = "no class BuilderDocument" };
            Fails(new { }, ToolErrorCodes.SceneDirty, "cannot be told");

            OpenUiDocuments.Source = () => throw new MissingMemberException("gone");
            Fails(new { }, ToolErrorCodes.SceneDirty, "MissingMemberException");

            OpenUiDocuments.Source = () => new OpenUiDocuments.State();
            Ok(new { });
        }

        [Test]
        public void Tests_or_a_build_that_go_on_stop_it()
        {
            _bridge.Policy.SetLevel(AccessLevel.Administrative, true);
            ProjectActivity.Override = () => "tests are running";

            var error = Fails(new { }, ToolErrorCodes.WrongEditorState, "tests are running");

            Assert.That(error.Message, Does.Contain("The editor is not closed"));
            Assert.That(EditorExit.IsPending, Is.False);
        }

        [Test]
        public void Work_that_appears_in_the_second_before_the_exit_stops_the_exit()
        {
            _bridge.Policy.SetLevel(AccessLevel.Administrative, true);
            Ok(new { });
            new GameObject("The user was quick");
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());

            _now += TimeSpan.FromSeconds(2);
            EditorExit.Tick();

            Assert.That(_exits, Is.Empty, "A modal question of Unity, or lost work, is worse than a restart that does not happen.");
            Assert.That(EditorExit.IsPending, Is.False, "It does not try again: the caller has to ask once more.");
        }

        [Test]
        public void A_quit_that_is_pending_is_found_again_after_a_reload_of_the_scripts_from_the_session_state()
        {
            _bridge.Policy.SetLevel(AccessLevel.Administrative, true);
            Ok(new { });

            // What a reload keeps is the session state, not the static fields.
            Assert.That(SessionState.GetString("UnityAiBridge.QuitAt", ""), Is.EqualTo((_now + TimeSpan.FromSeconds(1.5)).Ticks.ToString()));
            EditorExit.Cancel();
            Assert.That(SessionState.GetString("UnityAiBridge.QuitAt", ""), Is.Empty, "The editor that starts next has no such session.");
        }

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(EditorLifecycleTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private ResultMessage Call(object args)
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue("r" + ++_number, "quit_editor", JObject.FromObject(args));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            return _bridge.Results.Last();
        }

        private JToken Ok(object args)
        {
            var result = Call(args);
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            return result.Data;
        }

        private ErrorInfo Fails(object args, string code, string text)
        {
            var result = Call(args);
            Assert.That(result.Ok, Is.False, "quit_editor should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            Assert.That(result.Error.Message, Does.Contain(text));
            return result.Error;
        }
    }
}
