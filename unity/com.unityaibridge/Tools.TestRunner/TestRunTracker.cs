#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;

namespace UnityAiBridge.Tools.TestRunner
{
    /// <summary>How one test has ended.</summary>
    internal sealed class TestOutcome
    {
        /// <summary>Tells tests of the same name in two assemblies apart.</summary>
        public string Key { get; set; } = "";

        public string Name { get; set; } = "";

        public TestStatus Status { get; set; }

        /// <summary>Null for a test that has passed.</summary>
        public string? Message { get; set; }

        public string? StackTrace { get; set; }
    }

    /// <summary>A run that run_tests has started.</summary>
    internal sealed class TestRunRecord
    {
        /// <summary>The id that the test runner has given.</summary>
        public string Id { get; set; } = "";

        public string RequestId { get; set; } = "";

        public TestRunPlatform Platform { get; set; }

        /// <summary>UTC.</summary>
        public DateTime Started { get; set; }

        /// <summary>UTC. When the runner has reported the end of the tests; null when it has not.</summary>
        public DateTime? Finished { get; set; }

        /// <summary>The number of tests in the run; 0 until it is known.</summary>
        public int Total { get; set; }

        /// <summary>The test that runs now; null between two tests.</summary>
        public string? Current { get; set; }

        /// <summary>The runner has broken off the run.</summary>
        public string? Error { get; set; }

        /// <summary>Play Mode has ended before the tests.</summary>
        public bool LeftPlayMode { get; set; }

        public bool Cancelled { get; set; }

        /// <summary>The runner has cleaned up: the scenes of the user are open again, and the next run may start.</summary>
        public bool Closed { get; set; }

        /// <summary>The scenes that were open before the run.</summary>
        public List<SceneSetup> Scenes { get; set; } = new List<SceneSetup>();

        /// <summary>Application.runInBackground before the run.</summary>
        public bool RunInBackground { get; set; }

        public List<TestOutcome> Outcomes { get; set; } = new List<TestOutcome>();

        public int Count(TestStatus status)
        {
            return Outcomes.Count(o => o.Status == status);
        }

        /// <summary>For the texts of a run that goes on or was broken off.</summary>
        public string Describe()
        {
            const int maxNames = 10;
            var failed = Outcomes.Where(o => o.Status == TestStatus.Failed).Select(o => o.Name).ToList();
            return (Total == 0 ? "No test had started" : $"{Outcomes.Count} of {Total} tests had ended")
                   + (failed.Count == 0 ? "."
                       : $", {failed.Count} of them failed: {string.Join(", ", failed.Take(maxNames))}{(failed.Count > maxNames ? ", ..." : "")}.")
                   + (Current != null ? $" The test that was running: {Current}." : "");
        }
    }

    /// <summary>
    /// Follows the runs of run_tests and keeps their results in SessionState: a run in Play Mode reloads the domain, and the test runner
    /// forgets those who listen to it. Runs of others are not recorded. Main thread only.
    /// </summary>
    internal sealed class TestRunTracker : IErrorCallbacks
    {
        internal const string DefaultKey = "UnityAiBridge.testRun";
        internal const int MaxStackLines = 20;
        private const int MaxMessage = 2000;

        // The scene that the runner creates for the tests of the game.
        private static readonly Regex OwnScene = new Regex(@"^Assets/InitTestScene[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\.unity$", RegexOptions.IgnoreCase);

        private readonly string _key;
        private readonly ITestRunner _runner;

        // By the key of the test: a reload in the middle of a test may report it once more.
        private readonly Dictionary<string, TestOutcome> _byKey = new Dictionary<string, TestOutcome>(StringComparer.Ordinal);
        private TestRunRecord? _record;
        private bool _loaded;

        // EditorApplication.timeSinceStartup when the game of the run was first seen as ended; null while it goes on.
        private double? _leftAt;

        // The run of somebody else that waits for a game without a game, and since when.
        private (string Id, double Since)? _stuck;

        /// <param name="sessionKey">The SessionState key of the last run; the keys of the records begin with it.</param>
        /// <param name="runner">The runner whose callbacks come here.</param>
        public TestRunTracker(string sessionKey, ITestRunner runner)
        {
            _key = sessionKey;
            _runner = runner;
        }

        /// <summary>The one that the tools use. Replaced by tests.</summary>
        public static TestRunTracker Instance { get; internal set; } = new TestRunTracker(DefaultKey, new EditorTestRunner());

        public ITestRunner Runner => _runner;

