using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Security;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Editor.Tests.Registry;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityAiBridge.Editor.Tests
{
    [Category("Slow")]
    public class SceneManagementToolsTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.scenemanagement";
        private const string Folder = "Assets/AiBridgeSceneManagementTests";
        private const string SessionA = "0123456789abcdef0123456789abcdef";

        private ObjectResolver _objects;
        private FileBackupService _backups;
        private string _backupDirectory;
        private ToolContext _context;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            _objects = new ObjectResolver(SessionA);
            _backupDirectory = Path.Combine(Path.GetTempPath(), "UnityAiBridgeTests-" + Path.GetRandomFileName());
            _backups = new FileBackupService(Path.GetDirectoryName(Application.dataPath), _backupDirectory);
            _context = new ToolContext("r1", _objects, null, new TypeResolver(), _backups.For("r1"), null, default);
            EditorPrefs.DeleteKey(PrefsKey);
            Undo.ClearAll();
        }

        [TearDown]
        public void TearDown()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            if (AssetDatabase.IsValidFolder(Folder))
            {
                foreach (var file in Directory.GetFiles(Full(Folder)))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                AssetDatabase.DeleteAsset(Folder);
            }

            if (Directory.Exists(_backupDirectory))
            {
                Directory.Delete(_backupDirectory, true);
            }

            SaveBlocker.Blocked = null;
            EditorPrefs.DeleteKey(PrefsKey);
            Undo.ClearAll();
        }

        // ----- registration -----

        [Test]
        public void Scene_tools_have_the_levels_modes_and_destructive_flags_they_need()
        {
            var registry = ToolRegistry.Build(Candidates(typeof(SceneManagementTools)));

            Assert.That(registry.TryGet("list_scenes", out var list), Is.True);
            Assert.That(list.Access, Is.EqualTo(AccessLevel.ReadOnly));
            foreach (var name in new[] { "open_scene", "create_scene", "close_scene" })
            {
                Assert.That(registry.TryGet(name, out var tool), Is.True, name);
                Assert.That(tool.Access, Is.EqualTo(name == "create_scene" ? AccessLevel.AssetWrite : AccessLevel.SceneWrite), name);
                Assert.That(tool.ToDescriptor().Destructive, Is.True, name);
            }

            foreach (var name in new[] { "open_scene", "create_scene", "close_scene", "set_active_scene" })
            {
                registry.TryGet(name, out var tool);
                var error = Assert.Throws<ToolException>(() => ToolInvoker.CheckMode(tool, true), name);
                Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState), name);
            }
        }

        // ----- open_scene: the three modes, scene with a path -----

        [Test]
        public void Open_scene_with_unsaved_changes_fails_by_default_and_changes_nothing()
        {
            var first = SavedScene("First", "Changed");
            var second = SavedScene("Second", null, false);
            EditorSceneManager.OpenScene(first);
            new GameObject("Unsaved");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());

            var error = Assert.Throws<ToolException>(() => SceneManagementTools.OpenScene(_context, second));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.SceneDirty));
            Assert.That(error.Message, Does.Contain(first));
            Assert.That(error.Hint, Does.Contain("unsaved=save").And.Contain("unsaved=discard"));
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(first));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.True);
            Assert.That(GameObject.Find("Unsaved"), Is.Not.Null);
        }

        [Test]
        public void Open_scene_with_save_writes_the_old_scene_first()
        {
            var first = SavedScene("First", "Old");
            var second = SavedScene("Second", null, false);
            EditorSceneManager.OpenScene(first);
            new GameObject("Added");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());

            var result = SceneManagementTools.OpenScene(_context, second, unsaved: UnsavedMode.Save);

            Assert.That(result.Saved, Is.EqualTo(new[] { first }));
            Assert.That(result.Scene.Path, Is.EqualTo(second));
            Assert.That(result.Scenes.Count, Is.EqualTo(1));
            EditorSceneManager.OpenScene(first);
            Assert.That(GameObject.Find("Added"), Is.Not.Null, "The change reached the file.");
            Assert.That(_backups.GetChanges("r1"), Is.Empty, "It was the work of the user, and an undo must not take it away.");
        }

        // ----- what the user had not saved, through the dispatcher -----

        [TestCase("open_scene")]
        [TestCase("create_scene")]
        [TestCase("close_scene")]
        public void Undo_never_takes_away_what_the_user_had_not_saved(string tool)
        {
            var first = SavedScene("First", "Old");
            var second = SavedScene("Second", null, false);
            EditorSceneManager.OpenScene(first);
            if (tool == "close_scene")
            {
                EditorSceneManager.OpenScene(second, OpenSceneMode.Additive);
            }

            AddUnsaved("Added", first);
            using var bridge = new DispatcherHarness(PrefsKey, AllTools(), ProjectRoot());

            var result = Call(bridge, tool, tool == "close_scene" ? new { scene = first, unsaved = "save" }
                : tool == "open_scene" ? new { path = second, unsaved = "save" }
                : (object)new { path = Folder + "/Next.unity", unsaved = "save" });

            Assert.That(result.Ok, Is.True, result.Error?.Message);
            Assert.That((string)result.Data["saved"].Single(), Is.EqualTo(first));
            Assert.That(SceneAccess.Loaded().Select(s => s.path), Does.Not.Contain(first));
            var undo = new OperationUndo(bridge.Store.Journal, bridge.Store.Files, bridge.Policy);
            if (tool == "create_scene")
            {
                Assert.That(undo.Revert("r1", false, false).RestoredFiles, Is.EqualTo(new[] { Folder + "/Next.unity" }));
            }
            else
            {
                Assert.That(Assert.Throws<ToolException>(() => undo.Revert("r1", true, false)).Message, Does.Contain("nothing to undo"));
            }

            AssetDatabase.Refresh();
            Assert.That(File.ReadAllText(Full(first)), Does.Contain("m_Name: Added"));
        }

        [Test]
        public void Scene_that_cannot_be_saved_stops_the_call_and_those_saved_before_it_stay_saved()
        {
            var first = SavedScene("First", "One");
            var second = SavedScene("Second", "Two", false);
            EditorSceneManager.OpenScene(first);
            EditorSceneManager.OpenScene(second, OpenSceneMode.Additive);
            AddUnsaved("EditOne", first);
            AddUnsaved("EditTwo", second);
            var before = File.ReadAllText(Full(second));
            SaveBlocker.Blocked = second;
            using var bridge = new DispatcherHarness(PrefsKey, AllTools(), ProjectRoot());

            var error = Call(bridge, "create_scene", new { path = Folder + "/Next.unity", unsaved = "save" }).Error;

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain($"'{second}'").And.Contain("Saved before it, and they stay so: " + first));
            Assert.That(File.ReadAllText(Full(first)), Does.Contain("m_Name: EditOne"), "The rollback of the failed call does not touch it.");
            Assert.That(File.ReadAllText(Full(second)), Is.EqualTo(before));
            Assert.That(SceneAccess.Loaded().Select(s => (s.path, s.isDirty)), Is.EqualTo(new[] { (first, false), (second, true) }));
            Assert.That(GameObject.Find("EditTwo"), Is.Not.Null);
            Assert.That(File.Exists(Full(Folder + "/Next.unity")), Is.False);
        }

        [TestCase("Library/Next.unity", "not a path in the project")]
        [TestCase("Packages/com.unityaibridge/Next.unity", "installed from another place")]
        [TestCase(Folder + "/None/Next.unity", "does not exist")]
        [TestCase(Folder + "/Foo~/Next.unity", "Unity ignores")]
        [TestCase(Folder + "/First.unity", "already exists")]
        [TestCase(Folder + "/Left.unity", "Left.unity.meta")]
        public void Path_of_a_new_scene_is_checked_before_anything_is_saved(string path, string reason)
        {
            var first = SavedScene("First", "Old");
            AddUnsaved("Added", first);
            Directory.CreateDirectory(Full(Folder + "/Foo~"));
            var meta = Full(Folder + "/Left.unity.meta");
            File.WriteAllText(meta, "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\n");
            var before = File.ReadAllText(Full(first));
            using var bridge = new DispatcherHarness(PrefsKey, AllTools(), ProjectRoot());

            var error = Call(bridge, "create_scene", new { path, unsaved = "save" }).Error;

            Assert.That(error?.Message, Does.Contain(reason));
            Assert.That(File.ReadAllText(Full(first)), Is.EqualTo(before));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.True);
            Assert.That(File.Exists(meta), Is.True, "It is not a file of the tool.");
        }

        [TestCase("open_scene")]
        [TestCase("create_scene")]
        [TestCase("close_scene")]
        public void Read_only_scene_is_not_saved_over(string tool)
        {
            var first = SavedScene("First", "Old");
            var second = SavedScene("Second", null, false);
            EditorSceneManager.OpenScene(first);
            EditorSceneManager.OpenScene(second, OpenSceneMode.Additive);
            AddUnsaved("Added", second);
            AddUnsaved("Added", first);
            var before = new[] { first, second }.Select(p => File.ReadAllText(Full(p))).ToList();
            File.SetAttributes(Full(first), FileAttributes.ReadOnly);
            using var bridge = new DispatcherHarness(PrefsKey, AllTools(), ProjectRoot());

            var error = Call(bridge, tool, tool == "close_scene" ? new { scene = first, unsaved = "save" }
                : tool == "open_scene" ? new { path = first, unsaved = "save" }
                : (object)new { path = Folder + "/Next.unity", unsaved = "save" }).Error;

            Assert.That(error?.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain(first).And.Contain("read-only"));
            Assert.That(File.GetAttributes(Full(first)).HasFlag(FileAttributes.ReadOnly), Is.True);
            Assert.That(new[] { first, second }.Select(p => File.ReadAllText(Full(p))), Is.EqualTo(before), "The other scene is not saved either.");
            Assert.That(SceneAccess.Loaded().Select(s => s.isDirty), Is.All.True);
        }

        [Test]
        public void Open_scene_with_discard_gives_up_the_changes()
        {
            var first = SavedScene("First", "Old");
            var second = SavedScene("Second", null, false);
            EditorSceneManager.OpenScene(first);
            new GameObject("Lost");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());

            var result = SceneManagementTools.OpenScene(_context, second, unsaved: UnsavedMode.Discard);

            Assert.That(result.Discarded, Is.EqualTo(new[] { "First" }));
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(second));
            EditorSceneManager.OpenScene(first);
            Assert.That(GameObject.Find("Lost"), Is.Null);
            Assert.That(GameObject.Find("Old"), Is.Not.Null);
        }

        [Test]
        public void Open_scene_needs_the_level_of_assets_only_to_save()
        {
            var first = SavedScene("First", "Old");
            var second = SavedScene("Second", null, false);
            EditorSceneManager.OpenScene(first);
            new GameObject("Added");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            var demanded = new List<AccessLevel>();
            var context = new ToolContext("r1", _objects, null, new TypeResolver(), _backups.For("r1"), null, default, level =>
            {
                demanded.Add(level);
                throw new ToolException(ToolErrorCodes.AccessDenied, "off");
            });

            var error = Assert.Throws<ToolException>(() => SceneManagementTools.OpenScene(context, second, unsaved: UnsavedMode.Save));
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.AccessDenied));
            Assert.That(demanded, Is.EqualTo(new[] { AccessLevel.AssetWrite }));
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(first));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.True, "Nothing was saved.");

            SceneManagementTools.OpenScene(context, second, unsaved: UnsavedMode.Discard);
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(second));
            Assert.That(demanded.Count, Is.EqualTo(1));
        }

        // ----- open_scene: scene that has never been saved -----

        [Test]
        public void Unsaved_scene_without_a_path_fails_and_save_asks_for_save_scene()
        {
            var target = SavedScene("Target", null, false);
            new GameObject("Draft");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            var failure = Assert.Throws<ToolException>(() => SceneManagementTools.OpenScene(_context, target));
            var save = Assert.Throws<ToolException>(() => SceneManagementTools.OpenScene(_context, target, unsaved: UnsavedMode.Save));

            Assert.That(failure.Code, Is.EqualTo(ToolErrorCodes.SceneDirty));
            Assert.That(save.Code, Is.EqualTo(ToolErrorCodes.SceneDirty));
            Assert.That(save.Message, Does.Contain("never been saved"));
            Assert.That(save.Hint, Does.Contain("save_scene"));
            Assert.That(GameObject.Find("Draft"), Is.Not.Null, "Nothing was closed.");
        }

        [Test]
        public void Unsaved_scene_without_a_path_is_given_up_with_discard()
        {
            var target = SavedScene("Target", "Kept", false);
            new GameObject("Draft");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());

            var result = SceneManagementTools.OpenScene(_context, target, unsaved: UnsavedMode.Discard);

            Assert.That(result.Discarded, Is.EqualTo(new[] { "Untitled" }));
            Assert.That(GameObject.Find("Draft"), Is.Null);
            Assert.That(GameObject.Find("Kept"), Is.Not.Null);
        }

        // ----- open_scene: other cases -----

        [Test]
        public void Additive_open_keeps_the_open_scene_and_its_changes()
        {
            var first = SavedScene("First", "One");
            var second = SavedScene("Second", "Two", false);
            EditorSceneManager.OpenScene(first);
            new GameObject("Unsaved");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());

            var result = SceneManagementTools.OpenScene(_context, second, additive: true);

            Assert.That(result.Scenes.Select(s => s.Path), Is.EqualTo(new[] { first, second }));
            Assert.That(result.Scenes[0].Dirty, Is.True);
            Assert.That(result.Scenes[0].Active, Is.True, "The active scene does not change.");
            Assert.That(result.Scene.Path, Is.EqualTo(second));
        }

        [Test]
        public void Open_scene_refuses_a_missing_file_a_wrong_extension_and_a_scene_that_is_open()
        {
            var path = SavedScene("Here", "Obj");

            Assert.That(Assert.Throws<ToolException>(() => SceneManagementTools.OpenScene(_context, Folder + "/Nope.unity")).Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(Assert.Throws<ToolException>(() => SceneManagementTools.OpenScene(_context, Folder + "/Here.prefab")).Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            SceneManagementTools.OpenScene(_context, path);
            var again = Assert.Throws<ToolException>(() => SceneManagementTools.OpenScene(_context, path, additive: true));
            Assert.That(again.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(again.Message, Does.Contain("already open"));
        }

        // ----- close_scene, set_active_scene -----

        [Test]
        public void Close_scene_removes_it_and_moves_the_active_scene_when_it_was_the_active_one()
        {
            var first = SavedScene("First", "One");
            var second = SavedScene("Second", "Two", false);
            EditorSceneManager.OpenScene(first);
            SceneManagementTools.OpenScene(_context, second, additive: true);
            SceneManagementTools.SetActiveScene(_context, second);
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(second));

            var result = SceneManagementTools.CloseScene(_context, second);

            Assert.That(result.Scenes.Select(s => s.Path), Is.EqualTo(new[] { first }));
            Assert.That(result.Scenes[0].Active, Is.True);
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(first));
        }

        [Test]
        public void Close_scene_handles_unsaved_changes_in_the_three_modes()
        {
            var first = SavedScene("First", "One");
            var second = SavedScene("Second", "Two", false);
            EditorSceneManager.OpenScene(first);
            SceneManagementTools.OpenScene(_context, second, additive: true);
            var scene = SceneManager.GetSceneByPath(second);
            new GameObject("Edit");
            SceneManager.MoveGameObjectToScene(GameObject.Find("Edit"), scene);
            EditorSceneManager.MarkSceneDirty(scene);

            var failure = Assert.Throws<ToolException>(() => SceneManagementTools.CloseScene(_context, second));
            Assert.That(failure.Code, Is.EqualTo(ToolErrorCodes.SceneDirty));
            Assert.That(SceneManager.sceneCount, Is.EqualTo(2));

            var saved = SceneManagementTools.CloseScene(_context, second, UnsavedMode.Save);
            Assert.That(saved.Saved, Is.EqualTo(new[] { second }));
            Assert.That(SceneManager.sceneCount, Is.EqualTo(1));
            SceneManagementTools.OpenScene(_context, second, additive: true);
            Assert.That(GameObject.Find("Edit"), Is.Not.Null);

            scene = SceneManager.GetSceneByPath(second);
            new GameObject("Lost");
            SceneManager.MoveGameObjectToScene(GameObject.Find("Lost"), scene);
            EditorSceneManager.MarkSceneDirty(scene);
            var discarded = SceneManagementTools.CloseScene(_context, second, UnsavedMode.Discard);
            Assert.That(discarded.Discarded, Is.EqualTo(new[] { "Second" }));
            SceneManagementTools.OpenScene(_context, second, additive: true);
            Assert.That(GameObject.Find("Lost"), Is.Null);
        }

        [Test]
        public void Close_scene_refuses_the_last_open_scene()
        {
            var error = Assert.Throws<ToolException>(() => SceneManagementTools.CloseScene(_context, "Untitled"));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(error.Message, Does.Contain("only open scene"));
            Assert.That(SceneManager.sceneCount, Is.EqualTo(1));
        }

        [Test]
        public void Close_scene_with_save_stops_before_closing_when_a_scene_has_no_file()
        {
            var first = SavedScene("First", "One");
            EditorSceneManager.OpenScene(first);
            var added = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            EditorSceneManager.MarkSceneDirty(added);

            var error = Assert.Throws<ToolException>(() => SceneManagementTools.CloseScene(_context, "#1", UnsavedMode.Save));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.SceneDirty));
            Assert.That(SceneManager.sceneCount, Is.EqualTo(2));
        }

        [Test]
        public void List_scenes_tells_the_open_scenes()
        {
            var first = SavedScene("First", "One");
            EditorSceneManager.OpenScene(first);

            var scenes = SceneManagementTools.ListScenes(_context).Scenes;

            Assert.That(scenes.Single().Path, Is.EqualTo(first));
            Assert.That(scenes.Single().Active, Is.True);
        }

        // ----- create_scene -----

        [Test]
        public void Create_scene_makes_a_file_from_the_template()
        {
            EnsureFolder();
            var path = Folder + "/Made.unity";

            var result = SceneManagementTools.CreateScene(_context, path, SceneTemplate.Default);

            Assert.That(File.Exists(Path.Combine(Path.GetDirectoryName(Application.dataPath), path)), Is.True);
            Assert.That(result.Scene.Path, Is.EqualTo(path));
            Assert.That(result.Scene.Dirty, Is.False);
            Assert.That(Camera.main, Is.Not.Null, "The default template has a camera.");
            Assert.That(_backups.GetChanges("r1").Select(c => c.Path), Does.Contain(path));
        }

        [Test]
        public void Create_scene_with_the_empty_template_has_no_objects()
        {
            EnsureFolder();

            SceneManagementTools.CreateScene(_context, Folder + "/Bare.unity");

            Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(0));
        }

        [Test]
        public void Create_scene_refuses_a_used_path_and_a_dirty_scene()
        {
            var existing = SavedScene("Used", "Obj");
            var used = Assert.Throws<ToolException>(() => SceneManagementTools.CreateScene(_context, existing));
            Assert.That(used.Code, Is.EqualTo(ToolErrorCodes.AssetExists));

            new GameObject("Draft");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            var dirty = Assert.Throws<ToolException>(() => SceneManagementTools.CreateScene(_context, Folder + "/New.unity"));
            Assert.That(dirty.Code, Is.EqualTo(ToolErrorCodes.SceneDirty));
            Assert.That(File.Exists(Path.Combine(Path.GetDirectoryName(Application.dataPath), Folder + "/New.unity")), Is.False);
        }

        [Test]
        public void Additive_create_scene_next_to_a_scene_that_was_never_saved_asks_to_save_it()
        {
            EnsureFolder();

            var error = Assert.Throws<ToolException>(() => SceneManagementTools.CreateScene(_context, Folder + "/Next.unity", additive: true));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.SceneDirty));
            Assert.That(error.Hint, Does.Contain("save_scene"));
        }

        [Test]
        public void Additive_create_scene_is_added_next_to_a_saved_scene()
        {
            var first = SavedScene("First", "One");
            EditorSceneManager.OpenScene(first);

            var result = SceneManagementTools.CreateScene(_context, Folder + "/Next.unity", additive: true);

            Assert.That(result.Scenes.Select(s => s.Path), Is.EqualTo(new[] { first, Folder + "/Next.unity" }));
        }

        // ----- objects: duplicate_game_objects -----

        [Test]
        public void Duplicate_copies_objects_with_their_children_next_to_the_originals()
        {
            var forest = new GameObject("Forest");
            Child("Tree", forest.transform);
            Child("Leaf", forest.transform.GetChild(0));
            var rock = new GameObject("Rock");
            new GameObject("Last");

            var result = GameObjectTools.DuplicateGameObjects(_context, new[] { "/Forest", _objects.GetId(rock) });

            Assert.That(result.Copies.Select(c => c.Copy.Name), Is.EqualTo(new[] { "Forest (1)", "Rock (1)" }));
            var copy = _objects.Resolve<GameObject>(result.Copies[0].Copy.Id);
            Assert.That(copy.transform.GetChild(0).name, Is.EqualTo("Tree"));
            Assert.That(copy.transform.GetChild(0).GetChild(0).name, Is.EqualTo("Leaf"));
            Assert.That(copy.transform.GetSiblingIndex(), Is.EqualTo(forest.transform.GetSiblingIndex() + 1));
            Assert.That(result.Copies[0].Source.Id, Is.EqualTo(_objects.GetId(forest)));
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(5));
        }

        [Test]
        public void Duplicate_with_one_missing_target_copies_nothing()
        {
            var a = new GameObject("A");

            var error = Assert.Throws<ToolException>(() => GameObjectTools.DuplicateGameObjects(_context, new[] { "/A", "/Missing" }));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(1));
            Assert.That(a, Is.Not.Null);
        }

        [Test]
        public void Duplicate_refuses_a_target_below_another_target_and_a_repeated_one()
        {
            var forest = new GameObject("Forest");
            Child("Tree", forest.transform);

            var nested = Assert.Throws<ToolException>(() => GameObjectTools.DuplicateGameObjects(_context, new[] { "/Forest", "/Forest/Tree" }));
            var repeated = Assert.Throws<ToolException>(() => GameObjectTools.DuplicateGameObjects(_context, new[] { "/Forest", "/Forest" }));

            Assert.That(nested.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(repeated.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(1));
            Assert.That(forest.transform.childCount, Is.EqualTo(1));
        }

        [Test]
        public void Duplicate_of_several_objects_is_one_undo_step()
        {
            new GameObject("A");
            new GameObject("B");
            using (var harness = new DispatcherHarness(PrefsKey, Candidates(typeof(GameObjectTools))))
            {
                harness.Enqueue("r1", "duplicate_game_objects", JObject.Parse("{'targets':['/A','/B']}"));
                harness.Update(3);
                Assert.That(harness.Results.Single().Ok, Is.True, harness.Results.Single().Error?.Message);
                Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(4));

                Undo.PerformUndo();

                Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(2));
            }
        }

        // ----- objects: update_game_objects -----

        [Test]
        public void Update_changes_all_objects_in_one_undo_step()
        {
            var a = new GameObject("A");
            var b = new GameObject("B");
            var parent = new GameObject("Parent");
            using (var harness = new DispatcherHarness(PrefsKey, Candidates(typeof(GameObjectTools))))
            {
                harness.Enqueue(
                    "r1",
                    "update_game_objects",
                    JObject.Parse("{'targets':['/A','/B'],'changes':{'parent':'/Parent','active':false,'layer':'Ignore Raycast','position':{'x':1,'y':2,'z':3}}}"));
                harness.Update(3);
                Assert.That(harness.Results.Single().Ok, Is.True, harness.Results.Single().Error?.Message);
                foreach (var go in new[] { a, b })
                {
                    Assert.That(go.transform.parent, Is.SameAs(parent.transform));
                    Assert.That(go.activeSelf, Is.False);
                    Assert.That(go.layer, Is.EqualTo(2));
                    Assert.That(go.transform.localPosition, Is.EqualTo(new Vector3(1, 2, 3)));
                }

                Undo.PerformUndo();

                foreach (var go in new[] { a, b })
                {
                    Assert.That(go.transform.parent, Is.Null);
                    Assert.That(go.activeSelf, Is.True);
                    Assert.That(go.layer, Is.EqualTo(0));
                    Assert.That(go.transform.localPosition, Is.EqualTo(Vector3.zero));
                }
            }
        }

        [Test]
        public void Update_with_a_wrong_second_target_changes_nothing()
        {
            var a = new GameObject("A");

            var missing = Assert.Throws<ToolException>(
                () => GameObjectTools.UpdateGameObjects(_context, new[] { "/A", "/Missing" }, new ObjectChanges { Name = "Renamed" }));
            var badTag = Assert.Throws<ToolException>(
                () => GameObjectTools.UpdateGameObjects(_context, new[] { "/A" }, new ObjectChanges { Name = "Renamed", Tag = "NoSuchTag" }));

            Assert.That(missing.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(badTag, Is.Not.Null);
            Assert.That(a.name, Is.EqualTo("A"));
        }

        [Test]
        public void Update_refuses_a_parent_that_is_one_of_the_targets_before_changing_any()
        {
            var a = new GameObject("A");
            var b = new GameObject("B");

            var error = Assert.Throws<ToolException>(
                () => GameObjectTools.UpdateGameObjects(_context, new[] { "/B", "/A" }, new ObjectChanges { Parent = "/A", Active = false }));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(b.transform.parent, Is.Null);
            Assert.That(b.activeSelf, Is.True, "B was valid, but nothing changes when A is not.");
            Assert.That(a.activeSelf, Is.True);
        }

        [Test]
        public void Update_without_any_change_is_refused()
        {
            new GameObject("A");

            var error = Assert.Throws<ToolException>(() => GameObjectTools.UpdateGameObjects(_context, new[] { "/A" }, new ObjectChanges()));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
        }

        // ----- objects: set_selection -----

        [Test]
        public void Set_selection_selects_the_objects_and_an_empty_list_clears_it()
        {
            var a = new GameObject("A");
            var b = new GameObject("B");

            var result = GameObjectTools.SetSelection(_context, new[] { "/B", "/A" });

            Assert.That(result.Selected.Select(o => o.Name), Is.EqualTo(new[] { "B", "A" }));
            Assert.That(Selection.activeGameObject, Is.SameAs(b));
            Assert.That(Selection.gameObjects.Length, Is.EqualTo(2));

            GameObjectTools.SetSelection(_context, new string[0]);
            Assert.That(Selection.objects.Length, Is.EqualTo(0));
            Assert.That(a, Is.Not.Null);
        }

        [Test]
        public void Set_selection_with_a_missing_target_keeps_the_selection()
        {
            var a = new GameObject("A");
            Selection.activeGameObject = a;

            var error = Assert.Throws<ToolException>(() => GameObjectTools.SetSelection(_context, new[] { "/A", "/Missing" }));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(Selection.activeGameObject, Is.SameAs(a));
        }

        // ----- helpers -----

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates(System.Type type)
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == type)
                .Select(m => (m, (BridgeToolAttribute)System.Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> AllTools()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.Module.Assembly.GetName().Name == "UnityAiBridge.Tools")
                .Select(m => (m, (BridgeToolAttribute)System.Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private static ResultMessage Call(DispatcherHarness bridge, string tool, object args)
        {
            var before = bridge.Results.Count;
            bridge.Enqueue("r" + (before + 1), tool, JObject.FromObject(args));
            bridge.Update(3);
            Assert.That(bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            return bridge.Results.Last();
        }

        private static void AddUnsaved(string name, string scene)
        {
            var target = SceneManager.GetSceneByPath(scene);
            SceneManager.MoveGameObjectToScene(new GameObject(name), target);
            EditorSceneManager.MarkSceneDirty(target);
        }

        private static string ProjectRoot()
        {
            return Path.GetDirectoryName(Application.dataPath);
        }

        private static string Full(string path)
        {
            return Path.Combine(ProjectRoot(), path);
        }

        private static GameObject Child(string name, Transform parent)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            return go;
        }

        private static void EnsureFolder()
        {
            if (!AssetDatabase.IsValidFolder(Folder))
            {
                AssetDatabase.CreateFolder("Assets", "AiBridgeSceneManagementTests");
            }
        }

        /// <summary>Makes a scene file with one object, then leaves the editor in a fresh unsaved scene when <paramref name="keepOpen"/> is false.</summary>
        private static string SavedScene(string name, string objectName, bool keepOpen = true)
        {
            EnsureFolder();
            var path = $"{Folder}/{name}.unity";
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            if (objectName != null)
            {
                new GameObject(objectName);
            }

            Assert.That(EditorSceneManager.SaveScene(scene, path), Is.True);
            if (!keepOpen)
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            }

            return path;
        }

        /// <summary>Plays a version control system that does not let Unity write a file.</summary>
        private sealed class SaveBlocker : AssetModificationProcessor
        {
            public static string Blocked { get; set; }

            private static string[] OnWillSaveAssets(string[] paths)
            {
                return Blocked == null ? paths : paths.Where(p => p != Blocked).ToArray();
            }
        }
    }
}
