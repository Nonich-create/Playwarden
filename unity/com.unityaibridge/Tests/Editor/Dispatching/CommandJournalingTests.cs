using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Tests.Registry;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests.Dispatching
{
    /// <summary>A request id is executed at most once, and the outcome of its command is not lost.</summary>
    public class CommandJournalingTests
    {
        private readonly List<GameObject> _created = new List<GameObject>();

        private DispatcherHarness _bridge;

        [SetUp]
        public void SetUp()
        {
            var readOnly = new BridgeToolAttribute(nameof(Methods.Look), "Test tool") { Access = AccessLevel.ReadOnly };
            _bridge = new DispatcherHarness("UnityAiBridge.tests.journaling", new[]
            {
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Note)),
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Act)),
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.ActAndWait)),
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Picture)),
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Look), readOnly)
            });
            Methods.Calls = new List<string>();
            Methods.Action = null;
            Methods.Gate = new TaskCompletionSource<bool>();
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            foreach (var gameObject in _created)
            {
                if (gameObject != null)
                {
                    Object.DestroyImmediate(gameObject);
                }
            }

            _created.Clear();
            Undo.ClearAll();
        }

        [Test]
        public void Repeated_request_id_gets_the_saved_result_and_does_not_run_again()
        {
            _bridge.Enqueue("r1", nameof(Methods.Note), Text("a"));
            _bridge.Update();

            _bridge.Enqueue("r1", nameof(Methods.Note), Text("b"));
            _bridge.Update();

            Assert.That(Methods.Calls, Is.EqualTo(new[] { "a" }));
            var results = _bridge.Results;
            Assert.That(results.Select(r => r.RequestId), Is.EqualTo(new[] { "r1", "r1" }));
            Assert.That(results.Select(r => (string)r.Data["text"]), Is.EqualTo(new[] { "a", "a" }));
            Assert.That(results[1].Persistent, Is.True);
        }

        [Test]
        public void Used_id_is_answered_before_the_new_call_is_looked_at()
        {
            _bridge.Enqueue("r1", nameof(Methods.Note), Text("a"));
            _bridge.Update();
            var answers = new List<BridgeMessage>();

            Assert.That(_bridge.Dispatcher.TryRepeat("r1", answers.Add), Is.True);
            Assert.That(_bridge.Dispatcher.TryRepeat("r2", answers.Add), Is.False);

            Assert.That((string)((ResultMessage)answers.Single()).Data["text"], Is.EqualTo("a"));
        }

        [Test]
        public void Saved_result_is_returned_after_a_reload_and_after_a_restart()
        {
            _bridge.Enqueue("r1", nameof(Methods.Note), Text("a"));
            _bridge.Update();

            _bridge.Reload();
            _bridge.Enqueue("r1", nameof(Methods.Note), Text("b"));
            _bridge.Restart();
            _bridge.Enqueue("r1", nameof(Methods.Note), Text("c"));
            _bridge.Update(2);

            Assert.That(Methods.Calls, Is.EqualTo(new[] { "a" }));
            Assert.That(_bridge.Results.Select(r => (string)r.Data["text"]), Is.EqualTo(new[] { "a", "a", "a" }));
        }

        [Test]
        public void Failed_command_does_not_run_again_either()
        {
            var calls = 0;
            Methods.Action = _ =>
            {
                calls++;
                throw new ToolException(ToolErrorCodes.ObjectNotFound, "No such tree", "Plant one");
            };
            _bridge.Enqueue("r1", nameof(Methods.Act));
            _bridge.Update();

            _bridge.Enqueue("r1", nameof(Methods.Act));
            _bridge.Update();

            Assert.That(calls, Is.EqualTo(1));
            Assert.That(_bridge.Results.Select(r => r.Error.Code), Is.All.EqualTo(ErrorCodes.ObjectNotFound));
            Assert.That(_bridge.Results.Select(r => r.Error.Hint), Is.EqualTo(new[] { "Plant one", "Plant one" }));
            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Failed));
        }

        [Test]
        public void Command_is_in_the_file_before_its_tool_is_called()
        {
            string seen = null;
            Methods.Action = _ => seen = _bridge.Store.ReadJournal();
            _bridge.Enqueue("r1", nameof(Methods.Act), new JObject());

            _bridge.Update();

            var line = JObject.Parse(seen);
            Assert.That((string)line["requestId"], Is.EqualTo("r1"));
            Assert.That((string)line["status"], Is.EqualTo("Running"));
            Assert.That((string)line["tool"], Is.EqualTo(nameof(Methods.Act)));
            Assert.That((int)line["undoGroup"], Is.EqualTo(_bridge.Entry("r1").UndoGroup));
            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Succeeded));
        }

        [Test]
        public void Journal_keeps_what_the_agent_asked_for()
        {
            _bridge.Enqueue("r1", nameof(Methods.Note), Text("a"));

            _bridge.Update();

            var start = JObject.Parse(_bridge.Store.ReadJournal().Split('\n')[0]);
            Assert.That((string)start["args"]["text"], Is.EqualTo("a"));
            Assert.That((string)start["editorSessionId"], Is.EqualTo("session-1"));
        }

        [Test]
        public void Result_that_came_after_the_time_limit_is_kept()
        {
            Methods.Action = _ => { };
            _bridge.Enqueue("r1", nameof(Methods.ActAndWait), null, 50);
            _bridge.Update();
            Assert.That(_bridge.Take().Error.Code, Is.EqualTo(ErrorCodes.OutcomeUnknown));

            Methods.Gate.SetResult(true);
            _bridge.Update();

            Assert.That(_bridge.Results, Is.Empty, "The sender has its answer already.");
            var fate = _bridge.Query("r1");
            Assert.That(fate.Status, Is.EqualTo(CommandStatus.Succeeded));
            Assert.That(fate.Result.Ok, Is.True);
            Assert.That(fate.Result.RequestId, Is.EqualTo("r1"));
        }

        [Test]
        public void Query_tells_the_state_of_a_command_and_brings_its_result()
        {
            Methods.Action = _ => { };
            var inbox = new List<BridgeMessage>();
            Assert.That(_bridge.Query("r1", inbox).Status, Is.EqualTo(CommandStatus.NotReceived));

            _bridge.Enqueue("r1", nameof(Methods.ActAndWait));
            _bridge.Enqueue("r2", nameof(Methods.Note), Text("a"));
            Assert.That(_bridge.Query("r2", inbox).Status, Is.EqualTo(CommandStatus.Queued));
            Assert.That(_bridge.Query("r2", inbox).Result, Is.Null);
            _bridge.Update();
            Assert.That(_bridge.Query("r1", inbox).Status, Is.EqualTo(CommandStatus.Running));
            Assert.That(_bridge.Query("r1", inbox).Status, Is.EqualTo(CommandStatus.Running));
            Assert.That(inbox.OfType<ResultMessage>(), Is.Empty);

            Methods.Gate.SetResult(true);
            _bridge.Update(2);

            Assert.That(inbox.OfType<ResultMessage>().Select(r => r.RequestId), Is.EqualTo(new[] { "r1", "r2" }),
                "Whoever asked gets each result once.");
            Assert.That(_bridge.Results.Select(r => r.RequestId), Is.EqualTo(new[] { "r1", "r2" }), "And so do the senders.");
            var fate = _bridge.Query("r2", inbox);
            Assert.That(fate.Status, Is.EqualTo(CommandStatus.Succeeded));
            Assert.That((string)fate.Result.Data["text"], Is.EqualTo("a"));
        }

        [Test]
        public void Command_that_was_never_started_can_be_sent_again()
        {
            _bridge.Enqueue("r1", nameof(Methods.Note), Text("a"), 30);
            Assert.That(_bridge.Take().Error.Code, Is.EqualTo(ErrorCodes.Timeout));
            _bridge.Enqueue("r2", nameof(Methods.Note), Text("b"));
            _bridge.Dispatcher.Cancel("r2");
            Assert.That(_bridge.Take().Error.Code, Is.EqualTo(ErrorCodes.Cancelled));
            Assert.That(_bridge.Query("r1").Status, Is.EqualTo(CommandStatus.NotReceived));

            _bridge.Enqueue("r1", nameof(Methods.Note), Text("a"));
            _bridge.Enqueue("r2", nameof(Methods.Note), Text("b"));
            _bridge.Update(2);

            Assert.That(Methods.Calls, Is.EqualTo(new[] { "a", "b" }));
            Assert.That(_bridge.Results.Select(r => r.Ok), Is.All.True);
        }

        [Test]
        public void Tool_that_ran_at_the_reload_is_interrupted_and_not_run_again()
        {
            var calls = 0;
            Methods.Action = _ => calls++;
            _bridge.Enqueue("r1", nameof(Methods.ActAndWait));
            _bridge.Update();

            _bridge.Reload();

            Assert.That(_bridge.Take().Error.Code, Is.EqualTo(ErrorCodes.OutcomeUnknown), "The sender is told at the reload.");
            var fate = _bridge.Query("r1");
            Assert.That(fate.Status, Is.EqualTo(CommandStatus.Interrupted));
            Assert.That(fate.Result.Error.Code, Is.EqualTo(ErrorCodes.OutcomeUnknown));
            Assert.That(fate.Result.Error.Message, Does.Contain("interrupted by a script reload"));
            _bridge.Enqueue("r1", nameof(Methods.ActAndWait));
            _bridge.Update(2);
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(_bridge.Take().Error.Message, Does.Contain("interrupted by a script reload"));
        }

        [Test]
        public void Tool_that_ran_when_the_editor_died_is_interrupted()
        {
            Methods.Action = _ => { };
            _bridge.Enqueue("r1", nameof(Methods.ActAndWait));
            _bridge.Update();

            _bridge.Crash();

            Assert.That(_bridge.Results, Is.Empty, "Nobody was there to tell the sender.");
            var fate = _bridge.Query("r1");
            Assert.That(fate.Status, Is.EqualTo(CommandStatus.Interrupted));
            Assert.That(fate.Result.Error.Code, Is.EqualTo(ErrorCodes.OutcomeUnknown));
            Assert.That(fate.Result.Error.Message, Does.Contain("closed or crashed"));
            Assert.That(_bridge.Entry("r1").EditorSessionId, Is.EqualTo("session-1"));
        }

        [Test]
        public void Failed_tool_is_rolled_back()
        {
            GameObject tree = null;
            Methods.Action = _ =>
            {
                tree = Create("tree");
                throw new InvalidOperationException("boom");
            };
            LogAssert.Expect(LogType.Error, new Regex("Tool 'Act' failed, request r1"));
            _bridge.Enqueue("r1", nameof(Methods.Act));

            _bridge.Update();

            Assert.That(tree == null, Is.True, "What the tool has created is gone.");
            var answer = _bridge.Results.Single();
            Assert.That(answer.Error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
            Assert.That(answer.Error.Message, Does.Not.Contain("are kept"));
            Assert.That(_bridge.Entry("r1").RolledBack, Is.True);
        }

        [Test]
        public void Successful_tool_is_one_undo_step_with_its_group_in_the_journal()
        {
            GameObject first = null;
            GameObject second = null;
            var before = Create("before");
            Methods.Action = _ =>
            {
                first = Create("first");
                second = Create("second");
            };
            _bridge.Enqueue("r1", nameof(Methods.Act));
            _bridge.Update();
            var group = _bridge.Entry("r1").UndoGroup;
            Assert.That(group, Is.Not.Null);
            Assert.That(_bridge.Entry("r1").RolledBack, Is.False);

            Undo.RevertAllDownToGroup(group.Value);

            Assert.That(first == null && second == null, Is.True);
            Assert.That(before != null, Is.True);
        }

        [Test]
        public void Changes_of_a_failed_tool_are_kept_when_somebody_else_has_worked_meanwhile()
        {
            GameObject byTool = null;
            Methods.Action = _ => byTool = Create("by the tool");
            _bridge.Enqueue("r1", nameof(Methods.ActAndWait));
            _bridge.Update();
            // The user clicks in the scene and makes an object while the tool waits.
            Undo.IncrementCurrentGroup();
            var byUser = Create("by the user");

            Methods.Gate.SetException(new ToolException(ToolErrorCodes.ObjectNotFound, "No such tree.", "Plant one."));
            _bridge.Update();

            Assert.That(byTool != null && byUser != null, Is.True, "A rollback would have removed the object of the user.");
            var error = _bridge.Results.Single().Error;
            Assert.That(error.Code, Is.EqualTo(ErrorCodes.ObjectNotFound));
            Assert.That(error.Message, Does.StartWith("No such tree.").And.Contain("are kept"));
            Assert.That(error.Hint, Does.StartWith("Plant one.").And.Contain("undo_operation for request r1"));
            Assert.That(_bridge.Entry("r1").RolledBack, Is.False);
            Assert.That(_bridge.Query("r1").Result.Error.Message, Does.Contain("are kept"), "The journal tells the same.");
        }

        [Test]
        public void Asynchronous_tool_that_nobody_disturbed_is_rolled_back()
        {
            GameObject byTool = null;
            Methods.Action = _ => byTool = Create("by the tool");
            _bridge.Enqueue("r1", nameof(Methods.ActAndWait));
            _bridge.Update();

            Methods.Gate.SetException(new ToolException(ToolErrorCodes.ObjectNotFound, "No such tree."));
            _bridge.Update();

            Assert.That(byTool == null, Is.True);
            Assert.That(_bridge.Results.Single().Error.Message, Is.EqualTo("No such tree."));
            Assert.That(_bridge.Entry("r1").RolledBack, Is.True);
        }

        [Test]
        public void Files_of_a_failed_tool_are_restored()
        {
            var changed = Path.Combine(_bridge.Store.ProjectRoot, "Assets", "a.txt");
            var created = Path.Combine(_bridge.Store.ProjectRoot, "Assets", "b.txt");
            File.WriteAllText(changed, "old");
            Methods.Action = context =>
            {
                context.Files.Backup("Assets/a.txt");
                File.WriteAllText(changed, "new");
                File.WriteAllText(created, "new");
                context.Files.RegisterCreated("Assets/b.txt");
                throw new ToolException(ToolErrorCodes.InvalidArguments, "Bad text.");
            };
            _bridge.Enqueue("r1", nameof(Methods.Act));

            _bridge.Update();

            Assert.That(File.ReadAllText(changed), Is.EqualTo("old"));
            Assert.That(File.Exists(created), Is.False);
            Assert.That(_bridge.Results.Single().Error.Message, Is.EqualTo("Bad text."));
            Assert.That(Directory.Exists(Path.Combine(_bridge.Store.BackupsDirectory, "r1")), Is.False);
        }

        [Test]
        public void Files_of_a_successful_tool_keep_their_copies_for_a_later_undo()
        {
            var changed = Path.Combine(_bridge.Store.ProjectRoot, "Assets", "a.txt");
            File.WriteAllText(changed, "old");
            Methods.Action = context =>
            {
                context.Files.Backup("Assets/a.txt");
                File.WriteAllText(changed, "new");
            };
            _bridge.Enqueue("r1", nameof(Methods.Act));
            _bridge.Update();
            Assert.That(File.ReadAllText(changed), Is.EqualTo("new"));

            _bridge.Reload();
            Assert.That(_bridge.Store.Files.Restore("r1"), Is.EqualTo(new[] { "Assets/a.txt" }));

            Assert.That(File.ReadAllText(changed), Is.EqualTo("old"));
        }

        [Test]
        public void Tool_that_changes_nothing_opens_no_undo_group()
        {
            var before = Undo.GetCurrentGroup();

            _bridge.Enqueue("r1", nameof(Methods.Look));
            _bridge.Update();
            Assert.That(Undo.GetCurrentGroup(), Is.EqualTo(before), "The Undo step of the user is not ended by a read.");
            _bridge.Enqueue("r2", nameof(Methods.Note), Text("a"));
            _bridge.Update();

            Assert.That(_bridge.Entry("r1").UndoGroup, Is.Null);
            Assert.That(_bridge.Entry("r2").UndoGroup, Is.GreaterThan(before));
            Assert.That(_bridge.Results.Select(r => r.Ok), Is.All.True);
        }

        [Test]
        public void Image_reaches_the_sender_but_not_the_journal()
        {
            _bridge.Enqueue("r1", nameof(Methods.Picture));
            _bridge.Update();

            _bridge.Enqueue("r1", nameof(Methods.Picture));

            var results = _bridge.Results;
            Assert.That(results[0].Images.Single().Base64, Is.EqualTo("AQID"));
            Assert.That(results[1].Images.Single().Base64, Is.Empty);
            Assert.That(results[1].Images.Single().MimeType, Is.EqualTo("image/png"));
            Assert.That((int)results[1].Data["width"], Is.EqualTo(1));
        }

        [Test]
        public void Tool_is_not_called_when_the_journal_cannot_be_written()
        {
            _bridge.Store.Journal.Dispose();
            LogAssert.Expect(LogType.Error, new Regex("Tool 'Note' was not started, request r1: the command journal"));
            _bridge.Enqueue("r1", nameof(Methods.Note), Text("a"));

            _bridge.Update();

            Assert.That(Methods.Calls, Is.Empty);
            var error = _bridge.Results.Single().Error;
            Assert.That(error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain("was not started").And.Contain("Nothing was changed"));
            Assert.That(_bridge.State.State, Is.EqualTo(EditorState.Ready));
        }

        private static JObject Text(string text)
        {
            return new JObject { ["text"] = text };
        }

        private GameObject Create(string name)
        {
            var gameObject = new GameObject(name);
            _created.Add(gameObject);
            Undo.RegisterCreatedObjectUndo(gameObject, "Create " + name);
            return gameObject;
        }

        private static class Methods
        {
            public static List<string> Calls;
            public static Action<ToolContext> Action;
            public static TaskCompletionSource<bool> Gate;

            public static object Note(string text)
            {
                Calls.Add(text);
                return new { Text = text };
            }

            public static ToolResult Act(ToolContext context)
            {
                Action(context);
                return ToolResult.Ok();
            }

            public static async Task<ToolResult> ActAndWait(ToolContext context)
            {
                Action(context);
                await Gate.Task;
                return ToolResult.Ok();
            }

            public static ToolResult Picture()
            {
                return ToolResult.Image(new byte[] { 1, 2, 3 }, new { Width = 1 });
            }

            public static object Look()
            {
                return new { Seen = true };
            }
        }
    }
}
