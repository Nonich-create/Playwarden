using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tests.Components;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// Scripts of the project through the real dispatcher. Nothing here compiles: the test runner holds the compilation back, and the files
    /// are gone at the end of every test.
    /// </summary>
    [Category("Slow")]
    public class ScriptToolsTests
    {
        private const string Folder = "Assets/AiBridgeScriptTests";
        private const string PrefsKey = "UnityAiBridge.tests.scripttools";

        private const string Health = "using UnityEngine;\n\npublic class Health : MonoBehaviour\n{\n    public int hp = 1;\n    public int armor = 2;\n}\n";

        private DispatcherHarness _bridge;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeScriptTests");
            Undo.ClearAll();
            _bridge = new DispatcherHarness(PrefsKey, Candidates(), ProjectRoot());
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        [Test]
        public void Tools_write_scripts_only_with_the_script_level_and_attach_only_in_the_edit_mode()
        {
            var tools = Candidates().Select(c => c.Item2).ToDictionary(t => t.Name);

            Assert.That(tools.Keys, Is.EquivalentTo(new[] { "create_script", "edit_script", "attach_script" }));
            foreach (var name in new[] { "create_script", "edit_script" })
            {
                Assert.That(tools[name].Access, Is.EqualTo(AccessLevel.ScriptWrite), name);
                Assert.That(tools[name].Modes, Is.EqualTo(ToolModes.Edit), name);
                Assert.That(tools[name].UsesUndo, Is.False, name);
            }

            Assert.That(tools["attach_script"].Access, Is.EqualTo(AccessLevel.SceneWrite));
            Assert.That(tools["attach_script"].Modes, Is.EqualTo(ToolModes.Edit));
            Assert.That(tools["attach_script"].UsesUndo, Is.True);
        }

        // ----- create_script -----

        [Test]
        public void Created_script_has_a_guid_and_the_text_and_undo_removes_it()
        {
            var path = Folder + "/Health.cs";

            var id = Ok("create_script", new { path, content = Health }, out var data);

            Assert.That(File.ReadAllText(Full(path)), Is.EqualTo(Health));
            Assert.That((string)data["asset"]["guid"], Is.EqualTo(Guid(path)).And.Not.Empty);
            Assert.That((int)data["lines"], Is.EqualTo(7));
            Assert.That((string)data["note"], Does.Contain("recompile"));
            Assert.That(data["warnings"], Is.Null);

            Revert(id);

            Assert.That(File.Exists(Full(path)) || File.Exists(Full(path) + ".meta"), Is.False);
            Assert.That(Guid(path), Is.Empty);
        }

        [Test]
        public void Script_is_refused_when_the_path_or_the_text_is_wrong_and_nothing_is_written()
        {
            var path = Folder + "/Health.cs";
            Ok("create_script", new { path, content = Health }, out _);
            var before = Files(Folder);

            Fails("create_script", new { path, content = "class Other {}" }, ToolErrorCodes.AssetExists, path);
            Fails("create_script", new { path = Folder + "/Health.txt", content = Health }, ToolErrorCodes.InvalidArguments, ".cs");
            Fails("create_script", new { path = Folder + "/Empty.cs", content = "  \n" }, ToolErrorCodes.InvalidArguments, "empty");
            Fails("create_script", new { path = Folder + "/None/Health.cs", content = Health }, ToolErrorCodes.InvalidArguments, "does not exist");
            Fails("create_script", new { path = "Packages/com.unity.ugui/Health.cs", content = Health }, ToolErrorCodes.InvalidArguments, "installed from another place");
            Fails("create_script", new { path = "Library/Health.cs", content = Health }, ToolErrorCodes.InvalidArguments, "not a path in the project");
            Fails("create_script", new { path = Folder + "/.Hidden.cs", content = Health }, ToolErrorCodes.InvalidArguments, "dot");

            Assert.That(Files(Folder), Is.EqualTo(before));
        }

        [Test]
        public void Scripts_are_not_written_when_the_user_has_turned_the_script_level_off()
        {
            var path = Folder + "/Health.cs";
            Ok("create_script", new { path, content = Health }, out _);
            var before = Files(Folder);
            _bridge.Policy.SetLevel(AccessLevel.ScriptWrite, false);

            Denied("create_script", new { path = Folder + "/Other.cs", content = Health }, "ScriptWrite");
            Denied("edit_script", new { path, edits = new[] { new { old = "hp", @new = "life" } } }, "ScriptWrite");

            Assert.That(Files(Folder), Is.EqualTo(before));
        }

        [Test]
        public void Class_that_is_named_otherwise_than_its_file_is_reported_at_once()
        {
            Ok("create_script", new { path = Folder + "/Life.cs", content = Health }, out var data);

            Assert.That((string)data["warnings"][0], Does.Contain("Health").And.Contain("Life.cs"));
            Ok("create_script", new { path = Folder + "/Plain.cs", content = "public class Plain { }" }, out data);
            Assert.That(data["warnings"], Is.Null, "A class that is not a component has to be named as its file only when it is serialized.");
        }

        // ----- edit_script -----

        [Test]
        public void Edits_are_applied_in_order_and_undo_brings_the_text_back()
        {
            var path = Folder + "/Health.cs";
            Ok("create_script", new { path, content = Health }, out _);
            var before = Files(Folder);

            var id = Ok("edit_script", new
            {
                path,
                edits = new[]
                {
                    new { old = "hp = 1;", @new = "hp = 10;" },
                    new { old = "hp = 10;\n    public int armor", @new = "hp = 10;\n    public int shield" }
                }
            }, out var data);

            Assert.That(File.ReadAllText(Full(path)), Is.EqualTo(Health.Replace("hp = 1;", "hp = 10;").Replace("armor", "shield")));
            Assert.That(data["editedLines"].Select(t => (int)t), Is.EqualTo(new[] { 5, 5 }));
            Assert.That((string)data["note"], Does.Contain("recompile"));

            Revert(id);

            Assert.That(Files(Folder), Is.EqualTo(before));
        }

        [Test]
        public void No_edit_is_applied_when_one_of_them_is_not_found_or_not_unique()
        {
            var path = Folder + "/Health.cs";
            Ok("create_script", new { path, content = Health }, out _);
            var before = Files(Folder);
            var fine = new { old = "hp = 1;", @new = "hp = 5;" };

            Fails("edit_script", new { path, edits = new[] { fine, new { old = "public int", @new = "public long" } } }, ToolErrorCodes.InvalidArguments, "edit 2 occurs 2 times (lines 5, 6)");
            Fails("edit_script", new { path, edits = new[] { fine, new { old = "mana", @new = "x" } } }, ToolErrorCodes.InvalidArguments, "edit 2 is not in the file");
            Fails("edit_script", new { path, edits = new[] { fine, new { old = "hp = 5;", @new = "x" }, new { old = "hp = 5;", @new = "y" } } }, ToolErrorCodes.InvalidArguments, "edit 3");
            var spaces = Fails("edit_script", new { path, edits = new[] { new { old = "public int  hp", @new = "x" } } }, ToolErrorCodes.InvalidArguments, "not in the file");
            Fails("edit_script", new { path, edits = new[] { new { old = "", @new = "x" } } }, ToolErrorCodes.InvalidArguments, "empty");
            Fails("edit_script", new { path, edits = new[] { new { old = "hp", @new = "hp" } } }, ToolErrorCodes.InvalidArguments, "do not change");
            Fails("edit_script", new { path, edits = Array.Empty<object>() }, ToolErrorCodes.InvalidArguments, "empty");

            Assert.That(spaces.Hint, Does.Contain("spaces"));
            Assert.That(Files(Folder), Is.EqualTo(before));
        }

        [Test]
        public void Line_endings_and_the_byte_order_mark_of_the_file_stay()
        {
            var path = Folder + "/Crlf.cs";
            File.WriteAllText(Full(path), Health.Replace("\n", "\r\n"), new UTF8Encoding(true));
            AssetDatabase.ImportAsset(path);

            Ok("edit_script", new { path, edits = new[] { new { old = "hp = 1;\n    public", @new = "hp = 9;\n    private" } } }, out _);

            var bytes = File.ReadAllBytes(Full(path));
            var text = new UTF8Encoding(false).GetString(bytes, 3, bytes.Length - 3);
            Assert.That(bytes.Take(3), Is.EqualTo(new byte[] { 0xEF, 0xBB, 0xBF }));
            Assert.That(text, Is.EqualTo(Health.Replace("hp = 1;\n    public", "hp = 9;\n    private").Replace("\n", "\r\n")));
        }

        [Test]
        public void Edit_takes_only_text_that_decides_what_is_compiled()
        {
            var material = Folder + "/Wood.mat";
            AssetDatabase.CreateAsset(new Material(Shader.Find("Sprites/Default")), material);

            Fails("edit_script", new { path = material, edits = new[] { new { old = "a", @new = "b" } } }, ToolErrorCodes.InvalidArguments, "not a file that this tool changes");
            Fails("edit_script", new { path = Folder + "/None.cs", edits = new[] { new { old = "a", @new = "b" } } }, ToolErrorCodes.ObjectNotFound, "None.cs");
        }

        // ----- helpers -----

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(ScriptTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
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

        // Refused before the tool is queued.
        private void Denied(string tool, object args, string level)
        {
            var e = Assert.Throws<ToolException>(() => _bridge.Enqueue("r" + ++_number, tool, JObject.FromObject(args)));
            Assert.That(e.Code, Is.EqualTo(ToolErrorCodes.AccessDenied));
            Assert.That(e.Message, Does.Contain(level));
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

        private static List<string> Files(string folder)
        {
            return Directory.GetFiles(Full(folder), "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal)
                .Select(p => p.Substring(Full(folder).Length) + " = " + Convert.ToBase64String(File.ReadAllBytes(p))).ToList();
        }
    }
}
