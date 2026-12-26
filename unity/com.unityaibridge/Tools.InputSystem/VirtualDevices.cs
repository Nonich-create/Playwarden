#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using Pointer = UnityEngine.InputSystem.Pointer;
using TouchPhase = UnityEngine.InputSystem.TouchPhase;

namespace UnityAiBridge.Tools.InputBackend
{
    /// <summary>
    /// The keyboard, the mouse, the touchscreen and the gamepad of the bridge. They are added to the game when a scenario
    /// first needs them and stay until the game ends: a device that comes and goes would make games switch their controls.
    /// Only those that are needed: many games show other controls as soon as there is a touchscreen or a gamepad.
    /// The touchscreen goes with its scenario: many games look at the mouse only where there is no touchscreen, and would
    /// take no click after it, also none of the user.
    /// Main thread only.
    /// </summary>
    internal static class VirtualDevices
    {
        private const string SessionKey = "UnityAiBridge.input.devices";
        private const string Prefix = "AIBridge";

        // Lets the package work while the editor is paused. Public, but known by its name only.
        private const string WorkInPause = "RUN_PLAYER_UPDATES_IN_EDIT_MODE";

        // The game sees a finger that was lifted at the end in the next frame.
        private const int TouchscreenFrames = 2;

        private static readonly HashSet<Key> Keys = new HashSet<Key>();
        private static readonly Dictionary<int, Vector2> Touches = new Dictionary<int, Vector2>();

        // Of a layout of their own, by its name: for recorded events whose state has another format than that of the devices above.
        private static readonly Dictionary<string, InputDevice> Exact = new Dictionary<string, InputDevice>(StringComparer.Ordinal);
        private static Keyboard? _keyboard;
        private static Mouse? _mouse;
        private static Touchscreen? _touchscreen;
        private static Gamepad? _gamepad;
        private static MouseState _mouseState;
        private static GamepadState _gamepadState;
        private static bool _mousePlaced;

        // Where the last event that the virtual mouse has taken has put the pointer; recorded events move it past _mouseState.
        private static Vector2? _pointer;
        private static InputDevice? _awaited;
        private static double _queuedAt;
        private static int _touchscreenUntil = -1;

        /// <summary>Something was sent, and the game has not got it yet.</summary>
        public static bool IsWaiting => _awaited != null;

        /// <summary>For how many seconds of the clock.</summary>
        public static double WaitedSeconds => IsWaiting ? Time.realtimeSinceStartupAsDouble - _queuedAt : 0;

        public static Vector2 MousePosition => _mouseState.position;

        public static bool IsAnythingHeld =>
            Keys.Count > 0 || Touches.Count > 0 || _mouseState.buttons != 0 || !IsAtRest(_gamepadState);

        public static unsafe void Subscribe()
        {
            InputSystem.onEvent += (eventPtr, device) =>
            {
                if (device == _awaited)
                {
                    _awaited = null;
                }

                if (_mouse != null && device == _mouse && (eventPtr.IsA<StateEvent>() || eventPtr.IsA<DeltaStateEvent>())
                    && _mouse.position.ReadValueFromEvent(eventPtr, out var at))
                {
                    _pointer = at;
                }
            };
            // When the window of Unity comes to the front, the package asks every device for its state and resets those that do not
            // answer. That would let go of what a scenario holds.
            InputSystem.onDeviceCommand += (device, command) =>
                command->type == RequestSyncCommand.Type && IsOurs(device) ? InputDeviceCommand.GenericSuccess : (long?)null;
            EditorApplication.update += () =>
            {
                if (_touchscreenUntil >= 0 && Time.frameCount >= _touchscreenUntil)
                {
                    RemoveTouchscreen();
                }
            };
        }

        public static bool IsOurs(InputDevice device)
        {
            return device == _keyboard || device == _mouse || device == _touchscreen || device == _gamepad
                   || (device != null && Exact.ContainsValue(device));
        }

        /// <summary>The devices added by <see cref="Require"/>; null before.</summary>
        public static Keyboard? KeyboardDevice => _keyboard;

        public static Mouse? MouseDevice => _mouse;

        public static Gamepad? GamepadDevice => _gamepad;

