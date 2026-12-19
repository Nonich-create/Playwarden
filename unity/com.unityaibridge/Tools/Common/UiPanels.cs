#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// The panels of UI Toolkit that lie over the screen of the game, in the order in which Unity offers a click to them:
    /// the one with the highest sort order first. Main thread only.
    /// </summary>
    internal static class UiPanels
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        public static IEnumerable<UIDocument> Documents()
        {
            return Object.FindObjectsByType<UIDocument>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Where(d => d.isActiveAndEnabled);
        }

        /// <summary>The element that gets a click at the point of the screen, from all the panels or from those that are allowed.</summary>
        public static VisualElement? TopAt(Vector2 point, Func<IPanel, bool>? allowed = null)
        {
            return Documents()
                .Where(d => d.panelSettings != null && d.panelSettings.targetDisplay == Display.activeEditorGameViewTarget)
                .Select(d => (Panel: d.rootVisualElement?.panel, Order: d.panelSettings.sortingOrder))
                .Where(p => p.Panel != null && IsFlat(p.Panel) && (allowed == null || allowed(p.Panel)))
                .GroupBy(p => p.Panel)
                .Select(g => g.First())
                .OrderByDescending(p => p.Order)
                .ThenByDescending(p => CreationOf(p.Panel!))
                .Select(p => Pick(p.Panel!, point))
                .FirstOrDefault(e => e != null);
        }

        private static VisualElement? Pick(IPanel panel, Vector2 point)
        {
            // RuntimePanelUtils takes the point from the top left of the screen.
            var inPanel = RuntimePanelUtils.ScreenToPanel(panel, new Vector2(point.x, ScreenPoints.Size.y - point.y));
            // This is how a game says that the point is not on the panel, when it draws the panel into a texture.
            return float.IsNaN(inPanel.x) || float.IsNaN(inPanel.y) ? null : panel.Pick(inPanel);
        }

        // The package tells neither: a panel in the 3D world is asked by rays, and of two panels of the same order the later one is on top.
        private static bool IsFlat(IPanel panel)
        {
            return panel.GetType().GetProperty("isFlat", Any)?.GetValue(panel) is not false;
        }

        private static int CreationOf(IPanel panel)
        {
            return panel.GetType().GetField("resolvedSortingIndex", Any)?.GetValue(panel) is int index ? index : 0;
        }
    }
}
