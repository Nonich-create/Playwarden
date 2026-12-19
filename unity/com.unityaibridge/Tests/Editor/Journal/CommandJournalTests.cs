using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.History;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests.Journal
{
    public class CommandJournalTests
    {
        private TestStore _store;

        private CommandJournal Journal => _store.Journal;

        [SetUp]
        public void SetUp()
        {
            _store = new TestStore();
        }

        [TearDown]
        public void TearDown()
        {
            _store.Dispose();
        }

        [Test]
        public void Started_command_is_in_the_file_at_once()
        {
            Journal.Start("r1", "plant", new JObject { ["count"] = 3 }, false, 7, AccessLevel.SceneWrite);

            var line = JObject.Parse(_store.ReadJournal());
            Assert.That((string)line["requestId"], Is.EqualTo("r1"));
            Assert.That((string)line["status"], Is.EqualTo("Running"));
            Assert.That((string)line["tool"], Is.EqualTo("plant"));
            Assert.That((string)line["editorSessionId"], Is.EqualTo("session-1"));
            Assert.That((int)line["undoGroup"], Is.EqualTo(7));
            Assert.That((int)line["args"]["count"], Is.EqualTo(3));
            Assert.That(Journal.TryGet("r1", out var entry), Is.True);
            Assert.That(entry.Status, Is.EqualTo(CommandStatus.Running));
            Assert.That(entry.IsFinished, Is.False);
            Assert.That(Journal.ReadResult("r1"), Is.Null, "There is no result before the end.");
        }

        [Test]
        public void Outcome_is_kept_without_the_content_of_images()
        {
            var result = Result("r1", new JObject { ["at"] = "2026-12-18T10:00:00Z", ["size"] = 1.5 });
            result.Images = new List<ImageData> { new ImageData { MimeType = "image/png", Base64 = "AQID" } };
            result.PlayMode = true;
            result.Persistent = true;
            Journal.Start("r1", "shoot", null, true, null, AccessLevel.ReadOnly);

            Journal.Finish("r1", CommandStatus.Succeeded, result, false);

            Assert.That(_store.ReadJournal(), Does.Not.Contain("AQID"));
            var saved = Journal.ReadResult("r1");
            Assert.That(saved.RequestId, Is.EqualTo("r1"));
            Assert.That(saved.Ok, Is.True);
            Assert.That(saved.Data["at"].Type, Is.EqualTo(JTokenType.String), "A string that looks like a date stays a string.");
            Assert.That((string)saved.Data["at"], Is.EqualTo("2026-12-18T10:00:00Z"));
            Assert.That((double)saved.Data["size"], Is.EqualTo(1.5));
            Assert.That(saved.Images.Single().MimeType, Is.EqualTo("image/png"));
            Assert.That(saved.Images.Single().Base64, Is.Empty);
            Assert.That(saved.PlayMode, Is.True);
            Assert.That(saved.Persistent, Is.True);
            Assert.That(result.Images.Single().Base64, Is.EqualTo("AQID"), "The answer to the sender is not touched.");
        }

        [Test]
        public void Password_in_an_address_does_not_get_into_the_file_and_the_rest_of_the_answer_stays()
        {
            var data = new JObject
            {
                ["list"] = new JArray("https://me:S3cret@host/a.git", 5, new JObject { ["at"] = "2026-12-18T10:00:00Z", ["text"] = "see https://host/a?token=S3cret" }), ["none"] = null
            };
            var failure = Failure("r2", ErrorCodes.ToolFailed, "Cannot clone https://me:S3cret@host/a.git");
            failure.Error.Hint = "Open https://me:S3cret@host";
            Journal.Start("r1", "look", null, false, 3, AccessLevel.SceneWrite);
            Journal.Start("r2", "look", null, false, 4, AccessLevel.SceneWrite);

            Journal.Finish("r1", CommandStatus.Succeeded, Result("r1", data), false);
            Journal.Finish("r2", CommandStatus.Failed, failure, false);
            Journal.MarkUndone("r1");
            _store.Reload();

            Assert.That(_store.ReadJournal(), Does.Not.Contain("S3cret"));
            var saved = Journal.ReadResult("r1").Data;
            Assert.That((string)saved["list"][0], Is.EqualTo("https://***@host/a.git"));
            Assert.That((int)saved["list"][1], Is.EqualTo(5));
            Assert.That((string)saved["list"][2]["at"], Is.EqualTo("2026-12-18T10:00:00Z"));
            Assert.That((string)saved["list"][2]["text"], Is.EqualTo("see https://host/a?token=***"));
            Assert.That(Journal.ReadResult("r2").Error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
            Assert.That(Journal.ReadResult("r2").Error.Message, Is.EqualTo("Cannot clone https://***@host/a.git"));
            Assert.That(Journal.ReadResult("r2").Error.Hint, Is.EqualTo("Open https://***@host"));
            Assert.That(data.ToString() + failure.Error.Message, Does.Contain("me:S3cret"), "The answer to the sender is not touched.");
        }

        [Test]
        public void Change_of_packages_that_was_cut_off_is_not_pushed_out_of_the_journal_of_the_next_session()
        {
            _store.Dispose();
            _store = new TestStore(20000);
            Journal.Start("cut", "change_packages", null, false, null, AccessLevel.PackageManagement);
            Journal.Start("scene", "plant", null, false, 5, AccessLevel.SceneWrite);
            _store.Restart("session-2");
            Journal.Finish("cut", CommandStatus.Interrupted, Failure("cut", ErrorCodes.OutcomeUnknown, "cut off"), false);
            Journal.Finish("scene", CommandStatus.Interrupted, Failure("scene", ErrorCodes.OutcomeUnknown, "cut off"), false);

            for (var i = 0; i < 20; i++)
            {
                Read(i, 5000);
            }

            Assert.That(Journal.TryGet("cut", out var entry), Is.True);
            Assert.That(Journal.CanUndo(entry), Is.True);
            Assert.That(Journal.Contains("scene"), Is.False);
        }

        [Test]
        public void Journal_is_read_again_after_a_reload()
        {
            Journal.Start("r1", "plant", null, false, 3, AccessLevel.SceneWrite);
            Journal.Finish("r1", CommandStatus.Succeeded, Result("r1", new JObject { ["trees"] = 5 }), false);
            Journal.Start("r2", "wait", null, true, 4, AccessLevel.SceneWrite);
            Journal.Start("r3", "cut", null, false, 5, AccessLevel.SceneWrite);
            Journal.Finish("r3", CommandStatus.Failed, Failure("r3", ErrorCodes.ObjectNotFound, "No such tree"), true);
            var started = Journal.Entries[0].Started;

            _store.Reload();

            var entries = Journal.Entries;
            Assert.That(entries.Select(e => e.RequestId), Is.EqualTo(new[] { "r1", "r2", "r3" }));
            Assert.That(entries.Select(e => e.Status), Is.EqualTo(
                new[] { CommandStatus.Succeeded, CommandStatus.Running, CommandStatus.Failed }));
            Assert.That(entries.Select(e => e.Tool), Is.EqualTo(new[] { "plant", "wait", "cut" }));
            Assert.That(entries.Select(e => e.UndoGroup), Is.EqualTo(new int?[] { 3, 4, 5 }));
            Assert.That(entries.Select(e => e.RolledBack), Is.EqualTo(new[] { false, false, true }));
            Assert.That(entries.Select(e => e.PlayMode), Is.EqualTo(new[] { false, true, false }));
            Assert.That(entries.Select(e => e.EditorSessionId), Is.All.EqualTo("session-1"));
            Assert.That(entries[0].Started, Is.EqualTo(started));
            Assert.That(entries[0].Started.Kind, Is.EqualTo(DateTimeKind.Utc));
            Assert.That(entries[0].Time, Is.GreaterThanOrEqualTo(started));
            Assert.That((int)Journal.ReadResult("r1").Data["trees"], Is.EqualTo(5));
            Assert.That(Journal.ReadResult("r2"), Is.Null);
            Assert.That(Journal.ReadResult("r3").Error.Message, Is.EqualTo("No such tree"));
        }

        [Test]
        public void Commands_of_an_earlier_editor_keep_its_session()
        {
            Journal.Start("r1", "plant", null, false, 3, AccessLevel.SceneWrite);

            _store.Restart("session-2");
            Journal.Finish("r1", CommandStatus.Interrupted, Failure("r1", ErrorCodes.OutcomeUnknown, "Interrupted"), false);
            Journal.Start("r2", "plant", null, false, 1, AccessLevel.SceneWrite);

            Assert.That(Journal.Entries.Select(e => e.EditorSessionId), Is.EqualTo(new[] { "session-1", "session-2" }));
        }

        [Test]
        public void Used_id_cannot_be_started_again()
        {
            Journal.Start("r1", "plant", null, false, 3, AccessLevel.SceneWrite);
            Journal.Finish("r1", CommandStatus.Succeeded, Result("r1"), false);

            Assert.That(() => Journal.Start("r1", "plant", null, false, 4, AccessLevel.SceneWrite), Throws.InvalidOperationException);
            _store.Reload();
            Assert.That(() => Journal.Start("r1", "plant", null, false, 4, AccessLevel.SceneWrite), Throws.InvalidOperationException);
            Assert.That(Journal.Entries.Single().Status, Is.EqualTo(CommandStatus.Succeeded));
        }

        [Test]
        public void Unfinished_last_line_is_dropped_and_the_file_goes_on()
        {
            Journal.Start("r1", "plant", null, false, 3, AccessLevel.SceneWrite);
            Journal.Finish("r1", CommandStatus.Succeeded, Result("r1"), false);
            Journal.Start("r2", "plant", null, false, 4, AccessLevel.SceneWrite);
            Journal.Dispose();
            // The editor died while it was writing the outcome of r2.
            File.AppendAllText(Journal.FilePath, "{\"requestId\":\"r2\",\"status\":\"Succee");

            _store.Reload();

            Assert.That(Journal.Entries.Select(e => e.Status), Is.EqualTo(new[] { CommandStatus.Succeeded, CommandStatus.Running }));
            Journal.Finish("r2", CommandStatus.Interrupted, Failure("r2", ErrorCodes.OutcomeUnknown, "Interrupted"), false);
            Journal.Start("r3", "plant", null, false, 5, AccessLevel.SceneWrite);
            _store.Reload();
            Assert.That(Journal.Entries.Select(e => e.Status), Is.EqualTo(
                new[] { CommandStatus.Succeeded, CommandStatus.Interrupted, CommandStatus.Running }));
            Assert.That(Journal.ReadResult("r2").Error.Code, Is.EqualTo(ErrorCodes.OutcomeUnknown));
            var lines = _store.ReadJournal().Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
            Assert.That(lines.Length, Is.EqualTo(5));
            Assert.That(lines.Select(l => (string)JObject.Parse(l)["requestId"]), Is.EqualTo(new[] { "r1", "r1", "r2", "r2", "r3" }));
        }

        [Test]
        public void Unreadable_lines_are_skipped()
        {
            Journal.Start("r1", "plant", null, false, 3, AccessLevel.SceneWrite);
            Journal.Dispose();
            File.AppendAllText(Journal.FilePath, "not json\n{\"status\":\"Running\"}\n\n{\"requestId\":\"r2\",\"status\":\"Flying\"}\n");
            LogAssert.Expect(LogType.Error, new Regex("3 lines of the command journal .* cannot be read"));

            _store.Reload();
            Journal.Start("r3", "plant", null, false, 4, AccessLevel.SceneWrite);

            Assert.That(Journal.Entries.Select(e => e.RequestId), Is.EqualTo(new[] { "r1", "r3" }));
        }

        [Test]
        public void Full_file_becomes_the_previous_one_and_the_oldest_commands_are_forgotten()
        {
            const int maxBytes = 2000;
            _store.Dispose();
            _store = new TestStore(maxBytes);
            var rotations = 0;
            Journal.Rotated += () => rotations++;
            Journal.Start("live", "wait", null, false, 1, AccessLevel.ReadOnly);
            Journal.Wait("live", "Some.Completion, Some.Assembly", DateTime.UtcNow.AddHours(1));

            for (var i = 0; i < 60; i++)
            {
                Journal.Start($"r{i}", "plant", new JObject { ["number"] = i }, false, i, AccessLevel.ReadOnly);
                Journal.Finish($"r{i}", CommandStatus.Succeeded, Result($"r{i}", new JObject { ["text"] = new string('x', 100), ["number"] = i }), false);
            }

            Assert.That(rotations, Is.GreaterThan(5));
            AssertRotated();
            var known = Journal.Entries.Count;

            _store.Reload();

            AssertRotated();
            Assert.That(Journal.Entries.Count, Is.EqualTo(known));

            void AssertRotated()
            {
                foreach (var name in new[] { CommandJournal.FileName, CommandJournal.PreviousFileName })
                {
                    Assert.That(new FileInfo(Path.Combine(_store.DataDirectory, name)).Length, Is.InRange(1, maxBytes), name);
                }

                var entries = Journal.Entries;
                Assert.That(entries.Count, Is.InRange(3, 20));
                Assert.That(Journal.Contains("r0"), Is.False, "The oldest commands are forgotten.");
                Assert.That(entries[0].RequestId, Is.EqualTo("live"), "A command that is not finished is never forgotten.");
                Assert.That(entries[0].Status, Is.EqualTo(CommandStatus.Waiting));
                Assert.That(entries[0].UndoGroup, Is.EqualTo(1));
                Assert.That(entries.Last().RequestId, Is.EqualTo("r59"));
                Assert.That(_store.ReadJournal(CommandJournal.PreviousFileName), Does.Contain($"\"{entries[1].RequestId}\""));
                foreach (var entry in entries.Skip(1))
                {
                    // Also from the previous file.
                    Assert.That($"r{Journal.ReadResult(entry.RequestId).Data["number"]}", Is.EqualTo(entry.RequestId));
                }
            }
        }

        [Test]
        public void Command_that_is_not_finished_is_kept_even_when_only_the_previous_file_knows_it()
        {
            _store.Dispose();
            _store = new TestStore(2000);
            Journal.Start("live", "wait", new JObject { ["seconds"] = 5 }, false, 1, AccessLevel.ReadOnly);
            // As if the editor had died in the middle of a rotation: the file is renamed, and nothing is carried over yet.
            Journal.Dispose();
            File.Move(
                Path.Combine(_store.DataDirectory, CommandJournal.FileName),
                Path.Combine(_store.DataDirectory, CommandJournal.PreviousFileName));
            _store.Reload();
            Assert.That(Journal.Entries.Single().RequestId, Is.EqualTo("live"));

            for (var i = 0; i < 40; i++)
            {
                Journal.Start($"r{i}", "plant", null, false, i, AccessLevel.ReadOnly);
                Journal.Finish($"r{i}", CommandStatus.Succeeded, Result($"r{i}", new JObject { ["text"] = new string('x', 100) }), false);
            }

            Assert.That(Journal.Contains("r0"), Is.False, "The files were rotated more than once.");
            Assert.That(Journal.TryGet("live", out var entry), Is.True);
            Assert.That(entry.Status, Is.EqualTo(CommandStatus.Running));

            _store.Reload();

            Assert.That(Journal.Entries[0].RequestId, Is.EqualTo("live"));
            Assert.That(Journal.Entries[0].UndoGroup, Is.EqualTo(1));
            Journal.Finish("live", CommandStatus.Succeeded, Result("live", new JObject { ["done"] = true }), false);
            Assert.That((bool)Journal.ReadResult("live").Data["done"], Is.True);
        }

        [Test]
        public void Results_are_read_on_another_thread_while_the_file_is_written_and_rotated()
        {
            const int count = 300;
            _store.Dispose();
            _store = new TestStore(4000);
            var journal = Journal;
            var read = 0;
            using var stop = new CancellationTokenSource();
            var reader = Task.Run(() =>
            {
                var random = new System.Random(1);
                while (!stop.IsCancellationRequested)
                {
                    var number = random.Next(count);
                    var known = journal.TryGet($"r{number}", out var entry);
                    var result = journal.ReadResult($"r{number}");
                    if (result != null)
                    {
                        // A wrong offset or a wrong file would give the record of another command.
                        Assert.That(result.RequestId, Is.EqualTo($"r{number}"));
                        Assert.That((int)result.Data["number"], Is.EqualTo(number));
                        // The command may have been executed between the two calls above.
                        Assert.That(known ? entry.RequestId : $"r{number}", Is.EqualTo($"r{number}"));
                        read++;
                    }
                }
            });

            for (var i = 0; i < count; i++)
            {
                Journal.Start($"r{i}", "plant", null, false, i, AccessLevel.ReadOnly);
                Journal.Finish($"r{i}", CommandStatus.Succeeded, Result($"r{i}", new JObject { ["number"] = i }), false);
            }

            stop.Cancel();
            reader.Wait();
            Assert.That(read, Is.Positive);
            Assert.That(Journal.Contains("r0"), Is.False, "The file was rotated meanwhile.");
        }

        [Test]
        public void Result_that_does_not_fit_into_a_file_is_replaced_by_a_note()
        {
            _store.Dispose();
            _store = new TestStore(2000);
            Journal.Start("r1", "dump", null, false, null, AccessLevel.ReadOnly);

            Journal.Finish("r1", CommandStatus.Succeeded, Result("r1", new JObject { ["text"] = new string('x', 5000) }), false);

            var saved = Journal.ReadResult("r1");
            Assert.That(saved.Ok, Is.True);
            Assert.That((string)saved.Data["notKept"], Does.Contain("too much for the journal"));
        }

        [Test]
        public void Large_arguments_are_replaced_by_a_note()
        {
            Journal.Start("r1", "write", new JObject { ["text"] = new string('x', 20000) }, false, 1, AccessLevel.SceneWrite);

            var line = JObject.Parse(_store.ReadJournal());
            Assert.That((string)line["args"]["notKept"], Does.Contain("too much for the journal"));
            Assert.That(line["args"]["text"], Is.Null);
        }

        [Test]
        public void Outcome_that_cannot_be_written_is_kept_until_the_reload()
        {
            Journal.Start("r1", "plant", null, false, 3, AccessLevel.SceneWrite);
            Journal.Dispose();
            LogAssert.Expect(LogType.Error, new Regex("command journal .* was not written: request r1 \\('plant'\\) is Succeeded"));

            Journal.Finish("r1", CommandStatus.Succeeded, Result("r1", new JObject { ["trees"] = 5 }), false);

            Assert.That(Journal.Entries.Single().Status, Is.EqualTo(CommandStatus.Succeeded));
            Assert.That((int)Journal.ReadResult("r1").Data["trees"], Is.EqualTo(5));
            _store.Reload();
            Assert.That(Journal.Entries.Single().Status, Is.EqualTo(CommandStatus.Running), "The file knows only the start.");
        }

        [Test]
        public void Start_fails_when_the_record_cannot_be_written()
        {
            Journal.Dispose();

            Assert.That(() => Journal.Start("r1", "plant", null, false, 3, AccessLevel.SceneWrite), Throws.InstanceOf<IOException>());
            Assert.That(Journal.Contains("r1"), Is.False);
        }

        [Test]
        public void Unknown_command_gets_no_record()
        {
            LogAssert.Expect(LogType.Error, new Regex("Request nobody is not in the command journal"));

            Journal.MarkUndone("nobody");

            Assert.That(Journal.Contains("nobody"), Is.False);
            Assert.That(_store.ReadJournal(), Is.Empty);
        }

        [Test]
        public void New_state_of_a_command_keeps_everything_else()
        {
            Journal.Start("r0", "plant", null, false, 3, AccessLevel.SceneWrite);
            Journal.Start("r1", "plant", null, true, 4, AccessLevel.AssetWrite, "claude s1", true);
            Journal.AddDemanded("r1", AccessLevel.ScriptWrite);
            Journal.Finish("r1", CommandStatus.Failed, Failure("r1", ErrorCodes.ToolFailed, "No"), true);
            Journal.SetChanges("r1", new ChangeSet
            {
                Summary = "Created 1 object.",
                Objects = new List<ChangedObject> { new ChangedObject { Target = "/Tree", Change = "created", Details = new List<string> { "a" }, Count = 2 } },
                Files = new List<ChangedFile> { new ChangedFile { Path = "Assets/A.txt", Change = "changed" } },
                ObjectsOmitted = 3,
                FilesOmitted = 4
            });
            Journal.TryGet("r1", out var before);

            Journal.MarkUndone("r1");
            _store.Reload();

            Journal.TryGet("r1", out var after);
            Assert.That(after.Undone, Is.True);
            Assert.That(before.Undone, Is.False, "An entry that is handed out does not change.");
            foreach (var property in typeof(JournalEntry).GetProperties().Where(p => p.Name != "Undone" && p.Name != "Time"))
            {
                // Lists of objects are compared by what they say.
                Assert.That(JournalJson.ToText(property.GetValue(after)), Is.EqualTo(JournalJson.ToText(property.GetValue(before))), property.Name);
                Assert.That(property.GetValue(after), Is.Not.Null, property.Name);
            }
        }

        [Test]
        public void Deep_result_survives_the_journal()
        {
            const int depth = 100;
            var data = new JObject { ["leaf"] = true };
            for (var i = 1; i < depth; i++)
            {
                data = new JObject { ["child"] = data };
            }

            Journal.Start("r1", "look", null, false, null, AccessLevel.ReadOnly);
            Journal.Finish("r1", CommandStatus.Succeeded, Result("r1", data), false);
            _store.Reload();

            Assert.That(Journal.Entries.Single().Status, Is.EqualTo(CommandStatus.Succeeded));
            Assert.That(JToken.DeepEquals(Journal.ReadResult("r1").Data, data), Is.True);
        }

        [Test]
        public void Records_of_an_older_version_are_read()
        {
            Journal.Dispose();
            File.WriteAllText(
                Journal.FilePath,
                "{\"requestId\":\"r1\",\"status\":\"Running\",\"tool\":\"plant\",\"time\":\"2026-12-18T10:00:00.5Z\","
                + "\"started\":\"2026-12-18T10:00:00.5Z\",\"editorSessionId\":\"session-1\",\"undoGroup\":3,\"playMode\":false,"
                + "\"rolledBack\":false,\"undone\":false}\n"
                + "{\"requestId\":\"r1\",\"status\":\"Succeeded\",\"tool\":\"plant\",\"time\":\"2026-12-18T10:00:01Z\","
                + "\"started\":\"2026-12-18T10:00:00.5Z\",\"editorSessionId\":\"session-1\",\"undoGroup\":3,\"playMode\":false,"
                + "\"rolledBack\":false,\"undone\":false,\"result\":{\"kind\":\"result\",\"requestId\":\"r1\",\"ok\":true,\"data\":{\"trees\":5}}}\n");

            _store.Reload();
            Journal.Start("r2", "plant", null, false, 4, AccessLevel.SceneWrite);
            _store.Reload();

            Assert.That(Journal.Entries.Select(e => e.RequestId), Is.EqualTo(new[] { "r1", "r2" }));
            Assert.That(Journal.Entries[0].Started, Is.EqualTo(new DateTime(2026, 12, 18, 10, 0, 0, 500, DateTimeKind.Utc)));
            Assert.That(Journal.Entries[0].Access, Is.Null);
            Assert.That((int)Journal.ReadResult("r1").Data["trees"], Is.EqualTo(5));
        }

        // ----- what a rotation keeps for undo_operation -----

        [Test]
        public void Reading_does_not_push_changes_out_of_the_journal()
        {
            _store.Dispose();
            _store = new TestStore(20000);
            Journal.Rotated += () => _store.Files.Prune(Journal.Contains);
            Change("old");
            _store.Restart("session-2");
            Journal.Rotated += () => _store.Files.Prune(Journal.Contains);
            Change("c1");
            Change("undone");
            Journal.MarkUndone("undone");
            Change("large", 6000);
            Change("failed", rolledBack: true);
            _store.Files.For("c1").RegisterCreated("Assets/a.txt");
            _store.Files.For("undone").RegisterCreated("Assets/b.txt");
            for (var i = 0; i < 20; i++)
            {
                Read(i, 5000);
                if (i == 10)
                {
                    Change("c2");
                }
            }

            AssertKept();
            _store.Reload();
            AssertKept();

            void AssertKept()
            {
                var changes = Journal.Entries.Where(e => e.Tool == "plant").ToList();
                Assert.That(changes.Select(e => e.RequestId), Is.EqualTo(new[] { "c1", "large", "c2" }), "In the order of their start.");
                Assert.That(changes.Select(e => e.Status), Is.All.EqualTo(CommandStatus.Succeeded));
                Assert.That(changes.Select(e => e.UndoGroup), Is.All.EqualTo(5));
                Assert.That(((string)Journal.ReadResult("c1").Data["text"]).Length, Is.EqualTo(10));
                Assert.That((string)Journal.ReadResult("large").Data["notKept"], Does.Contain("too much for the journal"));
                Assert.That(Journal.Contains("read0"), Is.False);
                Assert.That(_store.Files.GetChanges("c1").Count, Is.EqualTo(1));
                Assert.That(_store.Files.GetChanges("undone"), Is.Empty);
            }
        }

        [Test]
        public void Large_answer_is_left_out_only_when_its_file_is_deleted()
        {
            _store.Dispose();
            _store = new TestStore(20000);
            var rotations = 0;
            Journal.Rotated += () => rotations++;
            Change("large", 6000);
            Read(0, 9000);
            Read(1, 9000);
            Assert.That(rotations, Is.EqualTo(1));
            Assert.That(((string)Journal.ReadResult("large").Data["text"])?.Length, Is.EqualTo(6000));

            Read(2, 12000);

            Assert.That(rotations, Is.EqualTo(2));
            Assert.That((string)Journal.ReadResult("large").Data["notKept"], Is.Not.Null);
        }

        [Test]
        public void Newest_changes_are_kept_when_there_are_too_many()
        {
            const int maxBytes = 20000;
            _store.Dispose();
            _store = new TestStore(maxBytes);
            for (var i = 0; i < 200; i++)
            {
                Change($"c{i}", 500);
            }

            for (var i = 0; i < 10; i++)
            {
                Read(i, 5000);
            }

            var changes = Journal.Entries.Where(e => e.Tool == "plant").Select(e => e.RequestId).ToList();
            Assert.That(changes.Count, Is.InRange(5, 30), "A half of each of the two files.");
            Assert.That(changes, Is.EqualTo(Enumerable.Range(200 - changes.Count, changes.Count).Select(i => $"c{i}")), "The newest ones.");
            Assert.That(new FileInfo(Journal.FilePath).Length, Is.LessThanOrEqualTo(maxBytes));
        }

        [TestCase(3, false)]
        [TestCase(11, false)]
        [TestCase(16, false)]
        [TestCase(3, true)]
        [TestCase(16, true)]
        public void Known_changes_are_the_newest_without_a_gap_also_when_large_ones_are_shortened(int period, bool reload)
        {
            const int count = 80;
            _store.Dispose();
            _store = new TestStore(20000);
            var rotations = 0;
            var shortened = 0;
            Journal.Rotated += () => rotations++;
            for (var i = 0; i < count; i++)
            {
                Change($"c{i}", i % period == 1 ? 5000 : 900);
                if (reload)
                {
                    _store.Reload();
                }

                var known = Journal.Entries.Select(e => e.RequestId).ToList();
                Assert.That(known, Is.EqualTo(Enumerable.Range(i + 1 - known.Count, known.Count).Select(n => $"c{n}")), $"After c{i}.");
                Assert.That(known.Count, Is.GreaterThanOrEqualTo(Math.Min(i + 1, 4)), $"After c{i}.");

                // Wherever the whole record still is, it gives the answer.
                var files = _store.ReadJournal() + (File.Exists(Path.Combine(_store.DataDirectory, CommandJournal.PreviousFileName))
                    ? _store.ReadJournal(CommandJournal.PreviousFileName)
                    : "");
                var whole = files.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(JObject.Parse)
                    .Where(l => l["result"]?["data"]?["text"] != null).Select(l => (string)l["requestId"]).ToList();
                foreach (var id in known)
                {
                    var data = Journal.ReadResult(id).Data;
                    Assert.That(data["text"] != null, Is.EqualTo(whole.Contains(id)), $"{id} after c{i}.");
                    shortened += data["notKept"] != null ? 1 : 0;
                }
            }

            Assert.That(shortened, Is.Positive);
            Assert.That(reload || rotations > 2, Is.True);
        }

        [Test]
        public void Locked_previous_file_does_not_stop_the_journal()
        {
            const int maxBytes = 2000;
            _store.Dispose();
            _store = new TestStore(maxBytes);
            var rotations = 0;
            Journal.Rotated += () => rotations++;
            var number = 0;
            while (rotations == 0)
            {
                Step();
            }

            var known = Journal.Entries.Select(e => e.RequestId).ToList();
            LogAssert.ignoreFailingMessages = true;
            try
            {
                // A virus scanner or a viewer.
                using (new FileStream(
                           Path.Combine(_store.DataDirectory, CommandJournal.PreviousFileName), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    for (var i = 0; i < 10; i++)
                    {
                        known.Add(Step());
                    }

                    Assert.That(rotations, Is.EqualTo(1));
                    Assert.That(new FileInfo(Journal.FilePath).Length, Is.GreaterThan(maxBytes), "The file goes on growing.");
                    AssertKnown();
                }
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }

            _store.Reload();
            AssertKnown();
            Journal.Rotated += () => rotations++;
            Step();
            Assert.That(rotations, Is.EqualTo(2), "And is rotated as soon as that is possible.");

            void AssertKnown()
            {
                Assert.That(Journal.Entries.Select(e => e.RequestId), Is.EqualTo(known));
                Assert.That(known.Select(id => Journal.ReadResult(id)?.RequestId), Is.EqualTo(known));
            }

            string Step()
            {
                Read(number);
                return $"read{number++}";
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Code_that_has_run_can_be_read_as_long_as_the_command_is_listed(bool reload)
        {
            _store.Dispose();
            _store = new TestStore(20000);
            var rotations = 0;
            Journal.Rotated += () => rotations++;
            Journal.Start("code", "execute_csharp", new JObject { ["source"] = "return 1;\n// end" }, false, 5, AccessLevel.CodeExecution);
            Assert.That((string)Journal.ReadArgs("code")["source"], Is.EqualTo("return 1;\n// end"), "Also while it runs.");
            Journal.Finish("code", CommandStatus.Succeeded, Result("code"), false);
            Journal.SetChanges("code", new ChangeSet { Summary = "Nothing." });
            for (var i = 0; i < 12; i++)
            {
                Read(i, 5000);
                if (reload)
                {
                    _store.Reload();
                    Journal.Rotated += () => rotations++;
                }
            }

            Assert.That(rotations, Is.GreaterThan(2), "The file with the first record is gone.");
            Assert.That(Journal.Contains("read0"), Is.False);
            Assert.That((string)Journal.ReadArgs("code")?["source"], Is.EqualTo("return 1;\n// end"));
            Assert.That(Journal.ReadArgs("read11"), Is.Null, "It had none.");
            Assert.That(Journal.ReadArgs("nobody"), Is.Null);
        }

        [Test]
        public void Code_that_is_kept_does_not_push_changes_out_of_the_journal()
        {
            _store.Dispose();
            _store = new TestStore(20000);
            for (var i = 0; i < 4; i++)
            {
                Journal.Start($"code{i}", "execute_csharp", new JObject { ["source"] = new string((char)('a' + i), 4000) }, false, 5, AccessLevel.CodeExecution);
                Journal.Finish($"code{i}", CommandStatus.Succeeded, Result($"code{i}"), false);
            }

            for (var i = 0; i < 8; i++)
            {
                Read(i, 5000);
            }

            Assert.That(Journal.Entries.Where(e => e.Tool == "execute_csharp").Select(e => e.RequestId), Is.EqualTo(new[] { "code0", "code1", "code2", "code3" }));
            Assert.That(((string)Journal.ReadArgs("code3")["source"]).Length, Is.EqualTo(4000), "The newest one is kept.");
            Assert.That(Journal.ReadArgs("code0"), Is.Null);
        }

        private void Change(string requestId, int size = 10, bool rolledBack = false)
        {
            Journal.Start(requestId, "plant", null, false, 5, AccessLevel.SceneWrite);
            var result = Result(requestId, new JObject { ["text"] = new string('x', size) });
            Journal.Finish(requestId, rolledBack ? CommandStatus.Failed : CommandStatus.Succeeded, result, rolledBack);
        }

        private void Read(int number, int size = 200)
        {
            Journal.Start($"read{number}", "look", null, false, null, AccessLevel.ReadOnly);
            Journal.Finish($"read{number}", CommandStatus.Succeeded, Result($"read{number}", new JObject { ["text"] = new string('y', size) }), false);
        }

        private static ResultMessage Result(string requestId, JObject data = null)
        {
            return new ResultMessage { RequestId = requestId, Ok = true, Data = data };
        }

        private static ResultMessage Failure(string requestId, string code, string message)
        {
            return new ResultMessage { RequestId = requestId, Ok = false, Error = new ErrorInfo { Code = code, Message = message } };
        }
    }
}
