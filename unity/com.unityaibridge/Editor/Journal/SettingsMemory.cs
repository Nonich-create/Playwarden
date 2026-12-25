#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditorInternal;

namespace UnityAiBridge.Editor.Journal
{
    /// <summary>
    /// Unity keeps the settings of the project in objects in memory and writes the files of ProjectSettings from them: a file that is put
    /// back is not read again. This gives the objects what the file holds. Main thread only.
    /// </summary>
    internal static class SettingsMemory
    {
        private const string PlayerFile = "ProjectSettings/ProjectSettings.asset";

        /// <summary>The folder is the project that the editor has open.</summary>
        internal static bool IsOpenProject(string projectRoot)
        {
            var open = Path.GetDirectoryName(UnityEngine.Application.dataPath);
            return open != null
                   && string.Equals(Path.GetFullPath(open).TrimEnd('/', '\\'), Path.GetFullPath(projectRoot).TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase);
        }

        /// <param name="projectRoot">Only the open project has objects in memory.</param>
        /// <param name="restored">Paths relative to the project; those that are not .asset files of ProjectSettings are left alone.</param>
        public static void Reload(string projectRoot, IEnumerable<string> restored)
        {
            if (!IsOpenProject(projectRoot))
            {
                return;
            }

            foreach (var file in restored.Where(f => f.StartsWith("ProjectSettings/", StringComparison.OrdinalIgnoreCase) && f.EndsWith(".asset", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    var live = AssetDatabase.LoadAllAssetsAtPath(file).Where(o => o != null).ToList();
                    if (live.Count == 0)
                    {
                        continue;
                    }

                    var saved = InternalEditorUtility.LoadSerializedFileAndForget(file);
                    foreach (var target in live)
                    {
                        var source = saved.FirstOrDefault(s => s != null && s != target && s.GetType() == target.GetType());
                        if (source != null)
                        {
                            EditorUtility.CopySerialized(source, target);
                            EditorUtility.ClearDirty(target);
                        }
                    }

                    // They would stay in the editor as a second manager of each kind.
                    saved.Where(s => s != null && !live.Contains(s)).ToList().ForEach(UnityEngine.Object.DestroyImmediate);
                    if (string.Equals(file, PlayerFile, StringComparison.OrdinalIgnoreCase))
                    {
                        // SettingsSections.Save imports this file after a write: the asset database must know the file that is back too, or a later
                        // refresh reads it again at a time nobody chose, over changes made since.
                        AssetDatabase.ImportAsset(file);
                        AssetDatabase.LoadAllAssetsAtPath(file).Where(o => o != null).ToList().ForEach(EditorUtility.ClearDirty);
                    }

                    AgentSignals.RaiseSettingsRead(file);
                    BridgeLog.Trace($"The settings of the editor are read again from {file}.");
                }
                catch (Exception e)
                {
                    // The file is back: only the editor still has the old values, until it writes them over the file or is restarted.
                    BridgeLog.Error($"The settings of the editor could not be read again from {file}.", e);
                }
            }
        }
    }
}
