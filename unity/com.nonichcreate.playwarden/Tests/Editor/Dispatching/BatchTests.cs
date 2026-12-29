using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playwarden.Editor.BuiltinTools;
using Playwarden.Editor.Dispatching;
using Playwarden.Editor.Journal;
using Playwarden.Editor.Registry;
using Playwarden.Editor.Tests.History;
using Playwarden.Editor.Tests.Registry;
using Playwarden.Protocol;
using Playwarden.Sdk;
using Playwarden.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Playwarden.Editor.Tests.Dispatching
{
    /// <summary>execute_batch through the real dispatcher, with the real tools, objects, files and Undo.</summary>
    public class BatchTests
    {
        private const string PrefsKey = "Playwarden.tests.batch";
        private const string Folder = "Assets/PlaywardenBatchTests";
        private const string Enemy = Folder + "/Enemy.prefab";

        private DispatcherHarness _bridge;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "PlaywardenBatchTests");
            Undo.ClearAll();
            Methods.Reset();
            _bridge = new DispatcherHarness(PrefsKey, Tools(), ProjectRoot(), recordChanges: true);
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            Methods.Reset();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        // ----- steps and references -----

        [Test]
        public void Steps_use_the_results_of_earlier_steps_and_are_one_undo_step()
        {
            var before = new GameObject("Before");
            Undo.RegisterCreatedObjectUndo(before, "Create");
            Undo.IncrementCurrentGroup();

            var answer = Succeed(
                ("create_game_object", new { name = "Root" }),
                ("create_game_object", new { name = "Child", parent = "$steps[0].id", primitive = "Cube" }),
                ("set_transform", new { target = "$steps[1].id", position = new { x = 1, y = 2, z = 3 } }),
                ("set_component_property", new { target = "$steps[1].id", component = "BoxCollider", properties = new { m_IsTrigger = true } }),
                ("get_game_object", new { target = "$steps[1].id" }));

            var child = GameObject.Find("/Root/Child");
            Assert.That(child.transform.localPosition, Is.EqualTo(new Vector3(1, 2, 3)));
            Assert.That(child.GetComponent<BoxCollider>().isTrigger, Is.True);
            var steps = (JArray)answer.Data["steps"];
            Assert.That(steps.Select(s => (bool)s["ok"]), Is.All.True);
            Assert.That(steps.Count, Is.EqualTo(5));
            Assert.That((string)steps[4]["data"]["path"], Is.EqualTo("/Root/Child"));
            Assert.That((bool)answer.Data["rolledBack"], Is.False);
            Assert.That(answer.Data["remainingFiles"], Is.Empty);

            Undo.PerformUndo();

            Assert.That(SceneManager.GetActiveScene().GetRootGameObjects(), Is.EqualTo(new[] { before }), "One step takes back the whole batch and nothing else.");
        }

        [UnityTest]
        public IEnumerator Batch_is_one_command_in_the_journal_and_in_the_history()
        {
            var id = Run(Args(true, ("create_game_object", new { name = "A" }), ("create_game_object", new { name = "B" }), ("create_folder", new { path = Folder + "/Sub" })));
            Assert.That(Result(id).Ok, Is.True, Result(id).Error?.Message);
            yield return Settle();

            var entry = _bridge.Entry(id);
            Assert.That(_bridge.Store.Journal.Entries.Count, Is.EqualTo(1));
            Assert.That(entry.ChangedObjects.Select(o => (o.Target, o.Change)), Is.EquivalentTo(new[] { ("/A", "created"), ("/B", "created") }));
            Assert.That(entry.ChangedFiles.Select(f => f.Path), Is.EqualTo(new[] { Folder + "/Sub/" }));
            Assert.That(entry.Demanded, Is.EqualTo(new[] { AccessLevel.AssetWrite }), "An undo writes files too, so it needs the level of the steps.");
            Assert.That(Result(id).Persistent, Is.True);

            _bridge.Policy.SetLevel(AccessLevel.AssetWrite, false);
            Assert.That(Assert.Throws<ToolException>(() => Revert(id)).Code, Is.EqualTo(ErrorCodes.AccessDenied));
            _bridge.Policy.SetLevel(AccessLevel.AssetWrite, true);
            Revert(id);

            Assert.That(SceneManager.GetActiveScene().rootCount, Is.Zero);
            Assert.That(Directory.Exists(Full(Folder + "/Sub")), Is.False);
        }

        [Test]
        public void Batch_changes_a_prefab_and_the_scene_and_is_undone_as_a_whole()
        {
            MakePrefab();
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(Enemy));
            Undo.ClearAll();
            var before = File.ReadAllText(Full(Enemy));

            var id = Run(Args(
                true,
                ("create_game_object", new { name = "First" }),
                ("create_game_object", new { name = "Arm", parent = Enemy + "#/Enemy" }),
                // The object is in the file by now.
                ("add_component", new { target = "$steps[1].id", type = "BoxCollider" }),
                ("set_transform", new { target = "/Enemy", position = new { x = 5, y = 0, z = 0 } }),
                ("create_game_object", new { name = "Last", parent = "$steps[0].id" })));

            Assert.That(Result(id).Ok, Is.True, Result(id).Error?.Message);
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(Enemy).transform.Find("Arm").GetComponent<BoxCollider>(), Is.Not.Null);
            Assert.That(instance.transform.Find("Arm"), Is.Not.Null);
            Assert.That(GameObject.Find("/First/Last"), Is.Not.Null);
            Assert.That(_bridge.Entry(id).Demanded, Does.Contain(AccessLevel.AssetWrite));

            Revert(id);
            AssetDatabase.Refresh();

            Assert.That(File.ReadAllText(Full(Enemy)), Is.EqualTo(before));
            Assert.That(SceneManager.GetActiveScene().GetRootGameObjects().Select(g => g.name), Is.EqualTo(new[] { "Enemy" }));
            Assert.That(instance.transform.localPosition, Is.EqualTo(Vector3.zero), "The prefab step did not take the steps of the scene off the Undo stack.");
        }

        [Test]
        public void Pictures_of_the_steps_come_with_the_answer_up_to_a_limit()
        {
            var steps = Enumerable.Range(0, BatchRunner.MaxPictures + 1).Select(_ => ("Picture", (object)new { })).ToArray();

            var answer = Succeed(steps);

            Assert.That(answer.Images.Count, Is.EqualTo(BatchRunner.MaxPictures));
            var given = (JArray)answer.Data["steps"];
            Assert.That(given.Take(BatchRunner.MaxPictures).Select(s => (int)s["image"]), Is.EqualTo(Enumerable.Range(0, BatchRunner.MaxPictures)));
            Assert.That(given.Last["image"], Is.Null);
            Assert.That((string)given.Last["note"], Does.Contain("left out"));
        }

        [Test]
        public void Progress_grows_over_all_steps()
        {
            Run(Args(true, ("Nothing", new { }), ("Nothing", new { })));

            var progress = _bridge.Answers.OfType<ProgressMessage>().First();

            Assert.That(progress.Message, Does.StartWith("steps[0] ('Nothing')"));
        }

        // ----- failures -----

        [Test]
        public void Failure_in_the_middle_reverts_objects_and_files()
        {
            MakePrefab();
            var prefab = File.ReadAllText(Full(Enemy));
            Undo.ClearAll();

            var id = Run(Args(
                true,
                ("create_game_object", new { name = "A" }),
                ("create_folder", new { path = Folder + "/Sub" }),
                ("add_component", new { target = Enemy + "#/Enemy", type = "BoxCollider" }),
                ("get_scene_hierarchy", new { }),
                ("set_transform", new { target = "/Nobody", name = "B" }),
                ("create_game_object", new { name = "C" })));

            var message = Result(id);
            Assert.That(message.Ok, Is.False);
            Assert.That(message.Error.Code, Is.EqualTo(ErrorCodes.ObjectNotFound), "The code of the step that has failed.");
            Assert.That(message.Error.Message, Does.StartWith("steps[4] ('set_transform') failed: ").And.Contain("reverted"));
            var steps = (JArray)message.Data["steps"];
            Assert.That(steps.Select(s => (bool)s["ok"]), Is.EqualTo(new[] { true, true, true, true, false }));
            Assert.That((string)steps[4]["error"]["code"], Is.EqualTo(ErrorCodes.ObjectNotFound));
            Assert.That(steps[0]["data"], Is.Null, "Its id leads to nothing.");
            Assert.That(steps[3]["data"], Is.Not.Null, "What was read is still true for that moment.");
            Assert.That((int)message.Data["notRun"], Is.EqualTo(1));
            Assert.That((bool)message.Data["rolledBack"], Is.True);
            Assert.That(message.Data["remainingFiles"], Is.Empty);
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.Zero);
            Assert.That(Directory.Exists(Full(Folder + "/Sub")), Is.False);
            Assert.That(File.ReadAllText(Full(Enemy)), Is.EqualTo(prefab));
            Assert.That(_bridge.Entry(id).RolledBack, Is.True);
            Assert.That(_bridge.Store.Journal.ReadResult(id).Data["steps"].Count(), Is.EqualTo(5), "get_operation tells the same.");
        }

        [Test]
        public void Unexpected_exception_of_a_step_stops_the_batch_too()
        {
            LogAssert.Expect(LogType.Error, new Regex("Tool 'Crash' failed, request"));

            var message = Result(Run(Args(true, ("create_game_object", new { name = "A" }), ("Crash", new { }))));

            Assert.That(message.Error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
            Assert.That(message.Error.Message, Does.Contain("steps[1] ('Crash')").And.Contain("boom"));
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.Zero);
        }

        [Test]
        public void Without_stop_only_the_failed_step_is_reverted_and_its_files_are_named()
        {
            var answer = Result(Run(Args(
                false,
                ("create_game_object", new { name = "A" }),
                ("CreateWriteAndFail", new { path = Folder + "/left.txt" }),
                ("create_folder", new { path = Folder + "/Kept" }),
                ("set_transform", new { target = "$steps[1].id", name = "X" }),
                ("create_game_object", new { name = "B", parent = "$steps[0].id" }))));

            Assert.That(answer.Ok, Is.True, answer.Error?.Message);
            var steps = (JArray)answer.Data["steps"];
            Assert.That(steps.Select(s => (bool)s["ok"]), Is.EqualTo(new[] { true, false, true, false, true }));
            Assert.That((string)steps[3]["error"]["message"], Does.Contain("steps[1] failed"));
            Assert.That(GameObject.Find("/A/B"), Is.Not.Null);
            Assert.That(GameObject.Find("Doomed"), Is.Null, "What the failed step has changed in the scene is reverted.");
            Assert.That((bool)answer.Data["rolledBack"], Is.False);
            Assert.That(answer.Data["remainingFiles"].Select(f => (string)f), Is.EqualTo(new[] { Folder + "/left.txt" }));
            Assert.That(File.Exists(Full(Folder + "/left.txt")), Is.True);
        }

        [Test]
        public void Files_that_cannot_be_brought_back_are_named()
        {
            File.WriteAllText(Full(Folder + "/locked.txt"), "old");
            LogAssert.Expect(LogType.Error, new Regex("were not restored after its failure"));

            var message = Result(Run(Args(true, ("WriteAndHold", new { path = Folder + "/locked.txt" }), ("Fail", new { }))));
            Methods.Reset();

            Assert.That((bool)message.Data["rolledBack"], Is.False);
            Assert.That(message.Data["remainingFiles"].Select(f => (string)f), Is.EqualTo(new[] { Folder + "/locked.txt" }));
            Assert.That(message.Error.Message, Does.Contain("not restored").And.Not.Contain("is reverted"));
        }

        [Test]
        public void Work_of_the_user_that_a_step_has_saved_is_not_lost_when_a_later_one_fails()
        {
            const string path = Folder + "/Level.unity";
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), path);
            new GameObject("ByUser");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            var old = File.ReadAllText(Full(path));

            var message = Result(Run(Args(true, ("create_game_object", new { name = "A" }), ("save_scene", new { }), ("Fail", new { }))));

            Assert.That(GameObject.Find("ByUser"), Is.Not.Null);
            Assert.That(GameObject.Find("A"), Is.Null);
            Assert.That(File.ReadAllText(Full(path)), Is.EqualTo(old));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.True, "The file has no longer what the scene has.");
            var kept = Regex.Match(message.Error.Message, @"kept in: (.+) \(Assets").Groups[1].Value;
            Assert.That(File.ReadAllText(kept), Does.Contain("ByUser"));
        }

        [Test]
        public void Work_that_undo_does_not_cover_is_named_after_a_failure()
        {
            var message = Result(Run(Args(true, ("SteerEditor", new { }), ("create_folder", new { path = Folder + "/Sub" }), ("Fail", new { }))));

            Assert.That(message.Error.Message, Does.Contain("Undo does not cover the work of steps[0] ('SteerEditor'):"));
            Assert.That((bool)message.Data["rolledBack"], Is.False);
        }

        [Test]
        public void Step_that_clears_the_undo_history_is_named_when_the_batch_cannot_be_reverted()
        {
            var id = Run(Args(true, ("create_game_object", new { name = "A" }), ("ClearUndo", new { }), ("Fail", new { })));

            Assert.That(GameObject.Find("A"), Is.Not.Null);
            Assert.That(Result(id).Error.Message, Does.Contain("steps[1] ('ClearUndo') has cleared the Undo history").And.Not.Contain("is reverted"));
            Assert.That((bool)Result(id).Data["rolledBack"], Is.False);
            Assert.That(Result(id).Data["steps"][0]["data"], Is.Not.Null, "The object is still there.");
            Assert.That(_bridge.Entry(id).RolledBack, Is.False);
        }

        [Test]
        public void Step_that_clears_the_undo_history_and_is_cancelled_is_not_told_as_reverted()
        {
            Methods.OnCall = () => _bridge.Dispatcher.Cancel("r1");

            var id = Run(Args(true, ("create_game_object", new { name = "A" }), ("ClearUndoAndWaitForCancel", new { })));

            var message = Result(id);
            Assert.That(id, Is.EqualTo("r1"));
            Assert.That(message.Error.Code, Is.EqualTo(ErrorCodes.Cancelled));
            Assert.That(GameObject.Find("A"), Is.Not.Null);
            Assert.That(message.Error.Message, Does.Contain("has cleared the Undo history").And.Not.Contain("is reverted"));
            Assert.That((bool)message.Data["rolledBack"], Is.False);
            Assert.That(_bridge.Entry(id).RolledBack, Is.False);
        }

        [Test]
        public void Cancelled_batch_stops_before_the_next_step_and_is_reverted()
        {
            Methods.OnCall = () => _bridge.Dispatcher.Cancel("r1");

            var id = Run(Args(false, ("create_game_object", new { name = "A" }), ("WaitForCancel", new { }), ("create_game_object", new { name = "B" })));

            var message = Result(id);
            Assert.That(id, Is.EqualTo("r1"));
            Assert.That(message.Error.Code, Is.EqualTo(ErrorCodes.Cancelled));
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.Zero, "Also without stopOnError.");
            Assert.That((bool)message.Data["rolledBack"], Is.True);
            Assert.That(((JArray)message.Data["steps"]).Count, Is.EqualTo(2));
            Assert.That(_bridge.Entry(id).Status, Is.EqualTo(CommandStatus.Cancelled));
        }

        [Test]
        public void Tool_that_waits_without_saying_so_is_told_to_stop()
        {
            var message = Result(Run(Args(true, ("create_game_object", new { name = "A" }), ("StartWaiting", new { }))));

            Assert.That(message.Error.Message, Does.Contain("goes on after its call has returned"));
            Assert.That(Methods.Stopped, Is.EqualTo("until then"));
            Assert.That(_bridge.Store.Completions.Pending, Is.Empty);
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.Zero);
        }

        [Test]
        public void Read_only_step_cannot_demand_more_than_its_own_level()
        {
            LogAssert.Expect(LogType.Error, new Regex("Tool 'ReadAndDemand' failed"));

            var message = Result(Run(Args(true, ("ReadAndDemand", new { }))));

            Assert.That(message.Error.Message, Does.Contain("'ReadAndDemand' is declared ReadOnly"));
        }

        // ----- what is refused before the first step -----

        private static IEnumerable<TestCaseData> Refused()
        {
            TestCaseData Case(string tool, object args, string code, string text)
            {
                return new TestCaseData(tool, JObject.FromObject(args), code, text).SetName("Refused_before_the_start: " + tool + " " + code);
            }

            yield return Case("delete_game_object", new { target = "/Marker" }, ErrorCodes.InvalidArguments, "can destroy data");
            yield return Case("execute_batch", new { steps = new object[0] }, ErrorCodes.InvalidArguments, "cannot be a step of a batch");
            yield return Case("attach_script", new { target = "/Marker", script = "A" }, ErrorCodes.InvalidArguments, "is not allowed in a batch");
            yield return Case("Later", new { }, ErrorCodes.InvalidArguments, "is not allowed in a batch");
            yield return Case("OnlyInPlay", new { }, ErrorCodes.WrongEditorState, "does not work in Edit Mode");
            yield return Case("create_game_objects", new { }, ErrorCodes.InvalidArguments, "has no tool");
            yield return Case("create_game_object", new { nam = "A" }, ErrorCodes.InvalidArguments, "'nam' is unknown");
            yield return Case("set_transform", new { target = "$steps[0].id", positon = 1 }, ErrorCodes.InvalidArguments, "'positon' is unknown");
            yield return Case("set_transform", new { target = "$steps[1].id", name = "A" }, ErrorCodes.InvalidArguments, "has not run before");
            yield return Case("set_transform", new { target = "$steps[0]..id", name = "A" }, ErrorCodes.InvalidArguments, "is not a reference");
        }

        [TestCaseSource(nameof(Refused))]
        public void Forbidden_step_stops_the_batch_before_the_first_one(string tool, JObject args, string code, string text)
        {
            AssertRefused(code, text, ("CreateMarker", new { }), (tool, args));
        }

        [TestCase("level")]
        [TestCase("category")]
        [TestCase("tool")]
        public void Step_that_the_user_has_turned_off_stops_the_batch_before_the_first_one(string what)
        {
            switch (what)
            {
                case "level":
                    _bridge.Policy.SetLevel(AccessLevel.AssetWrite, false);
                    break;
                case "category":
                    _bridge.Policy.SetCategory("Asset", false);
                    break;
                default:
                    _bridge.Policy.SetTool("create_folder", false);
                    break;
            }

            AssertRefused(ErrorCodes.AccessDenied, "'create_folder' is not allowed", ("CreateMarker", new { }), ("create_folder", new { path = Folder + "/Sub" }));
            Assert.That(Directory.Exists(Full(Folder + "/Sub")), Is.False);
        }

        [Test]
        public void Tool_that_is_turned_off_in_the_middle_is_not_run()
        {
            Methods.OnCall = () => _bridge.Policy.SetTool("create_game_object", false);

            var message = Result(Run(Args(true, ("CreateMarker", new { }), ("create_game_object", new { name = "A" }))));

            Assert.That(message.Error.Code, Is.EqualTo(ErrorCodes.AccessDenied));
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.Zero);
        }

        [Test]
        public void Level_that_a_step_demands_later_is_asked_for_with_its_name()
        {
            _bridge.Policy.SetLevel(AccessLevel.ScriptWrite, false);

            var message = Result(Run(Args(true, ("CreateMarker", new { }), ("DemandScripts", new { }))));

            Assert.That(message.Error.Code, Is.EqualTo(ErrorCodes.AccessDenied));
            Assert.That(message.Error.Message, Does.Contain("'DemandScripts'").And.Contain("ScriptWrite"));
        }

        [Test]
        public void All_problems_of_the_steps_are_told_at_once()
        {
            var message = AssertRefused(ErrorCodes.InvalidArguments, "steps[1] ('delete_game_object')", ("CreateMarker", new { }), ("delete_game_object", new { target = "/A" }), ("Nobody", new { }));

            Assert.That(message.Error.Message, Does.Contain("steps[2] ('Nobody')"));
        }

        [TestCase(0)]
        [TestCase(51)]
        public void Wrong_number_of_steps_is_refused(int count)
        {
            AssertRefused(ErrorCodes.InvalidArguments, $"from 1 to 50 steps, got {count}", Enumerable.Repeat(("CreateMarker", (object)new { }), count).ToArray());
        }

        [Test]
        public void Fifty_steps_are_run()
        {
            Succeed(Enumerable.Repeat(("CreateMarker", (object)new { }), 50).ToArray());

            Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(50));
        }

        [Test]
        public void Tools_that_may_wait_are_declared()
        {
            var registry = ToolRegistry.Build(AllTools());

            Assert.That(registry.Tools.Where(t => !t.AllowInBatch && t.Method.DeclaringType!.Assembly.GetName().Name.StartsWith("Playwarden.") && !t.Method.DeclaringType.Assembly.GetName().Name.Contains("Tests")).Select(t => t.Name), Is.EqualTo(new[]
            {
                "attach_script", "bake_lighting", "build_player", "capture_sequence", "capture_ui", "change_packages", "click_ui", "create_checkpoint", "enter_play_mode", "exit_play_mode", "get_audio_state", "get_compile_references", "get_game_screenshot",
                "get_performance_summary", "get_profiler_hotspots", "import_tmp_resources", "quit_editor", "recompile", "replay_input", "restore_checkpoint", "run_compiled_code", "run_game_command", "run_tests", "set_save_data", "simulate_input", "snapshot_saves", "step_frames", "switch_build_target", "undo_operation", "wait_game_time", "wait_until", "watch_values"
            }));

            // Whoever adds a place has to declare its tool and to correct the number.
            var root = Path.GetFullPath("Packages/com.nonichcreate.playwarden");
            var places = new[] { "Tools", "Tools.UGui", "Tools.InputSystem", "Tools.TestRunner", "Editor", "Tools.Navigation", "Tools.Tilemap" }
                .SelectMany(folder => Directory.GetFiles(Path.Combine(root, folder), "*.cs", SearchOption.AllDirectories))
                .Sum(file => Regex.Matches(File.ReadAllText(file), @"ToolResult\.CompleteWhen<\w+>\(").Count);
            Assert.That(places, Is.EqualTo(24));
        }

        [Test]
        public void Client_is_told_the_worst_that_a_batch_can_do()
        {
            Assert.That(_bridge.Invoker.Find("execute_batch").ToDescriptor().Destructive, Is.True);
            Assert.That(_bridge.Invoker.Find("execute_batch").ToDescriptor().SupportsDryRun, Is.True);
        }

        // ----- helpers -----

        internal static List<(MethodInfo, BridgeToolAttribute)> AllTools()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        internal static List<(MethodInfo, BridgeToolAttribute)> Tools()
        {
            var owners = new[] { typeof(GameObjectTools), typeof(ComponentTools), typeof(AssetEditTools), typeof(SceneTools), typeof(ScriptTools), typeof(BatchTools) };
            (MethodInfo, BridgeToolAttribute) Own(string name, Action<BridgeToolAttribute> change = null)
            {
                var attribute = new BridgeToolAttribute(name, "Test tool");
                change?.Invoke(attribute);
                return ToolTestHelper.Candidate(typeof(Methods), name, attribute);
            }

            return AllTools().Where(t => owners.Contains(t.Item1.DeclaringType)).Concat(new[]
            {
                Own(nameof(Methods.Nothing)),
                Own(nameof(Methods.CreateMarker)),
                Own(nameof(Methods.Fail)),
                Own(nameof(Methods.Crash)),
                Own(nameof(Methods.CreateWriteAndFail)),
                Own(nameof(Methods.WriteAndHold)),
                Own(nameof(Methods.WaitForCancel)),
                Own(nameof(Methods.StartWaiting)),
                Own(nameof(Methods.Later)),
                Own(nameof(Methods.DemandScripts)),
                Own(nameof(Methods.ClearUndo), a => a.UsesUndo = false),
                Own(nameof(Methods.ClearUndoAndWaitForCancel), a => a.UsesUndo = false),
                Own(nameof(Methods.SteerEditor), a => a.UsesUndo = false),
                Own(nameof(Methods.OnlyInPlay), a => a.Modes = ToolModes.Play),
                Own(nameof(Methods.ReadAndDemand), a => a.Access = AccessLevel.ReadOnly),
                Own(nameof(Methods.Picture), a => a.Access = AccessLevel.ReadOnly)
            }).ToList();
        }

        internal static JObject Args(bool stopOnError, params (string Tool, object Args)[] steps)
        {
            return new JObject
            {
                ["steps"] = new JArray(steps.Select(s => new JObject { ["tool"] = s.Tool, ["args"] = s.Args as JObject ?? JObject.FromObject(s.Args) })),
                ["stopOnError"] = stopOnError
            };
        }

        private string Run(JObject args)
        {
            var id = "r" + ++_number;
            _bridge.Enqueue(id, "execute_batch", args);
            _bridge.Update();
            return id;
        }

        private ResultMessage Result(string id)
        {
            return _bridge.Results.Single(r => r.RequestId == id);
        }

        private ResultMessage Succeed(params (string Tool, object Args)[] steps)
        {
            var message = Result(Run(Args(true, steps)));
            Assert.That(message.Ok, Is.True, message.Error?.Message);
            return message;
        }

        private ResultMessage AssertRefused(string code, string text, params (string Tool, object Args)[] steps)
        {
            var message = Result(Run(Args(true, steps)));
            Assert.That(message.Ok, Is.False);
            Assert.That(message.Error.Code, Is.EqualTo(code), message.Error.Message);
            Assert.That(message.Error.Message, Does.Contain(text).And.Contain("othing was changed"));
            Assert.That(message.Data, Is.Null);
            Assert.That(Methods.Markers, Is.Zero, "No step was run.");
            return message;
        }

        private UndoReport Revert(string id)
        {
            return new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(id, false, false);
        }

        private static void MakePrefab()
        {
            var enemy = new GameObject("Enemy");
            PrefabUtility.SaveAsPrefabAsset(enemy, Enemy);
            Object.DestroyImmediate(enemy);
        }

        private IEnumerator Settle()
        {
            for (var i = 0; i < 20 && _bridge.Changes.IsClosing; i++)
            {
                yield return null;
                _bridge.Update();
            }
        }

        internal static string ProjectRoot()
        {
            return Path.GetDirectoryName(Application.dataPath);
        }

        private static string Full(string path)
        {
            return Path.Combine(ProjectRoot(), path);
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
                Methods.Stopped = (string)state["what"];
            }
        }

        private static class Methods
        {
            private static FileStream _held;

            public static Action OnCall { get; set; }

            public static int Markers { get; private set; }

            public static string Stopped { get; set; }

            public static void Reset()
            {
                _held?.Dispose();
                _held = null;
                OnCall = null;
                Markers = 0;
                Stopped = null;
            }

            public static ToolResult Nothing() => ToolResult.Ok();

            public static ToolResult CreateMarker()
            {
                Markers++;
                Undo.RegisterCreatedObjectUndo(new GameObject("Marker"), "Create");
                OnCall?.Invoke();
                return ToolResult.Ok();
            }

            public static ToolResult Fail() => throw new ToolException(ToolErrorCodes.ToolFailed, "On purpose.");

            public static ToolResult Crash() => throw new InvalidOperationException("boom");

            public static ToolResult CreateWriteAndFail(ToolContext context, string path)
            {
                Undo.RegisterCreatedObjectUndo(new GameObject("Doomed"), "Create");
                context.Files.RegisterCreated(path);
                File.WriteAllText(Full(path), "x");
                return Fail();
            }

            public static ToolResult WriteAndHold(ToolContext context, string path)
            {
                context.Files.Backup(path);
                File.WriteAllText(Full(path), "new");
                // Nobody can write or replace it.
                _held = new FileStream(Full(path), FileMode.Open, FileAccess.Read, FileShare.Read);
                return ToolResult.Ok();
            }

            public static ToolResult WaitForCancel(CancellationToken token)
            {
                OnCall();
                Assert.That(token.WaitHandle.WaitOne(5000), Is.True);
                return ToolResult.Ok();
            }

            public static ToolResult StartWaiting() => ToolResult.CompleteWhen<Waiting>(new { what = "until then" }, TimeSpan.FromSeconds(30));

            public static Task<ToolResult> Later() => Task.FromResult(ToolResult.Ok());

            public static ToolResult DemandScripts(ToolContext context)
            {
                context.Demand(AccessLevel.ScriptWrite);
                return ToolResult.Ok();
            }

            public static ToolResult ClearUndo()
            {
                Undo.ClearAll();
                return ToolResult.Ok();
            }

            public static ToolResult ClearUndoAndWaitForCancel(CancellationToken token)
            {
                Undo.ClearAll();
                OnCall();
                Assert.That(token.WaitHandle.WaitOne(5000), Is.True);
                token.ThrowIfCancellationRequested();
                return ToolResult.Ok();
            }

            public static ToolResult SteerEditor() => ToolResult.Ok();

            public static ToolResult OnlyInPlay() => ToolResult.Ok();

            public static ToolResult ReadAndDemand(ToolContext context)
            {
                context.Demand(AccessLevel.AssetWrite);
                return ToolResult.Ok();
            }

            public static ToolResult Picture() => ToolResult.Image(new byte[] { 1, 2, 3 });
        }
    }
}
