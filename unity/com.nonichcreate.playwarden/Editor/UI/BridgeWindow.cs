#nullable enable

using Playwarden.Editor.Registry;
using Playwarden.Editor.Security;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace Playwarden.Editor.UI
{
    /// <summary>
    /// Window > Playwarden: what the agents do in this editor, the history of their commands, the switches of what they may do,
    /// the checkpoints to return to, and the buttons that stop the agents.
    /// </summary>
    internal sealed class BridgeWindow : EditorWindow
    {
        public const string MenuPath = "Window/Playwarden";
        public const string UxmlPath = "Packages/com.nonichcreate.playwarden/Editor/UI/BridgeWindow.uxml";
        public const string UssPath = "Packages/com.nonichcreate.playwarden/Editor/UI/BridgeWindow.uss";

        private BridgePanel? _panel;

        // A restored checkpoint may reload the scripts, and the answer is on the page where the user pressed the button.
        [SerializeField] private string _page = BridgePanel.StatePage;

        /// <summary>How many windows are subscribed to the updates of the editor; for tests.</summary>
        internal static int Subscribed { get; private set; }

        /// <summary>For tests: the panel of this window.</summary>
        internal BridgePanel? Panel => _panel;

        [MenuItem(MenuPath)]
        public static void Open()
        {
            var window = GetWindow<BridgeWindow>();
            window.titleContent = new GUIContent("Playwarden");
            window.minSize = new Vector2(420, 360);
            window.Show();
        }

        /// <summary>Fills the root of a window with the elements of the window of the bridge.</summary>
        /// <returns>False when the files of the window are not found.</returns>
        internal static bool Load(VisualElement root)
        {
            var tree = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(UxmlPath);
            var style = AssetDatabase.LoadAssetAtPath<StyleSheet>(UssPath);
            if (tree == null)
            {
                root.Add(new Label($"{UxmlPath} is not found: the package com.nonichcreate.playwarden is not installed under this name."));
                return false;
            }

            tree.CloneTree(root);
            if (style != null)
            {
                root.styleSheets.Add(style);
            }

            return true;
        }

        /// <summary>Called by Unity when the window is created and after every script reload.</summary>
        public void CreateGUI()
        {
            rootVisualElement.Clear();
            if (!Load(rootVisualElement))
            {
                return;
            }

            _panel = new BridgePanel(
                rootVisualElement, AccessPolicy.Current, () => BridgeBootstrap.Host, () => BridgeBootstrap.TryBegin() ? BridgeBootstrap.Host : null,
                () => ToolRegistry.Current);
            _panel.Select(_page);
        }

        private void OnEnable()
        {
            // The subscription lives as long as the window: OnDisable lets it go, also when the window is closed.
            EditorApplication.update += Poll;
            Subscribed++;
        }

        private void OnDisable()
        {
            EditorApplication.update -= Poll;
            Subscribed--;
            _page = _panel?.Page ?? _page;
        }

        // Unity tells that a tab was hidden or shown. If it never does, the window is taken for visible, which costs one comparison.
        private void OnBecameVisible()
        {
            SetVisible(true);
        }

        private void OnBecameInvisible()
        {
            SetVisible(false);
        }

        internal void SetVisible(bool visible)
        {
            if (_panel != null)
            {
                _panel.Visible = visible;
            }
        }

        internal void Poll()
        {
            _panel?.Poll();
        }
    }
}
