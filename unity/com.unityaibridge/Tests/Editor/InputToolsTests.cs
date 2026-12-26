using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tests.Components;
using UnityAiBridge.Tools;
using UnityAiBridge.Tools.InputBackend;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.UI;
using UnityEngine.TestTools;
using UnityEngine.UI;
using Object = UnityEngine.Object;
using Pointer = UnityEngine.InputSystem.Pointer;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// simulate_input against a real game, entered by the test as in <see cref="PlayModeToolsTests"/>. In batchmode the game never
    /// has the focus, so every test here also shows that the input works without it. There are no real devices in batchmode:
    /// a device that a test adds takes their place.
    /// </summary>
    [Category("Slow")]
    public class InputToolsTests
    {
        private bool _optionsEnabled;
        private EnterPlayModeOptions _options;
        private ObjectResolver _objects;
        private IInputBackend _backend;
        private Func<InputDevice, bool> _isReal;
        private string _settings;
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
            _backend = InputBackends.Current;
            _isReal = InputTakeover.IsReal;
            _settings = Settings();
            _requests = 0;
            _root = Path.Combine(Path.GetTempPath(), "uab-input-" + Guid.NewGuid().ToString("N"));
            InputRecordings.RootOverride = _root;
            RuntimeErrors.Reset();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            new GameObject("Probe").AddComponent<InputProbe>();
            var camera = new GameObject("Eye").AddComponent<Camera>();
            camera.tag = "MainCamera";
            camera.transform.position = new Vector3(0, 0, -10);
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            EditorApplication.pauseStateChanged -= GoOn;
            if (EditorApplication.isPlaying)
            {
                EditorApplication.isPaused = false;
                Time.timeScale = 1;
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

            InputBackends.Register(_backend);
            InputTakeover.IsReal = _isReal;
            RuntimeErrors.Reset();
            EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
            EditorSettings.enterPlayModeOptions = _options;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Assert.That(Settings(), Is.EqualTo(_settings), "The settings of the Input System are as before the game.");
            Assert.That(InputSystem.devices.Where(d => d.name.StartsWith("AIBridge")), Is.Empty);
            Assert.That(InputTakeover.Active, Is.False);
        }

        // ----- what the steps do -----

        [UnityTest]
        public IEnumerator Key_is_pressed_once_held_for_its_time_and_released()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            probe.Listen("<Keyboard>/w");
            var outcome = new Outcome();
            var startedAt = Time.realtimeSinceStartupAsDouble;

            yield return Play(outcome, new[] { Key("W", 300) }, new[] { Watch("presses"), Watch("heldFrames") });

            var result = outcome.Input;
            Assert.That(Time.realtimeSinceStartupAsDouble - startedAt, Is.InRange(0.3, 5));
            Assert.That((result.Completed, result.Stopped), Is.EqualTo((true, (string)null)));
            Assert.That((probe.presses, probe.releases), Is.EqualTo((1, 1)));
            Assert.That(probe.heldFrames, Is.EqualTo(probe.releasedAt - probe.pressedAt), "It is down in every frame in between.");
            Assert.That(probe.heldFrames, Is.GreaterThan(1));
            Assert.That((probe.actionStarts, probe.actionCancels), Is.EqualTo((1, 1)), "Actions get it too.");
            var step = result.Steps.Single();
            Assert.That((step.Index, step.Kind, step.StartFrame, step.EndFrame), Is.EqualTo((1, InputStepKind.Key, probe.pressedAt, (int?)probe.releasedAt)));
            var presses = result.Watch[0].Changes;
            Assert.That(presses.Select(c => (int)c.Value), Is.EqualTo(new[] { 0, 1 }));
            Assert.That(presses[1].Frame, Is.EqualTo(probe.pressedAt), "The change is in the frame of the press.");
            Assert.That(result.FramesSkipped, Is.Zero);
            Assert.That(result.Errors, Is.Empty);
        }

        [UnityTest]
        public IEnumerator Shortest_press_is_seen_by_a_game_that_reads_the_state()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            var outcome = new Outcome();

            yield return Play(outcome, Key("w", 0), Key("W", 0));

            Assert.That(outcome.Error, Is.Null);
            Assert.That((probe.presses, probe.releases, probe.heldFrames), Is.EqualTo((2, 2, 2)), "Each press has a frame of its own.");
        }

        [UnityTest]
        public IEnumerator Keys_joined_with_a_plus_are_held_together()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            var outcome = new Outcome();

            yield return Play(outcome, Key("Shift+W"));

            Assert.That(outcome.Error, Is.Null);
            Assert.That(probe.shiftWithW, Is.True);
        }

        [UnityTest]
        public IEnumerator Drag_goes_from_one_point_to_the_other_with_the_button_down()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            var outcome = new Outcome();
            var drag = new InputStep
            {
                Kind = InputStepKind.Drag,
                DurationMs = 0,
                From = new InputPoint { X = 100, Y = 50 },
                To = new InputPoint { X = 200, Y = 250 }
            };

            yield return Play(outcome, drag);

            Assert.That(outcome.Error, Is.Null);
            Assert.That(probe.mouse, Is.EqualTo(new[] { "down " + new Vector2(100, 50), "up " + new Vector2(200, 250) }));
            Assert.That(probe.dragPath.Distinct().Count(), Is.GreaterThanOrEqualTo(5), "Also a drag without a time goes over the points in between.");
            Assert.That(probe.dragPath.Select(p => p.x), Is.Ordered);
            Assert.That(probe.dragPath.Last(), Is.EqualTo(new Vector2(200, 250)), "It is at the end before the button goes up.");
            Assert.That((outcome.Input.Steps[0].X, outcome.Input.Steps[0].Y), Is.EqualTo(((float?)200f, (float?)250f)));
        }

        [UnityTest]
        public IEnumerator Mouse_moves_in_its_time_scrolls_by_notches_and_has_other_buttons()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            var outcome = new Outcome();

            yield return Play(
                outcome,
                new InputStep { Kind = InputStepKind.MouseMove, X = 30, Y = 40, DurationMs = 100 },
                new InputStep { Kind = InputStepKind.Scroll, Dy = -3, Dx = 1 },
                new InputStep { Kind = InputStepKind.MouseClick, X = 31, Y = 41, Button = InputMouseButton.Right });

            Assert.That(outcome.Error, Is.Null);
            Assert.That(probe.scrolled.x, Is.EqualTo(1).Within(0.001));
            Assert.That(probe.scrolled.y, Is.EqualTo(-3).Within(0.001));
            Assert.That((probe.rightClicks, probe.mouse.Count), Is.EqualTo((1, 0)));
            Assert.That(probe.pointer, Is.EqualTo(new Vector2(31, 41)));
        }

        [UnityTest]
        public IEnumerator Text_is_typed_into_the_field_with_the_focus_and_keys_edit_it()
        {
            Field();
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            var outcome = new Outcome();

            yield return Play(
                outcome,
                new InputStep { Kind = InputStepKind.MouseClick, Target = "/Canvas/Field" },
                new InputStep { Kind = InputStepKind.Text, Text = "Hi, Boss" },
                Key("Backspace"));

            Assert.That(outcome.Error, Is.Null);
            Assert.That(GameObject.Find("Field").GetComponent<InputField>().text, Is.EqualTo("Hi, Bos"));
            Assert.That(probe.typed, Is.EqualTo("Hi, Boss"), "The Input System has the text too.");
        }

        [UnityTest]
        public IEnumerator Touches_of_two_fingers_overlap_and_a_tap_is_whole()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            var outcome = new Outcome();

            yield return Play(
                outcome,
                Touch(1, InputTouchPhase.Began, 10, 10),
                Touch(2, InputTouchPhase.Began, 50, 50),
                Touch(1, InputTouchPhase.Moved, 20, 20),
                new InputStep { Kind = InputStepKind.Touch, Id = 2, Phase = InputTouchPhase.Ended },
                new InputStep { Kind = InputStepKind.Touch, Id = 1, Phase = InputTouchPhase.Ended },
                new InputStep { Kind = InputStepKind.Touch, X = 70, Y = 80, Id = 3 });

            Assert.That(outcome.Error, Is.Null);
            Assert.That(probe.touches, Is.EqualTo(new[] { "1:Began", "2:Began", "1:Moved", "2:Ended", "1:Ended", "3:Began", "3:Ended" }));
            Assert.That(probe.mostTouches, Is.EqualTo(2));
            Assert.That((outcome.Input.Steps[3].X, outcome.Input.Steps[3].Y), Is.EqualTo(((float?)50f, (float?)50f)), "A finger goes up where it is.");
        }

        [UnityTest]
        public IEnumerator Gamepad_is_moved_and_comes_to_rest()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            var outcome = new Outcome();

            yield return Play(
                outcome,
                new InputStep { Kind = InputStepKind.Gamepad, Control = "leftStick", Value = new JObject { ["x"] = -0.5, ["y"] = 1 } },
                new InputStep { Kind = InputStepKind.Gamepad, Control = "rightTrigger", Value = 0.75 },
                new InputStep { Kind = InputStepKind.Gamepad, Control = "buttonSouth" },
                new InputStep { Kind = InputStepKind.Gamepad, Control = "a" });

            Assert.That(outcome.Error, Is.Null);
            Assert.That(probe.stick, Is.EqualTo(new Vector2(-0.5f, 1)));
            Assert.That(probe.trigger, Is.EqualTo(0.75f).Within(0.01f));
            Assert.That(probe.southPresses, Is.EqualTo(2));
            Assert.That(VirtualDevices.IsAnythingHeld, Is.False);
            Assert.That(InputSystem.devices.OfType<Touchscreen>(), Is.Empty, "Only the devices that are needed are added.");
            Assert.That(InputSystem.devices.OfType<Keyboard>().Where(VirtualDevices.IsOurs), Is.Empty);
        }

        // ----- targets -----

        [UnityTest]
        public IEnumerator Click_on_a_target_reaches_the_button_of_the_UI_and_an_object_of_the_scene()
        {
            CanvasWithEvents();
            var button = new GameObject("Button", typeof(RectTransform), typeof(Image), typeof(Button));
            button.transform.SetParent(GameObject.Find("Canvas").transform, false);
            ((RectTransform)button.transform).anchoredPosition = new Vector2(80, -60);
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.transform.position = new Vector3(-2, 1, 0);
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var clicks = 0;
            GameObject.Find("Button").GetComponent<Button>().onClick.AddListener(() => clicks++);
            var probe = Probe();
            var outcome = new Outcome();

            yield return Play(
                outcome,
                new InputStep { Kind = InputStepKind.MouseClick, Target = "/Canvas/Button" },
                new InputStep { Kind = InputStepKind.MouseClick, Target = "/Cube" });

            Assert.That(outcome.Error, Is.Null);
            Assert.That(outcome.Input.Completed, Is.True, outcome.Input.Stopped);
            Assert.That(clicks, Is.EqualTo(1));
            var size = Handles.GetMainGameViewSize();
            Assert.That(Vector2.Distance(size, probe.screen), Is.LessThan(1.5f), "The screen of the tool is the screen of the game.");
            var first = outcome.Input.Steps[0];
            Assert.That((first.X.Value, first.Y.Value), Is.EqualTo((size.x / 2 + 80, size.y / 2 - 60)));
            var second = new Vector2(outcome.Input.Steps[1].X.Value, outcome.Input.Steps[1].Y.Value);
            var ray = Camera.main.ScreenPointToRay(second);
            Assert.That(Physics.Raycast(ray, out var hit) ? hit.collider.name : null, Is.EqualTo("Cube"));
            Assert.That(probe.mouse.Count, Is.EqualTo(4));
        }

        [UnityTest]
        public IEnumerator Target_that_the_player_does_not_see_is_refused_before_anything_is_played()
        {
            var far = GameObject.CreatePrimitive(PrimitiveType.Cube);
            far.name = "Far";
            far.transform.position = new Vector3(500, 0, 0);
            var behind = GameObject.CreatePrimitive(PrimitiveType.Cube);
            behind.name = "Behind";
            behind.transform.position = new Vector3(0, 0, -50);
            new GameObject("Off").SetActive(false);
            yield return new EnterPlayMode(false);
            yield return Updates(3);

            var cases = new Dictionary<string, string> { ["/Far"] = "not on the screen", ["/Behind"] = "not in view", ["/Off"] = "not active" };
            foreach (var expected in cases)
            {
                var error = Refused(new InputStep { Kind = InputStepKind.MouseClick, Target = expected.Key });
                Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
                Assert.That(error.Message, Does.Contain(expected.Value).And.StartWith("Step 1 (mouseClick)"));
            }

            Assert.That(Refused(new InputStep { Kind = InputStepKind.MouseClick, Target = "/Nowhere" }).Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            var size = Handles.GetMainGameViewSize();
            var outside = Refused(Key("W"), new InputStep { Kind = InputStepKind.MouseMove, X = size.x, Y = 1 });
            Assert.That(outside.Message, Does.StartWith("Step 2 (mouseMove)").And.Contain($"{Mathf.RoundToInt(size.x)}x{Mathf.RoundToInt(size.y)} pixels"));
            Assert.That(InputTakeover.Active, Is.False);
            Assert.That(InputSystem.devices.Where(VirtualDevices.IsOurs), Is.Empty);
        }

        [UnityTest]
        public IEnumerator Step_that_cannot_be_played_stops_the_scenario_and_tells_what_was_played()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            var outcome = new Outcome();

            yield return Play(outcome, Key("W"), new InputStep { Kind = InputStepKind.MouseClick, Target = "/Menu" }, Key("W"));

            Assert.That(outcome.Error, Is.Null, "It is an answer and not a failure: the first step has changed the game.");
            Assert.That(outcome.Input.Completed, Is.False);
            Assert.That(outcome.Input.Stopped, Does.StartWith("Step 2 (mouseClick) of 3").And.Contain("/Menu"));
            Assert.That(outcome.Input.Steps.Select(s => s.EndFrame != null), Is.EqualTo(new[] { true, false }));
            Assert.That(probe.presses, Is.EqualTo(1));
            Assert.That(InputTakeover.Active, Is.False);
            Assert.That(Settings(), Is.EqualTo(_settings));
        }

        // ----- the end of a scenario -----

        [UnityTest]
        public IEnumerator Device_that_the_game_removes_stops_the_scenario_and_the_rest_is_released()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            var context = Context();
            var pending = InputTools.SimulateInput(context, new[] { Touch(1, InputTouchPhase.Began, 10, 10), Key("W", 200) });
            yield return Updates(10);
            Assert.That(probe.presses, Is.EqualTo(1));
            InputSystem.RemoveDevice(InputSystem.devices.OfType<Keyboard>().Single(VirtualDevices.IsOurs));
            var outcome = new Outcome();

            yield return Complete(pending, context, outcome);

            Assert.That(outcome.Input.Completed, Is.False);
            Assert.That(outcome.Input.Stopped, Does.Contain("AIBridgeKeyboard is gone"));
            yield return Updates(3);
            Assert.That(probe.touches, Is.EqualTo(new[] { "1:Began", "1:Canceled" }));
            Assert.That(Settings(), Is.EqualTo(_settings));
            var next = new Outcome();
            yield return Play(next, Key("W", 0));
            Assert.That(next.Input.Completed, Is.True, "A new keyboard is added.");
        }

        [UnityTest]
        public IEnumerator Cancelled_scenario_releases_the_key_at_once()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            probe.Listen("<Keyboard>/w");
            var context = Context();
            var pending = InputTools.SimulateInput(context, new[] { Key("W", 60000) });
            yield return Updates(10);
            Assert.That((probe.presses, probe.releases), Is.EqualTo((1, 0)));

            new SimulateInputCompletion().Cancel((JObject)ToolJson.ToToken(pending.Completion.State));
            var held = probe.heldFrames;
            yield return Updates(5);

            Assert.That(probe.heldFrames, Is.EqualTo(held), "No frame after the cancel sees the key.");
            Assert.That(probe.actionCancels, Is.EqualTo(1));
            Assert.That(VirtualDevices.IsAnythingHeld, Is.False);
            Assert.That(InputScenario.Current, Is.Null);
            Assert.That(Settings(), Is.EqualTo(_settings));
            Assert.That(InputSystem.devices.Where(VirtualDevices.IsOurs).Count(), Is.EqualTo(2), "The devices stay until the game ends.");
        }

        [UnityTest]
        public IEnumerator Cancelled_scenario_releases_the_key_also_with_input_in_fixed_update()
        {
            yield return new EnterPlayMode(false);
            InputSystem.settings.updateMode = InputSettings.UpdateMode.ProcessEventsInFixedUpdate;
            yield return Updates(3);
            var probe = Probe();
            probe.Listen("<Keyboard>/w");
            var context = Context();
            var pending = InputTools.SimulateInput(context, new[] { Key("W", 60000) });
            var until = Time.realtimeSinceStartupAsDouble + 5;
            while (probe.actionStarts == 0 && Time.realtimeSinceStartupAsDouble < until)
            {
                yield return null;
            }

            Assert.That((probe.actionStarts, probe.actionCancels), Is.EqualTo((1, 0)));

            new SimulateInputCompletion().Cancel((JObject)ToolJson.ToToken(pending.Completion.State));

            Assert.That(probe.actionCancels, Is.EqualTo(1));
            Assert.That(InputSystem.settings.updateMode, Is.EqualTo(InputSettings.UpdateMode.ProcessEventsInFixedUpdate));
        }

        [UnityTest]
        public IEnumerator Finger_that_is_left_down_is_lifted_at_the_end()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            var outcome = new Outcome();

            yield return Play(outcome, Touch(1, InputTouchPhase.Began, 10, 10));
            yield return Updates(3);

            Assert.That(outcome.Input.Completed, Is.True);
            Assert.That(probe.touches, Is.EqualTo(new[] { "1:Began", "1:Canceled" }));
        }

        [UnityTest]
        public IEnumerator Paused_game_takes_no_input_and_a_pause_stops_the_scenario()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            probe.Listen("<Keyboard>/w");
            PlayControlTools.PauseGame();
            var refused = Assert.Throws<ToolException>(() => InputTools.SimulateInput(Context(), new[] { Key("W") }));
            Assert.That(refused.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(refused.Hint, Does.Contain("resume_game"));
            PlayControlTools.ResumeGame();
            yield return Updates(3);

            var context = Context();
            var outcome = new Outcome();
            var pending = InputTools.SimulateInput(context, new[] { Key("W", 60000) });
            yield return Updates(10);
            Assert.That(probe.presses, Is.EqualTo(1));
            PlayControlTools.PauseGame();
            yield return Complete(pending, context, outcome);

            var error = (ToolException)outcome.Error;
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(error.Message, Does.Contain("paused").And.Contain("Step 1 (key) of 1"));
            Assert.That(Settings(), Is.EqualTo(_settings), "The input is given back at once.");
            var held = probe.heldFrames;
            PlayControlTools.ResumeGame();
            yield return Updates(5);
            Assert.That(probe.heldFrames, Is.EqualTo(held), "The game goes on with the key up.");
            Assert.That(probe.actionCancels, Is.EqualTo(1));
        }

        [UnityTest]
        public IEnumerator Paused_game_that_is_stepped_has_the_key_up_in_every_frame()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            probe.Listen("<Keyboard>/w");
            var context = Context();
            var outcome = new Outcome();
            var pending = InputTools.SimulateInput(context, new[] { Key("W", 60000) });
            yield return Updates(10);
            PlayControlTools.PauseGame();
            yield return Complete(pending, context, outcome);
            var held = probe.heldFrames;
            Assert.That((probe.actionStarts, probe.actionCancels), Is.EqualTo((1, 1)), "Released in the pause: a stepped frame gets no input.");
            Assert.That(VirtualDevices.IsAnythingHeld, Is.False);

            context = Context();
            var steps = new Outcome();
            yield return Complete(PlayControlTools.StepFrames(context, 3), context, steps);

            Assert.That(((GameClock)steps.Result.Data).Stepped, Is.EqualTo(3));
            Assert.That(probe.heldFrames, Is.EqualTo(held));
            PlayControlTools.ResumeGame();
            yield return Updates(5);
            Assert.That((probe.heldFrames, probe.actionStarts, probe.actionCancels), Is.EqualTo((held, 1, 1)));
            var after = new Outcome();
            yield return Play(after, Key("W", 0));
            Assert.That((after.Input.Completed, probe.actionStarts, probe.actionCancels), Is.EqualTo((true, 2, 2)), "And input goes on as before.");
        }

        [UnityTest]
        public IEnumerator Stepping_in_the_middle_of_a_scenario_lets_go_before_the_first_step()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            probe.Listen("<Keyboard>/w");
            var context = Context();
            var outcome = new Outcome();
            var pending = InputTools.SimulateInput(context, new[] { Key("W", 60000) });
            yield return Updates(10);

            PlayControlTools.StepFrames(Context(), 1);

            Assert.That((probe.actionStarts, probe.actionCancels), Is.EqualTo((1, 1)));
            yield return Complete(pending, context, outcome);
            Assert.That(outcome.Error.Message, Does.Contain("paused").And.Contain("Step 1 (key) of 1"));
        }

        [UnityTest]
        public IEnumerator Touchscreen_goes_with_its_scenario_and_is_the_same_one_in_the_next()
        {
            yield return new EnterPlayMode(false);
            InputTakeover.IsReal = device => device.name.StartsWith("Real");
            Add<Mouse>("RealMouse");
            yield return Updates(3);
            var probe = Probe();
            var added = new List<InputDevice>();
            void Note(InputDevice device, InputDeviceChange change)
            {
                if (device is Touchscreen && change == InputDeviceChange.Added)
                {
                    added.Add(device);
                }
            }

            InputSystem.onDeviceChange += Note;
            try
            {
                var tap = new InputStep { Kind = InputStepKind.Touch, X = 10, Y = 10 };
                yield return Play(new Outcome(), tap);
                yield return Updates(10);
                Assert.That(Touchscreen.current, Is.Null, "A game that asks for it first looks at the mouse again.");
                // Beside the one of the test there may be that of the machine.
                Assert.That(Pointer.current, Is.InstanceOf<Mouse>());

                yield return Play(new Outcome(), tap);
                var pending = InputTools.SimulateInput(Context(), new[] { Key("W", 0) });
                Assert.That(Touchscreen.current, Is.Null, "It does not wait for the frames when the next scenario has no touch.");
                yield return Updates(10);

                Assert.That(added.Count, Is.EqualTo(2));
                Assert.That(added[1], Is.SameAs(added[0]), "A player of the game that was paired with it gets it back.");
                Assert.That(probe.touches, Is.EqualTo(new[] { "1:Began", "1:Ended", "2:Began", "2:Ended" }).Or.EqualTo(new[] { "1:Began", "1:Ended", "1:Began", "1:Ended" }));
            }
            finally
            {
                InputSystem.onDeviceChange -= Note;
            }
        }

        [UnityTest]
        public IEnumerator Game_goes_on_without_the_focus_after_a_scenario()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            Application.runInBackground = false;
            var outcome = new Outcome();

            yield return Play(outcome, Key("W", 0));

            Assert.That(outcome.Input.Completed, Is.True);
            Assert.That(InputTakeover.Active, Is.False);
            Assert.That(Application.runInBackground, Is.True, "The next tool would wait for frames that do not come.");
        }

        [UnityTest]
        public IEnumerator Big_answer_keeps_the_outcome_and_the_errors_and_shortens_what_was_watched()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var probe = Probe();
            probe.noisy = true;
            LogAssert.ignoreFailingMessages = true;
            EditorApplication.pauseStateChanged += GoOn;
            var outcome = new Outcome();

            yield return Play(outcome, new[] { Key("W", 1500) }, Enumerable.Repeat(Watch("noise"), 9).Append(Watch("presses")).ToArray());
            probe.noisy = false;
            EditorApplication.pauseStateChanged -= GoOn;
            LogAssert.ignoreFailingMessages = false;

            var input = outcome.Input;
            var text = ToolJson.ToToken(input).ToString(Newtonsoft.Json.Formatting.None);
            Assert.That(text.Length, Is.LessThan(40000), "The server cuts longer answers.");
            Assert.That(text.IndexOf("\"errors\""), Is.LessThan(text.IndexOf("\"steps\"")));
            Assert.That(text.IndexOf("\"frame\""), Is.LessThan(text.IndexOf("\"errors\"")));
            Assert.That(text.IndexOf("\"watch\""), Is.GreaterThan(text.IndexOf("\"note\"")).And.GreaterThan(text.IndexOf("\"steps\"")));
            Assert.That(input.Errors.Count, Is.EqualTo(20));
            Assert.That(input.Errors[0].Message.Length, Is.EqualTo(403));
            Assert.That(input.Watch.Count, Is.EqualTo(10));
            Assert.That(input.Watch[0].MoreChanges, Is.GreaterThan(0));
            Assert.That((int)input.Watch[0].Last.Value["length"], Is.GreaterThan(2000));
            Assert.That(((string)input.Watch[0].Last.Value["beginning"]).Length, Is.EqualTo(1000));
            Assert.That(input.Watch[9].Changes.Select(c => (int)c.Value), Is.EqualTo(new[] { 0, 1 }), "A short one has room.");
            Assert.That(input.Watch[9].MoreChanges, Is.Null);
        }

        [UnityTest]
        public IEnumerator Long_text_gets_the_time_that_its_frames_take()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var text = new InputStep { Kind = InputStepKind.Text, Text = new string('a', 480) };

            var pending = InputTools.SimulateInput(Context(), Enumerable.Repeat(text, 30).ToArray());

            // 14400 frames are 240 s at 60 frames per second, and the game may be half as fast.
            Assert.That(pending.Completion.Timeout.TotalSeconds, Is.EqualTo(540));
            Assert.That(InputScenario.Current.PlannedMs, Is.EqualTo(240000));
        }

        [UnityTest]
        public IEnumerator Second_scenario_is_refused_and_names_the_first()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var first = Context();
            var outcome = new Outcome();
            var pending = InputTools.SimulateInput(first, new[] { Key("W", 200) });

            var second = Refused(Key("W"));
            yield return Complete(pending, first, outcome);

            Assert.That(second.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(second.Message, Does.Contain(first.RequestId));
            Assert.That(outcome.Input.Completed, Is.True, "The first one is not disturbed.");
            var third = new Outcome();
            yield return Play(third, Key("W", 0));
            Assert.That(third.Input.Completed, Is.True);
        }

        [UnityTest]
        public IEnumerator Scenario_that_nobody_asks_about_ends_by_itself()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var first = Context();
            var pending = InputTools.SimulateInput(first, new[] { Key("W", 0) });

            yield return Updates(20);

            Assert.That(InputTakeover.Active, Is.False);
            var second = new Outcome();
            yield return Play(second, Key("W", 0));
            Assert.That(second.Input.Completed, Is.True);
            var late = new Outcome();
            yield return Complete(pending, first, late);
            Assert.That(late.Input.Completed, Is.True, "Its result waits for the tool also when the next one was played.");
        }

        [UnityTest]
        public IEnumerator Game_that_ends_takes_the_devices_and_the_settings_with_it()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var run = Application.runInBackground;
            var context = Context();
            var pending = InputTools.SimulateInput(context, new[] { Key("W", 60000) });
            yield return Updates(5);
            Assert.That(Application.runInBackground, Is.True);
            Assert.That(Settings(), Is.Not.EqualTo(_settings));

            yield return new ExitPlayMode();

            var outcome = new Outcome();
            yield return Complete(pending, context, outcome);
            Assert.That(((ToolException)outcome.Error).Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(Settings(), Is.EqualTo(_settings));
            Assert.That(Application.runInBackground, Is.EqualTo(run));
            Assert.That(InputSystem.devices.Where(d => d.name.StartsWith("AIBridge")), Is.Empty);
            Assert.That(InputTakeover.Active, Is.False);
        }

        // ----- taking the input over -----

        [UnityTest]
        public IEnumerator Real_devices_are_off_meanwhile_and_come_back_as_they_were()
        {
            yield return new EnterPlayMode(false);
            InputTakeover.IsReal = device => device.name.StartsWith("Real");
            var mouse = Add<Mouse>("RealMouse");
            var keyboard = Add<Keyboard>("RealKeyboard");
            var own = Add<Gamepad>("OnScreenPad");
            // Switched off by the game itself.
            InputSystem.DisableDevice(keyboard);
            yield return Updates(3);
            var context = Context();
            var pending = InputTools.SimulateInput(context, new[] { Key("W", 200) });
            yield return Updates(3);

            Assert.That((IsOn(mouse), IsOn(keyboard), IsOn(own)), Is.EqualTo((false, false, true)), "A device that the game has made stays on.");
            var plugged = Add<Mouse>("RealSecondMouse");
            Assert.That(IsOn(plugged), Is.False, "Also one that comes meanwhile.");

            var outcome = new Outcome();
            yield return Complete(pending, context, outcome);

            Assert.That(outcome.Input.Completed, Is.True);
            Assert.That((IsOn(mouse), IsOn(plugged), IsOn(keyboard)), Is.EqualTo((true, true, false)), "What the game has switched off stays off.");
        }

        [UnityTest]
        public IEnumerator What_a_lost_domain_took_is_given_back_from_the_session_state()
        {
            yield return new EnterPlayMode(false);
            InputTakeover.IsReal = device => device.name.StartsWith("Real");
            var mouse = Add<Mouse>("RealMouse");
            yield return Updates(3);
            InputTakeover.Begin("lost");
            VirtualDevices.Require(true, false, false);
            Assert.That(IsOn(mouse), Is.False);

            // What the next domain does when it starts: nobody has stopped the scenario.
            InputSystemBackend.GiveBack("test");

            Assert.That(Settings(), Is.EqualTo(_settings));
            Assert.That(IsOn(mouse), Is.True);
            Assert.That(InputSystem.devices.Where(d => d.name.StartsWith("AIBridge")), Is.Empty);
            Assert.That(Mouse.current, Is.Not.Null, "A real mouse is the current one again: that of the test or that of the machine.");
        }

        [UnityTest]
        public IEnumerator Setting_that_the_game_changes_meanwhile_is_left_to_it()
        {
            yield return new EnterPlayMode(false);
            InputTakeover.Begin("r");
            InputSystem.settings.backgroundBehavior = InputSettings.BackgroundBehavior.ResetAndDisableAllDevices;

            InputTakeover.End("test");

            Assert.That(InputSystem.settings.backgroundBehavior, Is.EqualTo(InputSettings.BackgroundBehavior.ResetAndDisableAllDevices));
        }

        [UnityTest]
        public IEnumerator Work_with_focus_lets_the_input_in_meanwhile_and_leaves_the_settings_as_they_were()
        {
            yield return new EnterPlayMode(false);
            var settings = InputSystem.settings;
            var (background, gameView, run) = (settings.backgroundBehavior, settings.editorInputBehaviorInPlayMode, Application.runInBackground);
            try
            {
                // The strictest settings that a project can have: nothing reaches a game that has no focus.
                settings.backgroundBehavior = InputSettings.BackgroundBehavior.ResetAndDisableNonBackgroundDevices;
                settings.editorInputBehaviorInPlayMode = InputSettings.EditorInputBehaviorInPlayMode.PointersAndKeyboardsRespectGameViewFocus;
                Application.runInBackground = false;
                var strict = Seen();
                (InputSettings.BackgroundBehavior, InputSettings.EditorInputBehaviorInPlayMode, bool) inside = default;
                InputTakeover.WithFocus(() => inside = Seen());
                var after = Seen();
                var thrown = Assert.Throws<InvalidOperationException>(() => InputTakeover.WithFocus(() => throw new InvalidOperationException("action")));
                var afterThrow = Seen();

                Assert.That(inside, Is.EqualTo((InputSettings.BackgroundBehavior.IgnoreFocus, InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView, true)));
                Assert.That(after, Is.EqualTo(strict), "What the user's project says is back.");
                Assert.That(thrown.Message, Is.EqualTo("action"), "The error of the action is not hidden.");
                Assert.That(afterThrow, Is.EqualTo(strict), "Also after an error.");
            }
            finally
            {
                settings.backgroundBehavior = background;
                settings.editorInputBehaviorInPlayMode = gameView;
                Application.runInBackground = run;
            }
        }

        [UnityTest]
        public IEnumerator Input_that_is_sent_with_focus_arrives_also_under_the_strictest_settings()
        {
            yield return new EnterPlayMode(false);
            var keyboard = Add<Keyboard>("RealKeyboard");
            yield return Updates(3);
            var settings = InputSystem.settings;
            var (background, gameView, run) = (settings.backgroundBehavior, settings.editorInputBehaviorInPlayMode, Application.runInBackground);
            try
            {
                settings.backgroundBehavior = InputSettings.BackgroundBehavior.ResetAndDisableNonBackgroundDevices;
                settings.editorInputBehaviorInPlayMode = InputSettings.EditorInputBehaviorInPlayMode.PointersAndKeyboardsRespectGameViewFocus;
                Application.runInBackground = false;
                var pressed = false;

                InputTakeover.WithFocus(() =>
                {
                    InputSystem.QueueStateEvent(keyboard, new UnityEngine.InputSystem.LowLevel.KeyboardState(UnityEngine.InputSystem.Key.W));
                    InputSystem.Update();
                    pressed = keyboard.wKey.isPressed;
                });

                Assert.That(pressed, Is.True, "The key is down in the same update.");
            }
            finally
            {
                settings.backgroundBehavior = background;
                settings.editorInputBehaviorInPlayMode = gameView;
                Application.runInBackground = run;
            }
        }

        [UnityTest]
        public IEnumerator Game_that_does_not_update_the_input_is_told_about()
        {
            yield return new EnterPlayMode(false);
            InputSystem.settings.updateMode = InputSettings.UpdateMode.ProcessEventsInFixedUpdate;
            yield return Updates(3);
            Time.timeScale = 0;
            var outcome = new Outcome();

            yield return Play(outcome, Key("W"));

            Assert.That(outcome.Input.Completed, Is.False);
            Assert.That(outcome.Input.Stopped, Does.Contain("not taken the input").And.Contain("ProcessEventsInFixedUpdate"));
            Assert.That(VirtualDevices.IsAnythingHeld, Is.False);
        }

        // ----- what is seen meanwhile -----

        [UnityTest]
        public IEnumerator Errors_of_the_game_are_in_the_answer_but_not_those_before()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            Probe().failOnE = true;
            // Expect would want the error in the same frame.
            LogAssert.ignoreFailingMessages = true;
            // Error Pause of the Console may be on: it is a setting of the user.
            EditorApplication.pauseStateChanged += GoOn;
            Debug.LogError("Old trouble.");
            yield return Updates(3);
            var outcome = new Outcome();

            yield return Play(outcome, Key("E"));
            EditorApplication.pauseStateChanged -= GoOn;
            LogAssert.ignoreFailingMessages = false;

            Assert.That(outcome.Input.Completed, Is.True);
            Assert.That(outcome.Input.Errors.Select(e => e.Message), Is.EqualTo(new[] { "The game does not like this key." }));
        }

        [UnityTest]
        public IEnumerator Pictures_are_in_one_grid_that_shows_the_beginning_and_the_end()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var outcome = new Outcome();
            var context = Context();

            var pending = InputTools.SimulateInput(context, new[] { Key("W", 400) }, null, 100, 600);
            yield return Complete(pending, context, outcome);

            var input = outcome.Input;
            Assert.That(outcome.Result.Png, Is.Not.Null);
            Assert.That(input.Screenshots.Count, Is.EqualTo(5));
            Assert.That(input.Screenshots[0].Frame, Is.LessThan(input.Steps[0].StartFrame));
            Assert.That(input.Screenshots[4].Frame, Is.EqualTo(input.Frame));
            Assert.That(input.Screenshots[1].ElapsedMs, Is.InRange(80, 250));

            var second = new Outcome();
            context = Context();
            pending = InputTools.SimulateInput(context, new[] { Key("W", 1600) }, null, 50, 600);
            yield return Complete(pending, context, second);

            Assert.That(second.Input.Screenshots.Count, Is.EqualTo(9));
            Assert.That(second.Input.Note, Does.Contain("200 ms apart and not 50"));
        }

        [UnityTest]
        public IEnumerator Wrong_arguments_are_refused_before_the_input_is_taken()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var steps = new[] { Key("W") };

            Assert.That(Refused(Key("Wolf")).Message, Does.Contain("Step 1 (key)").And.Contain("'Wolf'"));
            Assert.That(Refused(new InputStep { Kind = InputStepKind.Gamepad, Control = "wheel" }).Hint, Does.Contain("leftStick"));
            Assert.That(
                Assert.Throws<ToolException>(() => InputTools.SimulateInput(Context(), steps, null, 10)).Message, Does.Contain("screenshotEvery"));
            Assert.That(
                Assert.Throws<ToolException>(() => InputTools.SimulateInput(Context(), steps, new[] { Watch("nothing") })).Code,
                Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(
                Assert.Throws<ToolException>(() => InputTools.SimulateInput(Context(), steps, new RuntimeWatch[11])).Message, Does.Contain("10"));
            Assert.That(InputScenario.Current, Is.Null);
            Assert.That(InputTakeover.Active, Is.False);
        }

        [UnityTest]
        public IEnumerator Project_without_a_backend_or_with_the_old_input_is_told_what_to_do()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);

            InputBackends.Register(null);
            var without = Refused(Key("W"));
            var recordWithout = Assert.Throws<ToolException>(() => RecordingTools.StartInputRecording(Context(), "lap"));
            var stopWithout = Assert.Throws<ToolException>(() => RecordingTools.StopInputRecording());
            InputBackends.Register(new OldInput());
            var old = Refused(Key("W"));
            var recordOld = Assert.Throws<ToolException>(() => RecordingTools.StartInputRecording(Context(), "lap"));

            Assert.That((without.Code, old.Code), Is.EqualTo((ToolErrorCodes.InputBackendUnsupported, ToolErrorCodes.InputBackendUnsupported)));
            Assert.That(
                new[] { recordWithout, stopWithout, recordOld }.Select(e => e.Code),
                Is.All.EqualTo(ToolErrorCodes.InputBackendUnsupported));
            Assert.That(recordWithout.Message, Does.Contain("cannot be recorded"));
            Assert.That(InputBackends.Recording, Is.Null);
            Assert.That(without.Message, Does.Contain("no Input System"));
            Assert.That(old.Message, Does.Contain("old input only"));
            Assert.That(old.Hint, Does.Contain("com.unity.inputsystem").And.Contain("Active Input Handling"));
        }

        [UnityTest]
        public IEnumerator Player_input_of_the_game_takes_the_virtual_keyboard_for_its_own()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var actions = ScriptableObject.CreateInstance<InputActionAsset>();
            var map = actions.AddActionMap("Player");
            var jump = map.AddAction("Jump", InputActionType.Button);
            jump.AddBinding("<Keyboard>/space", groups: "Desk");
            actions.AddControlScheme("Desk").WithRequiredDevice("<Keyboard>").WithRequiredDevice("<Mouse>");
            var holder = new GameObject("Player");
            holder.SetActive(false);
            var player = holder.AddComponent<PlayerInput>();
            player.actions = actions;
            player.defaultActionMap = "Player";
            player.notificationBehavior = PlayerNotifications.InvokeCSharpEvents;
            holder.SetActive(true);
            var jumps = 0;
            player.onActionTriggered += c => jumps += c.performed ? 1 : 0;
            var outcome = new Outcome();

            yield return Play(outcome, Key("Space"), Key("Space"));

            Assert.That(outcome.Input.Completed, Is.True);
            Assert.That(player.currentControlScheme, Is.EqualTo("Desk"));
            Assert.That(jumps, Is.EqualTo(2));
        }

        // ----- the recording of a scenario -----

        [UnityTest]
        public IEnumerator Scenario_that_is_played_to_its_end_is_kept_under_the_name()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var outcome = new Outcome();
            var before = DateTime.UtcNow;
            var steps = new[]
            {
                Key("W", 120),
                new InputStep { Kind = InputStepKind.Wait, DurationMs = 30 },
                new InputStep { Kind = InputStepKind.MouseClick, X = 31, Y = 41, Button = InputMouseButton.Right },
                new InputStep { Kind = InputStepKind.Text, Text = "2020-01-02T03:04:05" }
            };

            yield return Save(outcome, "jump", steps);

            Assert.That((outcome.Input.Completed, outcome.Input.SavedAs, outcome.Input.Note), Is.EqualTo((true, "jump", (string)null)));
            var meta = InputRecordings.Require("jump");
            Assert.That((meta.Kind, meta.State, meta.Scene), Is.EqualTo((RecordingMeta.Steps, RecordingMeta.Done, InputRecordings.CurrentScene())));
            Assert.That((meta.Screen.W, meta.Screen.H), Is.EqualTo(((int)ScreenPoints.Size.x, (int)ScreenPoints.Size.y)));
            Assert.That(meta.Seconds, Is.InRange(0.15, 30));
            Assert.That(meta.Created, Is.InRange(before, DateTime.UtcNow));
            Assert.That(meta.UnityVersion, Is.EqualTo(Application.unityVersion));
            Assert.That(meta.Devices, Is.EqualTo(new[] { "Keyboard", "Mouse" }));
            var json = File.ReadAllText(Path.Combine(InputRecordings.FolderOf("jump"), InputRecordings.StepsFile));
            var kept = (InputStep[])ToolJson.FromToken(
                JsonConvert.DeserializeObject<JArray>(json, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None }),
                typeof(InputStep[]));
            Assert.That(JToken.DeepEquals(ToolJson.ToToken(kept), ToolJson.ToToken(steps)), Is.True, json);
        }

        [UnityTest]
        public IEnumerator Name_that_cannot_be_taken_is_refused_before_any_input()
        {
            InputRecordings.Save("jump", new RecordingMeta { Kind = RecordingMeta.Steps, State = RecordingMeta.Done, Seconds = 7 });
            yield return new EnterPlayMode(false);
            yield return Updates(3);

            var taken = Assert.Throws<ToolException>(() => InputTools.SimulateInput(Context(), new[] { Key("W") }, saveAs: "jump"));
            var bad = Assert.Throws<ToolException>(() => InputTools.SimulateInput(Context(), new[] { Key("W") }, saveAs: "my jump"));
            var empty = Assert.Throws<ToolException>(() => InputTools.SimulateInput(Context(), new[] { Key("W") }, saveAs: ""));
            yield return Updates(5);

            Assert.That(new[] { taken.Code, bad.Code, empty.Code }, Is.All.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(taken.Message, Does.Contain("already"));
            Assert.That(InputTakeover.Active, Is.False);
            Assert.That(InputScenario.Current, Is.Null);
            Assert.That(Probe().presses, Is.Zero);
            Assert.That(InputRecordings.Require("jump").Seconds, Is.EqualTo(7), "The old one is as it was.");
        }

        [UnityTest]
        public IEnumerator Scenario_that_fails_makes_no_recording()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var stopped = new Outcome();

            yield return Save(stopped, "half", Key("W"), new InputStep { Kind = InputStepKind.MouseClick, Target = "/Menu" });

            Assert.That((stopped.Input.Completed, stopped.Input.SavedAs), Is.EqualTo((false, (string)null)));
            Assert.That(stopped.Input.Note, Does.Contain("'half' was not saved"));

            // Stopped from outside: an error instead of an answer.
            var context = Context();
            var pending = InputTools.SimulateInput(context, new[] { Key("W", 2000) }, saveAs: "paused");
            yield return Updates(5);
            InputScenario.FailPaused();
            var failed = new Outcome();
            yield return Complete(pending, context, failed);

            Assert.That(failed.Error, Is.InstanceOf<ToolException>());
            Assert.That(InputRecordings.List(out var broken), Is.Empty);
            Assert.That(broken, Is.Empty);
        }

        [UnityTest]
        public IEnumerator Name_that_was_taken_meanwhile_is_not_written_over()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var context = Context();
            var pending = InputTools.SimulateInput(context, new[] { Key("W", 0) }, saveAs: "jump");
            InputRecordings.Save("jump", new RecordingMeta { Kind = RecordingMeta.Steps, State = RecordingMeta.Done, Seconds = 7 });
            var outcome = new Outcome();

            yield return Complete(pending, context, outcome);

            Assert.That((outcome.Input.Completed, outcome.Input.SavedAs), Is.EqualTo((true, (string)null)));
            Assert.That(outcome.Input.Note, Does.Contain("was not saved").And.Contain("already"));
            Assert.That(InputRecordings.Require("jump").Seconds, Is.EqualTo(7));
        }

        [UnityTest]
        public IEnumerator Recording_that_cannot_be_written_leaves_the_outcome_of_the_scenario()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var folder = Path.Combine(_root, "Library", "UnityAiBridge");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "Recordings"), "a file where the folder goes");
            var outcome = new Outcome();

            yield return Save(outcome, "jump", Key("W"));

            Assert.That((outcome.Input.Completed, outcome.Input.SavedAs), Is.EqualTo((true, (string)null)));
            Assert.That(outcome.Input.Note, Does.Contain("'jump' was not saved"));
            Assert.That(Probe().presses, Is.EqualTo(1));
        }

        // ----- the rest -----

        private static void GoOn(PauseState state)
        {
            EditorApplication.isPaused = false;
        }

        private sealed class OldInput : IInputBackend
        {
            public string WhyUnavailable => "The project is set to the old input only.";

            public IInputRecorder Recorder => throw new InvalidOperationException();

            public IInputPlayback Prepare(IReadOnlyList<InputStep> steps, Func<InputPoint, Vector2> locate, string id)
            {
                throw new InvalidOperationException();
            }

            public IEventReplay PrepareReplay(string name, RecordingMeta meta, double speed, string id)
            {
                throw new InvalidOperationException();
            }
        }

        private static string Settings()
        {
            var settings = InputSystem.settings;
            return $"{settings.backgroundBehavior} {settings.editorInputBehaviorInPlayMode} {settings.updateMode}";
        }

        private static (InputSettings.BackgroundBehavior, InputSettings.EditorInputBehaviorInPlayMode, bool) Seen()
        {
            var settings = InputSystem.settings;
            return (settings.backgroundBehavior, settings.editorInputBehaviorInPlayMode, Application.runInBackground);
        }

        private static bool IsOn(InputDevice device)
        {
            // Off without the focus is the normal state of a pointer in batchmode.
            return device.enabled || InputTakeover.IsOffWithoutFocus(device);
        }

        private T Add<T>(string name)
            where T : InputDevice
        {
            var device = InputSystem.AddDevice<T>(name);
            _added.Add(device);
            return device;
        }

        private static InputProbe Probe()
        {
            return GameObject.Find("Probe").GetComponent<InputProbe>();
        }

        private static InputStep Key(string key, int? durationMs = null)
        {
            return new InputStep { Kind = InputStepKind.Key, Key = key, DurationMs = durationMs };
        }

        private static InputStep Touch(int id, InputTouchPhase phase, float x, float y)
        {
            return new InputStep { Kind = InputStepKind.Touch, Id = id, Phase = phase, X = x, Y = y };
        }

        private static RuntimeWatch Watch(string member)
        {
            return new RuntimeWatch { Target = "/Probe", Component = "InputProbe", Member = member };
        }

        private static Canvas CanvasWithEvents()
        {
            var canvas = new GameObject("Canvas").AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.gameObject.AddComponent<GraphicRaycaster>();
            new GameObject("Events", typeof(EventSystem), typeof(InputSystemUIInputModule));
            return canvas;
        }

        private static void Field()
        {
            var canvas = CanvasWithEvents();
            var field = new GameObject("Field", typeof(RectTransform), typeof(Image), typeof(InputField));
            field.transform.SetParent(canvas.transform, false);
            var text = new GameObject("Text", typeof(RectTransform), typeof(Text));
            text.transform.SetParent(field.transform, false);
            field.GetComponent<InputField>().textComponent = text.GetComponent<Text>();
        }

        private ToolException Refused(params InputStep[] steps)
        {
            return Assert.Throws<ToolException>(() => InputTools.SimulateInput(Context(), steps));
        }

        private IEnumerator Play(Outcome outcome, params InputStep[] steps)
        {
            return Play(outcome, steps, null);
        }

        private IEnumerator Play(Outcome outcome, InputStep[] steps, RuntimeWatch[] watch)
        {
            var context = Context();
            return Complete(InputTools.SimulateInput(context, steps, watch), context, outcome);
        }

        private IEnumerator Save(Outcome outcome, string name, params InputStep[] steps)
        {
            var context = Context();
            return Complete(InputTools.SimulateInput(context, steps, saveAs: name), context, outcome);
        }

        private ToolContext Context()
        {
            return new ToolContext(
                "i" + ++_requests, _objects, null, new TypeResolver(), null, null, default, new MemberAccessor(_objects));
        }

        private static IEnumerator Updates(int count)
        {
            for (var i = 0; i < count; i++)
            {
                yield return null;
            }
        }

        private sealed class Outcome
        {
            public ToolResult Result;
            public Exception Error;

            public InputResult Input => Result != null ? (InputResult)Result.Data : throw new AssertionException("No result: " + Error);
        }

        // Does what the bridge does: asks the completion once per update of the editor until it has an answer.
        private static IEnumerator Complete(ToolResult pending, ToolContext context, Outcome outcome)
        {
            var completion = (IResumableCompletion)Activator.CreateInstance(pending.Completion.Type);
            var state = (JObject)ToolJson.ToToken(pending.Completion.State);
            var until = Time.realtimeSinceStartupAsDouble + 30;
            while (Time.realtimeSinceStartupAsDouble < until)
            {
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
    }
}
