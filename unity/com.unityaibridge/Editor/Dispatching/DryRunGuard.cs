#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Dispatching
{
    /// <summary>
    /// What a dry run has to leave as it was and what Undo does not bring back: the flags of unsaved changes and the selection.
    /// Main thread only.
    /// </summary>
    internal sealed class DryRunGuard
    {
        // Undo reverts the changes, but a scene stays marked as changed. Unity has no public method to take the mark away.
        private static readonly Action<Scene>? ClearDirtiness =
            typeof(EditorSceneManager).GetMethod("ClearSceneDirtiness", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Scene) }, null)
                ?.CreateDelegate(typeof(Action<Scene>)) as Action<Scene>;

        /// <summary>Replaced by tests, which play a version of Unity that does not tell.</summary>
        internal static Func<bool?> HasRedo { get; set; } = UndoStack.HasRedo;

        private readonly List<Scene> _clean;
        private readonly Object[] _selection;
        private readonly Object? _active;

        private DryRunGuard(List<Scene> clean)
        {
            _clean = clean;
            _selection = Selection.objects;
            _active = Selection.activeObject;
        }

        /// <summary>Checks that a dry run can be reverted without a trace, and notes the state before it.</summary>
        /// <exception cref="ToolException">It cannot. Nothing was changed.</exception>
        public static DryRunGuard Begin(bool isPlaying)
        {
            if (isPlaying)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    "A dry run is possible only in Edit Mode: in Play Mode the game would react to it, and that cannot be reverted. Nothing was changed.",
                    "Call exit_play_mode first, or make the change itself: what changes in the scene is lost when Play Mode ends.");
            }

            // Null: this version of Unity does not tell, so there may be some.
            var redo = HasRedo();
            if (redo != false)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    redo == true
                        ? "A dry run is not possible now: something was undone in the editor and can still be redone, and Unity would forget that. Nothing was changed."
                        : "A dry run is not possible in this version of Unity: it does not tell whether something can be redone, and a dry run would make it forget that. Nothing was changed.",
                    "Make the change without dryRun when the undone steps are not needed any more; ask the user.");
            }

            var clean = OpenScenes().Where(s => !s.isDirty).ToList();
            if (clean.Count > 0 && ClearDirtiness == null)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    "A dry run is not possible in this version of Unity: the scene would count as changed after it. Nothing was changed.",
                    "Make the change without dryRun and take it back with undo_operation.");
            }

            return new DryRunGuard(clean);
        }

        /// <summary>Call after the changes are reverted. Never throws.</summary>
        public void Restore(string requestId)
        {
            try
            {
                foreach (var scene in _clean.Where(s => s.IsValid() && s.isDirty))
                {
                    ClearDirtiness!(scene);
                }

                if (!Selection.objects.SequenceEqual(_selection) || Selection.activeObject != _active)
                {
                    Selection.objects = _selection;
                    if (Selection.activeObject != _active)
                    {
                        Selection.activeObject = _active;
                    }
                }
            }
            catch (Exception e)
            {
                BridgeLog.Error($"The marks of unsaved changes or the selection are not as before the dry run, request {requestId}.", e);
            }
        }

        // With that of Prefab Mode, which the tools can change too. It may save itself as soon as it counts as changed.
        private static IEnumerable<Scene> OpenScenes()
        {
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                yield return SceneManager.GetSceneAt(i);
            }

            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null)
            {
                yield return stage.scene;
            }
        }
    }

    /// <summary>Files cannot be reverted without a trace, so a tool that declares a dry run must not touch any.</summary>
    internal sealed class NoFiles : IFileJournal
    {
        public void Backup(string path)
        {
            throw Refuse(path);
        }

        public void RegisterCreated(string path)
        {
            throw Refuse(path);
        }

        public void RegisterCopy(string source, string destination)
        {
            throw Refuse(destination);
        }

        public void KeepOnUndo(string path)
        {
            throw Refuse(path);
        }

        private static InvalidOperationException Refuse(string path)
        {
            return new InvalidOperationException($"The tool declares SupportsDryRun and wants to change the file '{path}', which a dry run must not do.");
        }
    }
}
