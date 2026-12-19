#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityAiBridge.Editor.Security
{
    /// <summary>
    /// The switches of the access levels, categories and tools. The page in Preferences and the window of the bridge show the same
    /// ones, and both change the same <see cref="AccessPolicy"/>. Main thread.
    /// </summary>
    internal sealed class AccessView
    {
        private readonly AccessPolicy _policy;
        private readonly List<(Toggle Toggle, Func<bool> Read)> _levels = new List<(Toggle, Func<bool>)>();
        private readonly List<(Toggle Toggle, Func<bool> Read, VisualElement? Content)> _tools = new List<(Toggle, Func<bool>, VisualElement?)>();

        public AccessView(AccessPolicy policy)
        {
            _policy = policy;
        }

        /// <summary>How many tools the last <see cref="AddTools"/> has listed.</summary>
        public int ListedTools { get; private set; }

        public void AddLevels(VisualElement parent)
        {
            _levels.Clear();
            foreach (AccessLevel level in Enum.GetValues(typeof(AccessLevel)))
            {
                var captured = level;
                var toggle = Switch(level.ToString(), Explain(level), _policy.IsLevelEnabled(level), on => _policy.SetLevel(captured, on));
                _levels.Add((toggle, () => _policy.IsLevelEnabled(captured)));
                parent.Add(toggle);
                var warning = Warn(level);
                if (warning != null)
                {
                    // To be read without pointing at anything: who turns it on must know it.
                    var label = new Label(warning) { name = "warning-" + level };
                    label.AddToClassList("warn");
                    label.style.whiteSpace = WhiteSpace.Normal;
                    label.style.marginLeft = 18;
                    label.style.marginBottom = 4;
                    parent.Add(label);
                }
            }
        }

        /// <summary>Lists the tools by category. Whatever was added before by this method is not removed: clear the parent first.</summary>
        /// <param name="filter">Only the tools whose name or category contains it, and the categories of such tools.</param>
        public void AddTools(VisualElement parent, ToolRegistry? registry, string filter = "")
        {
            _tools.Clear();
            ListedTools = 0;
            if (registry == null || registry.Tools.Count == 0)
            {
                parent.Add(new Label("No tools are registered."));
                return;
            }

            // The parts of a tool of the server have one switch.
            var visible = registry.Tools
                .GroupBy(t => t.PublicName, StringComparer.Ordinal).Select(g => g.First())
                .Where(t => filter.Length == 0
                            || t.PublicName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0
                            || t.Category.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();
            foreach (var category in visible.GroupBy(t => t.Category, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                var key = category.Key;
                var tools = new VisualElement();
                tools.style.marginLeft = 18;
                tools.style.marginBottom = 6;
                tools.SetEnabled(_policy.IsCategoryEnabled(key));
                foreach (var tool in category.OrderBy(t => t.PublicName, StringComparer.Ordinal))
                {
                    var name = tool.PublicName;
                    var toggle = Switch(name, $"Needs {tool.Needs}", _policy.IsToolEnabled(name), on => _policy.SetTool(name, on));
                    _tools.Add((toggle, () => _policy.IsToolEnabled(name), null));
                    tools.Add(toggle);
                    ListedTools++;
                }

                var header = Switch(key, "All tools of the category", _policy.IsCategoryEnabled(key), on =>
                {
                    _policy.SetCategory(key, on);
                    tools.SetEnabled(on);
                });
                header.style.unityFontStyleAndWeight = FontStyle.Bold;
                _tools.Add((header, () => _policy.IsCategoryEnabled(key), tools));
                parent.Add(header);
                parent.Add(tools);
            }

            if (ListedTools == 0)
            {
                parent.Add(new Label("No tool matches."));
            }
        }

        /// <summary>Shows what the policy says now, for a switch that was turned elsewhere, such as on the page in Preferences.</summary>
        public void Sync()
        {
            foreach (var (toggle, read) in _levels)
            {
                toggle.SetValueWithoutNotify(read());
            }

            foreach (var (toggle, read, content) in _tools)
            {
                var value = read();
                toggle.SetValueWithoutNotify(value);
                content?.SetEnabled(value);
            }
        }

        internal static string Explain(AccessLevel level)
        {
            switch (level)
            {
                case AccessLevel.ReadOnly: return "Read the project, scenes and the console";
                case AccessLevel.SceneWrite: return "Change objects in open scenes";
                case AccessLevel.AssetWrite: return "Create, change and delete assets";
                case AccessLevel.ScriptWrite: return "Create and change scripts";
                case AccessLevel.ProjectSettingsWrite: return "Change project settings";
                case AccessLevel.PackageManagement: return "Install and remove packages";
                case AccessLevel.BuildExecution: return "Build the project";
                case AccessLevel.CodeExecution: return "Run any C# code in the editor, with all its rights: the other levels do not limit it";
                case AccessLevel.Administrative: return "Restore checkpoints and manage the bridge";
                default: return "";
            }
        }

        /// <summary>What the name of a level does not tell: with these two an agent gets round all other switches. Null for the others.</summary>
        internal static string? Warn(AccessLevel level)
        {
            switch (level)
            {
                case AccessLevel.ScriptWrite:
                    return "A script runs in the editor with all its rights as soon as Unity has compiled it, so this level gets round all other switches: "
                        + "such a script can change files, settings and these switches too. Turn it off for an agent that you do not trust with that.";
                case AccessLevel.CodeExecution:
                    return "The code runs at once with all rights of the editor: files, network, other programs. The other switches do not limit it.";
                default:
                    return null;
            }
        }

        private static Toggle Switch(string name, string explanation, bool value, Action<bool> changed)
        {
            // The text goes to the right of the box: names of tools are longer than the label column.
            var toggle = new Toggle { name = name, text = name, tooltip = explanation, value = value };
            toggle.RegisterValueChangedCallback(e => changed(e.newValue));
            return toggle;
        }
    }
}
