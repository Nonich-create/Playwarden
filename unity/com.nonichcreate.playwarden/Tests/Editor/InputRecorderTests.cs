using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playwarden.Editor.Objects;
using Playwarden.Editor.Registry;
using Playwarden.Sdk;
using Playwarden.Tests.Components;
using Playwarden.Tools;
using Playwarden.Tools.InputBackend;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Playwarden.Editor.Tests
{
    /// <summary>
    /// The recording of the real devices against a real game, entered by the test as in <see cref="InputToolsTests"/>. Batchmode has no real
    /// devices and never the focus, so the filters of the recorder are replaced, and the virtual devices of the bridge give the events.
    /// </summary>
    [Category("Slow")]
    public class InputRecorderTests
    {
        private bool _optionsEnabled;
        private EnterPlayModeOptions _options;
        private ObjectResolver _objects;
        private Func<InputDevice, bool> _isReal;
        private Func<InputDevice, bool> _isRecorded;
        private Func<bool> _isFocused;
        private long _maxBytes;
        private double _flushSeconds;
        private InputSettings.UpdateMode _updateMode;
        private int _requests;
        private string _root;
        private readonly List<InputDevice> _added = new List<InputDevice>();

        [SetUp]
        public void SetUp()
        {
            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _options = EditorSettings.enterPlayModeOptions;
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            _objects = new ObjectResolver("0123456789abcdef0123456789abcdef");
            _isReal = InputTakeover.IsReal;
            _isRecorded = InputRecorder.IsRecorded;
            _isFocused = InputRecorder.IsFocused;
            _maxBytes = InputRecorder.MaxBytes;
            _flushSeconds = InputRecorder.FlushSeconds;
            _updateMode = InputSystem.settings.updateMode;
            _requests = 0;
            _root = Path.Combine(Path.GetTempPath(), "pwd-recorder-" + Guid.NewGuid().ToString("N"));
            InputRecordings.RootOverride = _root;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var camera = new GameObject("Eye").AddComponent<Camera>();
            camera.tag = "MainCamera";
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            InputRecorder.Instance.Stop("test");
            InputTakeover.End("test");
            if (InputSystem.settings.updateMode != _updateMode)
            {
                InputSystem.settings.updateMode = _updateMode;
            }

            if (EditorApplication.isPlaying)
            {
                if (EditorApplication.isPaused)
                {
                    EditorApplication.isPaused = false;
                }

                yield return new ExitPlayMode();
            }

            foreach (var device in _added.Where(d => d.added))
            {
                InputSystem.RemoveDevice(device);
            }

            _added.Clear();
            InputRecordings.RootOverride = null;
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }

            InputTakeover.IsReal = _isReal;
            InputRecorder.IsRecorded = _isRecorded;
            InputRecorder.IsFocused = _isFocused;
            InputRecorder.MaxBytes = _maxBytes;
            InputRecorder.FlushSeconds = _flushSeconds;
            EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
            EditorSettings.enterPlayModeOptions = _options;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Assert.That(InputRecorder.Instance.Current, Is.Null);
            Assert.That(InputTakeover.Active, Is.False);
        }

        [UnityTest]
        public IEnumerator Keyboard_that_the_filters_take_is_recorded_event_by_event()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();

            var started = Start("lap");
            var during = InputRecordings.Require("lap");
            yield return Press(2);
            var stopped = RecordingTools.StopInputRecording();

            Assert.That((started.Name, started.MaxSeconds, started.Scene), Is.EqualTo(("lap", 300, InputRecordings.CurrentScene())));
            Assert.That((during.Kind, during.State, during.FirstEventAt), Is.EqualTo((RecordingMeta.Events, RecordingMeta.Recording, (double?)null)));
            Assert.That((stopped.Name, stopped.State, stopped.StopReason), Is.EqualTo(("lap", RecordingMeta.Done, RecordingMeta.StoppedByTool)));
            Assert.That(stopped.Devices, Is.EqualTo(new[] { "Keyboard" }), "The mouse gave no events.");
            var meta = InputRecordings.Require("lap");
            Assert.That((meta.State, meta.StopReason, meta.Seconds), Is.EqualTo((RecordingMeta.Done, RecordingMeta.StoppedByTool, stopped.Seconds)));
            Assert.That(meta.Seconds, Is.InRange(0.01, 10));
            Assert.That(meta.Devices, Is.EqualTo(new[] { "Keyboard" }));
            Assert.That(meta.Created, Is.EqualTo(during.Created));

            var keyboard = InputSystem.devices.OfType<Keyboard>().Single(VirtualDevices.IsOurs);
            using (var trace = InputEventTrace.LoadFrom(EventsOf("lap")))
            {
                Assert.That(trace.eventCount, Is.EqualTo(stopped.Events));
                Assert.That(trace.deviceInfos.Select(d => d.layout), Is.EqualTo(new[] { "Keyboard" }));
                var w = trace.Where(e => e.deviceId == keyboard.deviceId)
                    .Select(e => keyboard.wKey.ReadValueFromEvent(e, out var value) ? value : -1).ToList();
                Assert.That(w, Is.EqualTo(new[] { 1f, 0f, 1f, 0f }));
                Assert.That(meta.FirstEventAt, Is.InRange(0.0, 1.0), "The first key came at once.");
            }
        }

        [UnityTest]
        public IEnumerator Nothing_is_recorded_while_Unity_has_no_focus()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            InputRecorder.IsFocused = () => false;

            Start("away");
            yield return Press(1);
            var stopped = RecordingTools.StopInputRecording();

            Assert.That((stopped.Events, stopped.Devices.Count), Is.EqualTo((0L, 0)));
            using (var trace = InputEventTrace.LoadFrom(EventsOf("away")))
            {
                Assert.That(trace.eventCount, Is.Zero);
            }
        }

        [UnityTest]
        public IEnumerator Only_the_real_keyboard_mouse_and_gamepad_are_taken()
        {
            yield return new EnterPlayMode(false);
            InputTakeover.IsReal = device => device.name.StartsWith("Real") || VirtualDevices.IsOurs(device);
            VirtualDevices.Require(true, false, false);
            var ours = InputSystem.devices.OfType<Keyboard>().Single(VirtualDevices.IsOurs);

            var taken = new InputDevice[]
            {
                Add<Keyboard>("RealKeyboard"), Add<Mouse>("RealMouse"), Add<Gamepad>("RealPad"), Add<Pen>("RealPen"), Add<Touchscreen>("RealTouch"),
                Add<Keyboard>("GameKeyboard"), ours
            }.Select(InputRecorder.IsUsers);

            Assert.That(taken, Is.EqualTo(new[] { true, true, true, false, false, false, false }));
        }

