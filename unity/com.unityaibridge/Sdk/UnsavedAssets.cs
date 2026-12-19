#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Sdk
{
    /// <summary>
    /// Assets that are changed only in the memory of the editor, such as by the user in the Inspector. Unity does not say that a save was
    /// refused: the objects just stay dirty, so whoever saves them looks here once more. Scenes are not among them. Main thread only.
    /// </summary>
    internal static class UnsavedAssets
    {
        /// <param name="isIncluded">Takes an asset path, or the path of a file in ProjectSettings.</param>
        public static List<string> Find(Func<string, bool> isIncluded)
        {
            return Resources.FindObjectsOfTypeAll<Object>().Where(o => EditorUtility.IsPersistent(o) && EditorUtility.IsDirty(o) && CanBeSaved(o))
                .Select(AssetDatabase.GetAssetPath).Where(isIncluded).Distinct().ToList();
        }

        // What an importer has made is never written into its file, so a change of it in the memory is nobody's work that could be kept.
        private static bool CanBeSaved(Object target)
        {
            return target is AssetImporter || AssetDatabase.IsNativeAsset(target)
                   || AssetDatabase.GetAssetPath(target).EndsWith(".prefab", StringComparison.OrdinalIgnoreCase);
        }
    }
}
