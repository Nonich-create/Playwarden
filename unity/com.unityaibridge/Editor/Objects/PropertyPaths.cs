#nullable enable

using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityEditor;

namespace UnityAiBridge.Editor.Objects
{
    /// <summary>
    /// Paths of serialized properties. Agents see <c>items[0].name</c>; Unity's own form,
    /// <c>items.Array.data[0].name</c>, is accepted too.
    /// </summary>
    internal static class PropertyPaths
    {
        private const int MaxNames = 40;

        private static readonly Regex Index = new Regex("(?<!\\.Array\\.data)\\[([0-9]+)\\]", RegexOptions.CultureInvariant);
        private static readonly Regex Part = new Regex("[^.\\[\\]]+|\\[[0-9]+\\]", RegexOptions.CultureInvariant);

        public static string Of(SerializedProperty property)
        {
            return Shorten(property.propertyPath);
        }

        /// <exception cref="ToolException">There is no such property; the hint tells what there is.</exception>
        public static SerializedProperty Find(SerializedObject owner, string path)
        {
            return owner.FindProperty(Expand(path)) ?? throw Unknown(owner, path);
        }

        /// <param name="parent">Null for the object itself.</param>
        /// <param name="hidden">Also those that the Inspector does not show.</param>
        public static IEnumerable<SerializedProperty> Children(SerializedObject owner, SerializedProperty? parent, bool hidden = false)
        {
            var node = parent == null ? owner.GetIterator() : parent.Copy();
            var depth = node.depth;
            var enter = true;
            while ((hidden ? node.Next(enter) : node.NextVisible(enter)) && node.depth > depth)
            {
                enter = false;
                yield return node.Copy();
            }
        }

        private static string Expand(string path)
        {
            return Index.Replace(path.Trim(), ".Array.data[$1]");
        }

        private static string Shorten(string path)
        {
            return path.Replace(".Array.data[", "[");
        }

        // Follows the path to the first part that does not exist.
        private static ToolException Unknown(SerializedObject owner, string path)
        {
            SerializedProperty? parent = null;
            var walked = "";
            foreach (Match match in Part.Matches(Shorten(Expand(path))))
            {
                var part = match.Value;
                var next = part[0] == '[' ? walked + part : walked.Length == 0 ? part : walked + "." + part;
                var found = owner.FindProperty(Expand(next));
                if (found != null || (part == "Array" && parent is { isArray: true }))
                {
                    // "Array" of "items.Array.size" is not a property of its own.
                    parent = found ?? parent;
                    walked = next;
                    continue;
                }

                if (part[0] == '[')
                {
                    return parent != null && PropertyTypes.IsArray(parent)
                        ? Error(path, $"'{walked}' has {parent.arraySize} elements", "Indexes start at 0. To add or remove elements, write the whole array.")
                        : parent != null && PropertyTypes.IsFixedBuffer(parent)
                        ? Error(path, $"'{walked}' has {parent.fixedBufferSize} elements", "Indexes start at 0. The number of elements is fixed.")
                        : Error(path, walked.Length == 0 ? "a path starts with a name" : $"'{walked}' is not an array", null);
                }

                if (parent is { propertyType: SerializedPropertyType.ManagedReference } && parent.managedReferenceValue == null)
                {
                    return Error(path, $"'{walked}' is null", $"Write an object with '$type' to '{walked}' first.");
                }

                var names = Children(owner, parent).Select(p => p.name).ToList();
                var closest = NameSuggester.Closest(part, names);
                var prefix = walked.Length == 0 ? "" : walked + ".";
                var place = walked.Length == 0 ? owner.targetObject.GetType().Name : $"'{walked}'";
                return Error(
                    path,
                    $"{place} has no property '{part}'",
                    closest != null ? $"Did you mean '{prefix}{closest}'?"
                    : names.Count == 0 ? null
                    : $"Properties: {string.Join(", ", names.Take(MaxNames).Select(n => prefix + n))}{(names.Count > MaxNames ? ", ..." : "")}.");
            }

            return Error(path, "this is not a property path", "A path looks like m_Mass, stats.health or items[0].name.");
        }

        private static ToolException Error(string path, string reason, string? hint)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, $"There is no property '{path}': {reason}.", hint);
        }
    }
}
