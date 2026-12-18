#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEditor;

namespace UnityAiBridge.Editor.Objects
{
    /// <summary>What a serialized property can hold, in words for the agent and as types.</summary>
    internal static class PropertyTypes
    {
        private const int MaxEnumNames = 40;

        private static readonly Regex Pointer = new Regex("^PPtr<\\$?(.+)>$", RegexOptions.CultureInvariant);

        private delegate FieldInfo? FieldFinder(SerializedProperty property, out Type? type);

        // Internal, but the drawers of the Inspector have depended on it for years. Without it
        // combinations are accepted for every enum.
        private static readonly FieldFinder? FindField = CreateFieldFinder();

        /// <summary>Unity calls strings arrays too.</summary>
        public static bool IsArray(SerializedProperty property)
        {
            return property.isArray && property.propertyType == SerializedPropertyType.Generic;
        }

        /// <summary>Unity says so also about the elements of a buffer.</summary>
        public static bool IsFixedBuffer(SerializedProperty property)
        {
            return property.isFixedBuffer && property.propertyType == SerializedPropertyType.Generic;
        }

        /// <summary>The value has fields of its own, which count as a deeper level.</summary>
        public static bool IsComposite(SerializedProperty property)
        {
            return property.propertyType == SerializedPropertyType.ManagedReference
                   || (property.propertyType == SerializedPropertyType.Generic && !property.isArray && !property.isFixedBuffer);
        }

        public static string Describe(SerializedProperty property)
        {
            switch (property.propertyType)
            {
                case SerializedPropertyType.Generic when IsArray(property):
                    return Clean(property.arrayElementType) + "[]";
                case SerializedPropertyType.Generic when IsFixedBuffer(property) && property.fixedBufferSize > 0:
                    return $"{property.GetFixedBufferElementAtIndex(0).type}[{property.fixedBufferSize}]";
                case SerializedPropertyType.Enum:
                    var names = property.enumNames;
                    return $"enum: {string.Join(" | ", names.Take(MaxEnumNames))}{(names.Length > MaxEnumNames ? " | ..." : "")}";
                case SerializedPropertyType.ObjectReference:
                case SerializedPropertyType.ExposedReference:
                    return "reference to " + Clean(property.type);
                case SerializedPropertyType.ManagedReference:
                    return "object of a class derived from " + ManagedFieldType(property).Name;
                case SerializedPropertyType.Generic:
                case SerializedPropertyType.Integer:
                case SerializedPropertyType.Float:
                case SerializedPropertyType.Boolean:
                case SerializedPropertyType.String:
                case SerializedPropertyType.Character:
                    return property.type;
                default:
                    return property.propertyType.ToString();
            }
        }

        /// <summary>The declared type of a [SerializeReference] field.</summary>
        public static Type ManagedFieldType(SerializedProperty property)
        {
            // "Assembly Namespace.Outer/Inner"
            var name = property.managedReferenceFieldTypename ?? "";
            var space = name.IndexOf(' ');
            return (space < 0 ? null : Type.GetType(name.Substring(space + 1).Replace('/', '+') + ", " + name.Substring(0, space)))
                   ?? typeof(object);
        }

        /// <summary>The number behind each of <see cref="SerializedProperty.enumNames"/>.</summary>
        public static int[] EnumValues(SerializedProperty property)
        {
            // Unity tells the numbers only of the current value. Nothing is applied to the object here.
            var probe = property.Copy();
            var original = probe.intValue;
            var values = new int[probe.enumNames.Length];
            for (var i = 0; i < values.Length; i++)
            {
                probe.enumValueIndex = i;
                values[i] = probe.intValue;
            }

            probe.intValue = original;
            return values;
        }

        /// <summary>False only when the enum is known to have no [Flags].</summary>
        public static bool CanCombine(SerializedProperty property)
        {
            Type? type = null;
            FindField?.Invoke(property, out type);
            return type == null || !type.IsEnum || type.IsDefined(typeof(FlagsAttribute), false);
        }

        /// <summary>The indexes of the names that make up a combined value; null when they do not.</summary>
        public static List<int>? Decompose(int value, int[] values)
        {
            var rest = value;
            var parts = new List<int>();
            foreach (var i in Enumerable.Range(0, values.Length).Where(i => values[i] != 0).OrderByDescending(i => (uint)values[i]))
            {
                if ((rest & values[i]) == values[i])
                {
                    parts.Add(i);
                    rest &= ~values[i];
                }
            }

            parts.Sort();
            return rest == 0 && parts.Count > 0 ? parts : null;
        }

        private static string Clean(string type)
        {
            var pointer = Pointer.Match(type);
            return pointer.Success ? pointer.Groups[1].Value : type;
        }

        private static FieldFinder? CreateFieldFinder()
        {
            var method = typeof(UnityEditor.Editor).Assembly.GetType("UnityEditor.ScriptAttributeUtility")?.GetMethod(
                "GetFieldInfoFromProperty", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            var finder = method == null ? null : (FieldFinder?)Delegate.CreateDelegate(typeof(FieldFinder), method, false);
            if (finder == null)
            {
                BridgeLog.Trace("ScriptAttributeUtility.GetFieldInfoFromProperty is not available: combined values are not checked against [Flags].");
            }

            return finder;
        }
    }
}
