using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.BuiltinTools;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Security;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>The part of the editor in execute_csharp, with code that is really compiled against this editor and really run.</summary>
    [Category("Slow")]
    public class CodeToolsTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.code";
        private const string Run = "run_compiled_code";
        private const string References = "get_compile_references";
        private const string Folder = "Assets/AiBridgeCodeTests";

        private DispatcherHarness _bridge;
        private bool _optionsEnabled;
        private EnterPlayModeOptions _options;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _options = EditorSettings.enterPlayModeOptions;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeCodeTests");
            Undo.ClearAll();
            var owners = new[] { typeof(CodeTools), typeof(BatchTools), typeof(HistoryTools) };
            _bridge = new DispatcherHarness(
                PrefsKey, BatchTests.AllTools().Where(t => owners.Contains(t.Item1.DeclaringType)), BatchTests.ProjectRoot(), recordChanges: true);
            _bridge.Policy.SetLevel(AccessLevel.CodeExecution, true);
            _number = 0;
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (EditorApplication.isPlaying)
            {
                yield return new ExitPlayMode();
            }

            EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
            EditorSettings.enterPlayModeOptions = _options;
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        // ----- access -----

        [Test]
        public void Level_is_off_until_the_user_turns_it_on_and_is_needed_for_both_parts()
        {
            EditorPrefs.DeleteKey(PrefsKey);
            var invoker = new ToolInvoker(ToolRegistry.Build(BatchTests.AllTools()), new AccessPolicy(PrefsKey));

            foreach (var part in new[] { References, Run })
            {
                var refusal = Assert.Throws<ToolException>(() => invoker.Prepare(part, new JObject()));

                Assert.That(refusal.Code, Is.EqualTo(ToolErrorCodes.AccessDenied));
                Assert.That(refusal.Message, Is.EqualTo("Tool 'execute_csharp' is not allowed: the access level 'CodeExecution' is turned off."));
                Assert.That(refusal.Hint, Does.Contain("Preferences > AI Bridge > CodeExecution"));
            }
        }

        [Test]
        public void Level_is_checked_again_right_before_the_run()
        {
            var assembly = CodeCompiler.Compile("new GameObject(\"Unwanted\");");
            _bridge.Enqueue("late", Run, Args(assembly, "x"));
            // The command waits in the queue.
            _bridge.Policy.SetLevel(AccessLevel.CodeExecution, false);
            _bridge.Update();

            var answer = Result("late");
            Assert.That(answer.Ok, Is.False);
            Assert.That(answer.Error.Code, Is.EqualTo(ErrorCodes.AccessDenied));
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.Zero, "The code was not run.");
        }

        [Test]
        public void User_has_one_switch_for_the_tool_that_turns_off_both_parts()
        {
            var registry = ToolRegistry.Build(BatchTests.AllTools());
            var page = new VisualElement();
            BridgePreferencesProvider.Fill(page, _bridge.Policy, registry);

            Assert.That(page.Query<Toggle>("execute_csharp").ToList().Count, Is.EqualTo(1));
            Assert.That(page.Q<Toggle>("execute_csharp").tooltip, Is.EqualTo("Needs CodeExecution"));
            Assert.That(page.Q<Toggle>(Run), Is.Null);
            Assert.That(page.Q<Toggle>(References), Is.Null);

            _bridge.Policy.SetTool("execute_csharp", false);
            foreach (var part in new[] { References, Run })
            {
                Assert.That(Assert.Throws<ToolException>(() => _bridge.Invoker.Prepare(part, new JObject())).Message, Does.Contain("the tool 'execute_csharp' is turned off"));
            }
        }

        [Test]
        public void Parts_are_not_offered_to_agents_and_are_no_steps_of_a_batch()
        {
            var registry = ToolRegistry.Build(BatchTests.AllTools());
            Assert.That(registry.Tools.Where(t => t.IsServerPart).Select(t => t.Name), Is.EqualTo(new[] { References, Run }));
            Assert.That(registry.Tools.Where(t => t.IsServerPart).Select(t => t.PublicName), Is.All.EqualTo("execute_csharp"));

            var sent = new List<BridgeMessage>();
            new RequestRouter(registry, _bridge.Invoker, _bridge.Dispatcher, null).Handle(new ListToolsMessage(), sent.Add);
            var names = ((ToolListMessage)sent.Single()).Tools.Select(t => t.Name).ToList();
            Assert.That(names, Does.Contain("execute_batch").And.Not.Contain(References).And.Not.Contain(Run));

            var typo = Assert.Throws<ToolException>(() => _bridge.Invoker.Prepare("run_compiled_cod", new JObject()));
            Assert.That(typo.Hint, Does.Not.Contain(Run));

            foreach (var (tool, args) in new[] { (References, new JObject()), (Run, Args("AA==", "x")), ("execute_csharp", new JObject { ["code"] = "return 1;" }) })
            {
                _bridge.Enqueue(tool, "execute_batch", BatchTests.Args(true, (tool, args)));
                UpdateUntilAnswered(tool);

                Assert.That(Result(tool).Ok, Is.False, tool);
                Assert.That(Result(tool).Error.Message, Does.Contain("is not allowed in a batch").And.Contain("nothing was changed"));
            }
        }

        // ----- the references -----

        [Test]
        public void References_are_files_of_this_domain_without_code_that_came_from_memory()
        {
            Execute("return 1;");

            var references = CodeTools.GetCompileReferences();
            var names = references.Files.Select(Path.GetFileNameWithoutExtension).ToList();

            Assert.That(names, Is.Unique);
            Assert.That(names, Does.Contain("mscorlib").And.Contain("netstandard").And.Contain("UnityEngine.CoreModule").And.Contain("UnityEditor.CoreModule")
                .And.Contain("UnityAiBridge.Sdk").And.Contain("UnityAiBridge.TestComponents"));
            Assert.That(names.Where(n => n.StartsWith("AgentCode")), Is.Empty);
            Assert.That(references.Files.Where(f => !Path.IsPathRooted(f) || !File.Exists(f)), Is.Empty);
            Assert.That(references.Defines, Does.Contain("UNITY_EDITOR").And.Contain("UNITY_6000_0_OR_NEWER"));

            var again = CodeTools.GetCompileReferences(references.Version);
            Assert.That(again.Version, Is.EqualTo(references.Version));
            Assert.That(again.Files, Is.Null, "The server has them.");
            Assert.That(again.Defines, Is.Null);
            Assert.That(CodeTools.GetCompileReferences("old").Files, Is.Not.Null);
        }

        [Test]
        public void Code_that_was_compiled_for_another_domain_is_not_run()
        {
            var answer = Answer(CodeCompiler.Compile("new GameObject();"), "x", "0123:ABCD");

            Assert.That(answer.Error.Code, Is.EqualTo(ErrorCodes.WrongEditorState));
            Assert.That(answer.Error.Hint, Does.StartWith("Repeat the call"));
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.Zero);
        }

        // ----- results -----

        [TestCase(CodeTools.MaxSource + 1, "50001 characters")]
        [TestCase(0, "is missing")]
        public void Code_whose_text_the_user_could_not_read_is_not_run(int length, string reason)
        {
            var assembly = CodeCompiler.Compile("new UnityEngine.GameObject(\"Hidden\"); return 1;");

            var error = Answer(assembly, new string('x', length), CodeTools.GetCompileReferences().Version).Error;

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(error.Message, Does.Contain(reason).And.Contain("not run"));
            Assert.That(GameObject.Find("Hidden"), Is.Null);
        }

        [Test]
        public void Longest_code_is_kept_whole_in_the_journal()
        {
            // Letters that JSON writes long.
            var text = "return 1; //" + new string('\\', CodeTools.MaxSource - 12);
            Answer(CodeCompiler.Compile("return 1;"), text, CodeTools.GetCompileReferences().Version, "long");

            Assert.That((string)_bridge.Store.Journal.ReadArgs("long")["source"], Is.EqualTo(text));
        }

        [Test]
        public void Value_is_returned_as_json()
        {
            new GameObject("Tree").transform.position = new Vector3(1, 2, 3);

            var data = Execute("var tree = GameObject.Find(\"/Tree\");\nreturn new { sum = Enumerable.Range(1, 4).Sum(), tree, at = tree.transform.position, list = new List<string> { \"a\", \"б\" }, nothing = (string)null };").Data;

            var result = data["result"];
            Assert.That((int)result["sum"], Is.EqualTo(10));
            Assert.That((string)result["tree"]["name"], Is.EqualTo("Tree"));
            Assert.That((string)result["tree"]["type"], Is.EqualTo("GameObject"));
            Assert.That((string)result["tree"]["id"], Is.Not.Empty);
            Assert.That(((float)result["at"]["x"], (float)result["at"]["y"], (float)result["at"]["z"]), Is.EqualTo((1f, 2f, 3f)));
            Assert.That(result["list"].Select(i => (string)i), Is.EqualTo(new[] { "a", "б" }));
            Assert.That(data["note"], Is.Null);
        }

        [Test]
        public void Code_without_return_succeeds_without_a_result()
        {
            var answer = Execute("Debug.Log(\"from the code\");");

            Assert.That(answer.Data["result"], Is.Null);
            Assert.That(answer.Persistent, Is.True);
        }

        [Test]
        public void Result_is_limited_in_size()
        {
            var text = Execute("return new string('x', 1000000);").Data;
            var list = Execute("return Enumerable.Range(0, 1000000).Select(i => \"number \" + i);").Data;
            // Every level has another one below it.
            var deep = Execute("Func<int, object> next = null; next = i => new { i, more = i < 500 ? next(i + 1) : null }; return next(0);").Data;
            var endless = Execute("IEnumerable<int> All() { while (true) yield return 1; }\nreturn All();").Data;

            Assert.That(((string)text["result"]).Length, Is.EqualTo(30000));
            Assert.That((string)text["note"], Does.StartWith("The first 30000 of 1000000 characters").And.EndWith("Return only what you need."));
            Assert.That(list["result"].Count(), Is.EqualTo(1000));
            Assert.That((string)list["note"], Does.StartWith("The first 1000 of more elements are shown. Return only what you need."));
            Assert.That(deep.ToString().Length, Is.LessThan(1000));
            Assert.That((string)deep["note"], Does.Contain("deeper"));
            Assert.That(endless["result"].Count(), Is.EqualTo(1000));
        }

        [Test]
        public void Two_calls_in_a_row_have_nothing_in_common()
        {
            const string code = "Undo.RegisterCreatedObjectUndo(new GameObject(\"N\" + Counter.Next()), \"x\"); return Counter.Next();\n} } public static class Counter { static int _n; public static int Next() { return ++_n; } static object End() {";

            var first = Execute(code);
            var second = Execute(code);

            Assert.That((int)first.Data["result"], Is.EqualTo(2));
            Assert.That((int)second.Data["result"], Is.EqualTo(2), "The second one has its own assembly and its own static fields.");
            Assert.That(SceneManager.GetActiveScene().GetRootGameObjects().Select(g => g.name), Is.EqualTo(new[] { "N1", "N1" }));
        }

        // ----- failures -----

        [Test]
        public void Exception_names_the_line_of_the_code_and_is_rolled_back()
        {
            var answer = Answer(CodeCompiler.Compile(
                "var go = new GameObject(\"Doomed\");\n"
                + "Undo.RegisterCreatedObjectUndo(go, \"Create\");\n"
                + "string text = null;\n"
                + "Func<int> length = () =>\n"
                + "    text.Length;\n"
                + "return length();"));

            Assert.That(answer.Ok, Is.False);
            Assert.That(answer.Error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
            Assert.That(answer.Error.Message, Does.StartWith("The code failed at line 5: NullReferenceException: "));
            Assert.That(answer.Error.Hint, Does.Contain("Undo reverts only what the code has recorded"));
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.Zero);
        }

        [Test]
        public void Exception_of_the_bridge_keeps_its_code_and_the_cause_of_another_one_is_told()
        {
            var missing = Answer(CodeCompiler.Compile("\nctx.Objects.Resolve<GameObject>(\"/Nobody\");"));
            var wrapped = Answer(CodeCompiler.Compile("throw new InvalidOperationException(\"outer\", new ArgumentException(\"inner\"));"));
            // Nothing of a query runs before its values are read.
            var lazy = Answer(CodeCompiler.Compile("return new[] { 1, 0 }.Select(i =>\n10 / i);"));

            Assert.That(missing.Error.Code, Is.EqualTo(ErrorCodes.ObjectNotFound));
            Assert.That(missing.Error.Message, Does.StartWith("The code failed at line 2: "));
            Assert.That(wrapped.Error.Message, Is.EqualTo("The code failed at line 1: InvalidOperationException: outer ---> ArgumentException: inner"));
            Assert.That(lazy.Error.Message, Does.StartWith("The code failed at line 2: DivideByZeroException: "));
        }

        [Test]
        public void Assembly_that_is_not_what_the_server_makes_is_refused()
        {
            var answers = new[]
            {
                Answer("no base64!"), Answer(Convert.ToBase64String(new byte[] { 1, 2, 3 })),
                Answer(CodeCompiler.Build("", "public static class Other", "public static object Run(UnityAiBridge.Sdk.ToolContext ctx)")),
                Answer(CodeCompiler.Build("", "public static class AgentCode", "public static object Run()"))
            };

            foreach (var answer in answers)
            {
                Assert.That(answer.Error.Code, Is.EqualTo(ErrorCodes.InvalidArguments), answer.Error.Message);
                Assert.That(answer.Error.Message, Does.Contain("cannot be loaded").And.EndWith("nothing was changed."));
            }
        }

        // ----- undo, files, journal -----

        [UnityTest]
        public IEnumerator Change_of_the_scene_is_one_undo_step_is_in_the_history_and_is_undone()
        {
            var lamp = new GameObject("Lamp");
            Undo.ClearAll();

            Execute("var go = new GameObject(\"New\");\nUndo.RegisterCreatedObjectUndo(go, \"Create\");\n"
                    + "var lamp = ctx.Objects.Resolve<GameObject>(\"/Lamp\").transform;\nUndo.RecordObject(lamp, \"Move\");\nlamp.position = Vector3.up;", "r1");
            yield return Settle();

            var entry = _bridge.Entry("r1");
            Assert.That(entry.Tool, Is.EqualTo("execute_csharp"));
            Assert.That(entry.Access, Is.EqualTo(AccessLevel.CodeExecution));
            Assert.That(entry.ChangedObjects.Select(o => (o.Target, o.Change)), Is.EquivalentTo(new[] { ("/New", "created"), ("/Lamp", "changed") }));
            Assert.That(Undo.GetCurrentGroupName(), Is.EqualTo(UndoScope.NamePrefix + "execute_csharp"));

            Revert("r1");

            Assert.That(SceneManager.GetActiveScene().GetRootGameObjects(), Is.EqualTo(new[] { lamp }));
            Assert.That(lamp.transform.position, Is.EqualTo(Vector3.zero));
        }

        [Test]
        public void Files_that_the_code_has_backed_up_come_back_after_a_failure_and_with_the_undo()
        {
            var path = Folder + "/a.txt";
            File.WriteAllText(path, "old");
            var write = $"ctx.Files.Backup(\"{path}\"); System.IO.File.WriteAllText(\"{path}\", \"new\");";

            var failed = Answer(CodeCompiler.Compile(write + " throw new Exception(\"x\");"));
            Assert.That(failed.Ok, Is.False);
            Assert.That(File.ReadAllText(path), Is.EqualTo("old"));

            Execute(write, "w1");
            Assert.That(File.ReadAllText(path), Is.EqualTo("new"));
            Revert("w1");
            Assert.That(File.ReadAllText(path), Is.EqualTo("old"));
        }

        [Test]
        public void Journal_keeps_the_whole_text_and_not_the_assembly_and_the_question_about_references_is_not_history()
        {
            var source = "// " + new string('я', 40000) + "\nreturn 1;";
            _bridge.Enqueue("q1", References, new JObject());
            _bridge.Update();
            Assert.That(Result("q1").Ok, Is.True, Result("q1").Error?.Message);
            Answer(CodeCompiler.Compile("return 1;"), source, id: "s1");

            var path = _bridge.Store.Journal.FilePath;
            string text;
            using (var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
            {
                text = reader.ReadToEnd();
            }

            var started = text.Split('\n').Where(l => l.Length > 0).Select(JObject.Parse).Single(l => (string)l["requestId"] == "s1" && l["args"] != null);
            Assert.That((string)started["args"]["source"], Is.EqualTo(source));
            Assert.That(started["args"]["assemblyBase64"], Is.Null);

            var history = HistoryTools.Read(_bridge.Store.Journal.Entries, 50, null, null, false);
            Assert.That(history.Operations.Select(o => (o.RequestId, o.Tool)), Is.EqualTo(new[] { ("s1", "execute_csharp") }));
            Assert.That(history.Operations[0].Summary, Does.StartWith("No changes were recorded. Of C# code only"));
        }

        [Test]
        public void Cancellation_that_the_code_looks_at_ends_it()
        {
            var assembly = CodeCompiler.Compile("ctx.CancellationToken.WaitHandle.WaitOne(10000); ctx.CancellationToken.ThrowIfCancellationRequested(); return 1;");
            _bridge.Enqueue("c1", Run, Args(assembly, "x"));
            var cancel = System.Threading.Tasks.Task.Run(async () =>
            {
                while (_bridge.Store.Journal.Entries.All(e => e.RequestId != "c1"))
                {
                    await System.Threading.Tasks.Task.Delay(5);
                }

                _bridge.Dispatcher.Cancel("c1");
            });
            _bridge.Update();
            cancel.Wait(5000);

            Assert.That(Result("c1").Error?.Code, Is.EqualTo(ErrorCodes.Cancelled));
        }

        [UnityTest]
        public IEnumerator Code_runs_in_play_mode_and_the_answer_says_what_is_lost()
        {
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            yield return new EnterPlayMode(false);

            var answer = Execute("new GameObject(\"InGame\"); return Application.isPlaying;");

            Assert.That((bool)answer.Data["result"], Is.True);
            Assert.That(answer.PlayMode, Is.True);
            Assert.That((string)answer.Data["note"], Does.Contain("is lost when Play Mode ends"));
            Assert.That(GameObject.Find("/InGame"), Is.Not.Null);
        }

        // ----- helpers -----

        private static JObject Args(string assembly, string source, string version = null)
        {
            return new JObject { ["assemblyBase64"] = assembly, ["source"] = source, ["version"] = version };
        }

        private ResultMessage Execute(string code, string id = null)
        {
            var answer = Answer(CodeCompiler.Compile(code), code, CodeTools.GetCompileReferences().Version, id);
            Assert.That(answer.Ok, Is.True, answer.Error?.Message);
            return answer;
        }

        private ResultMessage Answer(string assembly, string source = "x", string version = null, string id = null)
        {
            id ??= "auto" + ++_number;
            _bridge.Enqueue(id, Run, Args(assembly, source, version));
            UpdateUntilAnswered(id);
            return Result(id);
        }

        // A command waits until the changes of the one before it are recorded.
        private void UpdateUntilAnswered(string id)
        {
            for (var i = 0; i < 10 && _bridge.Results.All(r => r.RequestId != id); i++)
            {
                _bridge.Update();
            }
        }

        private ResultMessage Result(string id)
        {
            return _bridge.Results.Single(r => r.RequestId == id);
        }

        private void Revert(string id)
        {
            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(id, false, false);
            Assert.That(report.Undone.Select(u => u.RequestId), Is.EqualTo(new[] { id }));
        }

        private IEnumerator Settle()
        {
            for (var i = 0; i < 20 && _bridge.Changes.IsClosing; i++)
            {
                yield return null;
                _bridge.Update();
            }
        }
    }
}