        /// <summary>
        /// A device of the layout, for events that were recorded from a device of it: a gamepad of XInput has a state of its own,
        /// which the plain gamepad does not take. Stays until the game ends, like the others.
        /// </summary>
        /// <exception cref="ArgumentException">The layout cannot make a device.</exception>
        public static InputDevice RequireLayout(string layout)
        {
            Exact.TryGetValue(layout, out var device);
            return Exact[layout] = Ready(device, () => InputSystem.AddDevice(layout, Prefix + layout));
        }

        /// <summary>
        /// Puts every device of the bridge to rest at once, whatever was sent to it: recorded events leave keys and buttons down
        /// that nothing here knows of. The pointer stays where it is. Works also in a paused game: the reset does not wait for an update.
        /// </summary>
        public static void ResetAll(string reason)
        {
            _awaited = null;
            if (!EditorApplication.isPlaying)
            {
                // The devices go with the game.
                Forget();
                return;
            }

            var reset = new List<string>();
            foreach (var device in new InputDevice?[] { _keyboard, _mouse, _touchscreen, _gamepad }.Concat(Exact.Values))
            {
                if (device != null && device.added)
                {
                    InputSystem.ResetDevice(device);
                    reset.Add(device.name);
                }
            }

            // A reset keeps the position that it finds where the code of the editor looks, and the events went to the game: put it back.
            if (_mouse != null && _mouse.added && _pointer is { } pointer)
            {
                InputState.Change(_mouse.position, pointer);
                _mouseState.position = pointer;
            }

            Forget();
            ToolLog.Trace($"Virtual devices are put to rest ({string.Join(", ", reset)}): {reason}");
        }

        /// <summary>
        /// Adds the devices that are not there yet. Keyboard and mouse come together: a control scheme of the game that asks
        /// for both would not accept one alone.
        /// </summary>
        public static void Require(bool keyboardAndMouse, bool touchscreen, bool gamepad)
        {
            if (keyboardAndMouse)
            {
                _keyboard = Ready(_keyboard);
                _mouse = Ready(_mouse);
                if (!_mousePlaced)
                {
                    _mousePlaced = true;
                    var size = ScreenPoints.Size;
                    _mouseState = new MouseState { position = new Vector2(Mathf.Floor(size.x / 2), Mathf.Floor(size.y / 2)) };
                }
            }

            if (touchscreen)
            {
                _touchscreenUntil = -1;
                _touchscreen = Ready(_touchscreen);
            }
            else
            {
                RemoveTouchscreen();
            }

            if (gamepad)
            {
                _gamepad = Ready(_gamepad);
            }
        }

        /// <summary>The scenario is over: takes the touchscreen out of the game as soon as the game has seen its last touch.</summary>
        public static void RetireTouchscreen()
        {
            if (_touchscreen != null && _touchscreen.added)
            {
                _touchscreenUntil = Time.frameCount + TouchscreenFrames;
            }
        }

        private static void RemoveTouchscreen()
        {
            _touchscreenUntil = -1;
            if (_touchscreen == null || !_touchscreen.added)
            {
                return;
            }

            // The object is kept: added again, it is the same device for a player of the game that was paired with it.
            InputSystem.RemoveDevice(_touchscreen);
            RestoreCurrent();
            ToolLog.Trace("The virtual touchscreen is removed until a scenario needs it again.");
        }

