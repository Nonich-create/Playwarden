#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace UnityAiBridge.Tools.UGui
{
    /// <summary>The anchors of an element, as parts of the size of its parent.</summary>
    internal readonly struct UiAnchor
    {
        public UiAnchor(Vector2 min, Vector2 max)
        {
            Min = min;
            Max = max;
        }

        public Vector2 Min { get; }

        public Vector2 Max { get; }

        /// <summary>The corner of an element in a corner, the edge of one at an edge, and the middle of a stretched one.</summary>
        public Vector2 Pivot => (Min + Max) / 2;
    }

    /// <summary>
    /// What is asked of the place of an element; null is what is not asked. <see cref="Position"/> is measured from the anchor to the pivot,
    /// the margins from the edges of the parent inwards.
    /// </summary>
    internal sealed class UiRect
    {
        public UiAnchor? Anchor { get; set; }

        public Vector2? Position { get; set; }

        public float? Left { get; set; }

        public float? Top { get; set; }

        public float? Right { get; set; }

        public float? Bottom { get; set; }

        public float? Width { get; set; }

        public float? Height { get; set; }

        public Vector2? Pivot { get; set; }

        public bool HasMargins => Left != null || Top != null || Right != null || Bottom != null;

        public bool HasSize => Width != null || Height != null;

        public bool IsEmpty => Anchor == null && Position == null && Pivot == null && !HasMargins && !HasSize;
    }

    /// <summary>The serialized values of a RectTransform.</summary>
    internal struct RectValues
    {
        public UiAnchor Anchor;
        public Vector2 Pivot;
        public Vector2 Position;
        public Vector2 SizeDelta;

        public static RectValues Of(RectTransform rect)
        {
            return new RectValues
            {
                Anchor = new UiAnchor(rect.anchorMin, rect.anchorMax),
                Pivot = rect.pivot,
                Position = rect.anchoredPosition,
                SizeDelta = rect.sizeDelta
            };
        }

        public void WriteTo(RectTransform rect)
        {
            rect.anchorMin = Anchor.Min;
            rect.anchorMax = Anchor.Max;
            rect.pivot = Pivot;
            rect.sizeDelta = SizeDelta;
            rect.anchoredPosition = Position;
        }
    }

    /// <summary>
    /// The names of places in a rectangle, and the way from anchors, offsets and sizes to the values of a RectTransform.
    /// Nothing here touches an object, so that everything can be checked before the first change.
    /// </summary>
    internal static class AnchorPresets
    {
        public const string PointNames =
            "topLeft, topCenter, topRight, middleLeft, center, middleRight, bottomLeft, bottomCenter, bottomRight";

        public const string Names = PointNames + ", stretch, stretchTop, stretchBottom, stretchLeft, stretchRight";

        public static readonly UiAnchor Center = new UiAnchor(new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f));

        public static readonly UiAnchor Stretch = new UiAnchor(Vector2.zero, Vector2.one);

        public static readonly UiAnchor StretchTop = new UiAnchor(new Vector2(0, 1), Vector2.one);

        public static readonly UiAnchor StretchLeft = new UiAnchor(Vector2.zero, new Vector2(0, 1));

        // Column and row from the bottom left. The other names are those that Unity uses for the same places.
        private static readonly Dictionary<string, Vector2Int> Points = new Dictionary<string, Vector2Int>(StringComparer.OrdinalIgnoreCase)
        {
            ["topLeft"] = new Vector2Int(0, 2), ["upperLeft"] = new Vector2Int(0, 2),
            ["topCenter"] = new Vector2Int(1, 2), ["upperCenter"] = new Vector2Int(1, 2), ["top"] = new Vector2Int(1, 2),
            ["topRight"] = new Vector2Int(2, 2), ["upperRight"] = new Vector2Int(2, 2),
            ["middleLeft"] = new Vector2Int(0, 1), ["left"] = new Vector2Int(0, 1),
            ["center"] = new Vector2Int(1, 1), ["middleCenter"] = new Vector2Int(1, 1), ["middle"] = new Vector2Int(1, 1),
            ["middleRight"] = new Vector2Int(2, 1), ["right"] = new Vector2Int(2, 1),
            ["bottomLeft"] = new Vector2Int(0, 0), ["lowerLeft"] = new Vector2Int(0, 0),
            ["bottomCenter"] = new Vector2Int(1, 0), ["lowerCenter"] = new Vector2Int(1, 0), ["bottom"] = new Vector2Int(1, 0),
            ["bottomRight"] = new Vector2Int(2, 0), ["lowerRight"] = new Vector2Int(2, 0)
        };

        private static readonly Dictionary<string, UiAnchor> Stretches = new Dictionary<string, UiAnchor>(StringComparer.OrdinalIgnoreCase)
        {
            ["stretch"] = Stretch,
            ["stretchTop"] = StretchTop,
            ["stretchBottom"] = new UiAnchor(Vector2.zero, new Vector2(1, 0)),
            ["stretchLeft"] = StretchLeft,
            ["stretchRight"] = new UiAnchor(new Vector2(1, 0), Vector2.one)
        };

        /// <param name="point">Column and row, each from 0 to 2, counted from the bottom left.</param>
        public static bool TryPoint(string name, out Vector2Int point)
        {
            return Points.TryGetValue(name.Trim(), out point);
        }

        public static bool TryAnchor(string name, out UiAnchor anchor)
        {
            if (Stretches.TryGetValue(name.Trim(), out anchor))
            {
                return true;
            }

            if (!TryPoint(name, out var point))
            {
                return false;
            }

            var place = new Vector2(point.x / 2f, point.y / 2f);
            anchor = new UiAnchor(place, place);
            return true;
        }

        /// <returns>What of the offset and the size has no meaning with these anchors, as full sentences without a subject.</returns>
        public static IEnumerable<string> Check(UiRect wanted, UiAnchor anchor)
        {
            return CheckAxis(0, "left", "right", "width", wanted.Left, wanted.Right, wanted.Width)
                .Concat(CheckAxis(1, "bottom", "top", "height", wanted.Bottom, wanted.Top, wanted.Height));

            IEnumerable<string> CheckAxis(int axis, string low, string high, string extent, float? lowMargin, float? highMargin, float? size)
            {
                var direction = axis == 0 ? "horizontally" : "vertically";
                if (anchor.Min[axis] != anchor.Max[axis])
                {
                    if (wanted.Position is { } position && position[axis] != 0)
                    {
                        yield return $"it is stretched {direction}, so {(axis == 0 ? "x" : "y")} of 'offset' must be 0; give the margins instead: {{\"{low}\": ..., \"{high}\": ...}}";
                    }

                    if (size != null && size != 0)
                    {
                        yield return $"it is stretched {direction}, so its {extent} follows from the parent; leave it out as null, and give '{low}' and '{high}' in 'offset'";
                    }

                    yield break;
                }

                if (lowMargin != null && highMargin != null)
                {
                    yield return $"it is not stretched {direction}, so 'offset' cannot have both '{low}' and '{high}'; give one of them and the {extent} in 'size', or a stretch anchor";
                }
                else if (lowMargin != null && anchor.Min[axis] != 0)
                {
                    yield return $"'{low}' in 'offset' needs an anchor at the {low} edge or one that is stretched {direction}";
                }
                else if (highMargin != null && anchor.Min[axis] != 1)
                {
                    yield return $"'{high}' in 'offset' needs an anchor at the {high} edge or one that is stretched {direction}";
                }
            }
        }

        /// <summary>
        /// The values for what is asked. With other anchors than now an element is placed as a new one: what is not given is 0.
        /// With the same anchors, what is not given stays as it is.
        /// </summary>
        /// <param name="current">Null for a new element.</param>
        /// <param name="currentSize">The size that the element has now, which counts when it is not stretched any more.</param>
        /// <param name="defaults">The size of a new element where none is given.</param>
        public static RectValues Place(UiRect wanted, UiAnchor anchor, RectValues? current, Vector2 currentSize, Vector2 defaults)
        {
            var keeps = current is { } now && now.Anchor.Min == anchor.Min && now.Anchor.Max == anchor.Max;
            var result = new RectValues { Anchor = anchor, Pivot = wanted.Pivot ?? (keeps ? current!.Value.Pivot : anchor.Pivot) };
            PlaceAxis(0, wanted.Left, wanted.Right, wanted.Width);
            PlaceAxis(1, wanted.Bottom, wanted.Top, wanted.Height);
            return result;

            void PlaceAxis(int axis, float? low, float? high, float? size)
            {
                var pivot = result.Pivot[axis];
                if (anchor.Min[axis] != anchor.Max[axis])
                {
                    var old = keeps ? current!.Value : default;
                    var lowMargin = low ?? old.Position[axis] - old.SizeDelta[axis] * old.Pivot[axis];
                    var highMargin = high ?? -(old.Position[axis] + old.SizeDelta[axis] * (1 - old.Pivot[axis]));
                    result.SizeDelta[axis] = -(lowMargin + highMargin);
                    result.Position[axis] = lowMargin + result.SizeDelta[axis] * pivot;
                    return;
                }

                var extent = size ?? (current == null ? defaults[axis] : keeps ? current.Value.SizeDelta[axis] : currentSize[axis]);
                result.SizeDelta[axis] = extent;
                result.Position[axis] = wanted.Position?[axis]
                                        ?? (low != null ? low.Value + extent * pivot
                                            : high != null ? -high.Value - extent * (1 - pivot)
                                            // Another pivot must not move the element.
                                            : keeps ? current!.Value.Position[axis] + (pivot - current.Value.Pivot[axis]) * current.Value.SizeDelta[axis]
                                            : 0);
            }
        }
    }
}
