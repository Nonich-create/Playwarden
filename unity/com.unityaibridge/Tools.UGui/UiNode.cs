#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using TMPro;
using UnityAiBridge.Sdk;
using UnityEngine;

namespace UnityAiBridge.Tools.UGui
{
    internal enum UiNodeType
    {
        Canvas,
        Panel,
        Image,
        Text,
        Button,
        Toggle,
        Slider,
        InputField,
        Dropdown,
        ScrollView,
        List,
        Empty
    }

    internal enum UiLayoutType
    {
        Vertical,
        Horizontal,
        Grid
    }

    internal enum UiFit
    {
        /// <summary>The container and what is in it keep their sizes.</summary>
        None,

        /// <summary>The container gets the size of what is in it.</summary>
        Content,

        /// <summary>What is in the container fills it.</summary>
        Expand
    }

    internal sealed class UiStyle
    {
        public Color? Color { get; set; }

        public float? FontSize { get; set; }

        public FontStyles? FontStyle { get; set; }

        /// <summary>Column and row as in <see cref="AnchorPresets.TryPoint"/>.</summary>
        public Vector2Int? Alignment { get; set; }

        public string? Font { get; set; }

        public bool? RaycastTarget { get; set; }

        public bool HasText => FontSize != null || FontStyle != null || Alignment != null || Font != null;
    }

    internal sealed class UiLayout
    {
        public UiLayoutType Type { get; set; }

        public Vector2? Spacing { get; set; }

        public float? Left { get; set; }

        public float? Top { get; set; }

        public float? Right { get; set; }

        public float? Bottom { get; set; }

        public bool HasPadding => Left != null || Top != null || Right != null || Bottom != null;

        /// <summary>Column and row as in <see cref="AnchorPresets.TryPoint"/>.</summary>
        public Vector2Int? ChildAlignment { get; set; }

        public UiFit? Fit { get; set; }
    }

    /// <summary>Everything that is wrong with a description, so that the agent can correct it in one go.</summary>
    internal sealed class UiProblems
    {
        private const int MaxListed = 10;

        private readonly List<(string Code, string Text)> _all = new List<(string, string)>();
        private readonly List<string> _hints = new List<string>();

        public bool Any => _all.Count > 0;

        public void Add(string place, string text, string code = ToolErrorCodes.InvalidArguments, string? hint = null)
        {
            _all.Add((code, $"{place}: {text}."));
            if (hint != null && !_hints.Contains(hint))
            {
                _hints.Add(hint);
            }
        }

        public void Add(string place, ToolException problem)
        {
            Add(place, problem.Message.TrimEnd('.'), problem.Code, problem.Hint);
        }

        /// <exception cref="ToolException">There is a problem. Its code is that of the first one.</exception>
        public void Throw()
        {
            if (Any)
            {
                throw new ToolException(
                    _all[0].Code,
                    string.Join(" ", _all.Take(MaxListed).Select(p => p.Text))
                    + (_all.Count > MaxListed ? $" And {_all.Count - MaxListed} more." : "") + " Nothing was changed.",
                    _hints.Count > 0 ? string.Join(" ", _hints.Take(MaxListed)) : null);
            }
        }
    }

    /// <summary>One element of the description of a screen. What is null was not given.</summary>
    internal sealed class UiNode
    {
        public const int MaxNodes = 500;

        // Every level takes two of the 64 that the readers of JSON allow in a whole message. Deeper than any screen.
        private const int MaxDepth = 25;

        private static readonly string[] Members =
        {
            "type", "name", "anchor", "offset", "size", "pivot", "style", "text", "sprite", "layout", "children"
        };

        private static readonly string[] StyleMembers = { "color", "fontSize", "fontStyle", "alignment", "font", "raycastTarget" };
        private static readonly string[] LayoutMembers = { "type", "spacing", "padding", "childAlignment", "fit" };
        private static readonly string[] Edges = { "left", "top", "right", "bottom" };
        private static readonly string[] Axes = { "x", "y" };

