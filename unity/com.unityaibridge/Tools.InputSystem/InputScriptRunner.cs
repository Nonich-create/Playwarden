#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using TouchPhase = UnityEngine.InputSystem.TouchPhase;

namespace UnityAiBridge.Tools.InputBackend
{
    /// <summary>
    /// Plays the steps frame by frame. Everything is sent as events, as real devices do, and at most one change goes into a
    /// frame: a press and its release in the same one would not be seen by a game that reads the state in Update.
    /// The next change waits until the Input System has handled the one before it.
    /// </summary>
    internal sealed class InputScriptRunner : IInputPlayback
    {
        private const double MaxWaitSeconds = 5;

        private readonly Func<InputPoint, Vector2> _locate;
        private readonly string _id;
        private readonly List<Func<PlayedStep, IEnumerator>> _steps = new List<Func<PlayedStep, IEnumerator>>();
        private readonly List<InputStepKind> _kinds = new List<InputStepKind>();
        private readonly List<PlayedStep> _played = new List<PlayedStep>();
        private IEnumerator? _script;
        private bool _started;

        /// <exception cref="ToolException">A key or a control is not known.</exception>
        public InputScriptRunner(IReadOnlyList<InputStep> steps, Func<InputPoint, Vector2> locate, string id)
        {
            _locate = locate;
            _id = id;
            for (var i = 0; i < steps.Count; i++)
            {
                _steps.Add(Parse(steps[i], InputSteps.NameOf(i + 1, steps[i].Kind)));
                _kinds.Add(steps[i].Kind);
            }
        }

        public IReadOnlyList<PlayedStep> Played => _played;

        public void Start()
        {
            _started = true;
            InputTakeover.Begin(_id);
            VirtualDevices.Require(
                _kinds.Any(k => k != InputStepKind.Touch && k != InputStepKind.Gamepad && k != InputStepKind.Wait),
                _kinds.Contains(InputStepKind.Touch),
                _kinds.Contains(InputStepKind.Gamepad));
            if (_kinds.Any(k => k == InputStepKind.MouseMove || k == InputStepKind.MouseClick || k == InputStepKind.Drag || k == InputStepKind.Scroll))
            {
                VirtualDevices.ShowMouse();
            }

            _script = Script();
        }

        public bool Tick()
        {
            if (VirtualDevices.IsWaiting)
            {
                if (VirtualDevices.WaitedSeconds < MaxWaitSeconds)
                {
                    return false;
                }

                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"The game has not taken the input for {MaxWaitSeconds} s: the Input System was not updated.",
                    $"Its update mode is {InputSystem.settings.updateMode}. In fixed update nothing is taken while the time scale is 0, "
                    + "and with manual updates the game itself has to call InputSystem.Update.");
            }

            return !_script!.MoveNext();
        }

        public void Stop(string reason)
        {
            if (!_started)
            {
                return;
            }

            _started = false;
            try
            {
                VirtualDevices.ReleaseAll(reason);
            }
            finally
            {
                InputTakeover.End(reason);
                VirtualDevices.RetireTouchscreen();
            }
        }

        // Every MoveNext is a frame of the game, and what was sent in the one before has arrived.
        private IEnumerator Script()
        {
            for (var i = 0; i < _steps.Count; i++)
            {
                var info = new PlayedStep { Index = i + 1, Kind = _kinds[i], StartFrame = Time.frameCount + 1 };
                _played.Add(info);
                var step = _steps[i](info);
                while (step.MoveNext())
                {
                    yield return null;
                }

                info.EndFrame = Time.frameCount;
            }
        }

