#nullable enable

using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;

namespace UnityAiBridge.Tools.TestRunner
{
    /// <summary>The two kinds of tests in Unity.</summary>
    public enum TestRunPlatform
    {
        /// <summary>Tests of assemblies that are only for the editor.</summary>
        EditMode,

        /// <summary>Tests of the other assemblies: they run in a game.</summary>
        PlayMode
    }

    /// <summary>Which tests to run. An empty list of one kind means all; a test has to fit all kinds that are given.</summary>
    internal sealed class TestSelection
    {
        /// <summary>Full names of tests, classes or namespaces.</summary>
        public string[] Names { get; set; } = Array.Empty<string>();

        public string[] Categories { get; set; } = Array.Empty<string>();

        /// <summary>Without the extension.</summary>
        public string[] Assemblies { get; set; } = Array.Empty<string>();
    }

    /// <summary>The test runner of Unity. Replaced by tests, which run in it and cannot start another run. Main thread only.</summary>
    internal interface ITestRunner
    {
        /// <summary>A run goes on, whoever has started it, or cleans up after its tests. Null when this cannot be told.</summary>
        bool? IsActive { get; }

        /// <summary>
        /// The id of a run, whoever has started it, whose present step waits for a game: for its start or for its tests. While there is no game
        /// and none is starting, such a step waits for ever. Null when there is no such run, or when this cannot be told.
        /// </summary>
        string? WaitsForGame { get; }

        /// <summary>Starts a run; its first step is in the next update.</summary>
        /// <returns>The id of the run.</returns>
        string Execute(TestRunPlatform platform, TestSelection selection);

        /// <summary>The run ends in the updates after this one: it leaves Play Mode and opens the scenes of the user again.</summary>
        /// <returns>False when there is no such run, or when it is being cancelled already.</returns>
        bool Cancel(string id);

        /// <param name="found">Gets the root of the tree of all tests, in one of the next updates.</param>
        void Retrieve(TestRunPlatform platform, Action<ITestAdaptor> found);
    }

    internal sealed class EditorTestRunner : ITestRunner
    {
        // Internal in the test framework. The callbacks alone do not tell the end of a run: one that is cancelled, or breaks off in a
        // reload, gives none, and after the last test a run still has to bring the scenes back.
        private static readonly Func<bool>? IsRunActive = typeof(TestRunnerApi)
            .GetMethod("IsRunActive", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null)
            ?.CreateDelegate(typeof(Func<bool>)) as Func<bool>;

        // Also internal. These steps check nothing but the game: a run that is in one of them without a game does not end by itself.
        private static readonly string[] GameSteps = { "EnterPlayModeTask", "PlayModeRunTask" };

        private static readonly Type? Jobs = typeof(TestRunnerApi).Assembly.GetType("UnityEditor.TestTools.TestRunner.TestRun.TestJobDataHolder");

        public bool? IsActive => IsRunActive?.Invoke();

        public string? WaitsForGame
        {
            get
            {
                try
                {
                    var holder = Jobs?.GetProperty("instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.FlattenHierarchy)?.GetValue(null);
                    var runners = holder?.GetType().GetMethod("GetAllRunners")?.Invoke(holder, null) as Array;
                    return runners?.Cast<object>().Select(r => r.GetType().GetMethod("GetData")?.Invoke(r, null)).Where(IsInGameStep).Select(j => Read(j, "guid") as string).FirstOrDefault();
                }
                catch (Exception e) when (e is TargetInvocationException || e is InvalidOperationException || e is ArgumentException || e is AmbiguousMatchException)
                {
                    // Another version of the test framework. The run counts as busy, as before.
                    return null;
                }
            }
        }

        private static bool IsInGameStep(object? job)
        {
            // The top of the stack says where the run is. In another mode, such as a cancellation, it goes on by itself.
            var place = (Read(job, "taskInfoStack") as IEnumerable)?.Cast<object>().FirstOrDefault();
            return place != null && Read(place, "taskMode")?.ToString() == "Normal" && Read(job, "Tasks") is Array steps && Read(place, "index") is int index
                   && index >= 0 && index < steps.Length && GameSteps.Contains(steps.GetValue(index)?.GetType().Name);
        }

        private static object? Read(object? owner, string field)
        {
            return owner?.GetType().GetField(field)?.GetValue(owner);
        }

        public string Execute(TestRunPlatform platform, TestSelection selection)
        {
            return WithApi(api => api.Execute(new ExecutionSettings(CreateFilter(platform, selection))));
        }

        public bool Cancel(string id)
        {
            return TestRunnerApi.CancelTestRun(id);
        }

        public void Retrieve(TestRunPlatform platform, Action<ITestAdaptor> found)
        {
            WithApi(api =>
            {
                api.RetrieveTestList(ModeOf(platform), found);
                return true;
            });
        }

        // For the runner of Unity a filter by category or assembly alone asks for the [Explicit] tests in it by name, also for one that never ends.
        // With a name that is left out no test is asked for by name, and all the others still fit.
        internal const string NoName = "!UnityAiBridge.NoSuchTest";

        internal static Filter CreateFilter(TestRunPlatform platform, TestSelection selection)
        {
            return new Filter
            {
                testMode = ModeOf(platform),
                testNames = NullIfEmpty(selection.Names) ?? (selection.Categories.Length + selection.Assemblies.Length > 0 ? new[] { NoName } : null),
                // Unity reads them as regular expressions that may match a part: "Slow" would take "VerySlow" too.
                categoryNames = NullIfEmpty(selection.Categories.Select(c => "^" + Regex.Escape(c) + "$").ToArray()),
                assemblyNames = NullIfEmpty(selection.Assemblies)
            };
        }

        private static TestMode ModeOf(TestRunPlatform platform)
        {
            return platform == TestRunPlatform.PlayMode ? TestMode.PlayMode : TestMode.EditMode;
        }

        private static string[]? NullIfEmpty(string[] values)
        {
            return values.Length == 0 ? null : values;
        }

        // The object is only a door to the runner: a run and a search go on without it.
        private static T WithApi<T>(Func<TestRunnerApi, T> use)
        {
            var api = ScriptableObject.CreateInstance<TestRunnerApi>();
            try
            {
                return use(api);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(api);
            }
        }
    }
}
