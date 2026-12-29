#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Playwarden.Editor.Registry;
using Playwarden.Sdk;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Playwarden.Editor.Objects
{
    /// <summary>
    /// Reads and writes fields and properties of live objects by a path such as <c>inventory.items[0].count</c>, also
    /// private ones. The path goes through fields, properties, arrays (also <c>grid[3,4]</c>), lists and dictionaries. Main thread only.
    /// </summary>
    internal sealed class MemberAccessor : IMemberAccessor
    {
        private const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public
                                              | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private const int MaxNames = 40;
        private const int MaxEnumerated = 100000;
        private const int MaxError = 1500;

        private static readonly Regex Token = new Regex(
            "\\G(?:\\.?(?<name>[A-Za-z_][A-Za-z0-9_]*)|\\[(?<index>[^\\]]*)\\])", RegexOptions.CultureInvariant);

        private readonly IObjectResolver _objects;

        public MemberAccessor(IObjectResolver objects)
        {
            _objects = objects;
        }

        public MemberReading Read(Object target, string path)
        {
            var segments = Parse(path);
            if (target == null)
            {
                return new MemberReading(ErrorValue("The object was destroyed."), true);
            }

            try
            {
                object? value = target;
                var walked = "";
                foreach (var segment in segments)
                {
                    value = Step(value, segment, walked.Length == 0 ? target.GetType().Name : walked);
                    walked = Join(walked, segment);
                }

                var json = new MemberJson(_objects);
                var result = json.Convert(value, MemberJson.MaxDepth);
                return new MemberReading(result, false, json.Notes);
            }
            catch (Exception e) when (!(e is ToolException))
            {
                // Code of the game runs here: getters, enumerators, ToString. Whatever it throws is the answer for this member only.
                return new MemberReading(ErrorValue(Describe(e)), true);
            }
        }

        public void Write(Object target, string path, JToken value)
        {
            var segments = Parse(path);
            if (target == null)
            {
                throw Invalid("The object was destroyed.", "Find it again with its path.");
            }

            RequireNotAsset(target, target.GetType().Name);

            // Everything is checked before the first change: first the way to the member, then the member, then the value.
            var containers = new List<object?> { target };
            var walked = "";
            try
            {
                for (var i = 0; i < segments.Count - 1; i++)
                {
                    var owner = walked.Length == 0 ? target.GetType().Name : walked;
                    var next = Step(containers[i], segments[i], owner);
                    walked = Join(walked, segments[i]);
                    if (next == null)
                    {
                        throw Invalid($"'{walked}' is null, so there is nothing to write into.", $"Give '{walked}' a value first, or write it as a whole.");
                    }

                    if (next is Object inner)
                    {
                        if (inner == null)
                        {
                            throw Invalid($"'{walked}' is a destroyed {inner.GetType().Name}.");
                        }

                        RequireNotAsset(inner, walked);
                    }

                    RequireNotPartOfAsset(target, next, walked);

                    containers.Add(next);
                }
            }
            catch (Exception e) when (!(e is ToolException))
            {
                throw Invalid(Describe(e));
            }

            var last = segments[segments.Count - 1];
            var place = Join(walked, last);
            Slot slot;
            try
            {
                slot = Prepare(containers[containers.Count - 1]!, last, walked.Length == 0 ? target.GetType().Name : walked, place);
            }
            catch (Exception e) when (!(e is ToolException))
            {
                throw Invalid($"'{place}' cannot be reached: {Describe(e)}");
            }

            var converted = Convert(value, slot.Type, place, _objects);

            try
            {
                slot.Set(converted);
                // A struct is a copy: it has to be put back into what it was taken from.
                for (var i = containers.Count - 2; i >= 0 && containers[i + 1]!.GetType().IsValueType; i--)
                {
                    var parent = Prepare(containers[i]!, segments[i], i == 0 ? target.GetType().Name : Join("", segments.Take(i)), "");
                    parent.Set(containers[i + 1]);
                }
            }
            catch (TargetInvocationException e)
            {
                throw Refused(place, e.InnerException ?? e);
            }
            catch (Exception e) when (!(e is ToolException))
            {
                throw Refused(place, e);
            }
        }

        // ----- the path -----

        private readonly struct Segment
        {
            public Segment(string? name, string? index)
            {
                Name = name;
                Index = index;
            }

            public string? Name { get; }

            public string? Index { get; }

            public override string ToString()
            {
                return Name ?? "[" + Index + "]";
            }
        }

        private static List<Segment> Parse(string path)
        {
            var text = (path ?? "").Trim();
            if (text.Length == 0)
            {
                throw Invalid("The member is empty.", "Give a field or a property, such as score or inventory.items[0].count.");
            }

            var segments = new List<Segment>();
            var position = 0;
            while (position < text.Length)
            {
                var match = Token.Match(text, position);
                var isName = match.Success && match.Groups["name"].Success;
                // A name after a name or an index has to follow a dot.
                if (!match.Success || (isName && position > 0 && text[position] != '.'))
                {
                    throw Invalid(
                        $"'{text}' is not a member path: it goes wrong at '{text.Substring(position)}'.",
                        "A path looks like score, inventory.items[0].count or slots[\"head\"].name.");
                }

                segments.Add(isName ? new Segment(match.Groups["name"].Value, null) : new Segment(null, match.Groups["index"].Value));
                position += match.Length;
            }

            return segments;
        }

        private static string Join(string walked, Segment segment)
        {
            return segment.Name != null ? (walked.Length == 0 ? segment.Name : walked + "." + segment.Name) : walked + "[" + segment.Index + "]";
        }

        private static string Join(string walked, IEnumerable<Segment> segments)
        {
            return segments.Aggregate(walked, Join);
        }

        // ----- reading a step -----

        // What the game does wrong and the agent can read about: a getter that throws, null in the middle, a short list.
        private sealed class GameFault : Exception
        {
            public GameFault(string message)
                : base(message)
            {
            }
        }

        /// <summary>An exception as a text for the agent, without the wrapper of reflection.</summary>
        internal static string Describe(Exception e)
        {
            var inner = e is TargetInvocationException { InnerException: { } cause } ? cause : e;
            return inner is GameFault ? inner.Message : $"{inner.GetType().Name}: {inner.Message}";
        }

        private object? Step(object? container, Segment segment, string walked)
        {
            if (container == null)
            {
                throw new GameFault($"'{walked}' is null.");
            }

            if (container is Object unity && unity == null)
            {
                throw new GameFault($"'{walked}' is a destroyed {unity.GetType().Name}.");
            }

            if (segment.Name == null)
            {
                return Item(container, segment.Index!, walked);
            }

            var member = Find(container.GetType(), segment.Name)
                         ?? throw Unknown(container.GetType(), segment.Name, walked);
            if (member is PropertyInfo { CanRead: false })
            {
                throw Invalid($"'{segment.Name}' of {Owner(container.GetType(), walked)} cannot be read: it has no getter.");
            }

            return member is FieldInfo field ? field.GetValue(container) : ((PropertyInfo)member).GetValue(container);
        }

        private static object? Item(object container, string text, string walked)
        {
            var key = Unquote(text);
            if (container is IDictionary dictionary)
            {
                foreach (DictionaryEntry entry in dictionary)
                {
                    if (string.Equals(System.Convert.ToString(entry.Key, CultureInfo.InvariantCulture), key, StringComparison.Ordinal))
                    {
                        return entry.Value;
                    }
                }

                throw new GameFault($"'{walked}' has no key '{key}'.");
            }

            if (!(container is IEnumerable sequence) || container is string)
            {
                throw Invalid($"'{walked}' is a {container.GetType().Name}: it has no elements to read by index.", "Use a name, such as items.Count.");
            }

            if (container is Array { Rank: var rank } grid && rank > 1)
            {
                var place = IndicesOf(grid, text, walked);
                return IsWithin(grid, place) ? grid.GetValue(place) : throw new GameFault(OutsideOf(grid, text, walked));
            }

            var index = IndexOf(key, text, walked);
            if (container is IList list)
            {
                return index < list.Count ? list[index] : throw new GameFault($"'{walked}' has {list.Count} elements, there is no [{index}].");
            }

            var position = 0;
            foreach (var element in sequence)
            {
                if (position++ == index)
                {
                    return element;
                }

                if (position > MaxEnumerated)
                {
                    break;
                }
            }

            throw new GameFault($"'{walked}' has fewer than {index + 1} elements.");
        }

        private static string Unquote(string text)
        {
            var trimmed = text.Trim();
            return trimmed.Length >= 2 && (trimmed[0] == '"' || trimmed[0] == '\'') && trimmed[trimmed.Length - 1] == trimmed[0]
                ? trimmed.Substring(1, trimmed.Length - 2)
                : trimmed;
        }

        private static MemberInfo? Find(Type type, string name)
        {
            for (var t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                var field = t.GetFields(Declared).FirstOrDefault(f => f.Name == name);
                if (field != null)
                {
                    return field;
                }

                var property = t.GetProperties(Declared).FirstOrDefault(p => p.Name == name && p.GetIndexParameters().Length == 0);
                if (property != null)
                {
                    return property;
                }
            }

            return null;
        }

        private static ToolException Unknown(Type type, string name, string walked)
        {
            var names = new List<string>();
            for (var t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                names.AddRange(t.GetFields(Declared).Select(f => f.Name));
                names.AddRange(t.GetProperties(Declared).Where(p => p.GetIndexParameters().Length == 0).Select(p => p.Name));
            }

            names = names.Where(n => n.IndexOf('<') < 0).Distinct().ToList();
            var prefix = walked.Length == 0 || walked == type.Name ? "" : walked + ".";
            var closest = NameSuggester.Closest(name, names);
            return Invalid(
                $"{Owner(type, walked)} has no field or property '{name}'.",
                closest != null
                    ? $"Did you mean '{prefix}{closest}'?"
                    : $"Members: {string.Join(", ", names.Take(MaxNames).Select(n => prefix + n))}{(names.Count > MaxNames ? ", ..." : "")}.");
        }

        private static string Owner(Type type, string walked)
        {
            return walked.Length == 0 || walked == type.Name ? type.Name : $"'{walked}' ({type.Name})";
        }

        // ----- writing -----

        private sealed class Slot
        {
            public Slot(Type type, Action<object?> set)
            {
                Type = type;
                Set = set;
            }

            public Type Type { get; }

            public Action<object?> Set { get; }
        }

        private static Slot Prepare(object container, Segment segment, string walked, string place)
        {
            if (segment.Name != null)
            {
                var member = Find(container.GetType(), segment.Name) ?? throw Unknown(container.GetType(), segment.Name, walked);
                if (member is FieldInfo field)
                {
                    return field.IsInitOnly || field.IsLiteral
                        ? throw Invalid($"'{place}' is read-only.", "A field that is readonly or const cannot be written.")
                        : new Slot(field.FieldType, v => field.SetValue(container, v));
                }

                var property = (PropertyInfo)member;
                return property.GetSetMethod(true) == null
                    ? throw Invalid($"'{place}' has no setter.", "Write the field behind it, or a member of it.")
                    : new Slot(property.PropertyType, v => property.SetValue(container, v));
            }

            var key = Unquote(segment.Index!);
            if (container is Array { Rank: var rank } grid && rank > 1)
            {
                var indices = IndicesOf(grid, segment.Index!, walked);
                return IsWithin(grid, indices)
                    ? new Slot(grid.GetType().GetElementType()!, v => grid.SetValue(v, indices))
                    : throw Invalid(OutsideOf(grid, segment.Index!, walked), "The size of an array cannot be changed.");
            }

            if (container is Array array)
            {
                var index = IndexOf(key, segment.Index!, walked);
                return index < array.Length
                    ? new Slot(array.GetType().GetElementType()!, v => array.SetValue(v, index))
                    : throw Invalid($"'{walked}' has {array.Length} elements, there is no [{index}].", "The size of an array cannot be changed.");
            }

            if (container is IList list)
            {
                var index = IndexOf(key, segment.Index!, walked);
                return index < list.Count
                    ? new Slot(ElementType(container.GetType(), typeof(IList<>), 0), v => list[index] = v)
                    : throw Invalid($"'{walked}' has {list.Count} elements, there is no [{index}].", "The size of a list cannot be changed.");
            }

            if (container is IDictionary dictionary)
            {
                var existing = dictionary.Keys.Cast<object>().FirstOrDefault(k => System.Convert.ToString(k, CultureInfo.InvariantCulture) == key);
                if (existing == null)
                {
                    throw Invalid($"'{walked}' has no key '{key}'.", "Only the values of existing keys can be written.");
                }

                return new Slot(ElementType(container.GetType(), typeof(IDictionary<,>), 1), v => dictionary[existing] = v);
            }

            throw Invalid($"'{walked}' is a {container.GetType().Name}: its elements cannot be written by index.");
        }

        private static int IndexOf(string key, string text, string walked)
        {
            return int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                ? index
                : throw Invalid(
                    $"'[{text}]' of '{walked}' is not an index: it must be a whole number, 0 or more.",
                    text.IndexOf(',') >= 0 ? "It has one dimension. The path through an array of arrays is rows[3][4]." : null);
        }

        // ----- arrays with several dimensions, such as Tile[,] -----

        private static int[] IndicesOf(Array array, string text, string walked)
        {
            var parts = text.Split(',');
            var indices = new int[array.Rank];
            if (parts.Length == array.Rank && parts.Select((p, i) => int.TryParse(p.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out indices[i])).All(ok => ok))
            {
                return indices;
            }

            throw Invalid(
                $"'[{text}]' is not an index of '{walked}', which has {array.Rank} dimensions: {SizesOf(array)}.",
                $"Give a whole number for each of them, such as {walked}[{string.Join(",", Enumerable.Range(0, array.Rank).Select(array.GetLowerBound))}].");
        }

        private static bool IsWithin(Array array, int[] indices)
        {
            return indices.Select((index, d) => index >= array.GetLowerBound(d) && index <= array.GetUpperBound(d)).All(ok => ok);
        }

        private static string OutsideOf(Array array, string text, string walked)
        {
            return $"'{walked}' is {SizesOf(array)}, there is no [{text}].";
        }

        // Such as Tile[8, 8]. In Type.Name the dimensions are only commas.
        private static string SizesOf(Array array)
        {
            var sizes = Enumerable.Range(0, array.Rank).Select(d =>
                array.GetLowerBound(d) == 0 ? $"{array.GetLength(d)}" : $"{array.GetLowerBound(d)}..{array.GetUpperBound(d)}");
            return $"{array.GetType().GetElementType()!.Name}[{string.Join(", ", sizes)}]";
        }

        private static Type ElementType(Type collection, Type generic, int argument)
        {
            var found = collection.GetInterfaces().Concat(new[] { collection })
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == generic);
            return found != null ? found.GetGenericArguments()[argument] : typeof(object);
        }

        private static void RequireNotAsset(Object target, string place)
        {
            if (EditorUtility.IsPersistent(target))
            {
                throw Invalid(
                    $"'{place}' is an asset ({AssetDatabase.GetAssetPath(target)}): a game must not change the project.",
                    "Write a member of an object of the scene, or assign the asset to a field of such an object.");
            }
        }

        // A plain object or a list that the game has taken out of an asset: a write into it would change the asset. It cannot be known in general.
        // This is the usual case: the component refers to the asset too, and a field of the asset holds the very same object.
        private static void RequireNotPartOfAsset(Object target, object part, string place)
        {
            if (part is Object || part.GetType().IsValueType)
            {
                return;
            }

            var asset = FieldValues(target).OfType<ScriptableObject>()
                .FirstOrDefault(a => a != null && EditorUtility.IsPersistent(a) && FieldValues(a).Any(v => ReferenceEquals(v, part)));
            if (asset != null)
            {
                throw Invalid(
                    $"'{place}' is a part of an asset ({AssetDatabase.GetAssetPath(asset)}) and not a copy of it: a game must not change the project.",
                    "Write a member that belongs to the object of the scene alone.");
            }
        }

        private static IEnumerable<object?> FieldValues(object owner)
        {
            for (var t = owner.GetType(); t != null && t != typeof(Object); t = t.BaseType)
            {
                foreach (var field in t.GetFields(Declared & ~BindingFlags.Static))
                {
                    yield return field.GetValue(owner);
                }
            }
        }

        private static ToolException Refused(string place, Exception e)
        {
            return new ToolException(
                ToolErrorCodes.ToolFailed,
                $"The game did not accept the value for '{place}': {e.GetType().Name}: {e.Message}",
                "Nothing was changed, unless the game changed something itself before it failed.");
        }

        // ----- the value -----

        /// <summary>A value in the form that agents write as an object of this type.</summary>
        /// <param name="token">Null, a plain value, an enum by name, a vector, a color, a reference to an object, or the members of a plain class.</param>
        /// <param name="type">The type of the member or of the parameter that gets the value.</param>
        /// <param name="place">Where the value goes, for the text of an error.</param>
        /// <param name="objects">Finds the objects that references name.</param>
        /// <exception cref="ToolException">The value does not fit the type.</exception>
        internal static object? Convert(JToken token, Type type, string place, IObjectResolver objects)
        {
            var underlying = Nullable.GetUnderlyingType(type);
            if (token.Type == JTokenType.Null || token.Type == JTokenType.Undefined)
            {
                return type.IsValueType && underlying == null
                    ? throw Invalid($"'{place}' is a {type.Name} and cannot be null.")
                    : null;
            }

            type = underlying ?? type;
            if (typeof(Object).IsAssignableFrom(type))
            {
                return ObjectFrom(token, type, place, objects);
            }

            if (type.IsEnum)
            {
                return EnumFrom(token, type, place);
            }

            if (type == typeof(object))
            {
                return token is JValue plain ? plain.Value : token;
            }

            if (type == typeof(string))
            {
                return token is JValue text ? System.Convert.ToString(text.Value, CultureInfo.InvariantCulture) : throw Mismatch(token, type, place, null);
            }

            if (type == typeof(Color) && token.Type == JTokenType.String)
            {
                return ColorUtility.TryParseHtmlString((string)token!, out var color)
                    ? color
                    : throw Mismatch(token, type, place, "A color is {r, g, b, a} or \"#RRGGBB\".");
            }

            if (type == typeof(Quaternion) && token is JObject rotation && rotation["euler"] is JObject euler)
            {
                return Quaternion.Euler((float?)euler["x"] ?? 0, (float?)euler["y"] ?? 0, (float?)euler["z"] ?? 0);
            }

            if (IsWhole(type) && token.Type == JTokenType.Float && Math.Floor((double)token) != (double)token)
            {
                throw Mismatch(token, type, place, "It must be a whole number.");
            }

            try
            {
                return ToolJson.FromToken(token, type);
            }
            catch (Exception e) when (e is JsonException || e is FormatException || e is InvalidCastException || e is OverflowException || e is ArgumentException)
            {
                throw Mismatch(token, type, place, FormHint(type) ?? e.Message);
            }
        }

        private static object? ObjectFrom(JToken token, Type type, string place, IObjectResolver objects)
        {
            var reference = token.Type == JTokenType.String ? (string)token!
                : token is JObject { } body && body["id"]?.Type == JTokenType.String ? (string)body["id"]!
                : throw Mismatch(token, type, place, "A reference is the id, the scene path or the asset path of an object, or null.");
            var found = objects.Resolve<Object>(reference);
            if (type.IsInstanceOfType(found))
            {
                return found;
            }

            if (found is GameObject go && typeof(Component).IsAssignableFrom(type))
            {
                var component = go.GetComponent(type);
                return component != null
                    ? component
                    : throw Invalid($"'{reference}' has no {type.Name}, which '{place}' needs.");
            }

            throw Invalid($"'{reference}' is a {found.GetType().Name}, and '{place}' needs a {type.Name}.");
        }

        private static object EnumFrom(JToken token, Type type, string place)
        {
            if (token.Type == JTokenType.Integer)
            {
                return Enum.ToObject(type, (long)token);
            }

            var text = token.Type == JTokenType.String ? (string)token! : null;
            if (text != null && text.Trim().Length > 0 && !char.IsDigit(text.Trim()[0]) && text.Trim()[0] != '-')
            {
                try
                {
                    return Enum.Parse(type, text, true);
                }
                catch (ArgumentException)
                {
                    // Reported below with the names.
                }
            }

            var names = Enum.GetNames(type);
            throw Mismatch(token, type, place, $"Names: {string.Join(", ", names.Take(MaxNames))}{(names.Length > MaxNames ? ", ..." : "")}.");
        }

        private static bool IsWhole(Type type)
        {
            return type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte) || type == typeof(sbyte)
                   || type == typeof(uint) || type == typeof(ulong) || type == typeof(ushort);
        }

        private static string? FormHint(Type type)
        {
            return type == typeof(Vector2) ? "A vector is {x, y}."
                : type == typeof(Vector3) ? "A vector is {x, y, z}."
                : type == typeof(Vector4) || type == typeof(Quaternion) ? "It is {x, y, z, w}; a rotation can also be {euler: {x, y, z}}."
                : type == typeof(Color) ? "A color is {r, g, b, a} or \"#RRGGBB\"."
                : null;
        }

        private static ToolException Mismatch(JToken token, Type type, string place, string? hint)
        {
            var shown = token.ToString(Formatting.None);
            return Invalid($"{(shown.Length > 80 ? shown.Substring(0, 80) + "..." : shown)} does not fit '{place}', which is a {type.Name}.", hint);
        }

        private static ToolException Invalid(string message, string? hint = null)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message, hint);
        }

        internal static JObject ErrorValue(string message)
        {
            return new JObject { ["error"] = Clip(message) };
        }

        /// <summary>The start of a message of the game, which may quote a whole text of it.</summary>
        internal static string Clip(string message)
        {
            return message.Length > MaxError ? message.Substring(0, MaxError) + "..." : message;
        }
    }
}
