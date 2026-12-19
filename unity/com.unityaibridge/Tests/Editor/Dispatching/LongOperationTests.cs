using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Tests.Journal;
using UnityAiBridge.Editor.Tests.Registry;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests.Dispatching
{
    /// <summary>Operations that go on after their tool has returned: ToolResult.CompleteWhen.</summary>
    public class LongOperationTests
    {
        private DispatcherHarness _bridge;

        [SetUp]
        public void SetUp()
        {
            var readOnly = new BridgeToolAttribute(nameof(Methods.Watch), "Test tool") { Access = AccessLevel.ReadOnly };
            _bridge = new DispatcherHarness("UnityAiBridge.tests.operations", new[]
            {
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Begin)),
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.BeginWithNumber)),
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.BeginEmpty)),
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.BeginNested)),
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.BeginBroken)),
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Note)),
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Watch), readOnly)
            });
            Methods.Calls = new List<string>();
            GateCompletion.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            GateCompletion.Reset();
            Undo.ClearAll();
        }

        [Test]
        public void Operation_goes_on_after_its_tool_and_leaves_the_queue_free()
        {
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("compile"));
            _bridge.Enqueue("r2", nameof(Methods.Note), Label("a"));

            _bridge.Update(2);

            Assert.That(Methods.Calls, Is.EqualTo(new[] { "compile", "a" }), "The next command does not wait for the operation.");
            Assert.That(_bridge.Results.Select(r => r.RequestId), Is.EqualTo(new[] { "r2" }));
            Assert.That(_bridge.Query("r1").Status, Is.EqualTo(CommandStatus.Waiting));
            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Waiting));
            Assert.That(_bridge.State.State, Is.EqualTo(EditorState.Ready));
            Assert.That(SessionState.GetString(_bridge.Store.Key, ""), Does.Contain("\"r1\"").And.Contain("GateCompletion"));

            GateCompletion.Open = true;
            _bridge.Update();

            var result = _bridge.Results.Last();
            Assert.That(result.RequestId, Is.EqualTo("r1"));
            Assert.That(result.Ok, Is.True);
            Assert.That((string)result.Data["label"], Is.EqualTo("compile"));
            Assert.That((string)result.Data["request"], Is.EqualTo("r1"));
            Assert.That(result.Persistent, Is.True);
            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Succeeded));
            Assert.That(SessionState.GetString(_bridge.Store.Key, ""), Is.Empty);
        }

        [Test]
        public void Operation_is_finished_after_a_reload()
        {
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("compile"));
            _bridge.Update(3);
            Assert.That(GateCompletion.Attempts, Is.EqualTo(2));

            _bridge.Reload();

            Assert.That(_bridge.Results, Is.Empty, "At the reload the sender is told nothing: the operation goes on.");
            var inbox = new List<BridgeMessage>();
            Assert.That(_bridge.Query("r1", inbox).Status, Is.EqualTo(CommandStatus.Waiting));
            _bridge.Update();
            Assert.That(inbox.Count, Is.EqualTo(1));

            GateCompletion.Open = true;
            _bridge.Update();

            var result = inbox.OfType<ResultMessage>().Single();
            Assert.That(result.Ok, Is.True);
            Assert.That((string)result.Data["label"], Is.EqualTo("compile"));
            Assert.That((int)result.Data["attempts"], Is.EqualTo(4), "The notes of the completion survive the reload.");
            Assert.That(GateCompletion.Instances, Is.EqualTo(2), "The completion is created again in the new domain.");
            var fate = _bridge.Query("r1");
            Assert.That(fate.Status, Is.EqualTo(CommandStatus.Succeeded));
            Assert.That((int)fate.Result.Data["attempts"], Is.EqualTo(4));
            Assert.That(SessionState.GetString(_bridge.Store.Key, ""), Is.Empty);

            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("again"));
            _bridge.Update(2);
            Assert.That(Methods.Calls, Is.EqualTo(new[] { "compile" }), "The id is used.");
            Assert.That((string)_bridge.Results.Single().Data["label"], Is.EqualTo("compile"));
        }

        [Test]
        public void Operation_survives_two_reloads()
        {
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("compile"));
            _bridge.Update(2);

            _bridge.Reload();
            _bridge.Update();
            _bridge.Reload();
            GateCompletion.Open = true;
            _bridge.Update();

            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Succeeded));
            Assert.That((int)_bridge.Query("r1").Result.Data["attempts"], Is.EqualTo(3));
        }

        [Test]
        public void Operation_that_waited_when_the_editor_was_closed_is_interrupted()
        {
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("compile"));
            _bridge.Update();

            _bridge.Restart();

            Assert.That(_bridge.Results.Single().Error.Code, Is.EqualTo(ErrorCodes.OutcomeUnknown), "The sender is told when the editor closes.");
            Assert.That(_bridge.Results.Single().Error.Message, Does.Contain("the editor is closing"));
            var fate = _bridge.Query("r1");
            Assert.That(fate.Status, Is.EqualTo(CommandStatus.Interrupted));
            Assert.That(fate.Result.Error.Code, Is.EqualTo(ErrorCodes.OutcomeUnknown));
            Assert.That(fate.Result.Error.Message, Does.Contain("closed or crashed"));

            GateCompletion.Open = true;
            _bridge.Update(2);
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("again"));
            _bridge.Update(2);

            Assert.That(GateCompletion.Attempts, Is.Zero, "Nobody asks the completion any more.");
            Assert.That(Methods.Calls, Is.EqualTo(new[] { "compile" }), "And the tool is not called again.");
            Assert.That(_bridge.Results.Last().Error.Message, Does.Contain("closed or crashed"));
        }

        [Test]
        public void Operation_that_waited_when_the_editor_died_is_interrupted()
        {
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("compile"));
            _bridge.Update();

            _bridge.Crash();

            Assert.That(_bridge.Query("r1").Status, Is.EqualTo(CommandStatus.Interrupted));
            Assert.That(_bridge.Entry("r1").EditorSessionId, Is.EqualTo("session-1"));
        }

        [Test]
        public void Cancelling_a_waiting_operation_cancels_its_completion()
        {
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("build"));
            _bridge.Update();

            _bridge.Dispatcher.Cancel("r1");
            Assert.That(GateCompletion.Cancelled, Is.Empty, "The completion uses Unity API and waits for the main thread.");
            _bridge.Update();

            Assert.That(GateCompletion.Cancelled, Is.EqualTo(new[] { "build" }));
            Assert.That(_bridge.Results.Single().Error.Code, Is.EqualTo(ErrorCodes.Cancelled));
            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Cancelled));
            Assert.That(SessionState.GetString(_bridge.Store.Key, ""), Is.Empty);
            _bridge.Update(2);
            Assert.That(GateCompletion.Attempts, Is.Zero);
        }

        [Test]
        public void Operation_can_be_cancelled_after_a_reload()
        {
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("build"));
            _bridge.Update();
            _bridge.Reload();

            _bridge.Dispatcher.Cancel("r1");
            _bridge.Update();

            Assert.That(GateCompletion.Cancelled, Is.EqualTo(new[] { "build" }));
            var fate = _bridge.Query("r1");
            Assert.That(fate.Status, Is.EqualTo(CommandStatus.Cancelled));
            Assert.That(fate.Result.Error.Code, Is.EqualTo(ErrorCodes.Cancelled));
        }

        [Test]
        public void Cancellation_that_came_right_before_a_reload_is_not_lost()
        {
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("build"));
            _bridge.Update();
            _bridge.Dispatcher.Cancel("r1");

            _bridge.Reload();
            GateCompletion.Open = true;
            _bridge.Update();

            Assert.That(GateCompletion.Cancelled, Is.EqualTo(new[] { "build" }));
            Assert.That(_bridge.Query("r1").Status, Is.EqualTo(CommandStatus.Cancelled));
        }

        [Test]
        public void Cancellation_that_comes_again_does_no_harm()
        {
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("build"));
            _bridge.Update();
            _bridge.Dispatcher.Cancel("r1");
            _bridge.Reload();

            _bridge.Dispatcher.Cancel("r1");
            _bridge.Update();
            _bridge.Dispatcher.Cancel("r1");
            _bridge.Update();

            Assert.That(GateCompletion.Cancelled, Is.EqualTo(new[] { "build" }));
            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Cancelled));
        }

        [Test]
        public void Operation_that_is_done_after_a_reload_can_still_be_cancelled_by_a_client_that_comes_back()
        {
            _bridge.TakeOverGraceMs = 60000;
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("build"));
            _bridge.Update();
            _bridge.Reload();
            GateCompletion.Open = true;

            _bridge.Update(2);
            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Waiting), "Nobody has asked about it yet.");
            _bridge.Dispatcher.Cancel("r1");
            _bridge.Update();

            Assert.That(GateCompletion.Cancelled, Is.EqualTo(new[] { "build" }));
            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Cancelled));
        }

        [Test]
        public void Operation_ends_after_a_reload_as_soon_as_somebody_asks_or_the_time_for_it_is_over()
        {
            _bridge.TakeOverGraceMs = 60000;
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("asked"));
            _bridge.Enqueue("r2", nameof(Methods.Begin), Label("forgotten"));
            _bridge.Update(2);
            _bridge.Reload();
            GateCompletion.Open = true;

            _bridge.Query("r1");
            _bridge.Update();
            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Succeeded));
            Assert.That(_bridge.Entry("r2").Status, Is.EqualTo(CommandStatus.Waiting));

            _bridge.TakeOverGraceMs = 50;
            _bridge.Reload();
            _bridge.Update();
            Assert.That(_bridge.Entry("r2").Status, Is.EqualTo(CommandStatus.Waiting));
            Thread.Sleep(100);
            _bridge.Update();
            Assert.That(_bridge.Entry("r2").Status, Is.EqualTo(CommandStatus.Succeeded));
        }

        [Test]
        public void Completion_that_fails_to_cancel_still_ends_the_operation()
        {
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("build"));
            _bridge.Update();
            GateCompletion.OnCancel = () => throw new InvalidOperationException("stuck");
            LogAssert.Expect(LogType.Error, new Regex("Tool 'Begin' failed while it was being cancelled, request r1"));

            _bridge.Dispatcher.Cancel("r1");
            _bridge.Update();

            var error = _bridge.Results.Single().Error;
            Assert.That(error.Code, Is.EqualTo(ErrorCodes.Cancelled));
            Assert.That(error.Message, Does.Contain("could not stop its operation").And.Contain("stuck"));
            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Cancelled));
        }

        [Test]
        public void Operation_that_takes_too_long_is_given_up()
        {
            _bridge.Enqueue("r1", nameof(Methods.Begin), new JObject { ["label"] = "slow", ["seconds"] = 60 });
            _bridge.Update(2);
            _bridge.Store.Now += TimeSpan.FromSeconds(59);
            _bridge.Update();
            Assert.That(_bridge.Results, Is.Empty);

            _bridge.Store.Now += TimeSpan.FromSeconds(2);
            _bridge.Update();

            var error = _bridge.Results.Single().Error;
            Assert.That(error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain("did not finish in 60 s").And.Contain("may still be going on"));
            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Failed));
            Assert.That(GateCompletion.Cancelled, Is.EqualTo(new[] { "slow" }), "Nobody else would stop what it has begun.");
            Assert.That(SessionState.GetString(_bridge.Store.Key, ""), Is.Empty);
        }

        [Test]
        public void Cancel_that_fails_after_the_time_limit_does_not_hide_the_limit_and_rolls_back_only_itself()
        {
            GateCompletion.OnAttempt = () =>
            {
                if (GameObject.Find("made by an attempt") == null)
                {
                    Undo.RegisterCreatedObjectUndo(new GameObject("made by an attempt"), "Create");
                }
            };
            GateCompletion.OnCancel = () =>
            {
                Undo.RegisterCreatedObjectUndo(new GameObject("made by the cancel"), "Create");
                throw new InvalidOperationException("stuck");
            };
            LogAssert.Expect(LogType.Error, new Regex("Tool 'Begin' failed while it was being stopped after its time limit, request r1"));
            _bridge.Enqueue("r1", nameof(Methods.Begin), new JObject { ["label"] = "slow", ["seconds"] = 60 });
            _bridge.Update();
            _bridge.Store.Now += TimeSpan.FromSeconds(61);

            _bridge.Update();

            var error = _bridge.Results.Single().Error;
            Assert.That(error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain("did not finish in 60 s").And.Contain("InvalidOperationException: stuck"));
            Assert.That(GameObject.Find("made by an attempt"), Is.Not.Null);
            Assert.That(GameObject.Find("made by the cancel"), Is.Null);
            Assert.That(SessionState.GetString(_bridge.Store.Key, ""), Is.Empty);
        }

        [Test]
        public void Deadline_is_kept_over_a_reload_and_a_ready_operation_still_succeeds_after_it()
        {
            _bridge.Enqueue("r1", nameof(Methods.Begin), new JObject { ["label"] = "one", ["seconds"] = 60 });
            _bridge.Enqueue("r2", nameof(Methods.Begin), new JObject { ["label"] = "two", ["seconds"] = 600 });
            _bridge.Update(2);

            _bridge.Reload();
            _bridge.Store.Now += TimeSpan.FromSeconds(61);
            _bridge.Update();

            Assert.That(_bridge.Query("r1").Status, Is.EqualTo(CommandStatus.Failed), "Its minute is over.");
            Assert.That(_bridge.Query("r2").Status, Is.EqualTo(CommandStatus.Waiting));

            // The reload itself may take longer than what was left: the completion is asked before the clock.
            _bridge.Store.Now += TimeSpan.FromSeconds(600);
            GateCompletion.Open = true;
            _bridge.Update();
            Assert.That(_bridge.Query("r2").Status, Is.EqualTo(CommandStatus.Succeeded));
        }

        [Test]
        public void Failing_completion_fails_the_operation_and_its_last_attempt_is_reverted()
        {
            GameObject made = null;
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("compile"));
            _bridge.Update();
            GateCompletion.OnAttempt = () =>
            {
                made = new GameObject("made by the completion");
                Undo.RegisterCreatedObjectUndo(made, "Create");
                throw new InvalidOperationException("broken");
            };
            LogAssert.Expect(LogType.Error, new Regex("Tool 'Begin' failed, request r1"));

            _bridge.Update();

            try
            {
                Assert.That(made == null, Is.True);
                var error = _bridge.Results.Single().Error;
                Assert.That(error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
                Assert.That(error.Message, Does.Contain("broken"));
                Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Failed));
                Assert.That(SessionState.GetString(_bridge.Store.Key, ""), Is.Empty);
            }
            finally
            {
                if (made != null)
                {
                    Object.DestroyImmediate(made);
                }
            }
        }

        [Test]
        public void Operation_whose_completion_is_gone_after_a_reload_fails()
        {
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("compile"));
            _bridge.Update();
            // The script with the completion was deleted, and that is why the domain is reloaded.
            var saved = SessionState.GetString(_bridge.Store.Key, "");
            SessionState.SetString(_bridge.Store.Key, saved.Replace(nameof(GateCompletion), "DeletedCompletion"));

            _bridge.Reload();
            _bridge.Update();

            var fate = _bridge.Query("r1");
            Assert.That(fate.Status, Is.EqualTo(CommandStatus.Failed));
            Assert.That(fate.Result.Error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
            Assert.That(fate.Result.Error.Message, Does.Contain("DeletedCompletion").And.Contain("is gone after the script reload"));
        }

        [Test]
        public void Completion_that_is_done_without_a_result_succeeds()
        {
            _bridge.Enqueue("r1", nameof(Methods.BeginEmpty));

            _bridge.Update(2);

            var result = _bridge.Results.Single();
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            Assert.That(result.Data, Is.Null);
            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Succeeded));
            Assert.That(SessionState.GetString(_bridge.Store.Key, ""), Is.Empty);
        }

        [Test]
        public void Completion_that_returns_another_completion_fails_and_its_attempt_is_reverted()
        {
            _bridge.Enqueue("r1", nameof(Methods.BeginNested));
            LogAssert.Expect(LogType.Error, new Regex("Tool 'BeginNested' failed, request r1"));

            _bridge.Update(3);

            var error = _bridge.Results.Single().Error;
            Assert.That(error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain("NestedCompletion.TryComplete returned CompleteWhen"));
            Assert.That(GameObject.Find(NestedCompletion.Trace), Is.Null);
            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Failed));
            Assert.That(GateCompletion.Attempts, Is.Zero, "The other completion is not asked.");
            Assert.That(SessionState.GetString(_bridge.Store.Key, ""), Is.Empty);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Completion_that_cannot_be_created_fails_the_operation_with_the_reason(bool cancel)
        {
            _bridge.Enqueue("r1", nameof(Methods.BeginBroken));
            _bridge.Enqueue("r2", nameof(Methods.Note), Label("next"));
            _bridge.Update();
            if (cancel)
            {
                _bridge.Dispatcher.Cancel("r1");
            }

            _bridge.Update(2);

            var error = _bridge.Results.Single(r => r.RequestId == "r1").Error;
            Assert.That(error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain("BrokenCompletion").And.Contain("was not created. InvalidOperationException: no constructor today"));
            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Failed));
            Assert.That(SessionState.GetString(_bridge.Store.Key, ""), Is.Empty);
            Assert.That(Methods.Calls, Is.EqualTo(new[] { "next" }), "The bridge goes on.");
        }

        [TestCase("not json")]
        [TestCase("{\"requestId\":\"r1\"}")]
        [TestCase("[{\"requestId\":\"r1\"}]")]
        [TestCase("[null]")]
        public void Unreadable_list_of_operations_interrupts_them_and_the_bridge_goes_on(string saved)
        {
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("compile"));
            _bridge.Update();
            SessionState.SetString(_bridge.Store.Key, saved);
            LogAssert.Expect(LogType.Error, new Regex("The list of waiting operations .* cannot be read and is dropped"));

            _bridge.Reload();
            GateCompletion.Open = true;
            _bridge.Enqueue("r2", nameof(Methods.Begin), Label("next"));
            _bridge.Update(2);

            Assert.That(_bridge.Query("r1").Status, Is.EqualTo(CommandStatus.Interrupted));
            Assert.That(_bridge.Query("r1").Result.Error.Code, Is.EqualTo(ErrorCodes.OutcomeUnknown));
            Assert.That(_bridge.Query("r2").Status, Is.EqualTo(CommandStatus.Succeeded));
            Assert.That(SessionState.GetString(_bridge.Store.Key, ""), Is.Empty);
        }

        [Test]
        public void Reload_keeps_only_the_operations_that_the_journal_knows_as_unfinished()
        {
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("compile"));
            _bridge.Update();
            var saved = SessionState.GetString(_bridge.Store.Key, "");
            GateCompletion.Open = true;
            _bridge.Update();
            // As if the list was not updated when the operation ended.
            SessionState.SetString(_bridge.Store.Key, saved);

            _bridge.Reload();
            _bridge.Update(2);

            Assert.That(GateCompletion.Attempts, Is.EqualTo(1), "A finished operation is not asked again.");
            Assert.That(SessionState.GetString(_bridge.Store.Key, ""), Is.Empty);
            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Succeeded));
        }

        [Test]
        public void Time_limit_of_the_call_does_not_end_the_operation()
        {
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("compile"), 50);
            _bridge.Update();

            var answer = _bridge.Take();
            Assert.That(answer.Error.Code, Is.EqualTo(ErrorCodes.OutcomeUnknown));
            Assert.That(answer.Error.Hint, Does.Contain("get_operation").And.Contain("r1"));
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("again"));
            Assert.That(_bridge.Take().Error.Code, Is.EqualTo(ErrorCodes.OutcomeUnknown), "A repeated call is told the same at once.");

            GateCompletion.Open = true;
            _bridge.Update();

            Assert.That(_bridge.Results, Is.Empty, "There is no second answer.");
            Assert.That(_bridge.Query("r1").Status, Is.EqualTo(CommandStatus.Succeeded));
            Assert.That(Methods.Calls, Is.EqualTo(new[] { "compile" }));
        }

        [Test]
        public void Tool_that_gives_a_state_which_is_not_an_object_fails()
        {
            _bridge.Enqueue("r1", nameof(Methods.BeginWithNumber));

            _bridge.Update(2);

            var error = _bridge.Results.Single().Error;
            Assert.That(error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain("a state that is not an object"));
            Assert.That(_bridge.Entry("r1").Status, Is.EqualTo(CommandStatus.Failed));
            Assert.That(GateCompletion.Attempts, Is.Zero);
        }

        [Test]
        public void Attempts_of_a_tool_that_changes_nothing_open_no_undo_groups()
        {
            _bridge.Enqueue("r1", nameof(Methods.Watch));
            _bridge.Update();
            var before = Undo.GetCurrentGroup();

            _bridge.Update(3);
            Assert.That(Undo.GetCurrentGroup(), Is.EqualTo(before));
            GateCompletion.Open = true;
            _bridge.Update();

            Assert.That(Undo.GetCurrentGroup(), Is.EqualTo(before));
            Assert.That(_bridge.Results.Single().Ok, Is.True);
            Assert.That(_bridge.Results.Single().Persistent, Is.False);
        }

        [Test]
        public void Editor_is_kept_awake_while_an_operation_waits_also_after_a_reload()
        {
            _bridge.Enqueue("r1", nameof(Methods.Begin), Label("compile"));
            _bridge.Update();
            _bridge.Reload();

            var before = _bridge.Wakes;
            Thread.Sleep(350);
            Assert.That(_bridge.Wakes, Is.GreaterThan(before), "Without updates nobody would ask the completion.");

            GateCompletion.Open = true;
            _bridge.Update();
            Thread.Sleep(150);
            before = _bridge.Wakes;
            Thread.Sleep(250);
            Assert.That(_bridge.Wakes, Is.EqualTo(before));
        }

        public sealed class EmptyCompletion : IResumableCompletion
        {
            public bool TryComplete(ToolContext ctx, JObject state, out ToolResult result)
            {
                result = null;
                return true;
            }

            public void Cancel(JObject state)
            {
            }
        }

        public sealed class NestedCompletion : IResumableCompletion
        {
            public const string Trace = "made by the nested completion";

            public bool TryComplete(ToolContext ctx, JObject state, out ToolResult result)
            {
                Undo.RegisterCreatedObjectUndo(new GameObject(Trace), "Create");
                result = ToolResult.CompleteWhen<GateCompletion>(new { Label = "nested" }, TimeSpan.FromSeconds(60));
                return true;
            }

            public void Cancel(JObject state)
            {
            }
        }

        public sealed class BrokenCompletion : IResumableCompletion
        {
            public BrokenCompletion()
            {
                throw new InvalidOperationException("no constructor today");
            }

            public bool TryComplete(ToolContext ctx, JObject state, out ToolResult result)
            {
                result = null;
                return true;
            }

            public void Cancel(JObject state)
            {
            }
        }

        private static JObject Label(string label)
        {
            return new JObject { ["label"] = label };
        }

        private static class Methods
        {
            public static List<string> Calls;

            public static ToolResult Begin(string label, int seconds = 60)
            {
                Calls.Add(label);
                return ToolResult.CompleteWhen<GateCompletion>(new { Label = label }, TimeSpan.FromSeconds(seconds));
            }

            public static ToolResult BeginWithNumber()
            {
                return ToolResult.CompleteWhen<GateCompletion>(5, TimeSpan.FromSeconds(60));
            }

            public static ToolResult BeginEmpty()
            {
                return ToolResult.CompleteWhen<EmptyCompletion>(new { }, TimeSpan.FromSeconds(60));
            }

            public static ToolResult BeginNested()
            {
                return ToolResult.CompleteWhen<NestedCompletion>(new { }, TimeSpan.FromSeconds(60));
            }

            public static ToolResult BeginBroken()
            {
                return ToolResult.CompleteWhen<BrokenCompletion>(new { }, TimeSpan.FromSeconds(60));
            }

            public static ToolResult Watch()
            {
                return ToolResult.CompleteWhen<GateCompletion>(new { Label = "watch" }, TimeSpan.FromSeconds(60));
            }

            public static object Note(string label)
            {
                Calls.Add(label);
                return new { Label = label };
            }
        }
    }
}