        /// <summary>Seconds that the runner has to notice that its game has ended.</summary>
        internal double Patience { get; set; } = 5;

        /// <summary>The run of run_tests that goes on or cleans up; null when there is none.</summary>
        public TestRunRecord? Open => Last is { Closed: false } record ? record : null;

        /// <summary>
        /// A run goes on, also one that the user has started. The runner itself is asked, so a run that has broken off without a word
        /// does not stand in the way of the next one.
        /// </summary>
        public bool IsBusy
        {
            get
            {
                Tick();
                return Open != null || _runner.IsActive == true;
            }
        }

        private TestRunRecord? Last
        {
            get
            {
                if (!_loaded)
                {
                    _loaded = true;
                    Remember(Load(SessionState.GetString(_key, "")));
                }

                return _record;
            }
        }

        [InitializeOnLoadMethod]
        private static void Subscribe()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
            {
                return;
            }

            var tracker = Instance;
            // A change of packages reloads the scripts, which would break off the run.
            ProjectActivity.Register(() => Instance.IsBusy
                ? (Instance.Open is { } open ? $"tests are running, started by request {open.RequestId}" : "tests are running in the editor")
                : null);
            TestRunnerApi.RegisterTestCallback(tracker);
            EditorApplication.update += tracker.Tick;
            EditorApplication.playModeStateChanged += tracker.OnPlayModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload += tracker.Save;
        }

        /// <summary>Starts a run. Call it when <see cref="IsBusy"/> is false and everything else is checked.</summary>
        public TestRunRecord Start(TestRunPlatform platform, TestSelection selection, string requestId)
        {
            var record = new TestRunRecord
            {
                RequestId = requestId, Platform = platform, Started = DateTime.UtcNow, Scenes = EditorSceneManager.GetSceneManagerSetup().ToList(),
                RunInBackground = Application.runInBackground
            };

            // At its end the runner reverts everything from the present Undo group on. The last change of the user, such as of a material
            // in the Inspector, may be in that group. run_tests has no group of the dispatcher, which is why this one is opened here.
            Undo.IncrementCurrentGroup();
            record.Id = _runner.Execute(platform, selection);
            _loaded = true;
            Remember(record);
            SessionState.SetString(_key, record.Id);
            Save();
            ToolLog.Trace($"Test run {record.Id} starts, {platform}, request {requestId}: names [{List(selection.Names)}], "
                          + $"categories [{List(selection.Categories)}], assemblies [{List(selection.Assemblies)}].");
            return record;
        }

        /// <returns>The record of a run; null when there is none.</returns>
        public TestRunRecord? Find(string id)
        {
            return Last?.Id == id ? Last : Load(id);
        }

        /// <summary>The results have been given to the agent.</summary>
        public void Forget(string id)
        {
            SessionState.EraseString(KeyOf(id));
            if (Last?.Id == id)
            {
                Remember(null);
                SessionState.EraseString(_key);
            }
        }

        /// <summary>Asks the runner to stop.</summary>
        /// <returns>What the run has done until now; null when it is over already.</returns>
        public string? Cancel(string id)
        {
            Tick();
            var record = Open;
            if (record == null || record.Id != id)
            {
                return null;
            }

            record.Cancelled = true;
            Save();
            var accepted = _runner.Cancel(id);
            ToolLog.Trace($"Test run {id} is {(accepted ? "cancelled" : "not cancelled: the runner refuses")}, request {record.RequestId}. {record.Describe()}");
            return record.Describe() + (accepted
                ? " The editor needs some seconds to leave Play Mode and to open the scenes again."
                : " The test runner has refused to stop, so the tests may go on.");
        }

        /// <summary>Call in every update: notices the end of a run.</summary>
        public void Tick()
        {
            var record = Open;
            StopStuckRunner(record);
            StopStuckForeignRun(record);
            // Without the word of the runner its callbacks have to do.
            if (record == null || (_runner.IsActive ?? (record.Finished == null && record.Error == null && !record.Cancelled)))
            {
                return;
            }

            // While the game ends, only the first of them is true.
            if (EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode)
            {
                // The runner has given up, such as after a reload in the middle of a test, and the scenes cannot be opened in its game.
                EditorApplication.isPlaying = false;
                return;
            }

            record.Closed = true;
            if (Application.runInBackground != record.RunInBackground)
            {
                // A setting of the project that the runner changes for the run, and forgets when the run breaks off in a reload.
                Application.runInBackground = record.RunInBackground;
            }

            RestoreScenes(record);
            ToolLog.Trace($"Test run {record.Id} is over after {(DateTime.UtcNow - record.Started).TotalSeconds:0.0} s, request {record.RequestId}: "
                          + $"{record.Count(TestStatus.Passed)} passed, {record.Count(TestStatus.Failed)} failed, {record.Count(TestStatus.Skipped)} skipped of {record.Total}"
                          + (record.Finished != null ? "." : $", broken off{(record.Cancelled ? " by a cancellation" : "")}. Error: {ToolLog.Short(record.Error)}."));
            if (record.Cancelled)
            {
                // Nobody will ask.
                Forget(record.Id);
                return;
            }

            Save();
        }

