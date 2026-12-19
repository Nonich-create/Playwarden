using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.BuiltinTools;
using UnityAiBridge.Editor.Dispatching;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Tests.Journal;
using UnityAiBridge.Editor.Tests.Registry;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityAiBridge.Editor.Tests.Dispatching
{
    /// <summary>The Emergency Stop at the level of the dispatcher: what is cancelled, what is refused, what stays as it was.</summary>
    public class EmergencyStopTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.emergencystop";

        private DispatcherHarness _bridge;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Undo.ClearAll();
            GateCompletion.Reset();
            Methods.Reset();
            var tools = BatchTests.AllTools().Where(t => t.Item1.DeclaringType == typeof(BatchTools))
                .Concat(new[] { nameof(Methods.Hold), nameof(Methods.Mark), nameof(Methods.PressStop), nameof(Methods.Begin) }
                    .Select(name => ToolTestHelper.Candidate(typeof(Methods), name)))
                .Append(ToolTestHelper.Candidate(
                    typeof(Methods), nameof(Methods.Look), new BridgeToolAttribute(nameof(Methods.Look), "Test tool") { Access = AccessLevel.ReadOnly }));
            _bridge = new DispatcherHarness(PrefsKey, tools);
            Methods.OnPress = () => _bridge.Policy.Stop("test");
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            GateCompletion.Reset();
            Methods.Reset();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Undo.ClearAll();
        }

        [Test]
        public void Stopped_agents_get_no_call_through_the_checks_of_the_invoker()
        {
            _bridge.Policy.Stop("test");

            var error = Assert.Throws<ToolException>(() => _bridge.Invoker.Prepare("Look", null));

            Assert.That(error.Code, Is.EqualTo(ErrorCodes.AgentStopped));
            Assert.That(_bridge.Invoker.IsStopped, Is.True);
        }

        [Test]
        public void Call_that_was_checked_before_the_button_was_pressed_is_refused_at_the_queue()
        {
            var prepared = _bridge.Invoker.Prepare("Look", null);
            _bridge.Policy.Stop("test");

            _bridge.Dispatcher.Enqueue("r1", prepared, 60000, _bridge.Answers.Add);

            Assert.That(_bridge.Take().Error.Code, Is.EqualTo(ErrorCodes.AgentStopped));
            _bridge.Update(2);
            Assert.That(Methods.Calls, Is.Empty);
            Assert.That(_bridge.Dispatcher.Snapshot().Count, Is.Zero);
        }

        [Test]
        public void Call_in_the_queue_is_refused_by_the_main_thread_right_before_its_tool_and_leaves_no_trace()
        {
            Enqueue("r1", "Look");
            _bridge.Policy.Stop("test");

            _bridge.Update(2);

            var answer = _bridge.Take();
            Assert.That(answer.RequestId, Is.EqualTo("r1"));
            Assert.That(answer.Error.Code, Is.EqualTo(ErrorCodes.AgentStopped));
            Assert.That(Methods.Calls, Is.Empty, "The tool was not called.");
            Assert.That(_bridge.Store.Journal.Contains("r1"), Is.False, "A refused command is not a command of the history.");
            Assert.That(_bridge.State.State, Is.Not.EqualTo(EditorState.Executing));
        }

        [Test]
        public async Task Emergency_stop_stops_the_running_drops_the_queued_and_cancels_the_waiting()
        {
            GateCompletion.Open = false;
            Enqueue("r0", "Begin");
            _bridge.Update();
            Enqueue("r1", "Hold");
            _bridge.Update();
            Enqueue("r2", "Look");
            Enqueue("r3", "Look");

            var snapshot = _bridge.Dispatcher.Snapshot();
            Assert.That(snapshot.Running.RequestId, Is.EqualTo("r1"));
            Assert.That(snapshot.Queued.Select(c => c.RequestId), Is.EqualTo(new[] { "r2", "r3" }));
            Assert.That(snapshot.Waiting.Select(c => c.RequestId), Is.EqualTo(new[] { "r0" }));
            Assert.That(snapshot.Waiting[0].Status, Is.EqualTo(CommandStatus.Waiting));

            _bridge.Policy.Stop("test");
            var count = _bridge.Dispatcher.CancelAll("by the user", true);

            Assert.That(count, Is.EqualTo(4));
            var dropped = _bridge.Results;
            Assert.That(dropped.Select(r => (r.RequestId, r.Error.Code)), Is.EquivalentTo(new[] { ("r2", ErrorCodes.AgentStopped), ("r3", ErrorCodes.AgentStopped) }),
                "The queue is answered at once, without the main thread.");
            await Pump(() => _bridge.Results.Count >= 4);

            var codes = _bridge.Results.ToDictionary(r => r.RequestId, r => r.Error.Code);
            Assert.That(codes["r1"], Is.EqualTo(ErrorCodes.Cancelled));
            Assert.That(codes["r0"], Is.EqualTo(ErrorCodes.Cancelled));
            Assert.That(GateCompletion.Cancelled, Is.EqualTo(new[] { "gate" }));
            Assert.That(Methods.Calls, Is.EqualTo(new[] { "hold" }), "Nothing of the queue ran.");
            Assert.That(_bridge.Dispatcher.Snapshot().Count, Is.Zero);
            Assert.That(Assert.Throws<ToolException>(() => Enqueue("r4", "Look")).Code, Is.EqualTo(ErrorCodes.AgentStopped));
        }

        [Test]
        public async Task Cancel_current_asks_the_running_command_only()
        {
            Assert.That(_bridge.Dispatcher.CancelCurrent("by the user"), Is.False, "Nothing runs.");
            Enqueue("r1", "Hold");
            _bridge.Update();
            Enqueue("r2", "Look");

            Assert.That(_bridge.Dispatcher.CancelCurrent("by the user"), Is.True);
            await Pump(() => _bridge.Results.Count >= 2);

            var codes = _bridge.Results.ToDictionary(r => r.RequestId, r => r.Error?.Code);
            Assert.That(codes["r1"], Is.EqualTo(ErrorCodes.Cancelled));
            Assert.That(codes["r2"], Is.Null, "The queue goes on.");
            Assert.That(Methods.Calls, Is.EqualTo(new[] { "hold", "look" }));
        }

        [Test]
        public async Task Cancel_all_drops_the_queue_as_cancelled_and_agents_may_go_on()
        {
            Enqueue("r1", "Hold");
            _bridge.Update();
            Enqueue("r2", "Look");

            Assert.That(_bridge.Dispatcher.CancelAll("by the user", false), Is.EqualTo(2));

            var dropped = _bridge.Results.Single();
            Assert.That(dropped.RequestId, Is.EqualTo("r2"));
            Assert.That(dropped.Error.Code, Is.EqualTo(ErrorCodes.Cancelled));
            Assert.That(dropped.Error.Message, Does.Contain("by the user").And.Contain("Nothing was changed"));
            await Pump(() => _bridge.Results.Count >= 2);

            Enqueue("r3", "Look");
            _bridge.Update();
            Assert.That(_bridge.Results.Last().Ok, Is.True, "Cancel All is not a stop.");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Batch_stops_between_two_steps_with_the_error_of_the_stop_and_is_rolled_back(bool stopOnError)
        {
            var id = Run(BatchTests.Args(stopOnError, ("Mark", new { }), ("PressStop", new { }), ("Mark", new { })));

            var result = _bridge.Results.Single(r => r.RequestId == id);

            Assert.That(result.Ok, Is.False);
            Assert.That(result.Error.Code, Is.EqualTo(ErrorCodes.AgentStopped), result.Error.Message);
            Assert.That(Methods.Marks, Is.EqualTo(1), "The step after the button was not run.");
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.Zero, "What the batch had done is reverted, as after a cancel.");
            Assert.That(_bridge.Entry(id).RolledBack, Is.True);
            Assert.That(_bridge.Policy.IsStopped, Is.True);
        }

        [Test]
        public void Batch_whose_last_step_is_the_stop_does_not_report_success()
        {
            var id = Run(BatchTests.Args(true, ("Mark", new { }), ("PressStop", new { })));

            var result = _bridge.Results.Single(r => r.RequestId == id);

            Assert.That(result.Error.Code, Is.EqualTo(ErrorCodes.AgentStopped), "The agent must not read a success when the user has stopped it.");
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.Zero);
        }

        [Test]
        public void Step_that_is_not_started_yet_is_refused_by_the_check_of_its_own_level()
        {
            // The level a running tool turns out to need is checked at the moment of the demand.
            _bridge.Policy.Stop("test");

            var error = Assert.Throws<ToolException>(() => _bridge.Invoker.Demand("Mark", AccessLevel.ReadOnly));

            Assert.That(error.Code, Is.EqualTo(ErrorCodes.AgentStopped));
        }

        [Test]
        public void Start_lifts_the_stop_and_commands_run_again()
        {
            _bridge.Policy.Stop("test");
            Assert.Throws<ToolException>(() => Enqueue("r1", "Look"));

            _bridge.Policy.Resume();
            Enqueue("r2", "Look");
            _bridge.Update();

            Assert.That(_bridge.Take().Ok, Is.True);
        }

        // The continuation of a tool that was cancelled comes back to the main thread between the steps of an async test.
        private async Task Pump(Func<bool> done)
        {
            for (var i = 0; i < 500 && !done(); i++)
            {
                await Task.Delay(10);
                _bridge.Update();
            }

            Assert.That(done(), Is.True, "The commands did not end.");
        }

        private void Enqueue(string id, string tool)
        {
            _bridge.Enqueue(id, tool);
        }

        private string Run(JObject args)
        {
            var id = "b" + ++_number;
            _bridge.Enqueue(id, "execute_batch", args);
            _bridge.Update();
            return id;
        }

        private static class Methods
        {
            public static List<string> Calls { get; private set; }

            public static int Marks { get; private set; }

            public static Action OnPress { get; set; }

            public static void Reset()
            {
                Calls = new List<string>();
                Marks = 0;
                OnPress = null;
            }

            public static ToolResult Look()
            {
                Calls.Add("look");
                return ToolResult.Ok();
            }

            public static async Task<ToolResult> Hold(CancellationToken token)
            {
                Calls.Add("hold");
                await Task.Delay(Timeout.Infinite, token);
                return ToolResult.Ok();
            }

            public static ToolResult Mark()
            {
                Marks++;
                Undo.RegisterCreatedObjectUndo(new GameObject("Marker"), "Create");
                return ToolResult.Ok();
            }

            public static ToolResult PressStop()
            {
                OnPress();
                return ToolResult.Ok();
            }

            public static ToolResult Begin() => ToolResult.CompleteWhen<GateCompletion>(new { label = "gate" }, TimeSpan.FromSeconds(60));
        }
    }
}
