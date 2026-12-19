#nullable enable

using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>Where the game stands: the preconditions of tools that work with a running game.</summary>
    internal static class GameState
    {
        /// <exception cref="ToolException">The editor is not in Play Mode.</exception>
        public static void RequirePlaying(string tool)
        {
            if (!EditorApplication.isPlaying)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"Tool '{tool}' works only while the game runs, and the editor is in Edit Mode.",
                    "Call enter_play_mode first.");
            }
        }

        /// <summary>
        /// For tools that wait for frames. Nothing moves in a paused game, so it is refused; a game that stands still only because
        /// Unity has no focus is set going.
        /// </summary>
        /// <exception cref="ToolException">The editor is not in Play Mode, or the game is paused.</exception>
        public static void RequireFrames(string tool)
        {
            RequirePlaying(tool);
            if (EditorApplication.isPaused)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"Tool '{tool}' needs a game that moves, and the game is paused.",
                    PauseHint);
            }

            PlayMode.KeepRunning();
        }

        public static string PauseHint =>
            "Call resume_game, or step_frames to move the game frame by frame."
            + (ConsoleEntries.IsErrorPauseOn ? " Error Pause is on in the Console window: every error pauses the game." : "");

        public static GameClock Clock()
        {
            return new GameClock
            {
                Paused = EditorApplication.isPaused,
                TimeScale = Time.timeScale,
                Frame = Time.frameCount,
                GameTime = Time.time
            };
        }
    }
}
