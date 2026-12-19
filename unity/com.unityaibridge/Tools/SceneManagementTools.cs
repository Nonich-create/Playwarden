#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;

namespace UnityAiBridge.Tools
{
    /// <summary>What to do with scenes that have unsaved changes when a tool would close them.</summary>
    public enum UnsavedMode
    {
        /// <summary>Refuse and name the scenes.</summary>
        Fail,

        /// <summary>Save each scene to its own file first. They stay saved, whatever happens next and also after an undo.</summary>
        Save,

        /// <summary>Close without saving; the changes are lost.</summary>
        Discard
    }

    public enum SceneTemplate
    {
        /// <summary>No objects at all.</summary>
        Empty,

        /// <summary>A camera and a directional light.</summary>
        Default
    }

    public sealed class ListScenesResult
    {
        public List<SceneSummary> Scenes { get; set; } = new List<SceneSummary>();
    }

    /// <summary>The open scenes after a tool has changed them.</summary>
    public sealed class SceneChangeResult
    {
        /// <summary>The scene that was opened or created; null when a scene was closed or made active.</summary>
        public SceneSummary? Scene { get; set; }

        /// <summary>Paths of the scenes that were saved because of <c>unsaved: save</c>.</summary>
        public List<string> Saved { get; set; } = new List<string>();

        /// <summary>Names of the scenes whose unsaved changes were thrown away.</summary>
        public List<string> Discarded { get; set; } = new List<string>();

        /// <summary>All open scenes now.</summary>
        public List<SceneSummary> Scenes { get; set; } = new List<SceneSummary>();
    }

    /// <summary>Opening, creating and closing scenes without the questions that Unity asks the user.</summary>
    public static class SceneManagementTools
    {
        private const string Category = "Scene";

