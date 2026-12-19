using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tests.Components;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    public class AssetQueryToolsTests
    {
        private const string Folder = "Assets/AiBridgeAssetQueryTests";
        private const string SessionA = "0123456789abcdef0123456789abcdef";
        private const string InPackage = "Packages/com.unityaibridge/Tests/AiBridgeReferrer.asset";

        private ObjectResolver _objects;
        private ToolContext _context;
        private EditorBuildSettingsScene[] _buildScenes;
        private string _tempRoot;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            _buildScenes = EditorBuildSettings.scenes;
            _objects = new ObjectResolver(SessionA);
            _context = ContextWith(default, null);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeAssetQueryTests");
            ReferenceIndex.Invalidate();
        }

        [TearDown]
        public void TearDown()
        {
            if (PrefabStageUtility.GetCurrentPrefabStage() is { } stage)
            {
                stage.ClearDirtiness();
                StageUtility.GoToMainStage();
            }

            EditorBuildSettings.scenes = _buildScenes;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            ReferenceIndex.Invalidate();
            if (_tempRoot != null && Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, true);
            }
        }

        // ----- registration -----

        [Test]
        public void Asset_query_tools_only_read()
        {
            var registry = ToolRegistry.Build(Candidates(typeof(AssetQueryTools)));

            foreach (var name in new[] { "find_assets", "get_asset", "get_asset_dependencies", "get_asset_references", "find_unused_assets" })
            {
                Assert.That(registry.TryGet(name, out var tool), Is.True, name);
                Assert.That(tool.Access, Is.EqualTo(AccessLevel.ReadOnly), name);
                Assert.That(tool.ToDescriptor().Destructive, Is.False, name);
            }
        }

        // ----- find_assets -----

        [Test]
        public void Find_assets_by_type_gives_path_guid_type_and_size()
        {
            var material = MakeMaterial("Wood");
            Probe("Chest", null);

            var result = AssetQueryTools.FindAssets(_context, type: "Material", folder: Folder);

            Assert.That(result.Total, Is.EqualTo(1));
            var entry = result.Assets.Single();
            Assert.That(entry.Path, Is.EqualTo(Folder + "/Wood.mat"));
            Assert.That(entry.Guid, Is.EqualTo(AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(material))));
            Assert.That(entry.Type, Is.EqualTo("Material"));
            Assert.That(entry.Size, Is.GreaterThan(0));
        }

        [Test]
        public void Find_assets_combines_name_words_with_the_type_and_pages()
        {
            MakeMaterial("Wood");
            MakeMaterial("Stone");
            MakeMaterial("WoodDark");

            var all = AssetQueryTools.FindAssets(_context, "Wood", "Material", Folder, limit: 1);
            var next = AssetQueryTools.FindAssets(_context, "Wood", "Material", Folder, limit: 1, cursor: all.NextCursor);

            Assert.That(all.Total, Is.EqualTo(2));
            Assert.That(all.Assets.Select(a => a.Path), Is.EqualTo(new[] { Folder + "/Wood.mat" }));
            Assert.That(next.Assets.Select(a => a.Path), Is.EqualTo(new[] { Folder + "/WoodDark.mat" }));
            Assert.That(next.NextCursor, Is.Null);
        }

        [Test]
        public void Find_assets_in_a_folder_that_does_not_exist_fails_and_a_type_with_spaces_is_refused()
        {
            var missing = Assert.Throws<ToolException>(() => AssetQueryTools.FindAssets(_context, folder: "Assets/NoSuchFolder"));
            var spaced = Assert.Throws<ToolException>(() => AssetQueryTools.FindAssets(_context, type: "Material l:x"));

            Assert.That(missing.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(spaced.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
        }

        // ----- get_asset -----

        [Test]
        public void Nested_sprite_is_found_by_type_once_and_shown_inside_its_texture()
        {
            var path = SpriteTexture("Icon");

            var found = AssetQueryTools.FindAssets(_context, type: "Sprite", folder: Folder);
            var details = AssetQueryTools.GetAsset(_context, path);

            Assert.That(found.Assets.Select(a => a.Path).ToList(), Is.EqualTo(new[] { path }), string.Join(",", found.Assets.Select(a => a.Path)));
            Assert.That(details.Type, Is.EqualTo("Texture2D"));
            Assert.That(details.SubAssets.Select(s => s.Type), Does.Contain("Sprite"));
            Assert.That(details.SubAssetTotal, Is.GreaterThanOrEqualTo(1));
            Assert.That(details.Importer.Type, Is.EqualTo("TextureImporter"));
            Assert.That(details.Importer.Settings["value"], Is.Not.Null);
            Assert.That(details.Properties, Is.Not.Null);
            Assert.That(details.Id, Is.Not.Empty);
        }

        [Test]
        public void Get_asset_takes_a_path_a_guid_or_an_id_and_describes_a_folder_without_properties()
        {
            var material = MakeMaterial("Wood");
            var path = Folder + "/Wood.mat";
            var guid = AssetDatabase.AssetPathToGUID(path);

            var byPath = AssetQueryTools.GetAsset(_context, path);
            var byGuid = AssetQueryTools.GetAsset(_context, guid.ToUpperInvariant());
            var byId = AssetQueryTools.GetAsset(_context, _objects.GetId(material));
            var folder = AssetQueryTools.GetAsset(_context, Folder + "/");

            Assert.That(byPath.Type, Is.EqualTo("Material"));
            Assert.That(byPath.Properties["value"]["m_Shader"], Is.Not.Null);
            Assert.That(byGuid.Path, Is.EqualTo(path));
            Assert.That(byId.Path, Is.EqualTo(path));
            Assert.That(folder.IsFolder, Is.True);
            Assert.That(folder.Type, Is.EqualTo("Folder"));
            Assert.That(folder.Properties, Is.Null);
            Assert.That(folder.Importer, Is.Null);
        }

        [Test]
        public void Get_asset_refuses_what_is_not_an_asset()
        {
            var inScene = new GameObject("InScene");

            var missing = Assert.Throws<ToolException>(() => AssetQueryTools.GetAsset(_context, Folder + "/None.mat"));
            var badGuid = Assert.Throws<ToolException>(() => AssetQueryTools.GetAsset(_context, new string('a', 32)));
            var sceneObject = Assert.Throws<ToolException>(() => AssetQueryTools.GetAsset(_context, _objects.GetId(inScene)));
            var empty = Assert.Throws<ToolException>(() => AssetQueryTools.GetAsset(_context, " "));

            Assert.That(missing.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(badGuid.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(sceneObject.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(empty.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
        }

        // ----- get_asset_dependencies -----

        [Test]
        public void Dependencies_are_direct_unless_recursive_asked()
        {
            var material = MakeMaterial("Wood");
            var inner = Probe("Inner", material);
            var outer = Probe("Outer", inner);
            var materialPath = AssetDatabase.GetAssetPath(material);
            var innerPath = AssetDatabase.GetAssetPath(inner);
            var outerPath = AssetDatabase.GetAssetPath(outer);

            var direct = AssetQueryTools.GetAssetDependencies(_context, outerPath).Dependencies.Select(d => d.Path).ToList();
            var all = AssetQueryTools.GetAssetDependencies(_context, outerPath, recursive: true).Dependencies.Select(d => d.Path).ToList();

            Assert.That(direct, Does.Contain(innerPath));
            Assert.That(direct, Does.Not.Contain(materialPath));
            Assert.That(all, Does.Contain(innerPath).And.Contain(materialPath));
            Assert.That(all, Does.Not.Contain(outerPath), "The asset itself is not its dependency.");
        }

        [Test]
        public void Dependencies_and_references_of_a_cycle_end()
        {
            var first = Probe("First", null);
            var second = Probe("Second", first);
            first.target = second;
            EditorUtility.SetDirty(first);
            AssetDatabase.SaveAssets();
            var firstPath = AssetDatabase.GetAssetPath(first);
            var secondPath = AssetDatabase.GetAssetPath(second);

            var dependencies = AssetQueryTools.GetAssetDependencies(_context, firstPath, recursive: true).Dependencies.Select(d => d.Path);
            var references = AssetQueryTools.GetAssetReferences(_context, firstPath).References.Select(r => r.Path);

            Assert.That(dependencies, Does.Contain(secondPath));
            Assert.That(references, Is.EqualTo(new[] { secondPath }));
        }

        // ----- get_asset_references -----

        [Test]
        public void References_name_the_assets_that_use_the_asset_and_the_index_is_reused()
        {
            var material = MakeMaterial("Wood");
            Probe("Chest", material);
            var path = AssetDatabase.GetAssetPath(material);

            var first = AssetQueryTools.GetAssetReferences(_context, path);
            var second = AssetQueryTools.GetAssetReferences(_context, path);

            Assert.That(first.References.Select(r => r.Path), Is.EqualTo(new[] { Folder + "/Chest.asset" }));
            Assert.That(first.References[0].Kind, Is.EqualTo("asset"));
            Assert.That(first.References[0].Type, Is.EqualTo(nameof(ReferenceProbe)));
            Assert.That(first.Index.BuiltNow, Is.True);
            Assert.That(first.Index.Assets, Is.GreaterThan(0));
            Assert.That(second.Index.BuiltNow, Is.False);
            Assert.That(second.Total, Is.EqualTo(1));
            Assert.That(first.Warning, Does.Contain("approximate"));
        }

        [Test]
        public void References_of_a_folder_are_the_places_outside_it()
        {
            AssetDatabase.CreateFolder(Folder, "Inner");
            var material = MakeMaterial("Inner/Wood");
            Probe("Inner/Neighbour", material);
            Probe("Outside", material);

            var result = AssetQueryTools.GetAssetReferences(_context, Folder + "/Inner");

            Assert.That(result.References.Select(r => r.Path), Is.EqualTo(new[] { Folder + "/Outside.asset" }));
        }

        [Test]
        public void References_include_a_scene_with_unsaved_changes_that_was_never_saved()
        {
            var material = MakeMaterial("Wood");
            var renderer = new GameObject("Wall").AddComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            EditorSceneManager.MarkSceneDirty(renderer.gameObject.scene);

            var result = AssetQueryTools.GetAssetReferences(_context, AssetDatabase.GetAssetPath(material));

            Assert.That(result.References.Select(r => (r.Path, r.Kind)), Is.EqualTo(new[] { ("Untitled (unsaved scene)", "unsavedScene") }));
        }

        [Test]
        public void An_unsaved_change_in_an_open_scene_beats_what_its_file_says()
        {
            var material = MakeMaterial("Wood");
            var path = AssetDatabase.GetAssetPath(material);
            var scenePath = SceneWithMaterial("Level", material, out var renderer);
            var before = AssetQueryTools.GetAssetReferences(_context, path).References.Select(r => (r.Path, r.Kind)).ToList();

            renderer.sharedMaterial = null;
            EditorSceneManager.MarkSceneDirty(renderer.gameObject.scene);
            var after = AssetQueryTools.GetAssetReferences(_context, path).References;

            Assert.That(before, Is.EqualTo(new[] { (scenePath, "asset") }));
            Assert.That(after, Is.Empty, "The file still holds the reference, the open scene does not.");

            renderer.sharedMaterial = material;
            var again = AssetQueryTools.GetAssetReferences(_context, path).References.Select(r => (r.Path, r.Kind));
            Assert.That(again, Is.EqualTo(new[] { (scenePath, "unsavedScene") }));
        }

        [Test]
        public void Settings_of_a_scene_with_unsaved_changes_are_references_too()
        {
            var scenePath = SceneWithMaterial("Level", MakeMaterial("Wood"), out var renderer);
            var assets = new Object[] { MakeMaterial("Sky"), new Cubemap(16, TextureFormat.RGBA32, false), new LightingSettings(), LightingData("LightingData") };
            AssetDatabase.CreateAsset(assets[1], Folder + "/Reflection.cubemap");
            AssetDatabase.CreateAsset(assets[2], Folder + "/Light.lighting");
            RenderSettings.skybox = (Material)assets[0];
            RenderSettings.defaultReflectionMode = UnityEngine.Rendering.DefaultReflectionMode.Custom;
            RenderSettings.customReflectionTexture = (Cubemap)assets[1];
            Lightmapping.SetLightingSettingsForScene(renderer.gameObject.scene, (LightingSettings)assets[2]);
            Lightmapping.lightingDataAsset = (LightingDataAsset)assets[3];
            Assert.That(EditorSceneManager.SaveScene(renderer.gameObject.scene), Is.True);
            foreach (var kind in new[] { "asset", "unsavedScene" })
            {
                foreach (var asset in assets)
                {
                    var result = AssetQueryTools.GetAssetReferences(_context, AssetDatabase.GetAssetPath(asset));
                    Assert.That(result.References.Select(r => (r.Path, r.Kind)).ToList(), Is.EqualTo(new[] { (scenePath, kind) }), asset.ToString());
                }

                EditorSceneManager.MarkSceneDirty(renderer.gameObject.scene);
            }
        }

        [Test]
        public void Sky_of_an_unsaved_scene_that_is_not_the_active_one_is_a_reference()
        {
            var sky = MakeMaterial("Sky");
            var first = SceneWithMaterial("First", MakeMaterial("Wood"), out _);
            var second = SceneWithMaterial("Second", MakeMaterial("Stone"), out var renderer);
            RenderSettings.skybox = sky;
            Assert.That(EditorSceneManager.SaveScene(renderer.gameObject.scene), Is.True);
            EditorSceneManager.OpenScene(first);
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.OpenScene(second, OpenSceneMode.Additive));
            Assert.That(RenderSettings.skybox, Is.Not.SameAs(sky), "The settings of the active scene are the ones of the other.");

            var result = AssetQueryTools.GetAssetReferences(_context, AssetDatabase.GetAssetPath(sky));

            Assert.That(result.References.Select(r => (r.Path, r.Kind)), Is.EqualTo(new[] { (second, "unsavedScene") }));
        }

        [Test]
        public void Unsaved_changes_of_assets_are_references()
        {
            var texture = SpriteTexture("Icon");
            var material = MakeMaterial("Wood");
            var chest = Probe("Chest", null);
            var go = new GameObject("Tree", typeof(MeshRenderer));
            var tree = PrefabUtility.SaveAsPrefabAsset(go, Folder + "/Tree.prefab");
            Object.DestroyImmediate(go);
            var materialPath = AssetDatabase.GetAssetPath(material);
            Assert.That(AssetQueryTools.GetAssetReferences(_context, materialPath).Total, Is.Zero);

            material.mainTexture = AssetDatabase.LoadAssetAtPath<Texture2D>(texture);
            chest.target = material;
            var renderer = tree.GetComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            foreach (var changed in new Object[] { material, chest, renderer })
            {
                EditorUtility.SetDirty(changed);
            }

            var ofMaterial = AssetQueryTools.GetAssetReferences(_context, materialPath);
            var ofTexture = AssetQueryTools.GetAssetReferences(_context, texture);

            Assert.That(ofMaterial.References.Select(r => (r.Path, r.Kind)), Is.EqualTo(new[] { (Folder + "/Chest.asset", "unsavedAsset"), (Folder + "/Tree.prefab", "unsavedAsset") }));
            Assert.That(ofTexture.References.Select(r => (r.Path, r.Kind)), Does.Contain((materialPath, "unsavedAsset")));

            AssetDatabase.SaveAssets();
            chest.target = null;
            EditorUtility.SetDirty(chest);
            var saved = AssetQueryTools.GetAssetReferences(_context, materialPath);
            Assert.That(saved.References.Select(r => (r.Path, r.Kind)), Is.EqualTo(new[] { (Folder + "/Chest.asset", "asset"), (Folder + "/Tree.prefab", "asset") }), "The file still refers to it.");
        }

        [Test]
        public void Unsaved_changes_in_Prefab_Mode_are_references()
        {
            var material = MakeMaterial("Wood");
            var go = new GameObject("Tree", typeof(MeshRenderer));
            PrefabUtility.SaveAsPrefabAsset(go, Folder + "/Tree.prefab");
            Object.DestroyImmediate(go);
            var stage = PrefabStageUtility.OpenPrefab(Folder + "/Tree.prefab");
            stage.prefabContentsRoot.GetComponent<MeshRenderer>().sharedMaterial = material;
            EditorSceneManager.MarkSceneDirty(stage.scene);

            var result = AssetQueryTools.GetAssetReferences(_context, AssetDatabase.GetAssetPath(material));

            Assert.That(result.References.Select(r => (r.Path, r.Kind)), Is.EqualTo(new[] { (Folder + "/Tree.prefab", "unsavedAsset") }));
        }

        [Test]
        public void Asset_of_a_package_from_a_folder_of_the_disk_is_a_reference()
        {
            var material = MakeMaterial("Wood");
            var probe = ScriptableObject.CreateInstance<ReferenceProbe>();
            probe.target = material;
            try
            {
                AssetDatabase.CreateAsset(probe, InPackage);

                var result = AssetQueryTools.GetAssetReferences(_context, AssetDatabase.GetAssetPath(material));

                Assert.That(result.References.Select(r => (r.Path, r.Kind)), Is.EqualTo(new[] { (InPackage, "asset") }));
            }
            finally
            {
                AssetDatabase.DeleteAsset(InPackage);
                File.Delete(Path.GetFullPath(InPackage));
                File.Delete(Path.GetFullPath(InPackage) + ".meta");
            }
        }

        [Test]
        public void The_build_settings_use_their_scenes_even_before_they_are_saved_to_disk()
        {
            var material = MakeMaterial("Wood");
            var scenePath = SceneWithMaterial("Level", material, out _);
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(scenePath, true) };

            var result = AssetQueryTools.GetAssetReferences(_context, scenePath);

            Assert.That(result.References.Select(r => (r.Path, r.Kind)),
                Is.EqualTo(new[] { ("ProjectSettings/EditorBuildSettings.asset", "buildSettings") }));
        }

        [Test]
        public void A_file_of_project_settings_that_names_the_guid_is_a_reference()
        {
            var material = MakeMaterial("Wood");
            var path = AssetDatabase.GetAssetPath(material);
            _tempRoot = Path.Combine(Path.GetTempPath(), "UnityAiBridgeRoot-" + Path.GetRandomFileName());
            Directory.CreateDirectory(Path.Combine(_tempRoot, "ProjectSettings"));
            File.WriteAllText(
                Path.Combine(_tempRoot, "ProjectSettings", "GraphicsSettings.asset"),
                "m_Setting:\n  - {fileID: 2100000, guid: " + AssetDatabase.AssetPathToGUID(path) + ", type: 2}\n");
            File.WriteAllText(Path.Combine(_tempRoot, "ProjectSettings", "Other.asset"), "m_Setting:\n  - {fileID: 2100000, guid: " + new string('f', 32) + ", type: 2}\n");
            ReferenceIndex.Ensure(null, default);

            var found = ReferenceIndex.ReferencesTo(new[] { path }, _tempRoot);

            Assert.That(found.Select(r => (r.Path, r.Kind)), Is.EqualTo(new[] { ("ProjectSettings/GraphicsSettings.asset", "projectSettings") }));
            Assert.That(ReferenceIndex.GuidsIn("a: {guid: " + new string('a', 32) + "}\nb: {guid: " + new string('A', 32) + "}"), Is.EqualTo(new[] { new string('a', 32) }));
        }

        // ----- the index: parts, cancel, reset -----

        [Test]
        public void Index_is_built_in_parts_with_progress()
        {
            MakeMaterial("Wood");
            MakeMaterial("Stone");
            MakeMaterial("Brick");
            var messages = new List<(float, string)>();

            var stats = ReferenceIndex.Ensure((value, text) => messages.Add((value, text)), default, chunkSize: 1);

            Assert.That(stats.BuiltNow, Is.True);
            Assert.That(messages.Count, Is.GreaterThanOrEqualTo(stats.Assets), "One report for each part and one at the end.");
            Assert.That(messages.Select(m => m.Item1), Is.Ordered);
            Assert.That(messages.Last().Item1, Is.EqualTo(1f));
            Assert.That(ReferenceIndex.IsBuilt, Is.True);
        }

        [Test]
        public void Cancelling_the_walk_stops_between_two_parts_and_keeps_nothing()
        {
            MakeMaterial("Wood");
            MakeMaterial("Stone");
            MakeMaterial("Brick");
            using var cancel = new CancellationTokenSource();
            var reports = 0;

            Assert.Catch<OperationCanceledException>(() =>
                ReferenceIndex.Ensure((_, __) => { if (++reports == 2) { cancel.Cancel(); } }, cancel.Token, chunkSize: 1));

            Assert.That(reports, Is.EqualTo(2), "The walk did not go on after the cancel.");
            Assert.That(ReferenceIndex.IsBuilt, Is.False);
            Assert.That(ReferenceIndex.Ensure(null, default).BuiltNow, Is.True, "The next call starts again and finishes.");
        }

        [Test]
        public void A_tool_call_that_is_cancelled_throws_instead_of_answering()
        {
            var material = MakeMaterial("Wood");
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            var context = ContextWith(cancel.Token, null);

            Assert.Catch<OperationCanceledException>(() => AssetQueryTools.GetAssetReferences(context, AssetDatabase.GetAssetPath(material)));
        }

        [Test]
        public void Importing_an_asset_resets_the_index()
        {
            MakeMaterial("Wood");
            ReferenceIndex.Ensure(null, default);
            Assert.That(ReferenceIndex.IsBuilt, Is.True);

            MakeMaterial("Stone");

            Assert.That(ReferenceIndex.IsBuilt, Is.False);
            Assert.That(ReferenceIndex.Ensure(null, default).BuiltNow, Is.True);
        }

        [Test]
        public void Moving_or_deleting_an_asset_resets_the_index()
        {
            MakeMaterial("Wood");
            MakeMaterial("Stone");
            ReferenceIndex.Ensure(null, default);

            Assert.That(AssetDatabase.MoveAsset(Folder + "/Wood.mat", Folder + "/Oak.mat"), Is.Empty);
            Assert.That(ReferenceIndex.IsBuilt, Is.False);

            ReferenceIndex.Ensure(null, default);
            AssetDatabase.DeleteAsset(Folder + "/Stone.mat");
            Assert.That(ReferenceIndex.IsBuilt, Is.False);
        }

        // ----- find_unused_assets -----

        [Test]
        public void Unused_assets_leave_out_what_the_build_scenes_and_resources_use()
        {
            var used = MakeMaterial("Used");
            MakeMaterial("Orphan");
            AssetDatabase.CreateFolder(Folder, "Resources");
            MakeMaterial("Resources/Loaded");
            var texture = SpriteTexture("Icon");
            var scenePath = SceneWithMaterial("Main", used, out _);
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(scenePath, true) };

            var result = AssetQueryTools.FindUnusedAssets(_context, Folder);
            var paths = result.Assets.Select(a => a.Path).ToList();

            Assert.That(paths, Is.EquivalentTo(new[] { Folder + "/Orphan.mat", texture }));
            Assert.That(result.Total, Is.EqualTo(2));
            Assert.That(result.Warning, Does.Contain("approximate"));
        }

        [Test]
        public void Assets_that_only_refer_to_each_other_in_a_cycle_are_unused()
        {
            var first = Probe("First", null);
            var second = Probe("Second", first);
            first.target = second;
            EditorUtility.SetDirty(first);
            AssetDatabase.SaveAssets();

            var paths = AssetQueryTools.FindUnusedAssets(_context, Folder).Assets.Select(a => a.Path);

            Assert.That(paths, Is.EquivalentTo(new[] { Folder + "/First.asset", Folder + "/Second.asset" }));
        }

        [Test]
        public void A_scene_that_is_not_in_the_build_is_unused_and_so_is_what_only_it_uses()
        {
            var material = MakeMaterial("Wood");
            var scenePath = SceneWithMaterial("Side", material, out _);

            var paths = AssetQueryTools.FindUnusedAssets(_context, Folder).Assets.Select(a => a.Path);

            Assert.That(paths, Is.EquivalentTo(new[] { scenePath, Folder + "/Wood.mat" }));
        }

        [Test]
        public void Unused_assets_are_paged_and_the_folder_is_checked()
        {
            MakeMaterial("A");
            MakeMaterial("B");
            MakeMaterial("C");

            var first = AssetQueryTools.FindUnusedAssets(_context, Folder, limit: 2);
            var rest = AssetQueryTools.FindUnusedAssets(_context, Folder, limit: 2, cursor: first.NextCursor);
            var outside = Assert.Throws<ToolException>(() => AssetQueryTools.FindUnusedAssets(_context, "Packages"));
            var missing = Assert.Throws<ToolException>(() => AssetQueryTools.FindUnusedAssets(_context, "Assets/NoSuchFolder"));

            Assert.That(first.Total, Is.EqualTo(3));
            Assert.That(first.Assets.Count, Is.EqualTo(2));
            Assert.That(rest.Assets.Select(a => a.Path), Is.EqualTo(new[] { Folder + "/C.mat" }));
            Assert.That(rest.NextCursor, Is.Null);
            Assert.That(outside.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(missing.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
        }

        [Test]
        public void Scripts_and_compilation_files_are_not_counted_as_unused()
        {
            foreach (var path in new[] { "Assets/A.cs", "Assets/b.dll", "Assets/C.asmdef", "Assets/D.asmref", "Assets/E.rsp", "Assets/F.CS" })
            {
                Assert.That(ReferenceIndex.IsScriptLike(path), Is.True, path);
            }

            foreach (var path in new[] { "Assets/A.mat", "Assets/A.cs.txt", "Assets/A.prefab", "Assets/shader.shader" })
            {
                Assert.That(ReferenceIndex.IsScriptLike(path), Is.False, path);
            }
        }

        // ----- helpers -----

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates(Type type)
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == type)
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private ToolContext ContextWith(CancellationToken token, Action<float, string> progress)
        {
            var types = new TypeResolver();
            return new ToolContext("r1", _objects, new PropertyAccessor(_objects, types), types, null, progress, token);
        }

        private static Material MakeMaterial(string name)
        {
            var material = new Material(Shader.Find("Sprites/Default"));
            AssetDatabase.CreateAsset(material, $"{Folder}/{name}.mat");
            return material;
        }

        private static ReferenceProbe Probe(string name, Object target)
        {
            var probe = ScriptableObject.CreateInstance<ReferenceProbe>();
            probe.target = target;
            AssetDatabase.CreateAsset(probe, $"{Folder}/{name}.asset");
            return probe;
        }

        // Only a bake makes a real one, and it takes long.
        private static LightingDataAsset LightingData(string name)
        {
            var path = $"{Folder}/{name}.asset";
            File.WriteAllText(
                Path.Combine(Path.GetDirectoryName(Application.dataPath), path),
                $"%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1120 &112000000\nLightingDataAsset:\n  m_ObjectHideFlags: 0\n  m_Name: {name}\n");
            AssetDatabase.ImportAsset(path);
            var asset = AssetDatabase.LoadAssetAtPath<LightingDataAsset>(path);
            Assert.That(asset, Is.Not.Null);
            return asset;
        }

        private static string SpriteTexture(string name)
        {
            var path = $"{Folder}/{name}.png";
            var texture = new Texture2D(4, 4);
            File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(Application.dataPath), path), texture.EncodeToPNG());
            Object.DestroyImmediate(texture);
            AssetDatabase.ImportAsset(path);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.SaveAndReimport();
            return path;
        }

        /// <summary>Saves a scene with one renderer that uses the material; the scene stays open and is not changed after it.</summary>
        private static string SceneWithMaterial(string name, Material material, out MeshRenderer renderer)
        {
            var path = $"{Folder}/{name}.unity";
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            renderer = new GameObject("Wall").AddComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            Assert.That(EditorSceneManager.SaveScene(scene, path), Is.True);
            return path;
        }
    }
}
