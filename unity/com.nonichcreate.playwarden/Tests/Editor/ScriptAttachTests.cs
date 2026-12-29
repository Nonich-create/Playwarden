using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playwarden.Editor.Journal;
using Playwarden.Editor.Tests.Dispatching;
using Playwarden.Protocol;
using Playwarden.Sdk;
using Playwarden.Tests.Components;
using Playwarden.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Playwarden.Editor.Tests
{
    /// <summary>
    /// attach_script. A test cannot compile, because the test runner holds the compilation back, so what Unity does is played:
    /// the editor is busy or not, a compilation has ended with a record in the log. The real one is in ScriptCompilationTests.
    /// </summary>
    [Category("Slow")]
    public class ScriptAttachTests
    {
        private const string Folder = "Assets/PlaywardenScriptAttachTests";
        private const string PrefsKey = "Playwarden.tests.scriptattach";
        private const string Probe = "Packages/com.nonichcreate.playwarden/Tests/Components/TypeProbe.cs";
        private const string ProbeType = "Playwarden.Tests.Components.TypeProbe";
        private const string NoClass = "Packages/com.nonichcreate.playwarden/Tools/AssemblyInfo.cs";

        private DispatcherHarness _bridge;
        private int _number;
        private bool _busy;
        private int _requests;
        private string _log;
        private string _domain;

        [SetUp]
        public void SetUp()
        {
            _log = SessionState.GetString(CompilationLog.Key, "");
            _domain = CompilationLog.DomainId;
            _busy = false;
            _requests = 0;
            ScriptTools.HasErrors = () => false;
            ScriptTools.IsBusy = () => _busy;
            ScriptTools.RequestCompilation = () => _requests++;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "PlaywardenScriptAttachTests");
            Undo.ClearAll();
            _bridge = new DispatcherHarness(PrefsKey, Candidates(), ProjectRoot());
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            ScriptTools.HasErrors = () => EditorUtility.scriptCompilationFailed;
            CompilationLog.DomainId = _domain;
            ScriptTools.IsBusy = () => EditorApplication.isCompiling || EditorApplication.isUpdating;
            ScriptTools.RequestCompilation = UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation;
            ScriptTools.IdleLimit = TimeSpan.FromSeconds(10);
            SessionState.SetString(CompilationLog.Key, _log);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        [Test]
        public void Compiled_script_is_attached_at_once_and_undo_removes_the_component()
        {
            var host = new GameObject("Host");

            var id = Ok("attach_script", new { target = "/Host", script = Probe }, out var data);

            Assert.That((string)data["added"]["type"], Is.EqualTo(ProbeType));
            Assert.That((string)data["script"], Is.EqualTo(Probe));
            Assert.That(host.GetComponents<TypeProbe>().Length, Is.EqualTo(1));
            Assert.That(host.scene.isDirty, Is.True);
            Assert.That(_requests, Is.Zero);

            Revert(id);

            Assert.That(host.GetComponent<TypeProbe>(), Is.Null);
        }

        [Test]
        public void Script_is_found_by_its_guid()
        {
            var host = new GameObject("Host");

            Ok("attach_script", new { target = "/Host", script = Guid(Probe) }, out var data);

            Assert.That(host.GetComponent<TypeProbe>(), Is.Not.Null);
            Assert.That((string)data["gameObject"]["name"], Is.EqualTo("Host"));
        }

        [Test]
        public void Script_that_is_not_a_component_or_has_no_class_is_refused_with_the_reason()
        {
            var host = new GameObject("Host");
            var material = Folder + "/Wood.mat";
            AssetDatabase.CreateAsset(new Material(Shader.Find("Sprites/Default")), material);

            Fails("attach_script", new { target = "/Host", script = "Packages/com.nonichcreate.playwarden/Tests/Components/ReferenceProbe.cs" }, ToolErrorCodes.InvalidArguments, "not a MonoBehaviour");
            Fails("attach_script", new { target = "/Host", script = NoClass }, ToolErrorCodes.ToolFailed, "finds no component class");
            Fails("attach_script", new { target = "/Host", script = material }, ToolErrorCodes.InvalidArguments, "not a C# script");
            Fails("attach_script", new { target = "/Host", script = Folder + "/None.cs" }, ToolErrorCodes.ObjectNotFound, "None.cs");
            Fails("attach_script", new { target = "/Missing", script = Probe }, ToolErrorCodes.ObjectNotFound, "Missing");

            Assert.That(host.GetComponents<Component>().Length, Is.EqualTo(1));
        }

        [Test]
        public void Component_goes_into_a_prefab_file_without_opening_it_and_undo_brings_the_file_back()
        {
            var prefab = MakePrefab();
            var before = File.ReadAllBytes(Full(prefab));

            var id = Ok("attach_script", new { target = prefab + "#/Enemy", script = Probe }, out _);

            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(prefab).GetComponent<TypeProbe>(), Is.Not.Null);

            Revert(id, true);

            Assert.That(File.ReadAllBytes(Full(prefab)), Is.EqualTo(before));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Prefab_is_not_changed_when_the_user_has_turned_the_asset_level_off(bool busy)
        {
            var prefab = MakePrefab();
            var before = File.ReadAllBytes(Full(prefab));
            _bridge.Policy.SetLevel(AccessLevel.AssetWrite, false);
            _busy = busy;

            Fails("attach_script", new { target = prefab + "#/Enemy", script = Probe }, ToolErrorCodes.AccessDenied, "AssetWrite");

            Assert.That(File.ReadAllBytes(Full(prefab)), Is.EqualTo(before));
        }

        // ----- a compilation is going on -----

        [Test]
        public void Call_during_a_compilation_waits_for_its_end_across_a_reload_and_attaches_then()
        {
            var host = new GameObject("Host");
            _busy = true;

            _bridge.Enqueue("waiting", "attach_script", JObject.FromObject(new { target = "/Host", script = Probe }));
            _bridge.Update(3);

            Assert.That(_bridge.Results, Is.Empty, "The call waits.");
            Assert.That(_bridge.Entry("waiting").Status, Is.EqualTo(CommandStatus.Waiting));
            Assert.That(_requests, Is.Zero, "It is compiling already.");

            _busy = false;
            FakeCompilation();
            _bridge.Update(3);
            Assert.That(_bridge.Results, Is.Empty, "The scripts are not loaded yet, and Unity knows only the class from before the compilation.");
            Assert.That(host.GetComponent<TypeProbe>(), Is.Null);

            _busy = true;
            Reload();
            var inbox = new List<BridgeMessage>();
            _bridge.Query("waiting", inbox);
            _bridge.Update(3);
            Assert.That(inbox.OfType<ResultMessage>(), Is.Empty, "The editor is busy again.");
            Assert.That(host.GetComponent<TypeProbe>(), Is.Null);

            _busy = false;
            _bridge.Update(3);

            var result = inbox.OfType<ResultMessage>().Single();
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            Assert.That(host.GetComponents<TypeProbe>().Length, Is.EqualTo(1));

            Revert("waiting");

            Assert.That(host.GetComponent<TypeProbe>(), Is.Null, "The attempt that did the work has its own Undo group.");
        }

        [Test]
        public void Compilation_without_a_reload_is_over_when_the_editor_stays_idle()
        {
            var host = new GameObject("Host");
            _busy = true;
            _bridge.Enqueue("waiting", "attach_script", JObject.FromObject(new { target = "/Host", script = Probe }));
            _bridge.Update(3);
            _busy = false;
            FakeCompilation();
            _bridge.Update(3);
            Assert.That(_bridge.Results, Is.Empty);

            ScriptTools.IdleLimit = TimeSpan.FromTicks(-1);
            _bridge.Update(3);

            Assert.That(_bridge.Results.Single().Ok, Is.True, _bridge.Results.Single().Error?.Message);
            Assert.That(host.GetComponents<TypeProbe>().Length, Is.EqualTo(1));
        }

        [Test]
        public void Call_waits_until_the_compilation_ends_with_errors_and_gives_them()
        {
            var host = new GameObject("Host");
            _busy = true;
            _bridge.Enqueue("waiting", "attach_script", JObject.FromObject(new { target = "/Host", script = Probe }));
            _bridge.Update(3);

            _busy = false;
            FakeCompilation(Issue("CS1002: ; expected"));
            _bridge.Update(3);

            var error = _bridge.Results.Single().Error;
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain("1 errors").And.Contain("Broken.cs(3,9): CS1002: ; expected"));
            Assert.That(host.GetComponent<TypeProbe>(), Is.Null);
        }

        [Test]
        public void Errors_of_a_compilation_that_began_before_the_request_do_not_count()
        {
            new GameObject("Host");
            ScriptTools.HasErrors = () => true;
            // The clock may stand still between two calls.
            var earlier = DateTime.UtcNow.AddSeconds(-1);
            _busy = true;
            _bridge.Enqueue("waiting", "attach_script", JObject.FromObject(new { target = "/Host", script = NoClass }));
            _bridge.Update(3);
            Assert.That(_requests, Is.EqualTo(1), "The one that goes on may have read the files before they were changed.");

            _busy = false;
            FakeCompilation(earlier, Issue("CS0001: fixed already"));
            _bridge.Update(3);
            Assert.That(_bridge.Results, Is.Empty);

            FakeCompilation(Issue("CS0002: still there"));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Single().Error.Message, Does.Contain("CS0002").And.Not.Contain("CS0001"));
        }

        [Test]
        public void Compilation_that_does_not_start_is_reported()
        {
            var host = new GameObject("Host");
            ScriptTools.HasErrors = () => true;
            _bridge.Enqueue("waiting", "attach_script", JObject.FromObject(new { target = "/Host", script = NoClass }));
            _bridge.Update(3);
            Assert.That(_bridge.Results, Is.Empty);

            ScriptTools.IdleLimit = TimeSpan.FromTicks(-1);
            _bridge.Update(3);

            var error = _bridge.Results.Single().Error;
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain("did not start"));
            Assert.That(error.Hint, Does.Contain("recompile"));
            Assert.That(host.GetComponents<Component>().Length, Is.EqualTo(1));
        }

        [Test]
        public void Script_without_a_class_is_compiled_again_when_the_last_compilation_has_failed()
        {
            new GameObject("Host");
            ScriptTools.HasErrors = () => true;

            _bridge.Enqueue("waiting", "attach_script", JObject.FromObject(
                new { target = "/Host", script = NoClass }));
            _bridge.Update(3);
            Assert.That(_requests, Is.EqualTo(1), "The errors may be fixed by now.");
            Assert.That(_bridge.Results, Is.Empty);

            Ok("attach_script", new { target = "/Host", script = Probe }, out _);
            Assert.That(_requests, Is.EqualTo(1), "Errors in other files do not matter for a class that is there.");
        }

        [Test]
        public void Level_of_scripts_is_needed_to_compile_and_not_to_attach_a_compiled_class()
        {
            var host = new GameObject("Host");
            ScriptTools.HasErrors = () => true;
            _bridge.Policy.SetLevel(AccessLevel.ScriptWrite, false);

            var error = Fails("attach_script", new { target = "/Host", script = NoClass }, ToolErrorCodes.AccessDenied, "ScriptWrite");
            Assert.That(error.Message, Does.Not.Contain("had changed"));
            Assert.That(_requests, Is.Zero);
            Assert.That(host.GetComponents<Component>().Length, Is.EqualTo(1));

            Ok("attach_script", new { target = "/Host", script = Probe }, out _);
            Assert.That(host.GetComponent<TypeProbe>(), Is.Not.Null);
        }

        [Test]
        public void Prefab_that_the_user_saves_while_the_call_waits_is_not_lost_by_the_undo()
        {
            var prefab = MakePrefab();
            _busy = true;
            _bridge.Enqueue("waiting", "attach_script", JObject.FromObject(new { target = prefab + "#/Enemy", script = Probe }));
            _bridge.Update(3);
            Assert.That(_bridge.Store.Files.GetChanges("waiting"), Is.Empty, "Nothing is changed yet, so nothing is copied.");
            Assert.That(EditorSceneManager.previewSceneCount, Is.Zero);

            var contents = PrefabUtility.LoadPrefabContents(prefab);
            new GameObject("Users").transform.SetParent(contents.transform, false);
            PrefabUtility.SaveAsPrefabAsset(contents, prefab);
            PrefabUtility.UnloadPrefabContents(contents);
            var users = File.ReadAllBytes(Full(prefab));

            var inbox = new List<BridgeMessage>();
            _busy = false;
            FakeCompilation();
            Reload();
            _bridge.Query("waiting", inbox);
            _bridge.Update(3);
            Assert.That(inbox.OfType<ResultMessage>().Single().Ok, Is.True, inbox.OfType<ResultMessage>().Single().Error?.Message);
            var changed = AssetDatabase.LoadAssetAtPath<GameObject>(prefab);
            Assert.That((changed.GetComponent<TypeProbe>() != null, changed.transform.childCount), Is.EqualTo((true, 1)));

            Revert("waiting");

            Assert.That(File.ReadAllBytes(Full(prefab)), Is.EqualTo(users));
        }

        [Test]
        public void Compile_errors_leave_the_prefab_alone_and_do_not_advise_an_undo()
        {
            var prefab = MakePrefab();
            var before = File.ReadAllBytes(Full(prefab));
            _busy = true;
            _bridge.Enqueue("waiting", "attach_script", JObject.FromObject(new { target = prefab + "#/Enemy", script = Probe }));
            _bridge.Update(3);
            _busy = false;
            FakeCompilation(Issue("CS1002: ; expected"));
            _bridge.Update(3);

            var error = _bridge.Results.Single().Error;
            Assert.That(error.Message, Does.Contain("CS1002").And.Not.Contain("kept"));
            Assert.That(error.Hint, Does.Contain("edit_script").And.Not.Contain("undo"));
            Assert.That(File.ReadAllBytes(Full(prefab)), Is.EqualTo(before));
        }

        [Test]
        public void Script_without_a_class_is_reported_when_the_compilation_has_ended_and_the_editor_has_settled()
        {
            new GameObject("Host");
            _busy = true;
            _bridge.Enqueue("waiting", "attach_script", JObject.FromObject(
                new { target = "/Host", script = NoClass }));
            _bridge.Update(3);
            _busy = false;
            FakeCompilation();

            ScriptTools.IdleLimit = TimeSpan.FromTicks(-1);
            _bridge.Update(3);

            var error = _bridge.Results.Single().Error;
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain("finds no component class").And.Contain("AssemblyInfo.cs"));
        }

        [Test]
        public void Script_that_unity_has_not_seen_yet_is_imported_and_compiled_and_the_call_waits_for_it()
        {
            var host = new GameObject("Host");
            // Every script that a test imports may reload the domain in the middle of a later test, so this is the only one.
            // As an agent writes it with its own tools: Unity knows neither the file nor its folder. It may be a copy of an old one.
            var path = Folder + "/New/Waiting.cs";
            Directory.CreateDirectory(Full(Folder + "/New"));
            File.WriteAllText(Full(path), "using UnityEngine;\npublic class Waiting : MonoBehaviour { }\n");
            File.SetLastWriteTimeUtc(Full(path), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            Assert.That(Guid(path), Is.Empty);

            Fails("attach_script", new { target = "/Missing", script = path }, ToolErrorCodes.ObjectNotFound, "Missing");
            _bridge.Policy.SetLevel(AccessLevel.ScriptWrite, false);
            Fails("attach_script", new { target = "/Host", script = path }, ToolErrorCodes.AccessDenied, "ScriptWrite");
            _bridge.Policy.SetLevel(AccessLevel.ScriptWrite, true);
            Assert.That(File.Exists(Full(path) + ".meta"), Is.False, "A refused call has changed nothing.");
            var answers = _bridge.Results.Count;

            _bridge.Enqueue("waiting", "attach_script", JObject.FromObject(new { target = "/Host", script = path }));
            _bridge.Update(3);

            Assert.That(Guid(path), Is.Not.Empty);
            Assert.That(_requests, Is.EqualTo(1));
            Assert.That(_bridge.Results.Count, Is.EqualTo(answers));

            _bridge.Reload();
            _bridge.Dispatcher.Cancel("waiting");
            _bridge.Update(3);

            var fate = _bridge.Query("waiting");
            Assert.That(fate.Status, Is.EqualTo(CommandStatus.Cancelled));
            Assert.That(fate.Result.Error.Code, Is.EqualTo(ErrorCodes.Cancelled));
            Assert.That(host.GetComponents<Component>().Length, Is.EqualTo(1));
        }

        // ----- helpers -----

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(ScriptTools) && m.Name == nameof(ScriptTools.AttachScript))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        // What the log has after a compilation: the next number, and the issues.
        private static void FakeCompilation(params CompilerIssue[] issues)
        {
            FakeCompilation(DateTime.UtcNow, issues);
        }

        private static void FakeCompilation(DateTime started, params CompilerIssue[] issues)
        {
            var record = CompilationLog.Summarize(issues, (CompilationLog.Last?.Number ?? 0) + 1, DateTime.UtcNow, started);
            SessionState.SetString(CompilationLog.Key, JsonConvert.SerializeObject(record));
        }

        private static CompilerIssue Issue(string message)
        {
            return new CompilerIssue { IsError = true, File = Folder + "/Broken.cs", Line = 3, Column = 9, Message = message, Assembly = "Assembly-CSharp" };
        }

        private void Reload()
        {
            _bridge.Reload();
            CompilationLog.DomainId = System.Guid.NewGuid().ToString("N");
        }


        private string MakePrefab()
        {
            var prefab = Folder + "/Enemy.prefab";
            var enemy = new GameObject("Enemy");
            PrefabUtility.SaveAsPrefabAsset(enemy, prefab);
            Object.DestroyImmediate(enemy);
            return prefab;
        }

        private ResultMessage Call(string tool, object args)
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue("r" + ++_number, tool, JObject.FromObject(args));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            return _bridge.Results.Last();
        }

        private string Ok(string tool, object args, out JToken data)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.True, tool + ": " + result.Error?.Message);
            data = result.Data;
            return result.RequestId;
        }

        private ErrorInfo Fails(string tool, object args, string code, string text)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.False, $"{tool} {JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            Assert.That(result.Error.Message, Does.Contain(text));
            return result.Error;
        }

        // As undo_operation does it.
        private void Revert(string requestId, bool includeLater = false)
        {
            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(requestId, includeLater, false);
            AssetDatabase.Refresh();
            Assert.That(report.Problems, Is.Null);
        }

        private static string ProjectRoot()
        {
            return Path.GetDirectoryName(Application.dataPath);
        }

        private static string Full(string path)
        {
            return Path.Combine(ProjectRoot(), path);
        }

        private static string Guid(string path)
        {
            return AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
        }
    }
}
