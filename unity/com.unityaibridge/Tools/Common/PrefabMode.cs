#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor.SceneManagement;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// The prefab that the user has open in Prefab Mode. What is not saved there is in no file, and when Unity has to close it,
    /// it asks the user in a modal window: until the answer the editor does nothing for the agent.
    /// </summary>
    internal static class PrefabMode
    {
        /// <summary>For tools after which Unity goes back to the scenes.</summary>
        /// <exception cref="ToolException">There are unsaved changes.</exception>
        public static void RequireSaved(string reason)
        {
            if (Unsaved() is { } path)
            {
                throw Refuse(path, reason);
            }
        }

        /// <summary>For tools that copy, move or delete files.</summary>
        /// <param name="paths">Assets and folders.</param>
        /// <param name="reason">Why the changes stand in the way.</param>
        /// <exception cref="ToolException">One of the assets, or an asset in one of the folders, has unsaved changes.</exception>
        public static void RequireSaved(IEnumerable<string> paths, string reason)
        {
            if (Unsaved() is { } open
                && paths.Any(p => string.Equals(open, p, StringComparison.OrdinalIgnoreCase) || open.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase)))
            {
                throw Refuse(open, reason);
            }
        }

        // Only the prefab that was opened last can have them: Unity asks about the others when it leaves them.
        private static string? Unsaved()
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            return stage != null && stage.scene.isDirty ? stage.assetPath : null;
        }

        private static ToolException Refuse(string path, string reason)
        {
            return new ToolException(
                ToolErrorCodes.SceneDirty,
                $"The prefab '{path}' is open in Prefab Mode with unsaved changes, and {reason}. Nothing was changed.",
                "Ask the user to save the prefab or to discard the changes, then call again.");
        }
    }
}
