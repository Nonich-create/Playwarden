#nullable enable

using System;
using System.Linq;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityAiBridge.Editor.Security
{
    /// <summary>The page Preferences > AI Bridge, where the user decides what agents may do.</summary>
    internal static class BridgePreferencesProvider
    {
        public const string Path = "Preferences/AI Bridge";

        [SettingsProvider]
        private static SettingsProvider Create()
        {
            return new SettingsProvider(Path, SettingsScope.User)
            {
                label = "AI Bridge",
                keywords = new[] { "AI", "Bridge", "MCP", "Claude", "Access" },
                activateHandler = (_, root) => Fill(root, AccessPolicy.Current, ToolRegistry.Current)
            };
        }

        internal static void Fill(VisualElement root, AccessPolicy policy, ToolRegistry? registry)
        {
            var page = new ScrollView();
            page.style.paddingLeft = 10;
            page.style.paddingTop = 4;
            root.Add(page);

            page.Add(Header("AI Bridge", 19));
            page.Add(new Label("These settings apply to the open project only."));

            page.Add(Header("Access levels", 13));
            foreach (AccessLevel level in Enum.GetValues(typeof(AccessLevel)))
            {
                page.Add(Switch(level.ToString(), Explain(level), policy.IsLevelEnabled(level), on => policy.SetLevel(level, on)));
            }

            page.Add(Header("Tools", 13));
            if (registry == null || registry.Tools.Count == 0)
            {
                page.Add(new Label("No tools are registered."));
                return;
            }

            foreach (var category in registry.Tools.GroupBy(t => t.Category, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key))
            {
                var tools = new VisualElement();
                tools.style.marginLeft = 18;
                tools.style.marginBottom = 6;
                tools.SetEnabled(policy.IsCategoryEnabled(category.Key));
                foreach (var tool in category)
                {
                    tools.Add(Switch(tool.Name, $"Needs {tool.Access}", policy.IsToolEnabled(tool.Name),
                        on => policy.SetTool(tool.Name, on)));
                }

                var header = Switch(category.Key, "All tools of the category", policy.IsCategoryEnabled(category.Key), on =>
                {
                    policy.SetCategory(category.Key, on);
                    tools.SetEnabled(on);
                });
                header.style.unityFontStyleAndWeight = FontStyle.Bold;
                page.Add(header);
                page.Add(tools);
            }
        }

        private static Label Header(string text, int size)
        {
            var label = new Label(text);
            label.style.fontSize = size;
            label.style.unityFontStyleAndWeight = FontStyle.Bold;
            label.style.marginTop = 8;
            label.style.marginBottom = 4;
            return label;
        }

        private static Toggle Switch(string name, string explanation, bool value, Action<bool> changed)
        {
            // The text goes to the right of the box: names of tools are longer than the label column.
            var toggle = new Toggle { name = name, text = name, tooltip = explanation, value = value };
            toggle.RegisterValueChangedCallback(e => changed(e.newValue));
            return toggle;
        }

        private static string Explain(AccessLevel level)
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
                case AccessLevel.CodeExecution: return "Run any C# code in the editor";
                case AccessLevel.Administrative: return "Restore checkpoints and manage the bridge";
                default: return "";
            }
        }
    }
}