        // A game that is stopped before the first test leaves the runner waiting for it for ever, and the project would stay busy.
        private void StopStuckRunner(TestRunRecord? record)
        {
            if (record is not { LeftPlayMode: true, Finished: null, Error: null, Cancelled: false } || _runner.IsActive != true
                || EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode)
            {
                _leftAt = null;
                return;
            }

            _leftAt ??= EditorApplication.timeSinceStartup;
            if (EditorApplication.timeSinceStartup - _leftAt < Patience)
            {
                return;
            }

            record.Error = "Play Mode was stopped before the first test.";
            Save();
            var accepted = _runner.Cancel(record.Id);
            ToolLog.Trace($"Test run {record.Id} waits for a game that has ended and is {(accepted ? "stopped" : "not stopped: the runner refuses")}, request {record.RequestId}.");
        }

        // The same for a run that the user has started. The runner itself is asked what it waits for: a run that still lives, such as one of EditMode
        // whose test plays and stops a game, is never in such a step without a game.
        private void StopStuckForeignRun(TestRunRecord? record)
        {
            var id = record == null && _runner.IsActive == true && !EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode && !ScriptTools.IsBusy()
                ? _runner.WaitsForGame
                : null;
            if (id == null)
            {
                _stuck = null;
                return;
            }

            if (_stuck?.Id != id)
            {
                _stuck = (id, EditorApplication.timeSinceStartup);
            }

            if (EditorApplication.timeSinceStartup - _stuck!.Value.Since < Patience)
            {
                return;
            }

            _stuck = null;
            var accepted = _runner.Cancel(id);
            ToolLog.Trace($"Test run {id}, not started by run_tests, waits for a game that has ended and is {(accepted ? "stopped" : "not stopped: the runner refuses")}.");
        }

        /// <summary>Writes the results into SessionState.</summary>
        public void Save()
        {
            if (_record != null)
            {
                SessionState.SetString(KeyOf(_record.Id), JObject.FromObject(_record, Serializer()).ToString(Formatting.None));
            }
        }

        // ----- what the runner tells, about any run -----

        public void RunStarted(ITestAdaptor testsToRun)
        {
            if (Open is { } record)
            {
                record.Total = TestList.Flatten(testsToRun).Count;
                Save();
            }
        }

        public void TestStarted(ITestAdaptor test)
        {
            if (Open is { } record && !test.IsSuite)
            {
                record.Current = test.FullName;
            }
        }

        // Written before the next reload: thousands of tests would write all of it thousands of times.
        public void TestFinished(ITestResultAdaptor result)
        {
            if (!(Open is { } record))
            {
                return;
            }

            if (result.Test.IsSuite)
            {
                // The tests of a class whose OneTimeTearDown fails have passed, and only the class tells the failure.
                if (result.TestStatus != TestStatus.Failed || !result.ResultState.EndsWith("(TearDown)", StringComparison.Ordinal))
                {
                    return;
                }
            }
            else
            {
                record.Current = null;
            }

            if (!_byKey.TryGetValue(result.Test.UniqueName, out var outcome))
            {
                outcome = new TestOutcome { Key = result.Test.UniqueName, Name = result.Test.FullName + (result.Test.IsSuite ? " (OneTimeTearDown)" : "") };
                _byKey.Add(outcome.Key, outcome);
                record.Outcomes.Add(outcome);
            }

            var passed = result.TestStatus == TestStatus.Passed;
            outcome.Status = result.TestStatus;
            outcome.Message = passed ? null : Shorten(result.Message) ?? (result.Test.RunState == RunState.Explicit ? "Explicit: runs only when it is named." : null);
            outcome.StackTrace = passed ? null : FirstLines(result.StackTrace);
        }

