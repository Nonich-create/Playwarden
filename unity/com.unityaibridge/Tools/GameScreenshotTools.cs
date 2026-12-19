#nullable enable

using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    public sealed class GameScreenshotInfo
    {
        public int Width { get; set; }

        public int Height { get; set; }

        /// <summary>Where the picture came from. Only GameView and ScreenCapture have the UI that is drawn over the screen.</summary>
        public GameScreenshotSource Source { get; set; }

        /// <summary>Time.frameCount when the picture was taken.</summary>
        public int Frame { get; set; }

        /// <summary>Time.time when the picture was taken.</summary>
        public float GameTime { get; set; }

        public bool Paused { get; set; }

        /// <summary>The camera of the picture, when it is from one.</summary>
        public string? Camera { get; set; }

        /// <summary>Why the picture is not quite what was asked for.</summary>
        public string? Note { get; set; }
    }

    public sealed class SequenceFrameInfo
    {
        /// <summary>From 1; the number on the frame in the grid.</summary>
        public int Index { get; set; }

        /// <summary>Time.frameCount.</summary>
        public int Frame { get; set; }

        /// <summary>The seconds of the game since the first frame.</summary>
        public float GameTime { get; set; }

        /// <summary>The milliseconds of the clock since the first frame.</summary>
        public long ElapsedMs { get; set; }
    }

    public sealed class GameSequenceInfo
    {
        /// <summary>Of the whole grid.</summary>
        public int Width { get; set; }

        public int Height { get; set; }

        /// <summary>The frames go in reading order: from the left to the right, then the next row.</summary>
        public int Columns { get; set; }

        public int Rows { get; set; }

        public GameScreenshotSource Source { get; set; }

        public List<SequenceFrameInfo> Frames { get; set; } = new List<SequenceFrameInfo>();

        public string? Camera { get; set; }

        public string? Note { get; set; }
    }

    /// <summary>Pictures of the running game.</summary>
    public static class GameScreenshotTools
    {
        private const string Category = "Play";
        private const int MaxIntervalMs = 10000;

        private const string PausedNote =
            "The game is paused: the picture shows the screen as it stands, and what has changed since the pause may not be on it. "
            + "step_frames draws a new frame.";

        [BridgeTool(
            "get_game_screenshot",
            "Takes a picture of the running game the way the player sees it: the Game window, with the UI that is drawn over the screen "
            + "(Screen Space - Overlay). Also works in a paused game and shows what is on its screen at the moment. "
            + "Gives the frame and the time of the game. If the Game window is not open, the picture is from the main camera without "
            + "that UI, and 'note' says so.",
            Category = Category, Access = AccessLevel.ReadOnly, Modes = ToolModes.Play, UsesUndo = false, AllowInBatch = false)]
        public static ToolResult GetGameScreenshot(
            ToolContext context,
            [ToolParam("The longer side of the picture in pixels, from 64 to 2048.")] int maxSize = 1024)
        {
            GameState.RequirePlaying("get_game_screenshot");
            ScreenshotTools.CheckSize(maxSize);
            ScreenshotTools.RequireGraphics();

            var shot = GameShots.FromGameViewTexture(maxSize);
            if (shot != null)
            {
                return Picture(shot);
            }

            var why = GameShots.WhyNoGameViewTexture();
            if (GameShots.CanCaptureScreen)
            {
                ToolLog.Trace($"Picture of the game from the screen at the end of the frame, request {context.RequestId}: {why}");
                PlayMode.KeepRunning();
                GameShots.RequestScreenCapture(context.RequestId, maxSize);
                return ToolResult.CompleteWhen<GameScreenCompletion>(
                    new { RequestId = context.RequestId, MaxSize = maxSize, StartedAt = DateTime.UtcNow.Ticks, Why = why },
                    TimeSpan.FromSeconds(30));
            }

            return Picture(GameShots.FromCamera(context, maxSize, why));
        }

        [BridgeTool(
            "capture_sequence",
            "Takes several pictures of the running game one after another and gives them as one picture, a grid of up to 9 frames, "
            + "each with its number, the frame and the seconds of the game on it. Use it to see movement: a tile that falls, "
            + "an animation, the answer of the game to a click. The game runs meanwhile. Refused in a paused game, "
            + "where nothing moves: use step_frames and get_game_screenshot there.",
            Category = Category, Access = AccessLevel.ReadOnly, Modes = ToolModes.Play, UsesUndo = false, AllowInBatch = false)]
        public static ToolResult CaptureSequence(
            ToolContext context,
            [ToolParam("How many frames to take, from 1 to 9.")] int count = 4,
            [ToolParam("The milliseconds of the clock between two frames, from 0 to 10000. 0 takes every frame of the game.")]
            int intervalMs = 200,
            [ToolParam("The longer side of the whole grid in pixels, from 64 to 2048.")] int maxSize = 1536)
        {
            GameState.RequireFrames("capture_sequence");
            if (count < 1 || count > GameSequence.MaxCount)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'count' must be from 1 to {GameSequence.MaxCount}, got {count}.",
                    "A grid has at most 9 frames. For a longer time call the tool again after wait_game_time.");
            }

            if (intervalMs < 0 || intervalMs > MaxIntervalMs)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'intervalMs' must be from 0 to {MaxIntervalMs}, got {intervalMs}.");
            }

            ScreenshotTools.CheckSize(maxSize);
            ScreenshotTools.RequireGraphics();
            GameSequence.Begin(context, count, intervalMs, maxSize);
            return ToolResult.CompleteWhen<CaptureSequenceCompletion>(
                new { RequestId = context.RequestId },
                TimeSpan.FromSeconds(((double)count * intervalMs / 1000) + 30));
        }

        internal static ToolResult Picture(GameShot shot)
        {
            return ToolResult.Image(shot.Png, new GameScreenshotInfo
            {
                Width = shot.Size.x,
                Height = shot.Size.y,
                Source = shot.Source,
                Frame = Time.frameCount,
                GameTime = Time.time,
                Paused = EditorApplication.isPaused,
                Camera = shot.Camera,
                Note = EditorApplication.isPaused && shot.Note == null ? PausedNote : shot.Note
            });
        }
    }

    /// <summary>Ends when the end of the frame has come and the screen has been read.</summary>
    internal sealed class GameScreenCompletion : IResumableCompletion
    {
        // The frame ends many times in this time, unless the game does not run.
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(3);

        public bool TryComplete(ToolContext ctx, JObject state, out ToolResult? result)
        {
            result = null;
            var key = (string)state["requestId"]!;
            var maxSize = (int)state["maxSize"]!;
            var captured = GameShots.TakeScreenCapture(key);
            if (captured?.Png != null)
            {
                result = GameScreenshotTools.Picture(new GameShot(captured.Png, captured.Size, GameScreenshotSource.ScreenCapture));
                return true;
            }

            string why;
            if (captured != null)
            {
                why = captured.Failure ?? "The screen gave nothing.";
            }
            else
            {
                var waited = TimeSpan.FromTicks(DateTime.UtcNow.Ticks - (long)state["startedAt"]!);
                if (EditorApplication.isPlaying && !EditorApplication.isPaused && waited < Wait)
                {
                    return false;
                }

                why = "The end of a frame did not come.";
            }

            GameShots.ForgetScreenCapture(key);
            if (!EditorApplication.isPlaying)
            {
                throw new ToolException(ToolErrorCodes.WrongEditorState, "The game ended before its picture was taken.");
            }

            result = GameScreenshotTools.Picture(GameShots.FromCamera(ctx, maxSize, $"{(string)state["why"]!} {why}"));
            return true;
        }

        public void Cancel(JObject state)
        {
            GameShots.ForgetScreenCapture((string)state["requestId"]!);
        }
    }

    /// <summary>Ends when all the frames of the sequence are taken.</summary>
    internal sealed class CaptureSequenceCompletion : IResumableCompletion
    {
        public bool TryComplete(ToolContext ctx, JObject state, out ToolResult? result)
        {
            result = null;
            var sequence = GameSequence.Find((string)state["requestId"]!);
            if (!EditorApplication.isPlaying)
            {
                End(sequence, "The game ended.");
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState, $"The game ended while the sequence was taken.{TakenOf(sequence)}");
            }

            if (sequence == null)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    "The sequence was lost: the scripts were reloaded, or another game was started.",
                    "Call capture_sequence again.");
            }

            if (sequence.Failure != null)
            {
                End(sequence, sequence.Failure.Message);
                throw new ToolException(
                    sequence.Failure.Code, sequence.Failure.Message + TakenOf(sequence), sequence.Failure.Hint);
            }

            if (!sequence.Done)
            {
                if (EditorApplication.isPaused)
                {
                    End(sequence, "The game was paused.");
                    throw new ToolException(
                        ToolErrorCodes.WrongEditorState,
                        $"The game was paused while the sequence was taken.{TakenOf(sequence)}",
                        GameState.PauseHint);
                }

                return false;
            }

            var png = sequence.Compose(out var size);
            var info = new GameSequenceInfo
            {
                Width = size.x,
                Height = size.y,
                Columns = sequence.Columns,
                Rows = sequence.Rows,
                Source = sequence.Source,
                Camera = sequence.CameraName,
                Frames = sequence.Describe(),
                Note = sequence.Note
            };

            End(sequence, "Done.");
            result = ToolResult.Image(png, info);
            return true;
        }

        public void Cancel(JObject state)
        {
            End(GameSequence.Find((string)state["requestId"]!), "Cancelled.");
        }

        private static void End(GameSequence? sequence, string reason)
        {
            if (sequence != null)
            {
                GameSequence.End(sequence, reason);
            }
        }

        private static string TakenOf(GameSequence? sequence)
        {
            return sequence == null ? "" : $" {sequence.Tiles.Count} of {sequence.Count} frames were taken.";
        }
    }
}
