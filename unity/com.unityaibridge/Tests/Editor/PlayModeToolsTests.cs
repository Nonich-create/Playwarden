using System;
using System.Collections;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tests.Components;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// The tools of the running game against a real game. The test enters Play Mode from Edit Mode, and the domain is
    /// kept: that is the only way to stay in the test, and it is a setting that projects use.
    /// </summary>
    public class PlayModeToolsTests
    {
        private const string Folder = "Assets/AiBridgePlayTests";

        private bool _optionsEnabled;
        private EnterPlayModeOptions _options;
        private ObjectResolver _objects;
        private int _requests;
        private RuntimeConfig _config;

        [SetUp]
        public void SetUp()
        {
            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _options = EditorSettings.enterPlayModeOptions;
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            _objects = new ObjectResolver("0123456789abcdef0123456789abcdef");
            _config = null;
            RuntimeProbe.Counter = 0;
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (EditorApplication.isPlaying)
            {
                Time.timeScale = 1;
                yield return new ExitPlayMode();
            }

            EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
            EditorSettings.enterPlayModeOptions = _options;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            if (AssetDatabase.IsValidFolder(Folder))
            {
                AssetDatabase.DeleteAsset(Folder);
            }
        }

        // ----- time -----

        [UnityTest]
        public IEnumerator Paused_game_stands_still_and_resumed_game_moves()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();

            var paused = PlayControlTools.PauseGame();
            yield return Updates(3);
            var frame = Time.frameCount;
            var updates = probe.updates;
            yield return Updates(10);
            var again = PlayControlTools.PauseGame();

            Assert.That((paused.Paused, paused.Changed), Is.EqualTo((true, (bool?)true)));
            Assert.That((again.Paused, again.Changed), Is.EqualTo((true, (bool?)false)));
            Assert.That((Time.frameCount, probe.updates), Is.EqualTo((frame, updates)), "Nothing moves.");

            var resumed = PlayControlTools.ResumeGame();
            yield return Updates(10);

            Assert.That((resumed.Paused, resumed.Changed), Is.EqualTo((false, (bool?)true)));
            Assert.That(EditorApplication.isPaused, Is.False);
            Assert.That(probe.updates, Is.GreaterThan(updates));
            Assert.That(PlayControlTools.ResumeGame().Changed, Is.False);
        }

        [UnityTest]
        public IEnumerator Steps_run_exactly_the_frames_that_were_asked_for_and_leave_the_game_paused()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            PlayControlTools.PauseGame();
            yield return Updates(3);

            foreach (var count in new[] { 3, 1, 7 })
            {
                var frame = Time.frameCount;
                var updates = probe.updates;
                var context = Context();
                var outcome = new Outcome();

                var pending = PlayControlTools.StepFrames(context, count);
                yield return Complete(pending, context, outcome);

                var clock = (GameClock)outcome.Result.Data;
                Assert.That(outcome.Error, Is.Null);
                Assert.That(Time.frameCount - frame, Is.EqualTo(count));
                Assert.That(probe.updates - updates, Is.EqualTo(count), "Update ran once in every frame.");
                Assert.That((clock.Stepped, clock.Frame, clock.Paused), Is.EqualTo(((int?)count, Time.frameCount, true)));
                Assert.That(StepDriver.Current, Is.Null);
            }

            yield return Updates(5);
            Assert.That(EditorApplication.isPaused, Is.True);
        }

        [UnityTest]
        public IEnumerator Steps_of_a_running_game_pause_it_first()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            var updates = probe.updates;
            var context = Context();
            var outcome = new Outcome();

            var pending = PlayControlTools.StepFrames(context, 5);
            Assert.That(EditorApplication.isPaused, Is.True, "The game is paused at once.");
            yield return Complete(pending, context, outcome);

            Assert.That(outcome.Error, Is.Null);
            Assert.That(probe.updates - updates, Is.InRange(5, 6), "A frame may run before the pause, and then five more.");
            Assert.That(((GameClock)outcome.Result.Data).Stepped, Is.EqualTo(5));
        }

        [UnityTest]
        public IEnumerator Stepping_that_has_run_out_of_time_does_not_block_the_next()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var now = DateTime.UtcNow;
            var runner = new CompletionRunner("UnityAiBridge.tests.playDeadline", () => now);
            var context = Context();
            var pending = PlayControlTools.StepFrames(context, 1000);
            var operation = runner.Add(context.RequestId, "step_frames", AccessLevel.SceneWrite, false, true, pending.Completion);
            try
            {
                Assert.That(runner.TryFinish(operation, context, false, out _, out _), Is.False);
                now += TimeSpan.FromHours(1);

                Assert.That(runner.TryFinish(operation, context, false, out _, out var error), Is.True);

                Assert.That(error.Message, Does.Contain("did not finish"));
                var second = Context();
                var outcome = new Outcome();
                yield return Complete(PlayControlTools.StepFrames(second, 2), second, outcome);
                Assert.That(((GameClock)outcome.Result.Data).Stepped, Is.EqualTo(2));
            }
            finally
            {
                runner.Remove(operation.RequestId);
            }
        }

        [UnityTest]
        public IEnumerator Game_that_would_stand_still_without_the_focus_is_set_going_by_every_tool_that_needs_frames()
        {
            Arrange();
            var ofTheProject = Application.runInBackground;
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var tools = new (string Name, Action Call)[]
            {
                ("wait_game_time", () => PlayControlTools.WaitGameTime(1)),
                ("wait_until", () => RuntimeStateTools.WaitUntil(Context(), "/Probe", "score", WaitOperator.Eq, 1000, "RuntimeProbe")),
                ("step_frames", () => PlayControlTools.StepFrames(Context())),
                ("resume_game", () => PlayControlTools.ResumeGame())
            };
            foreach (var tool in tools)
            {
                Application.runInBackground = false;
                tool.Call();
                Assert.That(Application.runInBackground, Is.True, tool.Name);
            }

            Application.runInBackground = false;
            var status = (PlayModeStatus)EditorTools.EnterPlayMode().Data;
            var again = (PlayModeStatus)EditorTools.EnterPlayMode().Data;

            Assert.That(Application.runInBackground, Is.True);
            Assert.That((status.Playing, status.Changed), Is.EqualTo((true, false)));
            Assert.That(status.Note, Does.Contain("runs in the background until it ends"));
            Assert.That(again.Note, Is.Null);

            yield return new ExitPlayMode();

            Assert.That(Application.runInBackground, Is.EqualTo(ofTheProject), "The setting of the project is as it was.");
            Assert.That(UnityAiBridge.Tools.PlayMode.WillRunInBackground, Is.False, "The next game of the user has it.");
        }

        [UnityTest]
        public IEnumerator Second_stepping_is_refused_and_resume_stops_the_first()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var first = Context();
            var pending = PlayControlTools.StepFrames(first, 500);

            var second = Assert.Throws<ToolException>(() => PlayControlTools.StepFrames(Context(), 2));
            PlayControlTools.ResumeGame();
            var outcome = new Outcome();
            yield return Complete(pending, first, outcome);

            Assert.That(second.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(second.Message, Does.Contain("500"));
            Assert.That(outcome.Error, Is.TypeOf<ToolException>());
            Assert.That(((ToolException)outcome.Error).Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(EditorApplication.isPaused, Is.False);
        }

        [UnityTest]
        public IEnumerator Wrong_number_of_frames_is_refused()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);

            foreach (var count in new[] { 0, -1, 1001 })
            {
                var error = Assert.Throws<ToolException>(() => PlayControlTools.StepFrames(Context(), count));
                Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments), count.ToString());
            }

            Assert.That(StepDriver.Current, Is.Null);
            Assert.That(EditorApplication.isPaused, Is.False, "A refused call does not pause the game.");
        }

        [UnityTest]
        public IEnumerator Game_that_ends_while_it_is_stepped_fails_the_stepping()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var context = Context();
            var pending = PlayControlTools.StepFrames(context, 1000);

            yield return new ExitPlayMode();
            var outcome = new Outcome();
            yield return Complete(pending, context, outcome);

            Assert.That(outcome.Error, Is.TypeOf<ToolException>());
            Assert.That(((ToolException)outcome.Error).Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(outcome.Error.Message, Does.Contain("The game ended").And.Contain("of 1000 frames"));
            Assert.That(StepDriver.Current, Is.Null);
        }

        [UnityTest]
        public IEnumerator Time_scale_is_set_and_wrong_values_are_refused()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);

            var clock = PlayControlTools.SetTimeScale(0.5f);

            Assert.That((Time.timeScale, clock.TimeScale, clock.PreviousTimeScale, clock.Changed), Is.EqualTo((0.5f, 0.5f, (float?)1f, (bool?)true)));
            Assert.That(PlayControlTools.SetTimeScale(0.5f).Changed, Is.False);
            foreach (var wrong in new[] { -1f, 100.5f, float.NaN })
            {
                Assert.That(Assert.Throws<ToolException>(() => PlayControlTools.SetTimeScale(wrong)).Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            }

            Assert.That(Time.timeScale, Is.EqualTo(0.5f));
        }

        [UnityTest]
        public IEnumerator Game_time_is_waited_in_seconds_of_the_game()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            PlayControlTools.SetTimeScale(8);
            var context = Context();
            var outcome = new Outcome();
            var start = Time.time;

            var pending = PlayControlTools.WaitGameTime(2);
            yield return Complete(pending, context, outcome);

            var clock = (GameClock)outcome.Result.Data;
            Assert.That(outcome.Error, Is.Null);
            Assert.That(clock.Waited, Is.GreaterThanOrEqualTo(2f));
            Assert.That(Time.time - start, Is.GreaterThanOrEqualTo(2f).And.LessThan(6f));
        }

        [UnityTest]
        public IEnumerator Waiting_for_game_time_is_refused_without_time()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            PlayControlTools.SetTimeScale(0);
            var scaleZero = Assert.Throws<ToolException>(() => PlayControlTools.WaitGameTime(1));
            PlayControlTools.SetTimeScale(1);
            PlayControlTools.PauseGame();
            var paused = Assert.Throws<ToolException>(() => PlayControlTools.WaitGameTime(1));
            PlayControlTools.ResumeGame();

            Assert.That(scaleZero.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(scaleZero.Hint, Does.Contain("set_time_scale"));
            Assert.That(paused.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(paused.Hint, Does.Contain("resume_game"));
            foreach (var wrong in new[] { 0f, -1f, 3601f, float.NaN })
            {
                Assert.That(Assert.Throws<ToolException>(() => PlayControlTools.WaitGameTime(wrong)).Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            }
        }

        [UnityTest]
        public IEnumerator Waiting_for_game_time_fails_when_the_game_is_paused_meanwhile()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var context = Context();
            var pending = PlayControlTools.WaitGameTime(30);
            PlayControlTools.PauseGame();
            var outcome = new Outcome();

            yield return Complete(pending, context, outcome);

            Assert.That(((ToolException)outcome.Error).Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(outcome.Error.Message, Does.Contain("paused"));
        }

        // ----- waiting for a value -----

        [UnityTest]
        public IEnumerator Wait_until_ends_when_the_condition_is_met()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            var context = Context();
            var outcome = new Outcome();
            var target = probe.updates + 20;

            var pending = RuntimeStateTools.WaitUntil(context, "/Probe", "updates", WaitOperator.Gt, target, "RuntimeProbe");
            yield return Complete(pending, context, outcome);

            var result = (WaitResult)outcome.Result.Data;
            Assert.That(outcome.Error, Is.Null);
            Assert.That(result.Met, Is.True);
            Assert.That((int)result.LastValue, Is.GreaterThan(target));
            Assert.That(FrameWatcher.IsWatching(context.RequestId), Is.False, "The check is over.");
        }

        [UnityTest]
        public IEnumerator Wait_until_that_is_met_already_does_not_wait()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var context = Context();

            var result = (WaitResult)RuntimeStateTools.WaitUntil(context, "/Probe", "score", WaitOperator.Eq, 5, "RuntimeProbe").Data;

            Assert.That((result.Met, (int)result.LastValue, result.WaitedMs), Is.EqualTo((true, 5, 0L)));
            Assert.That(FrameWatcher.IsWatching(context.RequestId), Is.False);
        }

        [UnityTest]
        public IEnumerator Wait_until_that_runs_out_of_time_is_ok_and_tells_the_last_value()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var context = Context();
            var outcome = new Outcome();

            var pending = RuntimeStateTools.WaitUntil(context, "/Probe", "score", WaitOperator.Eq, 999, "RuntimeProbe", 300);
            yield return Complete(pending, context, outcome);

            var result = (WaitResult)outcome.Result.Data;
            Assert.That(outcome.Error, Is.Null);
            Assert.That((result.Met, (int)result.LastValue), Is.EqualTo((false, 5)));
            Assert.That(result.WaitedMs, Is.GreaterThanOrEqualTo(300));
            Assert.That(FrameWatcher.IsWatching(context.RequestId), Is.False);
        }

        [UnityTest]
        public IEnumerator Wait_until_sees_a_value_that_lasted_one_frame_between_two_polls()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            var context = Context();
            var outcome = new Outcome();
            var pending = RuntimeStateTools.WaitUntil(context, "/Probe", "flash", WaitOperator.Eq, true, "RuntimeProbe", 5000);

            probe.FlashNextFrame();
            yield return Updates(15);
            Assert.That(probe.flash, Is.False, "The flag was up for one frame only.");
            yield return Complete(pending, context, outcome);

            Assert.That(outcome.Error, Is.Null);
            Assert.That(((WaitResult)outcome.Result.Data).Met, Is.True);
        }

        [UnityTest]
        public IEnumerator Wait_until_exists_waits_for_an_object_that_comes_later()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var context = Context();
            var outcome = new Outcome();

            var pending = RuntimeStateTools.WaitUntil(context, "/Late", "score", WaitOperator.Exists, null, "RuntimeProbe", 5000);
            yield return Updates(5);
            new GameObject("Late").AddComponent<RuntimeProbe>();
            yield return Complete(pending, context, outcome);

            Assert.That(outcome.Error, Is.Null);
            Assert.That(((WaitResult)outcome.Result.Data).Met, Is.True);
        }

        [UnityTest]
        public IEnumerator Wait_until_tells_the_agent_what_is_wrong_with_the_call()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var calls = new (string, TestDelegate, string)[]
            {
                ("unknown member", () => RuntimeStateTools.WaitUntil(Context(), "/Probe", "scor", WaitOperator.Eq, 1, "RuntimeProbe"), ToolErrorCodes.InvalidArguments),
                ("getter that throws", () => RuntimeStateTools.WaitUntil(Context(), "/Probe", "Exploding", WaitOperator.Eq, 1, "RuntimeProbe"), ToolErrorCodes.InvalidArguments),
                ("no such object", () => RuntimeStateTools.WaitUntil(Context(), "/Nowhere", "score", WaitOperator.Eq, 1, "RuntimeProbe"), ToolErrorCodes.ObjectNotFound),
                ("text for gt", () => RuntimeStateTools.WaitUntil(Context(), "/Probe", "score", WaitOperator.Gt, "many", "RuntimeProbe"), ToolErrorCodes.InvalidArguments),
                ("gt of a text", () => RuntimeStateTools.WaitUntil(Context(), "/Probe", "Greeting", WaitOperator.Gt, 1, "RuntimeProbe"), ToolErrorCodes.InvalidArguments),
                ("gt without value", () => RuntimeStateTools.WaitUntil(Context(), "/Probe", "score", WaitOperator.Gt, null, "RuntimeProbe"), ToolErrorCodes.InvalidArguments),
                ("contains without value", () => RuntimeStateTools.WaitUntil(Context(), "/Probe", "numbers", WaitOperator.Contains, null, "RuntimeProbe"), ToolErrorCodes.InvalidArguments),
                ("contains of a number", () => RuntimeStateTools.WaitUntil(Context(), "/Probe", "score", WaitOperator.Contains, 1, "RuntimeProbe"), ToolErrorCodes.InvalidArguments),
                ("no timeout", () => RuntimeStateTools.WaitUntil(Context(), "/Probe", "score", WaitOperator.Eq, 1, "RuntimeProbe", 0), ToolErrorCodes.InvalidArguments),
                ("too long", () => RuntimeStateTools.WaitUntil(Context(), "/Probe", "score", WaitOperator.Eq, 1, "RuntimeProbe", 600001), ToolErrorCodes.InvalidArguments),
                ("no component", () => RuntimeStateTools.WaitUntil(Context(), "/Probe", "score", WaitOperator.Eq, 1), ToolErrorCodes.InvalidArguments),
                ("empty member", () => RuntimeStateTools.WaitUntil(Context(), "/Probe", " ", WaitOperator.Eq, 1, "RuntimeProbe"), ToolErrorCodes.InvalidArguments)
            };

            foreach (var (name, call, code) in calls)
            {
                Assert.That(Assert.Throws<ToolException>(call, name).Code, Is.EqualTo(code), name);
            }
        }

        [UnityTest]
        public IEnumerator Wait_until_is_refused_on_a_paused_game_and_fails_when_the_game_is_paused_meanwhile()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var context = Context();
            var pending = RuntimeStateTools.WaitUntil(context, "/Probe", "score", WaitOperator.Eq, 999, "RuntimeProbe", 30000);
            PlayControlTools.PauseGame();
            var outcome = new Outcome();

            var refused = Assert.Throws<ToolException>(() => RuntimeStateTools.WaitUntil(Context(), "/Probe", "score", WaitOperator.Eq, 5, "RuntimeProbe"));
            yield return Complete(pending, context, outcome);

            Assert.That(refused.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(refused.Hint, Does.Contain("resume_game"));
            Assert.That(((ToolException)outcome.Error).Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(FrameWatcher.IsWatching(context.RequestId), Is.False);
        }

        [UnityTest]
        public IEnumerator Checks_and_steps_do_not_outlive_the_game()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var context = Context();
            RuntimeStateTools.WaitUntil(context, "/Probe", "score", WaitOperator.Eq, 999, "RuntimeProbe", 30000);
            Assert.That(FrameWatcher.IsWatching(context.RequestId), Is.True);
            PlayControlTools.StepFrames(Context(), 1000);

            yield return new ExitPlayMode();
            Assert.That(FrameWatcher.IsWatching(context.RequestId), Is.False);

            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            Assert.That(StepDriver.Current, Is.Null, "The next game has no steps to run.");
            Assert.That(FrameWatcher.IsWatching(context.RequestId), Is.False);
        }

        // ----- state -----

        [UnityTest]
        public IEnumerator Values_of_the_game_are_read_each_member_on_its_own()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var members = new[] { "score", "_secret", "updates", "Exploding", "nothing", "inventory.items[0].count", "slots[\"head\"]", "config", "friend", "numbers" };

            var values = RuntimeStateTools.GetRuntimeValues(Context(), "/Probe", members, "RuntimeProbe");

            Assert.That((int)values.Values["score"], Is.EqualTo(5));
            Assert.That((int)values.Values["_secret"], Is.EqualTo(42));
            Assert.That((int)values.Values["updates"], Is.GreaterThan(0), "It has run.");
            Assert.That((string)values.Values["Exploding"]["error"], Is.EqualTo("InvalidOperationException: boom"));
            Assert.That((string)values.Values["nothing"]["error"], Does.Contain("no field or property 'nothing'"));
            Assert.That((int)values.Values["inventory.items[0].count"], Is.EqualTo(1));
            Assert.That((int)values.Values["slots[\"head\"]"], Is.EqualTo(1));
            Assert.That(values.Values["config"].Type, Is.EqualTo(JTokenType.Null));
            Assert.That((string)values.Values["friend"]["name"], Is.EqualTo("Friend"));
            Assert.That(values.Values["numbers"].Count(), Is.EqualTo(3));
            Assert.That(values.Frame, Is.EqualTo(Time.frameCount));
            Assert.That(_objects.Resolve<RuntimeProbe>(values.Id), Is.SameAs(Probe()));
            Assert.That(values.Truncated, Is.Null);
        }

        [UnityTest]
        public IEnumerator Values_are_read_from_the_component_by_its_id_and_from_a_paused_game()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            PlayControlTools.PauseGame();
            yield return Updates(3);

            var values = RuntimeStateTools.GetRuntimeValues(Context(), _objects.GetId(probe), new[] { "score", "score" });

            Assert.That(values.Values.Keys, Is.EqualTo(new[] { "score" }), "The same member twice is read once.");
            Assert.That((int)values.Values["score"], Is.EqualTo(5));
        }

        [UnityTest]
        public IEnumerator Values_that_are_too_long_say_how_to_read_the_rest()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);

            var values = RuntimeStateTools.GetRuntimeValues(Context(), "/Probe", new[] { "hundred" }, "RuntimeProbe");

            Assert.That(values.Values["hundred"].Count(), Is.EqualTo(MemberJson.MaxItems));
            Assert.That(values.Truncated["hundred"], Does.Contain("120"));
        }

        [UnityTest]
        public IEnumerator Values_that_would_make_the_answer_too_long_are_left_out_by_name()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            probe.numbers = Enumerable.Range(0, 50).ToArray();
            probe.inventory.items = Enumerable.Range(0, 50).Select(i => new RuntimeItem { name = new string('n', 400), count = i }).ToList();

            var values = RuntimeStateTools.GetRuntimeValues(Context(), "/Probe", new[] { "inventory.items", "inventory", "score" }, "RuntimeProbe").Values;
            var change = RuntimeStateTools.SetRuntimeValue(Context(), "/Probe", "inventory.items", values["inventory.items"].DeepClone(), "RuntimeProbe");

            Assert.That(((JArray)values["inventory.items"]).Count, Is.EqualTo(50));
            Assert.That((string)values["inventory"]["error"], Does.Contain("Left out").And.Contain("a call of its own"));
            Assert.That((int)values["score"], Is.EqualTo(5), "What is short is still there.");
            Assert.That(change.Before, Is.Null);
            Assert.That(change.Truncated, Does.Contain("value before is left out"));
            Assert.That(((JArray)change.After).Count, Is.EqualTo(50));
        }

        [UnityTest]
        public IEnumerator Wrong_request_for_values_is_refused()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();

            Assert.That(Assert.Throws<ToolException>(() => RuntimeStateTools.GetRuntimeValues(Context(), "/Probe", new string[0], "RuntimeProbe")).Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(Assert.Throws<ToolException>(() => RuntimeStateTools.GetRuntimeValues(Context(), "/Probe", new[] { " " }, "RuntimeProbe")).Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(Assert.Throws<ToolException>(() => RuntimeStateTools.GetRuntimeValues(Context(), "/Probe", Enumerable.Range(0, 51).Select(i => "m" + i).ToArray(), "RuntimeProbe")).Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(Assert.Throws<ToolException>(() => RuntimeStateTools.GetRuntimeValues(Context(), "/Probe", new[] { "score" })).Code, Is.EqualTo(ToolErrorCodes.InvalidArguments), "The object has more than one component.");
            Assert.That(probe, Is.Not.Null);
            yield break;
        }

        [UnityTest]
        public IEnumerator Destroyed_objects_are_told_so()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            var id = _objects.GetId(probe);
            Object.Destroy(probe.friend);
            yield return Updates(3);

            var values = RuntimeStateTools.GetRuntimeValues(Context(), id, new[] { "friend", "friend.name" });

            Assert.That((bool)values.Values["friend"]["destroyed"], Is.True);
            Assert.That((string)values.Values["friend.name"]["error"], Does.Contain("is a destroyed"));

            Object.Destroy(probe.gameObject);
            yield return Updates(3);
            var error = Assert.Throws<ToolException>(() => RuntimeStateTools.GetRuntimeValues(Context(), id, new[] { "score" }));
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
        }

        [UnityTest]
        public IEnumerator Value_is_written_into_the_game_and_the_game_goes_on_with_it()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            var context = Context();

            var change = RuntimeStateTools.SetRuntimeValue(context, "/Probe", "_secret", 7, "RuntimeProbe");
            var items = RuntimeStateTools.SetRuntimeValue(context, "/Probe", "inventory.items[1].count", 20, "RuntimeProbe");
            var mood = RuntimeStateTools.SetRuntimeValue(context, "/Probe", "mood", "Angry", "RuntimeProbe");
            yield return Updates(3);

            Assert.That(((int)change.Before, (int)change.After), Is.EqualTo((42, 7)));
            Assert.That(probe.Describe(), Does.EndWith("7"));
            Assert.That(((int)items.Before, (int)items.After, probe.inventory.items[1].count), Is.EqualTo((2, 20, 20)));
            Assert.That((string)mood.After, Is.EqualTo("Angry"));
            Assert.That(change.Frame, Is.GreaterThan(0));
            Assert.That(_objects.Resolve<RuntimeProbe>(change.Id), Is.SameAs(probe));
        }

        [UnityTest]
        public IEnumerator Writing_into_an_asset_through_a_component_is_refused_in_the_game()
        {
            AssetDatabase.CreateFolder("Assets", "AiBridgePlayTests");
            _config = ScriptableObject.CreateInstance<RuntimeConfig>();
            AssetDatabase.CreateAsset(_config, Folder + "/Config.asset");
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            Assert.That(probe.config, Is.Not.Null, "The scene holds the asset.");

            var error = Assert.Throws<ToolException>(() => RuntimeStateTools.SetRuntimeValue(Context(), "/Probe", "config.gravity", 1, "RuntimeProbe"));
            var read = RuntimeStateTools.GetRuntimeValues(Context(), "/Probe", new[] { "config.gravity" }, "RuntimeProbe");

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(error.Message, Does.Contain("asset").And.Contain(Folder + "/Config.asset"));
            Assert.That((float)read.Values["config.gravity"], Is.EqualTo(9.8f));
            Assert.That(AssetDatabase.LoadAssetAtPath<RuntimeConfig>(Folder + "/Config.asset").gravity, Is.EqualTo(9.8f));
        }

        [UnityTest]
        public IEnumerator Wrong_write_changes_nothing_in_the_game()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            var context = Context();

            var path = Assert.Throws<ToolException>(() => RuntimeStateTools.SetRuntimeValue(context, "/Probe", "scor", 1, "RuntimeProbe"));
            var value = Assert.Throws<ToolException>(() => RuntimeStateTools.SetRuntimeValue(context, "/Probe", "score", "many", "RuntimeProbe"));

            Assert.That(path.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(value.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(probe.score, Is.EqualTo(5));
            yield break;
        }

        // ----- the errors of the game -----

        [UnityTest]
        public IEnumerator Errors_are_those_of_the_game_and_not_of_the_editor_before_it()
        {
            LogAssert.Expect(LogType.Error, "before the game");
            Debug.LogError("before the game");
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            Assert.That(RuntimeStateTools.GetRuntimeErrors().Errors, Is.Empty);
            LogAssert.Expect(LogType.Error, "in the game");
            Debug.LogError("in the game");
            for (var i = 0; i < 3; i++)
            {
                LogAssert.Expect(LogType.Error, "again");
                Debug.LogError("again");
            }

            LogAssert.Expect(LogType.Exception, "InvalidOperationException: thrown");
            Debug.LogException(new InvalidOperationException("thrown"));
            Debug.Log("only a message");

            var errors = RuntimeStateTools.GetRuntimeErrors();
            var all = RuntimeStateTools.GetRuntimeErrors(false, true, 500);
            var allMessages = all.Errors.Select(e => e.Message).ToList();
            var firstPage = RuntimeStateTools.GetRuntimeErrors(limit: 2);
            var secondPage = RuntimeStateTools.GetRuntimeErrors(limit: 2, cursor: firstPage.NextCursor);

            Assert.That(errors.Errors.Select(e => e.Message), Is.EqualTo(new[] { "in the game", "again", "InvalidOperationException: thrown" }));
            Assert.That(errors.Errors.Select(e => e.Count), Is.EqualTo(new int?[] { null, 3, null }));
            Assert.That(errors.Errors.Select(e => e.StackTrace), Is.All.Null);
            Assert.That(errors.Total, Is.EqualTo(3));
            Assert.That(errors.Errors[0].Time, Does.Match("^\\d{4}-\\d\\d-\\d\\d \\d\\d:\\d\\d:\\d\\d$"));
            Assert.That(allMessages.IndexOf("before the game"), Is.GreaterThanOrEqualTo(0).And.LessThan(allMessages.IndexOf("in the game")), "Also what came before, oldest first.");
            Assert.That(all.Errors.Select(e => e.StackTrace), Is.All.Not.Null);
            Assert.That(firstPage.Errors.Count, Is.EqualTo(2));
            Assert.That(secondPage.Errors.Select(e => e.Message), Is.EqualTo(new[] { "InvalidOperationException: thrown" }));
            Assert.That(secondPage.NextCursor, Is.Null);
            Assert.That(Assert.Throws<ToolException>(() => RuntimeStateTools.GetRuntimeErrors(limit: 0)).Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(errors.Dropped, Is.Null);

            for (var i = 0; i < 200; i++)
            {
                RuntimeErrors.Record(LogType.Error, "flood " + i, "");
            }

            var flooded = RuntimeStateTools.GetRuntimeErrors();
            Assert.That((flooded.Total, flooded.Dropped, flooded.Errors[0].Message), Is.EqualTo((200, (int?)3, "in the game")));
        }

        // ----- the game -----

        // The game is entered by the test itself: the test runner takes EnterPlayMode only from the method of the test.
        private void Arrange()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var probe = new GameObject("Probe").AddComponent<RuntimeProbe>();
            probe.friend = new GameObject("Friend");
            probe.config = _config;
        }

        private static RuntimeProbe Probe()
        {
            return Object.FindFirstObjectByType<RuntimeProbe>();
        }

        private ToolContext Context()
        {
            return new ToolContext(
                "r" + ++_requests, _objects, null, new TypeResolver(), null, null, default, new MemberAccessor(_objects));
        }

        private static IEnumerator Updates(int count)
        {
            for (var i = 0; i < count; i++)
            {
                yield return null;
            }
        }

        private sealed class Outcome
        {
            public ToolResult Result;
            public Exception Error;
        }

        // Does what the bridge does: asks the completion once per update of the editor until it has an answer.
        private static IEnumerator Complete(ToolResult pending, ToolContext context, Outcome outcome, int maxUpdates = 3000)
        {
            var completion = (IResumableCompletion)Activator.CreateInstance(pending.Completion.Type);
            var state = (JObject)ToolJson.ToToken(pending.Completion.State);
            for (var i = 0; i < maxUpdates; i++)
            {
                bool done;
                try
                {
                    done = completion.TryComplete(context, state, out outcome.Result);
                }
                catch (Exception e)
                {
                    outcome.Error = e;
                    done = true;
                }

                if (done)
                {
                    yield break;
                }

                yield return null;
            }

            outcome.Error = new TimeoutException($"{pending.Completion.Type.Name} did not end in {maxUpdates} updates.");
        }
    }
}
