#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// Which version of the files in ProjectSettings the editor has in its memory. Git may put another file there, and Unity reads it only when it
    /// refreshes: whoever writes the settings of the editor before that would lose it. Main thread only.
    /// </summary>
    internal sealed class SettingsFiles : AssetPostprocessor
    {
        private const string KeyPrefix = "UnityAiBridge.SettingsFile.";

        private static readonly HashSet<string> Known = new HashSet<string>(SettingsSections.All.Select(s => s.File)) { BuildTools.BuildSettingsFile };

        [InitializeOnLoadMethod]
        private static void OnLoad()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
            {
                return;
            }

            AgentSignals.SettingsRead += file =>
            {
                if (Known.Contains(file))
                {
                    Remember(file);
                }
            };

            // Unity has just read them. A reload of the scripts does not read them again, so what is known stays.
            foreach (var file in Known.Where(f => SessionState.GetString(KeyPrefix + f, "").Length == 0))
            {
                Remember(file);
            }
        }

        private static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
        {
            foreach (var file in imported.Where(f => Known.Contains(f)))
            {
                Remember(file);
            }
        }

        /// <summary>The editor has read this file, or has written it.</summary>
        public static void Remember(string file)
        {
            SessionState.SetString(KeyPrefix + file, Print(file));
        }

        /// <summary>Makes sure that writing the settings of the editor into the file loses nothing: a newer file is read first.</summary>
        /// <exception cref="ToolException">The file and the editor both have changes that the other one does not have. Nothing was changed.</exception>
        public static void RequireCurrent(string file)
        {
            if (SessionState.GetString(KeyPrefix + file, "") == Print(file))
            {
                return;
            }

            var live = AssetDatabase.LoadAllAssetsAtPath(file).Where(o => o != null).ToList();
            if (live.Any(EditorUtility.IsDirty) && SettingsSections.Differs(file))
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"{file} was changed on the disk, such as by git, and the editor has changes of the same settings that are not saved. Nothing was changed.",
                    "The user decides which ones to keep: File > Save Project keeps those of the editor; recompile makes Unity read the changed files and drops those of the editor. Then repeat the call.");
            }

            AssetDatabase.ImportAsset(file);
            Remember(file);
            ToolLog.Trace($"{file} was changed on the disk and is read again.");
        }

        private static string Print(string file)
        {
            var full = SettingsSections.FullPath(file);
            return File.Exists(full) ? Secrets.Fingerprint(File.ReadAllText(full)) : "none";
        }

        private sealed class Saves : AssetModificationProcessor
        {
            private static string[] OnWillSaveAssets(string[] paths)
            {
                var files = paths.Where(p => Known.Contains(p)).ToArray();
                if (files.Length > 0)
                {
                    // Unity writes them after this returns.
                    void After()
                    {
                        EditorApplication.update -= After;
                        foreach (var file in files)
                        {
                            Remember(file);
                        }
                    }

                    EditorApplication.update += After;
                }

                return paths;
            }
        }
    }
}
