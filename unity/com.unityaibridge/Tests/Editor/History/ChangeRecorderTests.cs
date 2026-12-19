using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.History;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Editor.Tests.Registry;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests.History
{
    /// <summary>
    /// What a command has changed, collected from Undo, from the events of Unity, from the file copies and from the tool itself.
    /// Commands run through the real dispatcher in the real editor, and the tests that need the events of Unity wait for frames.
    /// </summary>
    public class ChangeRecorderTests
    {
        private const string Folder = "Assets/AiBridgeHistoryTests";
        private const string PrefsKey = "UnityAiBridge.tests.history";
        private const string Unknown = "(object of an unknown name)";

        private DispatcherHarness _bridge;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeHistoryTests");
            Undo.ClearAll();
            var tools = TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(GameObjectTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute))))
                .Concat(new[]
                {
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Nothing)),
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Look), new BridgeToolAttribute(nameof(Methods.Look), "Test tool") { Access = AccessLevel.ReadOnly }),
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.WriteFile)),
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.CreateObjects)),
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.CreateTree)),
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.CreateAndDelete)),
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.CreateAndFail)),
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.DeleteQuietly)),
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.CreateAndReport)),
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Report)),
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.DeleteAndReport))
                })
                .ToList();
            _bridge = new DispatcherHarness(PrefsKey, tools, ProjectRoot(), recordChanges: true);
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

        // ----- objects -----

        [UnityTest]
        public IEnumerator Created_object_is_listed_by_its_path()
        {
            var id = Run("create_game_object", new { name = "Hero" });
            yield return Settle();

            var entry = _bridge.Entry(id);
            Assert.That(entry.ChangedObjects.Select(o => (o.Target, o.Change)), Is.EqualTo(new[] { ("/Hero", "created") }));
            Assert.That(entry.Summary, Is.EqualTo("Created 1 object."));
            Assert.That(entry.ChangedFiles, Is.Null);
        }

        [UnityTest]
        public IEnumerator Created_object_with_children_tells_how_many_are_below_it()
        {
            var id = Run("CreateTree");
            yield return Settle();

            var created = _bridge.Entry(id).ChangedObjects.Single();
            Assert.That((created.Target, created.Change), Is.EqualTo(("/Tree", "created")));
            Assert.That(created.Details, Is.EqualTo(new[] { "with 2 objects below it" }));
            Assert.That(_bridge.Entry(id).Summary, Is.EqualTo("Created 1 object."));
        }

        [UnityTest]
        public IEnumerator Changed_field_is_listed_with_its_old_and_new_value()
        {
            new GameObject("Hero");
            Undo.ClearAll();

            var id = Run("set_transform", new { target = "/Hero", position = new { x = 1, y = 2, z = 3 } });
            yield return Settle();

            var entry = _bridge.Entry(id);
            var changed = entry.ChangedObjects.Single();
            Assert.That((changed.Target, changed.Change), Is.EqualTo(("/Hero", "changed")));
            Assert.That(changed.Details, Has.Some.Contain("Transform.m_LocalPosition.y: 0 -> 2"));
            Assert.That(entry.Summary, Is.EqualTo("Changed 1 object."));
        }

        [UnityTest]
        public IEnumerator Deleted_object_is_named_by_the_tool_that_deletes_it()
        {
            var hero = new GameObject("Hero");
            new GameObject("Shield").transform.SetParent(hero.transform);
            Undo.ClearAll();

            var id = Run("delete_game_object", new { target = "/Hero" });
            yield return Settle();

            var entry = _bridge.Entry(id);
            Assert.That(entry.ChangedObjects.Select(o => (o.Target, o.Change, o.Count)), Is.EqualTo(new[] { ("/Hero", "deleted", (int?)null) }));
            Assert.That(entry.Summary, Is.EqualTo("Deleted 1 object."));
        }

        [UnityTest]
        public IEnumerator Deleted_object_of_a_tool_that_does_not_tell_has_no_name_but_is_counted()
        {
            new GameObject("Victim");
            new GameObject("Victim");
            Undo.ClearAll();

            var id = Run("DeleteQuietly", new { name = "Victim" });
            yield return Settle();

            var entry = _bridge.Entry(id);
            var deleted = entry.ChangedObjects.Single();
            Assert.That((deleted.Target, deleted.Change, deleted.Count), Is.EqualTo((Unknown, "deleted", (int?)null)));
            Assert.That(entry.Summary, Is.EqualTo("Deleted 1 object."));
        }

        [UnityTest]
        public IEnumerator Object_that_was_made_by_an_earlier_command_is_named_when_it_is_deleted_quietly()
        {
            Run("create_game_object", new { name = "Hero" });
            yield return Settle();

            var id = Run("DeleteQuietly", new { name = "Hero" });
            yield return Settle();

            Assert.That(_bridge.Entry(id).ChangedObjects.Select(o => (o.Target, o.Change)), Is.EqualTo(new[] { ("/Hero", "deleted") }));
        }

        [UnityTest]
        public IEnumerator Object_that_a_command_makes_and_deletes_is_not_listed()
        {
            var id = Run("CreateAndDelete", new { name = "Gone" });
            yield return Settle();

            Assert.That(_bridge.Entry(id).ChangedObjects, Is.Null);
            Assert.That(_bridge.Entry(id).Summary, Is.Null);
        }

        [UnityTest]
        public IEnumerator Report_of_the_tool_and_the_events_of_Unity_are_one_entry()
        {
            var id = Run("CreateAndReport", new { name = "Dup" });
            yield return Settle();

            var entry = _bridge.Entry(id);
            Assert.That(entry.ChangedObjects.Select(o => (o.Target, o.Change)), Is.EqualTo(new[] { ("/Dup", "created") }));
            Assert.That(entry.Summary, Is.EqualTo("Created 1 object."));
        }

        [UnityTest]
        public IEnumerator Tool_reports_a_change_that_Unity_does_not_show()
        {
            var id = Run("Report", new { target = "/Setting", before = "off", after = "on" });
            yield return Settle();

            var changed = _bridge.Entry(id).ChangedObjects.Single();
            Assert.That((changed.Target, changed.Change, changed.Details.Single()), Is.EqualTo(("/Setting", "changed", "off -> on")));
        }

        [UnityTest]
        public IEnumerator Named_delete_of_the_tool_takes_the_place_of_the_object_without_a_name()
        {
            new GameObject("Old");
            Undo.ClearAll();

            var id = Run("DeleteAndReport", new { name = "Old" });
            yield return Settle();

            var entry = _bridge.Entry(id);
            Assert.That(entry.ChangedObjects.Select(o => (o.Target, o.Change)), Is.EqualTo(new[] { ("/Old", "deleted") }), "Not twice.");
            Assert.That(entry.Summary, Is.EqualTo("Deleted 1 object."));
        }

        [UnityTest]
        public IEnumerator Long_list_is_cut_and_says_how_much_is_left()
        {
            var id = Run("CreateObjects", new { count = ChangeRecorder.MaxObjects + 5 });
            yield return Settle();

            var entry = _bridge.Entry(id);
            Assert.That(entry.ChangedObjects.Count, Is.EqualTo(ChangeRecorder.MaxObjects));
            Assert.That(entry.ObjectsOmitted, Is.EqualTo(5));
            Assert.That(entry.Summary, Is.EqualTo($"Created {ChangeRecorder.MaxObjects + 5} objects."));
        }

        [UnityTest]
        public IEnumerator Command_that_failed_and_was_reverted_has_no_changes()
        {
            var id = Run("CreateAndFail", succeeds: false);
            yield return Settle();

            Assert.That(_bridge.Entry(id).RolledBack, Is.True);
            Assert.That(_bridge.Entry(id).ChangedObjects, Is.Null);
            Assert.That(_bridge.Entry(id).Summary, Is.Null);
            Assert.That(GameObject.Find("Doomed"), Is.Null);
        }

        // ----- files -----

        [UnityTest]
        public IEnumerator Created_changed_and_deleted_files_are_listed()
        {
            var changed = Folder + "/Changed.txt";
            var deleted = Folder + "/Deleted.txt";
            File.WriteAllText(Full(changed), "old");
            File.WriteAllText(Full(deleted), "old");
            AssetDatabase.Refresh();

            var created = Run("WriteFile", new { path = Folder + "/Created.txt", text = "new", mode = "create" });
            yield return Settle();
            var edited = Run("WriteFile", new { path = changed, text = "new", mode = "change" });
            yield return Settle();
            var removed = Run("WriteFile", new { path = deleted, text = "", mode = "delete" });
            yield return Settle();

            Assert.That(_bridge.Entry(created).ChangedFiles.Select(f => (f.Path, f.Change)), Is.EqualTo(new[] { (Folder + "/Created.txt", "created") }));
            Assert.That(_bridge.Entry(edited).ChangedFiles.Select(f => (f.Path, f.Change)), Is.EqualTo(new[] { (changed, "changed") }));
            Assert.That(_bridge.Entry(removed).ChangedFiles.Select(f => (f.Path, f.Change)), Is.EqualTo(new[] { (deleted, "deleted") }));
            Assert.That(_bridge.Entry(created).Summary, Is.EqualTo("Created 1 file."));
            Assert.That(_bridge.Entry(removed).Summary, Is.EqualTo("Deleted 1 file."));
            Assert.That(_bridge.Entry(created).ChangedObjects, Is.Null);
        }

        [UnityTest]
        public IEnumerator File_that_was_copied_and_written_back_unchanged_is_not_a_change()
        {
            var path = Folder + "/Same.txt";
            File.WriteAllText(Full(path), "same");
            AssetDatabase.Refresh();

            var id = Run("WriteFile", new { path, text = "same", mode = "change" });
            yield return Settle();

            Assert.That(_bridge.Entry(id).ChangedFiles, Is.Null);
            Assert.That(_bridge.Entry(id).Summary, Is.Null);
        }

        [UnityTest]
        public IEnumerator Created_folder_is_listed_with_a_slash()
        {
            var id = Run("WriteFile", new { path = Folder + "/Sub", text = "", mode = "folder" });
            yield return Settle();

            var entry = _bridge.Entry(id);
            Assert.That(entry.ChangedFiles.Select(f => (f.Path, f.Change)), Is.EqualTo(new[] { (Folder + "/Sub/", "created") }));
            Assert.That(entry.Summary, Is.EqualTo("Created 1 folder."));
        }

        // ----- commands -----

        [UnityTest]
        public IEnumerator Command_without_changes_leaves_nothing_in_the_journal()
        {
            var before = _bridge.Store.ReadJournal();
            var id = Run("Nothing");
            yield return Settle();

            var entry = _bridge.Entry(id);
            Assert.That(entry.ChangedObjects, Is.Null);
            Assert.That(entry.ChangedFiles, Is.Null);
            Assert.That(entry.Summary, Is.Null);
            Assert.That(_bridge.Store.ReadJournal().Substring(before.Length), Does.Not.Contain("summary"));
            Assert.That(_bridge.Store.ReadJournal().Split('\n').Count(l => l.Contains("\"" + id + "\"")), Is.EqualTo(2), "Started and finished, no third line.");
        }

        [UnityTest]
        public IEnumerator Two_commands_in_a_row_do_not_share_their_changes()
        {
            _bridge.Enqueue("a", "create_game_object", JObject.FromObject(new { name = "A" }));
            _bridge.Enqueue("b", "create_game_object", JObject.FromObject(new { name = "B" }));
            _bridge.Update();

            Assert.That(_bridge.Results.Select(r => r.RequestId), Is.EqualTo(new[] { "a" }));
            Assert.That(_bridge.Changes.IsClosing, Is.True);

            // No frame has gone by, so the events of the first command have not come: the second one must not start.
            _bridge.Update();
            Assert.That(_bridge.Results.Select(r => r.RequestId), Is.EqualTo(new[] { "a" }), "The second one waits for the record of the first.");
            Assert.That(_bridge.Changes.IsClosing, Is.True);

            for (var frame = 0; frame < 30 && _bridge.Results.Count < 2; frame++)
            {
                yield return null;
                _bridge.Update();
            }

            yield return Settle();

            Assert.That(_bridge.Results.Select(r => r.RequestId), Is.EqualTo(new[] { "a", "b" }));
            Assert.That(_bridge.Entry("a").ChangedObjects.Select(o => o.Target), Is.EqualTo(new[] { "/A" }));
            Assert.That(_bridge.Entry("b").ChangedObjects.Select(o => o.Target), Is.EqualTo(new[] { "/B" }));
        }

        [Test]
        public void Command_that_only_reads_does_not_wait_for_the_record_of_the_one_before()
        {
            _bridge.Enqueue("a", "Nothing");
            _bridge.Update();
            Assert.That(_bridge.Changes.IsClosing, Is.True);

            _bridge.Enqueue("b", "Look");
            _bridge.Enqueue("c", "Nothing");
            _bridge.Update();

            Assert.That(_bridge.Results.Select(r => r.RequestId), Is.EqualTo(new[] { "a", "b" }), "A read does not start a change, a change waits.");
            Assert.That(_bridge.Entry("b").Summary, Is.Null, "A read has no record of changes.");
        }

        [Test]
        public void Record_that_gets_no_events_is_closed_after_two_updates()
        {
            _bridge.Enqueue("a", "Nothing");
            _bridge.Update();
            Assert.That(_bridge.Changes.IsClosing, Is.True);

            _bridge.Update();
            Assert.That(_bridge.Changes.IsClosing, Is.True);

            _bridge.Update();
            Assert.That(_bridge.Changes.IsClosing, Is.False);
        }

        [Test]
        public void Record_that_waits_is_written_when_the_domain_is_unloaded()
        {
            var path = Folder + "/Early.txt";
            _bridge.Enqueue("a", "WriteFile", JObject.FromObject(new { path, text = "x", mode = "create" }));
            _bridge.Update();
            Assert.That(_bridge.Changes.IsClosing, Is.True);

            _bridge.Reload();

            Assert.That(_bridge.Entry("a").ChangedFiles.Select(f => f.Path), Is.EqualTo(new[] { path }));
            Assert.That(_bridge.Changes.IsClosing, Is.False);
        }

        [Test]
        public void Client_that_sent_the_command_is_kept()
        {
            _bridge.Enqueue("a", "Nothing", null, 60000, "UnityAiBridge.Server s7");
            _bridge.Update(3);

            _bridge.Reload();

            Assert.That(_bridge.Entry("a").Client, Is.EqualTo("UnityAiBridge.Server s7"));
        }

        // ----- helpers -----

        // Runs the command and leaves the editor where the events of Unity have still to come.
        private string Run(string tool, object args = null, bool succeeds = true)
        {
            var id = "r" + ++_number;
            _bridge.Enqueue(id, tool, args == null ? null : JObject.FromObject(args));
            _bridge.Update();
            Assert.That(_bridge.Results.Any(r => r.RequestId == id), Is.True, "The command is not done.");
            Assert.That(_bridge.Results.Last(r => r.RequestId == id).Ok, Is.EqualTo(succeeds), _bridge.Results.Last(r => r.RequestId == id).Error?.Message);
            return id;
        }

        // The frames of the editor go by until the record of the command is closed.
        private IEnumerator Settle()
        {
            for (var frame = 0; frame < 30 && _bridge.Changes.IsClosing; frame++)
            {
                yield return null;
                _bridge.Update();
            }

            Assert.That(_bridge.Changes.IsClosing, Is.False, "The record is still open.");
        }

        private static string ProjectRoot()
        {
            return Path.GetDirectoryName(Application.dataPath);
        }

        private static string Full(string path)
        {
            return Path.Combine(ProjectRoot(), path);
        }

        private static class Methods
        {
            public static ToolResult Nothing()
            {
                return ToolResult.Ok();
            }

            public static object Look()
            {
                return new { Seen = true };
            }

            public static ToolResult WriteFile(ToolContext context, string path, string text, string mode)
            {
                if (mode == "folder")
                {
                    context.Files.RegisterCreated(path);
                    Directory.CreateDirectory(Full(path));
                    return ToolResult.Ok();
                }

                if (mode == "create")
                {
                    context.Files.RegisterCreated(path);
                }
                else
                {
                    context.Files.Backup(path);
                }

                if (mode == "delete")
                {
                    File.Delete(Full(path));
                    if (File.Exists(Full(path) + ".meta"))
                    {
                        File.Delete(Full(path) + ".meta");
                    }
                }
                else
                {
                    File.WriteAllText(Full(path), text);
                }

                return ToolResult.Ok();
            }

            public static ToolResult CreateObjects(int count)
            {
                for (var i = 0; i < count; i++)
                {
                    Undo.RegisterCreatedObjectUndo(new GameObject("Item" + i), "Create");
                }

                return ToolResult.Ok();
            }

            public static ToolResult CreateTree()
            {
                var tree = new GameObject("Tree");
                var branch = new GameObject("Branch");
                branch.transform.SetParent(tree.transform);
                new GameObject("Leaf").transform.SetParent(branch.transform);
                Undo.RegisterCreatedObjectUndo(tree, "Create");
                return ToolResult.Ok();
            }

            public static ToolResult CreateAndDelete(string name)
            {
                var go = new GameObject(name);
                Undo.RegisterCreatedObjectUndo(go, "Create");
                Undo.DestroyObjectImmediate(go);
                return ToolResult.Ok();
            }

            public static ToolResult CreateAndFail()
            {
                Undo.RegisterCreatedObjectUndo(new GameObject("Doomed"), "Create");
                throw new ToolException(ToolErrorCodes.ToolFailed, "On purpose.");
            }

            public static ToolResult DeleteQuietly(string name)
            {
                Undo.DestroyObjectImmediate(GameObject.Find(name));
                return ToolResult.Ok();
            }

            public static ToolResult DeleteAndReport(ToolContext context, string name)
            {
                context.ReportChange("/" + name, "exists", null);
                Undo.DestroyObjectImmediate(GameObject.Find(name));
                return ToolResult.Ok();
            }

            public static ToolResult CreateAndReport(ToolContext context, string name)
            {
                var go = new GameObject(name);
                Undo.RegisterCreatedObjectUndo(go, "Create");
                context.ReportChange("/" + name, null, "created");
                return ToolResult.Ok();
            }

            public static ToolResult Report(ToolContext context, string target, string before = null, string after = null)
            {
                context.ReportChange(target, before, after);
                return ToolResult.Ok();
            }
        }
    }
}
