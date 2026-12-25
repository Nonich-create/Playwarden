#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    /// <summary>One part of Project Settings and the file that holds it.</summary>
    internal sealed class SettingsSection
    {
        public SettingsSection(string name, string file, string typeName)
        {
            Name = name;
            File = file;
            TypeName = typeName;
        }

        /// <summary>The name that an agent uses.</summary>
        public string Name { get; }

        /// <summary>Relative to the project.</summary>
        public string File { get; }

        /// <summary>The class of the object that Unity makes of the file.</summary>
        public string TypeName { get; }
    }

    /// <summary>The sections of Project Settings, their files, the live objects of the editor, and what is not shown or needs a restart.</summary>
    internal static class SettingsSections
    {
        public static readonly IReadOnlyList<SettingsSection> All = new[]
        {
            new SettingsSection("Player", "ProjectSettings/ProjectSettings.asset", "PlayerSettings"),
            new SettingsSection("Quality", "ProjectSettings/QualitySettings.asset", "QualitySettings"),
            new SettingsSection("Physics", "ProjectSettings/DynamicsManager.asset", "PhysicsManager"),
            new SettingsSection("Physics2D", "ProjectSettings/Physics2DSettings.asset", "Physics2DSettings"),
            new SettingsSection("Time", "ProjectSettings/TimeManager.asset", "TimeManager"),
            new SettingsSection("Graphics", "ProjectSettings/GraphicsSettings.asset", "GraphicsSettings"),
            new SettingsSection("TagsAndLayers", "ProjectSettings/TagManager.asset", "TagManager"),
            new SettingsSection("Input", "ProjectSettings/InputManager.asset", "InputManager"),
            new SettingsSection("Audio", "ProjectSettings/AudioManager.asset", "AudioManager"),
            new SettingsSection("Editor", "ProjectSettings/EditorSettings.asset", "EditorSettings")
        };

        // Values that must not reach an agent or a log: keystore passwords and the like.
        private static readonly Regex Secret = new Regex(
            "password|passwd|passphrase|passcode|secret|token|credential|private_?key|api_?key|update_?key|netlib_?key|keystorepass|keyaliaspass",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex Index = new Regex("\\[[0-9]+\\]", RegexOptions.CultureInvariant);

        // Fields that the editor reads only when it starts, and fields that start a compilation. Compared without 'm_' and in lower case.
        private static readonly Dictionary<string, HashSet<string>> RestartFields = new Dictionary<string, HashSet<string>>
        {
            ["Player"] = new HashSet<string> { "activeinputhandler", "buildtargetgraphicsapis", "activecolorspace" },
            ["Editor"] = new HashSet<string> { "serializationmode", "assetpipelinemode" }
        };

        private static readonly Dictionary<string, HashSet<string>> RecompileFields = new Dictionary<string, HashSet<string>>
        {
            ["Player"] = new HashSet<string>
            {
                "scriptingdefinesymbols", "allowunsafecode", "additionalcompilerarguments", "apicompatibilitylevel", "apicompatibilitylevelperplatform", "suppresscommonwarnings"
            }
        };

        // Fields that let in foreign code, or switch code of the project on: the level for settings is not enough for them.
        private static readonly Dictionary<string, Dictionary<string, AccessLevel>> PowerfulFields = new Dictionary<string, Dictionary<string, AccessLevel>>
        {
            ["Player"] = new Dictionary<string, AccessLevel>
            {
                // Arguments can name an analyzer, a plugin of a compiler or a file to link, and that code runs.
                ["additionalcompilerarguments"] = AccessLevel.CodeExecution,
                ["additionalil2cppargs"] = AccessLevel.CodeExecution,
                ["switchcompilerflags"] = AccessLevel.CodeExecution,
                ["webglemscriptenargs"] = AccessLevel.CodeExecution,
                ["webglmodulesdirectory"] = AccessLevel.CodeExecution,
                ["aotoptions"] = AccessLevel.CodeExecution,
                ["monoenv"] = AccessLevel.CodeExecution,
                ["scriptingdefinesymbols"] = AccessLevel.ScriptWrite,
                ["allowunsafecode"] = AccessLevel.ScriptWrite
            },
            ["Editor"] = new Dictionary<string, AccessLevel>
            {
                // The server gets the assets of the project and gives the editor imported ones.
                ["cacheservermode"] = AccessLevel.CodeExecution,
                ["cacheserverendpoint"] = AccessLevel.CodeExecution
            }
        };

        /// <summary>Demands the levels that these paths need on top of the one for settings. Call it before the first change.</summary>
        /// <exception cref="ToolException">A level is off.</exception>
        public static void DemandLevels(ToolContext context, SettingsSection section, IEnumerable<string> paths)
        {
            if (!PowerfulFields.TryGetValue(section.Name, out var fields))
            {
                return;
            }

            foreach (var path in paths)
            {
                if (fields.TryGetValue(RootOf(path), out var level))
                {
                    context.Demand(level);
                }
            }
        }

        // The name of the field that a path starts in: without its index, without m_, in lower case.
        private static string RootOf(string path)
        {
            var first = Index.Replace(path.Trim(), "").Split('.')[0].Trim().ToLowerInvariant();
            return first.StartsWith("m_", StringComparison.Ordinal) ? first.Substring(2) : first;
        }

        /// <exception cref="ToolException">There is no such section; the hint names them.</exception>
        public static SettingsSection Find(string name)
        {
            var key = Normalize(name ?? "");
            return All.FirstOrDefault(s => Normalize(s.Name) == key) ?? throw new ToolException(
                ToolErrorCodes.InvalidArguments,
                $"There is no settings section '{name}'.",
                $"Sections: {string.Join(", ", All.Select(s => s.Name))}. list_settings shows which of them the project has.");
        }

        public static string FullPath(string file)
        {
            return Path.Combine(Path.GetDirectoryName(Application.dataPath)!, file);
        }

        public static bool Exists(SettingsSection section)
        {
            return System.IO.File.Exists(FullPath(section.File));
        }

        /// <summary>The object that the editor holds in memory for the section. Main thread only.</summary>
        /// <exception cref="ToolException">The project has no file for the section, or Unity does not load it.</exception>
        public static Object Live(SettingsSection section)
        {
            if (!Exists(section))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"This project has no file {section.File}, so there is nothing to read or change in '{section.Name}'.",
                    "Unity writes the file when the section is first changed in Project Settings, or when its package or module is installed.");
            }

            var objects = AssetDatabase.LoadAllAssetsAtPath(section.File).Where(o => o != null).ToList();
            return objects.FirstOrDefault(o => o.GetType().Name == section.TypeName) ?? objects.FirstOrDefault()
                   ?? throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity has not loaded {section.File}.", "The reason may be in the Unity console.");
        }

        public static bool IsSecret(string path)
        {
            return Secret.IsMatch(path);
        }

        /// <summary>Removes the values of secrets from what was read, and names their paths.</summary>
        public static List<string> Strip(JObject read)
        {
            var hidden = new List<string>();
            if (read["value"] is JObject value)
            {
                Strip(value, "", hidden);
            }

            if (read["types"] is JObject types)
            {
                foreach (var name in types.Properties().Where(p => IsSecret(p.Name)).Select(p => p.Name).ToList())
                {
                    types.Remove(name);
                }
            }

            return hidden;
        }

        private static void Strip(JToken token, string path, List<string> hidden)
        {
            switch (token)
            {
                case JObject obj:
                    foreach (var property in obj.Properties().ToList())
                    {
                        var child = path.Length == 0 ? property.Name : path + "." + property.Name;
                        if (IsSecret(property.Name))
                        {
                            hidden.Add(child);
                            property.Remove();
                        }
                        else
                        {
                            Strip(property.Value, child, hidden);
                        }
                    }

                    break;
                case JArray array:
                    for (var i = 0; i < array.Count; i++)
                    {
                        Strip(array[i], path + "[" + i + "]", hidden);
                    }

                    break;
            }
        }

        /// <summary>Says which of the changed paths need the editor to be started again, and which start a compilation.</summary>
        public static void Classify(SettingsSection section, IEnumerable<string> paths, List<string> restart, List<string> recompile)
        {
            foreach (var path in paths)
            {
                var first = RootOf(path);
                if (RestartFields.TryGetValue(section.Name, out var restartSet) && restartSet.Contains(first))
                {
                    restart.Add(path);
                }

                if (RecompileFields.TryGetValue(section.Name, out var recompileSet) && recompileSet.Contains(first))
                {
                    recompile.Add(path);
                }
            }
        }

        /// <summary>
        /// Writes the settings of the editor into the file of the section. Unity writes the files of ProjectSettings only when it is closed, and
        /// SaveAssetIfDirty does not do it for them. This also saves what the user has changed in Project Settings and has not saved: call it before
        /// the first copy for an undo, otherwise a restored file would take that work away. Main thread only.
        /// </summary>
        /// <exception cref="ToolException">The file could not be written.</exception>
        public static void Save(Object target, SettingsSection section)
        {
            var full = FullPath(section.File);
            var text = Serialize(target, section.File, out var live);
            var old = System.IO.File.ReadAllText(full);
            if (old.Replace("\r\n", "\n") != text)
            {
                FileSwap.Write(full, new System.Text.UTF8Encoding(false).GetBytes(old.Contains("\r\n") ? text.Replace("\n", "\r\n") : text));

                // Otherwise Unity reads the player settings from the changed file at the next change of them, and that change is lost
                // (seen with the color space). Only this section: importing AudioManager writes an assert to the console.
                if (section.Name == "Player")
                {
                    AssetDatabase.ImportAsset(section.File);
                }
            }

            SettingsFiles.Remember(section.File);

            // Saved: otherwise an undo takes the objects for work of the user that is not saved.
            live.ForEach(EditorUtility.ClearDirty);
        }

        /// <summary>The file does not have what the editor has in its memory. Main thread only.</summary>
        public static bool Differs(string file)
        {
            return System.IO.File.ReadAllText(FullPath(file)).Replace("\r\n", "\n") != Serialize(null, file, out _);
        }

        // The text that Unity would write now, with the line ends of Unix.
        private static string Serialize(Object? target, string file, out List<Object> live)
        {
            live = AssetDatabase.LoadAllAssetsAtPath(file).Where(o => o != null).ToList();
            if (target != null && !live.Contains(target))
            {
                live.Add(target);
            }

            // Unity refuses to write objects that belong to an asset: the copies from the file do not.
            var known = live;
            var copies = InternalEditorUtility.LoadSerializedFileAndForget(file).Where(o => o != null).ToArray();
            var full = FullPath(file);
            var temp = Path.Combine(Path.GetDirectoryName(full)!, "..", "Temp", "UnityAiBridge-" + Path.GetFileName(full));
            try
            {
                var written = copies.Where(c => known.Any(l => l.GetType() == c.GetType())).ToArray();
                foreach (var copy in written)
                {
                    EditorUtility.CopySerialized(known.First(l => l.GetType() == copy.GetType()), copy);
                }

                if (written.Length == 0)
                {
                    throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not read {file} to write it.", "The reason may be in the Unity console.");
                }

                // Through a temporary file: a file whose content is the same is not touched, and the line ends of the file stay.
                Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
                InternalEditorUtility.SaveToSerializedFileAndForget(copies, temp, true);
                return System.IO.File.ReadAllText(temp).Replace("\r\n", "\n");
            }
            finally
            {
                System.IO.File.Delete(temp);

                // They would stay in the editor as a second manager of each kind.
                copies.Where(c => c != null && !known.Contains(c)).ToList().ForEach(Object.DestroyImmediate);
            }
        }

        private static string Normalize(string name)
        {
            return new string(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        }
    }
}
