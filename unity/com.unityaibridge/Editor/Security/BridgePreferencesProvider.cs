#nullable enable

using UnityAiBridge.Editor.Registry;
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
            page.Add(new Label("Window > Unity AI Bridge shows what agents do, has the same switches and the Emergency Stop button."));

            var view = new AccessView(policy);
            page.Add(Header("Access levels", 13));
            view.AddLevels(page);

            page.Add(Header("Tools", 13));
            view.AddTools(page, registry);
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
    }
}
