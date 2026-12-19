#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;
using Quaternion = UnityEngine.Quaternion;
using Vector3 = UnityEngine.Vector3;
using Vector4 = UnityEngine.Vector4;

namespace UnityAiBridge.Editor.Objects
{
    /// <summary>
    /// Puts JSON values into serialized properties. The changes stay in the <see cref="SerializedObject"/>:
    /// applying them, or dropping them after an error, is up to the caller.
    /// </summary>
    internal sealed class PropertyWriter
    {
        public const int MaxArraySize = 10000;

        private const int MaxGradientKeys = 8;
        private const int MaxCandidates = 10;
        private const string SizeSuffix = ".Array.size";

        private static readonly Regex HashPattern = new Regex("^[0-9a-fA-F]{32}$", RegexOptions.CultureInvariant);

        // What ties an object to its owner, class and prefab. A wrong value breaks the scene.
        private static readonly HashSet<string> Structural = new HashSet<string>
        {
            "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset", "m_PrefabInternal",
            "m_GameObject", "m_Component", "m_Script", "m_EditorClassIdentifier", "m_Father", "m_Children", "m_RootOrder"
        };

        private readonly IObjectResolver _objects;
        private readonly ITypeResolver _types;

        public PropertyWriter(IObjectResolver objects, ITypeResolver types)
        {
            _objects = objects;
            _types = types;
        }

        /// <exception cref="ToolException">The value does not fit the property.</exception>
        public void Write(SerializedProperty p, JToken value)
        {
            var root = p.propertyPath.Split('.')[0];
            if (Structural.Contains(root))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{root}' belongs to the structure of the scene and cannot be written.",
                    root == "m_Father" || root == "m_Children" ? "Use set_transform to change the parent." : null);
            }

