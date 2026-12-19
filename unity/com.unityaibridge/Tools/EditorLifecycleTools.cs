#nullable enable

using System;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;

namespace UnityAiBridge.Tools
{
    public sealed class QuitAnswer
    {
        /// <summary>True: the editor closes after this answer.</summary>
        public bool Closing { get; set; }

        /// <summary>True: an earlier call has asked for it already, and this one asks for nothing more.</summary>
        public bool AlreadyClosing { get; set; }

        /// <summary>About how long the editor takes to close, counted from this answer.</summary>
        public double InSeconds { get; set; }

        public string? Note { get; set; }
    }

    /// <summary>Closing the editor. A closed editor is opened again by the server (open_unity_project, restart_unity_editor).</summary>
    public static class EditorLifecycleTools
    {
        [BridgeTool(
            "quit_editor",
            "Closes the Unity editor about a second after this answer, so the answer still comes. Nothing starts the editor again: restart_unity_editor does, and it uses this tool. "
            + "Refused with SCENE_DIRTY while a scene, a prefab open in Prefab Mode, a document in UI Builder or an asset has unsaved changes, because they would be lost or Unity "
            + "would ask the user in a window; save them first (save_scene) or ask the user. Refused while tests run or a build goes on. Edit Mode only. "
            + "Emergency Stop of the user until then keeps it open. A command that still waits when the editor closes is interrupted. Call it once: while the editor closes, a second call asks for nothing more. "
            + "Needs the access level Administrative, which is off by default.",
            Category = "Editor", Access = AccessLevel.Administrative, Modes = ToolModes.Edit, UsesUndo = false, AllowInBatch = false, Destructive = true)]
        public static QuitAnswer QuitEditor(ToolContext context)
        {
            if (EditorExit.IsPending)
            {
                return new QuitAnswer { Closing = true, AlreadyClosing = true, InSeconds = EditorExit.Remaining.TotalSeconds, Note = "The editor is closing already." };
            }

            EditorExit.RequireNothingToLose();
            EditorExit.Schedule();
            ToolLog.Trace($"quit_editor {context.RequestId}: the editor closes in {EditorExit.Delay.TotalSeconds:0.#} s.");
            return new QuitAnswer
            {
                Closing = true,
                InSeconds = EditorExit.Delay.TotalSeconds,
                Note = "The editor closes now. The connection ends; open it again with open_unity_project, or use restart_unity_editor next time."
            };
        }
    }

    /// <summary>
    /// The exit that quit_editor has asked for. It happens after the answer has been sent, from the update of the editor and not from a delayed call
    /// (an editor that is minimised does not run those), and it survives a reload of the scripts. It is asked again just before: whatever the user
    /// has changed in the second since the answer is not lost.
    /// </summary>
    [InitializeOnLoad]
    internal static class EditorExit
    {
        // Per session of the editor: the next editor never inherits a quit that is pending.
        private const string DeadlineKey = "UnityAiBridge.QuitAt";

        static EditorExit()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
            {
                return;
            }

            AgentSignals.Stopped += OnStopped;
            if (IsPending)
            {
                EditorApplication.update += Tick;
            }
        }

        /// <summary>How long the answer gets to leave before the editor closes.</summary>
        internal static TimeSpan Delay { get; set; } = TimeSpan.FromSeconds(1.5);

        /// <summary>Replaced by tests: they must not close the editor that runs them.</summary>
        internal static Action<int> Exit { get; set; } = EditorApplication.Exit;

        internal static Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

        internal static bool IsPending => SessionState.GetString(DeadlineKey, "").Length > 0;

        internal static TimeSpan Remaining =>
            long.TryParse(SessionState.GetString(DeadlineKey, ""), out var ticks) ? new TimeSpan(Math.Max(0, ticks - Now().Ticks)) : TimeSpan.Zero;

        internal static void Schedule()
        {
            SessionState.SetString(DeadlineKey, (Now() + Delay).Ticks.ToString());
            EditorApplication.update -= Tick;
            EditorApplication.update += Tick;
        }

        /// <summary>Forgets a quit that is pending.</summary>
        internal static void Cancel()
        {
            EditorApplication.update -= Tick;
            SessionState.EraseString(DeadlineKey);
        }

        // The user's Emergency Stop: nothing that an agent has asked for happens after it.
        private static void OnStopped()
        {
            if (IsPending)
            {
                Cancel();
                ToolLog.Trace("quit_editor: the editor stays open, the user has stopped the agents.");
            }
        }

        /// <summary>One step of the editor update.</summary>
        internal static void Tick()
        {
            if (!IsPending || Remaining > TimeSpan.Zero)
            {
                return;
            }

            if (AgentSignals.IsStopped())
            {
                OnStopped();
                return;
            }

            Cancel();
            try
            {
                RequireNothingToLose();
            }
            catch (ToolException e)
            {
                ToolLog.Trace($"quit_editor: the editor stays open, it has work to lose now. {e.Message}");
                return;
            }

            ToolLog.Trace("quit_editor: the editor closes now.");
            Exit(0);
        }

        /// <exception cref="ToolException">Closing the editor would lose work or ask the user, or something else holds the editor.</exception>
        internal static void RequireNothingToLose()
        {
            if (EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode)
            {
                throw new ToolException(ToolErrorCodes.WrongEditorState, "The editor is in Play Mode, so it is not closed.", "Call exit_play_mode first.");
            }

            ProjectActivity.RequireFree("The editor is not closed");
            PrefabMode.RequireSaved("closing the editor would lose them");
            var dirty = SceneAccess.Loaded().Where(s => s.isDirty).ToList();
            if (dirty.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCodes.SceneDirty,
                    $"These scenes have unsaved changes, and closing the editor would lose them: {SceneAccess.NamesWithPaths(dirty)}. The editor is not closed.",
                    "Save them with save_scene (a scene that has never been saved needs a path), or ask the user, then call again.");
            }

            OpenUiDocuments.RequireNoneUnsaved("closing the editor would lose them");

            // Unity writes the files of ProjectSettings itself when it closes.
            var unsaved = UnsavedAssets.Find(p => !p.StartsWith("ProjectSettings/", StringComparison.OrdinalIgnoreCase));
            if (unsaved.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCodes.SceneDirty,
                    $"These files have changes made in the editor that are not saved: {string.Join(", ", unsaved.Take(5))}{(unsaved.Count > 5 ? $" and {unsaved.Count - 5} more" : "")}. "
                    + "Closing the editor would lose them, so it is not closed.",
                    "Ask the user to save or to discard these changes, then call again.");
            }
        }
    }
}
