using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.BuiltinTools;
using UnityAiBridge.Editor.History;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Tests.Journal;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Editor.Tests.History
{
    /// <summary>What a command has changed is kept in the journal with the command.</summary>
    public class ChangeJournalTests
    {
        private TestStore _store;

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
        public void Changes_stay_with_the_command_over_a_reload_and_leave_its_time_and_result_alone()
        {
            _store.Journal.Start("r1", "plant", null, false, 3, AccessLevel.SceneWrite, "claude-code s1");
            _store.Journal.Finish("r1", CommandStatus.Succeeded, new ResultMessage { RequestId = "r1", Ok = true }, false);
            _store.Journal.TryGet("r1", out var finished);
            var finishedAt = finished.Time;

            _store.Journal.SetChanges("r1", new ChangeSet
            {
                Summary = "Created 1 object, changed 1 file.",
                Objects = new List<ChangedObject>
                {
                    new ChangedObject { Target = "/Tree", Change = "created", Details = new List<string> { "with 2 objects below it" } }
                },
                Files = new List<ChangedFile> { new ChangedFile { Path = "Assets/Notes.txt", Change = "changed" } },
                ObjectsOmitted = 4
            });
            _store.Reload();

            Assert.That(_store.Journal.TryGet("r1", out var entry), Is.True);
            Assert.That(entry.Summary, Is.EqualTo("Created 1 object, changed 1 file."));
            Assert.That(entry.ChangedObjects.Single().Target, Is.EqualTo("/Tree"));
            Assert.That(entry.ChangedObjects.Single().Details, Is.EqualTo(new[] { "with 2 objects below it" }));
            Assert.That(entry.ChangedFiles.Single().Path, Is.EqualTo("Assets/Notes.txt"));
            Assert.That(entry.ObjectsOmitted, Is.EqualTo(4));
            Assert.That(entry.FilesOmitted, Is.Null);
            Assert.That(entry.Client, Is.EqualTo("claude-code s1"));
            Assert.That(entry.Status, Is.EqualTo(CommandStatus.Succeeded));
            Assert.That(entry.Time, Is.EqualTo(finishedAt), "Its time is when it finished, not when the changes were written.");
            Assert.That(_store.Journal.ReadResult("r1").Ok, Is.True);
        }

        [Test]
        public void Changes_of_a_command_that_the_journal_does_not_know_are_not_written()
        {
            var before = _store.ReadJournal();

            _store.Journal.SetChanges("nothing", new ChangeSet { Summary = "Created 1 object." });

            Assert.That(_store.ReadJournal(), Is.EqualTo(before));
        }

        [Test]
        public void Record_of_an_older_version_has_no_changes_and_the_history_says_so()
        {
            var directory = Path.Combine(_store.Root, "older");
            Directory.CreateDirectory(directory);
            File.WriteAllText(
                Path.Combine(directory, CommandJournal.FileName),
                "{\"requestId\":\"old1\",\"status\":\"Succeeded\",\"tool\":\"plant\",\"time\":\"2026-12-01T10:00:00Z\","
                + "\"started\":\"2026-12-01T10:00:00Z\",\"editorSessionId\":\"old\"}\n"
                + "{\"requestId\":\"old2\",\"status\":\"Succeeded\",\"tool\":\"look\",\"access\":\"ReadOnly\",\"time\":\"2026-12-01T10:00:01Z\","
                + "\"started\":\"2026-12-01T10:00:01Z\",\"editorSessionId\":\"old\"}\n");

            using (var journal = new CommandJournal(directory, "session-2"))
            {
                var entry = journal.Entries.First();
                Assert.That(entry.ChangedObjects, Is.Null);
                Assert.That(entry.ChangedFiles, Is.Null);
                Assert.That(entry.Summary, Is.Null);
                Assert.That(entry.Client, Is.Null);

                var history = HistoryTools.Read(journal.Entries, 50, null, null, false);

                Assert.That(history.Operations.Select(o => o.RequestId), Is.EqualTo(new[] { "old2", "old1" }));
                Assert.That(history.Operations.Select(o => o.Summary), Is.EqualTo(new[]
                {
                    "Read only: nothing was changed.", "No changes were recorded."
                }));
                Assert.That(HistoryTools.Read(journal.Entries, 50, null, null, true).Operations, Is.Empty);
            }
        }
    }
}