        public void RunFinished(ITestResultAdaptor result)
        {
            if (Open is { } record)
            {
                record.Finished = DateTime.UtcNow;
                record.Current = null;
                Save();
            }
        }

        public void OnError(string message)
        {
            if (Open is { } record)
            {
                record.Error ??= Shorten(message);
                Save();
            }
        }

        internal void OnPlayModeChanged(PlayModeStateChange change)
        {
            // After the last test, an error or a cancellation the runner itself stops the game, and Tick when there is no runner any more.
            if (change == PlayModeStateChange.ExitingPlayMode && _runner.IsActive != false && Open is { Platform: TestRunPlatform.PlayMode, Finished: null, Error: null, Cancelled: false } record)
            {
                record.LeftPlayMode = true;
                Save();
            }
        }

        // ----- helpers -----

        // The runner opens the scenes again by itself. A run that is cancelled in its first moments, before it has noted them, leaves an
        // empty scene instead, and one that breaks off in a reload leaves its own scene, which is a file in Assets.
        private static void RestoreScenes(TestRunRecord record)
        {
            var wanted = record.Scenes.Where(s => !string.IsNullOrEmpty(s.path) && AssetDatabase.AssetPathExists(s.path)).ToArray();
            var own = SceneAccess.Loaded().Select(s => s.path).Where(p => OwnScene.IsMatch(p)).ToList();
            var canRestore = wanted.Any(s => s.isLoaded) && wanted.Any(s => s.isActive);
            if (canRestore ? Places(wanted).SequenceEqual(Places(EditorSceneManager.GetSceneManagerSetup())) : own.Count == 0)
            {
                return;
            }

            if (SceneAccess.Loaded().Any(s => s.isDirty))
            {
                ToolLog.Trace($"The scenes from before test run {record.Id} are not opened again: an open scene has unsaved changes.");
                return;
            }

            try
            {
                if (canRestore)
                {
                    EditorSceneManager.RestoreSceneManagerSetup(wanted);
                }
                else
                {
                    EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
                }

                own.ForEach(p => AssetDatabase.DeleteAsset(p));
                ToolLog.Trace($"The scenes from before test run {record.Id} are opened again: {List(wanted.Select(s => s.path))}. Deleted: {List(own)}.");
            }
            catch (Exception e)
            {
                ToolLog.Trace($"The scenes from before test run {record.Id} could not be opened again: {e.GetType().Name}: {e.Message}");
            }
        }

        private static IEnumerable<(string, bool, bool)> Places(IEnumerable<SceneSetup> scenes)
        {
            return scenes.Select(s => (s.path, s.isLoaded, s.isActive));
        }

        private void Remember(TestRunRecord? record)
        {
            _record = record;
            _byKey.Clear();
            foreach (var outcome in record?.Outcomes ?? new List<TestOutcome>())
            {
                _byKey[outcome.Key] = outcome;
            }
        }

        private TestRunRecord? Load(string id)
        {
            var text = id.Length == 0 ? "" : SessionState.GetString(KeyOf(id), "");
            try
            {
                return text.Length == 0 ? null : JObject.Parse(text).ToObject<TestRunRecord>(Serializer());
            }
            catch (JsonException e)
            {
                // Written by another version of the package.
                ToolLog.Trace($"The record of test run {id} cannot be read: {e.Message}");
                return null;
            }
        }

        private string KeyOf(string id)
        {
            return _key + "." + id;
        }

        private static string List(IEnumerable<string> values)
        {
            return ToolLog.Short(string.Join(", ", values));
        }

        private static string? Shorten(string? text)
        {
            var trimmed = text?.Replace("\r\n", "\n").Trim();
            return string.IsNullOrEmpty(trimmed) ? null : trimmed!.Length > MaxMessage ? trimmed.Substring(0, MaxMessage) + "..." : trimmed;
        }

        private static string? FirstLines(string? stackTrace)
        {
            var lines = (stackTrace ?? "").Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).ToList();
            return lines.Count == 0 ? null
                : string.Join("\n", lines.Take(MaxStackLines)) + (lines.Count > MaxStackLines ? $"\n... {lines.Count - MaxStackLines} more lines" : "");
        }

        // Not the default one: a project may change JsonConvert.DefaultSettings.
        private static JsonSerializer Serializer()
        {
            return JsonSerializer.Create(new JsonSerializerSettings
            {
                DateTimeZoneHandling = DateTimeZoneHandling.Utc, NullValueHandling = NullValueHandling.Ignore, Converters = { new StringEnumConverter() }
            });
        }
    }
}