        private UiNode(string path)
        {
            Path = path;
        }

        /// <summary>Where the node is in the description, such as <c>root.children[2]</c>.</summary>
        public string Path { get; }

        /// <summary>The path with the name, for a message.</summary>
        public string Place => Name.Length > 0 ? $"{Path} '{Name}'" : Path;

        public UiNodeType Type { get; private set; } = UiNodeType.Empty;

        /// <summary>False when the type is missing or unknown, which is among the problems then.</summary>
        public bool HasType { get; private set; }

        /// <summary>The given name, or one made of the type.</summary>
        public string Name { get; set; } = "";

        public bool HasName { get; private set; }

        public UiRect Rect { get; } = new UiRect();

        public UiStyle Style { get; } = new UiStyle();

        public string? Text { get; private set; }

        public string? Sprite { get; private set; }

        public UiLayout? Layout { get; private set; }

        public List<UiNode> Children { get; } = new List<UiNode>();

        public bool IsScroll => Type == UiNodeType.ScrollView || Type == UiNodeType.List;

        /// <summary>The type as the agent writes it.</summary>
        public static string NameOf(UiNodeType type)
        {
            return RuntimeUi.LowerFirst(type.ToString());
        }

        /// <returns>The tree; what is wrong in it is in <paramref name="problems"/>, and the members concerned are not set.</returns>
        public static UiNode Parse(JObject root, UiProblems problems)
        {
            var count = 0;
            return Parse(root, "root", 1, ref count, problems);
        }

        private static UiNode Parse(JObject source, string path, int depth, ref int count, UiProblems problems)
        {
            var node = new UiNode(path);
            count++;
            if (Given(source, "name") is { } name)
            {
                if (name.Type != JTokenType.String || ((string)name!).Trim().Length == 0)
                {
                    problems.Add(path, "'name' must be a text that is not empty");
                }
                else if (((string)name!).IndexOf('/') >= 0)
                {
                    problems.Add(path, $"the name '{name}' has a '/', and no path would lead to the object");
                }
                else
                {
                    node.Name = (string)name!;
                    node.HasName = true;
                }
            }

            CheckMembers(source, Members, node.Place, "", problems);
            if (!TryEnum<UiNodeType>(Given(source, "type"), out var type))
            {
                // Without the type nothing else can be judged, but the children can.
                problems.Add(node.Place, $"'type' must be one of {NamesOf<UiNodeType>()}{Got(source["type"])}");
            }
            else
            {
                node.Type = type;
                node.HasType = true;
                if (!node.HasName)
                {
                    node.Name = type.ToString();
                }

                node.ParseRect(source, problems);
                node.ParseStyle(source, problems);
                node.ParseLayout(source, problems);
                node.Text = node.ParseText(source, "text", problems);
                node.Sprite = node.ParseText(source, "sprite", problems);
            }

            if (!(Given(source, "children") is { } children))
            {
                return node;
            }

            if (!(children is JArray array))
            {
                problems.Add(node.Place, "'children' must be an array of elements");
                return node;
            }

            if (depth == MaxDepth && array.Count > 0)
            {
                problems.Add(node.Place, $"the tree is deeper than {MaxDepth} levels");
                return node;
            }

            for (var i = 0; i < array.Count; i++)
            {
                if (count >= MaxNodes)
                {
                    problems.Add(node.Place, $"the tree has more than {MaxNodes} elements", hint: "Build the screen in several calls, with 'parent'.");
                    return node;
                }

                var childPath = $"{path}.children[{i}]";
                if (array[i] is JObject child)
                {
                    node.Children.Add(Parse(child, childPath, depth + 1, ref count, problems));
                }
                else
                {
                    problems.Add(childPath, $"an element must be an object{Got(array[i])}");
                }
            }

            return node;
        }

