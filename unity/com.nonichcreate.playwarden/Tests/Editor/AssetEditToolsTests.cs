using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Playwarden.Editor.Tests
{
    /// <summary>Counts the imports of textures of these tests.</summary>
    internal sealed class ImportCounter : AssetPostprocessor
    {
        public static int Textures { get; set; }

        private void OnPostprocessTexture(Texture2D texture)
        {
            if (assetPath.StartsWith(AssetEditToolsTests.Folder, StringComparison.Ordinal))
            {
                Textures++;
                if (assetImporter.userData == "fail")
                {
                    context.LogImportError("on purpose");
                }
            }
        }
    }

    /// <summary>The tools go through the real dispatcher and change real assets, so that failures and undo are real too.</summary>
    public class AssetEditToolsTests
    {
        internal const string Folder = "Assets/PlaywardenAssetEditTests";
        private const string PrefsKey = "Playwarden.tests.assetedit";

        private DispatcherHarness _bridge;
        private string _outside;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "PlaywardenAssetEditTests");
            Undo.ClearAll();
            _bridge = new DispatcherHarness(PrefsKey, Candidates(typeof(AssetEditTools)), ProjectRoot());
            _outside = Path.Combine(Path.GetTempPath(), "Playwarden.tests", Path.GetRandomFileName());
            Directory.CreateDirectory(_outside);
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            RefusedSave.Path = null;
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Directory.Delete(_outside, true);
            Undo.ClearAll();
            ReferenceIndex.Invalidate();
        }

        [Test]
        public void Tools_have_the_level_of_assets_and_only_delete_is_destructive()
        {
            var tools = Candidates(typeof(AssetEditTools)).Select(c => c.Item2).ToList();

            Assert.That(tools.Select(t => t.Name), Is.EquivalentTo(new[]
            {
                "create_folder", "import_asset", "create_asset", "copy_asset", "move_asset", "delete_assets", "set_asset_properties", "set_import_settings"
            }));
            foreach (var tool in tools)
            {
                Assert.That(tool.Access, Is.EqualTo(AccessLevel.AssetWrite), tool.Name);
                Assert.That(tool.Modes, Is.EqualTo(ToolModes.Edit), tool.Name);
                Assert.That(tool.Destructive, Is.EqualTo(tool.Name == "delete_assets"), tool.Name);
            }
        }

        // ----- move_asset -----

        [Test]
        public void Moved_asset_keeps_its_guid_and_the_references_and_goes_back()
        {
            var path = MakeMaterial("Wood");
            var guid = Guid(path);
            var scene = SceneWithMaterial("Level", path);
            AssetDatabase.CreateFolder(Folder, "New");

            var id = Ok("move_asset", new { asset = path, destination = Folder + "/New/Oak.mat" }, out var data);

            Assert.That((string)data["asset"]["path"], Is.EqualTo(Folder + "/New/Oak.mat"));
            Assert.That((string)data["source"], Is.EqualTo(path));
            Assert.That(Guid(Folder + "/New/Oak.mat"), Is.EqualTo(guid));
            Assert.That(MaterialPathIn(scene), Is.EqualTo(Folder + "/New/Oak.mat"));

            Revert(id);

            Assert.That(Guid(path), Is.EqualTo(guid));
            Assert.That(Files(Folder + "/New"), Is.Empty);
            Assert.That(MaterialPathIn(scene), Is.EqualTo(path));
        }

        [Test]
        public void Moved_folder_keeps_all_guids_and_goes_back_with_what_Unity_does_not_see()
        {
            AssetDatabase.CreateFolder(Folder, "Art");
            AssetDatabase.CreateFolder(Folder + "/Art", "Trees");
            var paths = new[] { MakeMaterial("Art/Wood"), MakeMaterial("Art/Trees/Oak") };
            Directory.CreateDirectory(Full(Folder + "/Art/Source~"));
            File.WriteAllText(Full(Folder + "/Art/Source~/notes.txt"), "notes");
            var guids = paths.Append(Folder + "/Art").Append(Folder + "/Art/Trees").ToDictionary(p => p, Guid);
            var before = Files(Folder);

            var id = Ok("move_asset", new { asset = Folder + "/Art", destination = Folder + "/Nature" }, out _);

            foreach (var guid in guids)
            {
                Assert.That(Guid(guid.Key.Replace("/Art", "/Nature")), Is.EqualTo(guid.Value), guid.Key);
            }

            Assert.That(File.ReadAllText(Full(Folder + "/Nature/Source~/notes.txt")), Is.EqualTo("notes"));
            Assert.That(Directory.Exists(Full(Folder + "/Art")), Is.False);

            Revert(id);

            Assert.That(Files(Folder), Is.EqualTo(before));
            Assert.That(guids.Keys.ToDictionary(p => p, Guid), Is.EqualTo(guids));
        }

        [Test]
        public void Destination_with_a_slash_at_the_end_keeps_the_name()
        {
            var path = MakeMaterial("Wood");
            AssetDatabase.CreateFolder(Folder, "New");

            Ok("move_asset", new { asset = Guid(path), destination = Folder + "/new/" }, out var data);

            Assert.That((string)data["asset"]["path"], Is.EqualTo(Folder + "/New/Wood.mat"), "The folder keeps its case.");
        }

        [Test]
        public void Moving_is_refused_when_it_would_lose_or_confuse_something()
        {
            var path = MakeMaterial("Wood");
            AssetDatabase.CreateFolder(Folder, "Art");
            var before = Files(Folder);

            Fails("move_asset", new { asset = path, destination = Folder + "/Wood.asset" }, ToolErrorCodes.InvalidArguments, "extension");
            Fails("move_asset", new { asset = path, destination = Folder + "/None/Wood.mat" }, ToolErrorCodes.InvalidArguments, "does not exist");
            Fails("move_asset", new { asset = path, destination = "Library/Wood.mat" }, ToolErrorCodes.InvalidArguments, "not a path in the project");
            Fails("move_asset", new { asset = Folder + "/Art", destination = Folder + "/Art/Inner" }, ToolErrorCodes.InvalidArguments, "inside");
            Fails("move_asset", new { asset = "Assets", destination = Folder + "/All" }, ToolErrorCodes.InvalidArguments, "root folder");
            Fails("move_asset", new { asset = "Packages/com.nonichcreate.playwarden/package.json", destination = Folder + "/" }, ToolErrorCodes.InvalidArguments, "installed from another place");
            Fails("delete_assets", new { assets = new[] { "Packages/com.unity.ugui/package.json" } }, ToolErrorCodes.InvalidArguments, "installed from another place");
            Fails("copy_asset", new { asset = path, destination = "Packages/com.unity.ugui/" }, ToolErrorCodes.InvalidArguments, "installed from another place");
            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                Fails("move_asset", new { asset = path, destination = Folder + "/WOOD.mat" }, ToolErrorCodes.AssetExists, "case of letters");
            }

            Assert.That(Files(Folder), Is.EqualTo(before));
            Assert.That(_bridge.Store.Files.GetChanges("r1"), Is.Empty);
        }

        [Test]
        public void Open_scene_with_unsaved_changes_is_moved_and_moved_back_without_losing_them()
        {
            var path = SceneWithMaterial("Level", MakeMaterial("Wood"));
            EditorSceneManager.OpenScene(path);
            new GameObject("Unsaved");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());

            var id = Ok("move_asset", new { asset = path, destination = Folder + "/Moved.unity" }, out _);
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(Folder + "/Moved.unity"));

            Revert(id);

            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(path));
            Assert.That(File.Exists(Full(path)), Is.True);
            Assert.That(GameObject.Find("Unsaved"), Is.Not.Null);
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.True);
        }

        // ----- a path that is taken -----

        [Test]
        public void Taken_path_is_refused_by_every_tool_that_makes_a_file()
        {
            var wood = MakeMaterial("Wood");
            var stone = MakeMaterial("Stone");
            AssetDatabase.CreateFolder(Folder, "Art");
            var source = Outside("a.mat", "x");
            var before = Files(Folder);

            Fails("move_asset", new { asset = wood, destination = stone }, ToolErrorCodes.AssetExists, stone);
            Fails("move_asset", new { asset = wood, destination = Folder + "/Art" }, ToolErrorCodes.AssetExists, "Art");
            Fails("copy_asset", new { asset = wood, destination = stone }, ToolErrorCodes.AssetExists, stone);
            Fails("create_asset", new { type = "Material", path = stone }, ToolErrorCodes.AssetExists, stone);
            Fails("import_asset", new { sourcePath = source, destination = stone }, ToolErrorCodes.AssetExists, stone);
            Fails("create_folder", new { path = Folder + "/Art" }, ToolErrorCodes.AssetExists, "Art");

            // Unity does not see this one, and must not take the guid in it.
            File.WriteAllText(Full(Folder + "/Old.mat.meta"), "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\n");
            Fails("copy_asset", new { asset = wood, destination = Folder + "/Old.mat" }, ToolErrorCodes.AssetExists, "Old.mat.meta");
            File.Delete(Full(Folder + "/Old.mat.meta"));
            Assert.That(Files(Folder), Is.EqualTo(before));
        }

        // ----- delete_assets -----

        [Test]
        public void Asset_used_by_an_unsaved_scene_is_not_deleted()
        {
            var path = MakeMaterial("Wood");
            var renderer = new GameObject("Wall").AddComponent<MeshRenderer>();
            renderer.sharedMaterial = AssetDatabase.LoadAssetAtPath<Material>(path);
            EditorSceneManager.MarkSceneDirty(renderer.gameObject.scene);
            var guid = Guid(path);

            Fails("delete_assets", new { assets = new[] { path } }, ToolErrorCodes.AssetInUse, "unsaved scene");
            Assert.That(File.Exists(Full(path)), Is.True);

            var id = Ok("delete_assets", new { assets = new[] { path }, force = true }, out var data);
            Assert.That((int)data["brokenReferenceTotal"], Is.EqualTo(1));
            Assert.That((string)data["deleted"][0]["guid"], Is.EqualTo(guid));
            Assert.That(AssetDatabase.AssetPathExists(path), Is.False);
            Assert.That(renderer.sharedMaterial == null, Is.True);

            Revert(id);
            Assert.That(Guid(path), Is.EqualTo(guid));
            Assert.That(AssetDatabase.GetAssetPath(renderer.sharedMaterial), Is.EqualTo(path), "The open scene has its material again.");
        }

        [Test]
        public void One_used_asset_in_the_list_stops_the_whole_call()
        {
            var free = MakeMaterial("Free");
            var used = MakeMaterial("Used");
            var scene = SceneWithMaterial("Level", used);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            var error = Fails("delete_assets", new { assets = new[] { free, used } }, ToolErrorCodes.AssetInUse, scene);

            Assert.That(error.Hint, Does.Contain("force"));
            Assert.That(File.Exists(Full(free)) && File.Exists(Full(used)), Is.True);

            Ok("delete_assets", new { assets = new[] { free, used, scene } }, out var data);
            Assert.That(data["deleted"].Count(), Is.EqualTo(3), "What uses the asset is deleted with it.");
            Assert.That(data["brokenReferences"], Is.Null);
        }

        [Test]
        public void Path_in_another_case_does_not_hide_the_references()
        {
            var path = MakeMaterial("Wood");
            SceneWithMaterial("Level", path);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            var error = Call("delete_assets", new { assets = new[] { path.ToUpperInvariant().Replace("ASSETS/", "Assets/") } }).Error;

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.AssetInUse).Or.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(File.Exists(Full(path)), Is.True);
        }

        [Test]
        public void Deleted_folder_comes_back_with_its_guids()
        {
            AssetDatabase.CreateFolder(Folder, "Art");
            var path = MakeMaterial("Art/Wood");
            MakeProbe("Art/Probe", AssetDatabase.LoadAssetAtPath<Material>(path));
            var before = Files(Folder);
            var guids = new[] { Guid(path), Guid(Folder + "/Art") };

            var id = Ok("delete_assets", new { assets = new[] { path, Folder + "/Art" } }, out var data);
            Assert.That(data["deleted"].Select(d => (string)d["path"]), Is.EqualTo(new[] { Folder + "/Art" }), "The file goes with its folder.");
            Assert.That(AssetDatabase.IsValidFolder(Folder + "/Art"), Is.False);

            Revert(id);
            Assert.That(Files(Folder), Is.EqualTo(before));
            Assert.That(new[] { Guid(path), Guid(Folder + "/Art") }, Is.EqualTo(guids));
            Assert.That(AssetDatabase.GetAssetPath(AssetDatabase.LoadAssetAtPath<ReferenceProbe>(Folder + "/Art/Probe.asset").target), Is.EqualTo(path));
        }

        [Test]
        public void Open_scene_is_not_deleted_even_with_force()
        {
            var path = SceneWithMaterial("Level", MakeMaterial("Wood"));
            EditorSceneManager.OpenScene(path);

            Fails("delete_assets", new { assets = new[] { Folder }, force = true }, ToolErrorCodes.AssetInUse, "open in the editor");

            Assert.That(File.Exists(Full(path)), Is.True);
        }

        [Test]
        public void Deleted_asset_is_not_found_again_by_its_path_or_guid()
        {
            var path = MakeMaterial("Wood");
            var guid = Guid(path);
            Ok("delete_assets", new { assets = new[] { path } }, out _);

            Fails("delete_assets", new { assets = new[] { path } }, ToolErrorCodes.ObjectNotFound, path);
            Fails("delete_assets", new { assets = new[] { guid } }, ToolErrorCodes.ObjectNotFound, guid);
            Fails("delete_assets", new { assets = new string[0] }, ToolErrorCodes.InvalidArguments, "empty");
        }

        [Test]
        public void Asset_that_only_an_unsaved_asset_or_the_light_of_an_unsaved_scene_uses_is_not_deleted()
        {
            var wood = MakeMaterial("Wood");
            MakeProbe("Chest", null);
            var chest = AssetDatabase.LoadAssetAtPath<ReferenceProbe>(Folder + "/Chest.asset");
            chest.target = AssetDatabase.LoadAssetAtPath<Material>(wood);
            EditorUtility.SetDirty(chest);
            var light = Folder + "/Light.lighting";
            AssetDatabase.CreateAsset(new LightingSettings(), light);
            var scene = SceneWithMaterial("Level", MakeMaterial("Stone"));
            Lightmapping.SetLightingSettingsForScene(SceneManager.GetActiveScene(), AssetDatabase.LoadAssetAtPath<LightingSettings>(light));
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());

            Fails("delete_assets", new { assets = new[] { wood } }, ToolErrorCodes.AssetInUse, "Chest.asset");
            Fails("delete_assets", new { assets = new[] { light } }, ToolErrorCodes.AssetInUse, scene);

            Assert.That(File.Exists(Full(wood)) && File.Exists(Full(light)), Is.True);
        }

        [Test]
        public void Read_only_file_is_not_touched()
        {
            AssetDatabase.CreateFolder(Folder, "Art");
            var path = MakeMaterial("Art/Wood");
            File.SetAttributes(Full(path), FileAttributes.ReadOnly);
            try
            {
                Fails("delete_assets", new { assets = new[] { Folder + "/Art" } }, ToolErrorCodes.ToolFailed, path);
                Fails("move_asset", new { asset = path, destination = Folder + "/" }, ToolErrorCodes.ToolFailed, "read-only");
                Assert.That(File.Exists(Full(path)), Is.True);
            }
            finally
            {
                File.SetAttributes(Full(path), FileAttributes.Normal);
            }
        }

        // ----- the level of scripts -----

        [Test]
        public void Script_is_not_imported_without_the_level_of_scripts()
        {
            _bridge.Policy.SetLevel(AccessLevel.ScriptWrite, false);
            foreach (var name in new[] { "Evil.cs", "evil.dll", "Evil.asmdef", "Evil.asmref", "evil.RSP" })
            {
                var error = Fails("import_asset", new { sourcePath = Outside("plain.txt", "class Evil {}"), destination = Folder + "/" + name }, ToolErrorCodes.AccessDenied, "ScriptWrite");
                Assert.That(error.Hint, Does.Contain("Preferences"));
            }

            Assert.That(Files(Folder), Is.Empty);
        }

        [Test]
        public void Folder_with_a_script_inside_needs_the_level_of_scripts()
        {
            AssetDatabase.CreateFolder(Folder, "Art");
            MakeMaterial("Art/Wood");
            // Hidden from Unity, so that the test does not start a compilation.
            Directory.CreateDirectory(Full(Folder + "/Art/Samples~"));
            File.WriteAllText(Full(Folder + "/Art/Samples~/A.cs"), "class A {}");
            _bridge.Policy.SetLevel(AccessLevel.ScriptWrite, false);

            Fails("delete_assets", new { assets = new[] { Folder + "/Art" } }, ToolErrorCodes.AccessDenied, "ScriptWrite");
            Fails("move_asset", new { asset = Folder + "/Art", destination = Folder + "/B" }, ToolErrorCodes.AccessDenied, "ScriptWrite");
            Fails("copy_asset", new { asset = Folder + "/Art", destination = Folder + "/B" }, ToolErrorCodes.AccessDenied, "ScriptWrite");

            _bridge.Policy.SetLevel(AccessLevel.ScriptWrite, true);
            var id = Ok("move_asset", new { asset = Folder + "/Art", destination = Folder + "/B" }, out var data);
            Assert.That((string)data["note"], Does.Contain("recompile"));
            _bridge.Policy.SetLevel(AccessLevel.ScriptWrite, false);
            Assert.That(Assert.Throws<ToolException>(() => Revert(id)).Code, Is.EqualTo(ToolErrorCodes.AccessDenied), "The undo writes the same files.");
        }

        // ----- import_asset -----

        [Test]
        public void Imported_file_is_an_asset_and_is_removed_by_the_undo()
        {
            var id = Ok("import_asset", new { sourcePath = Png("wood.png"), destination = Folder + "/" }, out var data);

            Assert.That((string)data["asset"]["path"], Is.EqualTo(Folder + "/wood.png"));
            Assert.That((string)data["asset"]["type"], Is.EqualTo("Texture2D"));
            Assert.That(data["note"], Is.Null);

            Revert(id);
            Assert.That(Files(Folder), Is.Empty);
            Assert.That(File.Exists(Path.Combine(_outside, "wood.png")), Is.True);
        }

        [TestCase("broken.png", "this is not a picture", "File could not be read")]
        [TestCase("broken.asset", "this is not an asset", "has made no asset of it")]
        [TestCase("broken.prefab", "this is not a prefab", "has made no asset of it")]
        public void Damaged_file_is_refused_and_not_left_in_the_project(string name, string content, string reason)
        {
            LogAssert.ignoreFailingMessages = true;
            var source = Outside(name, content);

            Fails("import_asset", new { sourcePath = source, destination = Folder + "/" }, ToolErrorCodes.ToolFailed, reason);

            Assert.That(Files(Folder), Is.Empty);
            Assert.That(AssetDatabase.AssetPathExists(Folder + "/" + name), Is.False);
        }

        [Test]
        public void Only_one_outside_file_goes_into_Assets()
        {
            var source = Outside("a.txt", "x");
            var inside = Full(MakeMaterial("Wood"));

            Fails("import_asset", new { sourcePath = "a.txt", destination = Folder + "/" }, ToolErrorCodes.InvalidArguments, "full path");
            Fails("import_asset", new { sourcePath = Path.Combine(_outside, "none.txt"), destination = Folder + "/" }, ToolErrorCodes.ObjectNotFound, "none.txt");
            Fails("import_asset", new { sourcePath = _outside, destination = Folder + "/" }, ToolErrorCodes.InvalidArguments, "folder");
            Fails("import_asset", new { sourcePath = inside, destination = Folder + "/b.mat" }, ToolErrorCodes.InvalidArguments, "already in Assets");
            foreach (var destination in new[]
                     {
                         "ProjectSettings/a.txt", "Assets/../a.txt", Folder + "/../../a.txt", Folder + "/a.txt.meta", Folder + "/.a.txt", Folder + "/a.txt~",
                         Folder + "/a.cs.", Folder + "/a.cs::$DATA", Folder + "//a.txt", "C:/a.txt", ""
                     })
            {
                Fails("import_asset", new { sourcePath = source, destination }, ToolErrorCodes.InvalidArguments, "path");
            }

            Assert.That(Files(Folder).Count, Is.EqualTo(2));
        }

        // ----- set_import_settings -----

        [Test]
        public void Import_settings_are_written_with_one_import_and_undone()
        {
            Ok("import_asset", new { sourcePath = Png("wood.png"), destination = Folder + "/" }, out _);
            var path = Folder + "/wood.png";
            var before = Files(Folder);
            ImportCounter.Textures = 0;

            var id = Ok("set_import_settings", new { asset = path, values = new { m_IsReadable = 1, m_EnableMipMap = 0 } }, out var data);

            Assert.That(ImportCounter.Textures, Is.EqualTo(1));
            Assert.That(data["changes"]["m_IsReadable"]["before"].ToString(), Is.Not.EqualTo(data["changes"]["m_IsReadable"]["after"].ToString()));
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            Assert.That(importer.isReadable, Is.True);
            Assert.That(importer.mipmapEnabled, Is.False);
            Assert.That(AssetDatabase.LoadAssetAtPath<Texture2D>(path).isReadable, Is.True);

            Revert(id);
            Assert.That(Files(Folder), Is.EqualTo(before));
            Assert.That(((TextureImporter)AssetImporter.GetAtPath(path)).isReadable, Is.False);
            Assert.That(AssetDatabase.LoadAssetAtPath<Texture2D>(path).isReadable, Is.False);
        }

        [Test]
        public void Wrong_import_setting_changes_nothing()
        {
            Ok("import_asset", new { sourcePath = Png("wood.png"), destination = Folder + "/" }, out _);
            var before = Files(Folder);
            ImportCounter.Textures = 0;

            Fails("set_import_settings", new { asset = Folder + "/wood.png", values = new { m_IsReadable = 1, m_NoSuch = 1 } }, ToolErrorCodes.InvalidArguments, "m_NoSuch");
            Fails("set_import_settings", new { asset = Folder + "/wood.png", values = new { m_IsReadable = 1, m_MaxTextureSize = "big" } }, ToolErrorCodes.InvalidArguments, "m_MaxTextureSize");

            Assert.That(Files(Folder), Is.EqualTo(before));
            Assert.That(ImportCounter.Textures, Is.Zero);
            Assert.That(((TextureImporter)AssetImporter.GetAtPath(Folder + "/wood.png")).isReadable, Is.False);
        }

        [Test]
        public void Settings_that_make_the_importer_fail_are_taken_back()
        {
            Ok("import_asset", new { sourcePath = Png("wood.png"), destination = Folder + "/" }, out _);
            var before = Files(Folder);
            LogAssert.Expect(LogType.Error, new Regex("on purpose"));

            Fails("set_import_settings", new { asset = Folder + "/wood.png", values = new { m_UserData = "fail" } }, ToolErrorCodes.ToolFailed, "on purpose");

            Assert.That(Files(Folder), Is.EqualTo(before));
            Assert.That(AssetImporter.GetAtPath(Folder + "/wood.png").userData, Is.Empty);
        }

        [Test]
        public void Errors_that_the_importer_had_reported_before_do_not_stop_a_change()
        {
            LogAssert.ignoreFailingMessages = true;
            var path = Folder + "/broken.png";
            File.WriteAllText(Full(path), "this is not a picture");
            AssetDatabase.ImportAsset(path);

            Ok("set_import_settings", new { asset = path, values = new { m_UserData = "x" } }, out var data);

            Assert.That((string)data["warnings"][0], Does.Contain("File could not be read"));
            Assert.That(AssetImporter.GetAtPath(path).userData, Is.EqualTo("x"));
        }

        // ----- create_asset, create_folder -----

        [Test]
        public void Assets_of_the_three_kinds_are_created_with_values_and_undone()
        {
            var material = Ok("create_asset", new { type = "Material", path = Folder + "/Wood.mat", values = new { m_CustomRenderQueue = 2450 } }, out var data);
            Ok("create_asset", new { type = "PhysicsMaterial", path = Folder + "/Ice.physicMaterial", values = new { m_DynamicFriction = 0.1 } }, out _);
            Ok("create_asset", new { type = nameof(ReferenceProbe), path = Folder + "/Probe.asset", values = new { target = Folder + "/Wood.mat" } }, out _);

            Assert.That((int)data["changes"]["m_CustomRenderQueue"]["after"], Is.EqualTo(2450));
            foreach (var path in new[] { "/Wood.mat", "/Ice.physicMaterial", "/Probe.asset" })
            {
                // What counts is the file.
                AssetDatabase.ImportAsset(Folder + path, ImportAssetOptions.ForceUpdate);
            }

            var wood = AssetDatabase.LoadAssetAtPath<Material>(Folder + "/Wood.mat");
            Assert.That(wood.renderQueue, Is.EqualTo(2450));
            Assert.That(wood.shader != null, Is.True);
            Assert.That(AssetDatabase.LoadAssetAtPath<PhysicsMaterial>(Folder + "/Ice.physicMaterial").dynamicFriction, Is.EqualTo(0.1f));
            Assert.That(AssetDatabase.LoadAssetAtPath<ReferenceProbe>(Folder + "/Probe.asset").target, Is.EqualTo(wood));

            Revert(material, true);
            Assert.That(Files(Folder), Is.Empty);
        }

        [Test]
        public void Other_kinds_and_wrong_values_create_nothing()
        {
            Fails("create_asset", new { type = "Texture2D", path = Folder + "/A.asset" }, ToolErrorCodes.InvalidArguments, "create_asset makes");
            Fails("create_asset", new { type = "SceneView", path = Folder + "/A.asset" }, ToolErrorCodes.InvalidArguments, "There can be no asset");
            Fails("create_asset", new { type = "ScriptableObject", path = Folder + "/A.asset" }, ToolErrorCodes.InvalidArguments, "no script file");
            Fails("create_asset", new { type = "Material", path = Folder + "/A.asset" }, ToolErrorCodes.InvalidArguments, ".mat");
            Fails("create_asset", new { type = nameof(ReferenceProbe), path = Folder + "/A.cs" }, ToolErrorCodes.InvalidArguments, ".asset");
            Fails("create_asset", new { type = "Material", path = Folder + "/A.mat", values = new { m_NoSuch = 1 } }, ToolErrorCodes.InvalidArguments, "m_NoSuch");
            Fails("create_asset", new { type = "Material", path = Folder + "/A.mat", values = new { m_CustomRenderQueue = "x" } }, ToolErrorCodes.InvalidArguments, "m_CustomRenderQueue");

            Assert.That(Files(Folder), Is.Empty);
        }

        [Test]
        public void Folder_is_created_with_those_above_it_and_undone()
        {
            var id = Ok("create_folder", new { path = Folder + "/Art/Trees/Old" }, out var data);

            Assert.That(data["created"].Select(c => (string)c), Is.EqualTo(new[] { Folder + "/Art", Folder + "/Art/Trees", Folder + "/Art/Trees/Old" }));
            Assert.That(AssetDatabase.IsValidFolder(Folder + "/Art/Trees/Old"), Is.True);
            Fails("create_folder", new { path = "Packages/com.example" }, ToolErrorCodes.InvalidArguments, "package");

            Revert(id);
            Assert.That(Files(Folder), Is.Empty);
        }

        // ----- copy_asset -----

        [Test]
        public void Copy_has_its_own_guids_and_is_undone_alone()
        {
            AssetDatabase.CreateFolder(Folder, "Art");
            var path = MakeMaterial("Art/Wood");
            AssetDatabase.LoadAssetAtPath<Material>(path).renderQueue = 2450;
            EditorUtility.SetDirty(AssetDatabase.LoadAssetAtPath<Material>(path));

            var id = Ok("copy_asset", new { asset = Folder + "/Art", destination = Folder + "/Copy" }, out _);

            Assert.That(Guid(Folder + "/Copy/Wood.mat"), Is.Not.Empty.And.Not.EqualTo(Guid(path)));
            Assert.That(AssetDatabase.LoadAssetAtPath<Material>(Folder + "/Copy/Wood.mat").renderQueue, Is.EqualTo(2450), "Also what was not saved.");

            Revert(id);
            Assert.That(AssetDatabase.IsValidFolder(Folder + "/Copy"), Is.False);
            Assert.That(AssetDatabase.AssetPathExists(path), Is.True);
        }

        [Test]
        public void Copy_of_read_only_files_can_be_changed_and_is_removed_by_the_undo()
        {
            AssetDatabase.CreateFolder(Folder, "Art");
            var path = MakeMaterial("Art/Wood");
            var files = new[] { Full(path), Full(path) + ".meta" };
            foreach (var file in files)
            {
                File.SetAttributes(file, FileAttributes.ReadOnly);
            }

            try
            {
                foreach (var (asset, copy) in new[] { (path, Folder + "/Copy.mat"), (Folder + "/Art", Folder + "/Copy") })
                {
                    var id = Ok("copy_asset", new { asset, destination = copy }, out _);
                    var made = Directory.Exists(Full(copy)) ? copy + "/Wood.mat" : copy;
                    foreach (var file in new[] { Full(made), Full(made) + ".meta" })
                    {
                        Assert.That(File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly), Is.False, file);
                    }

                    Ok("set_asset_properties", new { asset = made, values = new { m_CustomRenderQueue = 2450 } }, out _);
                    Revert(id, true);
                    Assert.That(Files(Folder).Count, Is.EqualTo(3), "The material and the .meta files of it and its folder.");
                }

                Assert.That(files.Select(f => File.GetAttributes(f).HasFlag(FileAttributes.ReadOnly)), Is.All.True);
            }
            finally
            {
                foreach (var file in files)
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
            }
        }

        [Test]
        public void Folder_is_not_created_in_a_package_that_is_installed_from_another_place()
        {
            const string parent = "Packages/com.nonichcreate.playwarden/PlaywardenTestFolder";
            var full = Path.GetFullPath(parent);
            try
            {
                Fails("create_folder", new { path = parent + "/Inner" }, ToolErrorCodes.InvalidArguments, "installed from another place");
                Fails("create_folder", new { path = "Packages/com.unity.ugui/Inner" }, ToolErrorCodes.InvalidArguments, "installed from another place");

                Assert.That(Directory.Exists(full), Is.False);
            }
            finally
            {
                if (Directory.Exists(full))
                {
                    Directory.Delete(full, true);
                    File.Delete(full + ".meta");
                    AssetDatabase.Refresh();
                }
            }
        }

        [Test]
        public void Asset_of_a_package_can_be_copied_into_the_project()
        {
            var id = Ok("copy_asset", new { asset = "Packages/com.nonichcreate.playwarden/package.json", destination = Folder + "/" }, out var data);
            Assert.That((string)data["asset"]["path"], Is.EqualTo(Folder + "/package.json"));

            Revert(id);
            Assert.That(Files(Folder), Is.Empty);
            Assert.That(AssetDatabase.AssetPathExists("Packages/com.nonichcreate.playwarden/package.json"), Is.True);

            // A folder without scripts, which would start a compilation.
            id = Ok("copy_asset", new { asset = "Packages/com.unity.ugui/Package Resources", destination = Folder + "/Copy" }, out _);
            Assert.That(Files(Folder), Is.Not.Empty);
            Revert(id);
            Assert.That(Directory.GetFileSystemEntries(Full(Folder)), Is.Empty);
        }

        [Test]
        public void Scene_with_unsaved_changes_is_not_copied()
        {
            var path = SceneWithMaterial("Level", MakeMaterial("Wood"));
            EditorSceneManager.OpenScene(path);
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());

            Fails("copy_asset", new { asset = path, destination = Folder + "/Copy.unity" }, ToolErrorCodes.SceneDirty, path);
        }

        // ----- set_asset_properties -----

        [Test]
        public void Properties_are_saved_and_the_undo_keeps_what_the_user_had_not_saved()
        {
            var path = MakeMaterial("Wood");
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            material.enableInstancing = true;
            EditorUtility.SetDirty(material);

            var id = Ok("set_asset_properties", new { asset = path, values = new { m_CustomRenderQueue = 2450 } }, out var data);

            Assert.That((string)data["object"], Is.EqualTo("UnityEngine.Material"));
            Assert.That((int)data["changes"]["m_CustomRenderQueue"]["after"], Is.EqualTo(2450));
            Assert.That(File.ReadAllText(Full(path)), Does.Contain("m_CustomRenderQueue: 2450"));

            Revert(id);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            material = AssetDatabase.LoadAssetAtPath<Material>(path);
            Assert.That(material.renderQueue, Is.Not.EqualTo(2450));
            Assert.That(material.enableInstancing, Is.True);
        }

        [Test]
        public void Properties_are_not_written_into_what_an_importer_makes()
        {
            Ok("import_asset", new { sourcePath = Png("wood.png"), destination = Folder + "/" }, out _);
            var scene = SceneWithMaterial("Level", MakeMaterial("Wood"));
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var go = new GameObject("Tree");
            PrefabUtility.SaveAsPrefabAsset(go, Folder + "/Tree.prefab");
            var before = Files(Folder);

            foreach (var path in new[] { Folder + "/wood.png", scene, Folder, Folder + "/Tree.prefab" })
            {
                Fails("set_asset_properties", new { asset = path, values = new { m_Name = "x" } }, ToolErrorCodes.InvalidArguments, path);
            }

            Fails("set_asset_properties", new { asset = Folder + "/Wood.mat", values = new { } }, ToolErrorCodes.InvalidArguments, "empty");
            Assert.That(Files(Folder), Is.EqualTo(before));
        }

        // ----- changes that the user has not saved -----

        [Test]
        public void Work_that_Unity_refuses_to_save_stops_every_tool_before_it_changes_anything()
        {
            AssetDatabase.CreateFolder(Folder, "Art");
            var other = MakeMaterial("Art/Other");
            var path = MakeMaterial("Art/Wood");
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            material.enableInstancing = true;
            EditorUtility.SetDirty(material);
            var before = Files(Folder);
            RefusedSave.Path = path;

            foreach (var (tool, args) in new (string, object)[]
                     {
                         ("set_asset_properties", new { asset = path, values = new { m_CustomRenderQueue = 2450 } }),
                         ("copy_asset", new { asset = path, destination = Folder + "/Copy.mat" }),
                         ("copy_asset", new { asset = Folder + "/Art", destination = Folder + "/Art2" }),
                         ("move_asset", new { asset = path, destination = Folder + "/Moved.mat" }),
                         ("delete_assets", new { assets = new[] { other, path } })
                     })
            {
                var error = Fails(tool, args, ToolErrorCodes.WrongEditorState, path);
                Assert.That(error.Message, Does.Contain("nothing was changed"), tool);
                Assert.That(error.Hint, Does.Contain("Ask the user"), tool);
                Assert.That(AssetDatabase.LoadAssetAtPath<Material>(path), Is.SameAs(material), tool);
                Assert.That((material.enableInstancing, EditorUtility.IsDirty(material)), Is.EqualTo((true, true)), tool + ": the work is still there.");
                Assert.That(Files(Folder), Is.EqualTo(before), tool);
            }

            RefusedSave.Path = null;
            Ok("set_asset_properties", new { asset = path, values = new { m_CustomRenderQueue = 2450 } }, out _);
        }

        [Test]
        public void Undo_does_not_lose_what_was_changed_later_in_the_editor_and_not_saved()
        {
            var path = MakeMaterial("Wood");
            var id = Ok("set_asset_properties", new { asset = path, values = new { m_CustomRenderQueue = 2450 } }, out _);
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            material.enableInstancing = true;
            EditorUtility.SetDirty(material);
            var undo = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy);

            var error = Assert.Throws<ToolException>(() => undo.Revert(id, false, false));

            Assert.That(error.Message, Does.Contain(path).And.Contain("not saved"));
            Assert.That((material.enableInstancing, EditorUtility.IsDirty(material), material.renderQueue), Is.EqualTo((true, true, 2450)));

            RefusedSave.Path = path;
            Assert.That(Assert.Throws<ToolException>(() => undo.Revert(id, true, false)).Message, Does.Contain("Nothing was undone"));
            Assert.That((material.enableInstancing, EditorUtility.IsDirty(material), material.renderQueue), Is.EqualTo((true, true, 2450)));
            RefusedSave.Path = null;

            var report = undo.Revert(id, true, false);

            AssetDatabase.Refresh();
            material = AssetDatabase.LoadAssetAtPath<Material>(path);
            Assert.That((material.enableInstancing, material.renderQueue == 2450), Is.EqualTo((false, false)));
            var copy = File.ReadAllText(Full(report.ReplacedFiles.Single().KeptIn));
            Assert.That(copy, Does.Contain("m_EnableInstancingVariants: 1"), "The copy has the work that was not saved.");
        }

        // ----- helpers -----

        // Refuses to save a file, as a version control system may do.
        private sealed class RefusedSave : AssetModificationProcessor
        {
            public static string Path { get; set; }

            private static string[] OnWillSaveAssets(string[] paths)
            {
                return paths.Where(p => p != Path).ToArray();
            }
        }

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates(Type type)
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == type)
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
            Assert.That(result.Ok, Is.True, result.Error?.Message);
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

        private static List<string> Files(string folder)
        {
            return Directory.GetFiles(Full(folder), "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal)
                .Select(p => p.Substring(Full(folder).Length) + " = " + Convert.ToBase64String(File.ReadAllBytes(p))).ToList();
        }

        private string Outside(string name, string content)
        {
            File.WriteAllText(Path.Combine(_outside, name), content);
            return Path.Combine(_outside, name);
        }

        private string Png(string name)
        {
            var texture = new Texture2D(8, 8);
            File.WriteAllBytes(Path.Combine(_outside, name), texture.EncodeToPNG());
            Object.DestroyImmediate(texture);
            return Path.Combine(_outside, name);
        }

        private static string MakeMaterial(string name)
        {
            var path = $"{Folder}/{name}.mat";
            AssetDatabase.CreateAsset(new Material(Shader.Find("Sprites/Default")), path);
            return path;
        }

        private static void MakeProbe(string name, Object target)
        {
            var probe = ScriptableObject.CreateInstance<ReferenceProbe>();
            probe.target = target;
            AssetDatabase.CreateAsset(probe, $"{Folder}/{name}.asset");
        }

        private static string SceneWithMaterial(string name, string material)
        {
            var path = $"{Folder}/{name}.unity";
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            new GameObject("Wall").AddComponent<MeshRenderer>().sharedMaterial = AssetDatabase.LoadAssetAtPath<Material>(material);
            Assert.That(EditorSceneManager.SaveScene(scene, path), Is.True);
            return path;
        }

        private static string MaterialPathIn(string scene)
        {
            EditorSceneManager.OpenScene(scene);
            return AssetDatabase.GetAssetPath(GameObject.Find("Wall").GetComponent<MeshRenderer>().sharedMaterial);
        }
    }
}
