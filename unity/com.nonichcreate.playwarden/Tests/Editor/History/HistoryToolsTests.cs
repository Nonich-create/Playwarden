using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playwarden.Editor.BuiltinTools;
using Playwarden.Editor.Dispatching;
using Playwarden.Editor.Journal;
using Playwarden.Editor.Registry;
using Playwarden.Editor.Tests.Dispatching;
using Playwarden.Editor.Tests.Registry;
using Playwarden.Protocol;
using Playwarden.Sdk;
using UnityEditor;

namespace Playwarden.Editor.Tests.History
{
    /// <summary>get_operation_history: what an agent gets when it asks what was done in the editor.</summary>
    public class HistoryToolsTests
    {
        private const string PrefsKey = "Playwarden.tests.historytools";

        private DispatcherHarness _bridge;
        private Func<CommandJournal> _previous;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            var look = new BridgeToolAttribute(nameof(Methods.Look), "Test tool") { Access = AccessLevel.ReadOnly };
            var history = typeof(HistoryTools).GetMethod(nameof(HistoryTools.GetOperationHistory));
            var usage = typeof(HistoryTools).GetMethod(nameof(HistoryTools.GetToolUsage));
            _bridge = new DispatcherHarness(
                PrefsKey,
                new[]
                {
                    (history, (BridgeToolAttribute)Attribute.GetCustomAttribute(history, typeof(BridgeToolAttribute))),
                    (usage, (BridgeToolAttribute)Attribute.GetCustomAttribute(usage, typeof(BridgeToolAttribute))),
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

        [TestCase(CommandStatus.Succeeded, false)]
        [TestCase(CommandStatus.Failed, true)]
        public void Command_of_the_game_is_not_told_as_harmless(CommandStatus status, bool rolledBack)
        {
            var journal = _bridge.Store.Journal;
            journal.Start("g1", "run_game_command", null, true, null, AccessLevel.SceneWrite);
            journal.Finish("g1", status, new ResultMessage { RequestId = "g1", Ok = status == CommandStatus.Succeeded }, rolledBack);

            var operation = HistoryTools.Read(journal.Entries, 50, null, null, true).Operations.Single();

            Assert.That(operation.MayHaveChangedMore, Is.True);
            Assert.That(operation.Summary, Does.Contain(rolledBack ? "may have changed other things, which stay" : "does not see everything"));
        }

        [Test]
        public void Usage_counts_the_commands_of_each_tool_with_the_most_called_first()
        {
            var journal = _bridge.Store.Journal;
            Finish(journal, "a1", "paint", CommandStatus.Succeeded);
            Finish(journal, "a2", "paint", CommandStatus.Failed, ToolErrorCodes.ObjectNotFound);
            Finish(journal, "a3", "paint", CommandStatus.Failed, ToolErrorCodes.ObjectNotFound);
            Finish(journal, "a4", "paint", CommandStatus.Cancelled);
            Finish(journal, "b1", "dig", CommandStatus.Succeeded);
            journal.Start("b2", "dig", null, false, null, AccessLevel.SceneWrite);

            var usage = HistoryTools.Usage(journal, new[] { ("paint", "Terrain"), ("idle", "Scene") }, 50, null, false);

            Assert.That(usage.Tools.Select(t => t.Tool), Is.EqualTo(new[] { "paint", "dig" }));
            Assert.That((usage.Commands, usage.Total, usage.NextCursor), Is.EqualTo((6, 2, (string)null)));
            Assert.That(usage.Since, Is.EqualTo(journal.Entries.Min(e => e.Started)));
            var paint = usage.Tools[0];
            Assert.That((paint.Category, paint.Calls, paint.Failed), Is.EqualTo(("Terrain", 4, 3)));
            Assert.That(paint.Errors.Select(e => (e.Code, e.Count)), Is.EqualTo(new[] { (ToolErrorCodes.ObjectNotFound, 2), ("Cancelled", 1) }));
            Assert.That(paint.AverageSeconds, Is.GreaterThanOrEqualTo(0).And.LessThan(60));
            Assert.That(paint.MaxSeconds, Is.GreaterThanOrEqualTo(paint.AverageSeconds));
            var dig = usage.Tools[1];
            Assert.That((dig.Category, dig.Calls, dig.Failed, dig.Errors), Is.EqualTo(((string)null, 2, 0, (List<ErrorCount>)null)), "A running command has not failed.");
            Assert.That(dig.LastCalled, Is.EqualTo(journal.Entries.Single(e => e.RequestId == "b2").Started));
        }

        [Test]
        public void Usage_lists_the_tools_that_were_never_called_only_when_asked_and_in_parts()
        {
            var journal = _bridge.Store.Journal;
            Finish(journal, "a1", "paint", CommandStatus.Succeeded);
            var tools = new[] { ("paint", "Terrain"), ("zoom", "Scene"), ("idle", "Scene") };

            var first = HistoryTools.Usage(journal, tools, 2, null, true);
            var rest = HistoryTools.Usage(journal, tools, 2, first.NextCursor, true);

            Assert.That(first.Tools.Select(t => (t.Tool, t.Calls)), Is.EqualTo(new[] { ("paint", 1), ("idle", 0) }));
            Assert.That((first.Total, first.NextCursor), Is.EqualTo((3, "2")));
            Assert.That(rest.Tools.Select(t => t.Tool), Is.EqualTo(new[] { "zoom" }));
            Assert.That(rest.NextCursor, Is.Null);
            Assert.That(rest.Tools[0].LastCalled, Is.Null);
            Assert.That(rest.Tools[0].AverageSeconds, Is.Null);
        }

        [TestCase(0, null)]
        [TestCase(501, null)]
        [TestCase(10, "x")]
        public void Usage_refuses_a_wrong_limit_or_cursor(int limit, string cursor)
        {
            var error = Assert.Throws<ToolException>(() => HistoryTools.Usage(_bridge.Store.Journal, new (string, string)[0], limit, cursor, false));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
        }

        [Test]
        public void Usage_tool_only_reads_and_counts_itself_too()
        {
            Assert.That(_bridge.Invoker.Prepare("get_tool_usage", null).Tool.Access, Is.EqualTo(AccessLevel.ReadOnly));
            Run("Nothing");
            Call("get_tool_usage", new { });

            var answer = Call("get_tool_usage", new { limit = 500, includeUnused = true });

            Assert.That(answer.Ok, Is.True, answer.Error?.Message);
            var calls = answer.Data["tools"].ToDictionary(t => (string)t["tool"], t => (int)t["calls"]);
            Assert.That((calls["get_tool_usage"], calls["Nothing"]), Is.EqualTo((2, 1)));
            Assert.That(calls["create_game_object"], Is.Zero, "The editor has it, and nobody has called it.");
            Assert.That(calls.Keys, Has.No.Member("run_compiled_code"), "A part of a tool of the server is no tool of its own.");
        }

        [Test]
        public void Usage_counts_C_sharp_code_once_and_not_the_question_for_its_references()
        {
            var journal = _bridge.Store.Journal;
            journal.Start("c1", "execute_csharp", null, false, null, AccessLevel.ReadOnly);
            journal.Finish("c1", CommandStatus.Succeeded, new ResultMessage { RequestId = "c1", Ok = true }, false);
            journal.Start("c2", "execute_csharp", null, false, null, AccessLevel.CodeExecution);
            journal.Finish("c2", CommandStatus.Succeeded, new ResultMessage { RequestId = "c2", Ok = true }, false);

            Assert.That(HistoryTools.Usage(journal, new (string, string)[0], 50, null, false).Tools.Single().Calls, Is.EqualTo(1));
        }

        [Test]
        public void Usage_measures_only_the_commands_whose_end_is_known()
        {
            var journal = _bridge.Store.Journal;
            Finish(journal, "t0", "slow", CommandStatus.Succeeded);
            Thread.Sleep(20);
            journal.Start("t1", "slow", null, false, null, AccessLevel.SceneWrite);
            Thread.Sleep(60);
            journal.Finish("t1", CommandStatus.Succeeded, new ResultMessage { RequestId = "t1", Ok = true }, false);
            Finish(journal, "t2", "undone", CommandStatus.Succeeded);
            journal.MarkUndone("t2");
            // Closed by the next start of the editor, however late that is.
            Finish(journal, "t3", "broken", CommandStatus.Interrupted);

            var usage = HistoryTools.Usage(journal, new (string, string)[0], 50, null, false).Tools.ToDictionary(t => t.Tool);

            Assert.That(usage["slow"].MaxSeconds, Is.GreaterThanOrEqualTo(0.05));
            Assert.That(usage["slow"].AverageSeconds, Is.LessThan(usage["slow"].MaxSeconds), "Of a quick command and a slow one.");
            Assert.That(usage["slow"].LastCalled, Is.EqualTo(journal.Entries.Single(e => e.RequestId == "t1").Started), "The latest, not the first.");
            Assert.That((usage["undone"].AverageSeconds, usage["undone"].MaxSeconds), Is.EqualTo(((double?)null, (double?)null)));
            Assert.That((usage["broken"].AverageSeconds, usage["broken"].Failed), Is.EqualTo(((double?)null, 1)));
        }

        // ----- helpers -----

        private static void Finish(CommandJournal journal, string id, string tool, CommandStatus status, string code = null)
        {
            journal.Start(id, tool, null, false, null, AccessLevel.SceneWrite);
            var result = new ResultMessage { RequestId = id, Ok = status == CommandStatus.Succeeded };
            if (code != null)
            {
                result.Error = new ErrorInfo { Code = code, Message = "It failed." };
            }

            journal.Finish(id, status, result, false);
        }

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
