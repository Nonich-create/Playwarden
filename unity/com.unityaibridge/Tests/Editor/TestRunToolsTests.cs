using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityAiBridge.Tools.TestRunner;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;
using RunState = UnityEditor.TestTools.TestRunner.Api.RunState;
using TestMode = UnityEditor.TestTools.TestRunner.Api.TestMode;
using TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// run_tests and list_tests through the real dispatcher. These tests run in the test runner of Unity themselves, and it cannot run others meanwhile,
    /// so a runner that the test plays stands in its place. The real one is checked by the end-to-end tests (TestRunTests).
    /// </summary>
    public class TestRunToolsTests
    {
        private const string Folder = "Assets/AiBridgeTestRunTests";
        private const string PrefsKey = "UnityAiBridge.tests.testrun";
        private const string SessionKey = "UnityAiBridge.tests.testrun.session";
        private const string Fixture = "Game.Tests.HealthTests";

        private DispatcherHarness _bridge;
        private TestRunTracker _production;
        private FakeRunner _runner;
        private Func<bool> _isBusy;
        private Func<bool> _hasErrors;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeTestRunTests");
            _production = TestRunTracker.Instance;
            _isBusy = ScriptTools.IsBusy;
            _hasErrors = ScriptTools.HasErrors;
            // Other tests of the run may have left a compilation waiting.
            ScriptTools.IsBusy = () => false;
            ScriptTools.HasErrors = () => false;
            _runner = new FakeRunner();
            TestRunTracker.Instance = _runner.Tracker = new TestRunTracker(SessionKey, _runner);
            _bridge = new DispatcherHarness(PrefsKey, Candidates());
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            foreach (var id in _runner.Ids)
            {
                TestRunTracker.Instance.Forget(id);
            }

            SessionState.EraseString(SessionKey);
            TestRunTracker.Instance = _production;
            ScriptTools.IsBusy = _isBusy;
            ScriptTools.HasErrors = _hasErrors;
            TestList.Limit = TimeSpan.FromSeconds(60);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        [Test]
        public void Tools_have_the_levels_that_the_user_expects()
        {
            var tools = Candidates().Select(c => c.Item2).ToDictionary(t => t.Name);

            Assert.That(tools.Keys, Is.EquivalentTo(new[] { "list_tests", "run_tests" }));
            Assert.That(tools["list_tests"].Access, Is.EqualTo(AccessLevel.ReadOnly));
            Assert.That(tools["run_tests"].Access, Is.EqualTo(AccessLevel.SceneWrite));
            Assert.That(tools["run_tests"].Modes, Is.EqualTo(ToolModes.Any), "In the game of a run a second run has to hear TESTS_ALREADY_RUNNING.");
            Assert.That(tools["run_tests"].UsesUndo, Is.False, "A group at every poll would cut the Undo steps of the tests that run.");
            Assert.That(tools["run_tests"].AllowInBatch, Is.False);
        }

        // ----- results -----

        [Test]
        public void Failed_tests_come_with_the_message_and_the_first_lines_of_the_stack()
        {
            var id = Start(new { platform = "EditMode" });
            _runner.Begin();
            _runner.Finish("Dies", TestStatus.Failed, "Expected: 0\n  But was:  5", string.Join("\n", Enumerable.Range(1, 30).Select(i => "at line" + i)));
            _runner.Finish("Heals", TestStatus.Passed);
            _runner.Finish("Slow", TestStatus.Skipped, "Too slow");
            _runner.Finish("Guess", TestStatus.Inconclusive, "Who knows");
            Assert.That(_bridge.Results, Is.Empty, "The run goes on.");
            _runner.End();

            var data = Result(id);

            Assert.That((string)data["platform"], Is.EqualTo("EditMode"));
            Assert.That(new[] { "passed", "failed", "skipped", "inconclusive" }.Select(n => (int)data[n]), Is.All.EqualTo(1));
            Assert.That((double)data["duration"], Is.InRange(0, 60));
            Assert.That(data["failures"].Select(f => (string)f["name"]), Is.EqualTo(new[] { Fixture + ".Dies", Fixture + ".Guess" }));
            Assert.That((string)data["failures"][0]["message"], Is.EqualTo("Expected: 0\n  But was:  5"));
            var stack = ((string)data["failures"][0]["stackTrace"]).Split('\n');
            Assert.That(stack.Length, Is.EqualTo(21));
            Assert.That(stack[19], Is.EqualTo("at line20"));
            Assert.That(stack[20], Does.Contain("10 more lines"));
            Assert.That(data["failures"][0]["result"], Is.Null);
            Assert.That((string)data["failures"][1]["result"], Is.EqualTo("Inconclusive"), "It is not a failure, and it has checked nothing.");
            Assert.That((string)data["skippedTests"][0]["reason"], Is.EqualTo("Too slow"));
            Assert.That(data["passedTests"], Is.Null);
            Assert.That(data["notRun"], Is.Null);
            Assert.That(data["note"], Is.Null);
        }

        [Test]
        public void Passed_tests_are_named_only_when_asked_for()
        {
            var id = Start(new { platform = "PlayMode", includePassed = true });
            _runner.Begin();
            _runner.FinishAll();
            _runner.End();

            Assert.That(Result(id)["passedTests"].Select(t => (string)t), Is.EqualTo(_runner.Root.Cases.Select(c => c.FullName)));
            Assert.That(_runner.Platform, Is.EqualTo(TestRunPlatform.PlayMode));
        }

        [Test]
        public void Failure_after_the_last_test_of_a_class_is_not_lost()
        {
            var id = Start(new { platform = "EditMode" });
            _runner.Begin();
            _runner.FinishAll();
            _runner.FinishSuite("Failed(Child)", "One or more child tests had errors");
            _runner.FinishSuite("Failed:Error(TearDown)", "TearDown : the file is in use");
            _runner.End();

            var data = Result(id);

            Assert.That((int)data["failed"], Is.EqualTo(1));
            Assert.That((string)data["failures"].Single()["name"], Is.EqualTo(Fixture + " (OneTimeTearDown)"));
            Assert.That((string)data["failures"][0]["message"], Does.Contain("in use"));
        }

        [Test]
        public void Explicit_test_tells_why_it_was_left_out()
        {
            var id = Start(new { platform = "EditMode" });
            _runner.Begin();
            _runner.Case("Guess").RunState = RunState.Explicit;
            _runner.Finish("Guess", TestStatus.Skipped);
            _runner.End();

            Assert.That((string)Result(id)["skippedTests"].Single()["reason"], Does.Contain("Explicit"));
        }

        [Test]
        public void Tests_without_a_result_are_told()
        {
            var id = Start(new { platform = "EditMode" });
            _runner.Begin();
            _runner.Finish("Heals", TestStatus.Passed);
            _runner.End();

            var data = Result(id);

            Assert.That((int)data["notRun"], Is.EqualTo(3));
            Assert.That((string)data["note"], Does.Contain("3 tests have no result"));
        }

        [Test]
        public void Long_run_tells_how_far_it_is()
        {
            Start(new { platform = "EditMode" });
            _runner.Begin();
            _runner.Finish("Heals", TestStatus.Passed);
            _runner.Finish("Dies", TestStatus.Failed, "no");
            _bridge.Update();

            var progress = _bridge.Answers.OfType<ProgressMessage>().Last();

            Assert.That(progress.Value, Is.EqualTo(0.5f));
            Assert.That(progress.Message, Is.EqualTo("2 of 4 tests, 1 failed"));
        }

        // ----- reload -----

        [Test]
        public void Results_from_before_and_after_a_reload_are_put_together()
        {
            var id = Start(new { platform = "PlayMode", includePassed = true });
            _runner.Begin();
            _runner.Finish("Dies", TestStatus.Failed, "before the reload");
            Reload();
            // A reload in the middle of a test may report it once more.
            _runner.Finish("Dies", TestStatus.Failed, "before the reload");
            foreach (var name in new[] { "Heals", "Slow", "Guess" })
            {
                _runner.Finish(name, TestStatus.Passed);
            }

            _runner.End();
            Reload();
            _bridge.Update();

            var answer = _bridge.Query(id);
            Assert.That(answer.Status, Is.EqualTo(CommandStatus.Succeeded), answer.Result?.Error?.Message);
            Assert.That((int)answer.Result.Data["passed"], Is.EqualTo(3));
            Assert.That((int)answer.Result.Data["failed"], Is.EqualTo(1));
            Assert.That((string)answer.Result.Data["failures"][0]["message"], Is.EqualTo("before the reload"));
        }

        // ----- filters -----

        [Test]
        public void Filters_reach_the_runner_and_categories_are_exact()
        {
            Start(new { platform = "EditMode", names = new[] { Fixture }, categories = new[] { "Slow.Net" }, assemblies = new[] { "game.tests" } });

            Assert.That(_runner.Selection.Names, Is.EqualTo(new[] { Fixture }));
            var filter = EditorTestRunner.CreateFilter(TestRunPlatform.EditMode, _runner.Selection);
            Assert.That(filter.testMode, Is.EqualTo(TestMode.EditMode));
            Assert.That(filter.testNames, Is.EqualTo(new[] { Fixture }));
            Assert.That(filter.assemblyNames, Is.EqualTo(new[] { "game.tests" }));
            // The runner takes it for a regular expression.
            Assert.That(new[] { "Slow.Net", "SlowXNet", "VerySlow.Net" }.Where(c => Regex.IsMatch(c, filter.categoryNames.Single())), Is.EqualTo(new[] { "Slow.Net" }));
            Assert.That(EditorTestRunner.CreateFilter(TestRunPlatform.PlayMode, new TestSelection()).testNames, Is.Null, "All tests.");
        }

        [Test]
        public void Filter_by_assembly_or_category_alone_does_not_ask_for_explicit_tests()
        {
            // For the runner of Unity such a filter would name every test in it, also an [Explicit] one that never ends.
            var assembly = EditorTestRunner.CreateFilter(TestRunPlatform.PlayMode, new TestSelection { Assemblies = new[] { "Game.Tests" } });
            var category = EditorTestRunner.CreateFilter(TestRunPlatform.EditMode, new TestSelection { Categories = new[] { "Slow" } });

            Assert.That(assembly.testNames, Is.EqualTo(new[] { EditorTestRunner.NoName }));
            Assert.That(category.testNames.Single(), Does.StartWith("!"));
        }

        [Test]
        public void Run_is_refused_while_the_packages_are_changed()
        {
            var activity = ProjectActivity.Override;
            ProjectActivity.Override = () => "the packages are being changed, request r7";
            try
            {
                Fails("run_tests", new { platform = "EditMode" }, ToolErrorCodes.WrongEditorState, "packages are being changed");
            }
            finally
            {
                ProjectActivity.Override = activity;
            }
        }

        [TestCase("names", "Game.Tests.HealthTests.Die", "Game.Tests.HealthTests.Dies")]
        [TestCase("categories", "Slow", "Slow.Net")]
        [TestCase("assemblies", "Other", "Game.Tests")]
        public void Filter_that_fits_nothing_is_an_error_and_not_a_success_of_no_tests(string argument, string value, string hint)
        {
            var arguments = new JObject { ["platform"] = "EditMode", [argument] = new JArray(value) };

            var error = Fails("run_tests", arguments, ToolErrorCodes.InvalidArguments, $"'{value}'");

            Assert.That(error.Hint, Does.Contain(hint));
            Assert.That(_runner.Ids, Is.Empty);
        }

        [Test]
        public void One_wrong_name_among_good_ones_stops_the_run()
        {
            Fails("run_tests", new { platform = "EditMode", names = new[] { Fixture + ".Dies", Fixture + ".Typo" } }, ToolErrorCodes.InvalidArguments, "Typo");
            Fails("run_tests", new { platform = "EditMode", names = new[] { Fixture + ".Dies" }, categories = new[] { "Slow.Net" } }, ToolErrorCodes.InvalidArguments, "all the filters together");
            Fails("run_tests", new { platform = "EditMode", names = new[] { " " } }, ToolErrorCodes.InvalidArguments, "empty");
            Fails("run_tests", new { platform = "EditMode", timeoutMs = 10 }, ToolErrorCodes.InvalidArguments, "timeoutMs");
            _runner.Root = new FakeTest("Project", null);
            Fails("run_tests", new { platform = "PlayMode" }, ToolErrorCodes.InvalidArguments, "no PlayMode tests");

            Assert.That(_runner.Ids, Is.Empty);
        }

        [Test]
        public void Run_in_which_the_runner_found_nothing_is_an_error()
        {
            var id = Start(new { platform = "EditMode" });
            _runner.Begin(new FakeTest("Project", null));
            _runner.End();
            _bridge.Update();

            Assert.That(Error(id).Code, Is.EqualTo(ErrorCodes.InvalidArguments));
        }

        [TestCase("A.B.Name(Case GeneratedTestCase2)", "A.B.Name(Case)")]
        [TestCase("A.B.Name GeneratedTestCase12", "A.B.Name")]
        [TestCase("A.B.GeneratedTestCase1", "A.B.GeneratedTestCase1")]
        public void Number_of_a_test_with_a_repeated_name_is_not_for_the_runner(string shown, string known)
        {
            Assert.That(TestList.WithoutNumber(shown), Is.EqualTo(known));
        }

        // ----- one run at a time -----

        [Test]
        public void Second_run_is_refused_until_the_first_one_has_ended()
        {
            var first = Start(new { platform = "EditMode" });
            _runner.Begin();
            _runner.Finish("Heals", TestStatus.Passed);

            var error = Fails("run_tests", new { platform = "EditMode" }, ToolErrorCodes.TestsAlreadyRunning, first);
            Assert.That(error.Message, Does.Contain("1 of 4"));
            Assert.That(error.Hint, Does.Contain("get_operation"));

            _runner.FinishAll();
            _runner.Report();
            Fails("run_tests", new { platform = "EditMode" }, ToolErrorCodes.TestsAlreadyRunning, first);
            Assert.That(_bridge.Results.Any(r => r.RequestId == first), Is.False, "The scenes are not open again yet.");

            _runner.Stop();
            Assert.That((int)Result(first)["passed"], Is.EqualTo(4));

            var second = Start(new { platform = "EditMode" });
            _runner.Begin();
            _runner.Finish("Dies", TestStatus.Failed, "now it fails");
            _runner.End();
            Assert.That((int)Result(second)["failed"], Is.EqualTo(1), "Nothing is left of the first run.");
            Assert.That((int)Result(second)["passed"], Is.EqualTo(0));
        }

        [Test]
        public void Run_of_the_user_is_not_disturbed_and_not_recorded()
        {
            _runner.Active = true;

            Fails("run_tests", new { platform = "EditMode" }, ToolErrorCodes.TestsAlreadyRunning, "not by run_tests");

            Assert.That(_runner.Ids, Is.Empty);
            _runner.Tracker.TestFinished(new FakeResult(_runner.Root.Cases[0], TestStatus.Failed));
            Assert.That(_runner.Tracker.Open, Is.Null);
        }

        [Test]
        public void Run_of_the_user_that_waits_for_a_game_that_has_ended_is_stopped_and_a_living_one_is_not()
        {
            _runner.Active = true;
            _runner.Tracker.Patience = 0;
            _bridge.Update();
            Assert.That(_runner.Tracker.IsBusy, Is.True);
            Assert.That(_runner.Cancelled, Is.Empty, "It does not wait for a game.");

            _runner.WaitsForGame = "user-run";
            _runner.Tracker.Patience = 3600;
            Assert.That(_runner.Tracker.IsBusy, Is.True);
            Assert.That(_runner.Cancelled, Is.Empty, "The game may come in a moment.");

            _runner.Tracker.Patience = 0;
            Assert.That(_runner.Tracker.IsBusy, Is.True, "The runner cleans up.");
            Assert.That(_runner.Cancelled, Is.EqualTo(new[] { "user-run" }));
            _runner.WaitsForGame = null;
            _runner.Stop();
            Start(new { platform = "EditMode" });
        }

        [Test]
        public void Own_run_is_not_taken_for_one_of_the_user()
        {
            _runner.Tracker.Patience = 0;
            Start(new { platform = "PlayMode" });
            _runner.WaitsForGame = _runner.Ids.Last();

            _bridge.Update(3);

            Assert.That(_runner.Cancelled, Is.Empty);
        }

        // The steps of the runner are internal in the test framework: an update of it that renames them must not go unnoticed.
        [TestCase("PlayModeRunTask", "Normal", true)]
        [TestCase("EnterPlayModeTask", "Normal", true)]
        [TestCase("PlayModeRunTask", "Canceled", false)]
        [TestCase("ExitPlayModeTask", "Normal", false)]
        public void Real_runner_tells_which_run_waits_for_a_game(string step, string mode, bool waits)
        {
            var runner = new EditorTestRunner();
            Assert.That(runner.IsActive, Is.True, "The run of this test.");
            Assert.That(runner.WaitsForGame, Is.Null, "It lives.");

            const string space = "UnityEditor.TestTools.TestRunner.TestRun.";
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;
            var framework = typeof(TestRunnerApi).Assembly;
            var data = Activator.CreateInstance(framework.GetType(space + "TestJobData", true), new ExecutionSettings());
            var place = Activator.CreateInstance(framework.GetType(space + "TaskInfo", true));
            place.GetType().GetField("taskMode").SetValue(place, Enum.Parse(framework.GetType(space + "TaskMode", true), mode));
            var stack = data.GetType().GetField("taskInfoStack").GetValue(data);
            stack.GetType().GetMethod("Push").Invoke(stack, new[] { place });
            var steps = Array.CreateInstance(framework.GetType(space + "Tasks.TestTaskBase", true), 1);
            steps.SetValue(Activator.CreateInstance(framework.GetType(space + "Tasks." + step, true)), 0);
            data.GetType().GetField("Tasks").SetValue(data, steps);
            data.GetType().GetField("isRunning").SetValue(data, true);
            // It is only listed and gets no updates, so none of its steps is taken.
            var job = Activator.CreateInstance(framework.GetType(space + "TestJobRunner", true));
            job.GetType().GetField("m_JobData", any).SetValue(job, data);
            var holder = framework.GetType(space + "TestJobDataHolder", true).GetProperty("instance", any).GetValue(null);
            holder.GetType().GetMethod("RegisterRun").Invoke(holder, new[] { job, data });
            try
            {
                var id = (string)data.GetType().GetField("guid").GetValue(data);
                Assert.That(runner.WaitsForGame, waits ? Is.EqualTo(id) : Is.Null);
                if (waits)
                {
                    Assert.That(runner.Cancel(id), Is.True);
                    Assert.That(runner.WaitsForGame, Is.Null, "It cleans up.");
                }
            }
            finally
            {
                holder.GetType().GetMethod("UnregisterRun").Invoke(holder, new[] { job, data });
            }
        }

        // ----- runs that break off -----

        [Test]
        public void Run_that_vanished_without_a_word_is_an_error_and_does_not_block_the_next_one()
        {
            var id = Start(new { platform = "EditMode" });
            _runner.Begin();
            _runner.Finish("Dies", TestStatus.Failed, "no");
            _runner.Tracker.TestStarted(_runner.Case("Heals"));
            _runner.Stop();
            _bridge.Update();

            var error = Error(id);
            Assert.That(error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain("1 of 4 tests had ended").And.Contain(Fixture + ".Dies").And.Contain("was running: " + Fixture + ".Heals"));
            Start(new { platform = "EditMode" });
        }

        [Test]
        public void Run_left_by_a_domain_without_its_command_does_not_block_the_next_one()
        {
            _runner.Tracker.Start(TestRunPlatform.PlayMode, new TestSelection(), "lost");
            Reload();
            _runner.Stop();

            Start(new { platform = "EditMode" });
        }

        [Test]
        public void End_of_play_mode_in_the_middle_of_the_run_is_named()
        {
            var id = Start(new { platform = "PlayMode" });
            _runner.Begin();
            _runner.Finish("Heals", TestStatus.Passed);
            _runner.Tracker.OnPlayModeChanged(PlayModeStateChange.ExitingPlayMode);
            Reload();
            _runner.Tracker.OnError("An unexpected error happened while running tests.");
            _runner.Stop();
            _bridge.Update();

            Assert.That(Error(id).Message, Does.Contain("Play Mode was stopped before the tests had ended").And.Contain("1 of 4"));
            Start(new { platform = "PlayMode" });
        }

        [Test]
        public void Runner_that_waits_for_a_game_stopped_before_the_first_test_is_stopped()
        {
            var id = Start(new { platform = "PlayMode" });
            _runner.Tracker.OnPlayModeChanged(PlayModeStateChange.ExitingPlayMode);
            _bridge.Update(3);
            Assert.That(_runner.Cancelled, Is.Empty, "The runner has some seconds to notice it by itself.");

            _runner.Tracker.Patience = 0;
            _bridge.Update(3);
            Assert.That(_runner.Cancelled, Is.EqualTo(_runner.Ids), "Once.");
            _runner.Stop();
            _bridge.Update();

            Assert.That(Error(id).Message, Does.Contain("Play Mode was stopped before the tests had ended"));
            Start(new { platform = "PlayMode" });
        }

        [Test]
        public void End_of_play_mode_after_the_tests_is_a_part_of_the_run()
        {
            var id = Start(new { platform = "PlayMode" });
            _runner.Begin();
            _runner.FinishAll();
            _runner.Report();
            _runner.Tracker.OnPlayModeChanged(PlayModeStateChange.ExitingPlayMode);
            _runner.Stop();

            Assert.That((int)Result(id)["passed"], Is.EqualTo(4));
        }

        [Test]
        public void Error_of_the_runner_ends_the_run_with_its_text()
        {
            var id = Start(new { platform = "EditMode" });
            _runner.Tracker.OnError("IPrebuildSetup has failed");
            _runner.Stop();
            _bridge.Update();

            Assert.That(Error(id).Message, Does.Contain("IPrebuildSetup has failed").And.Contain("No test had started"));
        }

        [Test]
        public void Cancelled_run_is_stopped_in_the_runner_and_the_next_one_waits_for_it()
        {
            var id = Start(new { platform = "EditMode" });
            _runner.Begin();
            _runner.Finish("Dies", TestStatus.Failed, "no");
            _bridge.Dispatcher.Cancel(id);
            _bridge.Update();

            var error = Error(id);
            Assert.That(error.Code, Is.EqualTo(ErrorCodes.Cancelled));
            Assert.That(error.Message, Does.Contain("1 of 4 tests had ended").And.Contain("some seconds"));
            Assert.That(_runner.Cancelled, Is.EqualTo(_runner.Ids));

            Fails("run_tests", new { platform = "EditMode" }, ToolErrorCodes.TestsAlreadyRunning, "still being stopped");
            _runner.Stop();
            Start(new { platform = "EditMode" });
        }

        [Test]
        public void Run_that_takes_too_long_is_stopped()
        {
            var id = Start(new { platform = "EditMode", timeoutMs = 1000 });
            _runner.Begin();
            _runner.Tracker.TestStarted(_runner.Case("Slow"));
            _bridge.Store.Now += TimeSpan.FromSeconds(2);
            _bridge.Update();

            var error = Error(id);
            Assert.That(error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain("did not finish in 1 s").And.Contain("was running: " + Fixture + ".Slow"));
            Assert.That(_runner.Cancelled, Is.EqualTo(_runner.Ids));
            _runner.Stop();
            Start(new { platform = "EditMode" });
        }

        // ----- the work of the user -----

        [Test]
        public void Unsaved_scene_is_refused_and_stays_as_it_is()
        {
            var path = Folder + "/Level.unity";
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), path);
            new GameObject("Work of the user");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());

            var error = Fails("run_tests", new { platform = "EditMode" }, ToolErrorCodes.SceneDirty, path);

            Assert.That(error.Hint, Does.Contain("save_scene"));
            Assert.That(_runner.Ids, Is.Empty);
            Assert.That(GameObject.Find("Work of the user"), Is.Not.Null);
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.True);

            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            Fails("run_tests", new { platform = "EditMode" }, ToolErrorCodes.SceneDirty, "never saved");
        }

        [Test]
        public void Scene_that_the_user_changes_while_the_tests_are_looked_up_stops_the_run()
        {
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Level.unity");
            _runner.OnRetrieve = () => EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());

            Fails("run_tests", new { platform = "EditMode" }, ToolErrorCodes.SceneDirty, "Level.unity");

            Assert.That(_runner.Ids, Is.Empty);
        }

        [Test]
        public void Last_change_of_the_user_is_not_in_the_part_that_the_runner_reverts()
        {
            var material = new Material(Shader.Find("Sprites/Default"));
            AssetDatabase.CreateAsset(material, Folder + "/Wood.mat");
            Undo.IncrementCurrentGroup();
            Undo.RecordObject(material, "Change of the user");
            material.renderQueue = 2999;
            Undo.FlushUndoRecordObjects();

            var id = Start(new { platform = "EditMode" });
            // As the runner does it: it notes the group in its first step, and reverts from there on at the end.
            var group = Undo.GetCurrentGroup();
            _runner.Begin();
            Undo.RecordObject(material, "Change of a test");
            material.renderQueue = 1;
            Undo.FlushUndoRecordObjects();
            _runner.FinishAll();
            Undo.RevertAllDownToGroup(group);
            _runner.End();

            Result(id);
            Assert.That(material.renderQueue, Is.EqualTo(2999));
        }

        [Test]
        public void Scenes_of_the_user_are_open_again_when_the_runner_has_left_others()
        {
            var first = Folder + "/First.unity";
            var second = Folder + "/Second.unity";
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), first);
            EditorSceneManager.SaveScene(EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive), second);
            var active = SceneManager.GetActiveScene().path;
            var id = Start(new { platform = "EditMode" });
            // A run that is cancelled before it has noted the scenes leaves an empty one.
            EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            _bridge.Dispatcher.Cancel(id);
            _bridge.Update();
            _runner.Stop();

            _runner.Tracker.Tick();

            Assert.That(SceneAccess.Loaded().Select(s => s.path), Is.EqualTo(new[] { first, second }));
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(active));
        }

        [Test]
        public void Setting_that_the_runner_changes_for_its_run_is_restored([Values] bool before)
        {
            var original = Application.runInBackground;
            try
            {
                Application.runInBackground = before;
                var id = Start(new { platform = "PlayMode" });
                Application.runInBackground = !before;
                _runner.Stop();
                _bridge.Update();

                Error(id);
                Assert.That(Application.runInBackground, Is.EqualTo(before));
            }
            finally
            {
                Application.runInBackground = original;
            }
        }

        [UnityTest]
        public IEnumerator Run_waits_for_the_end_of_the_game_and_does_not_start_in_one()
        {
            var enabled = EditorSettings.enterPlayModeOptionsEnabled;
            var options = EditorSettings.enterPlayModeOptions;
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            try
            {
                var id = Start(new { platform = "PlayMode" });
                yield return new EnterPlayMode(false);
                // The runner has broken off in its game.
                _runner.Stop();
                _runner.Tracker.Tick();
                Assert.That(_runner.Tracker.IsBusy, Is.True, "Its game still runs.");
                for (var i = 0; i < 100 && EditorApplication.isPlaying; i++)
                {
                    yield return null;
                }

                Assert.That(EditorApplication.isPlaying, Is.False, "Nobody else would stop it.");
                _bridge.Update();
                Assert.That(Error(id).Message, Does.Contain("broken off without a result"));
                Assert.That(_runner.Tracker.IsBusy, Is.False);

                yield return new EnterPlayMode(false);
                Fails("run_tests", new { platform = "PlayMode" }, ToolErrorCodes.WrongEditorState, "Play Mode");
                yield return new ExitPlayMode();
            }
            finally
            {
                EditorSettings.enterPlayModeOptionsEnabled = enabled;
                EditorSettings.enterPlayModeOptions = options;
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Scene_that_a_broken_run_has_left_is_closed_and_deleted(bool hadFile)
        {
            var path = Folder + "/First.unity";
            if (hadFile)
            {
                EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), path);
            }

            var id = Start(new { platform = "PlayMode" });
            var left = $"Assets/InitTestScene{Guid.NewGuid()}.unity";
            EditorSceneManager.SaveScene(EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single), left);
            try
            {
                _runner.Begin();
                _runner.Tracker.OnError("An unexpected error happened while running tests.");
                _runner.Stop();
                _bridge.Update();

                Error(id);
                Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(hadFile ? path : ""));
                Assert.That(AssetDatabase.AssetPathExists(left), Is.False);
            }
            finally
            {
                AssetDatabase.DeleteAsset(left);
            }
        }

        [Test]
        public void Scene_with_new_work_is_not_closed_to_bring_the_old_ones_back()
        {
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/First.unity");
            var id = Start(new { platform = "EditMode" });
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            new GameObject("New work");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            _runner.Begin();
            _runner.FinishAll();
            _runner.End();

            Result(id);

            Assert.That(GameObject.Find("New work"), Is.Not.Null);
        }

        // ----- code that does not compile -----

        [Test]
        public void Tests_do_not_run_with_the_code_from_before_an_error()
        {
            ScriptTools.HasErrors = () => true;
            Fails("run_tests", new { platform = "EditMode" }, ToolErrorCodes.WrongEditorState, "The tests cannot be run: the scripts do not compile");
            Fails("list_tests", new { }, ToolErrorCodes.WrongEditorState, "The tests cannot be listed: the scripts do not compile");

            ScriptTools.HasErrors = () => false;
            ScriptTools.IsBusy = () => true;
            Assert.That(Fails("run_tests", new { platform = "EditMode" }, ToolErrorCodes.WrongEditorState, "being compiled").Hint, Does.Contain("recompile"));
            Assert.That(_runner.Ids, Is.Empty);
        }

        // ----- list_tests -----

        [Test]
        public void List_is_paged_and_searched()
        {
            var data = Ok("list_tests", new { platform = "EditMode", limit = 3 });

            Assert.That((int)data["total"], Is.EqualTo(4));
            Assert.That(data["tests"].Count(), Is.EqualTo(3));
            data = Ok("list_tests", new { platform = "EditMode", limit = 3, cursor = (string)data["nextCursor"] });
            Assert.That(data["tests"].Count(), Is.EqualTo(1));
            Assert.That(data["nextCursor"], Is.Null);

            var slow = Ok("list_tests", new { platform = "EditMode", query = "slow.net" })["tests"].Single();
            Assert.That((string)slow["name"], Is.EqualTo(Fixture + ".Slow"));
            Assert.That((string)slow["assembly"], Is.EqualTo("Game.Tests"));
            Assert.That(slow["categories"].Select(c => (string)c), Is.EqualTo(new[] { "Slow.Net" }));
            Assert.That((string)slow["state"], Is.EqualTo("Ignored"));
            Assert.That((string)slow["reason"], Is.EqualTo("Too slow"));
            Assert.That(Ok("list_tests", new { platform = "EditMode", query = "dies" })["tests"].Single()["state"], Is.Null);

            Assert.That(Ok("list_tests", new { })["tests"].Select(t => (string)t["platform"]).Distinct(), Is.EqualTo(new[] { "EditMode", "PlayMode" }));
        }

        [UnityTest]
        public IEnumerator Real_runner_gives_the_tests_of_this_project()
        {
            TestRunTracker.Instance = new TestRunTracker(SessionKey, new EditorTestRunner());
            _bridge.Enqueue("real", "list_tests", JObject.FromObject(new { platform = "EditMode", query = nameof(TestRunToolsTests), limit = 500 }));
            for (var i = 0; i < 500 && _bridge.Results.Count == 0; i++)
            {
                _bridge.Update();
                yield return null;
            }

            var tests = _bridge.Results.Single().Data["tests"];
            var name = typeof(TestRunToolsTests).FullName;
            Assert.That(tests.Select(t => (string)t["name"]), Does.Contain(name + "." + nameof(List_is_paged_and_searched)).And.Contain(
                name + "." + nameof(Filter_that_fits_nothing_is_an_error_and_not_a_success_of_no_tests) + "(\"categories\",\"Slow\",\"Slow.Net\")"));
            Assert.That(tests.Select(t => (string)t["assembly"]).Distinct(), Is.EqualTo(new[] { "UnityAiBridge.Editor.Tests" }));
            // The run in which this test runs: the runner tells that it is busy.
            Assert.That(TestRunTracker.Instance.IsBusy, Is.True);
            Assert.That(new EditorTestRunner().IsActive, Is.True, "The internal method of the test framework is gone.");
        }

        [UnityTest]
        public IEnumerator Runner_that_never_answers_does_not_hold_the_queue()
        {
            TestList.Limit = TimeSpan.FromSeconds(0.2);
            _runner.OnRetrieve = null;
            _runner.IsSilent = true;
            _bridge.Enqueue("silent", "list_tests", JObject.FromObject(new { platform = "EditMode" }));
            for (var i = 0; i < 2000 && _bridge.Results.Count == 0; i++)
            {
                _bridge.Update();
                yield return null;
            }

            Assert.That(_bridge.Results.Single().Error.Message, Does.Contain("has not given the EditMode tests"));
        }

        // ----- helpers -----

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(TestTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private string Start(object args)
        {
            var id = "r" + ++_number;
            var runs = _runner.Ids.Count;
            _bridge.Enqueue(id, "run_tests", JObject.FromObject(args));
            _bridge.Update(2);
            Assert.That(_bridge.Results.Where(r => r.RequestId == id).Select(r => r.Error?.Message), Is.Empty);
            Assert.That(_runner.Ids.Count, Is.EqualTo(runs + 1), "The run was not started.");
            return id;
        }

        private void Reload()
        {
            _runner.Tracker.Save();
            TestRunTracker.Instance = _runner.Tracker = new TestRunTracker(SessionKey, _runner);
            _bridge.Reload();
        }

        private JToken Result(string id)
        {
            _bridge.Update();
            var result = _bridge.Results.Single(r => r.RequestId == id);
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            return result.Data;
        }

        private ErrorInfo Error(string id)
        {
            // The sender may be gone with a reload.
            var answer = _bridge.Query(id);
            Assert.That(answer.Result, Is.Not.Null, answer.Status.ToString());
            Assert.That(answer.Result.Ok, Is.False);
            return answer.Result.Error;
        }

        private JToken Ok(string tool, object args)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.True, tool + ": " + result.Error?.Message);
            return result.Data;
        }

        private ErrorInfo Fails(string tool, object args, string code, string text)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.False, $"{tool} {JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            Assert.That(result.Error.Message, Does.Contain(text));
            return result.Error;
        }

        private ResultMessage Call(string tool, object args)
        {
            var id = "r" + ++_number;
            _bridge.Enqueue(id, tool, JObject.FromObject(args));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Count(r => r.RequestId == id), Is.EqualTo(1), "No answer.");
            return _bridge.Results.Last(r => r.RequestId == id);
        }

        /// <summary>The test says what the runner does, step by step.</summary>
        private sealed class FakeRunner : ITestRunner
        {
            public FakeRunner()
            {
                var root = new FakeTest("Project", null);
                var assembly = new FakeTest("Game.Tests.dll", root) { IsTestAssembly = true };
                var space = new FakeTest("Game.Tests", assembly);
                var fixture = new FakeTest(Fixture, space);
                foreach (var name in new[] { "Dies", "Heals", "Guess" })
                {
                    new FakeTest(Fixture + "." + name, fixture) { IsSuite = false, Categories = new[] { "Uncategorized" } };
                }

                new FakeTest(Fixture + ".Slow", fixture) { IsSuite = false, Categories = new[] { "Slow.Net" }, RunState = RunState.Ignored, SkipReason = "Too slow" };
                Root = root;
            }

            public TestRunTracker Tracker { get; set; }

            public FakeTest Root { get; set; }

            public bool Active { get; set; }

            public bool? IsActive => Active;

            public string WaitsForGame { get; set; }

            public bool IsSilent { get; set; }

            public Action OnRetrieve { get; set; }

            public List<string> Ids { get; } = new List<string>();

            public List<string> Cancelled { get; } = new List<string>();

            public TestRunPlatform Platform { get; private set; }

            public TestSelection Selection { get; private set; }

            public string Execute(TestRunPlatform platform, TestSelection selection)
            {
                Assert.That(Active, Is.False, "Two runs at once.");
                Active = true;
                Platform = platform;
                Selection = selection;
                Ids.Add(Guid.NewGuid().ToString());
                return Ids.Last();
            }

            public bool Cancel(string id)
            {
                Cancelled.Add(id);
                return true;
            }

            public void Retrieve(TestRunPlatform platform, Action<ITestAdaptor> found)
            {
                OnRetrieve?.Invoke();
                if (!IsSilent)
                {
                    found(Root);
                }
            }

            public FakeTest Case(string name) => Root.Cases.Single(c => c.FullName == Fixture + "." + name);

            public void Begin(FakeTest tests = null) => Tracker.RunStarted(tests ?? Root);

            public void Finish(string name, TestStatus status, string message = null, string stackTrace = null)
            {
                Tracker.TestStarted(Case(name));
                Tracker.TestFinished(new FakeResult(Case(name), status) { Message = message, StackTrace = stackTrace });
            }

            public void FinishAll() => Root.Cases.ForEach(c => Tracker.TestFinished(new FakeResult(c, TestStatus.Passed)));

            public void FinishSuite(string state, string message)
            {
                Tracker.TestFinished(new FakeResult((FakeTest)Root.Cases[0].Parent, TestStatus.Failed) { ResultState = state, Message = message });
            }

            /// <summary>The tests are over, and the runner cleans up.</summary>
            public void Report() => Tracker.RunFinished(new FakeResult(Root, TestStatus.Passed));

            public void Stop() => Active = false;

            public void End()
            {
                Report();
                Stop();
            }
        }

        private sealed class FakeTest : ITestAdaptor
        {
            private readonly List<FakeTest> _children = new List<FakeTest>();

            public FakeTest(string fullName, FakeTest parent)
            {
                FullName = Name = fullName;
                Parent = parent;
                parent?._children.Add(this);
            }

            public List<FakeTest> Cases => IsSuite ? _children.SelectMany(c => c.Cases).ToList() : new List<FakeTest> { this };

            public string Id => FullName;
            public string Name { get; }
            public string FullName { get; }
            public int TestCaseCount => Cases.Count;
            public bool HasChildren => _children.Count > 0;
            public bool IsSuite { get; set; } = true;
            public IEnumerable<ITestAdaptor> Children => _children;
            public ITestAdaptor Parent { get; }
            public int TestCaseTimeout => 0;
            public ITypeInfo TypeInfo => null;
            public IMethodInfo Method => null;
            public object[] Arguments => null;
            public string[] Categories { get; set; } = Array.Empty<string>();
            public bool IsTestAssembly { get; set; }
            public RunState RunState { get; set; } = RunState.Runnable;
            public string Description => null;
            public string SkipReason { get; set; }
            public string ParentId => Parent?.Id;
            public string ParentFullName => Parent?.FullName;
            public string UniqueName => FullName + (IsSuite ? "[suite]" : "");
            public string ParentUniqueName => Parent?.UniqueName;
            public int ChildIndex => -1;
            public TestMode TestMode => TestMode.EditMode;
        }

        private sealed class FakeResult : ITestResultAdaptor
        {
            public FakeResult(FakeTest test, TestStatus status)
            {
                Test = test;
                TestStatus = status;
                ResultState = status.ToString();
            }

            public ITestAdaptor Test { get; }
            public string Name => Test.Name;
            public string FullName => Test.FullName;
            public string ResultState { get; set; }
            public TestStatus TestStatus { get; }
            public double Duration => 0;
            public DateTime StartTime => default;
            public DateTime EndTime => default;
            public string Message { get; set; }
            public string StackTrace { get; set; }
            public int AssertCount => 0;
            public int FailCount => 0;
            public int PassCount => 0;
            public int SkipCount => 0;
            public int InconclusiveCount => 0;
            public bool HasChildren => false;
            public IEnumerable<ITestResultAdaptor> Children => Array.Empty<ITestResultAdaptor>();
            public string Output => null;
            public TNode ToXml() => null;
        }
    }
}
