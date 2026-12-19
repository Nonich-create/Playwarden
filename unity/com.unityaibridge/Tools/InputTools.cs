#nullable enable

using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;

namespace UnityAiBridge.Tools
{
    public enum InputStepKind
    {
        /// <summary>Presses a key, or several at once, holds and releases them.</summary>
        Key,
        MouseMove,
        MouseClick,

        /// <summary>Presses a mouse button at one point, moves to the other and releases it there.</summary>
        Drag,
        Scroll,

        /// <summary>A phase of a touch, or a whole tap.</summary>
        Touch,
        Gamepad,

        /// <summary>Types characters, as into a text field.</summary>
        Text,

        /// <summary>Lets the game run.</summary>
        Wait
    }

    public enum InputMouseButton
    {
        Left,
        Right,
        Middle,
        Forward,
        Back
    }

    public enum InputTouchPhase
    {
        Began,
        Moved,
        Ended,
        Canceled
    }

    /// <summary>A point on the screen of the game: pixels, or an object whose middle is meant.</summary>
    public sealed class InputPoint
    {
        [ToolParam("Pixels of the Game window from the left.")]
        public float? X { get; set; }

        [ToolParam("Pixels of the Game window from the bottom.")]
        public float? Y { get; set; }

        [ToolParam("Instead of x and y: id or path of an object, whose middle on the screen is taken when the step begins.")]
        public string? Target { get; set; }
    }

    public sealed class InputStep
    {
        [JsonRequired]
        [ToolParam("key {key}; mouseMove, mouseClick {x, y or target, button}; drag {from, to, button}; scroll {dx, dy, x, y or target}; "
                   + "touch {id, phase, x, y or target}; gamepad {control, value}; text {text}; wait {durationMs}.")]
        public InputStepKind Kind { get; set; }

        [ToolParam("How long the step takes, in milliseconds of the clock, up to 60000: the time a key, a button or a gamepad control is held, "
                   + "or the time of a movement. A step takes at least one frame. Default: 100 for key and gamepad, 50 for mouseClick and a tap, "
                   + "300 for drag, else 0; wait needs it.")]
        public int? DurationMs { get; set; }

        [ToolParam("For key: the name of the key by its place on the US keyboard, such as W, Space, Enter, LeftArrow, Escape, 1, F5, LeftShift. "
                   + "Keys held together with +: LeftShift+W.")]
        public string? Key { get; set; }

        [ToolParam("Pixels of the Game window from the left.")]
        public float? X { get; set; }

        [ToolParam("Pixels of the Game window from the bottom.")]
        public float? Y { get; set; }

        [ToolParam("Instead of x and y: id or path of an object, whose middle on the screen is taken when the step begins.")]
        public string? Target { get; set; }

        [ToolParam("For mouseClick and drag; left by default.")]
        public InputMouseButton? Button { get; set; }

        [ToolParam("For drag: where the button goes down.")]
        public InputPoint? From { get; set; }

        [ToolParam("For drag: where the button goes up.")]
        public InputPoint? To { get; set; }

        [ToolParam("For scroll: notches of the wheel to the right, from -100 to 100.")]
        public float? Dx { get; set; }

        [ToolParam("For scroll: notches of the wheel up, from -100 to 100; a negative number scrolls down.")]
        public float? Dy { get; set; }

        [ToolParam("For touch: the number of the finger, from 1 to 10; 1 by default.")]
        public int? Id { get; set; }

        [ToolParam("For touch: began, moved, ended or canceled. The finger stays down between the steps. Without it the step is a whole tap.")]
        public InputTouchPhase? Phase { get; set; }

        [ToolParam("For gamepad: leftStick, rightStick, leftTrigger, rightTrigger, buttonSouth (a), buttonEast (b), buttonWest (x), buttonNorth (y), "
                   + "dpadUp, dpadDown, dpadLeft, dpadRight, leftShoulder, rightShoulder, leftStickPress, rightStickPress, start, select.")]
        public string? Control { get; set; }

        [ToolParam("For gamepad: {x, y} from -1 to 1 for a stick, a number from 0 to 1 for a trigger; a button needs none.")]
        public JToken? Value { get; set; }

        [ToolParam("For text: up to 500 characters. They come one per frame, as if typed, to the text field that has the focus and to Keyboard.onTextInput. "
                   + "No keys go down: use key for controls of the game.")]
        public string? Text { get; set; }
    }

    /// <summary>A member of the game that is read in every frame.</summary>
    public sealed class RuntimeWatch
    {
        [JsonRequired]
        [ToolParam("Id of the component; or id or path of its object, together with 'component'.")]
        public string Target { get; set; } = "";

        [ToolParam("Class of the component. Needed when 'target' is an object.")]
        public string? Component { get; set; }

        [JsonRequired]
        [ToolParam("A field or a property, also a private one, or a path such as score or inventory.items[0].count. "
                   + "A value of more than 1000 characters is shown by its beginning: watch a part of it.")]
        public string Member { get; set; } = "";
    }

    public sealed class PlayedStep
    {
        /// <summary>From 1.</summary>
        public int Index { get; set; }

        public InputStepKind Kind { get; set; }

        /// <summary>The first frame of the game that got the input of the step.</summary>
        public int StartFrame { get; set; }

        /// <summary>The last one; null for a step that was not finished.</summary>
        public int? EndFrame { get; set; }

        /// <summary>Where the pointer or the finger was at the end of the step, in pixels from the bottom left.</summary>
        public float? X { get; set; }

        public float? Y { get; set; }
    }

    public sealed class WatchedValue
    {
        /// <summary>Time.frameCount of the frame at whose end the value was read.</summary>
        public int Frame { get; set; }

