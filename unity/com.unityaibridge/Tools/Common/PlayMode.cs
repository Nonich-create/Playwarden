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
                       ? "Error Pause is on in the Console window, so the game stops at every error: read the errors with get_console_logs "
                         + "and fix them, or ask the user to switch Error Pause off."
                       : "The user or a script has paused it. Ask the user to continue it with the Pause button.");
        }

        /// <summary>
        /// The next game goes on while the editor has no focus. Otherwise it would stand still: the agent works
        /// in another window. A game that the user starts keeps the setting of the project.
        /// </summary>
        public static void RunInBackground()
        {
            SessionState.SetBool(BackgroundKey, true);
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
