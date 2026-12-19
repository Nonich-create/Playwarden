using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityAiBridge.Editor.Dispatching;
using UnityAiBridge.Protocol;

namespace UnityAiBridge.Editor.Tests.Dispatching
{
    public class EditorStateTrackerTests
    {
        [TestCase(true, true, true, true, EditorState.Building)]
        [TestCase(false, true, true, true, EditorState.Compiling)]
        [TestCase(false, false, true, true, EditorState.Executing)]
        [TestCase(false, false, false, true, EditorState.PlayMode)]
        [TestCase(false, false, false, false, EditorState.Ready)]
        public void State_that_limits_the_agent_most_wins(
            bool building, bool compiling, bool executing, bool playing, EditorState expected)
        {
            Assert.That(EditorStateTracker.Choose(building, compiling, executing, playing), Is.EqualTo(expected));
        }

        [TestCase(true, true, true, true)]
        [TestCase(false, false, false, false)]
        public void Stopped_agents_are_told_so_whatever_else_the_editor_does(bool building, bool compiling, bool executing, bool playing)
        {
            Assert.That(EditorStateTracker.Choose(building, compiling, executing, playing, true), Is.EqualTo(EditorState.Stopped));
        }

        [Test]
        public void Stop_and_the_end_of_it_are_reported_as_states_and_a_reload_still_wins()
        {
            var tracker = new EditorStateTracker(null);
            var changes = new List<EditorState>();
            tracker.Changed += changes.Add;

            tracker.SetStopped(true);
            tracker.SetExecuting(true);
            tracker.SetStopped(false);
            tracker.SetStopped(true);
            tracker.Finish(EditorState.Reloading);
            tracker.SetStopped(false);

            Assert.That(changes, Is.EqualTo(new[] { EditorState.Stopped, EditorState.Executing, EditorState.Stopped, EditorState.Reloading }));
        }

        [Test]
        public void Changes_are_reported_once_and_the_last_state_stays()
        {
            var tracker = new EditorStateTracker(null);
            var changes = new List<EditorState>();
            tracker.Changed += changes.Add;

            tracker.Refresh();
            tracker.SetExecuting(true);
            tracker.Refresh();
            tracker.SetExecuting(false);
            tracker.Finish(EditorState.Reloading);
            tracker.Refresh();

            Assert.That(changes, Is.EqualTo(new[] { EditorState.Executing, EditorState.Ready, EditorState.Reloading }));
            Assert.That(tracker.State, Is.EqualTo(EditorState.Reloading));
        }

        [Test]
        public void Lag_counts_from_the_first_unanswered_wake_up()
        {
            var tracker = new EditorStateTracker(null);
            Thread.Sleep(60);
            Assert.That(tracker.MainThreadLagMs, Is.Zero, "An idle editor does not lag.");

            tracker.Wake();
            Thread.Sleep(60);
            tracker.Wake();
            Assert.That(tracker.MainThreadLagMs, Is.GreaterThanOrEqualTo(50));

            tracker.Refresh();
            Assert.That(tracker.MainThreadLagMs, Is.Zero);
        }

        [Test]
        public async Task This_unity_can_be_woken_from_a_background_thread()
        {
            var signalTick = EditorStateTracker.FindSignalTick();

            Assert.That(signalTick, Is.Not.Null);
            await Task.Run(signalTick);
        }
    }
}