        /// <summary>Takes the devices out of the game. What they hold is released by that.</summary>
        public static void RemoveAll(string reason)
        {
            var names = new List<string>();
            foreach (var text in SessionState.GetString(SessionKey, "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                // By id and name: the objects of the domain before this one are gone, the devices are not.
                if (int.TryParse(text, out var id) && InputSystem.GetDeviceById(id) is { } device
                    && device.name.StartsWith(Prefix, StringComparison.Ordinal))
                {
                    names.Add(device.name);
                    InputSystem.RemoveDevice(device);
                }
            }

            SessionState.EraseString(SessionKey);
            _keyboard = null;
            _mouse = null;
            _touchscreen = null;
            _gamepad = null;
            Exact.Clear();
            _mousePlaced = false;
            _pointer = null;
            _touchscreenUntil = -1;
            Forget();
            if (names.Count == 0)
            {
                return;
            }

            RestoreCurrent();
            ToolLog.Trace($"Virtual devices are removed ({string.Join(", ", names)}): {reason}");
        }

        private static void RestoreCurrent()
        {
            // Ours was the current one, and the package leaves the place empty until a real one is used.
            if (Keyboard.current == null)
            {
                First<Keyboard>()?.MakeCurrent();
            }

            if (Gamepad.current == null)
            {
                First<Gamepad>()?.MakeCurrent();
            }

            if (Touchscreen.current == null)
            {
                First<Touchscreen>()?.MakeCurrent();
            }

            if (Mouse.current == null)
            {
                First<Mouse>()?.MakeCurrent();
            }

            if (Pointer.current == null)
            {
                Mouse.current?.MakeCurrent();
            }
        }

        public static void PressKeys(IReadOnlyCollection<Key> keys)
        {
            Keys.UnionWith(keys);
            Send(_keyboard!, KeyboardStateNow());
        }

        public static void ReleaseKeys(IReadOnlyCollection<Key> keys)
        {
            Keys.ExceptWith(keys);
            Send(_keyboard!, KeyboardStateNow());
        }

        public static void Type(char character)
        {
            Await(_keyboard!);
            InputSystem.QueueTextEvent(_keyboard!, character);
        }

        /// <summary>
        /// Tells the game where the virtual mouse is, after the user may have moved the real one. A pixel aside: the package passes
        /// on changes only, and the UI would take a click at the old place of the virtual mouse for one under the real mouse.
        /// </summary>
        public static void ShowMouse()
        {
            MoveMouse(_mouseState.position + (_mouseState.position.x >= 1 ? Vector2.left : Vector2.right));
        }

        public static void MoveMouse(Vector2 position)
        {
            _mouseState.delta = position - _mouseState.position;
            _mouseState.position = position;
            SendMouse();
        }

        public static void PressMouse(MouseButton button, bool pressed)
        {
            _mouseState = _mouseState.WithButton(button, pressed);
            _mouseState.clickCount = (ushort)(pressed ? 1 : 0);
            SendMouse();
        }

        public static void ScrollMouse(Vector2 notches)
        {
            // What one notch of a real wheel gives in this project.
            var platformRange = InputSystem.settings.scrollDeltaBehavior == InputSettings.ScrollDeltaBehavior.KeepPlatformSpecificInputRange;
            _mouseState.scroll = notches * (platformRange && Application.platform == RuntimePlatform.WindowsEditor ? 120 : 1);
            SendMouse();
        }

        public static bool IsTouching(int id, out Vector2 position)
        {
            return Touches.TryGetValue(id, out position);
        }

        public static void Touch(int id, TouchPhase phase, Vector2 position)
        {
            if (phase == TouchPhase.Ended || phase == TouchPhase.Canceled)
            {
                Touches.Remove(id);
            }
            else
            {
                Touches[id] = position;
            }

            Send(_touchscreen!, TouchOf(id, phase, position));
        }

        public static void SetGamepad(Func<GamepadState, GamepadState> change)
        {
            _gamepadState = change(_gamepadState);
            Send(_gamepad!, _gamepadState);
        }

        /// <summary>
        /// Lets go of everything at once and does not wait for the next frame: the scenario is over. Also in a paused game:
        /// the next frame may be one of step_frames, where the package does not work either, and actions would stay held.
        /// </summary>
        public static void ReleaseAll(string reason)
        {
            _awaited = null;
            if (!IsAnythingHeld)
            {
                return;
            }

            if (!EditorApplication.isPlaying)
            {
                // The devices go with the game.
                Forget();
                return;
            }

            var held = DescribeHeld();
            InputTakeover.WithFocus(() =>
            {
                var settings = InputSystem.settings;
                var mode = settings.updateMode;
                var paused = EditorApplication.isPaused;
                try
                {
                    if (paused)
                    {
                        settings.SetInternalFeatureFlag(WorkInPause, true);
                    }

                    if (mode == InputSettings.UpdateMode.ProcessEventsInFixedUpdate)
                    {
                        // There only events older than the next fixed step are taken, and the release would be left for later.
                        settings.updateMode = InputSettings.UpdateMode.ProcessEventsInDynamicUpdate;
                    }

                    QueueRelease();
                    InputSystem.Update();
                }
                finally
                {
                    if (paused)
                    {
                        settings.SetInternalFeatureFlag(WorkInPause, false);
                    }

                    if (settings.updateMode != mode)
                    {
                        settings.updateMode = mode;
                    }
                }
            });
            _awaited = null;
            ToolLog.Trace($"Released {held}: {reason}");
        }

        private static void QueueRelease()
        {
            // The game may have removed a device, and what it held is gone with it. The rest must be released all the same.
            if (Keys.Count > 0 && _keyboard!.added)
            {
                InputSystem.QueueStateEvent(_keyboard, new KeyboardState());
            }

            if (_mouseState.buttons != 0 && _mouse!.added)
            {
                InputSystem.QueueStateEvent(_mouse, new MouseState { position = _mouseState.position });
            }

            foreach (var touch in Touches.Where(t => _touchscreen!.added))
            {
                InputSystem.QueueStateEvent(_touchscreen!, TouchOf(touch.Key, TouchPhase.Canceled, touch.Value));
            }

            if (!IsAtRest(_gamepadState) && _gamepad!.added)
            {
                InputSystem.QueueStateEvent(_gamepad, default(GamepadState));
            }

            Forget();
        }

        private static void Forget()
        {
            Keys.Clear();
            Touches.Clear();
            _mouseState = new MouseState { position = _mouseState.position };
            _gamepadState = default;
            _awaited = null;
        }

        private static T Ready<T>(T? device)
            where T : InputDevice
        {
            return Ready(device, () => InputSystem.AddDevice<T>(Prefix + typeof(T).Name));
        }

        // The device as it is, on again, added again or new.
        private static T Ready<T>(T? device, Func<T> add)
            where T : InputDevice
        {
            if (device != null && device.added)
            {
                if (InputTakeover.IsOffWithoutFocus(device))
                {
                    InputSystem.EnableDevice(device);
                }

                return device;
            }

            var added = device;
            if (added != null)
            {
                InputSystem.AddDevice(added);
            }
            else
            {
                added = add();
            }

            Note(added);
            return added;
        }

        // The next domain removes it from what is noted.
        private static void Note(InputDevice added)
        {
            SessionState.SetString(SessionKey, $"{SessionState.GetString(SessionKey, "")},{added.deviceId}");
            ToolLog.Trace($"Virtual device {added.name} ({added.deviceId}, {added.layout}) is added.");
        }

        private static T? First<T>()
            where T : InputDevice
        {
            return InputSystem.devices.OfType<T>().FirstOrDefault();
        }

        private static void SendMouse()
        {
            Send(_mouse!, _mouseState);
            // They belong to one event.
            _mouseState.delta = Vector2.zero;
            _mouseState.scroll = Vector2.zero;
        }

        private static void Send<TState>(InputDevice device, TState state)
            where TState : struct, IInputStateTypeInfo
        {
            Await(device);
            InputSystem.QueueStateEvent(device, state);
        }

        private static void Await(InputDevice device)
        {
            if (!device.added)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed, $"The virtual device {device.name} is gone: the game has removed it.", "Start the game anew.");
            }

            _awaited = device;
            _queuedAt = Time.realtimeSinceStartupAsDouble;
        }

        private static KeyboardState KeyboardStateNow()
        {
            return new KeyboardState(Keys.ToArray());
        }

        private static TouchState TouchOf(int id, TouchPhase phase, Vector2 position)
        {
            return new TouchState { touchId = id, phase = phase, position = position, pressure = 1 };
        }

        private static bool IsAtRest(GamepadState state)
        {
            return state.buttons == 0 && state.leftStick == Vector2.zero && state.rightStick == Vector2.zero
                   && state.leftTrigger == 0 && state.rightTrigger == 0;
        }

        private static string DescribeHeld()
        {
            var held = Keys.Select(k => $"key {k}").Concat(Touches.Keys.Select(t => $"finger {t}")).ToList();
            if (_mouseState.buttons != 0)
            {
                held.Add("mouse button");
            }

            if (!IsAtRest(_gamepadState))
            {
                held.Add("gamepad");
            }

            return string.Join(", ", held);
        }
    }
}
