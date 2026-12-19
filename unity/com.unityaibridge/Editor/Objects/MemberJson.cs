#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Objects
{
    /// <summary>
    /// Turns the value of a member of a live object into JSON. What does not fit the limits is left out, and
    /// <see cref="Notes"/> tells what and how to read it. One instance per value. Main thread only.
    /// </summary>
    internal sealed class MemberJson
    {
        /// <summary>How many levels of plain objects are shown below the value itself.</summary>
        public const int MaxDepth = 2;

        public const int MaxItems = 50;

        // Below the 40000 characters at which the server cuts an answer in the middle.
        public const int MaxLength = 30000;

        private const int MaxText = 4000;
        private const int MaxNodes = 3000;

        private readonly IObjectResolver _objects;
        private readonly int _maxItems = MaxItems;
        private readonly int _maxText = MaxText;
        private readonly string? _advice;
        private readonly List<string> _notes = new List<string>();
        private int _nodes;
        private int _left = MaxLength;

        public MemberJson(IObjectResolver objects)
        {
            _objects = objects;
        }

        /// <summary>For a value that does not come from a member, so that no path leads to what is left out.</summary>
        /// <param name="maxItems">How many elements of a list are shown.</param>
        /// <param name="maxText">How many characters of a text are shown.</param>
        /// <param name="advice">What to do to get the rest.</param>
        public MemberJson(IObjectResolver objects, int maxItems, int maxText, string advice)
        {
            _objects = objects;
            _maxItems = maxItems;
            _maxText = maxText;
            _advice = advice;
        }

        /// <summary>Null when nothing is left out.</summary>
        public string? Notes => _notes.Count == 0 ? null : string.Join(" ", _notes);

        public JToken Convert(object? value, int depth)
        {
            if (value == null)
            {
                return JValue.CreateNull();
            }

            if (++_nodes > MaxNodes)
            {
                Note($"The value is too big: it is cut after {MaxNodes} parts.", "Read the parts one by one by their paths.");
                return JValue.CreateNull();
            }

            if (_left <= 0)
            {
                Note($"The value is too big: it is cut after about {MaxLength} characters, and null stands for the rest.", "Read the parts one by one by their paths.");
                return JValue.CreateNull();
            }

            var plain = Plain(value);
            if (plain != null)
            {
                _left -= plain.ToString(Formatting.None).Length + 1;
                return plain;
            }

            return value switch
            {
                IDictionary dictionary => Dictionary(dictionary, depth),
                Array { Rank: var rank } grid when rank > 1 => Grid(grid, depth),
                IEnumerable sequence => Sequence(sequence, depth),
                _ => Composite(value, depth)
            };
        }

        // Null for a value that has parts.
        private JToken? Plain(object value)
        {
            switch (value)
            {
                case bool flag:
                    return flag;
                case string text:
                    return Text(text);
                case char letter:
                    return letter.ToString();
                case Enum named:
                    return named.ToString();
                case sbyte _:
                case byte _:
                case short _:
                case ushort _:
                case int _:
                case uint _:
                case long _:
                    return new JValue(System.Convert.ToInt64(value, CultureInfo.InvariantCulture));
                case ulong big:
                    return new JValue(big);
                case float single:
                    return Number(single);
                case double real:
                    return Number(real);
                case decimal money:
                    return Number((double)money);
                case Vector2 v2:
                    return Vector(v2.x, v2.y);
                case Vector3 v3:
                    return Vector(v3.x, v3.y, v3.z);
                case Vector4 v4:
                    return Vector(v4.x, v4.y, v4.z, v4.w);
                case Quaternion q:
                    return Vector(q.x, q.y, q.z, q.w);
                case Vector2Int v2i:
                    return new JObject { ["x"] = v2i.x, ["y"] = v2i.y };
                case Vector3Int v3i:
                    return new JObject { ["x"] = v3i.x, ["y"] = v3i.y, ["z"] = v3i.z };
                case Color color:
                    return new JObject { ["r"] = Number(color.r), ["g"] = Number(color.g), ["b"] = Number(color.b), ["a"] = Number(color.a) };
                case Color32 color32:
                    return new JObject { ["r"] = color32.r, ["g"] = color32.g, ["b"] = color32.b, ["a"] = color32.a };
                case Rect rect:
                    return new JObject { ["x"] = Number(rect.x), ["y"] = Number(rect.y), ["width"] = Number(rect.width), ["height"] = Number(rect.height) };
                case Bounds bounds:
                    return new JObject { ["center"] = Plain(bounds.center), ["size"] = Plain(bounds.size) };
                case Object unity:
                    return Reference(unity);
                case Type type:
                    return type.FullName ?? type.Name;
                case Delegate _:
                    return value.GetType().Name;
            }

            // Types of the engine and of the framework have members that mean nothing here, such as the inverse of a matrix.
            var space = value.GetType().Namespace;
            return !(value is IEnumerable) && space != null
                   && (space.StartsWith("UnityEngine", StringComparison.Ordinal) || space.StartsWith("System", StringComparison.Ordinal))
                ? Text(value.ToString() ?? value.GetType().Name)
                : null;
        }

        private JToken Text(string text)
        {
            // What is left counts too: a long text must not take the whole answer over the limit.
            var max = Math.Min(_maxText, Math.Max(_left, MaxText));
            if (text.Length <= max)
            {
                return text;
            }

            Note($"The first {max} of {text.Length} characters of a text are shown.");
            return text.Substring(0, max);
        }

        private JToken Reference(Object target)
        {
            // Unity's null: the object is destroyed, or the reference is missing.
            if (target == null)
            {
                return new JObject { ["destroyed"] = true, ["type"] = target.GetType().Name };
            }

            var reference = new JObject { ["id"] = _objects.GetId(target), ["name"] = target.name, ["type"] = target.GetType().Name };
            var path = UnityEditor.AssetDatabase.GetAssetPath(target);
            if (!string.IsNullOrEmpty(path))
            {
                reference["assetPath"] = path;
            }

            return reference;
        }

        private JToken Dictionary(IDictionary dictionary, int depth)
        {
            var result = new JObject();
            foreach (DictionaryEntry entry in dictionary)
            {
                if (result.Count >= _maxItems)
                {
                    Note($"The first {_maxItems} of {dictionary.Count} entries of a dictionary are shown.", "Read the others by their keys, such as slots[\"key\"].");
                    break;
                }

                var key = System.Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? "";
                _left -= key.Length + 4;
                result[key] = Convert(entry.Value, depth);
            }

            return result;
        }

        private JToken Sequence(IEnumerable sequence, int depth)
        {
            var items = new JArray();
            var count = sequence is ICollection collection ? collection.Count : -1;
            foreach (var item in sequence)
            {
                if (items.Count >= _maxItems)
                {
                    Note($"The first {_maxItems} of {(count >= 0 ? count.ToString(CultureInfo.InvariantCulture) : "more")} elements are shown.", $"Read the others by index, such as items[{_maxItems}].");
                    break;
                }

                items.Add(Convert(item, depth));
            }

            return items;
        }

        // An array with several dimensions: items[3][4] of the answer is the element [3,4].
        private JToken Grid(Array grid, int depth)
        {
            return new JObject
            {
                ["dimensions"] = new JArray(Enumerable.Range(0, grid.Rank).Select(grid.GetLength)),
                ["items"] = Row(grid, new int[grid.Rank], 0, depth)
            };
        }

        private JToken Row(Array grid, int[] place, int dimension, int depth)
        {
            if (dimension == grid.Rank)
            {
                return Convert(grid.GetValue(place), depth);
            }

            var items = new JArray();
            var first = grid.GetLowerBound(dimension);
            for (var i = 0; i < grid.GetLength(dimension) && _left > 0; i++)
            {
                if (i >= _maxItems)
                {
                    Note($"The first {_maxItems} of {grid.GetLength(dimension)} elements of a dimension are shown.",
                         $"Read the others by an index for every dimension, such as grid[{string.Join(",", place.Select((p, d) => d == dimension ? first + i : p))}].");
                    break;
                }

                place[dimension] = first + i;
                _left -= 2;
                items.Add(Row(grid, place, dimension + 1, depth));
            }

            place[dimension] = first;
            return items;
        }

        // Public fields, fields marked with SerializeField, and readable public properties. A getter may throw.
        private JToken Composite(object value, int depth)
        {
            var type = value.GetType();
            if (depth <= 0)
            {
                Note("Objects that lie deeper are shown by their type.", "Read them by a longer path.");
                return new JObject { ["$type"] = type.Name };
            }

            var result = new JObject();
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (field.Name.IndexOf('<') >= 0 || (!field.IsPublic && !field.IsDefined(typeof(SerializeField), true)))
                {
                    continue;
                }

                _left -= field.Name.Length + 4;
                result[field.Name] = Safe(() => field.GetValue(value), depth - 1);
            }

            foreach (var property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                if (property.CanRead && property.GetIndexParameters().Length == 0 && !property.IsDefined(typeof(ObsoleteAttribute), true) && result[property.Name] == null)
                {
                    _left -= property.Name.Length + 4;
                    result[property.Name] = Safe(() => property.GetValue(value), depth - 1);
                }
            }

            return result;
        }

        private JToken Safe(Func<object?> read, int depth)
        {
            try
            {
                return Convert(read(), depth);
            }
            catch (Exception e) when (!(e is ToolException))
            {
                var error = MemberAccessor.ErrorValue(MemberAccessor.Describe(e));
                _left -= error.ToString(Formatting.None).Length;
                return error;
            }
        }

        private void Note(string note, string? advice = null)
        {
            advice = _advice ?? advice;
            note = advice == null ? note : note + " " + advice;
            if (!_notes.Contains(note))
            {
                _notes.Add(note);
            }
        }

        // JSON has no infinity.
        private static JToken Number(float value)
        {
            return float.IsNaN(value) || float.IsInfinity(value) ? Number((double)value) : new JValue(value);
        }

        private static JToken Number(double value)
        {
            return double.IsNaN(value) ? "NaN"
                : double.IsPositiveInfinity(value) ? "Infinity"
                : double.IsNegativeInfinity(value) ? "-Infinity"
                : new JValue(value);
        }

        private static JObject Vector(params float[] values)
        {
            return new JObject(values.Select((v, i) => new JProperty("xyzw".Substring(i, 1), Number(v))));
        }
    }
}