            if (!p.editable)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{PropertyPaths.Of(p)}' is read-only.");
            }

            Set(p, value);
        }

        private void Set(SerializedProperty p, JToken value)
        {
            if (PropertyTypes.IsArray(p))
            {
                SetArray(p, value);
                return;
            }

            if (PropertyTypes.IsFixedBuffer(p))
            {
                SetBuffer(p, value);
                return;
            }

            switch (p.propertyType)
            {
                case SerializedPropertyType.Generic:
                    SetFields(p, Members(p, value));
                    break;
                case SerializedPropertyType.ManagedReference:
                    SetManaged(p, value);
                    break;
                case SerializedPropertyType.Integer:
                    SetInteger(p, value);
                    break;
                case SerializedPropertyType.ArraySize:
                    SetSize(p, value);
                    break;
                case SerializedPropertyType.Boolean:
                    p.boolValue = value.Type == JTokenType.Boolean ? (bool)value : throw Wrong(p, value, "true or false");
                    break;
                case SerializedPropertyType.Float:
                    if (p.numericType == SerializedPropertyNumericType.Double)
                    {
                        p.doubleValue = Real(p, value, "");
                    }
                    else
                    {
                        p.floatValue = Single(p, value, "");
                    }

                    break;
                case SerializedPropertyType.String:
                    p.stringValue = value.Type == JTokenType.String ? (string?)value : throw Wrong(p, value, "a string");
                    break;
                case SerializedPropertyType.Character:
                    p.intValue = value.Type == JTokenType.String && ((string)value!).Length == 1
                        ? ((string)value!)[0]
                        : throw Wrong(p, value, "a string of one character");
                    break;
                case SerializedPropertyType.Enum:
                    SetEnum(p, value);
                    break;
                case SerializedPropertyType.LayerMask:
                    p.intValue = Mask(p, value, LayerMask.NameToLayer);
                    break;
                case SerializedPropertyType.RenderingLayerMask:
                    p.uintValue = unchecked((uint)Mask(p, value, RenderingLayerMask.NameToRenderingLayer));
                    break;
                case SerializedPropertyType.ObjectReference:
                    SetReference(p, value, o => p.objectReferenceValue = o, () => p.objectReferenceValue);
                    break;
                case SerializedPropertyType.ExposedReference:
                    SetReference(p, value, o => p.exposedReferenceValue = o, () => p.exposedReferenceValue);
                    break;
                case SerializedPropertyType.EntityId:
                    var target = ReferenceOf(p, value);
                    p.entityIdValue = target == null ? EntityId.None : target.GetEntityId();
                    break;
                case SerializedPropertyType.AnimationCurve:
                    p.animationCurveValue = Curve(p, value);
                    break;
                case SerializedPropertyType.Gradient:
                    p.gradientValue = GradientOf(p, value);
                    break;
                case SerializedPropertyType.Hash128:
                    p.hash128Value = value.Type == JTokenType.String && HashPattern.IsMatch((string)value!)
                        ? Hash128.Parse((string)value!)
                        : throw Wrong(p, value, "a string of 32 hexadecimal digits");
                    break;
                default:
                    SetStruct(p, value);
                    break;
            }
        }

        // ----- objects and arrays -----

        private void SetFields(SerializedProperty p, JObject value)
        {
            foreach (var member in value.Properties())
            {
                Set(PropertyPaths.Find(p.serializedObject, PropertyPaths.Of(p) + "." + member.Name), member.Value);
            }
        }

        private void SetManaged(SerializedProperty p, JToken value)
        {
            if (value.Type == JTokenType.Null)
            {
                p.managedReferenceValue = null;
                return;
            }

            var members = (JObject)Members(p, value).DeepClone();
            var current = p.managedReferenceValue;
            var fieldType = PropertyTypes.ManagedFieldType(p);
            if (members.TryGetValue("$type", out var name))
            {
                members.Remove("$type");
                var type = name.Type == JTokenType.String
                    ? _types.Resolve((string)name!, fieldType)
                    : throw Wrong(p, name, "a class name", ".$type");

                // An object of the same class is changed in place and keeps the fields that are not given.
                if (current?.GetType() != type)
                {
                    p.managedReferenceValue = Create(p, type, fieldType);
                }
            }
            else if (current == null)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{PropertyPaths.Of(p)}' is null, so '$type' is needed to create an object.", Choices(fieldType));
            }

            SetFields(p, members);
        }

        private static object Create(SerializedProperty p, Type type, Type fieldType)
        {
            if (!CanCreate(type))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{PropertyPaths.Of(p)}' cannot hold an object of {type.FullName}: it must be a class that is not abstract, generic or a Unity object.",
                    Choices(fieldType));
            }

            try
            {
                return type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) != null
                    ? Activator.CreateInstance(type, true)
                    : FormatterServices.GetUninitializedObject(type);
            }
            catch (TargetInvocationException e)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed, $"The constructor of {type.FullName} failed: {e.InnerException?.Message ?? e.Message}");
            }
        }

        private static bool CanCreate(Type type)
        {
            return type.IsClass && !type.IsAbstract && !type.ContainsGenericParameters && !typeof(Object).IsAssignableFrom(type);
        }

        private static string? Choices(Type fieldType)
        {
            if (fieldType == typeof(object))
            {
                return null;
            }

            var names = TypeCache.GetTypesDerivedFrom(fieldType).Append(fieldType).Where(CanCreate).Select(t => t.FullName).OrderBy(n => n).ToList();
            return names.Count == 0 ? null
                : $"Classes for '$type': {string.Join(", ", names.Take(MaxCandidates))}{(names.Count > MaxCandidates ? ", ..." : "")}.";
        }

        private void SetArray(SerializedProperty p, JToken value)
        {
            if (!(value is JArray items))
            {
                throw Wrong(p, value, "an array", "", "The array is written as a whole; to change one element, write to its path, such as '" + PropertyPaths.Of(p) + "[0]'.");
            }

            Resize(p, items.Count);
            for (var i = 0; i < items.Count; i++)
            {
                Set(p.GetArrayElementAtIndex(i), items[i]);
            }
        }

        private void SetBuffer(SerializedProperty p, JToken value)
        {
            if (p.fixedBufferSize == 0)
            {
                // C# has no empty buffers: Unity does not tell the size until the new element is applied.
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{PropertyPaths.Of(p)}' is a buffer of a fixed size in a new element and cannot be written together with it.",
                    "Write the element without it first, then the buffer by its path.");
            }

            if (!(value is JArray items) || items.Count != p.fixedBufferSize)
            {
                throw Wrong(p, value, $"an array of {p.fixedBufferSize} elements");
            }

            for (var i = 0; i < items.Count; i++)
            {
                Set(p.GetFixedBufferElementAtIndex(i), items[i]);
            }
        }

        private void SetSize(SerializedProperty p, JToken value)
        {
            var size = Whole(p, value, "", 0, MaxArraySize);
            var array = p.propertyPath.EndsWith(SizeSuffix, StringComparison.Ordinal)
                ? p.serializedObject.FindProperty(p.propertyPath.Substring(0, p.propertyPath.Length - SizeSuffix.Length))
                : null;
            Resize(array ?? throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{PropertyPaths.Of(p)}' cannot be changed."), (int)size);
        }

        private static void Resize(SerializedProperty array, int size)
        {
            if (size > MaxArraySize)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{PropertyPaths.Of(array)}' cannot get {size} elements: the limit is {MaxArraySize}.");
            }

            var before = array.arraySize;
            array.arraySize = size;

            // Unity fills new places with copies of the last element, also sharing its managed references.
            for (var i = before; i < size; i++)
            {
                Clear(array.GetArrayElementAtIndex(i));
            }
        }

        private static void Clear(SerializedProperty p)
        {
            if (PropertyTypes.IsArray(p))
            {
                p.arraySize = 0;
                return;
            }

            switch (p.propertyType)
            {
                case SerializedPropertyType.Generic when p.isFixedBuffer:
                    for (var i = 0; i < p.fixedBufferSize; i++)
                    {
                        Clear(p.GetFixedBufferElementAtIndex(i));
                    }

                    break;
                case SerializedPropertyType.ManagedReference:
                    p.managedReferenceValue = null;
                    break;
                case SerializedPropertyType.ObjectReference:
                    p.objectReferenceValue = null;
                    break;
                case SerializedPropertyType.EntityId:
                    p.entityIdValue = EntityId.None;
                    break;
                case SerializedPropertyType.String:
                    p.stringValue = "";
                    break;
                case SerializedPropertyType.Float:
                    p.doubleValue = 0;
                    break;
                case SerializedPropertyType.Boolean:
                    p.boolValue = false;
                    break;
                case SerializedPropertyType.Integer:
                    p.longValue = 0;
                    break;
                case SerializedPropertyType.Enum:
                case SerializedPropertyType.LayerMask:
                case SerializedPropertyType.Character:
                    p.intValue = 0;
                    break;
                case SerializedPropertyType.RenderingLayerMask:
                    p.uintValue = 0;
                    break;
                case SerializedPropertyType.Quaternion:
                    p.quaternionValue = Quaternion.identity;
                    break;
                case SerializedPropertyType.AnimationCurve:
                    p.animationCurveValue = new AnimationCurve();
                    break;
                case SerializedPropertyType.Gradient:
                    p.gradientValue = new Gradient();
                    break;
                case SerializedPropertyType.Hash128:
                    p.hash128Value = default;
                    break;
                default:
                    // Structs, also the built-in ones such as vectors, are cleared field by field.
                    foreach (var child in PropertyPaths.Children(p.serializedObject, p, true).ToList())
                    {
                        Clear(child);
                    }

                    break;
            }
        }

        // ----- references -----

        private void SetReference(SerializedProperty p, JToken value, Action<Object?> set, Func<Object?> get)
        {
            var found = ReferenceOf(p, value);
            if (found == null)
            {
                set(null);
                return;
            }

            // Unity itself knows best what fits: it leaves the property empty when the type is wrong.
            bool Fits(Object candidate)
            {
                set(null);
                set(candidate);
                return get() == candidate;
            }

            if (!Fits(found))
            {
                var fitting = Related(found).Where(Fits).ToList();
                if (fitting.Count != 1)
                {
                    var wanted = PropertyTypes.Describe(p);
                    throw fitting.Count == 0
                        ? new ToolException(
                            ToolErrorCodes.InvalidArguments, $"'{PropertyPaths.Of(p)}' must be a {wanted}, but '{found.name}' is a {found.GetType().Name}.")
                        : new ToolException(
                            ToolErrorCodes.AmbiguousObject,
                            $"'{PropertyPaths.Of(p)}' is a {wanted}, and '{found.name}' has {fitting.Count} objects that fit.",
                            "Use one of the ids: " + string.Join(", ", fitting.Take(MaxCandidates)
                                .Select(o => $"{_objects.GetId(o)} ({o.name}, {o.GetType().Name})")) + (fitting.Count > MaxCandidates ? ", ..." : "") + ".");
                }

                set(fitting[0]);
                found = fitting[0];
            }

            CheckScene(p, found);
        }

        /// <summary>What an agent may mean by an object that does not fit itself: its component, or a part of its asset file.</summary>
        private static IEnumerable<Object> Related(Object found)
        {
            if (found is GameObject go)
            {
                return go.GetComponents<Component>().Where(c => c != null);
            }

            return AssetDatabase.IsMainAsset(found)
                ? AssetDatabase.LoadAllAssetsAtPath(AssetDatabase.GetAssetPath(found)).Where(o => o != null && o != found)
                : Enumerable.Empty<Object>();
        }

        // Unity accepts such a reference and drops it when the scene is saved.
        private static void CheckScene(SerializedProperty p, Object value)
        {
            var owner = p.serializedObject.targetObject;
            if (EditorUtility.IsPersistent(value) || EditorApplication.isPlaying)
            {
                return;
            }

            if (EditorUtility.IsPersistent(owner))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{PropertyPaths.Of(p)}' belongs to an asset and cannot refer to '{value.name}', an object of a scene.");
            }

            if (ObjectOf(owner) is { } from && ObjectOf(value) is { } to && from.scene != to.scene)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{PropertyPaths.Of(p)}' cannot refer to '{value.name}': it is in another scene, and Unity does not save such references.");
            }
        }

        private static GameObject? ObjectOf(Object value)
        {
            return value is Component component ? component.gameObject : value as GameObject;
        }

        private Object? ReferenceOf(SerializedProperty p, JToken value)
        {
            if (value.Type == JTokenType.Null)
            {
                return null;
            }

            // The object form is what reading gives.
            var reference = value is JObject body ? body["id"] : value;
            if (reference == null || reference.Type != JTokenType.String)
            {
                throw Wrong(p, value, "an object reference", "", "Give an id, a scene path, an asset path or null.");
            }

            try
            {
                return PrefabScope.Localize(p.serializedObject.targetObject, _objects.Resolve<Object>((string)reference!));
            }
            catch (ToolException e)
            {
                throw new ToolException(e.Code, $"'{PropertyPaths.Of(p)}': {e.Message}", e.Hint);
            }
        }

        // ----- single values -----

        private static void SetInteger(SerializedProperty p, JToken value)
        {
            switch (p.numericType)
            {
                case SerializedPropertyNumericType.UInt64:
                    p.ulongValue = (ulong)Whole(p, value, "", 0, ulong.MaxValue);
                    break;
                case SerializedPropertyNumericType.Int64:
                    p.longValue = (long)Whole(p, value, "", long.MinValue, long.MaxValue);
                    break;
                case SerializedPropertyNumericType.UInt32:
                    p.uintValue = (uint)Whole(p, value, "", 0, uint.MaxValue);
                    break;
                case SerializedPropertyNumericType.Int16:
                    p.intValue = (int)Whole(p, value, "", short.MinValue, short.MaxValue);
                    break;
                case SerializedPropertyNumericType.UInt16:
                    p.intValue = (int)Whole(p, value, "", 0, ushort.MaxValue);
                    break;
                case SerializedPropertyNumericType.Int8:
                    p.intValue = (int)Whole(p, value, "", sbyte.MinValue, sbyte.MaxValue);
                    break;
                case SerializedPropertyNumericType.UInt8:
                    p.intValue = (int)Whole(p, value, "", 0, byte.MaxValue);
                    break;
                default:
                    p.intValue = (int)Whole(p, value, "", int.MinValue, int.MaxValue);
                    break;
            }
        }

        private static void SetEnum(SerializedProperty p, JToken value)
        {
            var names = p.enumNames;
            var values = PropertyTypes.EnumValues(p);
            var hint = $"Values: {string.Join(", ", names)}.";
            if (value.Type == JTokenType.Integer || value.Type == JTokenType.Float)
            {
                var number = (int)Whole(p, value, "", int.MinValue, int.MaxValue);
                var known = values.Contains(number)
                            || (PropertyTypes.CanCombine(p) && (number == 0 || number == -1 || PropertyTypes.Decompose(number, values) != null));
                p.intValue = known ? number : throw Wrong(p, value, "a value of the enum", "", hint);
                return;
            }

            if (value.Type != JTokenType.String)
            {
                throw Wrong(p, value, "the name of an enum value", "", hint);
            }

            var display = p.enumDisplayNames;
            int Find(string name)
            {
                var index = IndexOf(names, name);
                return index >= 0 ? index : IndexOf(display, name);
            }

            // The names of built-in enums are texts for people, so the whole string is tried first.
            var text = (string)value!;
            var single = Find(text);
            if (single >= 0)
            {
                p.enumValueIndex = single;
                return;
            }

            var indexes = text.Split(',', '|').Select(Find).ToList();
            if (indexes.Contains(-1))
            {
                throw Wrong(p, value, "the name of an enum value", "", hint);
            }

            p.intValue = PropertyTypes.CanCombine(p)
                ? indexes.Aggregate(0, (sum, i) => sum | values[i])
                : throw Wrong(p, value, "one name: the enum has no [Flags]", "", hint);
        }

        private static int IndexOf(string[] names, string name)
        {
            var exact = Array.IndexOf(names, name.Trim());
            return exact >= 0 ? exact : Array.FindIndex(names, n => string.Equals(n, name.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        private static int Mask(SerializedProperty p, JToken value, Func<string, int> indexOf)
        {
            const string expected = "a mask number, the name of a layer, an array of names or layer numbers, Everything or Nothing";
            int Bit(JToken layer)
            {
                if (layer.Type == JTokenType.Integer)
                {
                    return 1 << (int)Whole(p, layer, "", 0, 31);
                }

                var index = layer.Type == JTokenType.String ? indexOf((string)layer!) : -1;
                return index >= 0 ? 1 << index : throw Wrong(p, layer, expected);
            }

            switch (value.Type)
            {
                case JTokenType.Integer:
                    return unchecked((int)(long)Whole(p, value, "", int.MinValue, uint.MaxValue));
                case JTokenType.Array:
                    return value.Aggregate(0, (mask, layer) => mask | Bit(layer));
                case JTokenType.String when string.Equals((string?)value, "Everything", StringComparison.OrdinalIgnoreCase):
                    return -1;
                case JTokenType.String when string.Equals((string?)value, "Nothing", StringComparison.OrdinalIgnoreCase):
                    return 0;
                default:
                    return Bit(value);
            }
        }

        // ----- built-in structs: members that are not given keep their values -----

        private static void SetStruct(SerializedProperty p, JToken value)
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Color:
                    if (value.Type == JTokenType.String && ColorUtility.TryParseHtmlString((string)value!, out var parsed))
                    {
                        p.colorValue = parsed;
                        return;
                    }

                    p.colorValue = ColorOf(p, value, "", p.colorValue);
                    break;
                case SerializedPropertyType.Vector2:
                    p.vector2Value = VectorOf(p, value, "", p.vector2Value, "x", "y");
                    break;
                case SerializedPropertyType.Vector3:
                    p.vector3Value = VectorOf(p, value, "", p.vector3Value, "x", "y", "z");
                    break;
                case SerializedPropertyType.Vector4:
                    p.vector4Value = VectorOf(p, value, "", p.vector4Value, "x", "y", "z", "w");
                    break;
                case SerializedPropertyType.Quaternion:
                    p.quaternionValue = Rotation(p, value);
                    break;
                case SerializedPropertyType.Vector2Int:
                    p.vector2IntValue = (Vector2Int)VectorOf(p, value, "", (Vector3Int)p.vector2IntValue, "x", "y");
                    break;
                case SerializedPropertyType.Vector3Int:
                    p.vector3IntValue = VectorOf(p, value, "", p.vector3IntValue, "x", "y", "z");
                    break;
                case SerializedPropertyType.Rect:
                    var rect = p.rectValue;
                    var r = Members(p, value, "", "x", "y", "width", "height");
                    p.rectValue = new Rect(
                        Single(p, r, "", "x", rect.x), Single(p, r, "", "y", rect.y),
                        Single(p, r, "", "width", rect.width), Single(p, r, "", "height", rect.height));
                    break;
                case SerializedPropertyType.RectInt:
                    var rectInt = p.rectIntValue;
                    var ri = Members(p, value, "", "x", "y", "width", "height");
                    p.rectIntValue = new RectInt(
                        Int(p, ri, "", "x", rectInt.x), Int(p, ri, "", "y", rectInt.y),
                        Int(p, ri, "", "width", rectInt.width), Int(p, ri, "", "height", rectInt.height));
                    break;
                case SerializedPropertyType.Bounds:
                    var bounds = p.boundsValue;
                    var b = Members(p, value, "", "center", "size");
                    p.boundsValue = new Bounds(
                        b["center"] is { } center ? (Vector3)VectorOf(p, center, ".center", bounds.center, "x", "y", "z") : bounds.center,
                        b["size"] is { } size ? (Vector3)VectorOf(p, size, ".size", bounds.size, "x", "y", "z") : bounds.size);
                    break;
                case SerializedPropertyType.BoundsInt:
                    var boundsInt = p.boundsIntValue;
                    var bi = Members(p, value, "", "position", "size");
                    p.boundsIntValue = new BoundsInt(
                        bi["position"] is { } position ? VectorOf(p, position, ".position", boundsInt.position, "x", "y", "z") : boundsInt.position,
                        bi["size"] is { } sizeInt ? VectorOf(p, sizeInt, ".size", boundsInt.size, "x", "y", "z") : boundsInt.size);
                    break;
                default:
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments, $"'{PropertyPaths.Of(p)}' is of type {p.propertyType}, which cannot be written.");
            }
        }

        private static Vector4 VectorOf(SerializedProperty p, JToken value, string part, Vector4 current, params string[] names)
        {
            var members = Members(p, value, part, names);
            for (var i = 0; i < names.Length; i++)
            {
                current[i] = Single(p, members, part, names[i], current[i]);
            }

            return current;
        }

        private static Vector3Int VectorOf(SerializedProperty p, JToken value, string part, Vector3Int current, params string[] names)
        {
            var members = Members(p, value, part, names);
            for (var i = 0; i < names.Length; i++)
            {
                current[i] = Int(p, members, part, names[i], current[i]);
            }

            return current;
        }

        private static Color ColorOf(SerializedProperty p, JToken value, string part, Color current)
        {
            if (!(value is JObject))
            {
                throw Wrong(p, value, "{r, g, b, a} with parts from 0 to 1, or a string such as #FF8000", part);
            }

            var m = Members(p, value, part, "r", "g", "b", "a");
            return new Color(
                Single(p, m, part, "r", current.r), Single(p, m, part, "g", current.g),
                Single(p, m, part, "b", current.b), Single(p, m, part, "a", current.a));
        }

        private static Quaternion Rotation(SerializedProperty p, JToken value)
        {
            const string expected = "{x, y, z, w}, or {euler: {x, y, z}} in degrees";
            if (!(value is JObject body))
            {
                throw Wrong(p, value, expected);
            }

            if (body["euler"] is { } euler)
            {
                Members(p, value, "", "euler");
                return Quaternion.Euler(VectorOf(p, euler, ".euler", p.quaternionValue.eulerAngles, "x", "y", "z"));
            }

            // Not a set of independent members: three Euler angles by mistake would give nonsense.
            var members = Members(p, value, "", "x", "y", "z", "w");
            var all = members.Count == 4 ? VectorOf(p, value, "", Vector4.zero, "x", "y", "z", "w") : throw Wrong(p, value, expected);
            if (all.magnitude < 1e-5f || float.IsInfinity(all.magnitude))
            {
                throw Wrong(p, value, expected + ", not zero and not infinite");
            }

            all.Normalize();
            return new Quaternion(all.x, all.y, all.z, all.w);
        }

        private static AnimationCurve Curve(SerializedProperty p, JToken value)
        {
            var body = Members(p, value, "", "keys", "preWrapMode", "postWrapMode");
            var current = p.animationCurveValue;
            var curve = new AnimationCurve
            {
                preWrapMode = Name(p, body, "preWrapMode", current.preWrapMode),
                postWrapMode = Name(p, body, "postWrapMode", current.postWrapMode)
            };
            if (!(body["keys"] is { } list))
            {
                curve.keys = current.keys;
                return curve;
            }

            var keys = list as JArray ?? throw Wrong(p, list, "an array of {time, value}", ".keys");
            var smooth = new List<float>();
            for (var i = 0; i < keys.Count; i++)
            {
                var part = $".keys[{i}]";
                var m = Members(p, keys[i], part, "time", "value", "inTangent", "outTangent", "inWeight", "outWeight", "weightedMode");
                var time = Single(p, m["time"] ?? throw Wrong(p, keys[i], "an object with 'time' and 'value'", part), part + ".time");
                var key = new Keyframe(
                    time,
                    Single(p, m["value"] ?? throw Wrong(p, keys[i], "an object with 'time' and 'value'", part), part + ".value"),
                    Single(p, m, part, "inTangent", 0),
                    Single(p, m, part, "outTangent", 0));
                if (m["weightedMode"] != null || m["inWeight"] != null || m["outWeight"] != null)
                {
                    key.weightedMode = Name(p, m, "weightedMode", WeightedMode.Both, part);
                    key.inWeight = Single(p, m, part, "inWeight", 1f / 3);
                    key.outWeight = Single(p, m, part, "outWeight", 1f / 3);
                }

                if (curve.AddKey(key) < 0)
                {
                    throw Wrong(p, keys[i], "a key at a time of its own", part);
                }

                if (m["inTangent"] == null && m["outTangent"] == null)
                {
                    smooth.Add(time);
                }
            }

            // Only now are the neighbours there that the slope depends on. The curve has sorted the keys by time.
            for (var i = 0; i < curve.length; i++)
            {
                if (smooth.Contains(curve[i].time))
                {
                    curve.SmoothTangents(i, 0);
                }
            }

            return curve;
        }

        private static Gradient GradientOf(SerializedProperty p, JToken value)
        {
            var body = Members(p, value, "", "mode", "colorKeys", "alphaKeys");
            var current = p.gradientValue;
            return new Gradient
            {
                mode = Name(p, body, "mode", current.mode),
                colorSpace = current.colorSpace,
                colorKeys = GradientKeys(p, body, "colorKeys", "color", current.colorKeys,
                    (key, part, time) => new GradientColorKey(ColorOf(p, key, part, Color.white), time)),
                alphaKeys = GradientKeys(p, body, "alphaKeys", "alpha", current.alphaKeys,
                    (key, part, time) => new GradientAlphaKey(Single(p, key, part), time))
            };
        }

        private static T[] GradientKeys<T>(
            SerializedProperty p, JObject body, string list, string member, T[] current, Func<JToken, string, float, T> create)
        {
            if (!(body[list] is { } value))
            {
                return current;
            }

            if (!(value is JArray keys) || keys.Count == 0 || keys.Count > MaxGradientKeys)
            {
                throw Wrong(p, value, $"an array of 1 to {MaxGradientKeys} keys", "." + list);
            }

            return keys.Select((key, i) =>
            {
                var part = $".{list}[{i}]";
                var m = Members(p, key, part, member, "time");
                if (m.Count < 2)
                {
                    throw Wrong(p, key, $"an object with '{member}' and 'time'", part);
                }

                return create(m[member]!, part + "." + member, Single(p, m["time"]!, part + ".time"));
            }).ToArray();
        }

        // ----- tokens -----

        private static T Name<T>(SerializedProperty p, JObject body, string member, T current, string part = "")
            where T : struct, Enum
        {
            return body[member] is not { } value ? current
                : value.Type == JTokenType.String && Enum.TryParse<T>((string)value!, true, out var parsed) && Enum.IsDefined(typeof(T), parsed) ? parsed
                : throw Wrong(p, value, "one of " + string.Join(", ", Enum.GetNames(typeof(T))), part + "." + member);
        }

        private static float Single(SerializedProperty p, JObject body, string part, string member, float current)
        {
            return body[member] is { } value ? Single(p, value, part + "." + member) : current;
        }

        private static int Int(SerializedProperty p, JObject body, string part, string member, int current)
        {
            return body[member] is { } value ? (int)Whole(p, value, part + "." + member, int.MinValue, int.MaxValue) : current;
        }

        private static float Single(SerializedProperty p, JToken value, string part)
        {
            var number = Real(p, value, part);
            return double.IsInfinity(number) || Math.Abs(number) <= float.MaxValue
                ? (float)number
                : throw Wrong(p, value, "a number that fits a float", part);
        }

        private static double Real(SerializedProperty p, JToken value, string part)
        {
            if (value.Type == JTokenType.String && (string?)value is "Infinity" or "-Infinity")
            {
                return (string?)value == "Infinity" ? double.PositiveInfinity : double.NegativeInfinity;
            }

            if (value.Type == JTokenType.Integer || value.Type == JTokenType.Float)
            {
                var raw = ((JValue)value).Value;
                var number = raw is BigInteger big ? (double)big : Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                if (!double.IsNaN(number) && !double.IsInfinity(number))
                {
                    return number;
                }
            }

            throw Wrong(p, value, "a number", part);
        }

        private static decimal Whole(SerializedProperty p, JToken value, string part, decimal min, decimal max)
        {
            if (value.Type == JTokenType.Integer || value.Type == JTokenType.Float)
            {
                try
                {
                    var raw = ((JValue)value).Value;
                    var number = raw is BigInteger big ? (decimal)big : Convert.ToDecimal(raw, CultureInfo.InvariantCulture);
                    if (number == decimal.Truncate(number) && number >= min && number <= max)
                    {
                        return number;
                    }
                }
                catch (OverflowException)
                {
                    // Far out of any range; the message below says which one.
                }
            }

            throw Wrong(p, value, $"a whole number from {min} to {max}", part);
        }

        /// <param name="names">The members that are possible; none when the caller checks them.</param>
        private static JObject Members(SerializedProperty p, JToken value, string part = "", params string[] names)
        {
            var expected = names.Length > 0 ? "{" + string.Join(", ", names) + "}" : "an object";
            if (!(value is JObject body))
            {
                throw Wrong(p, value, expected, part);
            }

            var unknown = names.Length > 0 ? body.Properties().FirstOrDefault(m => !names.Contains(m.Name)) : null;
            if (unknown != null || (names.Length > 0 && body.Count == 0))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{PropertyPaths.Of(p)}{part}' must be {expected}, " + (unknown != null ? $"but has '{unknown.Name}'." : "but is empty."));
            }

            return body;
        }

        private static ToolException Wrong(SerializedProperty p, JToken value, string expected, string part = "", string? hint = null)
        {
            var text = value.ToString(Formatting.None);
            return new ToolException(
                ToolErrorCodes.InvalidArguments,
                $"'{PropertyPaths.Of(p)}{part}' must be {expected}, got {(text.Length > 100 ? text.Substring(0, 100) + "..." : text)}.",
                hint);
        }
    }
}