        [BridgeTool(
            "list_scenes",
            "Lists the open scenes with their path, whether they have unsaved changes and which one is active.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static ListScenesResult ListScenes(ToolContext context)
        {
            return new ListScenesResult { Scenes = SceneAccess.Describe() };
        }

        [BridgeTool(
            "open_scene",
            "Opens a scene file. Without 'additive' it replaces all open scenes, and scenes with unsaved changes are handled as 'unsaved' says. "
            + "Not available in Play Mode. undo_operation does not undo it: the scenes that 'unsaved: save' has saved stay saved, so that no work is lost. "
            + "Saving needs the AssetWrite access level.",
            Category = Category, Modes = ToolModes.Edit, Destructive = true)]
        public static SceneChangeResult OpenScene(
            ToolContext context,
            [ToolParam("Path of the scene file, such as Assets/Scenes/Forest.unity.")] string path,
            [ToolParam("True: opens it next to the open scenes, which stay as they are.")] bool additive = false,
            [ToolParam("What to do with open scenes that have unsaved changes when they are closed: fail (default), save or discard. Does not matter with 'additive'.")]
            UnsavedMode unsaved = UnsavedMode.Fail)
        {
            RequireSceneFile(path);
            var normalized = AssetPaths.Normalize(path);
            if (!File.Exists(AssetPaths.FullPath(normalized)))
            {
                throw new ToolException(ToolErrorCodes.ObjectNotFound, $"There is no scene file '{normalized}'.", "Give the path of an existing .unity file.");
            }

            if (additive && SceneAccess.Loaded().Any(s => string.Equals(s.path, normalized, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"The scene '{normalized}' is already open.", "Use set_active_scene, or close_scene first.");
            }

            PrefabMode.RequireSaved("opening a scene closes it");
            var result = new SceneChangeResult();
            if (!additive)
            {
                Save(Check(context, SceneAccess.Loaded(), unsaved, result), result);
            }

            var scene = EditorSceneManager.OpenScene(normalized, additive ? OpenSceneMode.Additive : OpenSceneMode.Single);
            if (!scene.IsValid())
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed, $"Unity could not open the scene '{normalized}'.", "The reason is in the Unity console.");
            }

            return Finish(result, scene);
        }

        [BridgeTool(
            "create_scene",
            "Creates a scene file with a template. Without 'additive' it replaces all open scenes, and scenes with unsaved changes are handled as 'unsaved' says. "
            + "Not available in Play Mode. undo_operation removes the file; the scenes that 'unsaved: save' has saved stay saved.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, Destructive = true)]
        public static SceneChangeResult CreateScene(
            ToolContext context,
            [ToolParam("Where to save it, such as Assets/Scenes/Forest.unity. The folder must exist and the file must not.")] string path,
            [ToolParam("empty: no objects; default: a camera and a light.")] SceneTemplate template = SceneTemplate.Empty,
            [ToolParam("True: creates it next to the open scenes. It needs a saved scene to be open.")] bool additive = false,
            [ToolParam("What to do with open scenes that have unsaved changes when they are closed: fail (default), save or discard. Does not matter with 'additive'.")]
            UnsavedMode unsaved = UnsavedMode.Fail)
        {
            RequireSceneFile(path);
            var normalized = AssetPaths.ResolveNew(path);
            PrefabMode.RequireSaved("creating a scene closes it");
            var loaded = SceneAccess.Loaded();
            if (additive && loaded.Count == 1 && loaded[0].path.Length == 0)
            {
                // Unity cannot add a scene next to the only scene when that one has never been saved.
                throw new ToolException(
                    ToolErrorCodes.SceneDirty,
                    $"The only open scene '{SceneAccess.NameOf(loaded[0])}' has never been saved, so a scene cannot be added next to it.",
                    "Call save_scene with a path first, or create the scene without 'additive'.");
            }

            var result = new SceneChangeResult();
            var toSave = additive ? new List<Scene>() : Check(context, loaded, unsaved, result);
            context.Files.RegisterCreated(normalized);
            Save(toSave, result);
            var scene = EditorSceneManager.NewScene(
                template == SceneTemplate.Default ? NewSceneSetup.DefaultGameObjects : NewSceneSetup.EmptyScene,
                additive ? NewSceneMode.Additive : NewSceneMode.Single);
            if (!EditorSceneManager.SaveScene(scene, normalized, false))
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed, $"Unity could not save the new scene to '{normalized}'.", "The reason is in the Unity console.");
            }

            return Finish(result, scene);
        }

        [BridgeTool(
            "close_scene",
            "Closes an open scene. The last open scene cannot be closed. Scenes with unsaved changes are handled as 'unsaved' says; "
            + "saving needs the AssetWrite access level, and a saved scene stays saved also after undo_operation. Not available in Play Mode.",
            Category = Category, Modes = ToolModes.Edit, Destructive = true)]
        public static SceneChangeResult CloseScene(
            ToolContext context,
            [ToolParam("Name, path or #index of the open scene.")] string scene,
            [ToolParam("What to do when the scene has unsaved changes: fail (default), save or discard.")] UnsavedMode unsaved = UnsavedMode.Fail)
        {
            var target = SceneAccess.Find(scene);
            var loaded = SceneAccess.Loaded();
            if (loaded.Count < 2)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{SceneAccess.NameOf(target)}' is the only open scene, and Unity always keeps one.",
                    "Open or create another scene first; open_scene or create_scene without 'additive' replaces it.");
            }

            var result = new SceneChangeResult();
            Save(Check(context, new List<Scene> { target }, unsaved, result), result);
            if (target == SceneManager.GetActiveScene())
            {
                SceneManager.SetActiveScene(loaded.First(s => s != target));
            }

            var name = SceneAccess.NameOf(target);
            if (!EditorSceneManager.CloseScene(target, true))
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not close the scene '{name}'.", "The reason is in the Unity console.");
            }