        private Func<PlayedStep, IEnumerator> Parse(InputStep step, string name)
        {
            var seconds = InputSteps.DurationOf(step) / 1000.0;
            var point = InputSteps.PointOf(step);
            var button = ButtonOf(step.Button);
            switch (step.Kind)
            {
                case InputStepKind.Key:
                    var keys = ControlNames.ParseKeys(step.Key!, name);
                    return info => PlayKeys(keys, seconds);
                case InputStepKind.MouseMove:
                    return info => MoveMouse(info, point!, seconds, 1);
                case InputStepKind.MouseClick:
                    return info => Click(info, point!, button, seconds);
                case InputStepKind.Drag:
                    return info => Drag(info, step.From!, step.To!, button, seconds);
                case InputStepKind.Scroll:
                    return info => Scroll(info, point, new Vector2(step.Dx ?? 0, step.Dy ?? 0), seconds);
                case InputStepKind.Touch:
                    return info => Touch(info, step.Id ?? 1, step.Phase, point, seconds);
                case InputStepKind.Gamepad:
                    var (press, release) = ControlNames.ParseGamepad(step.Control!, step.Value, name);
                    return info => PlayGamepad(press, release, seconds);
                case InputStepKind.Text:
                    return info => Type(step.Text!, seconds);
                default:
                    return info => Hold(seconds);
            }
        }

        private static IEnumerator PlayKeys(List<Key> keys, double seconds)
        {
            VirtualDevices.PressKeys(keys);
            SendToTextFields(keys, EventType.KeyDown);
            for (var hold = Hold(seconds); hold.MoveNext();)
            {
                yield return null;
            }

            VirtualDevices.ReleaseKeys(keys);
            SendToTextFields(keys, EventType.KeyUp);
            yield return null;
        }

        // At least one frame, then until the time is over.
        private static IEnumerator Hold(double seconds)
        {
            var until = Time.realtimeSinceStartupAsDouble + seconds;
            do
            {
                yield return null;
            }
            while (Time.realtimeSinceStartupAsDouble < until);
        }

        private IEnumerator MoveMouse(PlayedStep info, InputPoint to, double seconds, int minMoves)
        {
            var from = VirtualDevices.MousePosition;
            var target = Locate(info, to);
            for (var move = Move(from, target, seconds, minMoves); move.MoveNext();)
            {
                VirtualDevices.MoveMouse((Vector2)move.Current);
                yield return null;
            }
        }

        private IEnumerator Click(PlayedStep info, InputPoint at, MouseButton button, double seconds)
        {
            // The pointer comes first and the button a frame later: the UI looks for what is under the pointer in between.
            VirtualDevices.MoveMouse(Locate(info, at));
            yield return null;
            VirtualDevices.PressMouse(button, true);
            for (var hold = Hold(seconds); hold.MoveNext();)
            {
                yield return null;
            }

            VirtualDevices.PressMouse(button, false);
            yield return null;
        }

        private IEnumerator Drag(PlayedStep info, InputPoint from, InputPoint to, MouseButton button, double seconds)
        {
            VirtualDevices.MoveMouse(Locate(info, from));
            yield return null;
            // Both ends are looked up before the button goes down: what is dragged may be the target itself.
            var start = VirtualDevices.MousePosition;
            var end = Locate(info, to);
            VirtualDevices.PressMouse(button, true);
            yield return null;
            for (var move = Move(start, end, seconds, InputSteps.MinDragMoves); move.MoveNext();)
            {
                VirtualDevices.MoveMouse((Vector2)move.Current);
                yield return null;
            }

            VirtualDevices.PressMouse(button, false);
            yield return null;
        }

        private IEnumerator Scroll(PlayedStep info, InputPoint? at, Vector2 notches, double seconds)
        {
            if (at != null)
            {
                VirtualDevices.MoveMouse(Locate(info, at));
                yield return null;
            }

            // Notch by notch, as a wheel turns.
            var count = Mathf.CeilToInt(Mathf.Max(Mathf.Abs(notches.x), Mathf.Abs(notches.y)));
            var startedAt = Time.realtimeSinceStartupAsDouble;
            for (var i = 0; i < count; i++)
            {
                while (Time.realtimeSinceStartupAsDouble < startedAt + (seconds * i / count))
                {
                    yield return null;
                }

                VirtualDevices.ScrollMouse(notches / count);
                yield return null;
            }
        }

