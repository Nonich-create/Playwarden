using System;
using System.Collections;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Unity.Profiling;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tests.Components;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// get_performance_summary and get_profiler_hotspots. The tests without frames go through the real dispatcher (cancel, time limit, reload);
    /// the tests with frames call the tool and ask its completion at every update of the editor, as the bridge does.
    /// </summary>
    public class ProfilerToolsTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.profiler";
        private static readonly ProfilerMarker EditorMarker = new ProfilerMarker("UabEditorSlowWork");

        private DispatcherHarness _bridge;
        private ObjectResolver _objects;
        private int _requests;
        private bool _wasEnabled;
        private bool _wasEditor;
        private bool _optionsEnabled;
        private EnterPlayModeOptions _options;

        [SetUp]
        public void SetUp()
        {
            ProfilerSession.Release();
            PerformanceSampler.StopAll();
            _wasEnabled = ProfilerDriver.enabled;
            _wasEditor = ProfilerDriver.profileEditor;
            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _options = EditorSettings.enterPlayModeOptions;
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            _objects = new ObjectResolver("0123456789abcdef0123456789abcdef");
            _bridge = new DispatcherHarness(PrefsKey, Candidates());
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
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
            ProfilerSession.Release();
            PerformanceSampler.StopAll();
            ProfilerSession.Grace = TimeSpan.FromSeconds(30);
            ProfilerDriver.enabled = _wasEnabled;
            ProfilerDriver.profileEditor = _wasEditor;
            EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
            EditorSettings.enterPlayModeOptions = _options;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }

        [Test]
        public void Tools_only_read_and_may_wait()
        {
            var tools = Candidates().Select(c => c.Item2).ToDictionary(t => t.Name);

            Assert.That(tools.Keys, Is.EquivalentTo(new[] { "get_performance_summary", "get_profiler_hotspots" }));
            Assert.That(tools.Values.Select(t => t.Access), Is.All.EqualTo(AccessLevel.ReadOnly));
            Assert.That(tools.Values.Select(t => t.UsesUndo), Is.All.False);
            Assert.That(tools.Values.Select(t => t.AllowInBatch), Is.All.False, "They may wait.");
            Assert.That(tools.Values.Select(t => t.Modes), Is.All.EqualTo(ToolModes.Any), "Edit Mode is measured too.");
        }

        // ----- the editor in Edit Mode -----

        [UnityTest]
        public IEnumerator Slow_method_of_the_editor_is_found_outside_Play_Mode_and_the_profiler_is_given_back()
        {
            ProfilerDriver.enabled = false;
            ProfilerDriver.profileEditor = false;
            EditorApplication.CallbackFunction slow = () => SlowProbe.Burn(EditorMarker, 4);
            EditorApplication.update += slow;
            var context = Context();
            Run run;
            try
            {
                var pending = ProfilerTools.GetProfilerHotspots(context, 20, HotspotSort.SelfMs, 10);
                Assert.That((ProfilerDriver.enabled, ProfilerDriver.profileEditor), Is.EqualTo((true, true)), "The recording needs both.");
                run = Begin(pending, context);
                yield return Finish(run);
            }
            finally
            {
                EditorApplication.update -= slow;
            }

            Assert.That(run.Error, Is.Null);
            var list = (HotspotList)run.Result.Data;
            Assert.That(list.PlayMode, Is.False);
            Assert.That(list.Frames, Is.EqualTo(20));
            Assert.That(list.Hotspots.Count, Is.InRange(1, 10));
            var found = list.Hotspots.FirstOrDefault(h => h.Path.EndsWith("UabEditorSlowWork"));
            Assert.That(found, Is.Not.Null, string.Join("\n", list.Hotspots.Select(h => h.Path)));
            Assert.That(found.SelfMs, Is.GreaterThan(3).And.LessThan(30));
            Assert.That(found.Calls, Is.EqualTo(1).Within(0.1));
            Assert.That(found.GcBytes, Is.GreaterThanOrEqualTo(4096));
            Assert.That(list.Hotspots.Select(h => h.SelfMs), Is.Ordered.Descending);
            Assert.That(list.Note, Does.Contain("not of a build"));
            Assert.That((ProfilerDriver.enabled, ProfilerDriver.profileEditor), Is.EqualTo((false, false)), "As the user had it.");
            Assert.That(ProfilerSession.IsHeldBy(context.RequestId), Is.False);
        }

        [UnityTest]
        public IEnumerator Summary_outside_Play_Mode_is_marked_as_the_editor()
        {
            var context = Context();

            var run = Begin(ProfilerTools.GetPerformanceSummary(context, 10), context);
            yield return Finish(run);

            Assert.That(run.Error, Is.Null);
            var summary = (PerformanceSummary)run.Result.Data;
            Assert.That(summary.PlayMode, Is.False);
            Assert.That(summary.LastFrame, Is.Null);
            Assert.That(summary.Frames, Is.InRange(1, 10));
            Assert.That(summary.Fps, Is.GreaterThan(0));
            Assert.That(summary.Note, Does.Contain("Edit Mode").And.Contain("not of a build"));
            AssertUnavailableAreNull(summary);
            Assert.That(PerformanceSampler.Find(context.RequestId), Is.Null, "The recorders are free.");
        }

        // ----- the game -----

        [UnityTest]
        public IEnumerator Slow_method_of_the_game_is_found_and_the_profiler_is_given_back()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            ProfilerDriver.enabled = false;
            ProfilerDriver.profileEditor = false;
            var context = Context();

            var run = Begin(ProfilerTools.GetProfilerHotspots(context, 20, HotspotSort.SelfMs, 5), context);
            yield return Finish(run);

            Assert.That(run.Error, Is.Null);
            var list = (HotspotList)run.Result.Data;
            var paths = string.Join("\n", list.Hotspots.Select(h => h.Path));
            Assert.That(list.PlayMode, Is.True);
            Assert.That(list.Hotspots.Count, Is.LessThanOrEqualTo(5));
            Assert.That(list.Total, Is.GreaterThan(list.Hotspots.Count));
            Assert.That(list.Hotspots[0].Path, Does.EndWith(SlowProbe.MarkerName), paths);
            Assert.That(list.Hotspots[0].SelfMs, Is.InRange(2.5, 20));
            Assert.That(list.Hotspots[0].Calls, Is.EqualTo(1).Within(0.1));
            Assert.That(list.Hotspots[0].WorstSelfMs, Is.GreaterThanOrEqualTo(list.Hotspots[0].SelfMs));
            Assert.That(list.Hotspots[0].GcBytes, Is.GreaterThanOrEqualTo(4096));
            Assert.That((ProfilerDriver.enabled, ProfilerDriver.profileEditor), Is.EqualTo((false, false)));

            // The same frames cannot be read again, but a second recording can be sorted otherwise.
            var second = Context();
            var byTotal = Begin(ProfilerTools.GetProfilerHotspots(second, 10, HotspotSort.TotalMs, 3), second);
            yield return Finish(byTotal);
            var totals = ((HotspotList)byTotal.Result.Data).Hotspots;
            Assert.That(totals.Select(h => h.TotalMs), Is.Ordered.Descending);
            Assert.That(totals[0].TotalMs, Is.GreaterThanOrEqualTo(totals[0].SelfMs));
        }

        [UnityTest]
        public IEnumerator Summary_of_the_game_gives_the_frames_and_names_what_is_unknown()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var context = Context();

            var run = Begin(ProfilerTools.GetPerformanceSummary(context, 30), context);
            yield return Finish(run);

            Assert.That(run.Error, Is.Null);
            var summary = (PerformanceSummary)run.Result.Data;
            Assert.That(summary.PlayMode, Is.True);
            Assert.That(summary.Frames, Is.InRange(25, 30));
            Assert.That(summary.LastFrame, Is.GreaterThan(30));
            Assert.That(summary.CpuMs, Is.InRange(2.5, 200), "The slow object takes 3 ms.");
            Assert.That(summary.WorstCpuMs, Is.GreaterThanOrEqualTo(summary.CpuMs));
            Assert.That(summary.Fps, Is.GreaterThan(0));
            Assert.That(summary.GcAllocPerFrame, Is.Null.Or.GreaterThanOrEqualTo(4096), "The slow object allocates 4 KB per frame.");
            Assert.That(summary.TotalMemoryMb, Is.Null.Or.GreaterThan(0));
            Assert.That(summary.Note, Does.Contain("not of a build"));
            AssertUnavailableAreNull(summary);
            Assert.That(PerformanceSampler.Find(context.RequestId), Is.Null);
        }

        [UnityTest]
        public IEnumerator Game_that_stops_during_the_recording_gives_the_profiler_back()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            ProfilerDriver.enabled = false;
            ProfilerDriver.profileEditor = false;
            var context = Context();
            var run = Begin(ProfilerTools.GetProfilerHotspots(context, 300), context);
            yield return Updates(2);
            Assert.That(ProfilerDriver.enabled, Is.True);

            yield return new ExitPlayMode();
            Assert.That(run.Poll(), Is.True);

            Assert.That(((ToolException)run.Error).Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(run.Error.Message, Does.Contain("stopped"));
            Assert.That((ProfilerDriver.enabled, ProfilerDriver.profileEditor), Is.EqualTo((false, false)));
            Assert.That(ProfilerSession.IsHeldBy(context.RequestId), Is.False);
        }

        [UnityTest]
        public IEnumerator Paused_game_is_refused_and_nothing_is_changed()
        {
            Arrange();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            ProfilerDriver.enabled = false;
            EditorApplication.isPaused = true;
            yield return Updates(2);

            foreach (var call in new Func<ToolResult>[]
                     {
                         () => ProfilerTools.GetPerformanceSummary(Context()),
                         () => ProfilerTools.GetProfilerHotspots(Context())
                     })
            {
                var error = Assert.Throws<ToolException>(() => call());
                Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
                Assert.That(error.Message, Does.Contain("paused"));
            }

            Assert.That(ProfilerDriver.enabled, Is.False, "The refusal comes before the Profiler is touched.");
            EditorApplication.isPaused = false;
        }

        // ----- what the call does not leave behind (the real dispatcher, no frames) -----

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void Cancel_gives_the_profiler_back_as_the_user_had_it(bool wasEnabled, bool wasEditor)
        {
            ProfilerDriver.enabled = wasEnabled;
            ProfilerDriver.profileEditor = wasEditor;
            var id = Start("get_profiler_hotspots", new { frames = 300 });
            Assert.That(ProfilerDriver.enabled, Is.True);
            Assert.That(ProfilerSession.IsHeldBy(id), Is.True);

            _bridge.Dispatcher.Cancel(id);
            _bridge.Update(2);

            Assert.That(_bridge.Query(id).Result.Error.Code, Is.EqualTo(ErrorCodes.Cancelled));
            Assert.That((ProfilerDriver.enabled, ProfilerDriver.profileEditor), Is.EqualTo((wasEnabled, wasEditor)));
            Assert.That(ProfilerSession.IsHeldBy(id), Is.False);
        }

        [Test]
        public void Time_limit_gives_the_profiler_back()
        {
            ProfilerDriver.enabled = false;
            ProfilerDriver.profileEditor = false;
            var id = Start("get_profiler_hotspots", new { frames = 300, timeoutMs = 1000 });
            Assert.That(ProfilerDriver.enabled, Is.True);

            _bridge.Store.Now += TimeSpan.FromSeconds(2);
            _bridge.Update();

            var error = _bridge.Results.Single(r => r.RequestId == id).Error;
            Assert.That(error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain("did not finish"));
            Assert.That((ProfilerDriver.enabled, ProfilerDriver.profileEditor), Is.EqualTo((false, false)));
            Assert.That(ProfilerSession.IsHeldBy(id), Is.False);
        }

        [Test]
        public void Emergency_stop_gives_the_profiler_back_and_frees_the_recorders()
        {
            ProfilerDriver.enabled = false;
            var hotspots = Start("get_profiler_hotspots", new { frames = 300 });
            var summary = Start("get_performance_summary", new { frames = 3600 });
            Assert.That(PerformanceSampler.Find(summary), Is.Not.Null);

            _bridge.Dispatcher.CancelAll("the user", true);
            _bridge.Update(2);

            Assert.That(ProfilerDriver.enabled, Is.False);
            Assert.That(ProfilerSession.IsHeldBy(hotspots), Is.False);
            Assert.That(PerformanceSampler.Find(summary), Is.Null);
        }

        [Test]
        public void Reload_of_scripts_keeps_the_recording_and_the_measurement_starts_again()
        {
            ProfilerDriver.enabled = false;
            var hotspots = Start("get_profiler_hotspots", new { frames = 300 });
            var summary = Start("get_performance_summary", new { frames = 3600 });

            // What a reload does to the static state of the domain: the recorders are freed before it.
            PerformanceSampler.StopAll();
            _bridge.Reload();
            _bridge.Update(3);

            Assert.That(ProfilerSession.IsHeldBy(hotspots), Is.True, "SessionState survives.");
            Assert.That(PerformanceSampler.Find(summary), Is.Not.Null, "The completion has started the recorders again.");

            _bridge.Dispatcher.Cancel(hotspots);
            _bridge.Dispatcher.Cancel(summary);
            _bridge.Update(3);

            Assert.That(ProfilerDriver.enabled, Is.False, "The user had it off.");
            Assert.That(PerformanceSampler.Find(summary), Is.Null);
        }

        [Test]
        public void Second_recording_is_refused_while_the_first_one_goes_on()
        {
            var first = Start("get_profiler_hotspots", new { frames = 300 });

            _bridge.Enqueue("second", "get_profiler_hotspots", JObject.FromObject(new { frames = 5 }));
            _bridge.Update(2);

            var refused = _bridge.Query("second").Result.Error;
            Assert.That(refused.Code, Is.EqualTo(ErrorCodes.WrongEditorState));
            Assert.That(refused.Message, Does.Contain(first));
            Assert.That(ProfilerSession.IsHeldBy(first), Is.True, "The first one is not harmed.");
        }

        [Test]
        public void Recording_that_nobody_ends_is_undone_by_time()
        {
            ProfilerDriver.enabled = false;
            ProfilerDriver.profileEditor = false;
            ProfilerSession.Grace = TimeSpan.Zero;
            ProfilerSession.Begin("lost", TimeSpan.FromMilliseconds(1), true);
            Assert.That(ProfilerDriver.enabled, Is.True);
            Thread.Sleep(30);
            ProfilerSession.Reap();

            Assert.That((ProfilerDriver.enabled, ProfilerDriver.profileEditor), Is.EqualTo((false, false)));
            Assert.That(ProfilerSession.IsHeldBy("lost"), Is.False);
        }

        [Test]
        public void Lost_recording_does_not_make_the_next_one_give_back_the_wrong_state()
        {
            ProfilerDriver.enabled = false;
            ProfilerSession.Grace = TimeSpan.Zero;
            ProfilerSession.Begin("lost", TimeSpan.FromMilliseconds(1), false);
            Thread.Sleep(30);

            // The Profiler is on now only because the lost call switched it on: the user had it off.
            ProfilerSession.Begin("next", TimeSpan.FromSeconds(10), false);
            Assert.That(ProfilerDriver.enabled, Is.True);
            ProfilerSession.End("next", "test");

            Assert.That(ProfilerDriver.enabled, Is.False);
        }

        [Test]
        public void Counter_that_is_not_given_is_null_and_not_zero()
        {
            // A driver that cannot measure the GPU reports 0 for every frame.
            Assert.That(PerformanceSampler.Summarize(new double[] { 0, 0, 0 }, true), Is.Null);
            Assert.That(PerformanceSampler.Summarize(new double[0], false), Is.Null);

            var some = PerformanceSampler.Summarize(new double[] { 0, 4, 8 }, true).Value;
            Assert.That((some.Average, some.Worst, some.Last, some.Samples), Is.EqualTo((6.0, 8.0, 8.0, 2)));

            // No draw calls in a frame is a measurement.
            var none = PerformanceSampler.Summarize(new double[] { 0, 0 }, false).Value;
            Assert.That((none.Average, none.Samples), Is.EqualTo((0.0, 2)));
        }

        [TestCase(0, 20, 1000)]
        [TestCase(301, 20, 1000)]
        [TestCase(10, 0, 1000)]
        [TestCase(10, 501, 1000)]
        [TestCase(10, 20, 999)]
        [TestCase(10, 20, 600001)]
        public void Wrong_arguments_of_the_recording_are_refused_before_the_profiler_is_touched(int frames, int limit, int timeoutMs)
        {
            ProfilerDriver.enabled = false;

            var error = Assert.Throws<ToolException>(() => ProfilerTools.GetProfilerHotspots(Context(), frames, HotspotSort.SelfMs, limit, timeoutMs));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(ProfilerDriver.enabled, Is.False);
        }

        [TestCase(0, 1000)]
        [TestCase(3601, 1000)]
        [TestCase(10, 999)]
        public void Wrong_arguments_of_the_measurement_are_refused(int frames, int timeoutMs)
        {
            var error = Assert.Throws<ToolException>(() => ProfilerTools.GetPerformanceSummary(Context(), frames, timeoutMs));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
        }

        // ----- helpers -----

        private static System.Collections.Generic.List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(ProfilerTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private string Start(string tool, object args)
        {
            var id = "p" + ++_requests;
            _bridge.Enqueue(id, tool, JObject.FromObject(args));
            _bridge.Update(2);
            Assert.That(_bridge.Results.Where(r => r.RequestId == id).Select(r => r.Error?.Message), Is.Empty);
            return id;
        }

        // The recorded values are zero where a counter is not given: they must be null, not 0.
        private static void AssertUnavailableAreNull(PerformanceSummary summary)
        {
            var named = summary.Unavailable ?? new System.Collections.Generic.List<string>();
            var values = new System.Collections.Generic.Dictionary<string, double?>
            {
                ["cpuMs"] = summary.CpuMs, ["gpuMs"] = summary.GpuMs, ["drawCalls"] = summary.DrawCalls,
                ["triangles"] = summary.Triangles, ["gcAllocPerFrame"] = summary.GcAllocPerFrame, ["totalMemoryMb"] = summary.TotalMemoryMb
            };
            foreach (var pair in values)
            {
                Assert.That(named.Contains(pair.Key), Is.EqualTo(pair.Value == null), pair.Key);
            }

            Assert.That(summary.GpuMs, Is.Null.Or.GreaterThan(0), "Zero GPU time is no time: the driver does not measure it.");
        }

        private void Arrange()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            new GameObject("Slow").AddComponent<SlowProbe>();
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

        private sealed class Run
        {
            public IResumableCompletion Completion;
            public JObject State;
            public ToolContext Context;
            public ToolResult Result;
            public Exception Error;

            public bool Poll()
            {
                try
                {
                    return Completion.TryComplete(Context, State, out Result);
                }
                catch (Exception e)
                {
                    Error = e;
                    return true;
                }
            }
        }

        private static Run Begin(ToolResult pending, ToolContext context)
        {
            return new Run
            {
                Completion = (IResumableCompletion)Activator.CreateInstance(pending.Completion.Type),
                State = (JObject)ToolJson.ToToken(pending.Completion.State),
                Context = context
            };
        }

        // Does what the bridge does: asks the completion once per update of the editor until it has an answer.
        private static IEnumerator Finish(Run run, int maxUpdates = 3000)
        {
            for (var i = 0; i < maxUpdates; i++)
            {
                if (run.Poll())
                {
                    yield break;
                }

                yield return null;
            }

            run.Error = new TimeoutException($"{run.Completion.GetType().Name} did not end in {maxUpdates} updates.");
        }
    }
}
