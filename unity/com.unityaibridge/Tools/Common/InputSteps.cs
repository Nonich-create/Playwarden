#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Tools
{
    /// <summary>The rules of the steps of <c>simulate_input</c> that do not depend on the way the input is played.</summary>
    internal static class InputSteps
    {
        public const int MaxSteps = 100;
        public const int MaxStepMs = 60000;
        public const int MaxTotalMs = 300000;
        public const int MaxText = 500;
        public const int MaxTouches = 10;
        public const float MaxScroll = 100;

        /// <summary>A drag in fewer moves would jump over the threshold of the UI, or over what lies in between.</summary>
        public const int MinDragMoves = 5;

        // What a step of the kind may have besides kind and durationMs. The rest is a mistake of the agent: it would be left out silently.
        private static readonly Dictionary<InputStepKind, string[]> Members = new Dictionary<InputStepKind, string[]>
        {
            [InputStepKind.Key] = new[] { "key" },
            [InputStepKind.MouseMove] = new[] { "x", "y", "target" },
            [InputStepKind.MouseClick] = new[] { "x", "y", "target", "button" },
            [InputStepKind.Drag] = new[] { "from", "to", "button" },
            [InputStepKind.Scroll] = new[] { "dx", "dy", "x", "y", "target" },
            [InputStepKind.Touch] = new[] { "id", "phase", "x", "y", "target" },
            [InputStepKind.Gamepad] = new[] { "control", "value" },
            [InputStepKind.Text] = new[] { "text" },
            [InputStepKind.Wait] = Array.Empty<string>()
        };

        /// <summary>
        /// How long the step takes at 60 frames per second: its duration, or longer when it needs more frames than fit into it.
        /// </summary>
        public static int PlannedMsOf(InputStep step)
        {
            return Math.Max(DurationOf(step), (int)Math.Ceiling(FramesOf(step) * 1000 / 60.0));
        }

        // At most one change goes into a frame, so this is the least that a step can take.
        private static int FramesOf(InputStep step)
        {
            switch (step.Kind)
            {
                case InputStepKind.Text:
                    return step.Text?.Length ?? 0;
                case InputStepKind.Scroll:
                    return (int)Math.Ceiling(Math.Max(Math.Abs(step.Dx ?? 0), Math.Abs(step.Dy ?? 0))) + (PointOf(step) != null ? 1 : 0);
                case InputStepKind.Drag:
                    // To the start, down, the moves, up.
                    return MinDragMoves + 3;
                case InputStepKind.MouseClick:
                    return 3;
                case InputStepKind.Key:
                case InputStepKind.Gamepad:
                    return 2;
                case InputStepKind.Touch:
                    return step.Phase == null ? 2 : 1;
                default:
                    return 1;
            }
        }

        /// <summary>How long the step is meant to take.</summary>
        public static int DurationOf(InputStep step)
        {
            if (step.DurationMs != null)
            {
                return step.DurationMs.Value;
            }

            switch (step.Kind)
            {
                case InputStepKind.Key:
                case InputStepKind.Gamepad:
                    return 100;
                case InputStepKind.MouseClick:
                    return 50;
                case InputStepKind.Touch:
                    return step.Phase == null ? 50 : 0;
                case InputStepKind.Drag:
                    return 300;
                default:
                    return 0;
            }
        }

        /// <summary>The point of the step itself; null when it has none. The points of a drag are in From and To.</summary>
        public static InputPoint? PointOf(InputStep step)
        {
            return step.X == null && step.Y == null && step.Target == null
                ? null
                : new InputPoint { X = step.X, Y = step.Y, Target = step.Target };
        }

        /// <summary>The name of a step for messages, from 1.</summary>
        public static string NameOf(int index, InputStepKind kind)
        {
            var name = kind.ToString();
            return $"Step {index} ({char.ToLowerInvariant(name[0])}{name.Substring(1)})";
        }

        /// <exception cref="ToolException">A step lacks something, has something that does not belong to it, or the order of touches is wrong.</exception>
        public static void Check(IReadOnlyList<InputStep>? steps)
        {
            if (steps == null || steps.Count == 0 || steps.Count > MaxSteps)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'steps' must have from 1 to {MaxSteps} steps, got {steps?.Count ?? 0}.");
            }

            var fingers = new HashSet<int>();
            var total = 0L;
            for (var i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                if (step == null)
                {
                    throw new ToolException(ToolErrorCodes.InvalidArguments, $"Step {i + 1} is null.");
                }

                var problem = ProblemOf(step) ?? (step.Kind == InputStepKind.Touch ? TouchProblemOf(step, fingers) : null);
                if (problem != null)
                {
                    throw new ToolException(ToolErrorCodes.InvalidArguments, $"{NameOf(i + 1, step.Kind)}: {problem}");
                }

                total += PlannedMsOf(step);
            }

            if (total > MaxTotalMs)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The steps take at least {total} ms together, and the limit is {MaxTotalMs}. "
                    + "A character of a text and a notch of the wheel take a frame each, counted as 1/60 s.",
                    "Play them in several calls, or speed the game up with set_time_scale.");
            }
        }

        private static string? ProblemOf(InputStep step)
        {
            var given = GivenIn(step);
            var foreign = given.Where(g => !Members[step.Kind].Contains(g)).ToList();
            if (foreign.Count > 0)
            {
                var known = Members[step.Kind].Append("durationMs");
                return $"it has no '{string.Join("', '", foreign)}'. It takes {string.Join(", ", known)}.";
            }

            if (step.DurationMs < 0 || step.DurationMs > MaxStepMs)
            {
                return $"'durationMs' must be from 0 to {MaxStepMs}, got {step.DurationMs}.";
            }

            switch (step.Kind)
            {
                case InputStepKind.Key:
                    return string.IsNullOrWhiteSpace(step.Key) ? "'key' is missing: the name of a key, such as Space." : null;
                case InputStepKind.MouseMove:
                case InputStepKind.MouseClick:
                    return ProblemOf(PointOf(step), "");
                case InputStepKind.Drag:
                    return ProblemOf(step.From, "from.") ?? ProblemOf(step.To, "to.");
                case InputStepKind.Scroll:
                    if ((step.Dx ?? 0) == 0 && (step.Dy ?? 0) == 0)
                    {
                        return "'dx' and 'dy' are both 0: give the notches of the wheel.";
                    }

                    return !IsWithin(step.Dx ?? 0, MaxScroll) || !IsWithin(step.Dy ?? 0, MaxScroll)
                        ? $"'dx' and 'dy' must be from -{MaxScroll} to {MaxScroll}."
                        : PointOf(step) is { } over ? ProblemOf(over, "") : null;
                case InputStepKind.Gamepad:
                    return string.IsNullOrWhiteSpace(step.Control) ? "'control' is missing, such as leftStick or buttonSouth." : null;
                case InputStepKind.Text:
                    return string.IsNullOrEmpty(step.Text) ? "'text' is missing."
                        : step.Text!.Length > MaxText ? $"'text' has {step.Text.Length} characters, and the limit is {MaxText}."
                        : null;
                case InputStepKind.Wait:
                    return step.DurationMs == null ? "'durationMs' is missing." : null;
                default:
                    return null;
            }
        }

        private static string? ProblemOf(InputPoint? point, string prefix)
        {
            if (point == null || (point.X == null && point.Y == null && point.Target == null))
            {
                return $"the point is missing: give '{prefix}x' and '{prefix}y', or '{prefix}target'.";
            }

            if (point.Target != null)
            {
                return point.X != null || point.Y != null ? $"give either '{prefix}target' or '{prefix}x' and '{prefix}y', not both."
                    : point.Target.Trim().Length == 0 ? $"'{prefix}target' is empty."
                    : null;
            }

            return point.X == null || point.Y == null ? $"'{prefix}x' and '{prefix}y' go together." : null;
        }

        // Follows the fingers from step to step: the Input System drops a touch that does not fit, without a word.
        private static string? TouchProblemOf(InputStep step, HashSet<int> fingers)
        {
            var id = step.Id ?? 1;
            if (id < 1 || id > MaxTouches)
            {
                return $"'id' must be from 1 to {MaxTouches}, got {id}.";
            }

            var point = PointOf(step);
            if (point == null && step.Phase != InputTouchPhase.Ended && step.Phase != InputTouchPhase.Canceled)
            {
                return ProblemOf(null, "");
            }

            if (point != null && ProblemOf(point, "") is { } problem)
            {
                return problem;
            }

            switch (step.Phase)
            {
                case null:
                    return fingers.Contains(id) ? $"finger {id} is down already: a tap needs a free one." : null;
                case InputTouchPhase.Began:
                    return fingers.Add(id) ? null : $"finger {id} is down already.";
                case InputTouchPhase.Moved:
                    return fingers.Contains(id) ? null : $"finger {id} is not down: a touch starts with the phase began.";
                default:
                    return fingers.Remove(id) ? null : $"finger {id} is not down: a touch starts with the phase began.";
            }
        }

        private static List<string> GivenIn(InputStep step)
        {
            var given = new List<string>();
            void Add(string name, object? value)
            {
                if (value != null)
                {
                    given.Add(name);
                }
            }

            Add("key", step.Key);
            Add("x", step.X);
            Add("y", step.Y);
            Add("target", step.Target);
            Add("button", step.Button);
            Add("from", step.From);
            Add("to", step.To);
            Add("dx", step.Dx);
            Add("dy", step.Dy);
            Add("id", step.Id);
            Add("phase", step.Phase);
            Add("control", step.Control);
            Add("value", step.Value);
            Add("text", step.Text);
            return given;
        }

        private static bool IsWithin(float value, float limit)
        {
            return value >= -limit && value <= limit;
        }
    }
}