        /// <summary>An object with <c>error</c> when it could not be read.</summary>
        public JToken? Value { get; set; }
    }

    public sealed class WatchedMember
    {
        public string Target { get; set; } = "";

        public string? Component { get; set; }

        public string Member { get; set; } = "";

        /// <summary>The value before the first step, then every value that differs from the one before it.</summary>
        public List<WatchedValue> Changes { get; set; } = new List<WatchedValue>();

        /// <summary>The changes after those in the list, which has room for a part of the answer only; null when all are there.</summary>
        public int? MoreChanges { get; set; }

        /// <summary>The value at the end, when it is not the last one in the list.</summary>
        public WatchedValue? Last { get; set; }
    }

    public sealed class InputResult
    {
        /// <summary>False: a step could not be played, and <see cref="Stopped"/> says why. The steps before it were played.</summary>
        public bool Completed { get; set; }

        public string? Stopped { get; set; }

        /// <summary>The frame in which the scenario ended.</summary>
        public int Frame { get; set; }

        /// <summary>Frames of the game in which nothing could be read or sent.</summary>
        public int FramesSkipped { get; set; }

        /// <summary>What the game logged meanwhile, oldest first.</summary>
        public List<RuntimeError> Errors { get; set; } = new List<RuntimeError>();

        /// <summary>The errors that are not in the list.</summary>
        public int? MoreErrors { get; set; }

        public string? Note { get; set; }

        public List<PlayedStep> Steps { get; set; } = new List<PlayedStep>();

        /// <summary>The frames of the picture, in reading order.</summary>
        public List<SequenceFrameInfo>? Screenshots { get; set; }

        /// <summary>The last one, because it is the longest: a very long answer is cut at its end.</summary>
        public List<WatchedMember>? Watch { get; set; }
    }

    /// <summary>The input of a player for the running game.</summary>
    public static class InputTools
    {
        [BridgeTool(
            "simulate_input",
            "Plays keyboard, mouse, touch and gamepad input in the running game, the way a player would: a scenario of steps, one after another. "
            + "The input goes through virtual devices of the Input System, so it takes the same way as the real one, and the window of Unity does not need the focus. "
            + "Meanwhile the mouse and the keyboard of the user do not reach the game. At the end everything is released. "
            + "Gives the frames of every step, the changes of the watched members frame by frame, the errors of the game "
            + "and, with screenshotEvery, one picture that is a grid of up to 9 frames. "
            + "A step that cannot be played stops the scenario: completed is false then, and the steps before it were played. "
            + "Refused while the game is paused or another scenario is played. Works only for code that reads the Input System package: "
            + "the old UnityEngine.Input and OnMouseDown do not see this input. A click lands on what lies on top at that point, also when that is not the target.",
            Category = "Play", Modes = ToolModes.Play, UsesUndo = false, AllowInBatch = false)]
        public static ToolResult SimulateInput(
            ToolContext context,
            [ToolParam("From 1 to 100 steps, together up to 5 minutes. A character of a text and a notch of the wheel take a frame each.")] InputStep[] steps,
            [ToolParam("Members of components to read in every frame, up to 10.")] RuntimeWatch[]? watch = null,
            [ToolParam("Milliseconds between two pictures of the game, at least 50; 0 for no pictures. The grid has at most 9, "
                       + "so in a long scenario they are further apart. The last one shows the end.")]
            int screenshotEvery = 0,
            [ToolParam("The longer side of the whole grid in pixels, from 64 to 2048.")] int maxSize = 1536)
        {
            GameState.RequireFrames("simulate_input");
            var scenario = InputScenario.Begin(context, steps, watch, screenshotEvery, maxSize);
            return ToolResult.CompleteWhen<SimulateInputCompletion>(
                new { RequestId = context.RequestId, Steps = steps.Length },
                // A slow game takes more frames than the durations say, and the steps have at least one each.
                TimeSpan.FromMilliseconds((scenario.PlannedMs * 2L) + 60000));
        }
    }

    /// <summary>Ends when the scenario has ended. The scenario itself goes on frame by frame without it.</summary>
    internal abstract class ScenarioCompletion : IResumableCompletion
    {
        public bool TryComplete(ToolContext ctx, JObject state, out ToolResult? result)
        {
            result = null;
            var scenario = InputScenario.Find((string)state["requestId"]!);
            if (scenario == null)
            {
                throw new ToolException(
                    EditorApplication.isPlaying ? ToolErrorCodes.ToolFailed : ToolErrorCodes.WrongEditorState,
                    "The scenario was lost: the scripts were reloaded, or the game ended.",
                    "Everything that was held is released. Look at the state of the game before you play input again.");
            }

            if (!scenario.Ended && EditorApplication.isPaused)
            {
                InputScenario.FailPaused();
            }

            if (!scenario.Ended)
            {
                ctx.ReportProgress(scenario.Progress, scenario.DescribeProgress());
                return false;
            }

            InputScenario.Forget(scenario);
            result = Finish(state, scenario);
            return true;
        }

        public void Cancel(JObject state)
        {
            var scenario = InputScenario.Find((string)state["requestId"]!);
            if (scenario != null)
            {
                scenario.Fail(new ToolException(ToolErrorCodes.ToolFailed, "The scenario was cancelled."));
                InputScenario.Forget(scenario);
            }
        }

        /// <summary>The answer of the tool, made of what the scenario gave. <see cref="InputScenario.TakeResult"/> throws when it was stopped from outside.</summary>
        protected abstract ToolResult Finish(JObject state, InputScenario scenario);
    }

    internal sealed class SimulateInputCompletion : ScenarioCompletion
    {
        protected override ToolResult Finish(JObject state, InputScenario scenario)
        {
            return scenario.TakeResult();
        }
    }
}
