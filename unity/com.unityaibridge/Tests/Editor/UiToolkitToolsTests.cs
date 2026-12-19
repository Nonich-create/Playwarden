using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>What a UI Toolkit screen needs from the bridge, through the real dispatcher: files, import errors, undo.</summary>
    public class UiToolkitToolsTests
    {
        internal const string Folder = "Assets/AiBridgeUiToolkitTests";
        internal const string DefaultFolder = "Assets/UI Toolkit";
        private const string PrefsKey = "UnityAiBridge.tests.uitoolkit";

        private const string Body = "    <ui:Label name=\"title\" text=\"Main menu\" class=\"title\"/>\n    <ui:Button name=\"play\" text=\"Play\"/>";
        private const string Style = ".title { color: rgb(255, 0, 0); font-size: 32px; }\n";

        private DispatcherHarness _bridge;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            // Unity writes its default theme here by itself; a test must see the project without it.
            AssetDatabase.DeleteAsset(DefaultFolder);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeUiToolkitTests");
            Undo.ClearAll();
            _bridge = new DispatcherHarness(PrefsKey, Candidates(), ProjectRoot());
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            LogAssert.ignoreFailingMessages = false;
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.DeleteAsset(DefaultFolder);
            Undo.ClearAll();
        }

        [Test]
        public void Tools_have_their_levels_and_work_in_edit_mode_only()
        {
            var tools = Candidates().Select(c => c.Item2).ToDictionary(t => t.Name);

            Assert.That(tools.Keys, Is.EquivalentTo(new[] { "write_ui_document", "create_panel_settings", "add_ui_document" }));
            Assert.That(tools["write_ui_document"].Access, Is.EqualTo(AccessLevel.AssetWrite));
            Assert.That(tools["create_panel_settings"].Access, Is.EqualTo(AccessLevel.AssetWrite));
            Assert.That(tools["add_ui_document"].Access, Is.EqualTo(AccessLevel.SceneWrite));
            foreach (var tool in tools.Values)
            {
                Assert.That(tool.Modes, Is.EqualTo(ToolModes.Edit), tool.Name);
                Assert.That(tool.Category, Is.EqualTo("UI"), tool.Name);
            }
        }

        // ----- write_ui_document -----

        [Test]
        public void Document_and_style_sheet_are_imported_and_removed_by_the_undo()
        {
            var uxml = Uxml(Body);

            var id = Ok("write_ui_document", new { path = Folder + "/Menu.uxml", uxml, uss = Style }, out var data);

            Assert.That((string)data["uxml"]["path"], Is.EqualTo(Folder + "/Menu.uxml"));
            Assert.That((string)data["uxml"]["type"], Is.EqualTo("VisualTreeAsset"));
            Assert.That((string)data["uss"]["path"], Is.EqualTo(Folder + "/Menu.uss"));
            Assert.That((string)data["uss"]["type"], Is.EqualTo("StyleSheet"));
            Assert.That((bool)data["uxmlCreated"], Is.True);
            Assert.That((bool)data["ussCreated"], Is.True);
            Assert.That(data["warnings"], Is.Null, "A clean document has no warnings.");
            Assert.That(File.ReadAllText(Full(Folder + "/Menu.uxml")), Is.EqualTo(uxml));
            Assert.That(File.ReadAllBytes(Full(Folder + "/Menu.uxml")).Take(3), Is.Not.EqualTo(new byte[] { 0xEF, 0xBB, 0xBF }), "No byte order mark.");
            var tree = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(Folder + "/Menu.uxml").Instantiate();
            Assert.That(tree.Q<Label>("title").text, Is.EqualTo("Main menu"));
            Assert.That(tree.Q<Button>("play").text, Is.EqualTo("Play"));
            Assert.That(tree.styleSheets.count + tree.Children().First().styleSheets.count, Is.EqualTo(1), "The document uses the style sheet.");

            Revert(id);

            Assert.That(Files(Folder), Is.Empty);
            Assert.That(AssetDatabase.AssetPathExists(Folder + "/Menu.uxml"), Is.False);
        }

        [Test]
        public void Style_sheet_alone_is_kept_when_none_is_given_again()
        {
            Ok("write_ui_document", new { path = Folder + "/Menu.uxml", uxml = Uxml(Body), uss = Style }, out _);

            Ok("write_ui_document", new { path = Folder + "/Menu.uxml", uxml = Uxml(Body + "\n    <ui:Label text=\"More\"/>") }, out var data);

            Assert.That(data["uss"], Is.Null);
            Assert.That(File.ReadAllText(Full(Folder + "/Menu.uss")), Is.EqualTo(Style));
        }

        [Test]
        public void New_document_that_is_not_well_formed_leaves_no_files_and_names_the_line()
        {
            ImporterErrorsAreExpected();
            var broken = Uxml("    <ui:Label name=\"title\">");

            var message = Fails("write_ui_document", new { path = Folder + "/Menu.uxml", uxml = broken, uss = Style }, ToolErrorCodes.UxmlInvalid, Folder + "/Menu.uxml line 4", "Invalid XML");

            Assert.That(message, Does.Contain("as they were"));
            Assert.That(Files(Folder), Is.Empty, "Neither the files nor their .meta files.");
            Assert.That(AssetDatabase.AssetPathExists(Folder + "/Menu.uxml"), Is.False);
            Assert.That(AssetDatabase.AssetPathExists(Folder + "/Menu.uss"), Is.False);
        }

        [Test]
        public void Importer_errors_of_other_kinds_fail_too_each_with_its_line()
        {
            ImporterErrorsAreExpected();
            Fails("write_ui_document", new { path = Folder + "/Menu.uxml", uxml = Uxml(Body, "nothere.uss") }, ToolErrorCodes.UxmlInvalid, "Menu.uxml line 2", "nothere.uss");

            Fails("write_ui_document", new { path = Folder + "/Menu.uxml", uxml = "<ui:Label xmlns:ui=\"UnityEngine.UIElements\"/>" }, ToolErrorCodes.UxmlInvalid, "Menu.uxml line 1", "'UXML'");

            Fails("write_ui_document", new { path = Folder + "/Menu.uxml", uxml = "this is not xml" }, ToolErrorCodes.UxmlInvalid, "Menu.uxml line 1");

            Assert.That(Files(Folder), Is.Empty);
        }

        [Test]
        public void Unknown_property_of_a_style_sheet_is_a_warning_with_its_line_and_the_files_stay()
        {
            Ok("write_ui_document", new { path = Folder + "/Menu.uxml", uxml = Uxml(Body), uss = ".title {\n  colr: red;\n  color: blue;\n}\n" }, out var data);

            var warnings = data["warnings"].Select(w => (string)w).ToList();
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0], Does.Contain(Folder + "/Menu.uss line 2").And.Contain("Unknown property 'colr'"));
            Assert.That((string)data["note"], Does.Contain("written"));
            Assert.That(File.Exists(Full(Folder + "/Menu.uss")), Is.True);
            Assert.That(AssetDatabase.LoadAssetAtPath<StyleSheet>(Folder + "/Menu.uss"), Is.Not.Null);
        }

        [Test]
        public void Elements_that_Unity_does_not_know_and_a_style_sheet_that_nothing_uses_are_warned_about()
        {
            var uxml = "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n    <ui:Div/>\n    <Label text=\"No prefix\"/>\n    <ui:Label text=\"Fine\"/>\n</ui:UXML>";

            Ok("write_ui_document", new { path = Folder + "/Menu.uxml", uxml, uss = Style }, out var data);

            var warnings = data["warnings"].Select(w => (string)w).ToList();
            Assert.That(warnings, Has.Count.EqualTo(3), string.Join("\n", warnings));
            Assert.That(warnings, Has.Some.Contain("Line 2").And.Contain("<Div>").And.Contain("no class UnityEngine.UIElements.Div"));
            Assert.That(warnings, Has.Some.Contain("Line 3").And.Contain("<Label> has no namespace"));
            Assert.That(warnings, Has.Some.Contain("no <Style src=\"Menu.uss\"/>"));
        }

        [Test]
        public void Document_that_is_replaced_comes_back_with_its_guid_by_the_undo()
        {
            Ok("write_ui_document", new { path = Folder + "/Menu.uxml", uxml = Uxml(Body), uss = Style }, out _);
            var guid = Guid(Folder + "/Menu.uxml");
            var before = Files(Folder);
            var second = Uxml(Body + "\n    <ui:Label text=\"Second\"/>");

            var id = Ok("write_ui_document", new { path = Folder + "/Menu.uxml", uxml = second, uss = ".title { color: blue; }\n" }, out var data);

            Assert.That((bool)data["uxmlCreated"], Is.False);
            Assert.That((bool)data["ussCreated"], Is.False);
            Assert.That(Guid(Folder + "/Menu.uxml"), Is.EqualTo(guid), "The same asset, so what refers to it still does.");
            Assert.That(File.ReadAllText(Full(Folder + "/Menu.uxml")), Is.EqualTo(second));

            Revert(id);

            Assert.That(Files(Folder), Is.EqualTo(before));
            Assert.That(Guid(Folder + "/Menu.uxml"), Is.EqualTo(guid));
        }

        [Test]
        public void Replacement_that_fails_to_import_brings_the_old_files_back()
        {
            Ok("write_ui_document", new { path = Folder + "/Menu.uxml", uxml = Uxml(Body), uss = Style }, out _);
            var guid = Guid(Folder + "/Menu.uxml");
            var before = Files(Folder);

            ImporterErrorsAreExpected();
            Fails("write_ui_document", new { path = Folder + "/Menu.uxml", uxml = Uxml("    <ui:Label>"), uss = ".title { color: blue; }\n" }, ToolErrorCodes.UxmlInvalid, "line");

            Assert.That(Files(Folder), Is.EqualTo(before), "The document and the style sheet, both as they were.");
            Assert.That(Guid(Folder + "/Menu.uxml"), Is.EqualTo(guid));
            Assert.That(AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(Folder + "/Menu.uxml"), Is.Not.Null);
            Assert.That(AssetDatabase.LoadAssetAtPath<StyleSheet>(Folder + "/Menu.uss"), Is.Not.Null);
            Assert.That(AssetImporter.GetImportLog(Folder + "/Menu.uxml")?.logEntries ?? Array.Empty<ImportLog.ImportLogEntry>(), Is.Empty, "Imported again without the error.");
        }

        [Test]
        public void Style_sheet_that_cannot_be_read_fails_too_and_the_old_one_stays()
        {
            Ok("write_ui_document", new { path = Folder + "/Menu.uxml", uxml = Uxml(Body), uss = Style }, out _);
            var before = Files(Folder);
            ImporterErrorsAreExpected();

            var message = Fails("write_ui_document", new { path = Folder + "/Menu.uxml", uxml = Uxml(Body + "\n<ui:Label/>"), uss = "{ color: red; }\n" }, ToolErrorCodes.UxmlInvalid, "Menu.uss line 1");

            Assert.That(message, Does.Contain("no selector"));
            Assert.That(Files(Folder), Is.EqualTo(before));
            Assert.That(AssetDatabase.LoadAssetAtPath<StyleSheet>(Folder + "/Menu.uss"), Is.Not.Null);
        }

        [Test]
        public void Wrong_arguments_are_refused_and_nothing_is_changed()
        {
            var good = Uxml(Body);
            Fails("write_ui_document", new { path = Folder + "/Menu.uss", uxml = good }, ToolErrorCodes.InvalidArguments, ".uxml");
            Fails("write_ui_document", new { path = Folder + "/None/Menu.uxml", uxml = good }, ToolErrorCodes.InvalidArguments, "does not exist");
            Fails("write_ui_document", new { path = "Library/Menu.uxml", uxml = good }, ToolErrorCodes.InvalidArguments, "not a path in the project");
            Fails("write_ui_document", new { path = Folder + "/Menu.uxml", uxml = "  " }, ToolErrorCodes.InvalidArguments, "empty");
            Fails("write_ui_document", new { path = "Packages/com.unity.ugui/Menu.uxml", uxml = good }, ToolErrorCodes.InvalidArguments, "installed from another place");
            Directory.CreateDirectory(Full(Folder + "/Menu.uss"));
            AssetDatabase.Refresh();
            Fails("write_ui_document", new { path = Folder + "/Menu.uxml", uxml = good, uss = Style }, ToolErrorCodes.AssetExists, "Menu.uss");

            Assert.That(File.Exists(Full(Folder + "/Menu.uxml")), Is.False);
            Assert.That(_bridge.Store.Files.GetChanges("r6"), Is.Empty);
        }

        [Test]
        public void Read_only_document_is_refused_before_anything_is_written()
        {
            Ok("write_ui_document", new { path = Folder + "/Menu.uxml", uxml = Uxml(Body, null) }, out _);
            var full = Full(Folder + "/Menu.uxml");
            File.SetAttributes(full, FileAttributes.ReadOnly);
            try
            {
                Fails("write_ui_document", new { path = Folder + "/Menu.uxml", uxml = Uxml(Body + "\n<ui:Label/>", null) }, ToolErrorCodes.ToolFailed, "read-only");

                Assert.That(File.ReadAllText(full), Is.EqualTo(Uxml(Body, null)));
            }
            finally
            {
                File.SetAttributes(full, FileAttributes.Normal);
            }
        }

        [Test]
        public void Writing_needs_the_asset_level()
        {
            _bridge.Policy.SetLevel(AccessLevel.AssetWrite, false);

            // The invoker refuses the call before it is queued.
            var write = Assert.Throws<ToolException>(() => Call("write_ui_document", new { path = Folder + "/Menu.uxml", uxml = Uxml(Body) }));
            var create = Assert.Throws<ToolException>(() => Call("create_panel_settings", new { path = Folder + "/Panel.asset" }));

            Assert.That(write.Code, Is.EqualTo(ToolErrorCodes.AccessDenied));
            Assert.That(create.Message, Does.Contain("AssetWrite"));

            Assert.That(Files(Folder), Is.Empty);
        }

        // ----- create_panel_settings -----

        [Test]
        public void Panel_settings_scale_with_the_screen_and_have_the_default_theme_that_the_undo_removes()
        {
            Assert.That(AssetDatabase.IsValidFolder(DefaultFolder), Is.False);

            var id = Ok("create_panel_settings", new { path = Folder + "/Panel.asset" }, out var data);

            var settings = AssetDatabase.LoadAssetAtPath<PanelSettings>(Folder + "/Panel.asset");
            Assert.That(settings.scaleMode, Is.EqualTo(PanelScaleMode.ScaleWithScreenSize));
            Assert.That(settings.referenceResolution, Is.EqualTo(new Vector2Int(1920, 1080)));
            Assert.That(settings.screenMatchMode, Is.EqualTo(PanelScreenMatchMode.MatchWidthOrHeight));
            Assert.That(settings.match, Is.EqualTo(0.5f));
            Assert.That((int)data["referenceResolution"]["width"], Is.EqualTo(1920));
            var theme = (string)data["theme"];
            Assert.That(theme, Is.EqualTo(DefaultFolder + "/UnityThemes/UnityDefaultRuntimeTheme.tss"));
            Assert.That(AssetDatabase.LoadAssetAtPath<ThemeStyleSheet>(theme), Is.Not.Null, "Without a theme nothing is drawn well.");
            Assert.That(settings.themeStyleSheet, Is.SameAs(AssetDatabase.LoadAssetAtPath<ThemeStyleSheet>(theme)));
            Assert.That(data["created"].Select(c => (string)c), Does.Contain(theme).And.Contain(DefaultFolder));

            Revert(id);

            Assert.That(AssetDatabase.AssetPathExists(Folder + "/Panel.asset"), Is.False);
            Assert.That(AssetDatabase.IsValidFolder(DefaultFolder), Is.False, "What Unity wrote with it is removed too.");
        }

        [Test]
        public void Second_panel_settings_use_the_theme_that_is_there_and_take_the_size_that_is_given()
        {
            Ok("create_panel_settings", new { path = Folder + "/A.asset" }, out var first);

            var id = Ok("create_panel_settings", new { path = Folder + "/B.asset", referenceResolution = new { x = 1080, y = 2400 }, match = 1 }, out var data);

            var settings = AssetDatabase.LoadAssetAtPath<PanelSettings>(Folder + "/B.asset");
            Assert.That(settings.referenceResolution, Is.EqualTo(new Vector2Int(1080, 2400)));
            Assert.That(settings.match, Is.EqualTo(1f));
            Assert.That((string)data["theme"], Is.EqualTo((string)first["theme"]));
            Assert.That(data["created"], Is.Null, "The theme was there.");

            Revert(id);

            Assert.That(AssetDatabase.LoadAssetAtPath<ThemeStyleSheet>((string)first["theme"]), Is.Not.Null);
            Assert.That(AssetDatabase.AssetPathExists(Folder + "/B.asset"), Is.False);
            Assert.That(AssetDatabase.AssetPathExists(Folder + "/A.asset"), Is.True);
        }

        [Test]
        public void Panel_settings_with_wrong_arguments_are_refused()
        {
            Fails("create_panel_settings", new { path = Folder + "/Panel.asset", referenceResolution = new { x = 0, y = 1080 } }, ToolErrorCodes.InvalidArguments, "whole pixels");
            Fails("create_panel_settings", new { path = Folder + "/Panel.asset", referenceResolution = new { x = 1920.5, y = 1080 } }, ToolErrorCodes.InvalidArguments, "whole pixels");
            Fails("create_panel_settings", new { path = Folder + "/Panel.asset", referenceResolution = new { x = 20000, y = 1080 } }, ToolErrorCodes.InvalidArguments, "16384");
            Fails("create_panel_settings", new { path = Folder + "/Panel.asset", match = 2 }, ToolErrorCodes.InvalidArguments, "'match'");
            Fails("create_panel_settings", new { path = Folder + "/Panel.mat" }, ToolErrorCodes.InvalidArguments, ".asset");
            Fails("create_panel_settings", new { path = Folder + "/None/Panel.asset" }, ToolErrorCodes.InvalidArguments, "does not exist");
            Ok("create_panel_settings", new { path = Folder + "/Panel.asset" }, out _);
            Fails("create_panel_settings", new { path = Folder + "/Panel.asset" }, ToolErrorCodes.AssetExists, "already exists");
        }

        // ----- add_ui_document -----

        [Test]
        public void Document_is_put_on_an_object_with_its_panel_and_the_undo_takes_it_away()
        {
            Document("Menu");
            Ok("create_panel_settings", new { path = Folder + "/Panel.asset" }, out _);
            var screen = new GameObject("Screen");

            var id = Ok("add_ui_document", new { target = "/Screen", uxml = Folder + "/Menu.uxml", panelSettings = Folder + "/Panel.asset" }, out var data);

            var component = screen.GetComponent<UIDocument>();
            Assert.That(component, Is.Not.Null);
            Assert.That(component.visualTreeAsset, Is.SameAs(AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(Folder + "/Menu.uxml")));
            Assert.That(component.panelSettings, Is.SameAs(AssetDatabase.LoadAssetAtPath<PanelSettings>(Folder + "/Panel.asset")));
            Assert.That((bool)data["replaced"], Is.False);
            Assert.That((bool)data["panelSettingsCreated"], Is.False);
            Assert.That((string)data["panelSettings"], Is.EqualTo(Folder + "/Panel.asset"));
            Assert.That((string)data["document"]["type"], Is.EqualTo(typeof(UIDocument).FullName));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.True);

            Revert(id);

            Assert.That(screen.GetComponent<UIDocument>(), Is.Null);
        }

        [Test]
        public void Without_panel_settings_the_default_ones_are_made_and_the_undo_removes_them_with_the_theme()
        {
            Document("Menu");
            var screen = new GameObject("Screen");

            var id = Ok("add_ui_document", new { target = "/Screen", uxml = Folder + "/Menu.uxml" }, out var data);

            Assert.That((bool)data["panelSettingsCreated"], Is.True);
            Assert.That((string)data["panelSettings"], Is.EqualTo(DefaultFolder + "/PanelSettings.asset"));
            var settings = screen.GetComponent<UIDocument>().panelSettings;
            Assert.That(settings, Is.Not.Null);
            Assert.That(settings.referenceResolution, Is.EqualTo(new Vector2Int(1920, 1080)));
            Assert.That(settings.themeStyleSheet, Is.Not.Null);
            Assert.That(AssetDatabase.GetAssetPath(settings.themeStyleSheet), Does.StartWith(DefaultFolder + "/UnityThemes/"));

            Revert(id);

            Assert.That(screen.GetComponent<UIDocument>(), Is.Null);
            Assert.That(AssetDatabase.IsValidFolder(DefaultFolder), Is.False);
        }

        [Test]
        public void Making_default_panel_settings_needs_the_asset_level_and_changes_nothing_without_it()
        {
            Document("Menu");
            var screen = new GameObject("Screen");
            _bridge.Policy.SetLevel(AccessLevel.AssetWrite, false);

            Fails("add_ui_document", new { target = "/Screen", uxml = Folder + "/Menu.uxml" }, ToolErrorCodes.AccessDenied, "AssetWrite");

            Assert.That(screen.GetComponent<UIDocument>(), Is.Null);
            Assert.That(AssetDatabase.IsValidFolder(DefaultFolder), Is.False);
        }

        [Test]
        public void The_only_panel_settings_of_the_project_are_used_and_several_are_refused()
        {
            Document("Menu");
            Ok("create_panel_settings", new { path = Folder + "/A.asset" }, out _);
            var screen = new GameObject("Screen");

            Ok("add_ui_document", new { target = "/Screen", uxml = Folder + "/Menu.uxml" }, out var data);

            Assert.That((bool)data["panelSettingsCreated"], Is.False);
            Assert.That((string)data["panelSettings"], Is.EqualTo(Folder + "/A.asset"));
            Assert.That(AssetDatabase.IsValidFolder(DefaultFolder + "/PanelSettings.asset"), Is.False);

            Ok("create_panel_settings", new { path = Folder + "/B.asset" }, out _);
            var other = new GameObject("Other");
            Fails("add_ui_document", new { target = "/Other", uxml = Folder + "/Menu.uxml" }, ToolErrorCodes.AmbiguousObject, "2 PanelSettings", "A.asset", "B.asset");
            Assert.That(other.GetComponent<UIDocument>(), Is.Null);
        }

        [Test]
        public void Object_that_has_a_document_gets_the_new_one_in_the_same_component()
        {
            Document("Menu");
            Document("Other");
            Ok("create_panel_settings", new { path = Folder + "/Panel.asset" }, out _);
            var screen = new GameObject("Screen");
            Ok("add_ui_document", new { target = "/Screen", uxml = Folder + "/Menu.uxml", panelSettings = Folder + "/Panel.asset" }, out _);

            var id = Ok("add_ui_document", new { target = "/Screen", uxml = Folder + "/Other.uxml" }, out var data);

            Assert.That((bool)data["replaced"], Is.True);
            Assert.That(screen.GetComponents<UIDocument>(), Has.Length.EqualTo(1));
            Assert.That(screen.GetComponent<UIDocument>().visualTreeAsset, Is.SameAs(AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(Folder + "/Other.uxml")));
            Assert.That(screen.GetComponent<UIDocument>().panelSettings, Is.SameAs(AssetDatabase.LoadAssetAtPath<PanelSettings>(Folder + "/Panel.asset")), "Its panel stays.");

            Revert(id);

            Assert.That(screen.GetComponent<UIDocument>().visualTreeAsset, Is.SameAs(AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(Folder + "/Menu.uxml")));
        }

        [Test]
        public void Document_is_put_on_an_object_of_a_prefab_file_too()
        {
            Document("Menu");
            Ok("create_panel_settings", new { path = Folder + "/Panel.asset" }, out _);
            var hud = new GameObject("Hud");
            PrefabUtility.SaveAsPrefabAsset(hud, Folder + "/Hud.prefab");
            Object.DestroyImmediate(hud);

            var id = Ok("add_ui_document", new { target = Folder + "/Hud.prefab#/Hud", uxml = Folder + "/Menu.uxml", panelSettings = Folder + "/Panel.asset" }, out _);

            var saved = AssetDatabase.LoadAssetAtPath<GameObject>(Folder + "/Hud.prefab").GetComponent<UIDocument>();
            Assert.That(saved, Is.Not.Null);
            Assert.That(saved.visualTreeAsset, Is.Not.Null);
            Assert.That(saved.panelSettings, Is.Not.Null);

            Revert(id);

            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(Folder + "/Hud.prefab").GetComponent<UIDocument>(), Is.Null);
        }

        [Test]
        public void Things_that_are_not_documents_or_panels_are_refused()
        {
            Document("Menu");
            var material = Folder + "/Wood.mat";
            AssetDatabase.CreateAsset(new Material(Shader.Find("Sprites/Default")), material);
            var screen = new GameObject("Screen");

            Fails("add_ui_document", new { target = "/Screen", uxml = material }, ToolErrorCodes.InvalidArguments, "is a Material, not a UXML document");
            Fails("add_ui_document", new { target = "/Screen", uxml = Folder + "/Menu.uxml", panelSettings = material }, ToolErrorCodes.InvalidArguments, "is a Material, not a PanelSettings");
            Fails("add_ui_document", new { target = material, uxml = Folder + "/Menu.uxml" }, ToolErrorCodes.InvalidArguments, "Material, not a game object");
            Fails("add_ui_document", new { target = "/Nowhere", uxml = Folder + "/Menu.uxml" }, ToolErrorCodes.ObjectNotFound, "Nowhere");
            Fails("add_ui_document", new { target = "/Screen", uxml = Folder + "/None.uxml" }, ToolErrorCodes.ObjectNotFound, "None.uxml");

            Assert.That(screen.GetComponent<UIDocument>(), Is.Null);
            Assert.That(AssetDatabase.IsValidFolder(DefaultFolder), Is.False);
        }

        [Test]
        public void Document_that_was_imported_with_errors_is_not_put_on_an_object()
        {
            ImporterErrorsAreExpected();
            File.WriteAllText(Full(Folder + "/Broken.uxml"), "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n<ui:Label>\n</ui:UXML>");
            AssetDatabase.ImportAsset(Folder + "/Broken.uxml", ImportAssetOptions.ForceSynchronousImport);
            var screen = new GameObject("Screen");

            Fails("add_ui_document", new { target = "/Screen", uxml = Folder + "/Broken.uxml" }, ToolErrorCodes.InvalidArguments, "with errors");

            Assert.That(screen.GetComponent<UIDocument>(), Is.Null);
        }

        // ----- what the importers say, in words -----

        [Test]
        public void Messages_of_the_importers_are_brought_to_one_line_with_the_place()
        {
            const string asset = "Assets/A/Menu.uxml";
            var xml = ImportProblems.Parse(
                asset, "", 0,
                ": Syntax - Xml is not valid, exception during parsing: System.Xml.XmlException: The 'ui:Label' start tag on line 2 position 2 does not match the end tag of 'ui:UXML'. Line 3, position 3.\n  at System.Xml.XmlTextReaderImpl.Throw (System.Exception e) [0x00027] in <427>:0 \n  at X.Y () [0x0] in <1>:0 ",
                true);
            Assert.That(xml.ToString(), Is.EqualTo(asset + " line 3: Invalid XML: The 'ui:Label' start tag on line 2 position 2 does not match the end tag of 'ui:UXML'. Line 3, position 3."));
            Assert.That(xml.IsError, Is.True);

            var missing = ImportProblems.Parse(asset, "", 0, " (2,2): Semantic - The specified URI does not exist in the current project : Assets/A/nothere.uss", true);
            Assert.That(missing.ToString(), Is.EqualTo(asset + " line 2: The specified URI does not exist in the current project : Assets/A/nothere.uss"));

            var style = ImportProblems.Parse(
                "Assets/A/Menu.uss", "Assets/A/Menu.uss", 2,
                "Assets/A/Menu.uss (line 2): warning: Unknown property 'colr' (did you mean 'color'?)\n    colr: red", false);
            Assert.That(style.ToString(), Is.EqualTo("Assets/A/Menu.uss line 2: Unknown property 'colr' (did you mean 'color'?) [colr: red]"));
            Assert.That(style.IsError, Is.False);

            var named = ImportProblems.Parse(asset, "", 0, "Assets/A/Other.uss (line 7): error: Internal import error: Index was out of range.\nParameter name: index\n  at X.Y ()", true);
            Assert.That(named.ToString(), Is.EqualTo("Assets/A/Other.uss line 7: Internal import error: Index was out of range."));

            var column = ImportProblems.Parse(asset, "", 0, "Assets/A/Menu.uss (line 1, column 1): error: USS parsing error: InvalidBlockStart : Invalid block start.", true);
            Assert.That(column.ToString(), Is.EqualTo("Assets/A/Menu.uss line 1: USS parsing error: InvalidBlockStart : Invalid block start."));

            Assert.That(ImportProblems.Parse(asset, "", 0, "no place at all", true).ToString(), Is.EqualTo(asset + ": no place at all"));
        }

        [Test]
        public void Scan_of_a_document_finds_what_Unity_would_only_show_as_Unknown_type()
        {
            var uxml = "<UXML xmlns=\"UnityEngine.UIElements\" xmlns:g=\"Game\">\n<Label/>\n<Template src=\"a.uxml\" name=\"t\"/>\n<g:Bar/>\n<g:Bar/>\n<Style src=\"/Assets/a.uss?x=1\"/></UXML>";

            var found = UxmlScan.Check(uxml, "A.uss");

            Assert.That(found, Has.Count.EqualTo(1), string.Join("\n", found));
            Assert.That(found[0], Does.StartWith("Line 4:").And.Contain("Game.Bar"), "Once for each class.");
            Assert.That(UxmlScan.Check("not xml", null), Is.Empty, "The importer reports that.");
        }

        [Test]
        public void Bindings_and_names_from_attributes_are_not_doubted_because_Unity_builds_them()
        {
            var uxml = "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\" xmlns:t=\"UnityAiBridge.Editor.Tests\">\n"
                       + "<ui:Label name=\"bound\"><Bindings><ui:DataBinding property=\"text\" data-source-path=\"name\" binding-mode=\"ToTarget\"/></Bindings></ui:Label>\n"
                       + "<t:bridge-gauge name=\"gauge\"><ranges><t:UiScanRange from=\"1\"/><t:UiScanRange from=\"2\"/></ranges></t:bridge-gauge>\n"
                       + "</ui:UXML>";

            Ok("write_ui_document", new { path = Folder + "/Menu.uxml", uxml }, out var data);

            Assert.That(data["warnings"], Is.Null, data["warnings"]?.ToString());
            var tree = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(Folder + "/Menu.uxml").Instantiate();
            Assert.That(tree.Q<Label>("bound").GetBinding("text"), Is.InstanceOf<DataBinding>(), "The binding is real.");
            Assert.That(tree.Q<UiScanGauge>("gauge").Ranges.Select(r => r.From), Is.EqualTo(new[] { 1, 2 }));

            // The same names where no field has them: Unity shows 'Unknown type' there.
            var wrong = UxmlScan.Check(uxml.Replace("ui:Label", "ui:Bindings").Replace("<ranges>", "<range>").Replace("</ranges>", "</range>"), null);
            Assert.That(wrong, Has.Some.Contain("UnityEngine.UIElements.Bindings").And.Contain("Line 2"));
            Assert.That(wrong, Has.Some.Contain("<range>").And.Contain("Line 3"));
        }

        // ----- helpers -----

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(UiToolkitTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private static string Uxml(string body, string style = "Menu.uss")
        {
            return "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n" + (style != null ? $"    <Style src=\"{style}\"/>\n" : "") + body + "\n</ui:UXML>\n";
        }

        // Unity logs an error for every import of a document that it cannot read: how many times, depends on the files that refer to it.
        private static void ImporterErrorsAreExpected()
        {
            LogAssert.ignoreFailingMessages = true;
        }

        // A valid document with the name, to put on an object.
        private void Document(string name)
        {
            Ok("write_ui_document", new { path = $"{Folder}/{name}.uxml", uxml = Uxml(Body, name + ".uss"), uss = Style }, out _);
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
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            data = result.Data;
            return result.RequestId;
        }

        private string Fails(string tool, object args, string code, params string[] parts)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.False, $"{tool} {JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            foreach (var part in parts)
            {
                Assert.That(result.Error.Message, Does.Contain(part));
            }

            return result.Error.Message;
        }

        // As undo_operation does it.
        private void Revert(string requestId)
        {
            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(requestId, false, false);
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
