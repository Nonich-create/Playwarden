using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.InputSystem;

namespace UnityAiBridge.Tests.Components
{
    /// <summary>A game that reads the Input System the way games do: the state of the devices in Update, and actions.</summary>
    public class InputProbe : MonoBehaviour
    {
        public int heldFrames;
        public int pressedAt = -1;
        public int releasedAt = -1;
        public int presses;
        public int releases;
        public bool shiftWithW;
        public string typed = "";
        public Vector2 scrolled;
        public Vector2 stick;
        public float trigger;
        public int southPresses;
        public int actionStarts;
        public int actionCancels;
        public bool failOnE;

        /// <summary>Every frame has an error and a long text of its own.</summary>
        public bool noisy;

        public string noise = "";

        /// <summary>The left button: "down" or "up" and where the pointer was.</summary>
        public List<string> mouse = new List<string>();

        public List<Vector2> dragPath = new List<Vector2>();
        public Vector2 pointer;

        /// <summary>The left button is down, as the last frame read it.</summary>
        public bool leftHeld;

        /// <summary>The size of the screen as the game sees it.</summary>
        public Vector2 screen;

        public int rightClicks;

        /// <summary>The touches as their phases change: "1:Began".</summary>
        public List<string> touches = new List<string>();

        public int mostTouches;

        private readonly Dictionary<int, string> _phases = new Dictionary<int, string>();
        private InputAction _action;
        private Keyboard _listened;

        public void Listen(string binding)
        {
            _action = new InputAction("probe", binding: binding);
            _action.started += _ => actionStarts++;
            _action.canceled += _ => actionCancels++;
            _action.Enable();
        }

        private void OnDestroy()
        {
            _action?.Dispose();
            if (_listened != null)
            {
                _listened.onTextInput -= OnText;
            }
        }

        private void OnText(char c)
        {
            typed += c;
        }

        private void Update()
        {
            screen = new Vector2(Screen.width, Screen.height);
            if (noisy)
            {
                noise = Time.frameCount + new string('n', 2000);
                Debug.LogError(Time.frameCount + new string('e', 1400));
            }

            ReadKeyboard();
            ReadMouse();
            ReadTouches();
            var gamepad = Gamepad.current;
            if (gamepad != null)
            {
                var value = gamepad.leftStick.ReadUnprocessedValue();
                stick = value.magnitude > stick.magnitude ? value : stick;
                trigger = Mathf.Max(trigger, gamepad.rightTrigger.ReadValue());
                southPresses += gamepad.buttonSouth.wasPressedThisFrame ? 1 : 0;
            }
        }

        private void ReadKeyboard()
        {
            var keyboard = Keyboard.current;
            if (keyboard == null)
            {
                return;
            }

            if (_listened != keyboard)
            {
                _listened = keyboard;
                keyboard.onTextInput += OnText;
            }

            heldFrames += keyboard.wKey.isPressed ? 1 : 0;
            shiftWithW |= keyboard.wKey.isPressed && keyboard.leftShiftKey.isPressed;
            if (keyboard.wKey.wasPressedThisFrame)
            {
                presses++;
                pressedAt = Time.frameCount;
            }

            if (keyboard.wKey.wasReleasedThisFrame)
            {
                releases++;
                releasedAt = Time.frameCount;
            }

            if (failOnE && keyboard.eKey.wasPressedThisFrame)
            {
                Debug.LogError("The game does not like this key.");
            }
        }

        private void ReadMouse()
        {
            var current = Mouse.current;
            if (current == null)
            {
                return;
            }

            pointer = current.position.ReadValue();
            leftHeld = current.leftButton.isPressed;
            scrolled += current.scroll.ReadValue();
            rightClicks += current.rightButton.wasReleasedThisFrame ? 1 : 0;
            if (current.leftButton.wasPressedThisFrame)
            {
                mouse.Add("down " + pointer);
            }

            if (current.leftButton.isPressed)
            {
                dragPath.Add(pointer);
            }

            if (current.leftButton.wasReleasedThisFrame)
            {
                mouse.Add("up " + pointer);
            }
        }

        private void ReadTouches()
        {
            if (Touchscreen.current == null)
            {
                return;
            }

            var down = 0;
            foreach (var touch in Touchscreen.current.touches.Where(t => t.touchId.ReadValue() != 0))
            {
                var id = touch.touchId.ReadValue();
                var phase = touch.phase.ReadValue().ToString();
                down += touch.isInProgress ? 1 : 0;
                if (!_phases.TryGetValue(id, out var before) || before != phase)
                {
                    _phases[id] = phase;
                    touches.Add(id + ":" + phase);
                }
            }

            mostTouches = Mathf.Max(mostTouches, down);
        }
    }
}
