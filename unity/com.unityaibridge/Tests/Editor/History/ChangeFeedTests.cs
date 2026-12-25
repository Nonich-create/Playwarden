using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.BuiltinTools;
using UnityAiBridge.Editor.History;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Editor.Tests.Registry;
using UnityAiBridge.Protocol;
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
    /// get_changes_since: what has changed after a revision, and who has done it. The agent works through the real dispatcher, the
    /// user is whoever changes the scene or the files outside of a command. The events of Unity come in frames, so the tests wait for them.
    /// </summary>
    [Category("Slow")]
    public class ChangeFeedTests
    {
        private const string Folder = "Assets/AiBridgeFeedTests";
        private const string PrefsKey = "UnityAiBridge.tests.feed";
        private const string Unknown = "(object of an unknown name)";

        private DispatcherHarness _bridge;
        private ChangeFeed _feed;
        private Func<ChangeFeed> _previous;
        private string _start;
        private int _number;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeFeedTests");
            Undo.ClearAll();
            Selection.activeObject = null;
            var tools = TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(GameObjectTools) || m.DeclaringType == typeof(HistoryTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute))))
                .Concat(new[]
                {
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.WriteFile)),
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.DeleteQuietly)),
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Rewind), new BridgeToolAttribute(nameof(Methods.Rewind), "Test tool") { UsesUndo = false })
                })
                .ToList();
            _bridge = new DispatcherHarness(PrefsKey, tools, ProjectRoot(), recordChanges: true);
            _number = 0;

            // What the lines above have done is told in these frames, and is not a change of the test.
            yield return Frames(4);
            _feed = new ChangeFeed(_bridge.Changes, _bridge.Labels);
            _start = _feed.Current;
            _previous = HistoryTools.Feed;
            HistoryTools.Feed = () => _feed;
        }

        [TearDown]
        public void TearDown()
        {
            HistoryTools.Feed = _previous;
            _feed.Dispose();
            _bridge.Dispose();
            Selection.activeObject = null;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        // ----- objects -----

        [UnityTest]
        public IEnumerator Object_that_a_command_makes_is_the_agents()
        {
            Run("create_game_object", new { name = "Hero" });
            yield return Settle();

            var changes = _feed.Read(_start, 50, null);

            Assert.That(Scene(changes.Created), Is.EqualTo(new[] { ("/Hero", "agent") }));
            Assert.That(Scene(changes.Changed), Is.Empty, "What is set in a new object is a part of its creation.");
            Assert.That(Scene(changes.Deleted), Is.Empty);
            Assert.That(changes.FullRefreshRequired, Is.Null);
            Assert.That(changes.Total, Is.EqualTo(changes.Created.Count));
        }

        [UnityTest]
        public IEnumerator Edits_of_the_user_are_the_users()
        {
            var hero = Make("Mine");
            yield return Frames();
            var afterCreate = _feed.Current;

            Move(hero, new Vector3(1, 2, 3));
            yield return Frames();

            Assert.That(Scene(_feed.Read(_start, 50, null).Created), Is.EqualTo(new[] { ("/Mine", "user") }));
            Assert.That(Scene(_feed.Read(afterCreate, 50, null).Changed), Is.EqualTo(new[] { ("/Mine", "user") }));
            Assert.That(Scene(_feed.Read(afterCreate, 50, null).Created), Is.Empty);
        }

        [UnityTest]
        public IEnumerator Object_that_both_have_changed_is_told_as_the_users()
        {
            Run("create_game_object", new { name = "Both" });
            yield return Settle();
            yield return Frames();
            var afterAgent = _feed.Current;

            Move(GameObject.Find("Both"), Vector3.one);
            yield return Frames();

            Assert.That(Scene(_feed.Read(_start, 50, null).Created), Is.EqualTo(new[] { ("/Both", "user") }));
            Assert.That(Scene(_feed.Read(afterAgent, 50, null).Changed), Is.EqualTo(new[] { ("/Both", "user") }));
        }

        [UnityTest]
        public IEnumerator Change_of_the_agent_after_the_revision_is_the_agents_also_when_the_user_changed_it_before()
        {
            Make("Door");
            yield return Frames();
            var afterUser = _feed.Current;

            Run("set_transform", new { target = "/Door", position = new { x = 1, y = 2, z = 3 } });
            yield return Settle();
            yield return Frames();

            Assert.That(Scene(_feed.Read(afterUser, 50, null).Changed), Is.EqualTo(new[] { ("/Door", "agent") }));
            Assert.That(Scene(_feed.Read(_start, 50, null).Created), Is.EqualTo(new[] { ("/Door", "user") }));
        }

        [UnityTest]
        public IEnumerator Deleted_object_is_named_when_it_was_selected_and_is_not_when_nobody_has_seen_it()
        {
            var seen = Make("Seen");
            Make("Unseen");
            yield return Frames();
            Selection.activeGameObject = seen;
            yield return Frames();
            var before = _feed.Current;

            Undo.DestroyObjectImmediate(seen);
            Undo.DestroyObjectImmediate(GameObject.Find("Unseen"));
            yield return Frames();

            var deleted = _feed.Read(before, 50, null).Deleted;
            Assert.That(deleted.Select(i => (i.Target, i.Source)), Is.EquivalentTo(new[] { ("/Seen", "user"), (Unknown, "user") }));
            Assert.That(Scene(_feed.Read(_start, 50, null).Deleted), Is.Empty, "Made and deleted after the revision: nothing is left.");
        }

        [UnityTest]
        public IEnumerator Object_that_is_made_and_deleted_after_the_revision_is_not_listed()
        {
            var gone = Make("Gone");
            yield return Frames();
            Undo.DestroyObjectImmediate(gone);
            yield return Frames();

            var changes = _feed.Read(_start, 50, null);

            Assert.That(Scene(changes.Created), Is.Empty);
            Assert.That(Scene(changes.Deleted), Is.Empty);
            Assert.That(changes.Total, Is.EqualTo(0));
        }

        [UnityTest]
        public IEnumerator Object_that_the_agent_deletes_is_named_by_the_tool_or_by_what_the_editor_saw()
        {
            Make("Loud");
            Make("Quiet");
            yield return Frames();
            var before = _feed.Current;

            Run("delete_game_object", new { target = "/Loud" });
            yield return Settle();
            yield return Frames();
            Run("DeleteQuietly", new { name = "Quiet" });
            yield return Settle();
            yield return Frames();

            Assert.That(_feed.Read(before, 50, null).Deleted.Select(i => (i.Target, i.Source)), Is.EquivalentTo(new[] { ("/Loud", "agent"), (Unknown, "agent") }));
        }

        [UnityTest]
        public IEnumerator Undo_of_the_user_is_a_change_of_the_user_and_undo_of_a_command_is_the_agents()
        {
            Run("create_game_object", new { name = "Hero" });
            yield return Settle();
            yield return Frames();
            var afterCreate = _feed.Current;

            Undo.PerformUndo();
            yield return Frames();

            Assert.That(_feed.Read(afterCreate, 50, null).Deleted.Select(i => (i.Target, i.Source)), Is.EqualTo(new[] { ("/Hero", "user") }), "The name was seen while the command ran.");

            Undo.PerformRedo();
            yield return Frames();
            var afterRedo = _feed.Current;
            Run("Rewind", new { name = "Hero" });
            yield return Settle();
            yield return Frames();

            Assert.That(Scene(_feed.Read(afterRedo, 50, null).Deleted), Is.EqualTo(new[] { ("/Hero", "agent") }));
        }

        [UnityTest]
        public IEnumerator Dragging_one_object_for_many_frames_is_one_entry()
        {
            var drag = Make("Drag");
            yield return Frames();
            var count = _feed.Count;

            for (var frame = 0; frame < 40; frame++)
            {
                Move(drag, new Vector3(frame, 0, 0));
                yield return null;
            }

            Assert.That(_feed.Count, Is.EqualTo(count + 1).Or.EqualTo(count), "The same thing again does not add an entry.");
            Assert.That(Scene(_feed.Read(_start, 50, null).Created), Is.EqualTo(new[] { ("/Drag", "user") }));
        }

        // ----- revisions -----

        [Test]
        public void Without_a_revision_only_the_current_one_is_given()
        {
            var changes = _feed.Read(null, 50, null);

            Assert.That(changes.Revision, Is.EqualTo(_feed.Current));
            Assert.That(changes.Revision, Does.StartWith(_feed.Id + ":"));
            Assert.That(changes.Total, Is.EqualTo(0));
            Assert.That(changes.FullRefreshRequired, Is.Null);
        }

        [UnityTest]
        public IEnumerator Revision_of_an_earlier_run_of_the_editor_is_too_old()
        {
            Make("Before");
            yield return Frames();
            var old = _feed.Current;

            // The domain is loaded again: the feed of the next domain is a new one.
            _feed.Dispose();
            _feed = new ChangeFeed(_bridge.Changes, _bridge.Labels);
            var answer = _feed.Read(old, 50, null);

            Assert.That(answer.FullRefreshRequired, Is.True);
            Assert.That(answer.Total, Is.EqualTo(0));
            Assert.That(answer.Revision, Is.EqualTo(_feed.Current));
            Assert.That(answer.Note, Does.Contain("Read what you need again"));
            Assert.That(_feed.Read(answer.Revision, 50, null).FullRefreshRequired, Is.Null, "The new revision is good.");
        }

        [UnityTest]
        public IEnumerator Revision_from_before_a_change_of_the_scene_is_too_old_and_the_new_one_works()
        {
            Make("Old");
            yield return Frames();
            var old = _feed.Current;

            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            yield return Frames(4);
            var answer = _feed.Read(old, 50, null);
            Make("After");
            yield return Frames();

            Assert.That(answer.FullRefreshRequired, Is.True);
            Assert.That(Scene(answer.Created), Is.Empty, "What the new scene holds is not a list of changes.");
            Assert.That(Scene(_feed.Read(answer.Revision, 50, null).Created), Is.EqualTo(new[] { ("/After", "user") }));
        }

        [UnityTest]
        public IEnumerator Objects_of_a_scene_that_is_opened_are_not_changes()
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            for (var i = 0; i < 10; i++)
            {
                Make("Saved" + i);
            }

            var path = Folder + "/Saved.unity";
            Assert.That(EditorSceneManager.SaveScene(scene, path), Is.True);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            yield return Frames(4);

            EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
            var answer = _feed.Read(_start, 50, null);
            yield return Frames(4);
            Assert.That(_feed.Count, Is.EqualTo(0), "Nothing of what the scene holds was taken for a change.");
            Make("Extra");
            yield return Frames();

            Assert.That(answer.FullRefreshRequired, Is.True);
            Assert.That(Scene(_feed.Read(answer.Revision, 50, null).Created), Is.EqualTo(new[] { ("/Extra", "user") }), "The ten objects came with the scene.");
        }

        [UnityTest]
        public IEnumerator Too_many_changes_make_the_old_revisions_invalid()
        {
            for (var round = 0; round < 3; round++)
            {
                for (var i = 0; i < 2000; i++)
                {
                    Make("Item" + i);
                }

                yield return Frames(2);
            }

            var answer = _feed.Read(_start, 50, null);

            Assert.That(answer.FullRefreshRequired, Is.True);
            Assert.That(_feed.Count, Is.LessThanOrEqualTo(ChangeFeed.MaxEvents));
            Make("Next");
            yield return Frames();
            Assert.That(Scene(_feed.Read(answer.Revision, 50, null).Created), Is.EqualTo(new[] { ("/Next", "user") }));
        }

        [UnityTest]
        public IEnumerator Many_changes_in_one_frame_make_the_old_revisions_invalid()
        {
            for (var i = 0; i < ChangeFeed.MaxEvents + 100; i++)
            {
                Make("Item" + i);
            }

            yield return Frames(2);

            Assert.That(_feed.Read(_start, 50, null).FullRefreshRequired, Is.True);
            Assert.That(_feed.Count, Is.EqualTo(0));
        }

        [Test]
        public void Wrong_arguments_are_refused_with_a_hint()
        {
            var bad = Assert.Throws<ToolException>(() => _feed.Read("abc", 50, null));
            var future = _feed.Read(_feed.Id + ":99999", 50, null);
            var noRevision = Assert.Throws<ToolException>(() => _feed.Read(null, 50, "1:0"));
            var tooMany = Assert.Throws<ToolException>(() => _feed.Read(_start, 501, null));
            var badCursor = Assert.Throws<ToolException>(() => _feed.Read(_start, 50, "next"));

            Assert.That(bad.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(bad.Hint, Does.Contain("revision"));
            Assert.That(future.FullRefreshRequired, Is.True, "A revision that this editor has not made is not a revision of it.");
            Assert.That(noRevision.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(tooMany.Message, Does.Contain("from 1 to 500"));
            Assert.That(badCursor.Hint, Does.Contain("nextCursor"));
        }

        [UnityTest]
        public IEnumerator Pages_follow_each_other_also_when_changes_come_between()
        {
            for (var i = 0; i < 5; i++)
            {
                Make("T" + i);
            }

            yield return Frames();
            var first = _feed.Read(_start, 2, null);
            Make("Late");
            yield return Frames();
            var second = _feed.Read(_start, 2, first.NextCursor);
            var third = _feed.Read(_start, 2, second.NextCursor);

            Assert.That(first.Total, Is.EqualTo(5));
            Assert.That(first.Created.Count + second.Created.Count + third.Created.Count, Is.EqualTo(5));
            Assert.That(first.Created.Concat(second.Created).Concat(third.Created).Select(i => i.Target), Is.EquivalentTo(new[] { "/T0", "/T1", "/T2", "/T3", "/T4" }));
            Assert.That(second.Revision, Is.EqualTo(first.Revision), "All parts end where the first ends.");
            Assert.That(third.Revision, Is.EqualTo(first.Revision));
            Assert.That(third.NextCursor, Is.Null);
            Assert.That(Scene(_feed.Read(first.Revision, 50, null).Created), Is.EqualTo(new[] { ("/Late", "user") }));
        }

        // ----- assets -----

        [UnityTest]
        public IEnumerator Files_of_the_user_are_created_then_changed_then_deleted()
        {
            var path = Folder + "/user.txt";
            File.WriteAllText(Full(path), "one");
            AssetDatabase.ImportAsset(path);
            yield return Frames();
            var afterCreate = _feed.Current;
            var created = _feed.Read(_start, 500, null);

            File.WriteAllText(Full(path), "two");
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            yield return Frames();
            var afterChange = _feed.Current;
            var changed = _feed.Read(afterCreate, 500, null);

            AssetDatabase.DeleteAsset(path);
            yield return Frames();

            Assert.That(Items(created.Created, path), Is.EqualTo(new[] { (path, "user") }), Dump(created));
            Assert.That(Items(changed.Changed, path), Is.EqualTo(new[] { (path, "user") }));
            Assert.That(Items(changed.Created, path), Is.Empty, "It was not made again.");
            Assert.That(Items(_feed.Read(afterChange, 500, null).Deleted, path), Is.EqualTo(new[] { (path, "user") }));
            Assert.That(Items(_feed.Read(_start, 500, null).Created, path), Is.Empty, "Made and deleted after the revision: nothing is left.");
        }

        [UnityTest]
        public IEnumerator File_that_a_command_writes_is_the_agents_also_when_it_is_imported_later()
        {
            var path = Folder + "/agent.txt";
            Run("WriteFile", new { path, text = "x" });
            yield return Settle();
            yield return Frames();

            // The editor imports it when it gets the focus, long after the command.
            AssetDatabase.ImportAsset(path);
            yield return Frames();

            Assert.That(Items(_feed.Read(_start, 500, null).Created, path), Is.EqualTo(new[] { (path, "agent") }));
        }

        // ----- the tool -----

        [Test]
        public void Tool_only_reads_and_is_registered_under_its_name()
        {
            var tool = _bridge.Invoker.Prepare("get_changes_since", null).Tool;

            Assert.That(tool.Access, Is.EqualTo(AccessLevel.ReadOnly));
            Assert.That(tool.UsesUndo, Is.False);
            Assert.That(tool.InputSchema["properties"].Select(p => ((JProperty)p).Name), Is.EquivalentTo(new[] { "revision", "limit", "cursor" }));
        }

        [UnityTest]
        public IEnumerator Tool_answers_through_the_dispatcher_and_is_not_a_change_itself()
        {
            Run("create_game_object", new { name = "Hero" });
            yield return Settle();
            yield return Frames();

            var data = Call("get_changes_since", new { revision = _start });
            var current = Call("get_changes_since", new { });
            yield return Frames();

            Assert.That(data["created"].Select(c => ((string)c["target"], (string)c["source"])), Is.EqualTo(new[] { ("/Hero", "agent") }));
            Assert.That((string)data["revision"], Is.EqualTo(_feed.Current));
            Assert.That(data["fullRefreshRequired"], Is.Null);
            Assert.That(current["created"], Is.Empty);
            Assert.That(_bridge.Entry("r3").ChangedObjects, Is.Null, "A command that only reads has no record.");
        }

        // ----- cost -----

        [UnityTest]
        public IEnumerator Thousands_of_objects_under_one_parent_are_named_in_one_pass_for_each_part()
        {
            const int count = 4900;
            var parent = Make("Parent").transform;
            var children = new List<Transform>();
            for (var i = 0; i < count; i++)
            {
                var child = Make(i % 100 == 0 ? "Same" : "Child" + i).transform;
                Undo.SetTransformParent(child, parent, "Parent");
                children.Add(child);
            }

            // So many events in one frame: the old revisions are gone.
            yield return Frames(4);
            var before = _feed.Current;
            Assert.That(_feed.Read(_start, 50, null).FullRefreshRequired, Is.True);

            Undo.RecordObjects(children.ToArray(), "Move");
            foreach (var child in children)
            {
                child.localPosition = Vector3.one;
            }

            yield return Frames(3);
            var clock = Stopwatch.StartNew();
            var targets = new List<string>();
            var cursor = (string)null;
            ChangesSince part;
            do
            {
                part = _feed.Read(before, ChangeFeed.MaxLimit, cursor);
                targets.AddRange(part.Changed.Select(i => i.Target));
                cursor = part.NextCursor;
            }
            while (cursor != null);

            clock.Stop();
            TestContext.WriteLine($"Naming {targets.Count} changed objects under one parent took {clock.ElapsedMilliseconds} ms.");
            Assert.That(targets.Count, Is.EqualTo(count));
            Assert.That(targets, Does.Contain("/Parent/Child1").And.Contain("/Parent/Same[0]").And.Contain("/Parent/Same[48]"));
            Assert.That(clock.ElapsedMilliseconds, Is.LessThan(3000), "The names of the siblings are looked at once for a part, not once for every object.");
        }

        [UnityTest]
        public IEnumerator Dragging_in_a_big_scene_does_not_look_for_names()
        {
            var parent = Make("Parent").transform;
            for (var i = 0; i < 4900; i++)
            {
                Undo.SetTransformParent(Make("Child" + i).transform, parent, "Parent");
            }

            yield return Frames(4);
            var target = parent.GetChild(2400);
            var drag = Stopwatch.StartNew();
            for (var frame = 0; frame < 30; frame++)
            {
                Undo.RecordObject(target, "Drag");
                target.localPosition = new Vector3(frame, 0, 0);
                yield return null;
            }

            drag.Stop();
            var without = new Stopwatch();
            _feed.Dispose();
            without.Start();
            for (var frame = 0; frame < 30; frame++)
            {
                Undo.RecordObject(target, "Drag");
                target.localPosition = new Vector3(0, frame, 0);
                yield return null;
            }

            without.Stop();
            TestContext.WriteLine($"30 frames of a drag in a scene of 4900 siblings: {drag.ElapsedMilliseconds} ms with the feed, {without.ElapsedMilliseconds} ms without it.");
            Assert.That(drag.ElapsedMilliseconds - without.ElapsedMilliseconds, Is.LessThan(1000), "The names are looked up when somebody asks.");
            _feed = new ChangeFeed(_bridge.Changes, _bridge.Labels);
        }

        // ----- helpers -----

        private string Run(string tool, object args = null)
        {
            var id = "r" + ++_number;
            _bridge.Enqueue(id, tool, args == null ? null : JObject.FromObject(args));
            _bridge.Update();
            Assert.That(_bridge.Results.Any(r => r.RequestId == id), Is.True, "The command is not done.");
            Assert.That(_bridge.Results.Last(r => r.RequestId == id).Ok, Is.True, _bridge.Results.Last(r => r.RequestId == id).Error?.Message);
            return id;
        }

        private JToken Call(string tool, object args)
        {
            var id = Run(tool, args);
            return _bridge.Results.Last(r => r.RequestId == id).Data;
        }

        [UnityTest]
        public IEnumerator Nothing_is_skipped_when_a_thing_of_an_earlier_page_changes_before_the_next_one()
        {
            var objects = new List<GameObject>();
            foreach (var name in new[] { "A", "B", "C" })
            {
                objects.Add(Make(name));
                yield return Frames();
            }

            var revision = _feed.Current;
            foreach (var go in objects)
            {
                Move(go, Vector3.one);
                yield return Frames();
            }

            var first = _feed.Read(revision, 1, null);
            // The place of A in the list is free now, and the others move up.
            Move(objects[0], Vector3.zero);
            yield return Frames();
            var second = _feed.Read(revision, 1, first.NextCursor);
            var third = _feed.Read(revision, 1, second.NextCursor);

            Assert.That(new[] { first, second, third }.Select(p => p.Changed.Single().Target), Is.EqualTo(new[] { "/A", "/B", "/C" }));
            Assert.That(third.NextCursor, Is.Null);
            Assert.That(Scene(_feed.Read(first.Revision, 50, null).Changed), Is.EqualTo(new[] { ("/A", "user") }), "It comes with the next revision.");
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

        // The events of Unity come in frames.
        private IEnumerator Frames(int count = 3)
        {
            for (var frame = 0; frame < count; frame++)
            {
                yield return null;
                _bridge.Update();
            }
        }

        private static string Dump(ChangesSince changes)
        {
            return string.Join("; ", changes.Created.Select(i => "created " + i.Target + " " + i.Source)
                .Concat(changes.Changed.Select(i => "changed " + i.Target + " " + i.Source))
                .Concat(changes.Deleted.Select(i => "deleted " + i.Target + " " + i.Source)));
        }

        private static IEnumerable<(string, string)> Scene(IEnumerable<ChangedItem> items)
        {
            return Items(items, "/");
        }

        private static IEnumerable<(string, string)> Items(IEnumerable<ChangedItem> items, string prefix)
        {
            return items.Where(i => i.Target.StartsWith(prefix, StringComparison.Ordinal)).Select(i => (i.Target, i.Source)).ToList();
        }

        // What the user does in the editor goes through Undo, and only that is told by Unity in its events.
        private static GameObject Make(string name)
        {
            var go = new GameObject(name);
            Undo.RegisterCreatedObjectUndo(go, "Create " + name);
            return go;
        }

        private static void Move(GameObject go, Vector3 position)
        {
            Undo.RecordObject(go.transform, "Move");
            go.transform.position = position;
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
            public static ToolResult WriteFile(ToolContext context, string path, string text)
            {
                context.Files.RegisterCreated(path);
                File.WriteAllText(Full(path), text);
                return ToolResult.Ok();
            }

            public static ToolResult DeleteQuietly(string name)
            {
                Undo.DestroyObjectImmediate(GameObject.Find(name));
                return ToolResult.Ok();
            }

            // Work that Undo does not cover, as the tool that undoes a command.
            public static ToolResult Rewind(ToolContext context, string name)
            {
                context.ReportChange("/" + name, "exists", null);
                Undo.DestroyObjectImmediate(GameObject.Find(name));
                return ToolResult.Ok();
            }
        }
    }
}
