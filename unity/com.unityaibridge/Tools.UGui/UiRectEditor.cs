#nullable enable

using System;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools.UGui
{
    /// <summary>The place of an element after set_rect_transform, as the RectTransform now holds it.</summary>
    public sealed class RectTransformResult
    {
        public string Id { get; set; } = "";

        /// <summary>Null when no path leads to the object.</summary>
        public string? Path { get; set; }

        public Vector2 AnchorMin { get; set; }

        public Vector2 AnchorMax { get; set; }

        public Vector2 Pivot { get; set; }

        /// <summary>From the anchor to the pivot of the element.</summary>
        public Vector2 AnchoredPosition { get; set; }

        /// <summary>The size that is added to the distance between the anchors. For anchors in one point it is the size.</summary>
        public Vector2 SizeDelta { get; set; }

        /// <summary>The size that the element has now, in units of the canvas.</summary>
        public Vector2 Size { get; set; }

        public string? Note { get; set; }
    }

    /// <summary>Changes the RectTransform of one element of uGUI. The maths is in <see cref="AnchorPresets"/>; here are the checks and the writes.</summary>
    internal static class UiRectEditor
    {
        private static readonly string[] Members = { "anchor", "offset", "size", "pivot" };

        public static RectTransformResult Apply(ToolContext context, string target, JToken?[] given)
        {
            var problems = new UiProblems();
            var source = new JObject();
            for (var i = 0; i < Members.Length; i++)
            {
                if (given[i] is { Type: not JTokenType.Null } value)
                {
                    source[Members[i]] = value;
                }
            }

            if (source.Count == 0)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    "Nothing to change: 'anchor', 'offset', 'size' and 'pivot' are all empty.",
                    "Give at least one of them. To read the place of elements, use get_ui_layout.");
            }

            var wanted = UiNode.ParseRectOf(source, problems);
            problems.Throw();

            var found = context.Objects.Resolve<Object>(target);
            var go = found is Component component ? component.gameObject : found as GameObject;
            if (go == null || !(go.transform is RectTransform))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{target}' is {(go == null ? "a " + found.GetType().Name + ", not an object" : "an object without a RectTransform")}: it is no element of a UI.",
                    "Give an element that is below a Canvas.");
            }

            go = SceneAccess.Editable(context, go, target);
            var rect = (RectTransform)go.transform;
            var parent = rect.parent as RectTransform;
            var name = ToolLog.Short(go.name);
            if (parent == null)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{target}' has no parent that it could be anchored to: it is the top of its hierarchy, and a canvas on the screen covers the screen by itself.",
                    "Change an element below the canvas. For the Canvas itself use set_component_property.");
            }

            var current = RectValues.Of(rect);
            var inLayout = parent.TryGetComponent<LayoutGroup>(out var group) && group.enabled
                           && !(go.TryGetComponent<LayoutElement>(out var existing) && existing.ignoreLayout);
            if (inLayout)
            {
                if (wanted.Anchor != null || wanted.Position != null || wanted.HasMargins)
                {
                    problems.Add(
                        "arguments",
                        $"the layout of its parent '{parent.name}' gives '{name}' its place, so 'anchor' and 'offset' have no meaning",
                        hint: "Give 'size' to change the size of the element, or put LayoutElement.ignoreLayout on it with set_component_property.");
                }
            }
            else
            {
                foreach (var problem in AnchorPresets.Check(wanted, wanted.Anchor ?? current.Anchor))
                {
                    problems.Add("arguments", problem);
                }
            }

            problems.Throw();

            // The rectangle of the parent is what the anchors are parts of: it must be what the player sees.
            Canvas.ForceUpdateCanvases();
            LayoutRebuilder.ForceRebuildLayoutImmediate(parent);
            var values = current;
            string? note = null;
            if (!inLayout && wanted.Anchor is { } anchor && (anchor.Min != current.Anchor.Min || anchor.Max != current.Anchor.Max))
            {
                if (wanted.Pivot == null && (wanted.Position != null || wanted.HasMargins || wanted.HasSize))
                {
                    // The place is given, so it means what it means in build_ui: from the corner of the anchor to the same corner of the element.
                    wanted.Pivot = anchor.Pivot;
                }

                values = Reanchor(current, anchor, parent.rect.size);
                if (parent.rect.size.x <= 0 || parent.rect.size.y <= 0)
                {
                    note = "The parent has no size yet, so the place on the screen could not be kept. Check it with get_ui_layout.";
                }
            }

            var after = AnchorPresets.Place(
                wanted,
                inLayout ? (current.Anchor.Min == current.Anchor.Max ? current.Anchor : AnchorPresets.Center) : wanted.Anchor ?? current.Anchor,
                values,
                rect.rect.size,
                rect.rect.size);
            Undo.RecordObject(rect, "Set RectTransform of " + go.name);
            after.WriteTo(rect);
            if (inLayout && wanted.HasSize
                && SizeInLayout(rect, wanted, false, go.name, () => go.TryGetComponent<LayoutElement>(out var element)
                    ? RecordedElement(element)
                    : (LayoutElement)ComponentAccess.Add(context, go, typeof(LayoutElement))) is { } layoutNote)
            {
                note = layoutNote;
            }

            SceneAccess.MarkDirty(go);
            if (inLayout)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(parent);
            }

            ToolLog.Trace($"set_rect_transform '{name}': anchors {rect.anchorMin}-{rect.anchorMax}, position {rect.anchoredPosition}, size {rect.rect.size}, request {context.RequestId}.");
            return new RectTransformResult
            {
                Id = context.Objects.GetId(go),
                Path = ScenePaths.Of(rect),
                AnchorMin = rect.anchorMin,
                AnchorMax = rect.anchorMax,
                Pivot = rect.pivot,
                AnchoredPosition = rect.anchoredPosition,
                SizeDelta = rect.sizeDelta,
                Size = rect.rect.size,
                Note = note
            };
        }

        /// <summary>
        /// The same rectangle with other anchors: the element stays where it is on the screen, and its offsets and size change.
        /// What Unity does when an anchor preset is chosen with Alt and Shift held.
        /// </summary>
        public static RectValues Reanchor(RectValues now, UiAnchor anchor, Vector2 parentSize)
        {
            var result = now;
            result.Anchor = anchor;
            for (var axis = 0; axis < 2; axis++)
            {
                var length = parentSize[axis];
                var oldSpan = now.Anchor.Max[axis] - now.Anchor.Min[axis];
                var newSpan = anchor.Max[axis] - anchor.Min[axis];
                // The edge of the element is anchorMin * length + position - pivot * sizeDelta, and it stays.
                result.SizeDelta[axis] = now.SizeDelta[axis] + (oldSpan - newSpan) * length;
                result.Position[axis] = now.Position[axis] + (now.Anchor.Min[axis] - anchor.Min[axis]) * length
                                        + now.Pivot[axis] * (oldSpan - newSpan) * length;
            }

            return result;
        }

        /// <summary>
        /// The size of an element that a layout places. A layout that controls the size looks only at what the element prefers.
        /// </summary>
        /// <param name="gridDescribed">The grid, with its cell size, is described in the same call.</param>
        /// <param name="element">Gives the LayoutElement of the object, with Undo prepared.</param>
        /// <returns>What the agent should know: the size has no effect. Null otherwise.</returns>
        public static string? SizeInLayout(RectTransform rect, UiRect wanted, bool gridDescribed, string name, Func<LayoutElement> element)
        {
            var group = rect.parent.GetComponent<LayoutGroup>();
            if (group is GridLayoutGroup && !gridDescribed)
            {
                return $"'size' of '{name}' has no effect: its parent is a grid, and all cells have the size 'cellSize' of the GridLayoutGroup.";
            }

            if (group is HorizontalOrVerticalLayoutGroup line
                && ((line.childControlWidth && wanted.Width != null) || (line.childControlHeight && wanted.Height != null)))
            {
                // Such a layout sets the size itself and looks only at what the elements prefer.
                var preferred = element();
                if (line.childControlWidth && wanted.Width != null)
                {
                    preferred.preferredWidth = wanted.Width.Value;
                }

                if (line.childControlHeight && wanted.Height != null)
                {
                    preferred.preferredHeight = wanted.Height.Value;
                }
            }

            return null;
        }

        private static LayoutElement RecordedElement(LayoutElement element)
        {
            Undo.RecordObject(element, "Change " + element.name);
            return element;
        }
    }
}
