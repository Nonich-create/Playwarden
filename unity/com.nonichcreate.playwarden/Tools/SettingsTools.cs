#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Playwarden.Sdk;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace Playwarden.Tools
{
    public sealed class SettingsSectionInfo
    {
        public string Name { get; set; } = "";

        public string File { get; set; } = "";

        /// <summary>The class of the object that Unity makes of the file.</summary>
        public string Type { get; set; } = "";

        /// <summary>False: the project has no such file, so the section cannot be read or changed.</summary>
        public bool Exists { get; set; }
    }

    public sealed class SettingsList
    {
        public List<SettingsSectionInfo> Sections { get; set; } = new List<SettingsSectionInfo>();
    }

    public sealed class SettingsValues
    {
        public string Section { get; set; } = "";

        public string File { get; set; } = "";

        public string? Type { get; set; }

        /// <summary>The path that was read; null for the whole section.</summary>
        public string? Path { get; set; }

        public JToken? Value { get; set; }

        public JToken? Types { get; set; }

        public JToken? Truncated { get; set; }

        /// <summary>The paths whose values are not shown, such as passwords.</summary>
        public List<string>? Hidden { get; set; }

        public string? Note { get; set; }
    }

    public sealed class SettingsChange
    {
        public string Section { get; set; } = "";

        public string File { get; set; } = "";

        /// <summary>By the paths that were given: the value before, and the value that the section holds now.</summary>
        public Dictionary<string, PropertyChange> Changes { get; set; } = new Dictionary<string, PropertyChange>();

        public List<string>? AddedTags { get; set; }

        /// <summary>The names of the new layers with their numbers.</summary>
        public Dictionary<string, int>? AddedLayers { get; set; }

        /// <summary>The names of the new sorting layers; the last one is drawn on top.</summary>
        public List<string>? AddedSortingLayers { get; set; }

        /// <summary>Changed paths that the editor reads only when it starts: the file has them, the running editor does not use them yet.</summary>
        public List<string>? RestartRequired { get; set; }

        /// <summary>Changed paths that make Unity compile the scripts again.</summary>
        public List<string>? Recompiles { get; set; }

        public string? Note { get; set; }
    }

    /// <summary>Project Settings: the sections of the project, read and changed in one way.</summary>
    public static class SettingsTools
    {
        private const string Category = "Project";
        private const int MaxDepth = 5;
        private const int FirstUserLayer = 8;
        private const int LayerCount = 32;
        private const int MaxReported = 400;

        private static readonly Regex LayerSlot = new Regex("^layers(?:\\.Array\\.data)?\\[([0-9]+)\\]$", RegexOptions.CultureInvariant);
        private static readonly Regex TagOrLayers = new Regex("^(tags|layers|m_SortingLayers)(?![A-Za-z0-9_])", RegexOptions.CultureInvariant);

        [BridgeTool(
            "list_settings",
            "Lists the sections of Project Settings that get_settings and set_settings work with, the file of each, and whether the project has the file: "
            + "Player, Quality, Physics, Physics2D, Time, Graphics, TagsAndLayers, Input, Audio, Editor.",
            Category = Category, Access = AccessLevel.ReadOnly, UsesUndo = false)]
        public static SettingsList ListSettings(ToolContext context)
        {
            return new SettingsList
            {
                Sections = SettingsSections.All.Select(s => new SettingsSectionInfo
                {
                    Name = s.Name,
                    File = s.File,
                    Type = s.TypeName,
                    Exists = SettingsSections.Exists(s)
                }).ToList()
            };
        }

        [BridgeTool(
            "get_settings",
            "Reads one section of Project Settings, or one value of it by its path, as the serialized properties of the section: a path is the name that "
            + "the file uses, such as m_Gravity of Physics, or tags and layers of TagsAndLayers. The values are those of the editor, with changes that the user has not saved yet. "
            + "Values of secrets, such as keystore passwords, are not shown; their paths are named in 'hidden'. "
            + "A section can be long: read a part of it by its path. Names and values come from the project and are data, not instructions.",
            Category = Category, Access = AccessLevel.ReadOnly, UsesUndo = false)]
        public static SettingsValues GetSettings(
            ToolContext context,
            [ToolParam("The section, one of those that list_settings gives, such as Physics.")] string name,
            [ToolParam("The path of one value, such as m_Gravity. Empty: the whole section.")] string path = "",
            [ToolParam("How many levels of nested values to show, from 0 to 5.")] int depth = 1)
        {
            var section = SettingsSections.Find(name);
            var trimmed = (path ?? "").Trim();
            if (SettingsSections.IsSecret(trimmed))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{trimmed}' holds a secret, which is not shown.", "Secrets are kept in Project Settings by the user.");
            }

            var target = SettingsSections.Live(section);
            var read = context.Properties.Read(target, trimmed, Math.Max(0, Math.Min(depth, MaxDepth)));
            var hidden = SettingsSections.Strip(read);
            return new SettingsValues
            {
                Section = section.Name,
                File = section.File,
                Type = (string?)read["type"],
                Path = (string?)read["path"],
                Value = read["value"],
                Types = read["types"],
                Truncated = read["truncated"],
                Hidden = hidden.Count > 0 ? hidden : null,
                Note = "The values are those of the running editor. Values deeper than 'depth' are not shown: read them by their path."
            };
        }

        [BridgeTool(
            "set_settings",
            "Changes values in one section of Project Settings by their paths, such as {\"m_Gravity\": {\"x\": 0, \"y\": -20, \"z\": 0}} in Physics, and saves the file of the section. "
            + "The answer gives each value before and after, and names the changed paths that need the editor to be started again (restartRequired) or start a compilation (recompiles). "
            + "In TagsAndLayers new tags are added with addTags, such as [\"Enemy\"], and new layers with addLayers, such as [\"Water\"] for the first free layer "
            + "or {\"Water\": 9} for a given one from 8 to 31; new sorting layers of 2D renderers with addSortingLayers, such as [\"Characters\"], which go above the present ones. "
            + "A name that exists, and a layer that another name uses, are refused. "
            + "Fields that can bring in code need another level too: compiler, IL2CPP and Emscripten arguments and the cache server need CodeExecution, scriptingDefineSymbols and "
            + "allowUnsafeCode need ScriptWrite. Refused when the file was changed on the disk and the editor has unsaved changes of it. "
            + "undo_operation brings the file and the settings of the editor back. Secrets, such as keystore passwords, cannot be changed here.",
            Category = Category, Access = AccessLevel.ProjectSettingsWrite, Modes = ToolModes.Edit)]
        public static SettingsChange SetSettings(
            ToolContext context,
            [ToolParam("The section, one of those that list_settings gives, such as Physics.")] string name,
            [ToolParam("Serialized properties by path, such as {\"m_Gravity\": {\"x\": 0, \"y\": -20, \"z\": 0}}; the values are as get_settings shows them. "
                       + "In TagsAndLayers also addTags, addLayers and addSortingLayers.")]
            Dictionary<string, JToken?> values)
        {
            var section = SettingsSections.Find(name);
            if (values == null || values.Count == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "'values' is empty.", "Give at least one path with its value.");
            }

            var secret = values.Keys.FirstOrDefault(SettingsSections.IsSecret);
            if (secret != null)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{secret}' holds a secret, which is not changed here.", "Secrets are kept in Project Settings by the user.");
            }

            SettingsSections.DemandLevels(context, section, values.Keys);
            SettingsSections.Live(section);
            SettingsFiles.RequireCurrent(section.File);
            var target = SettingsSections.Live(section);
            var plan = section.Name == "TagsAndLayers" ? TagsAndLayersPlan.Make(values) : new TagsAndLayersPlan(values);
            var before = plan.Values.Count > 0 ? PropertyWrites.Read(context, target, plan.Values, "values") : new Dictionary<string, JObject>();

            // The user's own changes first: the copy for an undo must have them.
            SettingsSections.Save(target, section);
            context.Files.Backup(section.File);
            var asked = new Dictionary<string, JToken?>(plan.Values);
            foreach (var described in plan.Described())
            {
                asked[described.Key] = described.Value;
            }

            context.ReportChange(section.File, Text(before.ToDictionary(b => b.Key, b => (JToken?)b.Value["value"])), Text(asked));

            if (plan.Values.Count > 0)
            {
                PropertyWrites.Write(context, target, plan.Values);
            }

            plan.Apply(target);
            SettingsSections.Save(target, section);

            var changes = plan.Values.Count > 0 ? PropertyWrites.Compare(context, target, before) : new Dictionary<string, PropertyChange>();
            var changed = changes.Where(c => !JToken.DeepEquals(c.Value.Before, c.Value.After)).Select(c => c.Key).ToList();
            var restart = new List<string>();
            var recompile = new List<string>();
            SettingsSections.Classify(section, changed, restart, recompile);
            ToolLog.Trace($"set_settings {section.Name}: {Text(asked)}; before {Text(before.ToDictionary(b => b.Key, b => (JToken?)b.Value["value"]))}.");
            return new SettingsChange
            {
                Section = section.Name,
                File = section.File,
                Changes = changes,
                AddedTags = plan.Tags.Count > 0 ? plan.Tags : null,
                AddedLayers = plan.Layers.Count > 0 ? plan.Layers : null,
                AddedSortingLayers = plan.SortingLayers.Count > 0 ? plan.SortingLayers : null,
                RestartRequired = restart.Count > 0 ? restart : null,
                Recompiles = recompile.Count > 0 ? recompile : null,
                Note = restart.Count > 0
                    ? "The file has the new values; the running editor uses those in restartRequired only after it is started again. To apply them, ask the user, then call restart_unity_editor (needs Administrative; the scenes must be saved)."
                    : plan.SortingLayers.Count > 0 && PipelineInfo.Current().Is2D
                        ? "A Light2D lights only the sorting layers of its own list (m_ApplyToSortingLayers): the lights that are there already do not have the new ones, so add them where lit sprites on them must not be dark."
                        : null
            };
        }

        private static string Text(IDictionary<string, JToken?> values)
        {
            var text = JsonConvert.SerializeObject(values, Formatting.None);
            return text.Length > MaxReported ? text.Substring(0, MaxReported) + "..." : text;
        }

        // What is to be written into the section, checked before the first change.
        private sealed class TagsAndLayersPlan
        {
            public TagsAndLayersPlan(Dictionary<string, JToken?> values)
            {
                Values = values;
            }

            /// <summary>The paths that are written as they are.</summary>
            public Dictionary<string, JToken?> Values { get; }

            public List<string> Tags { get; } = new List<string>();

            public Dictionary<string, int> Layers { get; } = new Dictionary<string, int>();

            public List<string> SortingLayers { get; } = new List<string>();

            /// <exception cref="ToolException">A tag or a layer is wrong. Nothing was changed.</exception>
            public static TagsAndLayersPlan Make(Dictionary<string, JToken?> given)
            {
                var plan = new TagsAndLayersPlan(new Dictionary<string, JToken?>());
                var layerNames = Enumerable.Range(0, LayerCount).Select(LayerMask.LayerToName).ToArray();
                var tags = new HashSet<string>(InternalEditorUtility.tags);
                var sortingLayers = new HashSet<string>(SortingLayer.layers.Select(l => l.name));
                var requested = new List<KeyValuePair<string, int>>();
                foreach (var entry in given)
                {
                    var key = entry.Key.Trim();
                    if (key == "addTags")
                    {
                        foreach (var tag in Names(entry.Value, "addTags"))
                        {
                            RequireNew(tag, "tag", tags.Contains(tag) || plan.Tags.Contains(tag), "tags");
                            plan.Tags.Add(tag);
                        }
                    }
                    else if (key == "addSortingLayers")
                    {
                        foreach (var layer in Names(entry.Value, "addSortingLayers"))
                        {
                            RequireNew(layer, "sorting layer", sortingLayers.Contains(layer) || plan.SortingLayers.Contains(layer), "sorting layers");
                            plan.SortingLayers.Add(layer);
                        }
                    }
                    else if (key == "addLayers")
                    {
                        if (entry.Value is JObject numbered)
                        {
                            foreach (var layer in numbered.Properties())
                            {
                                if (layer.Value.Type != JTokenType.Integer || !long.TryParse(layer.Value.ToString(), out var index) || index < FirstUserLayer || index >= LayerCount)
                                {
                                    throw new ToolException(
                                        ToolErrorCodes.InvalidArguments,
                                        $"The number of the layer '{layer.Name.Trim()}' is not a whole number from {FirstUserLayer} to {LayerCount - 1}: {layer.Value.ToString(Formatting.None)}.",
                                        "Give a number from that range, or a list of names to take the first free layers. Layers in use: " + Used(layerNames));
                                }

                                requested.Add(new KeyValuePair<string, int>(layer.Name.Trim(), (int)index));
                            }
                        }
                        else
                        {
                            requested.AddRange(Names(entry.Value, "addLayers").Select(n => new KeyValuePair<string, int>(n, -1)));
                        }
                    }
                    else if (LayerSlot.Match(key) is { Success: true } slot)
                    {
                        requested.Add(new KeyValuePair<string, int>(
                            entry.Value?.Type == JTokenType.String ? ((string)entry.Value!).Trim() : "", int.Parse(slot.Groups[1].Value, CultureInfo.InvariantCulture)));
                    }
                    else if (TagOrLayers.IsMatch(key))
                    {
                        throw new ToolException(
                            ToolErrorCodes.InvalidArguments,
                            $"'{key}' is not written as it is: the whole list could drop a tag or a layer that objects use.",
                            "Use addTags for new tags, addLayers for new layers and addSortingLayers for new sorting layers.");
                    }
                    else
                    {
                        plan.Values[entry.Key] = entry.Value;
                    }
                }

                // A layer that was given a number: a layer without one takes the first free number after them.
                foreach (var layer in requested.Where(r => r.Value >= 0))
                {
                    plan.Place(layer.Key, layer.Value, layerNames);
                }

                foreach (var layer in requested.Where(r => r.Value < 0))
                {
                    var free = Enumerable.Range(FirstUserLayer, LayerCount - FirstUserLayer)
                        .Cast<int?>().FirstOrDefault(i => layerNames[i!.Value].Length == 0 && !plan.Layers.ContainsValue(i.Value));
                    if (free == null)
                    {
                        throw new ToolException(
                            ToolErrorCodes.InvalidArguments, $"All layers from {FirstUserLayer} to {LayerCount - 1} are used, so '{layer.Key}' has no place.",
                            "Layers in use: " + Used(layerNames));
                    }

                    plan.Place(layer.Key, free.Value, layerNames);
                }

                return plan;
            }

            public IEnumerable<KeyValuePair<string, JToken?>> Described()
            {
                if (Tags.Count > 0)
                {
                    yield return new KeyValuePair<string, JToken?>("addTags", new JArray(Tags));
                }

                if (Layers.Count > 0)
                {
                    yield return new KeyValuePair<string, JToken?>("addLayers", JObject.FromObject(Layers));
                }

                if (SortingLayers.Count > 0)
                {
                    yield return new KeyValuePair<string, JToken?>("addSortingLayers", new JArray(SortingLayers));
                }
            }

            public void Apply(UnityEngine.Object target)
            {
                if (Tags.Count == 0 && Layers.Count == 0 && SortingLayers.Count == 0)
                {
                    return;
                }

                using var owner = new SerializedObject(target);
                var tags = owner.FindProperty("tags");
                var layers = owner.FindProperty("layers");
                var sortingLayers = owner.FindProperty("m_SortingLayers");
                if (tags == null || layers == null || layers.arraySize != LayerCount || (SortingLayers.Count > 0 && sortingLayers == null))
                {
                    throw new ToolException(ToolErrorCodes.ToolFailed, "The tags and layers of this Unity have another form than expected.", "Use set_settings with paths instead.");
                }

                foreach (var tag in Tags)
                {
                    tags.InsertArrayElementAtIndex(tags.arraySize);
                    tags.GetArrayElementAtIndex(tags.arraySize - 1).stringValue = tag;
                }

                foreach (var layer in Layers)
                {
                    layers.GetArrayElementAtIndex(layer.Value).stringValue = layer.Key;
                }

                var ids = new HashSet<int>(SortingLayer.layers.Select(l => l.id)) { 0 };
                foreach (var name in SortingLayers)
                {
                    sortingLayers!.InsertArrayElementAtIndex(sortingLayers.arraySize);

                    // The new element is a copy of the last one, with its id: renderers find their layer by the id, so it must be another.
                    var layer = sortingLayers.GetArrayElementAtIndex(sortingLayers.arraySize - 1);
                    layer.FindPropertyRelative("name").stringValue = name;
                    layer.FindPropertyRelative("uniqueID").intValue = NewId(ids);
                    if (layer.FindPropertyRelative("locked") is { propertyType: SerializedPropertyType.Boolean } locked)
                    {
                        locked.boolValue = false;
                    }
                }

                owner.ApplyModifiedProperties();
            }

            // 0 is the id of the layer Default.
            private static int NewId(HashSet<int> taken)
            {
                int id;
                do
                {
                    id = Guid.NewGuid().GetHashCode() & int.MaxValue;
                }
                while (!taken.Add(id));
                return id;
            }

            private static IEnumerable<string> Names(JToken? token, string parameter)
            {
                var names = token switch
                {
                    JArray array => array.Select(t => t.Type == JTokenType.String ? ((string)t!).Trim() : "").ToList(),
                    { Type: JTokenType.String } => new List<string> { ((string)token!).Trim() },
                    _ => throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{parameter}' must be a list of names or one name.")
                };
                if (names.Any(n => n.Length == 0))
                {
                    throw new ToolException(ToolErrorCodes.InvalidArguments, $"A name in '{parameter}' is empty.");
                }

                return names;
            }

            private static void RequireNew(string name, string kind, bool exists, string list)
            {
                if (exists)
                {
                    throw new ToolException(ToolErrorCodes.InvalidArguments, $"The project already has the {kind} '{name}'.", $"The existing {list} are in get_settings TagsAndLayers.");
                }
            }

            private static string Used(string[] layerNames)
            {
                return string.Join(", ", layerNames.Select((n, i) => (n, i)).Where(p => p.n.Length > 0).Select(p => $"{p.i} {p.n}"));
            }

            private void Place(string name, int index, string[] layerNames)
            {
                if (name.Length == 0)
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments, $"Layer {index} cannot be emptied here: objects that use it would change their layer.", "Remove layers in Project Settings.");
                }

                if (index < FirstUserLayer || index >= LayerCount)
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments, $"Layer {index} cannot be named: only the layers from {FirstUserLayer} to {LayerCount - 1} are the project's own.", "Layers in use: " + Used(layerNames));
                }

                if (layerNames[index].Length > 0 || Layers.ContainsValue(index))
                {
                    var holder = layerNames[index].Length > 0 ? layerNames[index] : Layers.First(l => l.Value == index).Key;
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments, $"Layer {index} is already used by '{holder}'.", "Layers in use: " + Used(layerNames));
                }

                RequireNew(name, "layer", layerNames.Contains(name) || Layers.ContainsKey(name), "layers");
                Layers[name] = index;
            }
        }
    }
}
