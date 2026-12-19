using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.BuiltinTools;
using UnityAiBridge.Editor.Dispatching;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Tests.Registry;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tests.Components;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests.Dispatching
{
    /// <summary>A dry run tells what would happen and leaves nothing: the state of the editor is compared before and after.</summary>
    public class DryRunTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.dryrun";
        private const string Folder = "Assets/AiBridgeDryRunTests";
        private const string Level = Folder + "/Level.unity";
        private const string Enemy = Folder + "/Enemy.prefab";

        private DispatcherHarness _bridge;
        private int _number;
        private EnterPlayModeOptions _options;
        private bool _optionsEnabled;

        [SetUp]
        public void SetUp()
        {
            _options = EditorSettings.enterPlayModeOptions;
            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeDryRunTests");
            var enemy = new GameObject("Enemy");
            PrefabUtility.SaveAsPrefabAsset(enemy, Enemy);
            Object.DestroyImmediate(enemy);

            var target = new GameObject("Target", typeof(BoxCollider), typeof(PropertyProbe));
            new GameObject("Child").transform.SetParent(target.transform);
            PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(Enemy));
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Level);
            Undo.ClearAll();
            Selection.activeGameObject = GameObject.Find("/Target/Child");
            Undo.IncrementCurrentGroup();
            Methods.SeenDryRun = null;
            _bridge = new DispatcherHarness(PrefsKey, Tools(), BatchTests.ProjectRoot(), recordChanges: true);
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            EditorSettings.enterPlayModeOptions = _options;
            EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
            _bridge.Dispose();
            Selection.objects = new Object[0];
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        private static IEnumerable<TestCaseData> Calls()
        {
            TestCaseData Case(string tool, object args)
            {
                return new TestCaseData(tool, JObject.FromObject(args)).SetName("Dry_run_leaves_no_trace: " + tool);
            }

            yield return Case("create_game_object", new { name = "New", parent = "/Target", primitive = "Cube", components = new[] { "Rigidbody" } });
            yield return Case("delete_game_object", new { target = "/Target" });
            yield return Case("set_transform", new { target = "/Target/Child", name = "Other", parent = "/Enemy", position = new { x = 1, y = 2, z = 3 } });
            yield return Case("duplicate_game_objects", new { targets = new[] { "/Target", "/Enemy" } });
            yield return Case("update_game_objects", new { targets = new[] { "/Target", "/Enemy" }, changes = new { active = false } });
            yield return Case("add_component", new { target = "/Enemy", type = "BoxCollider" });
            yield return Case("remove_component", new { target = "/Target", component = "BoxCollider" });
            yield return Case("set_component_property", new { target = "/Target", component = "BoxCollider", properties = new { m_IsTrigger = true } });
            yield return Case("set_component_property", new { target = "/Enemy", component = "Transform", properties = new { m_LocalPosition = new { x = 4, y = 0, z = 0 } } });
        }

        [TestCaseSource(nameof(Calls))]
        public void Dry_run_leaves_no_trace(string tool, JObject args)
        {
            AssertNoTrace(() =>
            {
                var message = Try(tool, args);

                Assert.That(message.Ok, Is.True, message.Error?.Message);
                Assert.That(message.DryRun, Is.True);
                Assert.That(message.Persistent, Is.False);
                Assert.That(message.Data, Is.Not.Null, "It tells what would happen.");
            });
        }

        [Test]
        public void The_same_call_without_dry_run_does_leave_a_trace()
        {
            // Shows that the comparison of these tests sees something.
            var before = State();

            _bridge.Enqueue("real", "set_transform", JObject.FromObject(new { target = "/Enemy", position = new { x = 1, y = 0, z = 0 } }));
            _bridge.Update();

            Assert.That(_bridge.Results.Single().Ok, Is.True);
            Assert.That(_bridge.Results.Single().DryRun, Is.False);
            Assert.That(State(), Is.Not.EqualTo(before));
        }

        [Test]
        public void Steps_of_a_dry_batch_see_what_the_steps_before_have_made()
        {
            AssertNoTrace(() =>
            {
                var message = Try("execute_batch", BatchTests.Args(
                    true,
                    ("create_game_object", new { name = "New" }),
                    ("create_game_object", new { name = "Inner", parent = "$steps[0].id" }),
                    ("set_transform", new { target = "$steps[1].id", position = new { x = 1, y = 2, z = 3 } }),
                    ("get_game_object", new { target = "/New/Inner" })));

                Assert.That(message.Ok, Is.True, message.Error?.Message);
                var steps = (JArray)message.Data["steps"];
                Assert.That(steps.Select(s => (bool)s["ok"]), Is.EqualTo(new[] { true, true, true, true }));
                Assert.That((string)steps[3]["data"]["path"], Is.EqualTo("/New/Inner"));
                Assert.That((float)steps[3]["data"]["transform"]["localPosition"]["y"], Is.EqualTo(2));
                Assert.That((bool)message.Data["rolledBack"], Is.True);
                Assert.That(message.Data["remainingFiles"], Is.Empty);
            });
        }

        [Test]
        public void Failed_dry_run_leaves_no_trace()
        {
            AssertNoTrace(() =>
            {
                var message = Try("execute_batch", BatchTests.Args(
                    true, ("create_game_object", new { name = "New" }), ("set_transform", new { target = "/Nobody", name = "A" })));

                Assert.That(message.Error.Code, Is.EqualTo(ErrorCodes.ObjectNotFound));
                Assert.That(message.DryRun, Is.True);
                Assert.That((bool)message.Data["rolledBack"], Is.True);
            });
        }

        [Test]
        public void Undo_groups_that_the_tool_opens_itself_are_reverted_too()
        {
            AssertNoTrace(() => Assert.That(Try("OpenGroups", new JObject()).Ok, Is.True));
        }

        [Test]
        public void Scene_with_unsaved_work_stays_unsaved()
        {
            new GameObject("ByUser");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());

            AssertNoTrace(() => Assert.That(Try("delete_game_object", new JObject { ["target"] = "/ByUser" }).Ok, Is.True));

            Assert.That(SceneManager.GetActiveScene().isDirty, Is.True);
        }

        [UnityTest]
        public IEnumerator Tool_learns_that_it_is_a_dry_run()
        {
            Assert.That(Try("Look", new JObject()).Ok, Is.True);
            Assert.That(Methods.SeenDryRun, Is.True);

            _bridge.Enqueue("real", "Look");
            for (var i = 0; i < 20 && _bridge.Results.Count() < 2; i++)
            {
                // The changes of the dry run are told a little later, and must not be taken for those of the next command.
                yield return null;
                _bridge.Update();
            }

            Assert.That(_bridge.Entry("real").DryRun, Is.Not.True);
            Assert.That(Methods.SeenDryRun, Is.False);
        }

        // ----- refusals -----

        [Test]
        public void Tool_that_has_not_declared_it_is_refused()
        {
            AssertNoTrace(() =>
            {
                var error = Assert.Throws<ToolException>(() => _bridge.Invoker.Prepare("create_folder", new JObject { ["path"] = Folder + "/Sub" }, true));

                Assert.That(error.Code, Is.EqualTo(ErrorCodes.InvalidArguments));
                Assert.That(error.Message, Does.Contain("'create_folder'").And.Contain("dry run"));
            });
        }

        [Test]
        public void Batch_names_all_the_tools_that_cannot_be_tried()
        {
            AssertNoTrace(() =>
            {
                var message = Try("execute_batch", BatchTests.Args(
                    true,
                    ("create_game_object", new { name = "New" }),
                    ("create_folder", new { path = Folder + "/Sub" }),
                    ("get_game_object", new { target = "/Target" }),
                    ("save_scene", new { }),
                    ("create_folder", new { path = Folder + "/Sub2" })));

                Assert.That(message.Error.Code, Is.EqualTo(ErrorCodes.InvalidArguments));
                Assert.That(message.Error.Message, Does.Contain("do not support it: create_folder, save_scene."));
                Assert.That(message.Data, Is.Null);
            });
        }

        [Test]
        public void Prefab_file_is_not_changed_by_a_dry_run()
        {
            AssertNoTrace(() =>
            {
                var message = Try("add_component", JObject.FromObject(new { target = Enemy + "#/Enemy", type = "BoxCollider" }));

                Assert.That(message.Error.Code, Is.EqualTo(ErrorCodes.InvalidArguments));
                Assert.That(message.Error.Message, Does.Contain("only with objects of open scenes"));
            });
        }

        [Test]
        public void Tool_that_writes_a_file_in_spite_of_its_declaration_is_stopped()
        {
            LogAssert.Expect(LogType.Error, new Regex("Tool 'WriteFile' failed"));

            AssertNoTrace(() => Assert.That(Try("WriteFile", new JObject { ["path"] = Folder + "/a.txt" }).Error.Code, Is.EqualTo(ErrorCodes.ToolFailed)));
        }

        [Test]
        public void Tool_that_goes_on_after_its_call_is_stopped()
        {
            AssertNoTrace(() => Assert.That(Try("StartWaiting", new JObject()).Error.Message, Does.Contain("a dry run cannot wait")));

            Assert.That(_bridge.Store.Completions.Pending, Is.Empty);
        }

        [Test]
        public void Redo_steps_of_the_user_are_not_lost()
        {
            Undo.RecordObject(GameObject.Find("/Target").transform, "Move");
            GameObject.Find("/Target").transform.position = Vector3.one;
            Undo.FlushUndoRecordObjects();
            Undo.IncrementCurrentGroup();
            Undo.PerformUndo();

            var message = Try("delete_game_object", new JObject { ["target"] = "/Target" });

            Assert.That(message.Error.Code, Is.EqualTo(ErrorCodes.WrongEditorState));
            Undo.PerformRedo();
            Assert.That(GameObject.Find("/Target").transform.position, Is.EqualTo(Vector3.one));
        }

        [Test]
        public void Dry_run_is_refused_when_unity_does_not_tell_about_redo_steps()
        {
            var previous = DryRunGuard.HasRedo;
            DryRunGuard.HasRedo = () => null;
            try
            {
                var message = Try("create_game_object", new JObject { ["name"] = "New" });

                Assert.That(message.Error.Code, Is.EqualTo(ErrorCodes.WrongEditorState));
                Assert.That(message.Error.Message, Does.Contain("does not tell"));
            }
            finally
            {
                DryRunGuard.HasRedo = previous;
            }
        }

        [UnityTest]
        public IEnumerator Dry_run_is_refused_in_play_mode()
        {
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            yield return new EnterPlayMode(false);

            var message = Try("create_game_object", new JObject { ["name"] = "New" });

            Assert.That(message.Error.Code, Is.EqualTo(ErrorCodes.WrongEditorState));
            Assert.That(GameObject.Find("New"), Is.Null);
            yield return new ExitPlayMode();
        }

        // ----- journal -----

        [Test]
        public void Dry_run_is_in_the_journal_as_one_and_cannot_be_undone()
        {
            Try("create_game_object", new JObject { ["name"] = "New" });

            var entry = _bridge.Entry("d1");
            Assert.That(entry.DryRun, Is.True);
            Assert.That(entry.Status, Is.EqualTo(CommandStatus.Succeeded));
            Assert.That(entry.ChangedObjects, Is.Null.Or.Empty);
            Assert.That(_bridge.Store.Journal.ReadResult("d1").DryRun, Is.True);
            var error = Assert.Throws<ToolException>(() =>
                new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert("d1", false, false));
            Assert.That(error.Message, Does.Contain("dry run"));
        }

        // ----- declaration -----

        [TestCase(AccessLevel.AssetWrite, true)]
        [TestCase(AccessLevel.ReadOnly, true)]
        [TestCase(AccessLevel.SceneWrite, false)]
        public void Only_a_tool_that_undo_covers_can_declare_it(AccessLevel access, bool usesUndo)
        {
            AssertNotRegistered(nameof(Methods.Look), new BridgeToolAttribute("look", "Test.") { Access = access, UsesUndo = usesUndo, SupportsDryRun = true });
        }

        [Test]
        public void Task_and_an_own_parameter_of_that_name_exclude_the_declaration()
        {
            AssertNotRegistered(nameof(Methods.Later), new BridgeToolAttribute("later", "Test.") { SupportsDryRun = true });
            AssertNotRegistered(nameof(Methods.OwnParameter), new BridgeToolAttribute("own", "Test.") { SupportsDryRun = true });
        }

        // ----- helpers -----

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Tools()
        {
            var tools = BatchTests.Tools();
            foreach (var name in new[] { nameof(Methods.Look), nameof(Methods.WriteFile), nameof(Methods.StartWaiting), nameof(Methods.OpenGroups) })
            {
                tools.RemoveAll(t => t.Item2.Name == name);
                tools.Add(ToolTestHelper.Candidate(typeof(Methods), name, new BridgeToolAttribute(name, "Test.") { SupportsDryRun = true }));
            }

            return tools;
        }

        private static void AssertNotRegistered(string method, BridgeToolAttribute attribute)
        {
            LogAssert.Expect(LogType.Error, new Regex("SupportsDryRun"));

            var registry = ToolRegistry.Build(new[] { ToolTestHelper.Candidate(typeof(Methods), method, attribute) });

            Assert.That(registry.Tools, Is.Empty);
        }

        private ResultMessage Try(string tool, JObject args)
        {
            var id = "d" + ++_number;
            _bridge.Enqueue(id, tool, args, dryRun: true);
            _bridge.Update();
            return _bridge.Results.Single(r => r.RequestId == id);
        }

        private static void AssertNoTrace(Action action)
        {
            var before = State();

            action();

            Assert.That(State(), Is.EqualTo(before));
        }

        /// <summary>The objects with all their values, the flags, the selection, the Undo stack, the files and the settings of the bridge.</summary>
        private static string State()
        {
            var scene = SceneManager.GetActiveScene();
            var objects = scene.GetRootGameObjects().SelectMany(r => r.GetComponentsInChildren<Transform>(true)).Select(t =>
                $"{t.gameObject.GetInstanceID()} {EditorJsonUtility.ToJson(t.gameObject)} "
                + string.Join(" ", t.GetComponents<Component>().Select(c => $"{c.GetInstanceID()} {EditorJsonUtility.ToJson(c)}"))
                + $" overrides: {string.Join(",", (PrefabUtility.IsPartOfPrefabInstance(t) ? PrefabUtility.GetPropertyModifications(t.gameObject) : null)?.Select(m => m.propertyPath + "=" + m.value) ?? new string[0])}");
            var undo = new List<string>();
            var redo = new List<string>();
            typeof(Undo).GetMethod("GetRecords", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic, null, new[] { typeof(List<string>), typeof(List<string>) }, null)!
                .Invoke(null, new object[] { undo, redo });
            var files = Directory.GetFiles(Path.Combine(BatchTests.ProjectRoot(), Folder), "*", SearchOption.AllDirectories)
                .OrderBy(f => f, StringComparer.Ordinal).Select(f => $"{f} {File.GetLastWriteTimeUtc(f).Ticks} {new FileInfo(f).Length}");
            return string.Join(
                "\n",
                new[]
                {
                    "dirty: " + scene.isDirty, "scenes: " + SceneManager.sceneCount, "selection: " + string.Join(",", Selection.instanceIDs), "active: " + Selection.activeInstanceID,
                    "undo: " + string.Join(",", undo), "redo: " + string.Join(",", redo),
                    "access: " + EditorPrefs.GetString(PrefsKey, "")
                }.Concat(objects).Concat(files));
        }

        private sealed class Waiting : IResumableCompletion
        {
            public bool TryComplete(ToolContext ctx, JObject state, out ToolResult result)
            {
                result = null;
                return false;
            }

            public void Cancel(JObject state)
            {
            }
        }

        private static class Methods
        {
            public static bool? SeenDryRun { get; set; }

            public static ToolResult Look(ToolContext context)
            {
                SeenDryRun = context.IsDryRun;
                return ToolResult.Ok();
            }

            public static ToolResult OpenGroups()
            {
                Undo.RegisterCreatedObjectUndo(new GameObject("One"), "Create");
                Undo.IncrementCurrentGroup();
                Undo.SetCurrentGroupName("By the tool");
                Undo.RegisterCreatedObjectUndo(new GameObject("Two"), "Create");
                Undo.IncrementCurrentGroup();
                return ToolResult.Ok();
            }

            public static ToolResult WriteFile(ToolContext context, string path)
            {
                context.Files.RegisterCreated(path);
                File.WriteAllText(Path.Combine(BatchTests.ProjectRoot(), path), "x");
                return ToolResult.Ok();
            }

            public static ToolResult StartWaiting() => ToolResult.CompleteWhen<Waiting>(new { what = "x" }, TimeSpan.FromSeconds(30));

            public static Task<ToolResult> Later() => Task.FromResult(ToolResult.Ok());

            public static ToolResult OwnParameter(bool dryRun) => ToolResult.Ok(dryRun);
        }
    }
}
