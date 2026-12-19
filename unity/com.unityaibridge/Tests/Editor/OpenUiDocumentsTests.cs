using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// The document that the user has open in UI Builder. No test may let Unity import a file of a document with unsaved changes
    /// or delete an open one: the modal window would hang the run. So the state is given, or read from a document without a window.
    /// </summary>
    public class OpenUiDocumentsTests
    {
        private const string Folder = "Assets/AiBridgeOpenUiTests";
        private const string Menu = Folder + "/Menu.uxml";
        private const string Sheet = Folder + "/Menu.uss";
        private const string Part = Folder + "/Part.uxml";
        private const string Other = Folder + "/Other.uxml";
        private const string BuilderAssembly = "UnityEditor.UIBuilderModule";
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        private readonly List<Object> _made = new List<Object>();
        private Func<OpenUiDocuments.State> _source;
        private DispatcherHarness _bridge;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeOpenUiTests");
            File.WriteAllText(Sheet, ".a { color: red; }\n");
            File.WriteAllText(Part, Uxml("<ui:Label text=\"Part\"/>"));
            AssetDatabase.Refresh();
            File.WriteAllText(Menu, Uxml("<Style src=\"Menu.uss\"/><ui:Template name=\"Part\" src=\"Part.uxml\"/><ui:Instance template=\"Part\"/>"));
            File.WriteAllText(Other, Uxml("<ui:Label text=\"Other\"/>"));
            AssetDatabase.Refresh();
            var candidates = TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(UiToolkitTools) || m.DeclaringType == typeof(AssetEditTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
            _bridge = new DispatcherHarness("UnityAiBridge.tests.openui", candidates, Path.GetDirectoryName(Application.dataPath));
            _source = OpenUiDocuments.Source;
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            OpenUiDocuments.Source = _source;
            foreach (var made in _made.Where(m => m != null))
            {
                Object.DestroyImmediate(made);
            }

            _made.Clear();
            _bridge.Dispose();
            AssetDatabase.DeleteAsset(Folder);
        }

        [Test]
        public void Files_of_a_document_with_unsaved_changes_are_not_written_copied_moved_or_deleted()
        {
            var before = Files();
            Open(true);

            foreach (var path in new[] { Menu, Part })
            {
                Refused("write_ui_document", new { path, uxml = Uxml("") }, ToolErrorCodes.SceneDirty, path, "unsaved changes", "Nothing was changed");
                Refused("move_asset", new { asset = path, destination = Folder + "/Moved.uxml" }, ToolErrorCodes.SceneDirty, path);
                Refused("copy_asset", new { asset = path, destination = Folder + "/Copy.uxml" }, ToolErrorCodes.SceneDirty, path);
                Refused("delete_assets", new { assets = new[] { path }, force = true }, ToolErrorCodes.SceneDirty, path);
            }

            Refused("delete_assets", new { assets = new[] { Folder }, force = true }, ToolErrorCodes.SceneDirty, Folder);
            Refused("move_asset", new { asset = Folder, destination = "Assets/AiBridgeOpenUiMoved" }, ToolErrorCodes.SceneDirty, Folder);
            Refused("delete_assets", new { assets = new[] { Sheet }, force = true }, ToolErrorCodes.SceneDirty, Sheet);

            Assert.That(Files(), Is.EqualTo(before));
        }

        [Test]
        public void Style_sheet_of_the_open_document_is_not_written_under_another_document()
        {
            File.WriteAllText(Folder + "/Other.uss", ".b { color: red; }\n");
            AssetDatabase.Refresh();
            var state = Open(true);
            state.Files.Clear();
            state.Files.Add(Folder + "/Other.uss");
            var before = Files();

            Refused("write_ui_document", new { path = Other, uxml = Uxml(""), uss = ".b { color: blue; }\n" }, ToolErrorCodes.SceneDirty, "Other.uss");

            Assert.That(Files(), Is.EqualTo(before), "The document that could be written is not written either.");
            Assert.That(_bridge.Store.Files.GetChanges("r1"), Is.Empty, "No copy was made: it is refused before the first change.");
        }

        [Test]
        public void Undo_is_refused_while_its_file_has_unsaved_changes()
        {
            Assert.That(Call("write_ui_document", new { path = Menu, uxml = Uxml("<ui:Label text=\"New\"/>") }).Ok, Is.True);
            var written = Files();
            Open(true);

            var undo = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy);
            var error = Assert.Throws<ToolException>(() => undo.Revert("r1", false, false));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.SceneDirty));
            Assert.That(error.Message, Does.Contain(Menu).And.Contain("Nothing was undone"));
            Assert.That(Files(), Is.EqualTo(written));

            OpenUiDocuments.Source = () => null;
            Assert.That(undo.Revert("r1", false, false).Problems, Is.Null);
            AssetDatabase.Refresh();
            Assert.That(File.ReadAllText(Menu), Does.Contain("Template"));
        }

        [Test]
        public void Saved_document_is_written_but_not_deleted_because_Unity_asks_about_that_too()
        {
            Open(false);

            Assert.That(Call("write_ui_document", new { path = Other, uxml = Uxml("") }).Ok, Is.True, "Another file.");
            var written = Call("write_ui_document", new { path = Menu, uxml = Uxml("<ui:Label/>") });
            Assert.That(written.Ok, Is.True, written.Error?.Message);
            Refused("delete_assets", new { assets = new[] { Menu }, force = true }, ToolErrorCodes.AssetInUse, Menu, "UI Builder", "Nothing was deleted");
            Refused("delete_assets", new { assets = new[] { Part }, force = true }, ToolErrorCodes.AssetInUse, Part);
            Refused("delete_assets", new { assets = new[] { Folder }, force = true }, ToolErrorCodes.AssetInUse, "UI Builder");

            Assert.That(Call("delete_assets", new { assets = new[] { Other }, force = true }).Ok, Is.True);
            Assert.That(File.Exists(Menu) && File.Exists(Part), Is.True);
        }

        [Test]
        public void When_the_state_cannot_be_read_files_of_a_user_interface_are_refused_and_it_is_logged()
        {
            var before = Files();
            OpenUiDocuments.Source = () => throw new MissingMemberException("no class BuilderDocument");

            LogAssert.Expect(LogType.Warning, new Regex("UI Builder is open.*no class BuilderDocument"));
            Refused("write_ui_document", new { path = Menu, uxml = Uxml("") }, ToolErrorCodes.SceneDirty, "cannot be told", "no class BuilderDocument");
            LogAssert.Expect(LogType.Warning, new Regex("UI Builder is open"));
            Refused("delete_assets", new { assets = new[] { Folder }, force = true }, ToolErrorCodes.SceneDirty, "cannot be told");
            Assert.That(Files(), Is.EqualTo(before));

            var material = Folder + "/Wood.mat";
            AssetDatabase.CreateAsset(new Material(Shader.Find("Standard")), material);
            Assert.That(Call("delete_assets", new { assets = new[] { material } }).Ok, Is.True, "It has nothing to do with a user interface.");
        }

        /// <summary>The names that the check reads are real members of this version of Unity.</summary>
        [Test]
        public void State_is_read_from_the_document_of_UI_Builder_itself()
        {
            var document = NewBuilderDocument();

            var state = OpenUiDocuments.Describe(document);
            Assert.That(state.Unsaved, Is.False);

            Set(document, "hasUnsavedChanges", true);
            state = OpenUiDocuments.Describe(document);
            Set(document, "hasUnsavedChanges", false);

            Assert.That(state.Unsaved, Is.True);
            Assert.That(state.Documents, Is.EquivalentTo(new[] { Menu, Part }));
            Assert.That(state.Files, Is.SupersetOf(new[] { Menu, Part, Sheet }));
            Assert.That(state.Files, Does.Not.Contain(Other));
        }

        [Test]
        public void Window_that_is_open_is_seen_with_its_document()
        {
            var assembly = Type.GetType("Unity.UI.Builder.BuilderDocument, " + BuilderAssembly, true).Assembly;
            // Whatever goes wrong here, Unity must not ask.
            var dialogs = assembly.GetType("Unity.UI.Builder.BuilderDialogsUtility", true).GetProperty("preventDialogsFromOpening", Any)!;
            dialogs.SetValue(null, true);
            var type = assembly.GetType("Unity.UI.Builder.Builder", true);
            var window = (EditorWindow)ScriptableObject.CreateInstance(type);
            object document = null;
            try
            {
                window.Show();
                document = type.GetProperty("document", Any)!.GetValue(window);
                _made.Add((Object)document);
                type.GetMethod("LoadDocument", new[] { typeof(VisualTreeAsset), typeof(bool) })!
                    .Invoke(window, new object[] { AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(Menu), true });

                Refused("delete_assets", new { assets = new[] { Menu }, force = true }, ToolErrorCodes.AssetInUse, "UI Builder");
                Set(document, "hasUnsavedChanges", true);
                Refused("write_ui_document", new { path = Menu, uxml = Uxml("") }, ToolErrorCodes.SceneDirty, "unsaved changes");
                Assert.That(Call("write_ui_document", new { path = Other, uxml = Uxml("") }).Ok, Is.True);
            }
            finally
            {
                if (document != null)
                {
                    Set(document, "hasUnsavedChanges", false);
                }

                window.Close();
                dialogs.SetValue(null, false);
            }

            Assert.That(OpenUiDocuments.Source(), Is.Null);
        }

        [Test]
        public void Nothing_stands_in_the_way_when_the_window_is_closed()
        {
            Assume.That(Resources.FindObjectsOfTypeAll<EditorWindow>().Any(w => w.GetType().Namespace == "Unity.UI.Builder"), Is.False);

            Assert.That(OpenUiDocuments.Source(), Is.Null);
        }

        // ----- helpers -----

        private OpenUiDocuments.State Open(bool unsaved)
        {
            var state = new OpenUiDocuments.State { Unsaved = unsaved };
            state.Documents.UnionWith(new[] { Menu, Part });
            state.Files.UnionWith(new[] { Menu, Part, Sheet });
            OpenUiDocuments.Source = () => state;
            return state;
        }

        // Without a window, so that nothing reacts to it.
        private ScriptableObject NewBuilderDocument()
        {
            var type = Type.GetType("Unity.UI.Builder.BuilderDocument, " + BuilderAssembly, true);
            var document = ScriptableObject.CreateInstance(type);
            document.hideFlags = HideFlags.HideAndDontSave;
            _made.Add(document);
            type.GetProperty("activeOpenUXMLFile", Any)!.GetValue(document);
            var open = ((IEnumerable)type.GetProperty("openUXMLFiles", Any)!.GetValue(document)).Cast<object>().First();
            open.GetType().GetField("m_VisualTreeAsset", Any)!.SetValue(open, AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(Menu));
            open.GetType().GetField("m_OpenendVisualTreeAssetOldPath", Any)!.SetValue(open, Menu);
            var sheetType = type.Assembly.GetType("Unity.UI.Builder.BuilderDocumentOpenUSS", true);
            var sheet = Activator.CreateInstance(sheetType);
            sheetType.GetMethod("Set", Any)!.Invoke(sheet, new object[] { AssetDatabase.LoadAssetAtPath<StyleSheet>(Sheet), Sheet, false });
            ((IList)open.GetType().GetProperty("openUSSFiles", Any)!.GetValue(open)).Add(sheet);
            return document;
        }

        private static void Set(object owner, string name, object value)
        {
            owner.GetType().GetProperty(name, Any)!.SetValue(owner, value);
        }

        private static string Uxml(string body)
        {
            return "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">" + body + "</ui:UXML>\n";
        }

        private ResultMessage Call(string tool, object args)
        {
            _bridge.Enqueue("r" + ++_number, tool, JObject.FromObject(args));
            _bridge.Update(3);
            return _bridge.Results.Last();
        }

        private void Refused(string tool, object args, string code, params string[] parts)
        {
            var result = Call(tool, args);
            Assert.That(result.RequestId, Is.EqualTo("r" + _number), "No answer.");
            Assert.That(result.Ok, Is.False, $"{tool} {JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            foreach (var part in parts)
            {
                Assert.That(result.Error.Message, Does.Contain(part));
            }
        }

        private static List<string> Files()
        {
            return Directory.GetFiles(Folder, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal)
                .Select(p => p + " = " + Convert.ToBase64String(File.ReadAllBytes(p))).ToList();
        }
    }
}
