#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem;
using Pointer = UnityEngine.InputSystem.Pointer;

namespace UnityAiBridge.Tools.InputBackend
{
    /// <summary>
    /// While a scenario is played the input of the game belongs to it: the real devices are off, and the game gets input and
    /// runs without the focus. What was before is in SessionState until it is given back, because the settings may be
    /// an asset of the project, and devices that are off stay off across a reload of scripts. Main thread only.
    /// </summary>
    internal static class InputTakeover
    {
        private const string Key = "UnityAiBridge.input.takeover";

        private const InputSettings.BackgroundBehavior Background = InputSettings.BackgroundBehavior.IgnoreFocus;
        private const InputSettings.EditorInputBehaviorInPlayMode GameView =
            InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;

        // The package tells only that a device is off, not that it is off just because the game has no focus.
        private static readonly PropertyInfo? FocusFlag =
            typeof(InputDevice).GetProperty("disabledWhileInBackground", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        // Without an EventSystem in the scene UI Toolkit takes its events itself, and while another window has the focus it leaves
        // them in a queue until the user comes back. It does not when a remote device is connected, and this is what it asks.
        private static readonly FieldInfo? RemoteFlag =
            typeof(UnityEngine.UIElements.VisualElement).Assembly.GetType("UnityEngine.UIElements.DefaultEventSystem")
                ?.GetField("IsEditorRemoteConnected", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly Func<bool> AlwaysConnected = () => true;

        // The object whose values were changed. The game may put another one in its place meanwhile.
        private static InputSettings? _settings;

        // What UI Toolkit asked before. A reload of scripts sets it anew by itself.
        private static Func<bool>? _isRemote;

        /// <summary>Tells the devices of the user from those that the game has made. Replaced by tests: batchmode has no real devices.</summary>
        internal static Func<InputDevice, bool> IsReal { get; set; } = device => device.native;

        public static bool Active => SessionState.GetString(Key, "").Length > 0;

        public static void Subscribe()
        {
            InputSystem.onDeviceChange += (device, change) =>
            {
                // A device that is plugged in while a scenario is played.
                if (Active && (change == InputDeviceChange.Added || change == InputDeviceChange.Reconnected) && IsUsers(device))
                {
                    var saved = Load();
                    if (saved != null)
                    {
                        TurnOff(device, saved);
                    }
                }
            };
        }

        /// <summary>Takes the input of the game. The virtual devices have to come after it: without the focus they would start switched off.</summary>
        public static void Begin(string id)
        {
            if (Active)
            {
                End("another scenario starts");
            }

            _settings = InputSystem.settings;
            var saved = new Saved
            {
                Background = (int)_settings.backgroundBehavior,
                GameView = (int)_settings.editorInputBehaviorInPlayMode,
                RunInBackground = Application.runInBackground
            };
            Save(saved);

            Application.runInBackground = true;
            _settings.backgroundBehavior = Background;
            _settings.editorInputBehaviorInPlayMode = GameView;
            WakeUiToolkit(true);
            foreach (var device in InputSystem.devices.Where(IsUsers).ToList())
            {
                TurnOff(device, saved);
            }

            ToolLog.Trace(
                $"Input of the game is taken over: run in background {saved.RunInBackground} -> True, "
                + $"{(InputSettings.BackgroundBehavior)saved.Background} -> {Background}, "
                + $"{(InputSettings.EditorInputBehaviorInPlayMode)saved.GameView} -> {GameView}, "
                + $"{saved.Devices.Count} real devices are off, request {id}.");
        }

        /// <summary>Gives back what <see cref="Begin"/> took. Does nothing when there is nothing to give back.</summary>
        public static void End(string reason)
        {
            var saved = Load();
            SessionState.EraseString(Key);
            WakeUiToolkit(false);
            if (saved == null)
            {
                return;
            }

            var settings = _settings != null ? _settings : InputSystem.settings;
            _settings = null;

            // A value that the game has changed meanwhile is the game's.
            if (settings.backgroundBehavior == Background)
            {
                settings.backgroundBehavior = (InputSettings.BackgroundBehavior)saved.Background;
            }

            if (settings.editorInputBehaviorInPlayMode == GameView)
            {
                settings.editorInputBehaviorInPlayMode = (InputSettings.EditorInputBehaviorInPlayMode)saved.GameView;
            }

            if (Application.runInBackground)
            {
                Application.runInBackground = saved.RunInBackground;
            }

            foreach (var id in saved.Devices)
            {
                // Null: the device is gone. One that came back is a new one for the package and is on.
                if (InputSystem.GetDeviceById(id) is { } device)
                {
                    InputSystem.EnableDevice(device);
                }
            }

            ToolLog.Trace($"Input of the game is given back, {saved.Devices.Count} real devices are on: {reason}");
        }

        private static void WakeUiToolkit(bool awake)
        {
            if (awake && RemoteFlag?.GetValue(null) is Func<bool> before)
            {
                // Taken twice, it must not take its own answer for what was there.
                _isRemote = ReferenceEquals(before, AlwaysConnected) ? _isRemote : before;
                RemoteFlag.SetValue(null, AlwaysConnected);
            }
            else if (awake)
            {
                ToolLog.Trace("This version of UI Toolkit cannot be told to take input without the focus: a scene without an EventSystem may miss it.");
            }
            else if (_isRemote != null)
            {
                RemoteFlag!.SetValue(null, _isRemote);
                _isRemote = null;
            }
        }

        /// <summary>Runs the action as if the game had the focus, so that what it sends to the devices arrives.</summary>
        public static void WithFocus(Action action)
        {
            var settings = InputSystem.settings;
            var (background, gameView, run) = (settings.backgroundBehavior, settings.editorInputBehaviorInPlayMode, Application.runInBackground);
            try
            {
                Application.runInBackground = true;
                settings.backgroundBehavior = Background;
                settings.editorInputBehaviorInPlayMode = GameView;
                action();
            }
            finally
            {
                settings.editorInputBehaviorInPlayMode = gameView;
                settings.backgroundBehavior = background;
                Application.runInBackground = run;
            }
        }

        /// <summary>Whether the package has switched the device off because the game has no focus, and not the game itself.</summary>
        public static bool IsOffWithoutFocus(InputDevice device)
        {
            return FocusFlag != null ? (bool)FocusFlag.GetValue(device) : !device.enabled && !Application.isFocused;
        }

        // Not all devices: without its headset, a game for one would not be drawn right.
        private static bool IsUsers(InputDevice device)
        {
            return IsReal(device) && !VirtualDevices.IsOurs(device)
                   && (device is Pointer || device is Keyboard || device is Gamepad || device is Joystick);
        }

        private static void TurnOff(InputDevice device, Saved saved)
        {
            // One that the game has switched off stays the game's affair.
            if (saved.Devices.Contains(device.deviceId) || (!device.enabled && !IsOffWithoutFocus(device)))
            {
                return;
            }

            saved.Devices.Add(device.deviceId);
            // First the note, then the deed: a device that is off and forgotten would be dead until the editor is restarted.
            Save(saved);
            InputSystem.DisableDevice(device);
        }

        private static void Save(Saved saved)
        {
            SessionState.SetString(Key, JsonConvert.SerializeObject(saved));
        }

        private static Saved? Load()
        {
            var text = SessionState.GetString(Key, "");
            if (text.Length == 0)
            {
                return null;
            }

            try
            {
                return JsonConvert.DeserializeObject<Saved>(text);
            }
            catch (JsonException e)
            {
                ToolLog.Trace($"The saved input settings in SessionState '{Key}' cannot be read and are dropped: {e.Message}");
                return null;
            }
        }

        private sealed class Saved
        {
            public int Background { get; set; }

            public int GameView { get; set; }

            public bool RunInBackground { get; set; }

            public List<int> Devices { get; set; } = new List<int>();
        }
    }
}