        private IEnumerator Touch(PlayedStep info, int id, InputTouchPhase? phase, InputPoint? at, double seconds)
        {
            VirtualDevices.IsTouching(id, out var before);
            var position = at != null ? Locate(info, at) : before;
            (info.X, info.Y) = (position.x, position.y);
            switch (phase)
            {
                case InputTouchPhase.Moved:
                    for (var move = Move(before, position, seconds, 1); move.MoveNext();)
                    {
                        VirtualDevices.Touch(id, TouchPhase.Moved, (Vector2)move.Current);
                        yield return null;
                    }

                    break;
                case InputTouchPhase.Ended:
                case InputTouchPhase.Canceled:
                    VirtualDevices.Touch(id, phase == InputTouchPhase.Ended ? TouchPhase.Ended : TouchPhase.Canceled, position);
                    yield return null;
                    break;
                default:
                    VirtualDevices.Touch(id, TouchPhase.Began, position);
                    for (var hold = Hold(seconds); hold.MoveNext();)
                    {
                        yield return null;
                    }

                    if (phase == null)
                    {
                        VirtualDevices.Touch(id, TouchPhase.Ended, position);
                        yield return null;
                    }

                    break;
            }
        }

        private static IEnumerator PlayGamepad(
            Func<GamepadState, GamepadState> press, Func<GamepadState, GamepadState> release, double seconds)
        {
            VirtualDevices.SetGamepad(press);
            for (var hold = Hold(seconds); hold.MoveNext();)
            {
                yield return null;
            }

            VirtualDevices.SetGamepad(release);
            yield return null;
        }

        private static IEnumerator Type(string text, double seconds)
        {
            var startedAt = Time.realtimeSinceStartupAsDouble;
            for (var i = 0; i < text.Length; i++)
            {
                while (Time.realtimeSinceStartupAsDouble < startedAt + (seconds * i / text.Length))
                {
                    yield return null;
                }

                VirtualDevices.Type(text[i]);
                // Text fields of uGUI do not ask the Input System: they read the events of the window.
                EditorGUIUtility.QueueGameViewInputEvent(new Event { type = EventType.KeyDown, character = text[i] });
                yield return null;
            }
        }

        // Positions on the way, the last one is the end: one per frame, by the time that has passed.
        private static IEnumerator Move(Vector2 from, Vector2 to, double seconds, int minMoves)
        {
            var startedAt = Time.realtimeSinceStartupAsDouble;
            for (var i = 1; ; i++)
            {
                var passed = seconds <= 0 ? 1 : (float)((Time.realtimeSinceStartupAsDouble - startedAt) / seconds);
                var share = Mathf.Clamp01(Mathf.Min(passed, i / (float)minMoves));
                yield return share < 1 ? Vector2.Lerp(from, to, share) : to;
                if (share >= 1)
                {
                    yield break;
                }
            }
        }

        private Vector2 Locate(PlayedStep info, InputPoint point)
        {
            var position = _locate(point);
            (info.X, info.Y) = (position.x, position.y);
            return position;
        }

        private static void SendToTextFields(List<Key> keys, EventType type)
        {
            var modifiers = EventModifiers.None;
            foreach (var key in keys)
            {
                modifiers |= key == Key.LeftShift || key == Key.RightShift ? EventModifiers.Shift
                    : key == Key.LeftCtrl || key == Key.RightCtrl ? EventModifiers.Control
                    : key == Key.LeftAlt || key == Key.RightAlt ? EventModifiers.Alt
                    : key == Key.LeftMeta || key == Key.RightMeta ? EventModifiers.Command
                    : EventModifiers.None;
            }

            foreach (var key in keys)
            {
                var code = ControlNames.KeyCodeOf(key);
                if (code != KeyCode.None)
                {
                    EditorGUIUtility.QueueGameViewInputEvent(new Event { type = type, keyCode = code, modifiers = modifiers });
                }
            }
        }

        private static MouseButton ButtonOf(InputMouseButton? button)
        {
            switch (button)
            {
                case InputMouseButton.Right:
                    return MouseButton.Right;
                case InputMouseButton.Middle:
                    return MouseButton.Middle;
                case InputMouseButton.Forward:
                    return MouseButton.Forward;
                case InputMouseButton.Back:
                    return MouseButton.Back;
                default:
                    return MouseButton.Left;
            }
        }
    }
}
