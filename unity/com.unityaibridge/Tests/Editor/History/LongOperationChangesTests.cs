using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.History;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Editor.Tests.Registry;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests.History
{
    /// <summary>
    /// What an operation changes after its tool has returned is in the history of its command, also after a reload, and what the user changes
    /// meanwhile is not.
    /// </summary>
    public class LongOperationChangesTests
    {
        private const string Folder = "Assets/AiBridgeLongChangesTests";
        private const string PrefsKey = "UnityAiBridge.tests.longchanges";

        private DispatcherHarness _bridge;
        private ChangeFeed _feed;
        private string _start;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeLongChangesTests");
            Undo.ClearAll();
            Selection.activeObject = null;
            Work.Attempt = null;
            _bridge = new DispatcherHarness(
                PrefsKey,
                new[]
                {
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Begin)),
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.BeginQuietly)),
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Make))
                },
                ProjectRoot(), recordChanges: true);
            yield return Frames(4);
            _feed = new ChangeFeed(_bridge.Changes, _bridge.Labels);
            _start = _feed.Current;
        }

        [TearDown]
        public void TearDown()
        {
            Work.Attempt = null;
            _feed.Dispose();
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        [UnityTest]
        public IEnumerator Objects_of_later_steps_join_those_of_the_first_and_the_user_keeps_his_own()
        {
            _bridge.Enqueue("long", nameof(Methods.Begin), new JObject { ["name"] = "First" });
            yield return Frames(5);
            Assert.That(Targets("long"), Is.EqualTo(new[] { "/First created" }));

            // Between two attempts.
            Undo.RegisterCreatedObjectUndo(new GameObject("Of the user"), "Create");
            yield return Frames(3);

            Work.Attempt = _ =>
            {
                Undo.RegisterCreatedObjectUndo(new GameObject("Second"), "Create");
                return false;
            };
            _bridge.Update();
            Work.Attempt = null;
            yield return Frames(5);
            Work.Attempt = _ =>
            {
                Undo.AddComponent<BoxCollider>(GameObject.Find("First"));
                return true;
            };
            yield return Frames(5);

            Assert.That(_bridge.Results.Single(r => r.RequestId == "long").Ok, Is.True);
            var entry = _bridge.Entry("long");
            Assert.That(entry.Status, Is.EqualTo(CommandStatus.Succeeded));
            Assert.That(Targets("long"), Is.EquivalentTo(new[] { "/First created", "/Second created" }));
            Assert.That(entry.Summary, Is.EqualTo("Created 2 objects."));
            var changes = _feed.Read(_start, 50, null);
            Assert.That(
                changes.Created.Select(i => (i.Target, i.Source)),
                Is.EquivalentTo(new[] { ("/First", "agent"), ("/Of the user", "user"), ("/Second", "agent") }));
        }

        [UnityTest]
        public IEnumerator Work_after_a_reload_is_added_to_the_record_from_before_it()
        {
            _bridge.Enqueue("long", nameof(Methods.Begin), new JObject { ["name"] = "First" });
            yield return Frames(5);
            _bridge.Reload();

            Work.Attempt = _ =>
            {
                Undo.RegisterCreatedObjectUndo(new GameObject("After the reload"), "Create");
                return true;
            };
            yield return Frames(5);

            Assert.That(Targets("long"), Is.EquivalentTo(new[] { "/First created", "/After the reload created" }));
            Assert.That(_bridge.Entry("long").Status, Is.EqualTo(CommandStatus.Succeeded));
        }

        [UnityTest]
        public IEnumerator Attempts_that_do_nothing_write_nothing_and_hold_nobody_up()
        {
            _bridge.Enqueue("long", nameof(Methods.Begin), new JObject { ["name"] = "First" });
            yield return Frames(5);
            var journal = _bridge.Store.ReadJournal();
            var asked = 0;
            Work.Attempt = _ =>
            {
                asked++;
                return false;
            };

            for (var i = 0; i < 10; i++)
            {
                _bridge.Update();
                Assert.That(_bridge.Changes.IsActive, Is.False);
            }

            Assert.That(asked, Is.EqualTo(10));
            Assert.That(_bridge.Store.ReadJournal(), Is.EqualTo(journal));
            _bridge.Enqueue("next", nameof(Methods.Make), new JObject { ["name"] = "Next" });
            _bridge.Update();
            Assert.That(_bridge.Results.Select(r => r.RequestId), Is.EqualTo(new[] { "next" }));
        }

        [UnityTest]
        public IEnumerator Failed_step_that_is_reverted_leaves_the_record_as_it_was()
        {
            _bridge.Enqueue("long", nameof(Methods.Begin), new JObject { ["name"] = "First" });
            yield return Frames(5);
            Work.Attempt = _ =>
            {
                Undo.RecordObject(GameObject.Find("First").transform, "Move");
                GameObject.Find("First").transform.position = Vector3.one;
                Undo.RegisterCreatedObjectUndo(new GameObject("Doomed"), "Create");
                throw new ToolException(ToolErrorCodes.ToolFailed, "On purpose.");
            };
            yield return Frames(5);

            Assert.That(_bridge.Results.Single().Ok, Is.False);
            Assert.That(GameObject.Find("Doomed"), Is.Null);
            Assert.That(Targets("long"), Is.EqualTo(new[] { "/First created" }));
            Assert.That(_feed.Read(_start, 50, null).Created.Select(i => (i.Target, i.Source)), Is.EqualTo(new[] { ("/First", "agent") }));
        }

        [UnityTest]
        public IEnumerator Files_of_later_steps_are_recorded_and_files_of_the_user_are_not()
        {
            var path = Folder + "/Made.txt";
            var mine = Folder + "/Mine.txt";
            _bridge.Enqueue("long", nameof(Methods.BeginQuietly));
            yield return Frames(5);
            Assert.That(_bridge.Entry("long").ChangedFiles, Is.Null);
            File.WriteAllText(mine, "x");
            AssetDatabase.Refresh();

            Work.Attempt = context =>
            {
                context.Files.RegisterCreated(path);
                File.WriteAllText(path, "x");
                context.ReportChange("Settings/Quality", "low", "high");
                return true;
            };
            yield return Frames(5);
            // The import comes after the command is done.
            AssetDatabase.Refresh();

            var entry = _bridge.Entry("long");
            Assert.That(entry.ChangedFiles.Select(f => (f.Path, f.Change)), Is.EqualTo(new[] { (path, "created") }));
            Assert.That(entry.ChangedObjects.Single().Details, Is.EqualTo(new[] { "low -> high" }));
            Assert.That(
                _feed.Read(_start, 50, null).Created.Select(i => (i.Target, i.Source)),
                Is.EquivalentTo(new[] { (mine, "user"), (path, "agent") }));
        }

        [UnityTest]
        public IEnumerator Files_that_unity_makes_for_the_operation_are_its_own()
        {
            var path = Folder + "/Later.txt";
            _bridge.Enqueue("long", nameof(Methods.BeginQuietly), new JObject { ["created"] = path });
            yield return Frames(5);

            // As an import that the tool has asked for.
            File.WriteAllText(path, "x");
            AssetDatabase.Refresh();
            yield return Frames(2);
            Work.Attempt = _ => true;
            yield return Frames(5);

            Assert.That(_bridge.Entry("long").ChangedFiles.Select(f => (f.Path, f.Change)), Is.EqualTo(new[] { (path, "created") }));
            Assert.That(_feed.Read(_start, 50, null).Created.Select(i => (i.Target, i.Source)), Is.EqualTo(new[] { (path, "agent") }));
        }

        // ----- an operation that changes something at every step -----

        [TestCase(1, ExpectedResult = null)]
        [TestCase(2, ExpectedResult = null)]
        [UnityTest]
        public IEnumerator Operation_that_changes_something_at_every_step_does_not_keep_the_next_command_waiting(int operations)
        {
            for (var i = 0; i < operations; i++)
            {
                _bridge.Enqueue("long" + i, nameof(Methods.Begin), new JObject { ["name"] = "Moving" + i });
                yield return Frames(5);
            }

            var steps = new List<string>();
            Work.Attempt = context =>
            {
                steps.Add(context.RequestId);
                Move("Moving" + context.RequestId.Substring("long".Length));
                return false;
            };
            yield return Frames(10);

            _bridge.Enqueue("next", nameof(Methods.Make), new JObject { ["name"] = "Next" });
            yield return Frames(10);
            Assert.That(_bridge.Results.Select(r => r.RequestId), Is.EqualTo(new[] { "next" }), $"After {steps.Count} steps.");

            // The other way round: many commands do not keep the operations waiting.
            steps.Clear();
            for (var i = 0; i < 6; i++)
            {
                _bridge.Enqueue("more" + i, nameof(Methods.Make), new JObject { ["name"] = "More" + i });
            }

            yield return Frames(60);
            Assert.That(_bridge.Results.Count, Is.EqualTo(7));
            Assert.That(steps.Distinct().Count(), Is.EqualTo(operations));
            Assert.That(Targets("next"), Is.EqualTo(new[] { "/Next created" }), "The changes of the steps are not its own.");
            for (var i = 0; i < operations; i++)
            {
                Assert.That(Targets("long" + i), Is.EqualTo(new[] { $"/Moving{i} created" }));
            }
        }

        [UnityTest]
        public IEnumerator Objects_that_are_not_listed_are_counted_once()
        {
            const int Count = ChangeRecorder.MaxObjects + 60;
            var objects = Enumerable.Range(0, Count).Select(i => new GameObject("Many" + i)).ToList();
            yield return Frames(3);
            _bridge.Enqueue("long", nameof(Methods.BeginQuietly));
            yield return Frames(5);
            var steps = 0;
            Work.Attempt = _ =>
            {
                steps++;
                objects.ForEach(o => Move(o.name));
                return steps == 8;
            };
            yield return Frames(60);

            Assert.That(steps, Is.EqualTo(8));
            var entry = _bridge.Entry("long");
            Assert.That(entry.ChangedObjects.Count, Is.EqualTo(ChangeRecorder.MaxObjects));
            Assert.That(entry.ObjectsOmitted, Is.EqualTo(60));
            Assert.That(entry.Summary, Is.EqualTo($"Changed {Count} objects."));
        }

        [UnityTest]
        public IEnumerator Changes_of_many_steps_are_written_seldom_and_always_before_a_reload_and_at_the_end()
        {
            const int Count = ChangeRecorder.MaxObjects + 10;
            var objects = Enumerable.Range(0, Count).Select(i => new GameObject("Many" + i)).ToList();
            yield return Frames(3);
            _bridge.Changes.WriteInterval = TimeSpan.FromHours(1);
            _bridge.Enqueue("long", nameof(Methods.BeginQuietly));
            yield return Frames(5);
            var steps = 0;
            var touched = 1;
            Work.Attempt = _ =>
            {
                steps++;
                objects.Take(touched).ToList().ForEach(o => Move(o.name));
                return false;
            };
            yield return Frames(6);
            Assert.That(Targets("long"), Is.EqualTo(new[] { "/Many0 changed" }), "The first change is told at once.");

            var journal = _bridge.Store.ReadJournal();
            touched = Count;
            var before = steps;
            yield return Frames(20);
            Assert.That(steps, Is.GreaterThan(before + 2));
            Assert.That(_bridge.Store.ReadJournal(), Is.EqualTo(journal));

            _bridge.Changes.WriteInterval = TimeSpan.Zero;
            _bridge.Update();
            Assert.That(_bridge.Entry("long").Summary, Is.EqualTo($"Changed {Count} objects."));
            _bridge.Changes.WriteInterval = TimeSpan.FromHours(1);

            Work.Attempt = null;
            yield return Frames(5);
            Undo.ClearAll();
            objects.Add(new GameObject("Last"));
            Work.Attempt = _ =>
            {
                Move("Last");
                return false;
            };
            yield return Frames(5);
            Assert.That(_bridge.Entry("long").Summary, Is.EqualTo($"Changed {Count} objects."));
            Work.Attempt = null;
            _bridge.Reload();
            Assert.That(_bridge.Entry("long").Summary, Is.EqualTo($"Changed {Count + 1} objects."));

            // The names of those that are not listed are gone, and they are not counted as others.
            Work.Attempt = _ =>
            {
                objects.ForEach(o => Move(o.name));
                return true;
            };
            yield return Frames(6);
            Assert.That(_bridge.Entry("long").Summary, Is.EqualTo($"Changed {Count + 1} objects."));
            Assert.That(_bridge.Entry("long").ObjectsOmitted, Is.EqualTo(11));
        }

        [Test]
        public void Slow_step_leaves_the_editor_the_whole_interval_before_the_next_one()
        {
            _bridge.PollIntervalMs = 300;
            _bridge.Reload();
            _bridge.Enqueue("long", nameof(Methods.BeginQuietly));
            var steps = 0;
            Work.Attempt = _ =>
            {
                steps++;
                System.Threading.Thread.Sleep(400);
                return false;
            };
            _bridge.Update(5);
            Assert.That(steps, Is.EqualTo(1));

            System.Threading.Thread.Sleep(350);
            _bridge.Update(5);
            Assert.That(steps, Is.EqualTo(2));
        }

        // ----- helpers -----

        private static void Move(string name)
        {
            var transform = GameObject.Find(name).transform;
            Undo.RecordObject(transform, "Move");
            transform.position += Vector3.one;
        }

        private IEnumerable<string> Targets(string id)
        {
            return (_bridge.Entry(id).ChangedObjects ?? Array.Empty<ChangedObject>()).Select(o => o.Target + " " + o.Change);
        }

        private IEnumerator Frames(int count)
        {
            for (var i = 0; i < count; i++)
            {
                yield return null;
                _bridge?.Update();
            }
        }

        private static string ProjectRoot()
        {
            return Path.GetDirectoryName(Application.dataPath);
        }

        /// <summary>Does what the test says.</summary>
        private sealed class Work : IResumableCompletion
        {
            public static Func<ToolContext, bool> Attempt { get; set; }

            public bool TryComplete(ToolContext ctx, JObject state, out ToolResult result)
            {
                result = null;
                return Attempt?.Invoke(ctx) == true;
            }

            public void Cancel(JObject state)
            {
            }
        }

        private static class Methods
        {
            public static ToolResult Begin(string name)
            {
                Make(name);
                return ToolResult.CompleteWhen<Work>(new { name }, TimeSpan.FromMinutes(1));
            }

            public static ToolResult BeginQuietly(ToolContext context, string created = null)
            {
                if (created != null)
                {
                    context.Files.RegisterCreated(created);
                }

                return ToolResult.CompleteWhen<Work>(new { created }, TimeSpan.FromMinutes(1));
            }

            public static ToolResult Make(string name)
            {
                Undo.RegisterCreatedObjectUndo(new GameObject(name), "Create");
                return ToolResult.Ok();
            }
        }
    }
}
