#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;

namespace UnityAiBridge.Tools.TestRunner
{
    /// <summary>One test of the project.</summary>
    internal sealed class TestCase
    {
        public string Name { get; set; } = "";

        /// <summary>Without the extension.</summary>
        public string Assembly { get; set; } = "";

        public string[] Categories { get; set; } = Array.Empty<string>();

        public RunState State { get; set; }

        public string? SkipReason { get; set; }

        /// <summary>The class, the namespaces and the method with parameters that the test belongs to.</summary>
        public IReadOnlyList<string> Suites { get; set; } = Array.Empty<string>();

        /// <summary>The name has got a number, because another test is called the same.</summary>
        public bool IsNumbered { get; set; }

        public bool Fits(TestSelection selection)
        {
            return (selection.Names.Length == 0 || selection.Names.Any(HasName))
                   && (selection.Categories.Length == 0 || selection.Categories.Any(HasCategory))
                   && (selection.Assemblies.Length == 0 || selection.Assemblies.Any(IsIn));
        }

        public bool HasName(string name)
        {
            return Name == name || Suites.Contains(name);
        }

        public bool HasCategory(string category)
        {
            return Categories.Contains(category);
        }

        public bool IsIn(string assembly)
        {
            return string.Equals(Assembly, assembly, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>The tests that the test runner finds in the compiled code. Main thread only.</summary>
    internal static class TestList
    {
        private const int MaxNames = 5;

        /// <summary>The runner may fail without a word, and a command that never ends would stop all the others.</summary>
        internal static TimeSpan Limit { get; set; } = TimeSpan.FromSeconds(60);

        public static Task<List<TestCase>> LoadAsync(ITestRunner runner, TestRunPlatform platform, CancellationToken cancellationToken)
        {
            var done = new TaskCompletionSource<List<TestCase>>();
            var limit = DateTime.UtcNow + Limit;

            void Watch()
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    done.TrySetCanceled(cancellationToken);
                }
                else if (DateTime.UtcNow > limit)
                {
                    done.TrySetException(new ToolException(
                        ToolErrorCodes.ToolFailed, $"The test runner has not given the {platform} tests in {Limit.TotalSeconds:0} s.", "The reason may be in the Unity console: get_console_logs."));
                }

                if (done.Task.IsCompleted)
                {
                    EditorApplication.update -= Watch;
                }
            }

            EditorApplication.update += Watch;
            runner.Retrieve(platform, root =>
            {
                try
                {
                    done.TrySetResult(Flatten(root));
                }
                catch (Exception e)
                {
                    done.TrySetException(e);
                }
            });
            return done.Task;
        }

        public static List<TestCase> Flatten(ITestAdaptor root)
        {
            var cases = new List<TestCase>();
            Collect(root, "", Array.Empty<string>(), cases);
            return cases;
        }

        /// <summary>Makes sure that everything that the agent has named exists, and that a test is left.</summary>
        /// <returns>The selection with the names as the test runner knows them.</returns>
        /// <exception cref="ToolException">A run with this selection would leave out something without a word.</exception>
        public static TestSelection Check(IReadOnlyCollection<TestCase> all, TestSelection selection, TestRunPlatform platform)
        {
            if (all.Count == 0)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The project has no {platform} tests, so nothing was run.",
                    platform == TestRunPlatform.EditMode
                        ? "EditMode tests are in an assembly definition that references nunit.framework.dll and is only for the Editor platform. See the PlayMode tests with list_tests."
                        : "PlayMode tests are in an assembly definition that references nunit.framework.dll and is not only for the Editor platform. See the EditMode tests with list_tests.");
            }

            var names = selection.Names.Where(n => !all.Any(t => t.HasName(n))).ToList();
            if (names.Count > 0)
            {
                var like = all.Where(t => names.Any(n => t.Name.IndexOf(LastPart(n), StringComparison.OrdinalIgnoreCase) >= 0)).Select(t => t.Name).Take(MaxNames).ToList();
                throw Unknown("names", names, platform, like.Count > 0
                    ? $"Tests with a similar name: {string.Join(", ", like)}."
                    : "Give the full name of a test, a class or a namespace, as list_tests shows it.");
            }

            var categories = selection.Categories.Where(c => !all.Any(t => t.HasCategory(c))).ToList();
            if (categories.Count > 0)
            {
                throw Unknown("categories", categories, platform, $"Categories of these tests: {Distinct(all.SelectMany(t => t.Categories))}.");
            }

            var assemblies = selection.Assemblies.Where(a => !all.Any(t => t.IsIn(a))).ToList();
            if (assemblies.Count > 0)
            {
                throw Unknown("assemblies", assemblies, platform, $"Assemblies with these tests: {Distinct(all.Select(t => t.Assembly))}.");
            }

            if (!all.Any(t => t.Fits(selection)))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"No {platform} test fits all the filters together, so nothing was run.",
                    "A test has to fit 'names', 'categories' and 'assemblies' at once. Leave one of them out, or look at the tests with list_tests.");
            }

            return new TestSelection
            {
                Names = selection.Names.Select(n => all.Any(t => t.IsNumbered && t.Name == n) ? WithoutNumber(n) : n).Distinct().ToArray(),
                Categories = selection.Categories,
                Assemblies = selection.Assemblies
            };
        }

        // The runner adds it to the names that it shows, and does not know it when it looks for a test.
        internal static string WithoutNumber(string name)
        {
            return Regex.Replace(name, @" GeneratedTestCase\d+(?=\)?$)", "");
        }

        private static void Collect(ITestAdaptor node, string assembly, IReadOnlyList<string> suites, List<TestCase> cases)
        {
            if (!node.IsSuite)
            {
                cases.Add(new TestCase
                {
                    Name = node.FullName, Assembly = assembly, Categories = node.Categories ?? Array.Empty<string>(), State = node.RunState,
                    SkipReason = node.SkipReason, Suites = suites, IsNumbered = node.ChildIndex >= 0
                });
                return;
            }

            if (node.IsTestAssembly)
            {
                assembly = node.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? node.Name.Substring(0, node.Name.Length - 4) : node.Name;
            }
            else if (node.Parent != null)
            {
                suites = suites.Append(node.FullName).ToList();
            }

            foreach (var child in node.Children ?? Array.Empty<ITestAdaptor>())
            {
                Collect(child, assembly, suites, cases);
            }
        }

        private static ToolException Unknown(string argument, IEnumerable<string> values, TestRunPlatform platform, string hint)
        {
            return new ToolException(
                ToolErrorCodes.InvalidArguments,
                $"No {platform} test fits these '{argument}': {string.Join(", ", values.Select(v => $"'{v}'"))}. Nothing was run.",
                hint + " A test is in one of the two platforms only.");
        }

        private static string Distinct(IEnumerable<string> values)
        {
            const int max = 30;
            var all = values.Distinct().OrderBy(v => v, StringComparer.Ordinal).ToList();
            return string.Join(", ", all.Take(max)) + (all.Count > max ? ", ..." : "");
        }

        private static string LastPart(string name)
        {
            var open = name.IndexOf('(');
            var plain = open > 0 ? name.Substring(0, open) : name;
            return plain.Substring(plain.LastIndexOf('.') + 1);
        }
    }
}