            return Finish(result, null);
        }

        [BridgeTool(
            "set_active_scene",
            "Makes an open scene the active one: new objects go there. Not available in Play Mode.",
            Category = Category, Modes = ToolModes.Edit, UsesUndo = false)]
        public static SceneChangeResult SetActiveScene(
            ToolContext context,
            [ToolParam("Name, path or #index of the open scene.")] string scene)
        {
            var target = SceneAccess.Find(scene);
            if (!SceneManager.SetActiveScene(target))
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed, $"Unity did not make '{SceneAccess.NameOf(target)}' the active scene.", "The reason is in the Unity console.");
            }

            return Finish(new SceneChangeResult(), null);
        }

        private static SceneChangeResult Finish(SceneChangeResult result, Scene? scene)
        {
            result.Scenes = SceneAccess.Describe();
            if (scene != null)
            {
                var index = SceneAccess.Loaded().IndexOf(scene.Value);
                result.Scene = index >= 0 ? result.Scenes[index] : null;
            }

            return result;
        }

        /// <summary>
        /// Decides about the scenes that are about to close: those with changes are refused, given up, or returned to be saved.
        /// Changes nothing. What could stop the tool later is checked here too, because a saved scene stays saved.
        /// </summary>
        private static List<Scene> Check(ToolContext context, List<Scene> closing, UnsavedMode mode, SceneChangeResult result)
        {
            var dirty = closing.Where(s => s.isDirty).ToList();
            if (dirty.Count == 0)
            {
                return dirty;
            }

            var names = string.Join(", ", dirty.Select(s => $"'{SceneAccess.NameOf(s)}'" + (s.path.Length > 0 ? $" ({s.path})" : " (never saved)")));
            switch (mode)
            {
                case UnsavedMode.Fail:
                    throw new ToolException(
                        ToolErrorCodes.SceneDirty,
                        $"These scenes have unsaved changes: {names}.",
                        "Call again with unsaved=save to save them, or unsaved=discard to lose the changes. A scene that has never been saved needs save_scene with a path first.");
                case UnsavedMode.Save:
                    var unnamed = dirty.Where(s => s.path.Length == 0).ToList();
                    if (unnamed.Count > 0)
                    {
                        throw new ToolException(
                            ToolErrorCodes.SceneDirty,
                            $"These scenes have never been saved, so there is no file to save them to: {string.Join(", ", unnamed.Select(s => $"'{SceneAccess.NameOf(s)}'"))}.",
                            "Call save_scene with a path for each, or use unsaved=discard.");
                    }

                    foreach (var scene in dirty)
                    {
                        RequireCanSave(scene);
                    }

                    context.Demand(AccessLevel.AssetWrite);
                    return dirty;
                default:
                    result.Discarded.AddRange(dirty.Select(SceneAccess.NameOf));
                    return new List<Scene>();
            }
        }

        private static void RequireCanSave(Scene scene)
        {
            var problem = !AssetPaths.IsInProject(scene.path) ? "it is in a package that is installed from another place"
                : !Directory.Exists(Path.GetDirectoryName(AssetPaths.FullPath(scene.path))!) ? "its folder is gone"
                : null;
            if (problem != null)
            {
                throw new ToolException(
                    ToolErrorCodes.SceneDirty,
                    $"The scene '{scene.path}' has unsaved changes and cannot be saved to its file: {problem}. Nothing was saved or closed.",
                    "Call save_scene with another path, or use unsaved=discard to lose the changes.");
            }

            AssetPaths.RequireWritable(scene.path);
        }

        /// <summary>
        /// Writes the work that the user had not saved. It is not a change of this tool, so it is not in its journal: an undo, or the
        /// rollback of a failed call, would bring back the file without that work, after the scene with it was closed.
        /// </summary>
        private static void Save(List<Scene> scenes, SceneChangeResult result)
        {
            foreach (var scene in scenes)
            {
                if (!EditorSceneManager.SaveScene(scene))
                {
                    throw new ToolException(
                        ToolErrorCodes.ToolFailed,
                        $"Unity could not save the scene '{SceneAccess.NameOf(scene)}' to '{scene.path}'. No scene was closed, and its changes are still there."
                        + (result.Saved.Count > 0 ? $" Saved before it, and they stay so: {string.Join(", ", result.Saved)}." : ""),
                        "The reason is in the Unity console.");
                }

                result.Saved.Add(scene.path);
            }
        }

        private static void RequireSceneFile(string path)
        {
            if (!(path ?? "").Trim().EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{path}' is not a scene file.", "A scene path ends with .unity, such as Assets/Scenes/Forest.unity.");
            }
        }
    }
}
