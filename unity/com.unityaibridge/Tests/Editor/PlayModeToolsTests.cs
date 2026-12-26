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
    [Category("Slow")]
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
                ("watch_values", () => WatchTools.WatchValues(Context(), new[] { Value("/Probe", "RuntimeProbe", "score") }, 1)),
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

        // ----- recording values -----

        [UnityTest]
        public IEnumerator Watch_values_records_a_row_every_interval_of_game_time()
        {
            Arrange();
            var body = new GameObject("Body").AddComponent<Rigidbody>();
            body.useGravity = false;
            body.gameObject.AddComponent<ConstantForce>().force = new Vector3(0, 0, 10);
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var context = Context();
            var outcome = new Outcome();

            var pending = WatchTools.WatchValues(
                context,
                new[] { Value("/Body", "Rigidbody", "linearVelocity"), Value("/Probe", "RuntimeProbe", "updates"), Value("/Probe", "RuntimeProbe", "Greeting") },
                1,
                0.1f);
            Assert.That(FrameWatcher.IsWatching("watch:" + context.RequestId), Is.True);
            Assert.That(pending.Completion.Timeout, Is.EqualTo(TimeSpan.FromSeconds(12)), "Twice the time of the game, and 10 s.");
            yield return Complete(pending, context, outcome, 100000);

            Assert.That(outcome.Error, Is.Null);
            var recording = (ValueRecording)outcome.Result.Data;
            Assert.That(recording.Samples.Count, Is.InRange(9, 11));
            Assert.That(recording.Note, Is.Null);
            var times = recording.Samples.Select(s => s.Time).ToList();
            Assert.That(times, Is.Ordered.Ascending);
            Assert.That(times[0], Is.LessThan(0.1));
            Assert.That(times[times.Count - 1], Is.GreaterThanOrEqualTo(0.999));
            Assert.That(recording.Samples.Select(s => s.Frame), Is.Ordered.Ascending);
            var speeds = recording.Samples.Select(s => (float)s.Values[0]["z"]).ToList();
            Assert.That(speeds, Is.Ordered.Ascending);
            Assert.That(speeds[speeds.Count - 1] - speeds[0], Is.GreaterThan(5), "10 m/s2 for about a second.");
            var velocity = recording.Series[0];
            Assert.That(velocity.Name, Is.EqualTo("/Body Rigidbody.linearVelocity"));
            Assert.That(((float)velocity.Min["z"], (float)velocity.Max["z"]), Is.EqualTo((speeds[0], speeds[speeds.Count - 1])));
            Assert.That(JToken.DeepEquals(velocity.First, recording.Samples[0].Values[0]), Is.True);
            Assert.That(JToken.DeepEquals(velocity.Last, recording.Samples[recording.Samples.Count - 1].Values[0]), Is.True);
            var updates = recording.Series[1];
            Assert.That(updates.Max.Type, Is.EqualTo(JTokenType.Integer));
            Assert.That((int)updates.Max, Is.GreaterThan((int)updates.Min));
            Assert.That((recording.Series[2].Min, recording.Series[2].Max, (string)recording.Series[2].Last), Is.EqualTo(((JToken)null, (JToken)null, "hi")), "A text has no range.");
            Assert.That(FrameWatcher.IsWatching("watch:" + context.RequestId), Is.False);
            Assert.That(ValueRecorder.Find(context.RequestId), Is.Null, "The rows are given away.");
        }

        [UnityTest]
        public IEnumerator Watch_values_stopped_by_a_pause_or_time_scale_0_gives_the_rows_so_far_with_a_note()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            // A fixed step of game time: one slow frame of the editor (a collection of garbage in a long run) would otherwise pass
            // up to Time.maximumDeltaTime of game time at once and leave out the rows of the steps it jumps over.
            var capture = Time.captureDeltaTime;
            Time.captureDeltaTime = 0.02f;
            try
            {
                foreach (var paused in new[] { true, false })
                {
                    var context = Context();
                    var outcome = new Outcome();
                    var start = Time.time;

                    var pending = WatchTools.WatchValues(context, new[] { Value("/Probe", "RuntimeProbe", "updates") }, 1, 0.1f);
                    while (Time.time - start < 0.5f)
                    {
                        yield return null;
                    }

                    if (paused)
                    {
                        PlayControlTools.PauseGame();
                    }
                    else
                    {
                        Time.timeScale = 0;
                    }

                    yield return Complete(pending, context, outcome, 100000);

                    Assert.That(outcome.Error, Is.Null, paused ? "pause" : "time scale");
                    var recording = (ValueRecording)outcome.Result.Data;
                    Assert.That(recording.Samples.Count, Is.InRange(4, 7), "About five rows in half a second.");
                    Assert.That(recording.Note, Does.Contain(paused ? "The game was paused." : "Time scale of the game became 0.").And.Contain("of 1 s of game time"));
                    Assert.That(FrameWatcher.IsWatching("watch:" + context.RequestId), Is.False);
                    PlayControlTools.ResumeGame();
                    Time.timeScale = 1;
                    yield return Updates(3);
                }
            }
            finally
            {
                Time.captureDeltaTime = capture;
            }
        }

        [UnityTest]
        public IEnumerator Watch_values_without_a_row_fails_and_one_cut_by_the_end_of_the_game_keeps_its_rows()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var context = Context();
            var outcome = new Outcome();
            var pending = WatchTools.WatchValues(context, new[] { Value("/Probe", "RuntimeProbe", "updates") }, 1, 0.1f);
            PlayControlTools.PauseGame();

            yield return Complete(pending, context, outcome, 100000);

            Assert.That(((ToolException)outcome.Error).Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(outcome.Error.Message, Does.StartWith("No row was recorded. The game was paused."));
            PlayControlTools.ResumeGame();
            yield return Updates(3);

            var ending = Context();
            var cut = new Outcome();
            var start = Time.time;
            var running = WatchTools.WatchValues(ending, new[] { Value("/Probe", "RuntimeProbe", "updates") }, 10, 0.1f);
            while (Time.time - start < 0.3f)
            {
                yield return null;
            }

            yield return new ExitPlayMode();
            yield return Complete(running, ending, cut, 100000);

            Assert.That(cut.Error, Is.Null);
            var recording = (ValueRecording)cut.Result.Data;
            Assert.That(recording.Samples.Count, Is.InRange(2, 6));
            Assert.That(recording.Note, Does.StartWith("The game ended.").And.Contain("of 10 s of game time"));
        }

        [UnityTest]
        public IEnumerator Watch_values_tells_what_is_wrong_before_it_starts()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var contexts = new System.Collections.Generic.List<ToolContext>();
            ToolContext Asked()
            {
                contexts.Add(Context());
                return contexts[contexts.Count - 1];
            }

            var updates = Value("/Probe", "RuntimeProbe", "updates");
            var calls = new (string, TestDelegate, string)[]
            {
                ("unknown member", () => WatchTools.WatchValues(Asked(), new[] { updates, Value("/Probe", "RuntimeProbe", "scor") }, 1), ToolErrorCodes.InvalidArguments),
                ("no such object", () => WatchTools.WatchValues(Asked(), new[] { Value("/Nowhere", "RuntimeProbe", "score") }, 1), ToolErrorCodes.ObjectNotFound),
                ("no component", () => WatchTools.WatchValues(Asked(), new[] { Value("/Probe", null, "score") }, 1), ToolErrorCodes.InvalidArguments),
                ("empty member", () => WatchTools.WatchValues(Asked(), new[] { Value("/Probe", "RuntimeProbe", " ") }, 1), ToolErrorCodes.InvalidArguments),
                ("eleven values", () => WatchTools.WatchValues(Asked(), Enumerable.Repeat(updates, 11).ToArray(), 1), ToolErrorCodes.InvalidArguments),
                ("no values", () => WatchTools.WatchValues(Asked(), new RuntimeWatch[0], 1), ToolErrorCodes.InvalidArguments),
                ("too short", () => WatchTools.WatchValues(Asked(), new[] { updates }, 0.05f), ToolErrorCodes.InvalidArguments),
                ("too long", () => WatchTools.WatchValues(Asked(), new[] { updates }, 121), ToolErrorCodes.InvalidArguments),
                ("interval too short", () => WatchTools.WatchValues(Asked(), new[] { updates }, 1, 0.01f), ToolErrorCodes.InvalidArguments),
                ("interval too long", () => WatchTools.WatchValues(Asked(), new[] { updates }, 10, 6), ToolErrorCodes.InvalidArguments),
                ("501 rows", () => WatchTools.WatchValues(Asked(), new[] { updates }, 10, 0.02f), ToolErrorCodes.InvalidArguments)
            };

            foreach (var (name, call, code) in calls)
            {
                Assert.That(Assert.Throws<ToolException>(call, name).Code, Is.EqualTo(code), name);
            }

            var rows = Assert.Throws<ToolException>(() => WatchTools.WatchValues(Asked(), new[] { updates }, 10, 0.02f));
            Assert.That((rows.Message, rows.Hint), Is.EqualTo(("10 s every 0.02 s would be 501 rows, and at most 500 are taken.", "Use an interval of at least 0.021 s, or fewer seconds.")));
            Assert.That(ValueRecorder.PlannedRows(9.98f, 0.02f), Is.EqualTo(500));
            Assert.That(ValueRecorder.PlannedRows(1, 0.1f), Is.EqualTo(11));

            PlayControlTools.PauseGame();
            Assert.That(Assert.Throws<ToolException>(() => WatchTools.WatchValues(Asked(), new[] { updates }, 1)).Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            PlayControlTools.ResumeGame();
            Time.timeScale = 0;
            Assert.That(Assert.Throws<ToolException>(() => WatchTools.WatchValues(Asked(), new[] { updates }, 1)).Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Time.timeScale = 1;
            Assert.That(contexts.Where(c => ValueRecorder.Find(c.RequestId) != null || FrameWatcher.IsWatching("watch:" + c.RequestId)), Is.Empty, "Nothing was started.");

            // A reload of scripts takes the rows away, and a cancelled recording reads no more.
            var lost = Assert.Throws<ToolException>(() => new WatchValuesCompletion().TryComplete(Context(), new JObject { ["requestId"] = "gone" }, out _));
            Assert.That(lost.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            var context = Context();
            var pending = WatchTools.WatchValues(context, new[] { updates }, 5);
            new WatchValuesCompletion().Cancel((JObject)ToolJson.ToToken(pending.Completion.State));
            Assert.That((ValueRecorder.Find(context.RequestId), FrameWatcher.IsWatching("watch:" + context.RequestId)), Is.EqualTo(((ValueRecorder)null, false)));
        }

        [Test]
        public void Watch_values_answer_of_500_rows_of_10_vectors_fits_the_server()
        {
            var watches = Enumerable.Range(0, 10).Select(i => Value("/Car" + i, "Rigidbody", "linearVelocity")).ToList();
            var rows = Enumerable.Range(0, 500).Select(r => new ValueSample
            {
                Time = Math.Round(r * 0.0213, 4),
                Frame = 1000 + r,
                Values = watches.Select((w, i) => (JToken)new JObject { ["x"] = (r * 0.123456789f) + i, ["y"] = -r * 1.987654321f, ["z"] = 1000.1234567f / (r + 1) }).ToList()
            }).ToList();

            var answer = ValueRecorder.Compose(watches, rows, "The game was paused.");
            var text = ToolJson.ToToken(answer).ToString(Newtonsoft.Json.Formatting.None);

            Assert.That(text.Length, Is.LessThan(40000).And.GreaterThan(30000), "Short enough for the server, and not much shorter.");
            Assert.That(answer.Samples[0], Is.SameAs(rows[0]));
            Assert.That(answer.Samples[answer.Samples.Count - 1], Is.SameAs(rows[499]));
            var gaps = answer.Samples.Zip(answer.Samples.Skip(1), (a, b) => b.Frame - a.Frame).ToList();
            Assert.That(gaps.Max() - gaps.Min(), Is.LessThanOrEqualTo(1), "The rows are left out evenly.");
            Assert.That(answer.Note, Is.EqualTo(
                $"The game was paused. {500 - answer.Samples.Count} of 500 rows are left out, evenly, to keep the answer short: "
                + "record fewer values or use a longer interval to see them all."));
            Assert.That(((float)answer.Series[0].Max["x"], (float)answer.Series[0].Min["y"], (float)answer.Series[0].Max["z"]), Is.EqualTo((499 * 0.123456789f, -499 * 1.987654321f, 1000.1234567f)), "The range counts all rows.");
            Assert.That(answer.Series[9].Name, Is.EqualTo("/Car9 Rigidbody.linearVelocity"));

            var few = ValueRecorder.Compose(watches, rows.Take(20).ToList(), null);
            Assert.That((few.Samples.Count, few.Note), Is.EqualTo((20, (string)null)));
        }

        [Test]
        public void Watch_values_ranges_take_every_row_part_by_part_and_skip_what_could_not_be_read()
        {
            JToken Vector(int x, int y) => new JObject { ["x"] = x, ["y"] = y };
            JToken Error() => new JObject { ["error"] = "gone" };
            var columns = new[]
            {
                new[] { Vector(1, 5), Vector(9, -2), Vector(3, 0) },
                new[] { new JValue(2), Error(), new JValue(1) },
                new[] { Error(), Error(), Error() },
                new[] { new JValue(2), Vector(1, 1), new JValue(3) },
                new[] { Vector(1, 1), new JValue(2), Vector(3, 3) },
                // MemberAccessor gives a number that is not finite as a text.
                new[] { new JValue(1), new JValue("NaN"), new JValue(3) }
            };
            var watches = columns.Select((c, i) => Value("/Probe", "RuntimeProbe", "v" + i)).ToList();
            var rows = Enumerable.Range(0, 3).Select(r => new ValueSample { Values = columns.Select(c => c[r]).ToList() }).ToList();

            var series = ValueRecorder.Compose(watches, rows, null).Series;

            string Text(JToken token) => token?.ToString(Newtonsoft.Json.Formatting.None);
            Assert.That((Text(series[0].Min), Text(series[0].Max)), Is.EqualTo(("{\"x\":1,\"y\":-2}", "{\"x\":9,\"y\":5}")));
            Assert.That((Text(series[1].Min), Text(series[1].Max), Text(series[1].Last)), Is.EqualTo(("1", "2", "1")));
            Assert.That(series.Skip(2).All(s => s.Min == null && s.Max == null), Is.True, "Errors only, mixed kinds and texts have no range.");
        }

        [Test]
        public void Watch_values_answer_with_values_too_big_for_the_room_stays_short()
        {
            var watches = Enumerable.Range(0, 10).Select(i => Value("/Probe", "RuntimeProbe", "v" + i)).ToList();
            var big = WatchedSource.Shorten(new JValue(new string('"', 1000)));
            var rows = Enumerable.Range(0, 3).Select(r => new ValueSample { Frame = r, Values = watches.Select(w => big).ToList() }).ToList();

            foreach (var count in new[] { 1, 3 })
            {
                var answer = ValueRecorder.Compose(watches, rows.Take(count).ToList(), null);

                Assert.That(ToolJson.ToToken(answer).ToString(Newtonsoft.Json.Formatting.None).Length, Is.LessThan(40000), $"{count} rows");
                Assert.That(answer.Samples, Has.Count.EqualTo(1), $"{count} rows");
                Assert.That(answer.Note, count == 1 ? Is.Null : Does.StartWith("2 of 3 rows are left out"), $"{count} rows");
            }
        }

        [UnityTest]
        public IEnumerator Watch_values_takes_one_row_per_frame_when_a_frame_passes_many_intervals()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var capture = Time.captureDeltaTime;
            Time.captureDeltaTime = 0.25f;
            try
            {
                var context = Context();
                var outcome = new Outcome();

                var pending = WatchTools.WatchValues(context, new[] { Value("/Probe", "RuntimeProbe", "updates") }, 1, 0.02f);
                yield return Complete(pending, context, outcome, 100000);

                Assert.That(outcome.Error, Is.Null);
                var samples = ((ValueRecording)outcome.Result.Data).Samples;
                Assert.That(samples.Count, Is.InRange(4, 5));
                Assert.That(samples.Select(s => s.Frame), Is.Unique);
                Assert.That(samples.Select(s => s.Time), Is.Unique);
            }
            finally
            {
                Time.captureDeltaTime = capture;
            }
        }

        [UnityTest]
        public IEnumerator Watch_values_keeps_rows_of_an_object_that_is_destroyed_and_ends_when_out_of_time()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var context = Context();
            var outcome = new Outcome();
            var start = Time.time;

            var pending = WatchTools.WatchValues(context, new[] { Value("/Probe", "RuntimeProbe", "updates") }, 0.6f, 0.1f);
            while (Time.time - start < 0.3f)
            {
                yield return null;
            }

            Object.Destroy(Probe().gameObject);
            yield return Complete(pending, context, outcome, 100000);

            Assert.That(outcome.Error, Is.Null);
            var recording = (ValueRecording)outcome.Result.Data;
            Assert.That(recording.Samples[0].Values[0].Type, Is.EqualTo(JTokenType.Integer));
            Assert.That(recording.Series[0].Last["error"], Is.Not.Null);
            Assert.That(recording.Series[0].Max.Type, Is.EqualTo(JTokenType.Integer), "The range is that of the rows that could be read.");

            // The deadline of a call that times out in half a second is a quarter of a second away.
            new GameObject("Body").AddComponent<Rigidbody>().useGravity = false;
            var slow = Context();
            var cut = new Outcome();
            var sources = WatchedSource.List(slow, new[] { Value("/Body", "Rigidbody", "mass") }, "values");
            ValueRecorder.Begin(slow, sources, 100, 0.5, TimeSpan.FromSeconds(0.5));
            var state = ToolResult.CompleteWhen<WatchValuesCompletion>(new { RequestId = slow.RequestId }, TimeSpan.FromSeconds(1));
            yield return Complete(state, slow, cut, 100000);

            Assert.That(cut.Error, Is.Null);
            Assert.That(((ValueRecording)cut.Result.Data).Note, Does.StartWith("The call ran out of time").And.Contain("of 100 s of game time"));
        }

        [UnityTest]
        public IEnumerator Watch_values_that_cannot_record_says_why_and_without_a_row_hints_at_the_cause()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var updates = Value("/Probe", "RuntimeProbe", "updates");

            var good = Context();
            var broken = new ToolContext("broken", _objects, null, new TypeResolver(), null, null, default, null);
            ValueRecorder.Begin(broken, WatchedSource.List(good, new[] { updates }, "values"), 1, 0.1, TimeSpan.FromSeconds(20));
            var failed = new Outcome();
            yield return Complete(ToolResult.CompleteWhen<WatchValuesCompletion>(new { RequestId = "broken" }, TimeSpan.FromSeconds(20)), broken, failed, 100000);

            Assert.That(((ToolException)failed.Error).Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(failed.Error.Message, Does.StartWith("The values could not be recorded: "));

            var still = Context();
            var stopped = new Outcome();
            var pending = WatchTools.WatchValues(still, new[] { updates }, 1);
            Time.timeScale = 0;
            yield return Complete(pending, still, stopped, 100000);
            Time.timeScale = 1;

            Assert.That(((ToolException)stopped.Error).Hint, Is.EqualTo(ValueRecorder.TimeScaleHint));
            yield return Updates(3);

            var ending = Context();
            var ended = new Outcome();
            var last = WatchTools.WatchValues(ending, new[] { updates }, 1);
            ValueRecorder.Find(ending.RequestId).Stop("The game ended.", ValueRecorder.GameEndedHint);
            yield return Complete(last, ending, ended, 100000);

            Assert.That(((ToolException)ended.Error).Hint, Is.EqualTo(ValueRecorder.GameEndedHint));

            var uncollected = Context();
            WatchTools.WatchValues(uncollected, new[] { updates }, 5);
            yield return new ExitPlayMode();
            Assert.That(ValueRecorder.Find(uncollected.RequestId), Is.Not.Null, "The rows wait for the call to take them.");
            yield return new EnterPlayMode(false);
            Assert.That(ValueRecorder.Find(uncollected.RequestId), Is.Null, "A new game forgets the recordings of the last one.");
            yield return new ExitPlayMode();
            var lost = Assert.Throws<ToolException>(() => new WatchValuesCompletion().TryComplete(Context(), new JObject { ["requestId"] = "gone" }, out _));
            Assert.That(lost.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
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

        private static RuntimeWatch Value(string target, string component, string member)
        {
            return new RuntimeWatch { Target = target, Component = component, Member = member };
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
