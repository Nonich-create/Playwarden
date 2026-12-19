#nullable enable

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// The player sees all canvases and panels of a display at once, and the tools that look at a UI before the game runs take one of them.
    /// This says what else is there. Main thread only.
    /// </summary>
    internal static class OtherScreens
    {
        public const string NotInPicture = "The player sees on the same display also what the picture does not show";

        private const int MaxNames = 8;

        /// <param name="shown">The topmost canvas that the tool takes.</param>
        /// <param name="lead">What the tool does not do with the others, as the beginning of a sentence.</param>
        /// <returns>Null when there is nothing else on the display.</returns>
        public static string? Note(Canvas shown, string lead)
        {
            return Note(shown.gameObject, DisplayOf(shown), $"Canvas '{shown.name}'", shown.sortingOrder, shown, null, lead);
        }

        /// <param name="shown">The panel that the tool takes, with all its documents.</param>
        /// <param name="document">A document of it.</param>
        /// <param name="lead">What the tool does not do with the others, as the beginning of a sentence.</param>
        /// <returns>Null when there is nothing else on the display.</returns>
        public static string? Note(PanelSettings shown, UIDocument document, string lead)
        {
            return Note(document.gameObject, shown.targetDisplay, "This panel", shown.sortingOrder, null, shown, lead);
        }

        /// <summary>The settings of the document, or of the document it is nested in.</summary>
        public static PanelSettings? SettingsOf(UIDocument document)
        {
            return document.GetComponentsInParent<UIDocument>(true).Select(d => d.panelSettings).LastOrDefault(s => s != null);
        }

        /// <summary>False for a panel in the 3D world. The class has no public member for it in this version of Unity.</summary>
        public static bool IsOnScreen(PanelSettings settings)
        {
            return !(new SerializedObject(settings).FindProperty("m_RenderMode")?.intValue is { } mode && mode != 0);
        }

        /// <summary>The documents of the open scenes that are not nested in another one; not those of Prefab Mode.</summary>
        public static IEnumerable<UIDocument> RootDocuments(bool withInactive)
        {
            return Object.FindObjectsByType<UIDocument>(withInactive ? FindObjectsInactive.Include : FindObjectsInactive.Exclude, FindObjectsSortMode.None)
                .Where(d => IsOfScene(d.gameObject) && d.GetComponentsInParent<UIDocument>(true).Length == 1);
        }

        public static string NameOf(Component component)
        {
            return ScenePaths.Of(component.transform) ?? component.name;
        }

        public static string Order(float order)
        {
            return "sorting order " + order.ToString("0.##", CultureInfo.InvariantCulture);
        }

        private static string? Note(GameObject owner, int display, string name, float order, Canvas? canvas, PanelSettings? panel, string lead)
        {
            if (!IsOfScene(owner))
            {
                // Prefab Mode shows the prefab alone.
                return null;
            }

            var canvases = Object.FindObjectsByType<Canvas>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)
                .Where(c => c != canvas && c.isRootCanvas && c.enabled && c.renderMode != RenderMode.WorldSpace && IsOfScene(c.gameObject) && DisplayOf(c) == display
                            && c.GetComponentsInChildren<CanvasRenderer>(false).Length > 0)
                .Select(c => (Order: (float)c.sortingOrder, Text: $"Canvas '{NameOf(c)}' ({Order(c.sortingOrder)}{(IsOfCamera(c) ? ", drawn by a camera, so below those that are not" : "")})"));
            var panels = RootDocuments(false).Where(d => d.isActiveAndEnabled && d.visualTreeAsset != null && d.panelSettings != null && d.panelSettings != panel)
                .GroupBy(d => d.panelSettings)
                .Where(g => g.Key.targetDisplay == display && g.Key.targetTexture == null && IsOnScreen(g.Key))
                .Select(g => (Order: g.Key.sortingOrder, Text: $"UI Toolkit panel '{g.Key.name}' of {string.Join(", ", g.Select(d => $"'{NameOf(d)}'").OrderBy(n => n, System.StringComparer.Ordinal))} ({Order(g.Key.sortingOrder)})"));
            var all = canvases.Concat(panels).OrderBy(o => o.Order).ThenBy(o => o.Text, System.StringComparer.Ordinal).Select(o => o.Text).ToList();
            if (all.Count == 0)
            {
                return null;
            }

            var more = all.Count > MaxNames ? $"; and {all.Count - MaxNames} more" : "";
            return $"{lead}: {string.Join("; ", all.Take(MaxNames))}{more}. {name} has the {Order(order)}{(canvas != null && IsOfCamera(canvas) ? " and is drawn by a camera" : "")}; "
                   + "a higher one lies above a lower one.";
        }

        // Without a camera Unity draws such a canvas as an overlay.
        private static bool IsOfCamera(Canvas canvas)
        {
            return canvas.renderMode == RenderMode.ScreenSpaceCamera && canvas.worldCamera != null;
        }

        private static int DisplayOf(Canvas canvas)
        {
            return IsOfCamera(canvas) ? canvas.worldCamera.targetTexture == null ? canvas.worldCamera.targetDisplay : -1 : canvas.targetDisplay;
        }

        private static bool IsOfScene(GameObject go)
        {
            return go.scene.IsValid() && !EditorSceneManager.IsPreviewScene(go.scene) && (go.hideFlags & HideFlags.DontSave) == 0;
        }
    }
}