        /// <summary>The place that 'anchor', 'offset', 'size' and 'pivot' of a call ask for; the same words and the same rules as for an element of a description.</summary>
        public static UiRect ParseRectOf(JObject source, UiProblems problems)
        {
            var node = new UiNode("arguments");
            node.ParseRect(source, problems);
            return node.Rect;
        }

        private void ParseRect(JObject source, UiProblems problems)
        {
            if (Given(source, "anchor") is { } anchor)
            {
                if (anchor.Type == JTokenType.String && AnchorPresets.TryAnchor((string)anchor!, out var preset))
                {
                    Rect.Anchor = preset;
                }
                else if (anchor is JObject custom && TryPair(custom["min"], out var min) && TryPair(custom["max"], out var max)
                         && custom.Count == 2 && min.x >= 0 && min.y >= 0 && max.x <= 1 && max.y <= 1 && min.x <= max.x && min.y <= max.y)
                {
                    Rect.Anchor = new UiAnchor(min, max);
                }
                else
                {
                    problems.Add(
                        Place,
                        $"'anchor' must be one of {AnchorPresets.Names}, or {{\"min\": [x, y], \"max\": [x, y]}} with numbers from 0 to 1, min not above max{Got(anchor)}");
                }
            }

            if (Given(source, "offset") is { } offset)
            {
                if (TryPair(offset, out var position))
                {
                    Rect.Position = position;
                }
                else if (offset is JObject margins && margins.Count > 0 && margins.Properties().All(p => Edges.Contains(p.Name) && IsNumberOrNull(p.Value)))
                {
                    Rect.Left = Number(margins["left"]);
                    Rect.Top = Number(margins["top"]);
                    Rect.Right = Number(margins["right"]);
                    Rect.Bottom = Number(margins["bottom"]);
                }
                else
                {
                    problems.Add(Place, $"'offset' must be [x, y] or an object with numbers for left, top, right, bottom{Got(offset)}");
                }
            }

            if (Given(source, "size") is { } size)
            {
                // A null is for the axis that is stretched.
                if (size is JArray { Count: 2 } pair && pair.All(IsNumberOrNull) && pair.All(v => !(Number(v) < 0)))
                {
                    Rect.Width = Number(pair[0]);
                    Rect.Height = Number(pair[1]);
                }
                else if (TryPair(size, out var both) && both.x >= 0 && both.y >= 0)
                {
                    Rect.Width = both.x;
                    Rect.Height = both.y;
                }
                else
                {
                    problems.Add(Place, $"'size' must be [width, height] with numbers that are not negative, or null for an axis that is not set{Got(size)}");
                }
            }

            if (Given(source, "pivot") is { } pivot)
            {
                if (TryPair(pivot, out var value))
                {
                    Rect.Pivot = value;
                }
                else
                {
                    problems.Add(Place, $"'pivot' must be [x, y], from 0, 0 at the bottom left to 1, 1{Got(pivot)}");
                }
            }
        }

        private void ParseStyle(JObject source, UiProblems problems)
        {
            if (!(Given(source, "style") is { } given))
            {
                return;
            }

            if (!(given is JObject style))
            {
                problems.Add(Place, $"'style' must be an object{Got(given)}");
                return;
            }

            CheckMembers(style, StyleMembers, Place, "style.", problems);
            if (Given(style, "color") is { } color)
            {
                if (TryColor(color, out var value))
                {
                    Style.Color = value;
                }
                else
                {
                    problems.Add(Place, $"'style.color' must be \"#RRGGBB\", \"#RRGGBBAA\" or {{r, g, b, a}} with numbers from 0 to 1{Got(color)}");
                }
            }

            if (Given(style, "fontSize") is { } fontSize)
            {
                if (IsNumber(fontSize) && Number(fontSize) > 0)
                {
                    Style.FontSize = Number(fontSize);
                }
                else
                {
                    problems.Add(Place, $"'style.fontSize' must be a number above 0{Got(fontSize)}");
                }
            }

            if (Given(style, "fontStyle") is { } fontStyle)
            {
                if (TryFontStyle(fontStyle, out var value))
                {
                    Style.FontStyle = value;
                }
                else
                {
                    problems.Add(Place, $"'style.fontStyle' must be one or several, with commas, of {FontStyleNames()}{Got(fontStyle)}");
                }
            }

            Style.Alignment = ParsePoint(style, "alignment", "style.alignment", problems);
            Style.Font = ParseText(style, "font", problems, "style.");
            if (Given(style, "raycastTarget") is { } raycast)
            {
                if (raycast.Type == JTokenType.Boolean)
                {
                    Style.RaycastTarget = (bool)raycast;
                }
                else
                {
                    problems.Add(Place, $"'style.raycastTarget' must be true or false{Got(raycast)}");
                }
            }
        }

