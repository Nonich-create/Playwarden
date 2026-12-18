using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Dispatching;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Security;
using UnityAiBridge.Editor.Tests.Journal;
using UnityAiBridge.Editor.Tests.Registry;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests.Dispatching
{
    public class MainThreadDispatcherTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.dispatcher";
        private const int Long = 60000;
        private const int WaitMs = 5000;

        private ToolInvoker _invoker;
        private MainThreadDispatcher _dispatcher;
        private EditorStateTracker _state;
        private TestStore _store;
        private BlockingCollection<BridgeMessage> _answers;
        private int _wakes;

        [SetUp]
        public void SetUp()
        {
            EditorPrefs.DeleteKey(PrefsKey);
            var tools = typeof(Methods).GetMethods()
                .Where(m => m.DeclaringType == typeof(Methods))
                .Select(m => ToolTestHelper.Candidate(typeof(Methods), m.Name));
            _invoker = new ToolInvoker(ToolRegistry.Build(tools), new AccessPolicy(PrefsKey));
            _wakes = 0;
            _store = new TestStore();
            _answers = new BlockingCollection<BridgeMessage>();
            Create(() => Interlocked.Increment(ref _wakes));
            Methods.Calls = new List<string>();
            Methods.Gate = new TaskCompletionSource<bool>();
            Methods.Action = null;
        }

        [TearDown]
        public void TearDown()
        {
            _dispatcher.Stop(EditorState.ShuttingDown);
            _store.Dispose();
            EditorPrefs.DeleteKey(PrefsKey);
        }

        [Test]
        public void Commands_run_one_per_update_in_the_order_of_arrival()
        {
            Enqueue("r1", nameof(Methods.Note), "a");
            Enqueue("r2", nameof(Methods.Note), "b");
            Enqueue("r3", nameof(Methods.Note), "c");
            Assert.That(Methods.Calls, Is.Empty, "Nothing runs outside of an update.");

            _dispatcher.Update();
            Assert.That(Methods.Calls, Is.EqualTo(new[] { "a" }));
            _dispatcher.Update();
            _dispatcher.Update();
            _dispatcher.Update();

            Assert.That(Methods.Calls, Is.EqualTo(new[] { "a", "b", "c" }));
            Assert.That(Answers().Select(a => a.RequestId), Is.EqualTo(new[] { "r1", "r2", "r3" }));
            Assert.That(_state.State, Is.EqualTo(EditorState.Ready));
        }

        [Test]
        public void Exception_is_answered_and_the_queue_goes_on()
        {
            LogAssert.Expect(LogType.Error, new Regex("Tool 'Act' failed, request r1"));
            Methods.Action = _ => throw new InvalidOperationException("boom");
            Enqueue("r1", nameof(Methods.Act));
            Enqueue("r2", nameof(Methods.Note), "a");

            _dispatcher.Update();
            _dispatcher.Update();

            var answers = Answers();
            Assert.That(answers[0].Error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
            Assert.That(answers[0].Error.Message, Does.Contain("boom"));
            Assert.That(answers[1].Ok, Is.True);
        }

        [Test]
        public void Asynchronous_command_holds_the_queue_until_its_end()
        {
            Enqueue("r1", nameof(Methods.WaitForGate));
            Enqueue("r2", nameof(Methods.Note), "a");

            _dispatcher.Update();
            _dispatcher.Update();
            Assert.That(Methods.Calls, Is.Empty);
            Assert.That(Answers(), Is.Empty);
            Assert.That(_state.State, Is.EqualTo(EditorState.Executing));

            Methods.Gate.SetResult(true);
            _dispatcher.Update();
            _dispatcher.Update();

            Assert.That(Answers().Select(a => a.RequestId), Is.EqualTo(new[] { "r1", "r2" }));
            Assert.That(Methods.Calls, Is.EqualTo(new[] { "a" }));
        }

        [Test]
        public void Command_that_waits_too_long_is_dropped_without_the_main_thread()
        {
            Enqueue("r1", nameof(Methods.Note), "a", 50);

            // The main thread is here and runs no update.
            var answer = Take();
            _dispatcher.Update();

            Assert.That(answer.Error.Code, Is.EqualTo(ErrorCodes.Timeout));
            Assert.That(answer.Error.Message, Does.Contain("Nothing was changed"));
            Assert.That(Methods.Calls, Is.Empty);
        }

        [Test]
        public void Outcome_of_a_command_that_runs_too_long_is_unknown()
        {
            Enqueue("r1", nameof(Methods.WaitForGate), null, 50);
            Enqueue("r2", nameof(Methods.Note), "a");
            _dispatcher.Update();

            var answer = Take();
            Assert.That(answer.RequestId, Is.EqualTo("r1"));
            Assert.That(answer.Error.Code, Is.EqualTo(ErrorCodes.OutcomeUnknown));
            Assert.That(answer.Error.Hint, Does.Contain("get_operation").And.Contain("r1"));

            _dispatcher.Update();
            Assert.That(Methods.Calls, Is.Empty, "The command still runs and holds the queue.");

            Methods.Gate.SetResult(true);
            _dispatcher.Update();
            _dispatcher.Update();
            Assert.That(Answers().Select(a => a.RequestId), Is.EqualTo(new[] { "r2" }), "There is no second answer.");
        }

        [Test]
        public void Time_limit_works_while_a_command_blocks_the_main_thread()
        {
            ResultMessage answer = null;
            Methods.Action = _ => answer = Take();
            Enqueue("r1", nameof(Methods.Act), null, 100);

            _dispatcher.Update();

            Assert.That(answer.Error.Code, Is.EqualTo(ErrorCodes.OutcomeUnknown));
            Assert.That(Answers(), Is.Empty);
        }

        [Test]
        public void Waiting_command_is_cancelled_at_once()
        {
            Enqueue("r1", nameof(Methods.Note), "a");

            _dispatcher.Cancel("r1");
            _dispatcher.Cancel("unknown");
            _dispatcher.Update();

            Assert.That(Answers().Single().Error.Code, Is.EqualTo(ErrorCodes.Cancelled));
            Assert.That(Methods.Calls, Is.Empty);
        }

        [Test]
        public async Task Running_command_is_cancelled_through_its_token()
        {
            Enqueue("r1", nameof(Methods.WaitForToken));
            _dispatcher.Update();

            _dispatcher.Cancel("r1");
            for (var i = 0; i < 500 && _answers.Count == 0; i++)
            {
                await Task.Delay(10);
                _dispatcher.Update();
            }

            Assert.That(Answers().Single().Error.Code, Is.EqualTo(ErrorCodes.Cancelled));
            Assert.That(Methods.Calls, Is.EqualTo(new[] { "main thread: True" }));
        }

        [Test]
        public void Second_command_with_the_same_id_does_not_run()
        {
            Enqueue("r1", nameof(Methods.Note), "a");
            Enqueue("r1", nameof(Methods.Note), "b");

            _dispatcher.Update();
            _dispatcher.Update();

            Assert.That(Methods.Calls, Is.EqualTo(new[] { "a" }));
            Assert.That(Answers().Count(a => a.Ok), Is.EqualTo(2), "Both senders get the result.");
        }

        [Test]
        public void Stop_tells_which_commands_have_not_run()
        {
            CancellationToken token = default;
            Methods.Action = context => token = context.CancellationToken;
            Enqueue("r1", nameof(Methods.ActAndWait));
            Enqueue("r2", nameof(Methods.Note), "a");
            _dispatcher.Update();

            _dispatcher.Stop(EditorState.Reloading);
            Enqueue("r3", nameof(Methods.Note), "b");
            _dispatcher.Update();

            var codes = Answers().ToDictionary(a => a.RequestId, a => a.Error.Code);
            Assert.That(codes, Is.EquivalentTo(new Dictionary<string, string>
            {
                ["r1"] = ErrorCodes.OutcomeUnknown,
                ["r2"] = ErrorCodes.WrongEditorState,
                ["r3"] = ErrorCodes.WrongEditorState
            }));
            Assert.That(Methods.Calls, Is.Empty);
            Assert.That(token.IsCancellationRequested, Is.True);
        }

        [Test]
        public void Tool_that_stops_the_bridge_gets_one_answer()
        {
            Methods.Action = _ => _dispatcher.Stop(EditorState.ShuttingDown);
            Enqueue("r1", nameof(Methods.Act));

            _dispatcher.Update();

            Assert.That(Answers().Single().Error.Code, Is.EqualTo(ErrorCodes.OutcomeUnknown));
        }

        [Test]
        public void Update_inside_of_a_tool_starts_nothing()
        {
            Methods.Action = _ => _dispatcher.Update();
            Enqueue("r1", nameof(Methods.Act));
            Enqueue("r2", nameof(Methods.Note), "a");

            _dispatcher.Update();

            Assert.That(Methods.Calls, Is.Empty);
            Assert.That(Answers().Single().RequestId, Is.EqualTo("r1"));
        }

        [Test]
        public void Frequent_progress_is_thinned_out_and_never_follows_the_result()
        {
            ToolContext context = null;
            Methods.Action = c =>
            {
                context = c;
                for (var i = 0; i < 1000; i++)
                {
                    c.ReportProgress(i / 1000f, "planting");
                }
            };
            Enqueue("r1", nameof(Methods.Act));

            _dispatcher.Update();
            // Longer than the interval of progress messages, which would hold this one back as well.
            Thread.Sleep(250);
            context.ReportProgress(1);

            var messages = _answers.ToList();
            var progress = messages.OfType<ProgressMessage>().ToList();
            Assert.That(progress.Count, Is.InRange(1, 100));
            Assert.That(progress[0].RequestId, Is.EqualTo("r1"));
            Assert.That(progress[0].Message, Is.EqualTo("planting"));
            Assert.That(messages.Last(), Is.InstanceOf<ResultMessage>());
        }

        [Test]
        public void Editor_is_woken_while_there_is_work_and_only_then()
        {
            Enqueue("r1", nameof(Methods.WaitForGate));
            Assert.That(_wakes, Is.Positive);

            _dispatcher.Update();
            var before = _wakes;
            Thread.Sleep(350);
            Assert.That(_wakes, Is.GreaterThan(before), "An asynchronous command needs updates to go on.");

            Methods.Gate.SetResult(true);
            before = _wakes;
            _dispatcher.Update();
            Assert.That(_wakes, Is.GreaterThan(before), "The tool may have left work for the next update.");

            Thread.Sleep(50);
            before = _wakes;
            Thread.Sleep(250);
            Assert.That(_wakes, Is.EqualTo(before));
        }

        [Test]
        public void Queue_works_without_a_way_to_wake_the_editor()
        {
            Create(null);
            Enqueue("r1", nameof(Methods.Note), "a");

            _dispatcher.Update();

            Assert.That(Answers().Single().Ok, Is.True);
        }

        private void Create(Action signalTick)
        {
            _state = new EditorStateTracker(signalTick);
            _dispatcher = new MainThreadDispatcher(_invoker, _state, _store.Journal, _store.Completions, _store.Files, 0);
        }

        private void Enqueue(string requestId, string tool, string text = null, int timeoutMs = Long)
        {
            var args = text == null ? null : new JObject { ["text"] = text };
            _dispatcher.Enqueue(requestId, _invoker.Prepare(tool, args), timeoutMs, _answers.Add);
        }

        /// <summary>Waits for an answer from a background thread.</summary>
        private ResultMessage Take()
        {
            Assert.That(_answers.TryTake(out var message, WaitMs), Is.True, "No answer.");
            return (ResultMessage)message;
        }

        private List<ResultMessage> Answers()
        {
            return _answers.OfType<ResultMessage>().ToList();
        }

        private static class Methods
        {
            public static List<string> Calls;
            public static TaskCompletionSource<bool> Gate;
            public static Action<ToolContext> Action;

            public static ToolResult Note(string text)
            {
                Calls.Add(text);
                return ToolResult.Ok();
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

            public static async Task<ToolResult> WaitForGate()
            {
                await Gate.Task;
                return ToolResult.Ok();
            }

            public static async Task<ToolResult> WaitForToken(CancellationToken token)
            {
                var thread = Thread.CurrentThread;
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                finally
                {
                    Calls.Add($"main thread: {Thread.CurrentThread == thread}");
                }

                return ToolResult.Ok();
            }
        }
    }
}
