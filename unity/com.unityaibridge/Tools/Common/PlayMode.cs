#nullable enable

using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>What has to be done around a game that an agent has started.</summary>
    internal static class PlayMode
    {
        // SessionState, because entering Play Mode reloads the domain.
        private const string BackgroundKey = "UnityAiBridge.runInBackground";

        public static PlayModeStatus Describe(bool changed)
        {
            var paused = EditorApplication.isPlaying && EditorApplication.isPaused;
            return new PlayModeStatus
            {
                Playing = EditorApplication.isPlaying,
                Paused = EditorApplication.isPaused,
                Changed = changed,
                Note = paused ? DescribePause(ConsoleEntries.IsErrorPauseOn) : null
            };
        }

        internal static string DescribePause(bool isErrorPauseOn)
        {
            return "The game is paused: nothing moves in it. "
                   + (isErrorPauseOn
                       ? "Error Pause is on in the Console window, so the game stops at every error: read the errors with get_runtime_errors or "
                         + "get_console_logs and fix them. resume_game continues the game until the next error. Only the user can switch Error Pause off."
                       : "The user or a script has paused it, and it may be on purpose. resume_game continues it, step_frames moves it frame by frame.");
        }

        /// <summary>
        /// The next game goes on while the editor has no focus. Otherwise it would stand still: the agent works
        /// in another window. A game that the user starts keeps the setting of the project.
        /// </summary>
        public static void RunInBackground()
        {
            SessionState.SetBool(BackgroundKey, true);
        }

        /// <summary>
        /// The same for a game that runs already and would stand still without the focus, because the user has started it.
        /// Unity gives the setting back when the game ends.
        /// </summary>
        /// <returns>True when it was off and is on now.</returns>
        public static bool KeepRunning()
        {
            if (!EditorApplication.isPlaying || Application.runInBackground)
            {
                return false;
            }

            RunInBackground();
            Application.runInBackground = true;
            ToolLog.Trace("Run In Background was off in the running game and is on until the game ends.");
            return true;
        }

        internal static bool WillRunInBackground => SessionState.GetBool(BackgroundKey, false);

        public static void ForgetBackground()
        {
            SessionState.EraseBool(BackgroundKey);
        }

        [InitializeOnLoadMethod]
        private static void Subscribe()
        {
            EditorApplication.playModeStateChanged += OnChanged;
        }

        private static void OnChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.EnteredPlayMode && WillRunInBackground)
            {
                // This is also the project setting, and Unity brings the settings back when the game ends.
                Application.runInBackground = true;
            }
            else if (change == PlayModeStateChange.EnteredEditMode)
            {
                ForgetBackground();
            }
        }
    }
}