        private void ParseLayout(JObject source, UiProblems problems)
        {
            if (!(Given(source, "layout") is { } given))
            {
                return;
            }

            var layout = given as JObject ?? new JObject { ["type"] = given };
            CheckMembers(layout, LayoutMembers, Place, "layout.", problems);
            if (!TryEnum<UiLayoutType>(Given(layout, "type"), out var type))
            {
                problems.Add(Place, $"'layout.type' must be one of {NamesOf<UiLayoutType>()}{Got(layout["type"])}");
                return;
            }

            Layout = new UiLayout { Type = type, ChildAlignment = ParsePoint(layout, "childAlignment", "layout.childAlignment", problems) };
            if (Given(layout, "spacing") is { } spacing)
            {
                if (IsNumber(spacing))
                {
                    Layout.Spacing = new Vector2(Number(spacing)!.Value, Number(spacing)!.Value);
                }
                else if (type == UiLayoutType.Grid && TryPair(spacing, out var both))
                {
                    Layout.Spacing = both;
                }
                else
                {
                    problems.Add(Place, $"'layout.spacing' must be a number{(type == UiLayoutType.Grid ? " or [x, y]" : "")}{Got(spacing)}");
                }
            }

            if (Given(layout, "padding") is { } padding)
            {
                if (IsNumber(padding))
                {
                    Layout.Left = Layout.Top = Layout.Right = Layout.Bottom = Number(padding);
                }
                else if (padding is JObject sides && sides.Properties().All(p => Edges.Contains(p.Name) && IsNumberOrNull(p.Value)))
                {
                    Layout.Left = Number(sides["left"]);
                    Layout.Top = Number(sides["top"]);
                    Layout.Right = Number(sides["right"]);
                    Layout.Bottom = Number(sides["bottom"]);
                }
                else
                {
                    problems.Add(Place, $"'layout.padding' must be a number or an object with numbers for left, top, right, bottom{Got(padding)}");
                }
            }

            if (Given(layout, "fit") is { } fit)
            {
                if (TryEnum<UiFit>(fit, out var value))
                {
                    Layout.Fit = value;
                }
                else
                {
                    problems.Add(Place, $"'layout.fit' must be one of {NamesOf<UiFit>()}{Got(fit)}");
                }
            }
        }

        private string? ParseText(JObject source, string member, UiProblems problems, string prefix = "")
        {
            if (!(Given(source, member) is { } given))
            {
                return null;
            }

            if (given.Type == JTokenType.String)
            {
                return (string)given!;
            }

            problems.Add(Place, $"'{prefix}{member}' must be a text{Got(given)}");
            return null;
        }

        private Vector2Int? ParsePoint(JObject source, string member, string shown, UiProblems problems)
        {
            if (!(Given(source, member) is { } given))
            {
                return null;
            }

            if (given.Type == JTokenType.String && AnchorPresets.TryPoint((string)given!, out var point))
            {
                return point;
            }

            problems.Add(Place, $"'{shown}' must be one of {AnchorPresets.PointNames}{Got(given)}");
            return null;
        }

