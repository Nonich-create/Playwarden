#nullable enable

using System;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>The time of the running game.</summary>
    public sealed class GameClock
    {
        public bool Paused { get; set; }

        /// <summary>Time.timeScale: 1 is the normal speed, 0 stops the time of the game without the pause.</summary>
        public float TimeScale { get; set; }

        /// <summary>Time.frameCount.</summary>
        public int Frame { get; set; }

        /// <summary>Time.time: the seconds of the game, which count the time scale.</summary>
        public float GameTime { get; set; }

        /// <summary>False: the game was in this state already.</summary>
        public bool? Changed { get; set; }

        /// <summary>The time scale before the call.</summary>
        public float? PreviousTimeScale { get; set; }

        /// <summary>The frames that were stepped.</summary>
        public int? Stepped { get; set; }

        /// <summary>The seconds of the game that passed while the call waited.</summary>
        public float? Waited { get; set; }
    }

    /// <summary>Pause, steps and the speed of the running game.</summary>
    public static class PlayControlTools
    {
        private const string Category = "Play";
        private const int MaxStepFrames = 1000;
        private const float MaxTimeScale = 100f;
        private const float MaxWaitSeconds = 3600f;

        [BridgeTool(
            "pause_game",
            "Pauses the running game, as the Pause button of the editor does: nothing moves until resume_game or step_frames. "
            + "Time scale stays as it is. Gives the frame and the time of the game.",
            Category = Category, Modes = ToolModes.Play, UsesUndo = false)]
        public static GameClock PauseGame()
        {
            GameState.RequirePlaying("pause_game");
            var changed = !EditorApplication.isPaused;
            EditorApplication.isPaused = true;
            if (changed)
            {
                ToolLog.Trace($"The game is paused at frame {Time.frameCount}.");
            }

            var clock = GameState.Clock();
            clock.Changed = changed;
            return clock;
        }

        [BridgeTool(
            "resume_game",
            "Continues a paused game, as the Pause button does. It also stops a step_frames that is still going on.",
            Category = Category, Modes = ToolModes.Play, UsesUndo = false)]
        public static GameClock ResumeGame()
        {
            GameState.RequirePlaying("resume_game");
            var changed = EditorApplication.isPaused;
            var job = StepDriver.Current;
            if (job != null && !job.Done && job.Failure == null)
            {
                ToolLog.Trace($"resume_game stops the stepping: {job.Remaining} of {job.Total} frames are left, request {job.Id}.");
            }

            StepDriver.Clear();
            PlayMode.KeepRunning();
            EditorApplication.isPaused = false;
            if (changed)
            {
                ToolLog.Trace($"The game is resumed at frame {Time.frameCount}.");
            }

            var clock = GameState.Clock();
            clock.Changed = changed;
            return clock;
        }

        [BridgeTool(
            "step_frames",
            "Pauses the game if it runs, then lets it run the given number of frames, one by one, and leaves it paused. "
            + "Exact: every frame runs Update and the rest of the game loop once. Use it to look at a game frame by frame. "
            + "Gives the frame and the time of the game. A game that was running may have run a frame before the pause.",
            Category = Category, Modes = ToolModes.Play, UsesUndo = false, AllowInBatch = false)]
        public static ToolResult StepFrames(
            ToolContext context,
            [ToolParam("How many frames to run, from 1 to 1000.")] int count = 1)
        {
            GameState.RequirePlaying("step_frames");
            if (count < 1 || count > MaxStepFrames)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'count' must be from 1 to {MaxStepFrames}, got {count}.",
                    "For a longer time use set_time_scale and wait_game_time.");
            }

            PlayMode.KeepRunning();
            StepDriver.Begin(context.RequestId, count);
            return ToolResult.CompleteWhen<StepFramesCompletion>(
                new { RequestId = context.RequestId, Count = count },
                TimeSpan.FromSeconds(60 + count * 0.5));
        }

        [BridgeTool(
            "set_time_scale",
            "Sets Time.timeScale of the running game: 1 is the normal speed, 0.5 half of it, 4 four times faster, "
            + "0 stops the time of the game (Update still runs, but Time.deltaTime is 0). It is the game's own setting: the game may change it too. "
            + "It is not saved, and Unity brings the old value back when the game ends.",
            Category = Category, Modes = ToolModes.Play, UsesUndo = false)]
        public static GameClock SetTimeScale(
            [ToolParam("From 0 to 100.")] float scale)
        {
            GameState.RequirePlaying("set_time_scale");
            if (float.IsNaN(scale) || scale < 0 || scale > MaxTimeScale)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'scale' must be from 0 to {MaxTimeScale}, got {scale}.");
            }

            var previous = Time.timeScale;
            Time.timeScale = scale;
            ToolLog.Trace($"Time scale of the game: {previous} -> {scale}.");
            var clock = GameState.Clock();
            clock.PreviousTimeScale = previous;
            clock.Changed = previous != scale;
            return clock;
        }

        [BridgeTool(
            "wait_game_time",
            "Waits until the given seconds of the game have passed. They are the seconds of Time.time, so they depend on the time scale: "
            + "at scale 2 two seconds of the game are one second of the clock. "
            + "Refused while the game is paused or its time scale is 0: no time passes then.",
            Category = Category, Access = AccessLevel.ReadOnly, Modes = ToolModes.Play, UsesUndo = false, AllowInBatch = false)]
        public static ToolResult WaitGameTime(
            [ToolParam("Seconds of the game, more than 0 and up to 3600.")] float seconds)
        {
            GameState.RequireFrames("wait_game_time");
            if (Time.timeScale <= 0)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    "Time scale of the game is 0, so no game time passes.",
                    "Call set_time_scale with a value above 0, or use step_frames.");
            }

            if (float.IsNaN(seconds) || seconds <= 0 || seconds > MaxWaitSeconds)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'seconds' must be more than 0 and up to {MaxWaitSeconds}, got {seconds}.");
            }

            // The clock time that it takes, with room for a game that is slower than it should be.
            var clockSeconds = seconds / Mathf.Max(Time.timeScale, 0.01f) * 2 + 10;
            return ToolResult.CompleteWhen<WaitGameTimeCompletion>(
                new { StartTime = Time.time, Seconds = seconds },
                TimeSpan.FromSeconds(Math.Min(clockSeconds, 4 * 3600)));
        }
    }

    /// <summary>Ends when the stepper has run all frames.</summary>
    internal sealed class StepFramesCompletion : IResumableCompletion
    {
        public bool TryComplete(ToolContext ctx, JObject state, out ToolResult? result)
        {
            result = null;
            var id = (string)state["requestId"]!;
            var job = StepDriver.Current;
            if (job == null || job.Id != id)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    "The stepping was stopped before it ended.",
                    "resume_game, or a new game, stops it. Call step_frames again.");
            }

            if (job.Failure != null)
            {
                StepDriver.Clear();
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState, $"{job.Failure} {job.Total - job.Remaining} of {job.Total} frames were stepped.");
            }

            if (!job.Done)
            {
                return false;
            }

            StepDriver.Clear();
            var clock = GameState.Clock();
            clock.Stepped = job.Total;
            result = ToolResult.Ok(clock);
            return true;
        }

        public void Cancel(JObject state)
        {
            var job = StepDriver.Current;
            if (job != null && job.Id == (string?)state["requestId"])
            {
                StepDriver.Clear();
                ToolLog.Trace($"Stepping cancelled with {job.Remaining} of {job.Total} frames left, request {job.Id}.");
            }
        }
    }

    /// <summary>Ends when the game's clock has gone the given way.</summary>
    internal sealed class WaitGameTimeCompletion : IResumableCompletion
    {
        public bool TryComplete(ToolContext ctx, JObject state, out ToolResult? result)
        {
            result = null;
            if (!EditorApplication.isPlaying)
            {
                throw new ToolException(ToolErrorCodes.WrongEditorState, "The game ended while wait_game_time waited.");
            }

            if (EditorApplication.isPaused || Time.timeScale <= 0)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    EditorApplication.isPaused ? "The game was paused while wait_game_time waited." : "Time scale of the game became 0 while wait_game_time waited.",
                    GameState.PauseHint);
            }

            var waited = Time.time - (float)state["startTime"]!;
            if (waited < (float)state["seconds"]!)
            {
                return false;
            }

            var clock = GameState.Clock();
            clock.Waited = waited;
            result = ToolResult.Ok(clock);
            return true;
        }

        public void Cancel(JObject state)
        {
        }
    }
}
