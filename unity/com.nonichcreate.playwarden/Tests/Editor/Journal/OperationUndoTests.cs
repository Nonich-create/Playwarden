using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playwarden.Editor.Journal;
using Playwarden.Editor.Tests.Dispatching;
using Playwarden.Editor.Tests.Registry;
using Playwarden.Protocol;
using Playwarden.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Playwarden.Editor.Tests.Journal
{
    /// <summary>undo_operation, and what tools without Undo leave behind.</summary>
    public class OperationUndoTests
    {
        private const string Prefix = "OperationUndoTests ";
        private const string File1 = "Assets/a.txt";

        private DispatcherHarness _bridge;

        [SetUp]
        public void SetUp()
        {
            Undo.ClearAll();
            _bridge = new DispatcherHarness("Playwarden.tests.undo", new[]
            {
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Make)),
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.WriteText)),
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.WriteInFolder)),
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.MakeSlowly)),
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.MakeAndWrite)),
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.WriteSlowly)),
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.WriteAndHang)),
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.CopySlowly)),
                ToolTestHelper.Candidate(
                    typeof(Methods), nameof(Methods.WriteText), new BridgeToolAttribute("WriteAsset", "Test tool") { Access = AccessLevel.AssetWrite }),
                ToolTestHelper.Candidate(
                    typeof(Methods), nameof(Methods.WriteScript), new BridgeToolAttribute("WriteScript", "Test tool") { Access = AccessLevel.AssetWrite }),
                ToolTestHelper.Candidate(
                    typeof(Methods), nameof(Methods.WriteScript), new BridgeToolAttribute("ReadAndWriteScript", "Test tool") { Access = AccessLevel.ReadOnly }),
                Plain(nameof(Methods.Steer)),
                Plain(nameof(Methods.WriteAndFail)),
                Plain(nameof(Methods.SteerSlowly))
            });
            Methods.Root = _bridge.Store.ProjectRoot;
            GateCompletion.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            GateCompletion.Reset();
            foreach (var go in Resources.FindObjectsOfTypeAll<GameObject>().Where(g => g != null && g.name.StartsWith(Prefix)).ToList())
            {
                Object.DestroyImmediate(go);
            }

            Undo.ClearAll();
        }

        // ----- one command -----

        [Test]
        public void Last_command_is_undone()
        {
            Run("r1", nameof(Methods.Make), "a");
            Run("r2", nameof(Methods.Make), "b");

            var report = Revert("r2");

            Assert.That(Names(), Is.EqualTo(new[] { "a" }));
            Assert.That(report.Undone.Single().RequestId, Is.EqualTo("r2"));
            Assert.That(report.Undone.Single().Tool, Is.EqualTo(nameof(Methods.Make)));
            Assert.That(report.OtherChanges, Is.Null);
            Assert.That(report.RestoredFiles, Is.Null);
            Assert.That(report.Problems, Is.Null);
            Assert.That(_bridge.Entry("r2").Undone, Is.True);
            Assert.That(_bridge.Entry("r1").Undone, Is.False);
        }

        [Test]
        public void Commands_are_undone_one_after_another()
        {
            Run("r1", nameof(Methods.Make), "a");
            Run("r2", nameof(Methods.Make), "b");

            Revert("r2");
            Revert("r1");

            Assert.That(Names(), Is.Empty);
        }

        [Test]
        public void Command_is_not_undone_twice()
        {
            Run("r1", nameof(Methods.Make), "a");
            Revert("r1");

            Assert.That(Refusal("r1", true).Message, Does.Contain("already undone"));
        }

        [Test]
        public void Undone_command_is_remembered_after_a_reload_with_its_answer()
        {
            Run("r1", nameof(Methods.Make), "a");
            Revert("r1");

            _bridge.Reload();

            Assert.That(_bridge.Entry("r1").Undone, Is.True);
            Assert.That((string)_bridge.Store.Journal.ReadResult("r1").Data["name"], Is.EqualTo("a"));
            Assert.That(Refusal("r1").Message, Does.Contain("already undone"));
        }

        [Test]
        public void Undo_works_after_a_reload()
        {
            Run("r1", nameof(Methods.Make), "a");

            _bridge.Reload();
            Revert("r1");

            Assert.That(Names(), Is.Empty);
        }

        // ----- later changes -----

        [Test]
        public void Later_commands_need_permission()
        {
            Run("r1", nameof(Methods.Make), "a");
            Run("r2", nameof(Methods.Make), "b");
            Run("r3", nameof(Methods.WriteText), "c");

            var refusal = Refusal("r1");

            Assert.That(refusal.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(refusal.Message, Does.Contain("Make (request r2)").And.Contain("WriteText (request r3)"));
            Assert.That(refusal.Hint, Does.Contain("includeLater").And.Not.Contain("user's"));
            Assert.That(Names(), Is.EqualTo(new[] { "a", "b" }), "Nothing is undone.");
            Assert.That(Read(File1), Is.EqualTo("c"));

            var report = Revert("r1", true);

            Assert.That(report.Undone.Select(o => o.RequestId), Is.EqualTo(new[] { "r3", "r2", "r1" }));
            Assert.That(Names(), Is.Empty);
            Assert.That(File.Exists(Full(File1)), Is.False);
        }

        [Test]
        public void Work_of_the_user_needs_permission()
        {
            Run("r1", nameof(Methods.Make), "a");
            MakeByUser("mine", "Create mine");

            var refusal = Refusal("r1");

            Assert.That(refusal.Message, Does.Contain("'Create mine' (made in the editor"));
            Assert.That(refusal.Hint, Does.Contain("user's work"));
            Assert.That(Names(), Is.EqualTo(new[] { "a", "mine" }));

            var report = Revert("r1", true);

            Assert.That(report.OtherChanges, Is.EqualTo(new[] { "Create mine" }));
            Assert.That(Names(), Is.Empty);
        }

        [Test]
        public void Earlier_work_of_the_user_stays()
        {
            MakeByUser("mine", "Create mine");
            Run("r1", nameof(Methods.Make), "a");

            Revert("r1");

            Assert.That(Names(), Is.EqualTo(new[] { "mine" }));
        }

        [Test]
        public void Clicks_of_the_user_are_not_in_the_way()
        {
            Run("r1", nameof(Methods.Make), "a");
            MakeByUser("x", "Select x");

            Assert.That(Revert("r1").OtherChanges, Is.Null);
        }

        [Test]
        public void Commands_that_change_nothing_are_not_in_the_way()
        {
            Run("r1", nameof(Methods.Make), "a");
            Run("r2", nameof(Methods.Steer), "x");

            Revert("r1");

            Assert.That(Names(), Is.Empty);
            Assert.That(Refusal("r2").Message, Does.Contain("nothing to undo"));
        }

        [Test]
        public void Unfinished_command_cannot_be_undone_nor_passed_over()
        {
            Run("r1", nameof(Methods.Make), "a");
            Run("r2", nameof(Methods.MakeSlowly), "b");

            Assert.That(Refusal("r2").Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(Refusal("r1", true).Message, Does.Contain("request r2").And.Contain("not finished"));
            Assert.That(Names(), Is.EqualTo(new[] { "a", "b" }));
        }

        [Test]
        public void All_groups_of_a_long_operation_are_its_own()
        {
            GateCompletion.OnAttempt = () => Methods.Create("more" + GateCompletion.Attempts);
            Run("r1", nameof(Methods.MakeSlowly), "b");
            _bridge.Update();
            GateCompletion.Open = true;
            _bridge.Update();
            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Succeeded));
            Assert.That(Names().Count, Is.GreaterThanOrEqualTo(3));

            var report = Revert("r1");

            Assert.That(report.OtherChanges, Is.Null);
            Assert.That(Names(), Is.Empty);
        }

        // ----- files -----

        [Test]
        public void Files_go_back_in_the_reverse_order()
        {
            Directory.CreateDirectory(Full("Assets"));
            File.WriteAllText(Full(File1), "first");
            Run("r1", nameof(Methods.WriteText), "second");
            Run("r2", nameof(Methods.WriteText), "third");

            var report = Revert("r1", true);

            Assert.That(report.RestoredFiles, Is.EqualTo(new[] { File1 }));
            Assert.That(report.ReplacedFiles, Is.Null);
            Assert.That(report.Notes, Is.Null);
            Assert.That(Read(File1), Is.EqualTo("first"));
        }

        [Test]
        public void File_that_cannot_be_restored_is_reported_and_can_be_tried_again()
        {
            File.WriteAllText(Full(File1), "first");
            Run("r1", nameof(Methods.WriteText), "second");
            LogAssert.Expect(LogType.Error, new Regex("were not restored"));

            UndoReport report;
            using (new FileStream(Full(File1), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                report = Revert("r1");
            }

            Assert.That(report.Problems.Single(), Does.Contain("r1"));
            Assert.That(report.Undone, Is.Empty);
            Assert.That(_bridge.Entry("r1").Undone, Is.False);

            Assert.That(Revert("r1").RestoredFiles, Is.EqualTo(new[] { File1 }));
            Assert.That(Read(File1), Is.EqualTo("first"));
        }

        [Test]
        public void Open_file_survives_a_failure_of_the_editor_and_the_rest_is_undone()
        {
            File.WriteAllText(Full(File1), "first");
            Run("r1", nameof(Methods.Make), "a");
            Run("r2", nameof(Methods.WriteText), "second");
            _bridge.Store.OpenFiles.Paths.Add(File1);
            _bridge.Store.OpenFiles.OnRefresh = () => throw new InvalidOperationException("no refresh");
            LogAssert.Expect(LogType.Error, new Regex("were not restored"));

            var report = Revert("r1", true);

            Assert.That(report.Problems.Single(), Does.Contain("r2").And.Contain("no refresh"));
            Assert.That(report.Undone.Select(o => o.RequestId), Is.EqualTo(new[] { "r1" }));
            Assert.That(Read(File1), Is.EqualTo("second"));
        }

        [Test]
        public void Older_command_waits_for_a_newer_one_that_is_not_restored()
        {
            File.WriteAllText(Full(File1), "first");
            Run("r0", nameof(Methods.Make), "a");
            Run("r1", nameof(Methods.WriteText), "second");
            Run("r2", nameof(Methods.WriteText), "third");
            _bridge.Store.OpenFiles.Paths.Add(File1);
            var refreshes = 0;
            _bridge.Store.OpenFiles.OnRefresh = () =>
            {
                if (refreshes++ == 0)
                {
                    throw new InvalidOperationException("no refresh");
                }
            };
            LogAssert.Expect(LogType.Error, new Regex("were not restored"));

            var report = Revert("r1", true);

            Assert.That(report.Problems.Count, Is.EqualTo(2));
            Assert.That(report.Problems[1], Does.Contain("request r1").And.Contain("request r2").And.Contain("has to be restored before it"));
            Assert.That(report.Undone, Is.Empty);
            Assert.That(_bridge.Entry("r1").Undone, Is.False);
            Assert.That(Read(File1), Is.EqualTo("third"));

            report = Revert("r1", true);

            Assert.That(report.Undone.Select(u => u.RequestId), Is.EqualTo(new[] { "r2", "r1" }));
            Assert.That(report.Problems, Is.Null);
            Assert.That(Read(File1), Is.EqualTo("first"));
            Assert.That(Names(), Is.EqualTo(new[] { "a" }));
        }

        [Test]
        public void Files_of_all_commands_are_restored_also_when_the_journal_is_rotated_meanwhile()
        {
            using var store = new TestStore(2000);
            var file = Path.Combine(store.ProjectRoot, File1);
            File.WriteAllText(file, "first");
            var rotations = 0;
            store.Journal.Rotated += () =>
            {
                rotations++;
                store.Files.Prune(store.Journal.Contains);
            };
            foreach (var (requestId, text) in new[] { ("r1", "second"), ("r2", "third") })
            {
                store.Journal.Start(requestId, "write", null, false, null, AccessLevel.AssetWrite);
                store.Files.For(requestId).Backup(File1);
                File.WriteAllText(file, text);
                store.Files.RecordOutcome(requestId);
                // More than a half of the limit: such a record is not carried over a rotation.
                var data = new JObject { ["text"] = new string('x', 900) };
                store.Journal.Finish(requestId, CommandStatus.Succeeded, new ResultMessage { RequestId = requestId, Ok = true, Data = data }, false);
            }

            var before = rotations;
            var report = new OperationUndo(store.Journal, store.Files, _bridge.Policy).Revert("r1", true, false);

            Assert.That(rotations, Is.GreaterThan(before), "The test is about a rotation during the undo.");
            Assert.That(report.Undone.Select(u => u.RequestId), Is.EqualTo(new[] { "r2", "r1" }));
            Assert.That(File.ReadAllText(file), Is.EqualTo("first"));
            Assert.That(store.Journal.Entries.Select(e => (e.RequestId, e.Undone)), Is.EqualTo(new[] { ("r1", true), ("r2", true) }));
        }

        [Test]
        public void Command_is_not_undone_over_a_later_one_that_the_journal_has_forgotten()
        {
            using var store = new TestStore(4000);
            // Never forgotten while it is going on, unlike the commands that come and go meanwhile.
            store.Journal.Start("long", "write", null, false, null, AccessLevel.AssetWrite);
            store.Files.For("long").RegisterCreated(File1);
            File.WriteAllText(Path.Combine(store.ProjectRoot, File1), "text");
            for (var i = 0; i < 30; i++)
            {
                store.Journal.Start($"r{i}", "write", null, false, null, AccessLevel.AssetWrite);
                Finish($"r{i}");
            }

            Finish("long");

            Assert.That(store.Journal.Contains("r0"), Is.False, "The test is about a forgotten command.");
            AssertRefused();
            store.Reload();
            AssertRefused();
            var newest = store.Journal.Entries.Last().RequestId;
            store.Files.For(newest).RegisterCreated("Assets/b.txt");
            Assert.That(new OperationUndo(store.Journal, store.Files, _bridge.Policy).Revert(newest, true, false).Problems, Is.Null);

            void AssertRefused()
            {
                var error = Assert.Throws<ToolException>(
                    () => new OperationUndo(store.Journal, store.Files, _bridge.Policy).Revert("long", true, false));
                Assert.That(error.Message, Does.Contain("after it").And.Contain("too old"));
                Assert.That(File.Exists(Path.Combine(store.ProjectRoot, File1)), Is.True);
                Assert.That(store.Journal.ReadResult("long").Ok, Is.True, "Its answer is still there.");
            }

            void Finish(string requestId)
            {
                store.Journal.Finish(requestId, CommandStatus.Succeeded, new ResultMessage { RequestId = requestId, Ok = true }, false);
            }
        }

        // ----- folders -----

        [Test]
        public void File_of_the_user_in_a_folder_of_the_command_needs_permission_and_stays()
        {
            Run("r1", nameof(Methods.WriteInFolder), "made");
            File.WriteAllText(Full("Assets/New.meta"), "by Unity");
            File.WriteAllText(Full("Assets/New/made.txt.meta"), "by Unity");
            File.WriteAllText(Full("Assets/New/mine.txt"), "user");
            File.WriteAllText(Full("Assets/New/mine.txt.meta"), "by Unity");

            var refusal = Refusal("r1");

            Assert.That(refusal.Message, Does.Contain("Assets/New/mine.txt").And.Not.Contain(".meta").And.Not.Contain("made.txt"));
            Assert.That(refusal.Message, Does.Not.Contain("replaced or deleted"));
            Assert.That(refusal.Hint, Does.Contain("includeLater").And.Contain("user's work"));
            Assert.That(Read("Assets/New/made.txt"), Is.EqualTo("made"), "Nothing is undone.");

            var report = Revert("r1", true);

            Assert.That(report.Problems, Is.Null);
            Assert.That(report.Undone.Single().RequestId, Is.EqualTo("r1"));
            Assert.That(_bridge.Entry("r1").Undone, Is.True);
            Assert.That(report.RestoredFiles, Is.EqualTo(new[] { "Assets/New/made.txt" }));
            Assert.That(report.Notes.Single(), Does.Contain("Assets/New").And.Contain("not empty"));
            Assert.That(Directory.GetFiles(Full("Assets/New")).Select(Path.GetFileName), Is.EquivalentTo(new[] { "mine.txt", "mine.txt.meta" }));
            Assert.That(File.Exists(Full("Assets/New.meta")), Is.True);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Restored_file_of_an_open_scene_gets_a_warning(bool existed)
        {
            if (existed)
            {
                File.WriteAllText(Full(File1), "theirs");
            }

            Run("r1", nameof(Methods.WriteText), "mine");
            _bridge.Store.OpenFiles.Paths.Add(File1);

            var report = Revert("r1");

            Assert.That(report.RestoredFiles, Is.EqualTo(new[] { File1 }));
            if (existed)
            {
                Assert.That(Read(File1), Is.EqualTo("theirs"));
                Assert.That(report.Notes.Single(), Does.Contain(File1).And.Contain("with another path"));
            }
            else
            {
                Assert.That(report.Notes, Is.Null, "There is no file that could be lost.");
            }
        }

        [Test]
        public void Files_of_the_commands_and_metas_in_a_new_folder_are_not_in_the_way()
        {
            Run("r1", nameof(Methods.WriteInFolder), "a");
            Run("r2", nameof(Methods.WriteInFolder), "b");
            foreach (var path in new[] { "Assets/New.meta", "Assets/New/a.txt.meta", "Assets/New/b.txt.meta" })
            {
                File.WriteAllText(Full(path), "by Unity");
            }

            Assert.That(Refusal("r1").Message, Does.Contain("request r2").And.Not.Contain("Assets/New"));
            Assert.That(Revert("r2").Notes, Is.Null);
            var report = Revert("r1");

            Assert.That(report.Notes, Is.Null);
            Assert.That(report.Problems, Is.Null);
            Assert.That(Directory.Exists(Full("Assets/New")), Is.False);
            Assert.That(File.Exists(Full("Assets/New.meta")), Is.False);
        }

        // ----- files changed after the command -----

        [Test]
        public void File_changed_by_the_user_needs_permission_and_its_content_is_kept()
        {
            File.WriteAllText(Full(File1), "first");
            Run("r1", nameof(Methods.MakeAndWrite), "second");
            File.WriteAllText(Full(File1), "by the user");

            var refusal = Refusal("r1");

            Assert.That(refusal.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(refusal.Message, Does.Contain(File1).And.Contain("the user").And.Contain("Nothing was undone"));
            Assert.That(refusal.Hint, Does.Contain("includeLater").And.Contain("ask the user"));
            Assert.That(Names(), Is.EqualTo(new[] { "second" }), "The scene is not touched either.");
            Assert.That(Read(File1), Is.EqualTo("by the user"));

            var report = Revert("r1", true);

            Assert.That(Read(File1), Is.EqualTo("first"));
            Assert.That(Names(), Is.Empty);
            var replaced = report.ReplacedFiles.Single();
            Assert.That(replaced.Path, Is.EqualTo(File1));
            _bridge.Store.Files.Prune(_bridge.Store.Journal.Contains);
            Assert.That(File.ReadAllText(replaced.KeptIn), Is.EqualTo("by the user"));
            Assert.That(_bridge.Store.Files.GetChanges("r1"), Is.Empty);
            _bridge.Store.Files.Prune(_ => false);
            Assert.That(File.Exists(replaced.KeptIn), Is.False, "It goes with the record of the command.");
        }

        [Test]
        public void New_file_changed_by_the_user_is_not_deleted_without_a_copy()
        {
            Run("r1", nameof(Methods.WriteText), "made");
            File.WriteAllText(Full(File1), "by the user");

            Assert.That(Refusal("r1").Message, Does.Contain(File1));
            var report = Revert("r1", true);

            Assert.That(File.Exists(Full(File1)), Is.False);
            Assert.That(File.ReadAllText(report.ReplacedFiles.Single().KeptIn), Is.EqualTo("by the user"));
        }

        [Test]
        public void File_deleted_by_the_user_does_not_come_back_unasked()
        {
            File.WriteAllText(Full(File1), "first");
            Run("r1", nameof(Methods.WriteText), "second");
            File.Delete(Full(File1));

            Assert.That(Refusal("r1").Message, Does.Contain(File1));
            Assert.That(Revert("r1", true).ReplacedFiles, Is.Null, "There was nothing to copy.");
            Assert.That(Read(File1), Is.EqualTo("first"));
        }

        [Test]
        public void Change_of_the_user_between_two_commands_is_kept()
        {
            File.WriteAllText(Full(File1), "first");
            Run("r1", nameof(Methods.WriteText), "second");
            File.WriteAllText(Full(File1), "by the user");
            Run("r2", nameof(Methods.WriteText), "third");

            Assert.That(Refusal("r1").Message, Does.Not.Contain(File1), "Only the newest command is compared with the disk.");
            var report = Revert("r1", true);

            Assert.That(Read(File1), Is.EqualTo("first"));
            Assert.That(File.ReadAllText(report.ReplacedFiles.Single().KeptIn), Is.EqualTo("by the user"));
        }

        [Test]
        public void Meta_file_that_Unity_makes_after_the_command_is_not_in_the_way()
        {
            Run("r1", nameof(Methods.WriteText), "made");
            File.WriteAllText(Full(File1 + ".meta"), "made by Unity");

            var report = Revert("r1");

            Assert.That(report.ReplacedFiles, Is.Null);
            Assert.That(File.Exists(Full(File1)) || File.Exists(Full(File1 + ".meta")), Is.False);
        }

        [Test]
        public void Meta_file_rewritten_after_the_command_is_not_in_the_way_but_kept()
        {
            File.WriteAllText(Full(File1), "first");
            File.WriteAllText(Full(File1 + ".meta"), "settings");
            Run("r1", nameof(Methods.WriteText), "second");
            File.WriteAllText(Full(File1 + ".meta"), "other settings");

            var report = Revert("r1");

            Assert.That(Read(File1 + ".meta"), Is.EqualTo("settings"));
            Assert.That(report.ReplacedFiles.Single().Path, Is.EqualTo(File1 + ".meta"));
            Assert.That(File.ReadAllText(report.ReplacedFiles.Single().KeptIn), Is.EqualTo("other settings"));
        }

        [Test]
        public void Record_of_an_older_version_is_undone_with_a_note()
        {
            File.WriteAllText(Full(File1), "first");
            Run("r1", nameof(Methods.WriteText), "second");
            var manifest = Path.Combine(_bridge.Store.BackupsDirectory, "r1", "manifest.json");
            var changes = JArray.Parse(File.ReadAllText(manifest));
            Assert.That(((JObject)changes[0]).Remove("after") && ((JObject)changes[0]).Remove("afterMeta"), Is.True);
            File.WriteAllText(manifest, changes.ToString());

            var report = Revert("r1");

            Assert.That(Read(File1), Is.EqualTo("first"));
            Assert.That(report.Notes.Single(), Does.Contain("not known").And.Contain(File1));
            Assert.That(File.ReadAllText(report.ReplacedFiles.Single().KeptIn), Is.EqualTo("second"));
        }

        [Test]
        public void Files_of_a_long_operation_are_compared_with_its_end()
        {
            File.WriteAllText(Full(File1), "first");
            Run("r1", nameof(Methods.WriteSlowly), "second");
            GateCompletion.OnAttempt = () => File.WriteAllText(Full(File1), "final");
            GateCompletion.Open = true;
            _bridge.Update();
            Run("r2", nameof(Methods.Steer), "x");
            File.WriteAllText(Full(File1), "by the user");
            Assert.That(Refusal("r1").Message, Does.Contain(File1));

            File.WriteAllText(Full(File1), "final");
            var report = Revert("r1");

            Assert.That(report.Notes, Is.Null);
            Assert.That(report.ReplacedFiles, Is.Null);
            Assert.That(Read(File1), Is.EqualTo("first"));
        }

        [Test]
        public void Files_of_a_command_interrupted_by_a_reload_are_compared_with_that_moment()
        {
            File.WriteAllText(Full(File1), "first");
            Run("r1", nameof(Methods.WriteAndHang), "second");
            _bridge.Reload();
            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Interrupted));

            File.WriteAllText(Full(File1), "by the user");
            Assert.That(Refusal("r1").Message, Does.Contain(File1));
            File.WriteAllText(Full(File1), "second");

            Assert.That(Revert("r1").Notes, Is.Null);
            Assert.That(Read(File1), Is.EqualTo("first"));
        }

        // ----- long operations that do not succeed -----

        [TestCase("fails", CommandStatus.Failed)]
        [TestCase("times out", CommandStatus.Failed)]
        [TestCase("is cancelled", CommandStatus.Cancelled)]
        public void Earlier_changes_of_a_long_operation_are_kept_and_can_be_undone(string end, CommandStatus status)
        {
            File.WriteAllText(Full(File1), "first");
            Run("r1", nameof(Methods.MakeSlowly), "a");
            Run("r2", nameof(Methods.WriteSlowly), "second");
            End(end, 2);

            Assert.That(_bridge.Results.Count, Is.EqualTo(2));
            foreach (var result in _bridge.Results)
            {
                Assert.That(_bridge.Entry(result.RequestId).Status, Is.EqualTo(status));
                Assert.That(result.Error.Message, Does.Contain("before that is kept"));
                Assert.That(result.Error.Hint, Does.Contain($"undo_operation for request {result.RequestId}"));
            }

            Assert.That(Names(), Is.EqualTo(new[] { "a" }));
            Assert.That(Revert("r2").Problems, Is.Null);
            Assert.That(Read(File1), Is.EqualTo("first"));
            Assert.That(Names(), Is.EqualTo(new[] { "a" }));
            Assert.That(Revert("r1").Problems, Is.Null);
            Assert.That(Names(), Is.Empty);
        }

        [TestCase("fails", nameof(Methods.SteerSlowly))]
        [TestCase("times out", nameof(Methods.SteerSlowly))]
        [TestCase("is cancelled", nameof(Methods.SteerSlowly))]
        [TestCase("fails", nameof(Methods.CopySlowly))]
        public void Long_operation_without_changes_tells_nothing_about_them(string end, string tool)
        {
            File.WriteAllText(Full(File1), "first");
            Run("r1", tool, "a");
            End(end, 1);

            var error = _bridge.Results.Single().Error;
            Assert.That(error.Message, Does.Not.Contain("kept"));
            Assert.That(error.Hint ?? "", Does.Not.Contain("undo_operation"));
        }

        // ----- refusals -----

        [Test]
        public void Files_are_not_restored_when_the_user_has_turned_off_the_level_of_their_command()
        {
            File.WriteAllText(Full(File1), "first");
            Run("r1", nameof(Methods.Make), "a");
            Run("r2", "WriteAsset", "second");
            _bridge.Policy.SetLevel(AccessLevel.AssetWrite, false);

            var refusal = Refusal("r1", true);

            Assert.That(refusal.Code, Is.EqualTo(ToolErrorCodes.AccessDenied));
            Assert.That(refusal.Message, Does.Contain("request r2").And.Contain("access level 'AssetWrite' is turned off"));
            Assert.That(refusal.Hint, Does.Contain("Preferences > Playwarden > AssetWrite"));
            Assert.That(Names(), Is.EqualTo(new[] { "a" }));
            Assert.That(Read(File1), Is.EqualTo("second"));

            _bridge.Policy.SetLevel(AccessLevel.AssetWrite, true);
            Assert.That(Revert("r1", true).Undone.Count, Is.EqualTo(2));
        }

        [Test]
        public void Level_demanded_by_the_call_is_refused_before_a_change_and_is_needed_by_the_undo_after_a_reload()
        {
            File.WriteAllText(Full(File1), "first");
            _bridge.Policy.SetLevel(AccessLevel.ScriptWrite, false);
            Run("r1", "WriteScript", "second");
            Assert.That(_bridge.Results.Single().Error.Code, Is.EqualTo(ToolErrorCodes.AccessDenied));
            Assert.That(Read(File1), Is.EqualTo("first"));

            _bridge.Policy.SetLevel(AccessLevel.ScriptWrite, true);
            Run("r2", "WriteScript", "second");
            Assert.That(Read(File1), Is.EqualTo("second"));
            Assert.That(_bridge.Entry("r2").Demanded, Is.EqualTo(new[] { AccessLevel.ScriptWrite }), "Once, although it was demanded twice.");
            _bridge.Reload();

            foreach (var level in new[] { AccessLevel.ScriptWrite, AccessLevel.AssetWrite })
            {
                _bridge.Policy.SetLevel(level, false);
                var refusal = Refusal("r2");
                Assert.That(refusal.Code, Is.EqualTo(ToolErrorCodes.AccessDenied));
                Assert.That(refusal.Message, Does.Contain($"access level '{level}' is turned off"));
                _bridge.Policy.SetLevel(level, true);
            }

            Revert("r2");
            Assert.That(Read(File1), Is.EqualTo("first"));
        }

        [Test]
        public void Tool_that_is_declared_to_only_read_cannot_demand_more()
        {
            File.WriteAllText(Full(File1), "first");
            LogAssert.Expect(LogType.Error, new Regex("is declared ReadOnly"));

            Run("r1", "ReadAndWriteScript", "second");

            Assert.That(_bridge.Results.Single().Ok, Is.False);
            Assert.That(Read(File1), Is.EqualTo("first"));
        }

        [Test]
        public void Unknown_command_is_refused()
        {
            Assert.That(Refusal("nobody").Message, Does.Contain("'nobody'"));
        }

        [Test]
        public void Command_of_an_earlier_editor_session_is_refused_and_is_not_in_the_way()
        {
            Run("r1", nameof(Methods.Make), "a");
            _bridge.Restart();
            Run("r2", nameof(Methods.Make), "b");

            var refusal = Refusal("r1", true);

            Assert.That(refusal.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(refusal.Message, Does.Contain("before the editor was started again"));
            Assert.That(Names(), Is.EqualTo(new[] { "a", "b" }));
            Revert("r2");
            Assert.That(Names(), Is.EqualTo(new[] { "a" }));
        }

        [Test]
        public void Failed_command_has_nothing_to_undo()
        {
            LogAssert.Expect(LogType.Error, new Regex("on purpose"));
            Run("r1", nameof(Methods.Make), "fail");

            Assert.That(Refusal("r1").Message, Does.Contain("what it had recorded was reverted at once"), "Not all that it had changed.");
        }

        [Test]
        public void Command_of_Edit_Mode_is_not_undone_in_Play_Mode()
        {
            Run("r1", nameof(Methods.Make), "a");

            var refusal = Assert.Throws<ToolException>(() => Undoer().Revert("r1", true, true));

            Assert.That(refusal.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(refusal.Hint, Does.Contain("exit_play_mode"));
            Assert.That(Names(), Is.EqualTo(new[] { "a" }));
        }

        [Test]
        public void Command_of_a_finished_game_is_lost_and_is_not_in_the_way()
        {
            Run("r1", nameof(Methods.Make), "a");
            _bridge.Store.Journal.Start("p1", "play", null, true, Undo.GetCurrentGroup() + 100, AccessLevel.SceneWrite);
            _bridge.Store.Journal.Finish("p1", CommandStatus.Succeeded, new ResultMessage { RequestId = "p1", Ok = true }, false);

            Assert.That(Refusal("p1").Message, Does.Contain("lost when Play Mode ended"));
            Revert("r1");

            Assert.That(Names(), Is.Empty);
        }

        [Test]
        public void Command_without_undo_of_a_finished_game_is_not_said_to_be_lost()
        {
            // Such as set_save_data: the files of the game stay as it has left them.
            _bridge.Store.Journal.Start("p1", "play", null, true, null, AccessLevel.SceneWrite);
            _bridge.Store.Journal.Finish("p1", CommandStatus.Succeeded, new ResultMessage { RequestId = "p1", Ok = true }, false);

            Assert.That(Refusal("p1").Message, Does.Contain("nothing to undo").And.Not.Contain("lost"));
        }

        // ----- tools without Undo -----

        [Test]
        public void Tool_without_undo_opens_no_group()
        {
            var group = Undo.GetCurrentGroup();

            Run("r1", nameof(Methods.Steer), "x");
            Run("r2", nameof(Methods.SteerSlowly), "y");
            _bridge.Update(3);
            GateCompletion.Open = true;
            _bridge.Update();

            Assert.That(_bridge.Results.Select(r => r.Ok), Is.EqualTo(new[] { true, true }));
            Assert.That(Undo.GetCurrentGroup(), Is.EqualTo(group));
            Assert.That(_bridge.Entry("r1").UndoGroup, Is.Null);
            Assert.That(_bridge.Entry("r2").UndoGroup, Is.Null);
        }

        [Test]
        public void Long_operation_without_undo_opens_no_group_after_a_reload()
        {
            Run("r1", nameof(Methods.SteerSlowly), "y");
            _bridge.Reload();
            var group = Undo.GetCurrentGroup();

            _bridge.Update(3);
            GateCompletion.Open = true;
            _bridge.Update();

            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Succeeded));
            Assert.That(Undo.GetCurrentGroup(), Is.EqualTo(group));
        }

        [Test]
        public void Files_of_a_failed_tool_without_undo_are_restored()
        {
            File.WriteAllText(Full(File1), "first");
            LogAssert.Expect(LogType.Error, new Regex("on purpose"));

            Run("r1", nameof(Methods.WriteAndFail), "second");

            Assert.That(_bridge.Results.Single().Ok, Is.False);
            Assert.That(Read(File1), Is.EqualTo("first"));
        }

        [Test]
        public void Open_file_of_a_failed_tool_survives_a_failed_rollback()
        {
            File.WriteAllText(Full(File1), "first");
            _bridge.Store.OpenFiles.Paths.Add(File1);
            _bridge.Store.OpenFiles.OnRefresh = () => throw new InvalidOperationException("no refresh");
            LogAssert.Expect(LogType.Error, new Regex("on purpose"));
            LogAssert.Expect(LogType.Error, new Regex("were not restored after its failure"));

            Run("r1", nameof(Methods.WriteAndFail), "second");

            Assert.That(_bridge.Results.Single().Error.Message, Does.Contain("on purpose").And.Contain("no refresh"));
            Assert.That(Read(File1), Is.EqualTo("second"));
            Assert.That(_bridge.Entry("r1").RolledBack, Is.False);

            _bridge.Store.OpenFiles.OnRefresh = null;
            Assert.That(Revert("r1").RestoredFiles, Is.EqualTo(new[] { File1 }), "The undo can be asked for again.");
            Assert.That(Read(File1), Is.EqualTo("first"));
        }

        // ----- the stack of Unity -----

        [Test]
        public void Last_command_is_undone_when_the_stack_cannot_be_read()
        {
            Run("r1", nameof(Methods.Make), "a");

            var report = BlindUndoer().Revert("r1", false, false);

            Assert.That(report.Undone.Single().RequestId, Is.EqualTo("r1"));
            Assert.That(report.OtherChanges, Is.Null);
            Assert.That(Names(), Is.Empty);
        }

        [Test]
        public void Unknown_later_changes_need_permission_when_the_stack_cannot_be_read()
        {
            Run("r0", nameof(Methods.Steer), "x");
            Run("r1", nameof(Methods.Make), "a");
            MakeByUser("mine", "Create mine");

            var refusal = Assert.Throws<ToolException>(() => BlindUndoer().Revert("r1", false, false));

            Assert.That(refusal.Message, Does.Contain("does not tell what"));
            Assert.That(Names(), Is.EqualTo(new[] { "a", "mine" }));
            refusal = Assert.Throws<ToolException>(() => BlindUndoer().Revert("r0", true, false));
            Assert.That(refusal.Message, Does.Contain("nothing to undo"));

            BlindUndoer().Revert("r1", true, false);

            Assert.That(Names(), Is.Empty);
        }

        [Test]
        public void Stack_of_this_Unity_can_be_read()
        {
            Assert.That(UndoStack.Read(), Is.Not.Null.And.Empty);
            MakeByUser("a", "Create a");
            MakeByUser("b", "Create b");
            MakeByUser("c", "Create c");

            var steps = UndoStack.Read();

            Assert.That(steps.Select(s => s.Name), Is.EqualTo(new[] { "Create a", "Create b", "Create c" }));
            Assert.That(steps.Select(s => s.Group), Is.Ordered.And.Unique);

            Undo.PerformUndo();

            Assert.That(UndoStack.Read().Select(s => s.Name), Is.EqualTo(new[] { "Create a", "Create b" }), "What can only be redone is left out.");
        }

        private static (System.Reflection.MethodInfo, BridgeToolAttribute) Plain(string method)
        {
            return ToolTestHelper.Candidate(typeof(Methods), method, new BridgeToolAttribute(method, "Test tool") { UsesUndo = false });
        }

        private static void MakeByUser(string name, string step)
        {
            Undo.IncrementCurrentGroup();
            Undo.SetCurrentGroupName(step);
            Undo.RegisterCreatedObjectUndo(new GameObject(Prefix + name), step);
            Undo.IncrementCurrentGroup();
        }

        private static List<string> Names()
        {
            return Object.FindObjectsByType<GameObject>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                .Where(g => g.name.StartsWith(Prefix))
                .Select(g => g.name.Substring(Prefix.Length))
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
        }

        private void Run(string requestId, string tool, string name)
        {
            _bridge.Enqueue(requestId, tool, new JObject { ["name"] = name });
            _bridge.Update();
        }

        // Ends the waiting operations in the next update.
        private void End(string end, int count)
        {
            switch (end)
            {
                case "fails":
                    GateCompletion.OnAttempt = () => throw new InvalidOperationException("on purpose");
                    for (var i = 0; i < count; i++)
                    {
                        LogAssert.Expect(LogType.Error, new Regex("on purpose"));
                    }

                    break;
                case "times out":
                    _bridge.Store.Now += TimeSpan.FromMinutes(5);
                    break;
                default:
                    for (var i = 1; i <= count; i++)
                    {
                        _bridge.Dispatcher.Cancel("r" + i);
                    }

                    break;
            }

            _bridge.Update();
        }

        private OperationUndo Undoer()
        {
            return new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy);
        }

        // In a version of Unity where the internal methods are gone.
        private OperationUndo BlindUndoer()
        {
            return new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy, () => null);
        }

        private UndoReport Revert(string requestId, bool includeLater = false)
        {
            return Undoer().Revert(requestId, includeLater, false);
        }

        private ToolException Refusal(string requestId, bool includeLater = false)
        {
            return Assert.Throws<ToolException>(() => Revert(requestId, includeLater));
        }

        private string Full(string path)
        {
            return Path.Combine(_bridge.Store.ProjectRoot, path);
        }

        private string Read(string path)
        {
            return File.ReadAllText(Full(path));
        }

        private static class Methods
        {
            public static string Root;

            public static object Make(string name)
            {
                Create(name);
                return name == "fail" ? throw new InvalidOperationException("on purpose") : new { Name = name };
            }

            public static object WriteText(ToolContext context, string name)
            {
                var path = Path.Combine(Root, File1);
                if (File.Exists(path))
                {
                    context.Files.Backup(File1);
                    File.WriteAllText(path, name);
                }
                else
                {
                    File.WriteAllText(path, name);
                    context.Files.RegisterCreated(File1);
                }

                return new { Name = name };
            }

            public static object WriteScript(ToolContext context, string name)
            {
                context.Demand(AccessLevel.ScriptWrite);
                context.Demand(AccessLevel.ScriptWrite);
                return WriteText(context, name);
            }

            public static object WriteInFolder(ToolContext context, string name)
            {
                const string folder = "Assets/New";
                if (!Directory.Exists(Path.Combine(Root, folder)))
                {
                    Directory.CreateDirectory(Path.Combine(Root, folder));
                    context.Files.RegisterCreated(folder);
                }

                File.WriteAllText(Path.Combine(Root, folder, name + ".txt"), name);
                context.Files.RegisterCreated($"{folder}/{name}.txt");
                return new { Name = name };
            }

            public static object WriteAndFail(ToolContext context, string name)
            {
                WriteText(context, name);
                throw new InvalidOperationException("on purpose");
            }

            public static object MakeAndWrite(ToolContext context, string name)
            {
                Create(name);
                return WriteText(context, name);
            }

            public static ToolResult WriteSlowly(ToolContext context, string name)
            {
                WriteText(context, name);
                return SteerSlowly(name);
            }

            // The change itself does not happen.
            public static ToolResult CopySlowly(ToolContext context, string name)
            {
                context.Files.Backup(File1);
                return SteerSlowly(name);
            }

            public static async Task<ToolResult> WriteAndHang(ToolContext context, string name)
            {
                WriteText(context, name);
                await new TaskCompletionSource<bool>().Task;
                return ToolResult.Ok();
            }

            public static ToolResult MakeSlowly(string name)
            {
                Create(name);
                return SteerSlowly(name);
            }

            public static object Steer(string name)
            {
                return new { Name = name };
            }

            public static ToolResult SteerSlowly(string name)
            {
                return ToolResult.CompleteWhen<GateCompletion>(new { Label = name }, TimeSpan.FromSeconds(60));
            }

            public static void Create(string name)
            {
                Undo.RegisterCreatedObjectUndo(new GameObject(Prefix + name), "Create");
            }
        }
    }
}
