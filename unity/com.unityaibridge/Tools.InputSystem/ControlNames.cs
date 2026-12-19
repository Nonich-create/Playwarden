#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace UnityAiBridge.Tools.InputBackend
{
    /// <summary>The names that an agent gives to keys and to the controls of a gamepad.</summary>
    internal static class ControlNames
    {
        private static readonly Dictionary<string, Key> OtherKeyNames = new Dictionary<string, Key>(StringComparer.OrdinalIgnoreCase)
        {
            ["Esc"] = Key.Escape,
            ["Return"] = Key.Enter,
            ["Del"] = Key.Delete,
            ["Ins"] = Key.Insert,
            ["Up"] = Key.UpArrow,
            ["Down"] = Key.DownArrow,
            ["Left"] = Key.LeftArrow,
            ["Right"] = Key.RightArrow,
            ["Shift"] = Key.LeftShift,
            ["Ctrl"] = Key.LeftCtrl,
            ["Control"] = Key.LeftCtrl,
            ["LeftControl"] = Key.LeftCtrl,
            ["RightControl"] = Key.RightCtrl,
            ["Alt"] = Key.LeftAlt,
            ["Cmd"] = Key.LeftMeta,
            ["Command"] = Key.LeftMeta,
            ["PgUp"] = Key.PageUp,
            ["PgDn"] = Key.PageDown
        };

        // Where the name in KeyCode is another one.
        private static readonly Dictionary<Key, KeyCode> OtherKeyCodes = new Dictionary<Key, KeyCode>
        {
            [Key.Enter] = KeyCode.Return,
            [Key.Backquote] = KeyCode.BackQuote,
            [Key.LeftCtrl] = KeyCode.LeftControl,
            [Key.RightCtrl] = KeyCode.RightControl,
            [Key.LeftMeta] = KeyCode.LeftMeta,
            [Key.RightMeta] = KeyCode.RightMeta,
            [Key.ContextMenu] = KeyCode.Menu,
            [Key.PrintScreen] = KeyCode.Print,
            [Key.NumLock] = KeyCode.Numlock
        };

        private static readonly Dictionary<string, GamepadButton> Buttons = new Dictionary<string, GamepadButton>(StringComparer.OrdinalIgnoreCase)
        {
            ["buttonSouth"] = GamepadButton.South,
            ["buttonEast"] = GamepadButton.East,
            ["buttonWest"] = GamepadButton.West,
            ["buttonNorth"] = GamepadButton.North,
            ["south"] = GamepadButton.South,
            ["east"] = GamepadButton.East,
            ["west"] = GamepadButton.West,
            ["north"] = GamepadButton.North,
            ["a"] = GamepadButton.A,
            ["b"] = GamepadButton.B,
            ["x"] = GamepadButton.X,
            ["y"] = GamepadButton.Y,
            ["dpadUp"] = GamepadButton.DpadUp,
            ["dpadDown"] = GamepadButton.DpadDown,
            ["dpadLeft"] = GamepadButton.DpadLeft,
            ["dpadRight"] = GamepadButton.DpadRight,
            ["dpad/up"] = GamepadButton.DpadUp,
            ["dpad/down"] = GamepadButton.DpadDown,
            ["dpad/left"] = GamepadButton.DpadLeft,
            ["dpad/right"] = GamepadButton.DpadRight,
            ["leftShoulder"] = GamepadButton.LeftShoulder,
            ["rightShoulder"] = GamepadButton.RightShoulder,
            ["leftStickPress"] = GamepadButton.LeftStick,
            ["rightStickPress"] = GamepadButton.RightStick,
            ["start"] = GamepadButton.Start,
            ["select"] = GamepadButton.Select
        };

        /// <summary>One key, or several joined with +.</summary>
        /// <exception cref="ToolException">There is no such key.</exception>
        public static List<Key> ParseKeys(string text, string step)
        {
            var keys = new List<Key>();
            foreach (var part in text.Split('+').Select(p => p.Trim()))
            {
                if (!TryParseKey(part, out var key))
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"{step}: there is no key '{part}'.",
                        "Use the names of the Key enum of the Input System: letters A to Z, digits 0 to 9, Space, Enter, Escape, Tab, Backspace, Delete, "
                        + "LeftArrow, UpArrow, LeftShift, LeftCtrl, LeftAlt, F1 to F12, Numpad0, NumpadPlus, Minus, Equals, Comma, Period, Slash. "
                        + "Several keys at once are joined with +, such as LeftShift+W.");
                }

                if (!keys.Contains(key))
                {
                    keys.Add(key);
                }
            }

            return keys;
        }

        /// <summary>The key for IMGUI and text fields, which get it as an event.</summary>
        public static KeyCode KeyCodeOf(Key key)
        {
            if (OtherKeyCodes.TryGetValue(key, out var code))
            {
                return code;
            }

            var name = key.ToString();
            name = name.StartsWith("Digit", StringComparison.Ordinal) ? "Alpha" + name.Substring(5)
                : name.StartsWith("NumpadEnter", StringComparison.Ordinal) ? "KeypadEnter"
                : name.StartsWith("Numpad", StringComparison.Ordinal) ? "Keypad" + name.Substring(6)
                : name;
            return Enum.TryParse<KeyCode>(name, out var same) ? same : KeyCode.None;
        }

        /// <summary>What a step does to the gamepad: the first function presses the control, the second lets go of it.</summary>
        /// <exception cref="ToolException">There is no such control, or the value does not fit it.</exception>
        public static (Func<GamepadState, GamepadState> Press, Func<GamepadState, GamepadState> Release) ParseGamepad(
            string control, JToken? value, string step)
        {
            switch (control.Trim().ToLowerInvariant())
            {
                case "leftstick":
                    var left = StickOf(value, step);
                    return (s => With(s, (ref GamepadState g) => g.leftStick = left), s => With(s, (ref GamepadState g) => g.leftStick = Vector2.zero));
                case "rightstick":
                    var right = StickOf(value, step);
                    return (s => With(s, (ref GamepadState g) => g.rightStick = right), s => With(s, (ref GamepadState g) => g.rightStick = Vector2.zero));
                case "lefttrigger":
                    var pull = NumberOf(value ?? 1, 0, "value", step);
                    return (s => With(s, (ref GamepadState g) => g.leftTrigger = pull), s => With(s, (ref GamepadState g) => g.leftTrigger = 0));
                case "righttrigger":
                    var squeeze = NumberOf(value ?? 1, 0, "value", step);
                    return (s => With(s, (ref GamepadState g) => g.rightTrigger = squeeze), s => With(s, (ref GamepadState g) => g.rightTrigger = 0));
            }

            if (!Buttons.TryGetValue(control.Trim(), out var button))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"{step}: a gamepad has no '{control}'.",
                    $"Use leftStick, rightStick, leftTrigger, rightTrigger, {string.Join(", ", Buttons.Keys.Where(k => k.Length > 1 && !k.Contains("/")))}.");
            }

            // A button is down or up. A value that means "up" would make a step that does nothing.
            if (value != null && value.Type != JTokenType.Null && !(value.Type == JTokenType.Boolean ? (bool)value : NumberOf(value, 0, "value", step) == 1))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"{step}: a button takes no 'value', or 1.", "It is pressed for durationMs and then released.");
            }

            return (s => s.WithButton(button), s => s.WithButton(button, false));
        }

        private static bool TryParseKey(string text, out Key key)
        {
            if (text.Length == 1 && text[0] >= '0' && text[0] <= '9')
            {
                text = "Digit" + text;
            }

            // TryParse would also take numbers.
            return OtherKeyNames.TryGetValue(text, out key)
                   || (text.Length > 0 && char.IsLetter(text[0]) && Enum.TryParse(text, true, out key) && key != Key.None
                       && Enum.IsDefined(typeof(Key), key) && !text.Equals("IMESelected", StringComparison.OrdinalIgnoreCase));
        }

        private static Vector2 StickOf(JToken? value, string step)
        {
            if (value is JObject { Count: 2 } body && body["x"] is { } x && body["y"] is { } y)
            {
                return new Vector2(NumberOf(x, -1, "value.x", step), NumberOf(y, -1, "value.y", step));
            }

            throw new ToolException(
                ToolErrorCodes.InvalidArguments, $"{step}: a stick needs 'value' as {{x, y}}, each from -1 to 1.", "Up is y = 1, right is x = 1.");
        }

        private static float NumberOf(JToken value, float min, string name, string step)
        {
            var number = value.Type == JTokenType.Integer || value.Type == JTokenType.Float ? (float)value : float.NaN;
            return number >= min && number <= 1
                ? number
                : throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    string.Format(CultureInfo.InvariantCulture, "{0}: '{1}' must be a number from {2} to 1, got {3}.", step, name, min, ToolLog.Short(value)));
        }

        private delegate void Change(ref GamepadState state);

        private static GamepadState With(GamepadState state, Change change)
        {
            change(ref state);
            return state;
        }
    }
}
