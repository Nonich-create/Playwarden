using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.BuiltinTools;
using UnityAiBridge.Editor.Dispatching;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Editor.Tests.Registry;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;

namespace UnityAiBridge.Editor.Tests.History
{
    /// <summary>get_operation_history: what an agent gets when it asks what was done in the editor.</summary>
    public class HistoryToolsTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.historytools";

        private DispatcherHarness _bridge;
        private Func<CommandJournal> _previous;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            var look = new BridgeToolAttribute(nameof(Methods.Look), "Test tool") { Access = AccessLevel.ReadOnly };
            var history = typeof(HistoryTools).GetMethod(nameof(HistoryTools.GetOperationHistory));
            _bridge = new DispatcherHarness(
                PrefsKey,
                new[]
                {
                    (history, (BridgeToolAttribute)Attribute.GetCustomAttribute(history, typeof(BridgeToolAttribute))),
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Nothing)),
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Report)),
                    ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Look), look)
                },
                recordChanges: true);
            _previous = HistoryTools.Journal;
            HistoryTools.Journal = () => _bridge.Store.Journal;
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            HistoryTools.Journal = _previous;
            _bridge.Dispose();
            Undo.ClearAll();
        }

        [Test]
        public void Tool_only_reads_and_is_registered_under_its_name()
        {
            var tool = _bridge.Invoker.Prepare("get_operation_history", null).Tool;

            Assert.That(tool.Access, Is.EqualTo(AccessLevel.ReadOnly));
            Assert.That(tool.UsesUndo, Is.False);
            Assert.That(tool.ToDescriptor().Destructive, Is.False);
            Assert.That(tool.InputSchema["properties"].Select(p => ((JProperty)p).Name), Is.EquivalentTo(new[] { "limit", "cursor", "tool", "onlyChanges" }));
        }

        [Test]
        public void Commands_come_newest_first_with_what_each_has_changed()
        {
            Run("Nothing");
            Run("Report", new { target = "/Door", before = "closed", after = "open" }, "claude-code s1");

            var data = History();

            Assert.That(data["operations"].Select(o => (string)o["tool"]), Is.EqualTo(new[] { "get_operation_history", "Report", "Nothing" }));
            var report = data["operations"][1];
            Assert.That((string)report["requestId"], Is.EqualTo("r2"));
            Assert.That((string)report["client"], Is.EqualTo("claude-code s1"));
            Assert.That((string)report["state"], Is.EqualTo("Succeeded"));
            Assert.That((string)report["summary"], Is.EqualTo("Changed 1 object."));
            Assert.That((string)report["changedObjects"][0]["target"], Is.EqualTo("/Door"));
            Assert.That((string)report["changedObjects"][0]["change"], Is.EqualTo("changed"));
            Assert.That((string)report["changedObjects"][0]["details"][0], Is.EqualTo("closed -> open"));
            Assert.That(report["changedFiles"], Is.Null);
            Assert.That(report["time"], Is.Not.Null);
            Assert.That((int)data["total"], Is.EqualTo(3));
            Assert.That(data["nextCursor"], Is.Null);
            Assert.That((string)data["operations"][2]["summary"], Is.EqualTo("No changes were recorded."));
        }

        [Test]
        public void Dry_run_is_told_as_one()
        {
            _bridge.Store.Journal.Start("d1", "Report", null, false, 1, AccessLevel.SceneWrite, dryRun: true);
            _bridge.Store.Journal.Finish("d1", CommandStatus.Succeeded, new ResultMessage { RequestId = "d1", Ok = true, DryRun = true }, true);

            var data = History()["operations"].Single(o => (string)o["requestId"] == "d1");

            Assert.That((bool)data["dryRun"], Is.True);
            Assert.That((string)data["summary"], Is.EqualTo("Dry run: nothing was changed."));
            Assert.That(data["rolledBack"], Is.Null, "It did not fail.");
        }

        [Test]
        public void Filters_leave_out_other_tools_and_commands_without_changes()
        {
            Run("Nothing");
            Run("Report", new { target = "/A", before = "1", after = "2" });
            Run("Look");
            Run("Report", new { target = "/B", before = "1", after = "2" });

            Assert.That(History(new { onlyChanges = true })["operations"].Select(o => (string)o["requestId"]), Is.EqualTo(new[] { "r4", "r2" }));
            Assert.That(History(new { tool = "Nothing" })["operations"].Select(o => (string)o["requestId"]), Is.EqualTo(new[] { "r1" }));
            Assert.That((int)History(new { tool = "Look", onlyChanges = true })["total"], Is.EqualTo(0));
            Assert.That((string)History(new { tool = "Look" })["operations"][0]["summary"], Is.EqualTo("Read only: nothing was changed."));
        }

        [Test]
        public void Pages_follow_each_other_also_when_new_commands_come_between()
        {
            for (var i = 0; i < 5; i++)
            {
                Run("Report", new { target = "/T" + i, before = "a", after = "b" });
            }

            var first = History(new { limit = 2, onlyChanges = true });
            Run("Report", new { target = "/Late", before = "a", after = "b" });
            var second = History(new { limit = 2, onlyChanges = true, cursor = (string)first["nextCursor"] });
            var third = History(new { limit = 2, onlyChanges = true, cursor = (string)second["nextCursor"] });

            Assert.That(first["operations"].Select(o => (string)o["requestId"]), Is.EqualTo(new[] { "r5", "r4" }));
            Assert.That(second["operations"].Select(o => (string)o["requestId"]), Is.EqualTo(new[] { "r3", "r2" }));
            Assert.That(third["operations"].Select(o => (string)o["requestId"]), Is.EqualTo(new[] { "r1" }));
            Assert.That((int)first["total"], Is.EqualTo(5));
            Assert.That(third["nextCursor"], Is.Null);
        }

        [Test]
        public void Wrong_arguments_are_refused_with_a_hint()
        {
            var tooMany = Call("get_operation_history", new { limit = 501 });
            var badCursor = Call("get_operation_history", new { cursor = "next" });

            Assert.That(tooMany.Error.Code, Is.EqualTo(ErrorCodes.InvalidArguments));
            Assert.That(tooMany.Error.Message, Does.Contain("from 1 to 500"));
            Assert.That(badCursor.Error.Code, Is.EqualTo(ErrorCodes.InvalidArguments));
            Assert.That(badCursor.Error.Hint, Does.Contain("nextCursor"));
        }

        [Test]
        public void Undone_and_reverted_commands_are_marked()
        {
            Run("Report", new { target = "/A", before = "1", after = "2" });
            _bridge.Store.Journal.MarkUndone("r1");

            var operation = History(new { tool = "Report" })["operations"][0];

            Assert.That((bool)operation["undone"], Is.True);
            Assert.That(operation["rolledBack"], Is.Null, "What is not so is left out.");
            Assert.That(operation["playMode"], Is.Null);
        }

        [TestCase(AccessLevel.SceneWrite, null, CommandStatus.Succeeded, false, false)]
        [TestCase(AccessLevel.ReadOnly, null, CommandStatus.Interrupted, false, false)]
        [TestCase(AccessLevel.SceneWrite, null, CommandStatus.Failed, true, false)]
        [TestCase(AccessLevel.SceneWrite, null, CommandStatus.Interrupted, false, true)]
        [TestCase(AccessLevel.SceneWrite, null, CommandStatus.Running, false, true)]
        [TestCase(AccessLevel.CodeExecution, null, CommandStatus.Succeeded, false, true)]
        // Only what the code has recorded was reverted.
        [TestCase(AccessLevel.CodeExecution, null, CommandStatus.Failed, true, true)]
        [TestCase(AccessLevel.Administrative, null, CommandStatus.Succeeded, false, true)]
        [TestCase(AccessLevel.SceneWrite, AccessLevel.CodeExecution, CommandStatus.Succeeded, false, true)]
        public void Command_whose_effects_are_not_known_is_not_hidden(
            AccessLevel access, AccessLevel? demanded, CommandStatus status, bool rolledBack, bool listed)
        {
            var journal = _bridge.Store.Journal;
            journal.Start("x1", "some_tool", null, false, 1, access);
            if (demanded != null)
            {
                journal.AddDemanded("x1", demanded.Value);
            }

            if (status != CommandStatus.Running)
            {
                journal.Finish("x1", status, new ResultMessage { RequestId = "x1", Ok = status == CommandStatus.Succeeded }, rolledBack);
            }

            var only = HistoryTools.Read(journal.Entries, 50, null, null, true).Operations;
            var all = HistoryTools.Read(journal.Entries, 50, null, null, false).Operations.Single();

            Assert.That(only.Count, Is.EqualTo(listed ? 1 : 0));
            Assert.That(all.MayHaveChangedMore, Is.EqualTo(listed ? true : (bool?)null));
            Assert.That(all.Summary, listed && status != CommandStatus.Running ? Does.Match("not see|not known|may have|Of C# code") : Is.Not.Empty);
        }

        // ----- helpers -----

        private string Run(string tool, object args = null, string client = "")
        {
            var id = "r" + ++_number;
            _bridge.Enqueue(id, tool, args == null ? null : JObject.FromObject(args), 60000, client);
            // Without frames the record of the command is closed by the updates.
            _bridge.Update(3);
            Assert.That(_bridge.Results.Last(r => r.RequestId == id).Ok, Is.True);
            return id;
        }

        private ResultMessage Call(string tool, object args)
        {
            var id = "r" + ++_number;
            _bridge.Enqueue(id, tool, JObject.FromObject(args));
            _bridge.Update(3);
            return _bridge.Results.Last(r => r.RequestId == id);
        }

        private JToken History(object args = null)
        {
            var result = Call("get_operation_history", args ?? new { });
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            return result.Data;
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

            public static ToolResult Report(ToolContext context, string target, string before = null, string after = null)
            {
                context.ReportChange(target, before, after);
                return ToolResult.Ok();
            }
        }
    }
}