[UnityTest]
        public IEnumerator Nothing_is_recorded_while_the_game_is_paused()
        {
            RequireNoWindow("An editor with a window can hand the input of a paused game to the game when it goes on.");
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            Start("paused");
            EditorApplication.isPaused = true;
            yield return Updates(3);
            yield return Press(1);
            EditorApplication.isPaused = false;
            yield return Updates(3);

            var stopped = RecordingTools.StopInputRecording();

            Assert.That((stopped.Events, stopped.Devices.Count), Is.EqualTo((0L, 0)), "The editor takes the input of a paused game.");
        }

        [UnityTest]
        public IEnumerator Recording_that_cannot_be_written_is_refused_and_leaves_its_name_free()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            var folder = Path.Combine(_root, "Library", "Playwarden");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "Recordings"), "a file where the folder goes");

            var error = Assert.Throws<ToolException>(() => Start("lap"));
            File.Delete(Path.Combine(folder, "Recordings"));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain("'lap' cannot be written"));
            Assert.That(InputRecorder.Instance.Current, Is.Null);
            Assert.That(Start("lap").Name, Is.EqualTo("lap"), "The name is free.");
            RecordingTools.StopInputRecording();
        }

        [UnityTest]
        public IEnumerator Recording_is_written_while_it_is_made()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            InputRecorder.FlushSeconds = 0.1;

            Start("long");
            yield return Press(1);
            yield return Seconds(0.5);

            var meta = InputRecordings.Require("long");
            Assert.That((meta.State, meta.Seconds > 0.3), Is.EqualTo((RecordingMeta.Recording, true)));
            Assert.That(meta.Devices, Is.EqualTo(new[] { "Keyboard" }));
            using (var trace = InputEventTrace.LoadFrom(EventsOf("long")))
            {
                Assert.That(trace.eventCount, Is.EqualTo(2));
            }

            Assert.That(InputRecorder.Instance.Current, Is.EqualTo("long"));
        }

        [UnityTest]
        public IEnumerator Time_limit_ends_the_recording_by_itself()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            LogAssert.Expect(LogType.Log, new Regex(@"input recording 'short' has ended \(maxSeconds\): 0 events"));

            Start("short", 1);
            yield return Ended();

            var meta = InputRecordings.Require("short");
            Assert.That((meta.State, meta.StopReason), Is.EqualTo((RecordingMeta.Done, RecordingMeta.TimeLimit)));
            Assert.That(meta.Seconds, Is.InRange(1, 3));
            Assert.That(Assert.Throws<ToolException>(() => RecordingTools.StopInputRecording()).Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
        }

        [UnityTest]
        public IEnumerator Full_buffer_ends_the_recording_and_keeps_its_beginning()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            // Two events of a keyboard.
            InputRecorder.MaxBytes = 100;
            LogAssert.Expect(LogType.Log, new Regex(@"input recording 'full' has ended \(bufferFull\): 2 events"));

            Start("full");
            yield return Press(3);
            yield return Ended();

            var meta = InputRecordings.Require("full");
            Assert.That((meta.State, meta.StopReason), Is.EqualTo((RecordingMeta.Truncated, RecordingMeta.BufferFull)));
            var keyboard = InputSystem.devices.OfType<Keyboard>().Single(VirtualDevices.IsOurs);
            using (var trace = InputEventTrace.LoadFrom(EventsOf("full")))
            {
                Assert.That(trace.Select(e => keyboard.wKey.ReadValueFromEvent(e, out var value) ? value : -1), Is.EqualTo(new[] { 1f, 0f }),
                    "The first ones, not the last.");
            }
        }

        [UnityTest]
        public IEnumerator End_of_the_game_keeps_the_recording()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            LogAssert.Expect(LogType.Log, new Regex(@"input recording 'race' has ended \(playModeExited\): 2 events"));
            Start("race");
            yield return Press(1);

            yield return new ExitPlayMode();

            Assert.That(InputRecorder.Instance.Current, Is.Null);
            var meta = InputRecordings.Require("race");
            Assert.That((meta.State, meta.StopReason, meta.Devices.Single()), Is.EqualTo((RecordingMeta.Done, RecordingMeta.GameEnded, "Keyboard")));
            var list = RecordingTools.ListInputRecordings();
            Assert.That(list.Recordings.Select(r => (r.Name, r.Kind)), Is.EqualTo(new[] { ("race", RecordingMeta.Events) }));
        }

        [UnityTest]
        public IEnumerator Second_recording_and_input_of_the_agent_meanwhile_are_refused()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            Start("one");

            var second = Assert.Throws<ToolException>(() => Start("two"));
            var agent = Assert.Throws<ToolException>(() => InputTools.SimulateInput(Context(), new[] { KeyStep(0) }));
            var delete = Assert.Throws<ToolException>(() => RecordingTools.DeleteInputRecording("one"));
            // The folders of Windows do not tell the cases apart.
            var shouted = Assert.Throws<ToolException>(() => RecordingTools.DeleteInputRecording("ONE"));
            Assert.That(shouted.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));

            Assert.That((second.Code, agent.Code, delete.Code), Is.EqualTo((ToolErrorCodes.WrongEditorState, ToolErrorCodes.WrongEditorState, ToolErrorCodes.WrongEditorState)));
            Assert.That(second.Message, Does.Contain("'one'"));
            Assert.That(agent.Message, Does.Contain("recorded as 'one'"));
            Assert.That((InputScenario.Current, InputTakeover.Active), Is.EqualTo(((InputScenario)null, false)));
            Assert.That(Directory.Exists(InputRecordings.FolderOf("two")), Is.False);
            RecordingTools.StopInputRecording();
            Assert.That(Assert.Throws<ToolException>(() => Start("one")).Code, Is.EqualTo(ToolErrorCodes.InvalidArguments), "The name is taken.");

            InputTools.SimulateInput(Context(), new[] { KeyStep(5000) });
            var scenario = InputScenario.Current;
            var meanwhile = Assert.Throws<ToolException>(() => Start("three"));
            scenario.Fail(new ToolException(ToolErrorCodes.ToolFailed, "test"));
            InputScenario.Forget(scenario);

            Assert.That(meanwhile.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(meanwhile.Message, Does.Contain("simulate_input"));
            Assert.That(Directory.Exists(InputRecordings.FolderOf("three")), Is.False);
        }


        // ----- replay -----

        [UnityTest]
        public IEnumerator Replay_brings_the_object_to_the_same_point_on_new_devices_and_keeps_the_real_mouse_out()
        {
            NewMover();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            Start("drive");
            yield return Drive();
            var stopped = RecordingTools.StopInputRecording();
            var recorded = Mover().transform.position;
            Assert.That(recorded.y, Is.InRange(0.3f, 0.7f), "W was held for about 0.9 s.");

            // The devices of the recording are gone, as after the end of the game: those of the replay have other ids.
            var keyboardId = VirtualDevices.KeyboardDevice.deviceId;
            InputSystemBackend.GiveBack("test");
            InputTakeover.IsReal = device => device.name.StartsWith("Real");
            var real = Add<Mouse>("RealMouse");
            Mover().transform.position = Vector3.zero;
            var context = Context();
            var pending = RecordingTools.ReplayInput(context, "drive");
            yield return Updates(3);
            Assert.That(IsOn(real), Is.False, "The real mouse does not reach the game meanwhile.");
            var outcome = new Outcome();
            yield return Complete(pending, context, outcome);
            var end = Mover().transform.position;
            yield return Updates(5);

            var input = outcome.Input;
            Assert.That((input.Completed, input.Stopped), Is.EqualTo((true, (string)null)));
            Assert.That(Vector3.Distance(Mover().transform.position, recorded), Is.LessThan(0.05f), $"{Mover().transform.position} against {recorded}");
            Assert.That(VirtualDevices.KeyboardDevice.deviceId, Is.Not.EqualTo(keyboardId));
            Assert.That((input.Events, input.SkippedEvents, input.UnmappedDevices), Is.EqualTo(((long?)stopped.Events, (long?)0, (List<string>)null)));
            Assert.That((input.SceneMatches, input.ScreenMatches, input.Note), Is.EqualTo(((bool?)true, (bool?)true, (string)null)));
            Assert.That(input.Steps, Is.Empty);
            Assert.That(IsOn(real), Is.True, "The input is given back.");
            Assert.That(InputTakeover.Active, Is.False);
            Assert.That(Mover().transform.position, Is.EqualTo(end), "No key is held after the replay.");
        }

        [UnityTest]
        public IEnumerator Replay_at_double_speed_takes_half_the_time()
        {
            NewMover();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            Start("slow");
            yield return Hold(Key.W, 1.2);
            RecordingTools.StopInputRecording();
            var meta = InputRecordings.Require("slow");
            var held = Mover().heldSeconds;
            Mover().heldSeconds = 0;

            var context = Context();
            var outcome = new Outcome();
            var startedAt = Time.realtimeSinceStartupAsDouble;
            yield return Complete(RecordingTools.ReplayInput(context, "slow", speed: 2), context, outcome);
            var took = Time.realtimeSinceStartupAsDouble - startedAt;

            Assert.That(outcome.Input.Completed, Is.True, outcome.Input.Stopped);
            Assert.That(Mover().heldSeconds, Is.EqualTo(held / 2).Within(0.1), $"held {held} s when recorded");
            Assert.That(took, Is.InRange(meta.Seconds / 2 - 0.05, meta.Seconds * 0.75), $"the recording is {meta.Seconds} s");
            Assert.That(Mover().presses, Is.EqualTo(2), "One press in the recording, one in the replay.");
        }

        [UnityTest]
        public IEnumerator Recording_of_another_scene_and_screen_is_played_with_a_note()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            InputRecordings.Save("elsewhere", new RecordingMeta
            {
                Kind = RecordingMeta.Events, State = RecordingMeta.Truncated, StopReason = RecordingMeta.Interrupted, Scene = "Assets/Elsewhere.unity",
                Screen = new RecordingScreen { W = 7, H = 5 }, Seconds = 0.2, Created = DateTime.UtcNow
            });
            using (var empty = new InputEventTrace())
            using (var stream = new MemoryStream())
            {
                empty.WriteTo(stream);
                InputRecordings.SaveEvents("elsewhere", stream.ToArray());
            }

            var context = Context();
            var outcome = new Outcome();
            yield return Complete(RecordingTools.ReplayInput(context, "elsewhere"), context, outcome);

            var input = outcome.Input;
            Assert.That((input.Completed, input.SceneMatches, input.ScreenMatches, input.Events), Is.EqualTo((true, (bool?)false, (bool?)false, (long?)0)));
            Assert.That(input.Note, Does.Contain("'Assets/Elsewhere.unity'").And.Contain("7x5").And.Contain("truncated"));
        }

        [UnityTest]
        public IEnumerator Saved_scenario_is_replayed_with_the_same_outcome_and_its_waits_follow_the_speed()
        {
            NewMover();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var steps = new[]
            {
                KeyStep(600),
                new InputStep { Kind = InputStepKind.Wait, DurationMs = 2000 },
                new InputStep { Kind = InputStepKind.Key, Key = "D", DurationMs = 300 }
            };
            var saved = new Outcome();
            var first = Context();
            yield return Complete(InputTools.SimulateInput(first, steps, saveAs: "route"), first, saved);
            Assert.That(saved.Input.SavedAs, Is.EqualTo("route"));
            var recorded = Mover().transform.position;
            Mover().transform.position = Vector3.zero;

            var context = Context();
            var outcome = new Outcome();
            yield return Complete(RecordingTools.ReplayInput(context, "route"), context, outcome);
            var position = Mover().transform.position;
            var context2 = Context();
            var faster = new Outcome();
            var startedAt = Time.realtimeSinceStartupAsDouble;
            yield return Complete(RecordingTools.ReplayInput(context2, "route", speed: 4), context2, faster);
            var took = Time.realtimeSinceStartupAsDouble - startedAt;

            Assert.That(outcome.Input.Completed, Is.True, outcome.Input.Stopped);
            Assert.That(Vector3.Distance(position, recorded), Is.LessThan(0.05f), $"{position} against {recorded}");
            Assert.That(outcome.Input.Steps.Select(s => s.Kind), Is.EqualTo(steps.Select(s => s.Kind)));
            Assert.That((outcome.Input.SceneMatches, outcome.Input.Events), Is.EqualTo(((bool?)true, (long?)null)));
            Assert.That(faster.Input.Completed, Is.True);
            Assert.That(took, Is.InRange(1.3, 2.3), "Only the wait of 2000 ms is shortened, to 500 ms.");
            Assert.That(InputRecordings.LoadSteps("route")[1].DurationMs, Is.EqualTo(2000), "The file stays as it was.");
        }

        [UnityTest]
        public IEnumerator Key_that_is_held_at_the_end_of_the_recording_is_released_at_the_end_of_the_replay()
        {
            NewMover();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            InputTakeover.Begin("test");
            VirtualDevices.Require(true, false, false);
            Start("held");
            VirtualDevices.PressKeys(new[] { Key.W });
            yield return Updates(3);
            RecordingTools.StopInputRecording();
            VirtualDevices.ReleaseKeys(new[] { Key.W });
            yield return Updates(2);
            InputTakeover.End("test");

            var context = Context();
            var outcome = new Outcome();
            yield return Complete(RecordingTools.ReplayInput(context, "held"), context, outcome);
            var held = Mover().heldSeconds;
            yield return Updates(5);

            Assert.That((outcome.Input.Completed, outcome.Input.Events), Is.EqualTo((true, (long?)1)));
            Assert.That(held, Is.GreaterThan(0));
            Assert.That(Mover().heldSeconds, Is.EqualTo(held), "No frame after the replay sees the key.");
            Assert.That(Mover().presses, Is.EqualTo(2));
        }

        [UnityTest]
        public IEnumerator Second_device_of_a_kind_is_left_out_and_a_gamepad_of_its_own_format_gets_a_device_of_its_layout()
        {
            new GameObject("Probe").AddComponent<InputProbe>();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var pad = InputSystem.ListLayouts().Contains("XInputControllerWindows") ? (Gamepad)AddLayout("XInputControllerWindows", "RealPad") : null;
            var second = Add<Keyboard>("SecondKeys");
            InputRecorder.IsRecorded = device => VirtualDevices.IsOurs(device) || device == second || (pad != null && device == pad);
            InputRecorder.IsFocused = () => true;
            Start("couch");
            yield return Press(1);
            InputTakeover.Begin("test");
            InputSystem.QueueStateEvent(second, new KeyboardState(Key.A));
            yield return Updates(2);
            InputSystem.QueueStateEvent(second, new KeyboardState());
            yield return Updates(2);
            if (pad != null)
            {
                yield return PressSouth(pad);
            }

            InputTakeover.End("test");
            RecordingTools.StopInputRecording();
            var probe = Object.FindFirstObjectByType<InputProbe>();
            probe.southPresses = 0;

            var context = Context();
            var outcome = new Outcome();
            yield return Complete(RecordingTools.ReplayInput(context, "couch"), context, outcome);

            var input = outcome.Input;
            Assert.That(input.Completed, Is.True, input.Stopped);
            Assert.That(input.UnmappedDevices, Is.EqualTo(new[] { "Keyboard: a second keyboard, and the bridge has one" }));
            Assert.That(input.SkippedEvents, Is.EqualTo(2));
            if (pad != null)
            {
                Assert.That(probe.southPresses, Is.EqualTo(1));
                Assert.That(InputSystem.devices.Count(d => VirtualDevices.IsOurs(d) && d.layout == "XInputControllerWindows"), Is.EqualTo(1));
                Assert.That(InputSystem.devices.OfType<Gamepad>().Where(VirtualDevices.IsOurs).Select(d => d.layout), Is.EqualTo(new[] { "XInputControllerWindows" }),
                    "The plain gamepad is not needed.");
            }
            else
            {
                Assert.Ignore("No layout XInputControllerWindows here: the gamepad of its own format is not checked.");
            }
        }

        [UnityTest]
        public IEnumerator Reload_of_the_scripts_in_a_replay_fails_it_and_gives_the_input_back()
        {
            NewMover();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            Start("long");
            yield return Hold(Key.W, 3);
            RecordingTools.StopInputRecording();
            InputTakeover.IsReal = device => device.name.StartsWith("Real");
            var real = Add<Mouse>("RealMouse");
            var context = Context();
            var pending = RecordingTools.ReplayInput(context, "long");
            var until = Time.realtimeSinceStartupAsDouble + 5;
            Mover().heldSeconds = 0;
            while (Mover().heldSeconds == 0 && Time.realtimeSinceStartupAsDouble < until)
            {
                yield return null;
            }

            Assert.That(Mover().heldSeconds, Is.GreaterThan(0), "The game sees W down.");

            // What a reload does: the events before it, and a next domain that knows nothing of the replay.
            InputScenario.Abandon("test");
            var held = Mover().heldSeconds;
            yield return Updates(3);
            Assert.That(Mover().heldSeconds, Is.EqualTo(held), "The key is up at once, before the devices go.");
            Assert.That(IsOn(real), Is.True);
            Assert.That(InputTakeover.Active, Is.False);
            InputSystemBackend.GiveBack("test");
            var outcome = new Outcome();
            yield return Complete(pending, context, outcome);
            yield return Updates(3);

            Assert.That(((ToolException)outcome.Error).Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(Mover().heldSeconds, Is.EqualTo(held));
            Assert.That(InputSystem.devices.Where(d => d.name.StartsWith("Playwarden")), Is.Empty);
        }

        [UnityTest]
        public IEnumerator Replay_is_refused_for_an_unknown_name_a_wrong_speed_and_while_input_is_recorded()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();

            var unknown = Assert.Throws<ToolException>(() => RecordingTools.ReplayInput(Context(), "nothing"));
            var fast = Assert.Throws<ToolException>(() => RecordingTools.ReplayInput(Context(), "nothing", speed: 4.5));
            var slow = Assert.Throws<ToolException>(() => RecordingTools.ReplayInput(Context(), "nothing", speed: 0.2));
            Start("lap");
            var meanwhile = Assert.Throws<ToolException>(() => RecordingTools.ReplayInput(Context(), "lap"));
            RecordingTools.StopInputRecording();
            InputRecordings.Save("half", new RecordingMeta { Kind = RecordingMeta.Steps, State = RecordingMeta.Done, Created = DateTime.UtcNow });
            var broken = Assert.Throws<ToolException>(() => RecordingTools.ReplayInput(Context(), "half"));

            Assert.That((unknown.Code, fast.Code, slow.Code), Is.EqualTo((ToolErrorCodes.ObjectNotFound, ToolErrorCodes.InvalidArguments, ToolErrorCodes.InvalidArguments)));
            Assert.That(fast.Message, Does.Contain("0.25 to 4"));
            Assert.That(meanwhile.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(meanwhile.Message, Does.Contain("recorded as 'lap'"));
            Assert.That(broken.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That((InputScenario.Current, InputTakeover.Active), Is.EqualTo(((InputScenario)null, false)));
        }

[UnityTest]
        public IEnumerator Replay_in_another_game_keeps_the_pause_before_the_first_key_and_the_hold()
        {
            NewMover();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            Start("later");
            yield return Seconds(0.8);
            yield return Hold(Key.W, 0.6);
            RecordingTools.StopInputRecording();
            var meta = InputRecordings.Require("later");
            var held = Mover().heldSeconds;

            // A new game has a clock of its own, and the devices of the recording are gone with the old one.
            yield return new ExitPlayMode();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var context = Context();
            var outcome = new Outcome();
            var startedAt = Time.realtimeSinceStartupAsDouble;
            double? movedAfter = null;
            var watch = new[] { new RuntimeWatch { Target = "/Mover", Component = "MoveProbe", Member = "presses" } };
            yield return Complete(
                RecordingTools.ReplayInput(context, "later", watch, 200), context, outcome,
                () => movedAfter ??= Mover().heldSeconds > 0 ? Time.realtimeSinceStartupAsDouble - startedAt : (double?)null);

            var input = outcome.Input;
            Assert.That(meta.FirstEventAt, Is.InRange(0.7, 1.3));
            Assert.That(input.Completed, Is.True, input.Stopped);
            Assert.That(movedAfter, Is.InRange(0.6, 1.4), "The pause before the first key is kept.");
            Assert.That(Mover().heldSeconds, Is.EqualTo(held).Within(0.15), $"held {held} s when recorded");
            Assert.That(input.Watch.Single().Changes.Select(c => (int)c.Value), Is.EqualTo(new[] { 0, 1 }));
            Assert.That(input.Screenshots.Count, Is.InRange(5, 9));
            Assert.That(input.Screenshots.Last().Frame, Is.EqualTo(input.Frame));
        }

        [UnityTest]
        public IEnumerator Reset_of_a_device_in_the_recording_lets_its_keys_go_in_the_replay()
        {
            NewMover();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            Start("rest");
            InputTakeover.Begin("test");
            VirtualDevices.Require(true, false, false);
            VirtualDevices.PressKeys(new[] { Key.W });
            yield return Seconds(0.4);
            // What the Input System does when the Game view loses the focus: the game sees W go up, and no state of the keyboard says so.
            // A reset from the code of the editor would not reach the game: it is sent through the queue, to an update of the game.
            var reset = DeviceResetEvent.Create(VirtualDevices.KeyboardDevice.deviceId);
            InputSystem.QueueEvent(ref reset);
            yield return Seconds(0.6);
            VirtualDevices.ReleaseKeys(new[] { Key.W });
            yield return Updates(2);
            InputTakeover.End("test");
            RecordingTools.StopInputRecording();
            var held = Mover().heldSeconds;
            var meta = InputRecordings.Require("rest");
            Mover().heldSeconds = 0;

            var context = Context();
            var outcome = new Outcome();
            yield return Complete(RecordingTools.ReplayInput(context, "rest"), context, outcome);

            Assert.That(held, Is.InRange(0.3, 0.7));
            Assert.That(meta.Resets.Select(r => r.At), Has.Exactly(1).InRange(0.3, 0.8));
            Assert.That(outcome.Input.Completed, Is.True, outcome.Input.Stopped);
            Assert.That(Mover().heldSeconds, Is.EqualTo(held).Within(0.15), "W goes up where it went up in the recording.");
        }

        [UnityTest]
        public IEnumerator Mouse_is_replayed_with_its_moves_clicks_and_wheel()
        {
            var probe = new GameObject("Probe").AddComponent<InputProbe>();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            Start("pointer");
            InputTakeover.Begin("test");
            VirtualDevices.Require(true, false, false);
            // As far apart as a hand makes them: what comes within one frame of the replay reaches the game together.
            VirtualDevices.MoveMouse(new Vector2(40, 30));
            yield return Seconds(0.15);
            VirtualDevices.PressMouse(MouseButton.Left, true);
            yield return Seconds(0.15);
            VirtualDevices.MoveMouse(new Vector2(90, 60));
            yield return Seconds(0.15);
            VirtualDevices.PressMouse(MouseButton.Left, false);
            yield return Seconds(0.15);
            VirtualDevices.ScrollMouse(new Vector2(0, 2));
            yield return Seconds(0.15);
            InputTakeover.End("test");
            var stopped = RecordingTools.StopInputRecording();
            probe = Object.FindFirstObjectByType<InputProbe>();
            var clicks = probe.mouse.ToList();
            var scrolled = probe.scrolled;
            probe.mouse.Clear();
            probe.scrolled = Vector2.zero;

            var context = Context();
            var outcome = new Outcome();
            yield return Complete(RecordingTools.ReplayInput(context, "pointer"), context, outcome);

            Assert.That(stopped.Devices, Is.EqualTo(new[] { "Mouse" }));
            Assert.That(clicks, Is.EqualTo(new[] { "down " + new Vector2(40, 30), "up " + new Vector2(90, 60) }));
            Assert.That(outcome.Input.Completed, Is.True, outcome.Input.Stopped);
            Assert.That(probe.mouse, Is.EqualTo(clicks));
            Assert.That(probe.scrolled, Is.EqualTo(scrolled));
            Assert.That(scrolled.y, Is.GreaterThan(0));
        }

        [UnityTest]
        public IEnumerator Cancel_of_a_replay_lets_the_keys_go_and_gives_the_input_back()
        {
            NewMover();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            Start("long");
            yield return Hold(Key.W, 3);
            RecordingTools.StopInputRecording();
            InputTakeover.IsReal = device => device.name.StartsWith("Real");
            var real = Add<Mouse>("RealMouse");
            var pending = RecordingTools.ReplayInput(Context(), "long");
            Mover().heldSeconds = 0;
            yield return Until(() => Mover().heldSeconds > 0);

            var completion = (IResumableCompletion)Activator.CreateInstance(pending.Completion.Type);
            completion.Cancel((JObject)ToolJson.ToToken(pending.Completion.State));
            var held = Mover().heldSeconds;
            yield return Updates(3);

            Assert.That(Mover().heldSeconds, Is.EqualTo(held), "The key is up at once.");
            Assert.That((InputScenario.Current, InputTakeover.Active), Is.EqualTo(((InputScenario)null, false)));
            Assert.That(IsOn(real), Is.True);
        }

        [UnityTest]
        public IEnumerator Replay_of_events_that_cannot_be_read_is_refused_before_it_takes_anything()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            InputRecordings.Save("junk", new RecordingMeta { Kind = RecordingMeta.Events, State = RecordingMeta.Done, Seconds = 1, Created = DateTime.UtcNow });
            File.WriteAllBytes(EventsOf("junk"), new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });

            var error = Assert.Throws<ToolException>(() => RecordingTools.ReplayInput(Context(), "junk"));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain("'junk' cannot be read"));
            Assert.That((InputScenario.Current, InputTakeover.Active), Is.EqualTo(((InputScenario)null, false)));
        }

        // ----- what goes wrong while it is recorded -----

        [Test]
        public void By_default_only_the_real_devices_are_recorded_and_only_with_the_focus()
        {
            Assert.That(_isRecorded.Method, Is.EqualTo(typeof(InputRecorder).GetMethod(nameof(InputRecorder.IsUsers))));
            Assert.That(_isFocused(), Is.EqualTo(UnityEditorInternal.InternalEditorUtility.isApplicationActive));
        }

        [UnityTest]
        public IEnumerator Events_that_cannot_be_written_now_are_written_later()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            InputRecorder.FlushSeconds = 0.1;
            Start("busy");

            using (Lock("busy"))
            {
                yield return Press(1);
                yield return Seconds(0.4);
                Assert.That(InputRecorder.Instance.Current, Is.EqualTo("busy"), "The recording goes on.");
                Assert.That(CountOf("busy"), Is.Zero);
            }

            yield return Seconds(0.4);

            Assert.That(CountOf("busy"), Is.EqualTo(2));
            Assert.That(RecordingTools.StopInputRecording().Events, Is.EqualTo(2));
        }

        [UnityTest]
        public IEnumerator Stop_that_cannot_write_fails_the_call_and_keeps_what_was_written()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            InputRecorder.FlushSeconds = 1000;
            Start("stuck");
            yield return Press(1);

            ToolException error;
            using (Lock("stuck"))
            {
                error = Assert.Throws<ToolException>(() => RecordingTools.StopInputRecording());
            }

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain("'stuck' cannot be written"));
            Assert.That(InputRecorder.Instance.Current, Is.Null);
            Assert.That(InputRecordings.Require("stuck").State, Is.EqualTo(RecordingMeta.Recording), "The next start of the editor truncates it.");
            Assert.That(CountOf("stuck"), Is.Zero);
        }

        [UnityTest]
        public IEnumerator End_of_the_game_that_cannot_write_is_told_to_the_console()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            InputRecorder.FlushSeconds = 1000;
            Start("lost");
            yield return Press(1);
            LogAssert.Expect(LogType.Warning, new Regex(@"input recording 'lost' has ended \(playModeExited\), but"));

            using (Lock("lost"))
            {
                yield return new ExitPlayMode();
            }

            Assert.That(InputRecorder.Instance.Current, Is.Null);
        }

        [UnityTest]
        public IEnumerator Reload_of_the_scripts_ends_the_recording_and_keeps_it()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            InputRecorder.FlushSeconds = 1000;
            LogAssert.Expect(LogType.Log, new Regex(@"input recording 'edit' has ended \(scriptsReloaded\): 2 events"));
            Start("edit");
            yield return Press(1);

            InputRecorder.StopForReload();

            Assert.That(InputRecorder.Instance.Current, Is.Null);
            var meta = InputRecordings.Require("edit");
            Assert.That((meta.State, meta.StopReason), Is.EqualTo((RecordingMeta.Done, RecordingMeta.ScriptsReloaded)));
            Assert.That(CountOf("edit"), Is.EqualTo(2));
        }

        // ----- more of the replay -----

        [UnityTest]
        public IEnumerator Gamepad_is_replayed_and_comes_to_rest()
        {
            new GameObject("Probe").AddComponent<InputProbe>();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            InputRecorder.IsRecorded = device => VirtualDevices.IsOurs(device) && device is Gamepad;
            InputRecorder.IsFocused = () => true;
            InputTakeover.Begin("test");
            VirtualDevices.Require(false, false, true);
            Start("pad");
            yield return Seconds(0.15);
            var held = new GamepadState { leftStick = new Vector2(1, 0), rightTrigger = 1 };
            InputSystem.QueueStateEvent(VirtualDevices.GamepadDevice, held.WithButton(GamepadButton.South));
            yield return Seconds(0.2);
            // The stick is still held when the recording ends.
            var stopped = RecordingTools.StopInputRecording();
            InputSystemBackend.GiveBack("test");
            var probe = Object.FindFirstObjectByType<InputProbe>();
            (probe.stick, probe.trigger, probe.southPresses) = (Vector2.zero, 0, 0);

            var context = Context();
            var outcome = new Outcome();
            yield return Complete(RecordingTools.ReplayInput(context, "pad"), context, outcome);
            yield return Updates(3);

            Assert.That(stopped.Devices, Is.EqualTo(new[] { "Gamepad" }));
            Assert.That(outcome.Input.Completed, Is.True, outcome.Input.Stopped);
            Assert.That(outcome.Input.UnmappedDevices, Is.Null);
            Assert.That(probe.stick.x, Is.EqualTo(1).Within(0.01));
            Assert.That(probe.trigger, Is.EqualTo(1).Within(0.01));
            Assert.That(probe.southPresses, Is.EqualTo(1));
            Assert.That(VirtualDevices.GamepadDevice.leftStick.ReadUnprocessedValue(), Is.EqualTo(Vector2.zero));
        }

        [UnityTest]
        public IEnumerator Typed_text_is_replayed_and_the_pause_after_it_is_kept()
        {
            new GameObject("Probe").AddComponent<InputProbe>();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            InputTakeover.Begin("test");
            VirtualDevices.Require(true, false, false);
            yield return Updates(3);
            Start("chat");
            yield return Seconds(0.2);
            InputSystem.QueueTextEvent(VirtualDevices.KeyboardDevice, 'h');
            InputSystem.QueueTextEvent(VirtualDevices.KeyboardDevice, 'i');
            yield return Seconds(1.2);
            InputTakeover.End("test");
            RecordingTools.StopInputRecording();
            var probe = Object.FindFirstObjectByType<InputProbe>();
            var typed = probe.typed;
            probe.typed = "";

            var context = Context();
            var outcome = new Outcome();
            var startedAt = Time.realtimeSinceStartupAsDouble;
            yield return Complete(RecordingTools.ReplayInput(context, "chat"), context, outcome);
            var took = Time.realtimeSinceStartupAsDouble - startedAt;

            Assert.That(typed, Is.EqualTo("hi"));
            Assert.That(outcome.Input.Completed, Is.True, outcome.Input.Stopped);
            Assert.That(probe.typed, Is.EqualTo("hi"));
            Assert.That(took, Is.GreaterThan(1.3), "The game gets the time after the last event too.");
        }

        [UnityTest]
        public IEnumerator Mouse_button_held_at_the_end_is_released_where_the_pointer_is()
        {
            RequireNoWindow("The real mouse moves the pointer after the replay.");
            new GameObject("Probe").AddComponent<InputProbe>();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            TakeVirtualDevices();
            InputTakeover.Begin("test");
            VirtualDevices.Require(true, false, false);
            Start("grab");
            VirtualDevices.MoveMouse(new Vector2(40, 30));
            yield return Seconds(0.15);
            VirtualDevices.PressMouse(MouseButton.Left, true);
            yield return Seconds(0.15);
            RecordingTools.StopInputRecording();
            InputSystemBackend.GiveBack("test");
            var probe = Object.FindFirstObjectByType<InputProbe>();
            yield return Updates(3);
            probe.mouse.Clear();
            probe.pointer = Vector2.zero;

            var context = Context();
            var outcome = new Outcome();
            yield return Complete(RecordingTools.ReplayInput(context, "grab"), context, outcome);
            yield return Updates(3);

            Assert.That(outcome.Input.Completed, Is.True, outcome.Input.Stopped);
            var at = new Vector2(40, 30);
            Assert.That(probe.mouse, Is.EqualTo(new[] { "down " + at }), "It was pressed by the replay.");
            Assert.That((probe.leftHeld, probe.pointer), Is.EqualTo((false, at)));
        }

        [UnityTest]
        public IEnumerator Recorded_device_of_another_kind_is_left_out_with_the_reason()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var pen = Add<Pen>("RealPen");
            InputRecorder.IsRecorded = device => device == pen;
            InputRecorder.IsFocused = () => true;
            InputTakeover.Begin("test");
            Start("sketch");
            InputSystem.QueueStateEvent(pen, new PenState { position = new Vector2(5, 5) });
            yield return Updates(3);
            var stopped = RecordingTools.StopInputRecording();
            InputTakeover.End("test");

            var context = Context();
            var outcome = new Outcome();
            yield return Complete(RecordingTools.ReplayInput(context, "sketch"), context, outcome);

            var input = outcome.Input;
            Assert.That(stopped.Events, Is.GreaterThan(0));
            Assert.That((input.Completed, input.Events, input.SkippedEvents), Is.EqualTo((true, (long?)0, (long?)stopped.Events)));
            Assert.That(input.UnmappedDevices.Single(), Does.StartWith("Pen: not a keyboard, mouse or gamepad"));
        }

        // ----- a replay that is interrupted -----

        [UnityTest]
        public IEnumerator Pause_stops_a_replay_and_tells_where_it_was()
        {
            NewMover();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            yield return RecordHold("long", 2);
            var context = Context();
            var pending = RecordingTools.ReplayInput(context, "long");
            Mover().heldSeconds = 0;
            yield return Until(() => Mover().heldSeconds > 0.3f);
            var progress = InputScenario.Current.Progress;
            var described = InputScenario.Current.DescribeProgress();

            PlayControlTools.PauseGame();
            var outcome = new Outcome();
            yield return Complete(pending, context, outcome);
            var refused = Assert.Throws<ToolException>(() => RecordingTools.ReplayInput(Context(), "long"));
            var held = Mover().heldSeconds;
            PlayControlTools.ResumeGame();
            yield return Updates(5);

            Assert.That(progress, Is.InRange(0.05f, 0.9f));
            Assert.That(described, Does.Match(@"^\d+\.\d s of \d+\.\d s, event 1 of 2$"));
            var error = (ToolException)outcome.Error;
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(error.Message, Does.Contain("paused").And.Contain("event 1 of 2"));
            Assert.That(refused.Hint, Does.Contain("resume_game"));
            Assert.That(Mover().heldSeconds, Is.EqualTo(held), "The game goes on with the key up.");
            Assert.That(InputTakeover.Active, Is.False);
        }

        [UnityTest]
        public IEnumerator End_of_the_game_fails_a_replay_and_gives_the_input_back()
        {
            NewMover();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            yield return RecordHold("long", 2);
            var context = Context();
            var pending = RecordingTools.ReplayInput(context, "long");
            yield return Seconds(0.3);

            yield return new ExitPlayMode();
            var outcome = new Outcome();
            yield return Complete(pending, context, outcome);

            var error = (ToolException)outcome.Error;
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(error.Message, Does.Contain("The game ended").And.Contain("of 2"));
            Assert.That(InputTakeover.Active, Is.False);
            Assert.That(InputSystem.devices.Where(d => d.name.StartsWith("Playwarden")), Is.Empty);
        }

        [UnityTest]
        public IEnumerator Device_that_the_game_removes_stops_a_replay()
        {
            NewMover();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            yield return RecordHold("long", 1);
            var context = Context();
            var pending = RecordingTools.ReplayInput(context, "long");
            Mover().heldSeconds = 0;
            yield return Until(() => Mover().heldSeconds > 0);

            InputSystem.RemoveDevice(VirtualDevices.KeyboardDevice);
            var outcome = new Outcome();
            yield return Complete(pending, context, outcome);

            Assert.That((outcome.Input.Completed, outcome.Input.Events), Is.EqualTo((false, (long?)1)));
            Assert.That(outcome.Input.Stopped, Does.Contain("is gone"));
            Assert.That(InputTakeover.Active, Is.False);
        }

        [UnityTest]
        public IEnumerator Replay_with_manual_updates_needs_the_game_to_update_the_input()
        {
            NewMover();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            yield return RecordHold("manual", 0.5);
            InputSystem.settings.updateMode = InputSettings.UpdateMode.ProcessEventsManually;

            var context = Context();
            var updated = new Outcome();
            Mover().heldSeconds = 0;
            yield return Complete(RecordingTools.ReplayInput(context, "manual"), context, updated, InputSystem.Update);
            var held = Mover().heldSeconds;
            var context2 = Context();
            var left = new Outcome();
            yield return Complete(RecordingTools.ReplayInput(context2, "manual"), context2, left);

            Assert.That(updated.Input.Completed, Is.True, updated.Input.Stopped);
            Assert.That(updated.Input.Events, Is.EqualTo(2));
            Assert.That(held, Is.GreaterThan(0));
            Assert.That(left.Input.Completed, Is.False);
            Assert.That(left.Input.Stopped, Does.Contain("has not taken the input").And.Contain("ProcessEventsManually"));
            Assert.That(InputTakeover.Active, Is.False);
        }

        // ----- the rest -----

        // The virtual devices of the bridge stand for the real ones, which batchmode does not have.
        private static void RequireNoWindow(string why)
        {
            if (!Application.isBatchMode)
            {
                Assert.Ignore(why + " Run without -Windowed.");
            }
        }

        private static void TakeVirtualDevices()
        {
            InputRecorder.IsRecorded = device => VirtualDevices.IsOurs(device) && (device is Keyboard || device is Mouse);
            InputRecorder.IsFocused = () => true;
        }

        private InputRecordingStarted Start(string name, int maxSeconds = 300)
        {
            return RecordingTools.StartInputRecording(Context(), name, maxSeconds);
        }

        // Presses and releases W, a frame for each, as a player would on a real keyboard.
        private static IEnumerator Press(int times)
        {
            InputTakeover.Begin("test");
            VirtualDevices.Require(true, false, false);
            var keys = new[] { Key.W };
            for (var i = 0; i < times; i++)
            {
                VirtualDevices.PressKeys(keys);
                yield return Updates(2);
                VirtualDevices.ReleaseKeys(keys);
                yield return Updates(2);
            }

            InputTakeover.End("test");
        }

        // A recording of W held, with the devices of the bridge in the place of the real ones.
        private IEnumerator RecordHold(string name, double seconds)
        {
            TakeVirtualDevices();
            Start(name);
            yield return Hold(Key.W, seconds);
            RecordingTools.StopInputRecording();
        }

        // What keeps the events from being written: their staged file is held open.
        private static FileStream Lock(string name)
        {
            return new FileStream(EventsOf(name) + ".pwd-tmp", FileMode.Create, FileAccess.Write, FileShare.None);
        }

        private static long CountOf(string name)
        {
            using (var trace = InputEventTrace.LoadFrom(EventsOf(name)))
            {
                return trace.eventCount;
            }
        }

        private static void NewMover()
        {
            new GameObject("Mover").AddComponent<MoveProbe>();
        }

        private static MoveProbe Mover()
        {
            return Object.FindFirstObjectByType<MoveProbe>();
        }

        // W for 0.9 s, D for 0.6 s, both together in between.
        private static IEnumerator Drive()
        {
            InputTakeover.Begin("test");
            VirtualDevices.Require(true, false, false);
            VirtualDevices.PressKeys(new[] { Key.W });
            yield return Seconds(0.6);
            VirtualDevices.PressKeys(new[] { Key.D });
            yield return Seconds(0.3);
            VirtualDevices.ReleaseKeys(new[] { Key.W });
            yield return Seconds(0.3);
            VirtualDevices.ReleaseKeys(new[] { Key.D });
            yield return Updates(2);
            InputTakeover.End("test");
        }

        private static IEnumerator Hold(Key key, double seconds)
        {
            InputTakeover.Begin("test");
            VirtualDevices.Require(true, false, false);
            VirtualDevices.PressKeys(new[] { key });
            yield return Seconds(seconds);
            VirtualDevices.ReleaseKeys(new[] { key });
            yield return Updates(2);
            InputTakeover.End("test");
        }

        // In the format of the layout of the gamepad, whatever it is.
        private static IEnumerator PressSouth(Gamepad pad)
        {
            foreach (var value in new[] { 1f, 0f })
            {
                using (StateEvent.From(pad, out var eventPtr))
                {
                    pad.buttonSouth.WriteValueIntoEvent(value, eventPtr);
                    InputSystem.QueueEvent(eventPtr);
                }

                yield return Updates(2);
            }
        }

        private static bool IsOn(InputDevice device)
        {
            // Off without the focus is the normal state of a pointer in batchmode.
            return device.enabled || InputTakeover.IsOffWithoutFocus(device);
        }

        private InputDevice AddLayout(string layout, string name)
        {
            var device = InputSystem.AddDevice(layout, name);
            _added.Add(device);
            return device;
        }

        private sealed class Outcome
        {
            public ToolResult Result;
            public Exception Error;

            public InputResult Input => Result != null ? (InputResult)Result.Data : throw new AssertionException("No result: " + Error);
        }

        // Does what the bridge does: asks the completion once per update of the editor until it has an answer.
        private static IEnumerator Complete(ToolResult pending, ToolContext context, Outcome outcome, Action eachFrame = null)
        {
            var completion = (IResumableCompletion)Activator.CreateInstance(pending.Completion.Type);
            var state = (JObject)ToolJson.ToToken(pending.Completion.State);
            var until = Time.realtimeSinceStartupAsDouble + 30;
            while (Time.realtimeSinceStartupAsDouble < until)
            {
                eachFrame?.Invoke();
                bool done;
                try
                {
                    done = completion.TryComplete(context, state, out outcome.Result);
                }
                catch (Exception e)
                {
                    outcome.Error = e;
                    done = true;
                }

                if (done)
                {
                    yield break;
                }

                yield return null;
            }

            outcome.Error = new TimeoutException($"{pending.Completion.Type.Name} did not end.");
        }

        private static IEnumerator Until(Func<bool> condition)
        {
            var until = Time.realtimeSinceStartupAsDouble + 5;
            while (!condition() && Time.realtimeSinceStartupAsDouble < until)
            {
                yield return null;
            }

            Assert.That(condition(), Is.True, "It did not come in 5 s.");
        }

        private static IEnumerator Ended()
        {
            var until = Time.realtimeSinceStartupAsDouble + 10;
            while (InputRecorder.Instance.Current != null && Time.realtimeSinceStartupAsDouble < until)
            {
                yield return null;
            }

            Assert.That(InputRecorder.Instance.Current, Is.Null, "The recording did not end by itself.");
        }

        private static IEnumerator Seconds(double seconds)
        {
            var until = Time.realtimeSinceStartupAsDouble + seconds;
            while (Time.realtimeSinceStartupAsDouble < until)
            {
                yield return null;
            }
        }

        private static IEnumerator Updates(int count)
        {
            for (var i = 0; i < count; i++)
            {
                yield return null;
            }
        }

        private static string EventsOf(string name)
        {
            return Path.Combine(InputRecordings.FolderOf(name), InputRecordings.EventsFile);
        }

        private static InputStep KeyStep(int durationMs)
        {
            return new InputStep { Kind = InputStepKind.Key, Key = "W", DurationMs = durationMs };
        }

        private T Add<T>(string name)
            where T : InputDevice
        {
            var device = InputSystem.AddDevice<T>(name);
            _added.Add(device);
            return device;
        }

        private ToolContext Context()
        {
            return new ToolContext(
                "r" + ++_requests, _objects, null, new TypeResolver(), null, null, default, new MemberAccessor(_objects));
        }
    }
}
