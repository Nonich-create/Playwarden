using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.BuiltinTools;
using UnityAiBridge.Editor.History;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Editor.Tests.Registry;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests.History
{
    /// <summary>The checkpoint tools in the open project, through the real dispatcher.</summary>
    [Category("Slow")]
    public class CheckpointToolsTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.checkpoints";
        private const string Folder = "Assets/AiBridgeCheckpointTests";
        private const string Scene = Folder + "/Level.unity";
        private const string Wood = Folder + "/Wood.mat";

        private DispatcherHarness _bridge;
        private CheckpointStore _store;
        private CheckpointService _service;
        private Func<CheckpointService> _previousService;
        private bool _busy;
        private TimeSpan _previousIdle;
        private string _previousDomain;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeCheckpointTests");
            AssetDatabase.CreateAsset(new Material(Shader.Find("Sprites/Default")), Wood);
            new GameObject("Wall");
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Scene);
            Undo.ClearAll();
            _previousService = CheckpointTools.Service;
            _previousIdle = CheckpointTools.IdleLimit;
            _previousDomain = CheckpointTools.DomainId;
            _bridge = new DispatcherHarness(PrefsKey, Tools(), ProjectRoot(), recordChanges: true);
            _bridge.Policy.SetLevel(AccessLevel.Administrative, true);
            Connect();
            CheckpointTools.Service = () => _service;
            _busy = false;
            // The clock may stand still between two polls.
            CheckpointTools.IdleLimit = TimeSpan.FromTicks(-1);
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            CheckpointTools.Service = _previousService;
            CheckpointTools.IdleLimit = _previousIdle;
            CheckpointTools.DomainId = _previousDomain;
            SaveBlocker.Blocked = null;
            _bridge.Dispose();
            StageUtility.GoToMainStage();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        [TestCase("create_checkpoint", AccessLevel.AssetWrite, false, false)]
        [TestCase("list_checkpoints", AccessLevel.ReadOnly, false, true)]
        [TestCase("restore_checkpoint", AccessLevel.Administrative, true, false)]
        [TestCase("delete_checkpoint", AccessLevel.AssetWrite, true, true)]
        public void Tool_has_its_level_and_mode(string name, AccessLevel access, bool destructive, bool inPlayMode)
        {
            var tool = _bridge.Invoker.Prepare(
                name,
                name == "create_checkpoint" ? new JObject { ["name"] = "x" } : name == "list_checkpoints" ? null : new JObject { ["id"] = "x" }).Tool;

            Assert.That(tool.Access, Is.EqualTo(access));
            Assert.That(tool.ToDescriptor().Destructive, Is.EqualTo(destructive));
            Assert.That(tool.UsesUndo, Is.False);
            if (inPlayMode)
            {
                Assert.DoesNotThrow(() => ToolInvoker.CheckMode(tool, true));
            }
            else
            {
                Assert.That(Assert.Throws<ToolException>(() => ToolInvoker.CheckMode(tool, true)).Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            }
        }

        [Test]
        public void Restore_needs_the_administrative_level()
        {
            _bridge.Policy.SetLevel(AccessLevel.Administrative, false);

            Assert.That(
                Assert.Throws<ToolException>(() => _bridge.Invoker.Prepare("restore_checkpoint", new JObject { ["id"] = "x" })).Code,
                Is.EqualTo(ToolErrorCodes.AccessDenied));
        }

        // ----- create_checkpoint -----

        [Test]
        public void Checkpoint_has_the_unsaved_work_in_scenes_and_assets()
        {
            AddToScene("Unsaved");
            var material = AssetDatabase.LoadAssetAtPath<Material>(Wood);
            material.renderQueue = 2345;
            EditorUtility.SetDirty(material);

            var data = Ok("create_checkpoint", new { name = "work" });

            Assert.That(data["saved"].Select(s => (string)s), Is.EquivalentTo(new[] { Scene, Wood }));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
            var checkpoint = _store.Read((string)data["checkpoint"]["id"]);
            Assert.That(Content(checkpoint, Scene), Does.Contain("m_Name: Unsaved"));
            Assert.That(Content(checkpoint, Wood), Does.Contain("m_CustomRenderQueue: 2345"));
            Assert.That(checkpoint.Scenes.Select(s => (s.Path, s.Loaded, s.Active)), Is.EqualTo(new[] { (Scene, true, true) }));
            Assert.That(checkpoint.Files.Select(f => f.Path), Does.Contain(Scene + ".meta").And.Contain("Packages/manifest.json").And.Contain("ProjectSettings/ProjectVersion.txt"));
            Assert.That((long)data["checkpoint"]["bytes"], Is.EqualTo(checkpoint.Files.Sum(f => f.Size)).And.GreaterThan(0));
            Assert.That((int)data["checkpoint"]["files"], Is.EqualTo(checkpoint.Files.Count));
        }

        [TestCase("create_checkpoint")]
        [TestCase("restore_checkpoint")]
        public void Scene_without_a_path_is_refused(string tool)
        {
            var id = Create();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            new GameObject("Never saved");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());

            var error = Call(tool, tool == "create_checkpoint" ? new { name = "x" } : (object)new { id }).Error;

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.SceneDirty), error.Message);
            Assert.That(error.Hint, Does.Contain("save_scene"));
            Assert.That(GameObject.Find("Never saved"), Is.Not.Null);
            Assert.That(_store.List(out _).Count, Is.EqualTo(1));
        }

        [Test]
        public void Empty_scene_without_a_path_has_nothing_to_lose()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            Ok("create_checkpoint", new { name = "empty" });
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Work_that_unity_does_not_save_stops_the_checkpoint(bool scene)
        {
            AddToScene("Unsaved");
            var material = AssetDatabase.LoadAssetAtPath<Material>(Wood);
            material.renderQueue = 2345;
            EditorUtility.SetDirty(material);
            SaveBlocker.Blocked = scene ? Scene : Wood;

            var error = Call("create_checkpoint", new { name = "x" }).Error;

            Assert.That(error.Message, Does.Contain(SaveBlocker.Blocked).And.Contain("No checkpoint was made"));
            Assert.That(error.Message.Contains("were saved before that"), Is.EqualTo(!scene));
            Assert.That(_store.List(out _), Is.Empty);
        }

        [Test]
        public void Read_only_scene_with_changes_is_refused_before_anything_is_saved()
        {
            AddToScene("Unsaved");
            File.SetAttributes(Scene, FileAttributes.ReadOnly);
            try
            {
                var error = Call("create_checkpoint", new { name = "x" }).Error;

                Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.SceneDirty));
                Assert.That(error.Message, Does.Contain("read-only"));
                Assert.That(SceneManager.GetActiveScene().isDirty, Is.True);
            }
            finally
            {
                File.SetAttributes(Scene, FileAttributes.Normal);
            }
        }

        [Test]
        public void Prefab_open_with_unsaved_changes_is_refused()
        {
            var go = new GameObject("Enemy");
            PrefabUtility.SaveAsPrefabAsset(go, Folder + "/Enemy.prefab");
            UnityEngine.Object.DestroyImmediate(go);
            var id = Create();
            var stage = PrefabStageUtility.OpenPrefab(Folder + "/Enemy.prefab");
            stage.prefabContentsRoot.name = "Changed";
            EditorSceneManager.MarkSceneDirty(stage.scene);
            try
            {
                Assert.That(Call("create_checkpoint", new { name = "x" }).Error.Code, Is.EqualTo(ToolErrorCodes.SceneDirty));
                Assert.That(Call("restore_checkpoint", new { id }).Error.Code, Is.EqualTo(ToolErrorCodes.SceneDirty));
                Assert.That(PrefabStageUtility.GetCurrentPrefabStage(), Is.Not.Null);
            }
            finally
            {
                stage.ClearDirtiness();
            }
        }

        [TestCase("")]
        [TestCase("two\nlines")]
        public void Name_must_be_a_line(string name)
        {
            Assert.That(Call("create_checkpoint", new { name }).Error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
        }

        // ----- restore_checkpoint -----

        [Test]
        public void Scene_and_files_are_as_they_were_and_the_restore_can_be_taken_back()
        {
            var id = Create();
            var before = Snapshot();
            AddToScene("Later");
            var material = AssetDatabase.LoadAssetAtPath<Material>(Wood);
            material.renderQueue = 2345;
            EditorUtility.SetDirty(material);
            AssetDatabase.CreateAsset(new Material(Shader.Find("Sprites/Default")), Folder + "/New.mat");

            var data = Ok("restore_checkpoint", new { id });

            Assert.That(Snapshot(), Is.EqualTo(before));
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(Scene));
            Assert.That(GameObject.Find("Wall"), Is.Not.Null);
            Assert.That(GameObject.Find("Later"), Is.Null);
            Assert.That(AssetDatabase.LoadAssetAtPath<Material>(Wood).renderQueue, Is.Not.EqualTo(2345), "Unity has loaded the old file.");
            Assert.That(AssetDatabase.AssetPathExists(Folder + "/New.mat"), Is.False);
            Assert.That(((int)data["createdFiles"], (int)data["changedFiles"], (int)data["deletedFiles"]), Is.EqualTo((0, 2, 2)));
            Assert.That(data["openScenes"].Select(s => (string)s), Is.EqualTo(new[] { Scene }));
            Assert.That(data["saved"].Select(s => (string)s), Is.EquivalentTo(new[] { Scene, Wood }));

            // The unsaved work is in the automatic checkpoint.
            var back = Ok("restore_checkpoint", new { id = (string)data["automaticCheckpoint"] });

            Assert.That(GameObject.Find("Later"), Is.Not.Null);
            Assert.That(AssetDatabase.LoadAssetAtPath<Material>(Wood).renderQueue, Is.EqualTo(2345));
            Assert.That(AssetDatabase.AssetPathExists(Folder + "/New.mat"), Is.True);
            Assert.That((int)back["createdFiles"], Is.EqualTo(2));
        }

        [Test]
        public void Deleted_asset_comes_back_with_its_guid_and_the_references_to_it()
        {
            GameObject.Find("Wall").AddComponent<MeshRenderer>().sharedMaterial = AssetDatabase.LoadAssetAtPath<Material>(Wood);
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene());
            var guid = AssetDatabase.AssetPathToGUID(Wood);
            var id = Create();
            AssetDatabase.DeleteAsset(Wood);

            Ok("restore_checkpoint", new { id });

            Assert.That(AssetDatabase.AssetPathToGUID(Wood, AssetPathToGUIDOptions.OnlyExistingAssets), Is.EqualTo(guid));
            Assert.That(AssetDatabase.GetAssetPath(GameObject.Find("Wall").GetComponent<MeshRenderer>().sharedMaterial), Is.EqualTo(Wood));
        }

        [Test]
        public void Settings_in_the_memory_of_the_editor_follow_their_files()
        {
            const string Tag = "AiBridgeCheckpointTag";
            InternalEditorUtility.RemoveTag(Tag);
            var id = Create();
            var file = File.ReadAllText("ProjectSettings/TagManager.asset");
            using var original = new KeptSettings("TagManager.asset");
            InternalEditorUtility.AddTag(Tag);
            try
            {
                Ok("restore_checkpoint", new { id });

                Assert.That(InternalEditorUtility.tags, Does.Not.Contain(Tag));
                AssetDatabase.SaveAssets();
                Assert.That(File.ReadAllText("ProjectSettings/TagManager.asset"), Is.EqualTo(file), "The old value must not be written again.");
            }
            finally
            {
                InternalEditorUtility.RemoveTag(Tag);
                AssetDatabase.SaveAssets();
            }
        }

        [Test]
        public void Player_and_build_settings_in_memory_are_those_of_the_checkpoint()
        {
            var company = PlayerSettings.companyName;
            var scenes = EditorBuildSettings.scenes;
            using var original = new KeptSettings("ProjectSettings.asset", "EditorBuildSettings.asset");
            var id = Create();
            PlayerSettings.companyName = "Changed later";
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(Scene, true) };
            try
            {
                Ok("restore_checkpoint", new { id });

                Assert.That(PlayerSettings.companyName, Is.EqualTo(company));
                Assert.That(EditorBuildSettings.scenes.Length, Is.EqualTo(scenes.Length));
                AssetDatabase.SaveAssets();
                Assert.That((string)Ok("restore_checkpoint", new { id })["notes"].Single(), Does.Contain("Nothing was changed"));
            }
            finally
            {
                PlayerSettings.companyName = company;
                EditorBuildSettings.scenes = scenes;
                AssetDatabase.SaveAssets();
            }
        }

        [Test]
        public void Scenes_that_are_gone_are_named_and_those_of_the_checkpoint_are_opened()
        {
            var second = Folder + "/Second.unity";
            var id = Create();
            EditorSceneManager.SaveScene(EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single), second);

            var data = Ok("restore_checkpoint", new { id });

            Assert.That(File.Exists(second), Is.False);
            Assert.That(data["openScenes"].Select(s => (string)s), Is.EqualTo(new[] { Scene }));
            Assert.That((string)data["notes"].Single(), Does.Contain(second));
        }

        [Test]
        public void Several_scenes_are_opened_as_they_were()
        {
            var second = Folder + "/Second.unity";
            var third = Folder + "/Third.unity";
            EditorSceneManager.SaveScene(EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single), second);
            EditorSceneManager.SaveScene(EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single), third);
            EditorSceneManager.OpenScene(Scene);
            EditorSceneManager.OpenScene(second, OpenSceneMode.Additive);
            EditorSceneManager.OpenScene(third, OpenSceneMode.AdditiveWithoutLoading);
            SceneManager.SetActiveScene(SceneManager.GetSceneByPath(second));
            var id = Create();
            File.WriteAllText(Folder + "/note.txt", "new");

            Ok("restore_checkpoint", new { id });

            Assert.That(
                EditorSceneManager.GetSceneManagerSetup().Select(s => (s.path, s.isLoaded, s.isActive)),
                Is.EqualTo(new[] { (Scene, true, false), (second, true, true), (third, false, false) }));
        }

        [Test]
        public void Nothing_to_change_leaves_the_editor_and_the_list_alone()
        {
            var id = Create();
            var wall = GameObject.Find("Wall");

            var data = Ok("restore_checkpoint", new { id });

            Assert.That(data["automaticCheckpoint"], Is.Null);
            Assert.That((string)data["notes"].Single(), Does.Contain("Nothing was changed"));
            Assert.That(wall != null, Is.True, "The scene was not opened again.");
            Assert.That(_store.List(out _).Select(c => c.Id), Is.EqualTo(new[] { id }));
        }

        [Test]
        public void Earlier_commands_cannot_be_undone_and_later_ones_can()
        {
            var id = Create();
            var earlier = Request("create_folder", new { path = Folder + "/Early" });
            var restore = Request("restore_checkpoint", new { id });
            var later = Request("create_folder", new { path = Folder + "/Late" });
            _bridge.Reload();
            Connect();
            var undo = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy);

            foreach (var request in new[] { earlier, restore })
            {
                var error = Assert.Throws<ToolException>(() => undo.Revert(request, true, false));
                Assert.That(error.Message, Does.Contain("a checkpoint was restored"), request);
                Assert.That(error.Hint, Does.Contain("list_checkpoints"));
            }

            Assert.That(undo.Revert(later, false, false).Undone.Single().RequestId, Is.EqualTo(later));
            AssetDatabase.Refresh();
            Assert.That(AssetDatabase.IsValidFolder(Folder + "/Late"), Is.False);
            var entry = _bridge.Entry(restore);
            Assert.That(entry.ChangedObjects.Select(o => (o.Target, o.Change)), Does.Contain((Folder + "/Early.meta", "deleted")), "The history tells what the restore has done.");
        }

        [Test]
        public void Oldest_of_twenty_checkpoints_can_be_restored()
        {
            var ids = new List<string>();
            for (var i = 1; i <= CheckpointStore.MaxKept; i++)
            {
                File.WriteAllText(Folder + "/version.txt", "version " + i);
                ids.Add(Create());
            }

            File.WriteAllText(Folder + "/version.txt", "version 21");
            var data = Ok("restore_checkpoint", new { id = ids[0] });

            Assert.That(File.ReadAllText(Folder + "/version.txt"), Is.EqualTo("version 1"));
            Assert.That(data["removed"].Select(c => (string)c["id"]), Is.EqualTo(new[] { ids[1] }), "Neither the restored one nor the automatic one.");
            Assert.That(_store.List(out _).Count, Is.EqualTo(CheckpointStore.MaxKept));
        }

        [Test]
        public void Failure_half_way_leaves_the_project_and_the_scenes_as_they_were()
        {
            var id = Create();
            File.WriteAllText(Folder + "/new.txt", "new");
            AddToScene("Later");
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene());
            AssetDatabase.Refresh();
            var before = Snapshot();
            _store.Changing = path =>
            {
                if (path == Scene)
                {
                    throw new IOException("the test stops it");
                }
            };

            var error = Call("restore_checkpoint", new { id }).Error;

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain("the test stops it").And.Contain("No file was restored or deleted"));
            Assert.That(Snapshot(), Is.EqualTo(before));
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(Scene));
            Assert.That(GameObject.Find("Later"), Is.Not.Null);
            Assert.That(_store.ReadState(), Is.Null);
            Assert.That(_store.List(out _).Select(c => c.Id), Is.EqualTo(new[] { id }), "A copy of the same state would push out an older one.");
        }

        [Test]
        public void Failure_of_the_automatic_checkpoint_stops_the_restore()
        {
            var id = Create();
            File.WriteAllText(Folder + "/locked.txt", "new");
            var before = Snapshot();

            ErrorInfo error;
            using (new FileStream(Folder + "/locked.txt", FileMode.Open, FileAccess.Read, FileShare.None))
            {
                error = Call("restore_checkpoint", new { id }).Error;
            }

            Assert.That(error.Message, Does.Contain("locked.txt cannot be copied").And.Contain("No file was restored or deleted"));
            Assert.That(Snapshot(), Is.EqualTo(before));
        }

        [Test]
        public void Automatic_checkpoint_is_kept_while_the_note_about_the_restore_cannot_be_deleted()
        {
            var id = Create();
            File.WriteAllText(Folder + "/new.txt", "new");
            FileStream held = null;
            _store.Changing = _ =>
            {
                held ??= new FileStream(Path.Combine(Data(), "restore.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
                throw new IOException("stopped");
            };
            try
            {
                LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("is not deleted"));
                LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("taken back as a whole"));
                Assert.That(Call("restore_checkpoint", new { id }).Error.Message, Does.Contain("No file was restored"));
            }
            finally
            {
                held?.Dispose();
            }

            var automatic = _store.ReadState().Automatic;
            Assert.That(_store.Exists(automatic), Is.True, "The note leads to it.");
            Assert.That(File.Exists(Folder + "/new.txt"), Is.True);
        }

        [Test]
        public void First_checkpoint_of_the_session_is_kept_and_removed_ones_are_named()
        {
            // Of an earlier run of the editor.
            var old = new Checkpoint { Name = "yesterday", Session = "another" };
            _store.Create(old, null, default);
            var first = Create();
            for (var i = 0; i < CheckpointStore.MaxKept - 2; i++)
            {
                Create();
            }

            BridgeLog.Clear();
            var removed = Ok("create_checkpoint", new { name = "x" })["removed"];
            Assert.That(removed.Select(c => (string)c["id"]), Is.EqualTo(new[] { old.Id }));
            Assert.That(BridgeLog.Lines().Where(l => l.Level == BridgeLogLevel.Notice).Select(l => l.Text).Single(), Does.Contain("'yesterday'").And.Contain(old.Id));

            for (var i = 0; i < 3; i++)
            {
                removed = Ok("create_checkpoint", new { name = "x" })["removed"];
                Assert.That((string)removed.Single()["id"], Is.Not.EqualTo(first));
            }

            Assert.That(_store.Exists(first), Is.True, "It is from before the work of the agent.");
            Assert.That(_store.List(out _).Count, Is.EqualTo(CheckpointStore.MaxKept));
        }

        [Test]
        public void Restore_does_not_exchange_the_bridge_itself()
        {
            // A project that is only a folder: the list of packages of the test project must not change.
            var project = Path.Combine(_bridge.Store.DataDirectory, "project");
            Directory.CreateDirectory(project + "/Packages");
            void WriteManifest(string version, string other) => File.WriteAllText(
                project + "/Packages/manifest.json", "{ \"dependencies\": { \"com.unityaibridge\": \"" + version + "\", \"other\": \"" + other + "\" } }");
            var resolved = 0;
            _store = new CheckpointStore(project, Data());
            _service = new CheckpointService(_store, _bridge.Store.Journal) { IsBusy = () => false, ResolvePackages = () => resolved++ };
            WriteManifest("1.0.0", "1.0.0");
            var id = Create();
            WriteManifest("2.0.0", "2.0.0");

            var data = Ok("restore_checkpoint", new { id });

            var manifest = JObject.Parse(File.ReadAllText(project + "/Packages/manifest.json"));
            Assert.That((string)manifest["dependencies"]["com.unityaibridge"], Is.EqualTo("2.0.0"));
            Assert.That((string)manifest["dependencies"]["other"], Is.EqualTo("1.0.0"));
            Assert.That(data["notes"].Select(n => (string)n), Has.Some.Contains("The bridge itself stays"));
            Assert.That(resolved, Is.EqualTo(1));
            Assert.That(Ok("restore_checkpoint", new { id })["notes"].Select(n => (string)n), Has.Some.Contains("Nothing was changed"));

            File.WriteAllText(project + "/Packages/manifest.json", "{ broken");
            Assert.That(Call("restore_checkpoint", new { id }).Error.Message, Does.Contain("not valid JSON").And.Contain("No file was restored"));
            Assert.That(File.ReadAllText(project + "/Packages/manifest.json"), Is.EqualTo("{ broken"));
        }

        [Test]
        public void Restore_cut_off_by_a_crash_is_shown_and_can_be_taken_back()
        {
            var id = Create();
            File.WriteAllText(Folder + "/a.txt", "new");
            File.WriteAllText(Folder + "/b.txt", "new");
            AssetDatabase.Refresh();
            var before = Snapshot();

            // As far as the crash lets it come: the first file is gone, and nothing can put it back.
            _store.Changing = path =>
            {
                if (path == Folder + "/b.txt")
                {
                    Directory.Move(Path.Combine(Data(), "blobs"), Path.Combine(Data(), "away"));
                    throw new IOException("crash");
                }
            };
            LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("stopped half-way"));
            var error = Call("restore_checkpoint", new { id }).Error;
            Directory.Move(Path.Combine(Data(), "away"), Path.Combine(Data(), "blobs"));
            Assert.That(error.Message, Does.Contain("stopped half-way"));
            Assert.That(File.Exists(Folder + "/a.txt"), Is.False);
            Assert.That(_bridge.Entry("r" + _number).RolledBack, Is.False, "The history must not tell that everything is back.");
            _bridge.Crash();
            Connect();
            LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("stopped half-way"));
            _service.ReportUnfinished();
            _service.ReportUnfinished();

            var unfinished = Ok("list_checkpoints", new { })["unfinishedRestore"];
            var automatic = (string)unfinished["automaticCheckpoint"];
            Assert.That((string)unfinished["checkpoint"], Is.EqualTo(id));
            Assert.That((string)unfinished["note"], Does.Contain("half-way"));
            Assert.That(error.Hint, Does.Contain(automatic));

            Ok("restore_checkpoint", new { id = automatic });

            Assert.That(Snapshot(), Is.EqualTo(before));
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(Scene));
            Assert.That(Ok("list_checkpoints", new { })["unfinishedRestore"], Is.Null);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Way_back_after_several_unfinished_restores_is_the_state_from_before_the_first(bool damaged)
        {
            var id = CreateWithFiles("old");
            WriteFiles("new");
            var before = Snapshot();

            var first = RestoreHalf(id, "b.txt").Hint;
            var good = _store.ReadState().Automatic;
            Assert.That(first, Does.Contain(good));
            for (var i = 0; i < CheckpointStore.MaxKept; i++)
            {
                // It becomes one of those that go first.
                Create();
            }

            if (damaged)
            {
                // Of the same length, so only the content tells it.
                var checkpoint = _store.Read(good);
                File.WriteAllText(Path.Combine(Data(), "blobs", checkpoint.Files.Single(f => f.Path == Folder + "/a.txt").Hash), "bad a");
            }

            var error = RestoreHalf(id, "c.txt");
            var second = _store.List(out _).First();
            Assert.That(second.Automatic, Is.True);
            var back = damaged ? second.Id : good;
            Assert.That(error.Hint, Does.Contain(back));
            Assert.That(error.Message, Does.Contain(back), "The window shows only the message.");
            var unfinished = Ok("list_checkpoints", new { })["unfinishedRestore"];
            Assert.That((string)unfinished["automaticCheckpoint"], Is.EqualTo(back));
            if (!damaged)
            {
                Assert.That(error.Hint + error.Message, Does.Not.Contain(second.Id));
            }

            var data = Ok("restore_checkpoint", new { id });

            Assert.That(_store.ReadState(), Is.Null);
            Assert.That(Files(), Is.EqualTo(new[] { "old a", "old b", "old c" }));
            var last = _store.List(out _).First().Id;
            Assert.That((string)data["automaticCheckpoint"], Is.EqualTo(back));
            Assert.That((string)data["halfRestoredCheckpoint"], Is.EqualTo(last));
            Assert.That(_store.Exists(back), Is.True);
            if (!damaged)
            {
                data = Ok("restore_checkpoint", new { id = good });
                Assert.That(Snapshot(), Is.EqualTo(before));
                Assert.That(data["halfRestoredCheckpoint"], Is.Null, "Nothing is unfinished any more.");
            }
        }

        [Test]
        public void Way_back_is_told_also_when_somebody_else_has_finished_the_restore()
        {
            var id = CreateWithFiles("old");
            WriteFiles("new");
            RestoreHalf(id, "b.txt");
            var good = _store.ReadState().Automatic;
            WriteFiles("old");

            var data = Ok("restore_checkpoint", new { id });

            Assert.That((string)data["notes"].Single(), Does.Contain("Nothing was changed"));
            Assert.That((string)data["automaticCheckpoint"], Is.EqualTo(good));
            Assert.That(_store.ReadState(), Is.Null);
        }

        [Test]
        public void Going_back_to_the_state_from_before_an_unfinished_restore_ends_it()
        {
            var id = CreateWithFiles("old");
            WriteFiles("new");
            RestoreHalf(id, "b.txt");
            var good = _store.ReadState().Automatic;

            var data = Ok("restore_checkpoint", new { id = good });

            Assert.That(Files(), Is.EqualTo(new[] { "new a", "new b", "new c" }));
            Assert.That(data["automaticCheckpoint"], Is.Null, "It is the state that the project has now.");
            Assert.That(_store.Exists((string)data["halfRestoredCheckpoint"]), Is.True);
            Assert.That(_store.ReadState(), Is.Null);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Restored_files_are_on_the_disk_itself_before_the_note_says_that_all_are_in_place(bool works)
        {
            var id = CreateWithFiles("old");
            WriteFiles("new");
            var flushed = new System.Collections.Concurrent.ConcurrentQueue<(string Path, string Text, RestorePhase? Phase)>();
            _store.Flushing = path =>
            {
                flushed.Enqueue((path, File.ReadAllText(path), _store.ReadState()?.Phase));
                if (!works)
                {
                    throw new IOException("the disk is gone");
                }
            };
            _busy = false;
            _bridge.Enqueue("restore", "restore_checkpoint", JObject.FromObject(new { id }));
            _store.Changing = _ => _busy = true;
            _bridge.Update();

            Assert.That(_store.ReadState().Phase, Is.EqualTo(works ? RestorePhase.Importing : RestorePhase.Changing), "Without it the note must not tell more than is sure.");
            Assert.That(flushed.Select(f => f.Phase).Distinct(), Is.EqualTo(new RestorePhase?[] { RestorePhase.Changing }));
            if (works)
            {
                Assert.That(
                    flushed.Select(f => (f.Path, f.Text)),
                    Is.EquivalentTo(new[] { "a", "b", "c" }.Select(n => ($"{Folder}/{n}.txt", "old " + n))));
            }

            _busy = false;
            _bridge.Update(5);
            Assert.That(_bridge.Results.Single(r => r.RequestId == "restore").Ok, Is.True);
            Assert.That(_store.ReadState(), Is.Null);
        }

        [Test]
        public void Cancel_right_after_a_failure_half_way_does_not_hide_it()
        {
            var id = CreateWithFiles("old");
            WriteFiles("new");

            var error = RestoreHalf(id, "b.txt", true);

            Assert.That(error.Code, Is.EqualTo(ErrorCodes.Cancelled));
            Assert.That(error.Message, Does.Contain("stopped half-way").And.Contain(_store.ReadState().Automatic));
            Assert.That(error.Hint, Does.Contain("restore_checkpoint"));
        }

        [Test]
        public void Automatic_checkpoint_of_an_unfinished_restore_is_kept_until_it_is_deleted_by_name()
        {
            var automatic = Create();
            _store.WriteState(new RestoreState { Checkpoint = "c", Automatic = automatic, RequestId = "gone", Phase = RestorePhase.Changing });
            for (var i = 0; i < CheckpointStore.MaxKept + 2; i++)
            {
                Create();
            }

            Assert.That(_store.Exists(automatic), Is.True);
            Ok("delete_checkpoint", new { id = automatic });
            Assert.That(Ok("list_checkpoints", new { })["unfinishedRestore"], Is.Null);
        }

        [Test]
        public void Restore_waits_for_changed_scripts_before_it_opens_the_scenes()
        {
            // Unity does not compile what is in such a folder.
            Directory.CreateDirectory(Folder + "/Code~");
            File.WriteAllText(Folder + "/Code~/A.cs", "old");
            var id = Create();
            File.WriteAllText(Folder + "/Code~/A.cs", "new");
            CheckpointTools.IdleLimit = TimeSpan.FromHours(1);
            _store.Changing = _ => _busy = true;

            _bridge.Enqueue("restore", "restore_checkpoint", JObject.FromObject(new { id }));
            _bridge.Update(5);

            Assert.That(_bridge.Entry("restore").Status, Is.EqualTo(CommandStatus.Waiting));
            Assert.That(File.ReadAllText(Folder + "/Code~/A.cs"), Is.EqualTo("old"));
            Assert.That(SceneManager.GetActiveScene().path, Is.Empty);
            Assert.That(Call("create_checkpoint", new { name = "x" }).Error.Message, Does.Contain("still being restored"));
            Assert.That(Call("restore_checkpoint", new { id }).Error.Message, Does.Contain("still being restored"));
            Assert.That(Call("delete_checkpoint", new { id }).Error.Message, Does.Contain("still being restored"));
            Assert.That((string)Ok("list_checkpoints", new { })["unfinishedRestore"]["note"], Does.Contain("going on"));

            _busy = false;
            _bridge.Update(5);
            Assert.That(_bridge.Entry("restore").Status, Is.EqualTo(CommandStatus.Waiting), "Between the compilation and the reload the editor looks idle.");
            _bridge.Reload();
            Connect();
            CheckpointTools.DomainId = "next";
            var inbox = new List<BridgeMessage>();
            _bridge.Query("restore", inbox);
            _bridge.Update(5);

            Assert.That(inbox.OfType<ResultMessage>().Single().Ok, Is.True);
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(Scene));
            Assert.That(_store.ReadState(), Is.Null);
        }

        [Test]
        public void Scenes_opened_meanwhile_are_not_closed()
        {
            Directory.CreateDirectory(Folder + "/Code~");
            File.WriteAllText(Folder + "/Code~/A.cs", "old");
            var id = Create();
            File.WriteAllText(Folder + "/Code~/A.cs", "new");
            _store.Changing = _ => _busy = true;
            _bridge.Enqueue("restore", "restore_checkpoint", JObject.FromObject(new { id }));
            _bridge.Update(3);
            var go = new GameObject("Work of the user");

            _busy = false;
            _bridge.Update(5);

            var result = _bridge.Results.Single(r => r.RequestId == "restore");
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            Assert.That(go != null, Is.True);
            Assert.That((string)result.Data["notes"].Single(), Does.Contain(Scene).And.Contain("open_scene"));
        }

        [Test]
        public void Cancelled_wait_tells_that_the_files_are_restored()
        {
            Directory.CreateDirectory(Folder + "/Code~");
            File.WriteAllText(Folder + "/Code~/A.cs", "old");
            var id = Create();
            File.WriteAllText(Folder + "/Code~/A.cs", "new");
            _store.Changing = _ => _busy = true;
            _bridge.Enqueue("restore", "restore_checkpoint", JObject.FromObject(new { id }));
            _bridge.Update(3);

            _bridge.Dispatcher.Cancel("restore");
            _bridge.Update(3);

            var error = _bridge.Results.Single(r => r.RequestId == "restore").Error;
            Assert.That(error.Code, Is.EqualTo(ErrorCodes.Cancelled));
            Assert.That(error.Message, Does.Contain("were restored already").And.Not.Contain("could not stop"));
            Create();
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Emergency_stop_during_the_wait_opens_the_scenes_or_tells_the_user_which_ones(bool busy)
        {
            Directory.CreateDirectory(Folder + "/Code~");
            File.WriteAllText(Folder + "/Code~/A.cs", "old");
            var id = Create();
            File.WriteAllText(Folder + "/Code~/A.cs", "new");
            CheckpointTools.IdleLimit = TimeSpan.FromHours(1);
            _store.Changing = _ => _busy = true;
            _bridge.Enqueue("restore", "restore_checkpoint", JObject.FromObject(new { id }));
            _bridge.Update(3);
            Assert.That(SceneManager.GetActiveScene().path, Is.Empty);
            if (!busy)
            {
                _busy = false;
                CheckpointTools.DomainId = "next";
            }

            BridgeLog.Clear();
            _bridge.Dispatcher.CancelAll("the user", true);
            _bridge.Update(3);

            var error = _bridge.Results.Single(r => r.RequestId == "restore").Error;
            var notices = BridgeLog.Lines().Where(l => l.Level == BridgeLogLevel.Notice).Select(l => l.Text).ToList();
            if (busy)
            {
                Assert.That(SceneManager.GetActiveScene().path, Is.Empty, "The old classes would drop values.");
                Assert.That(notices.Single(), Does.Contain(Scene).And.Contain("'state'").And.Contain(_store.List(out var _).First().Id));
                Assert.That(error.Message, Does.Contain("open_scene").And.Contain(Scene));
            }
            else
            {
                Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(Scene));
                Assert.That(notices, Is.Empty);
                Assert.That(error.Message, Does.Contain("open again: " + Scene));
            }
        }

        [Test]
        public void Restore_is_refused_while_another_operation_waits_and_for_another_version_of_unity()
        {
            var id = Create();
            _bridge.Store.Journal.Start("other", "recompile", null, false, null, AccessLevel.ScriptWrite);
            Assert.That(Call("restore_checkpoint", new { id }).Error.Message, Does.Contain("'recompile' is not finished"));
            _bridge.Store.Journal.Finish("other", CommandStatus.Succeeded, new ResultMessage { RequestId = "other", Ok = true }, false);

            _service.UnityVersion = "7000.1.0f1";
            var error = Call("restore_checkpoint", new { id }).Error;
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(error.Message, Does.Contain(Application.unityVersion).And.Contain("7000.1.0f1"));
        }

        // ----- list_checkpoints, delete_checkpoint -----

        [Test]
        public void List_gives_the_newest_first_and_delete_removes_one()
        {
            var first = (string)Ok("create_checkpoint", new { name = " first " })["checkpoint"]["id"];
            var second = Create();

            var list = Ok("list_checkpoints", new { });
            Ok("delete_checkpoint", new { id = second });

            Assert.That(list["checkpoints"].Select(c => (string)c["id"]), Is.EqualTo(new[] { second, first }));
            Assert.That((string)list["checkpoints"][1]["name"], Is.EqualTo("first"));
            Assert.That((long)list["storeBytes"], Is.GreaterThan(0));
            Assert.That(Ok("list_checkpoints", new { })["checkpoints"].Count(), Is.EqualTo(1));
            Assert.That(Call("delete_checkpoint", new { id = second }).Error.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(Call("restore_checkpoint", new { id = second }).Error.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
        }

        [Test]
        public void Bridge_is_left_out_only_when_it_is_a_part_of_the_project()
        {
            var project = ProjectRoot();

            Assert.That(CheckpointService.RelativeFolder(project, project + "/Packages/embedded"), Is.EqualTo(new[] { "Packages/embedded" }));
            Assert.That(CheckpointService.RelativeFolder(project, project + "2/Packages/x"), Is.Empty);
            Assert.That(CheckpointService.FindBridgeFolder(), Is.Empty, "The test project takes it from another folder.");
        }

        // ----- helpers -----

        private static IEnumerable<(System.Reflection.MethodInfo, BridgeToolAttribute)> Tools()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(CheckpointTools) || m.DeclaringType == typeof(AssetEditTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute))));
        }

        // The journal is another object after a reload.
        private void Connect()
        {
            _store = new CheckpointStore(ProjectRoot(), Data());
            _service = new CheckpointService(_store, _bridge.Store.Journal) { IsBusy = () => _busy };
        }

        private string Data()
        {
            return Path.Combine(_bridge.Store.DataDirectory, "checkpoints");
        }

        private ResultMessage Call(string tool, object args)
        {
            var id = "r" + ++_number;
            _bridge.Enqueue(id, tool, JObject.FromObject(args));
            _bridge.Update(8);
            var result = _bridge.Results.SingleOrDefault(r => r.RequestId == id);
            Assert.That(result, Is.Not.Null, tool + " gave no answer.");
            return result;
        }

        private JToken Ok(string tool, object args)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.True, tool + ": " + result.Error?.Message);
            return result.Data;
        }

        private string Request(string tool, object args)
        {
            Ok(tool, args);
            return "r" + _number;
        }

        private string Create()
        {
            return (string)Ok("create_checkpoint", new { name = "state" })["checkpoint"]["id"];
        }

        private string CreateWithFiles(string text)
        {
            WriteFiles(text);
            AssetDatabase.Refresh();
            return Create();
        }

        private static void WriteFiles(string text)
        {
            foreach (var name in new[] { "a", "b", "c" })
            {
                File.WriteAllText($"{Folder}/{name}.txt", $"{text} {name}");
            }
        }

        private static string[] Files()
        {
            return new[] { "a", "b", "c" }.Select(n => File.ReadAllText($"{Folder}/{n}.txt")).ToArray();
        }

        // Fails at the file, and what was restored before it cannot be put back.
        private ErrorInfo RestoreHalf(string id, string file, bool cancel = false)
        {
            var blobs = Path.Combine(Data(), "blobs");
            var away = Path.Combine(Data(), "away");
            _store.Changing = path =>
            {
                if (path == Folder + "/" + file)
                {
                    Directory.Move(blobs, away);
                    throw new IOException("crash");
                }
            };
            LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("stopped half-way"));
            var request = "half" + ++_number;
            _bridge.Enqueue(request, "restore_checkpoint", JObject.FromObject(new { id }));
            _bridge.Update();
            Directory.Move(away, blobs);
            _store.Changing = null;
            if (cancel)
            {
                _bridge.Dispatcher.Cancel(request);
            }

            _bridge.Update(8);
            var error = _bridge.Results.Single(r => r.RequestId == request).Error;
            Assert.That(error.Message, Does.Contain("half-way"));
            return error;
        }

        private string Content(Checkpoint checkpoint, string path)
        {
            return File.ReadAllText(Path.Combine(Data(), "blobs", checkpoint.Files.Single(f => f.Path == path).Hash));
        }

        private static void AddToScene(string name)
        {
            new GameObject(name);
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
        }

        private static List<string> Snapshot()
        {
            return new[] { "Assets", "Packages", "ProjectSettings" }
                .SelectMany(root => Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories))
                .Select(e => e.Replace('\\', '/') + (File.Exists(e) ? " = " + FileBackupService.HashOf(e) : "/")).OrderBy(e => e, StringComparer.Ordinal).ToList();
        }

        private static string ProjectRoot()
        {
            return Path.GetDirectoryName(Application.dataPath);
        }

        // Unity writes more than was changed: the files of the test project must not differ after every run.
        private sealed class KeptSettings : IDisposable
        {
            private readonly Dictionary<string, byte[]> _files;

            public KeptSettings(params string[] names)
            {
                _files = names.ToDictionary(n => "ProjectSettings/" + n, n => File.ReadAllBytes("ProjectSettings/" + n));
            }

            public void Dispose()
            {
                foreach (var file in _files)
                {
                    File.WriteAllBytes(file.Key, file.Value);
                }

                AssetDatabase.Refresh();
            }
        }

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