        private static void CheckMembers(JObject source, string[] known, string place, string prefix, UiProblems problems)
        {
            foreach (var property in source.Properties().Where(p => !known.Contains(p.Name)))
            {
                problems.Add(place, $"'{prefix}{property.Name}' is unknown", hint: $"Known members{(prefix.Length > 0 ? $" of '{prefix.TrimEnd('.')}'" : "")}: {string.Join(", ", known)}.");
            }
        }

        // Many clients send null for what they do not want to set.
        private static JToken? Given(JObject source, string member)
        {
            return source[member] is { } value && value.Type != JTokenType.Null ? value : null;
        }

        private static string Got(JToken? value)
        {
            return value == null || value.Type == JTokenType.Null ? "" : $", got {ToolLog.Short(value.ToString(Newtonsoft.Json.Formatting.None))}";
        }

        private static bool IsNumber(JToken? value)
        {
            return value != null && (value.Type == JTokenType.Integer || value.Type == JTokenType.Float) && Number(value) is { } number
                   && !float.IsNaN(number) && !float.IsInfinity(number);
        }

        private static bool IsNumberOrNull(JToken value)
        {
            return value.Type == JTokenType.Null || IsNumber(value);
        }

        private static float? Number(JToken? value)
        {
            // Through double: an integer that no long can hold is a BigInteger.
            return value == null || value.Type == JTokenType.Null ? (float?)null : (float)value.ToObject<double>();
        }

        private static bool TryPair(JToken? value, out Vector2 pair)
        {
            pair = default;
            var x = value is JArray { Count: 2 } array ? array[0] : (value as JObject)?["x"];
            var y = value is JArray { Count: 2 } list ? list[1] : (value as JObject)?["y"];
            if (!IsNumber(x) || !IsNumber(y) || (value is JObject body && body.Properties().Any(p => !Axes.Contains(p.Name))))
            {
                return false;
            }

            pair = new Vector2(Number(x)!.Value, Number(y)!.Value);
            return true;
        }

        private static bool TryColor(JToken value, out Color color)
        {
            color = default;
            if (value.Type == JTokenType.String)
            {
                return ColorUtility.TryParseHtmlString(((string)value!).Trim(), out color);
            }

            if (!(value is JObject parts) || !new[] { "r", "g", "b" }.All(p => IsNumber(parts[p]))
                || parts.Properties().Any(p => p.Name.Length != 1 || "rgba".IndexOf(p.Name[0]) < 0 || !IsNumber(p.Value)))
            {
                return false;
            }

            color = new Color(Number(parts["r"])!.Value, Number(parts["g"])!.Value, Number(parts["b"])!.Value, Number(parts["a"]) ?? 1);
            return true;
        }

        private static bool TryFontStyle(JToken value, out FontStyles style)
        {
            style = FontStyles.Normal;
            var names = value.Type == JTokenType.String ? ((string)value!).Split(',')
                : value is JArray array && array.All(v => v.Type == JTokenType.String) ? array.Select(v => (string)v!).ToArray()
                : Array.Empty<string>();
            foreach (var name in names)
            {
                if (!TryEnum<FontStyles>(name.Trim(), out var one))
                {
                    return false;
                }

                style |= one;
            }

            return names.Length > 0;
        }

        private static string FontStyleNames()
        {
            return NamesOf<FontStyles>();
        }

        // Enum.TryParse would also take numbers and lists.
        private static bool TryEnum<T>(JToken? value, out T result)
            where T : struct, Enum
        {
            result = default;
            if (value == null || value.Type != JTokenType.String)
            {
                return false;
            }

            var name = Enum.GetNames(typeof(T)).FirstOrDefault(n => string.Equals(n, ((string)value!).Trim(), StringComparison.OrdinalIgnoreCase));
            return name != null && Enum.TryParse(name, out result);
        }

        private static string NamesOf<T>()
            where T : struct, Enum
        {
            return string.Join(", ", Enum.GetNames(typeof(T)).Select(RuntimeUi.LowerFirst));
        }
    }
}
