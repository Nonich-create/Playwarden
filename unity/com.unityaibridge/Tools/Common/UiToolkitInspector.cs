#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// The UI of UI Toolkit in the game: the elements that can have the focus. What lies on top of an element is asked of all panels
    /// over the screen and of the EventSystem, which is what the player's click would meet. Main thread only.
    /// </summary>
    internal sealed class UiToolkitInspector : IRuntimeUiInspector
    {
        private const string Separator = "::";

        public bool Owns(string target)
        {
            return target.Contains(Separator);
        }

        public void Collect(ToolContext context, List<RuntimeUiElement> into)
        {
            foreach (var document in UiPanels.Documents().OrderBy(d => ScenePaths.Of(d.transform) ?? "", StringComparer.Ordinal))
            {
                var root = document.rootVisualElement;
                var map = root?.panel != null ? PanelMap.Of(root.panel) : null;
                if (root == null || map == null)
                {
                    continue;
                }

                Visit(context, root, PrefixOf(context, document) + Separator, null, map.Value, into);
            }
        }

        public RuntimeUiElement Find(ToolContext context, string target)
        {
            var at = target.IndexOf(Separator, StringComparison.Ordinal);
            var owner = target.Substring(0, at);
            var chain = target.Substring(at + Separator.Length).Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var found = context.Objects.Resolve<Object>(owner);
            var go = found is Component component ? component.gameObject : found as GameObject;
            var documents = go != null ? go.GetComponents<UIDocument>().Where(d => d != null && d.rootVisualElement?.panel != null).ToList() : null;
            if (documents == null || documents.Count == 0 || chain.Length == 0)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{owner}' is not an object with a UIDocument that is shown, or the path has no element after '{Separator}'.",
                    "Take the path from list_interactive_ui: the object, '::', the names of the elements, joined with '/'.");
            }

            foreach (var document in documents)
            {
                var element = document.rootVisualElement;
                foreach (var segment in chain)
                {
                    element = element == null ? null : ChildrenOf(element).FirstOrDefault(c => c.Segment == segment).Element;
                }

                if (element != null)
                {
                    var map = PanelMap.Of(element.panel);
                    return map != null
                        ? Build(context, element, target, map.Value, true)!
                        : throw new ToolException(ToolErrorCodes.ToolFailed, $"The panel of '{target}' cannot be mapped to the screen.");
                }
            }

            throw new ToolException(
                ToolErrorCodes.ObjectNotFound,
                $"The UIDocument of '{owner}' has no element '{string.Join("/", chain)}'.",
                "The names come from the UXML or the code; take the path from list_interactive_ui. Elements without a name are called by their class.");
        }

        private static string PrefixOf(ToolContext context, UIDocument document)
        {
            return ScenePaths.Of(document.transform) ?? context.Objects.GetId(document.gameObject);
        }

        // The children of an element with the names that lead to them: the name, or the class when there is none,
        // and [n] for the n-th one of the same name (the first has no number).
        private static List<(string Segment, VisualElement Element)> ChildrenOf(VisualElement parent)
        {
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            var result = new List<(string, VisualElement)>();
            foreach (var child in parent.hierarchy.Children())
            {
                var name = (string.IsNullOrEmpty(child.name) ? child.GetType().Name : child.name).Replace('/', '_');
                seen.TryGetValue(name, out var count);
                seen[name] = count + 1;
                result.Add((count == 0 ? name : $"{name}[{count}]", child));
            }

            return result;
        }

        // gate: the element whose descendants may be listed, when an element above is listed and has parts of its own.
        private static void Visit(
            ToolContext context, VisualElement parent, string path, VisualElement? gate, PanelMap map, List<RuntimeUiElement> into)
        {
            foreach (var (segment, child) in ChildrenOf(parent))
            {
                var childPath = path.EndsWith(Separator, StringComparison.Ordinal) ? path + segment : path + "/" + segment;
                var allowed = gate == null || child == gate || gate.Contains(child);
                var listed = allowed && IsInteractive(child) ? Build(context, child, childPath, map, false) : null;
                if (listed != null)
                {
                    into.Add(listed);
                }

                // The inside of a button or a text field is not a thing of its own. A scroll view or a foldout holds the game's elements.
                var inside = child.contentContainer;
                if (listed != null && inside == child)
                {
                    continue;
                }

                Visit(context, child, childPath, listed != null ? inside : gate, map, into);
            }
        }

        private static bool IsInteractive(VisualElement element)
        {
            return element.focusable
                   && element.resolvedStyle.display != DisplayStyle.None
                   && element.resolvedStyle.visibility == Visibility.Visible
                   && element.worldBound.width > 0
                   && element.worldBound.height > 0;
        }

        /// <param name="always">Also when the middle is not on the screen: the element is then not clickable.</param>
        /// <returns>Null when the middle of the element is not on the screen.</returns>
        private static RuntimeUiElement? Build(ToolContext context, VisualElement element, string path, PanelMap map, bool always)
        {
            var bound = element.worldBound;
            var middle = map.ToScreen(bound.center);
            var onScreen = ScreenPoints.IsOnScreen(middle);
            if (!onScreen && !always)
            {
                return null;
            }

            var a = map.ToScreen(bound.min);
            var b = map.ToScreen(bound.max);
            var info = new UiElement
            {
                Path = path,
                System = RuntimeUi.UiToolkit,
                Kind = RuntimeUi.LowerFirst(element.GetType().Name),
                Text = RuntimeUi.Clean((element as TextElement)?.text ?? element.Query<TextElement>().First()?.text),
                Rect = RuntimeUi.ToRect(Rect.MinMaxRect(Mathf.Min(a.x, b.x), Mathf.Min(a.y, b.y), Mathf.Max(a.x, b.x), Mathf.Max(a.y, b.y))),
                Interactable = element.enabledInHierarchy
            };
            var problems = new List<string>();
            if (!onScreen)
            {
                problems.Add($"Its middle is not on the screen of the game ({Mathf.RoundToInt(middle.x)}, {Mathf.RoundToInt(middle.y)}).");
            }
            else
            {
                // What the player's click meets: a panel gives the topmost element that takes a pick at the point.
                var top = element.panel.Pick(bound.center);
                var first = UiPanels.TopAt(middle);
                var over = RuntimeUi.EventSystems?.ObjectOver(element.panel, middle);
                if (over != null || (first != null && first.panel != element.panel))
                {
                    info.BlockedBy = over != null ? ScenePaths.Of(over.transform) ?? context.Objects.GetId(over) : PathOf(context, first!);
                    problems.Add($"It is covered by '{info.BlockedBy}'.");
                }
                else if (top == null || top == element || element.Contains(top))
                {
                    if (top == null)
                    {
                        problems.Add("Nothing takes a click at its middle: its picking mode is Ignore, or it is clipped.");
                    }
                }
                else if (top.Contains(element))
                {
                    problems.Add($"Nothing of the element takes a click at its middle: '{top.name}' that holds it does, so it is clipped or its picking mode is Ignore.");
                }
                else
                {
                    info.BlockedBy = PathOf(context, top);
                    problems.Add($"It is covered by '{info.BlockedBy}'.");
                }
            }

            if (!info.Interactable)
            {
                problems.Add("It is disabled.");
            }

            info.Clickable = problems.Count == 0;
            info.Note = problems.Count > 0 ? string.Join(" ", problems) : null;
            return new RuntimeUiElement(info, onScreen ? middle : (Vector2?)null);
        }

        /// <summary>The path of an element, as the list gives it.</summary>
        internal static string PathOf(ToolContext context, VisualElement element)
        {
            // The document that has it, and of documents inside one another the nearest. A popup is in none: it lies beside them in the panel.
            var document = UiPanels.Documents()
                .Where(d => d.rootVisualElement?.panel == element.panel && d.rootVisualElement != null)
                .OrderByDescending(d => Contains(d.rootVisualElement, element))
                .ThenByDescending(d => DepthOf(d.rootVisualElement))
                .FirstOrDefault();
            var root = document != null && Contains(document.rootVisualElement, element) ? document.rootVisualElement : element.panel.visualTree;
            var parts = new List<string>();
            for (var node = element; node != null && node != root && node.hierarchy.parent != null; node = node.hierarchy.parent)
            {
                var siblings = ChildrenOf(node.hierarchy.parent);
                parts.Add(siblings[siblings.FindIndex(s => s.Element == node)].Segment);
            }

            parts.Reverse();
            return (document != null ? PrefixOf(context, document) : element.panel.visualTree.name) + Separator + string.Join("/", parts);
        }

        private static bool Contains(VisualElement root, VisualElement element)
        {
            return root == element || root.Contains(element);
        }

        private static int DepthOf(VisualElement element)
        {
            var depth = 0;
            for (var node = element.hierarchy.parent; node != null; node = node.hierarchy.parent)
            {
                depth++;
            }

            return depth;
        }

        /// <summary>The map between the screen and the panel: both ways, as long as it is a plain scaling.</summary>
        private readonly struct PanelMap
        {
            private readonly Vector2 _origin;
            private readonly Vector2 _scale;
            private readonly float _height;

            private PanelMap(Vector2 origin, Vector2 scale, float height)
            {
                _origin = origin;
                _scale = scale;
                _height = height;
            }

            /// <returns>Null for a panel that is not drawn on the screen as a plain scaling, such as one in the 3D world.</returns>
            public static PanelMap? Of(IPanel panel)
            {
                // RuntimePanelUtils takes the point from the top left of the screen.
                var height = ScreenPoints.Size.y;
                var zero = RuntimePanelUtils.ScreenToPanel(panel, Vector2.zero);
                var right = RuntimePanelUtils.ScreenToPanel(panel, Vector2.right);
                var down = RuntimePanelUtils.ScreenToPanel(panel, Vector2.up);
                var scale = new Vector2(right.x - zero.x, down.y - zero.y);
                return Mathf.Abs(scale.x) < 1e-5f || Mathf.Abs(scale.y) < 1e-5f ? (PanelMap?)null : new PanelMap(zero, scale, height);
            }

            public Vector2 ToScreen(Vector2 panelPoint)
            {
                var x = (panelPoint.x - _origin.x) / _scale.x;
                var fromTop = (panelPoint.y - _origin.y) / _scale.y;
                return new Vector2(x, _height - fromTop);
            }
        }
    }
}
