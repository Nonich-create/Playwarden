#nullable enable

using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Objects
{
    /// <summary>
    /// Turns serialized properties into JSON of the form that <see cref="PropertyWriter"/> accepts. What does not
    /// fit the limits is left out and named in <c>truncated</c>.
    /// </summary>
    internal sealed class PropertyReader
    {
        public const int MaxItems = 50;

        private const int MaxText = 4000;
        private const int MaxNames = 60;

        // Characters of the answer, roughly. The server cuts the text of an answer at 40 000.
        private const int MaxLength = 30000;

        private static readonly Regex Indexes = new Regex("\\[[0-9]+\\]", RegexOptions.CultureInvariant);

        private readonly IObjectResolver _objects;
        private readonly JObject _types = new JObject();
        private readonly JObject _truncated = new JObject();
        private int _left = MaxLength;

        private PropertyReader(IObjectResolver objects)
        {
            _objects = objects;
        }

        /// <param name="property">Null for the whole object.</param>
        /// <param name="depth">How many levels of nested objects to show below the fields of the given one.</param>
        public static JObject Read(IObjectResolver objects, SerializedObject owner, SerializedProperty? property, int depth)
        {
            var reader = new PropertyReader(objects);
            var result = new JObject();
            if (property == null)
            {
                result["type"] = owner.targetObject.GetType().FullName;

                // The class is told by the type already.
                var fields = PropertyPaths.Children(owner, null).Where(p => p.propertyPath != "m_Script");
                result["value"] = reader.Fields(fields, "", depth);
            }
            else
            {
                result["path"] = PropertyPaths.Of(property);
                result["type"] = PropertyTypes.Describe(property);
                result["value"] = reader.Value(property, depth + 1);
            }

            if (reader._types.Count > 0)
            {
                result["types"] = reader._types;
            }

            if (reader._truncated.Count > 0)
            {
                result["truncated"] = reader._truncated;
            }

            return result;
        }

        private JObject Fields(IEnumerable<SerializedProperty> fields, string path, int depth)
        {
            var result = new JObject();
            var skipped = new List<string>();
            foreach (var field in fields)
            {
                if (_left <= 0)
                {
                    skipped.Add(field.name);
                    continue;
                }

                AddType(PropertyPaths.Of(field), field);
                _left -= field.name.Length + 4;
                var value = Value(field, depth);
                if (value != null)
                {
                    result[field.name] = value;
                }
            }

            if (skipped.Count > 0)
            {
                _truncated[path.Length == 0 ? "*" : path + ".*"] =
                    $"The answer is too long. Read these by their paths: {string.Join(", ", skipped.Take(MaxNames))}{(skipped.Count > MaxNames ? ", ..." : "")}.";
            }

            return result;
        }

        // One entry for all elements of an array.
        private void AddType(string path, SerializedProperty p)
        {
            var key = Indexes.Replace(path, "[]");
            if (_types[key] == null)
            {
                var type = PropertyTypes.Describe(p);
                _types[key] = type;
                _left -= key.Length + type.Length + 6;
            }
        }

        // Null means that the value is not shown.
        private JToken? Value(SerializedProperty p, int depth)
        {
            if (PropertyTypes.IsArray(p))
            {
                return Items(p, p.arraySize, p.GetArrayElementAtIndex, depth);
            }

            if (PropertyTypes.IsFixedBuffer(p))
            {
                return Items(p, p.fixedBufferSize, p.GetFixedBufferElementAtIndex, depth);
            }

            if (PropertyTypes.IsComposite(p))
            {
                return Composite(p, depth);
            }

            var value = p.propertyType == SerializedPropertyType.String ? Text(p) : Leaf(p);
            _left -= value.ToString(Formatting.None).Length + 1;
            return value;
        }

        private JToken? Composite(SerializedProperty p, int depth)
        {
            object? instance = null;
            if (p.propertyType == SerializedPropertyType.ManagedReference && (instance = p.managedReferenceValue) == null)
            {
                return JValue.CreateNull();
            }

            var path = PropertyPaths.Of(p);
            if (depth <= 0)
            {
                _truncated[path] = "Deeper than 'depth'. Read it by its path.";
                return null;
            }

            var fields = Fields(PropertyPaths.Children(p.serializedObject, p), path, depth - 1);
            if (instance != null)
            {
                fields.AddFirst(new JProperty("$type", instance.GetType().FullName));
            }

            return fields;
        }

        private JToken? Items(SerializedProperty p, int count, System.Func<int, SerializedProperty> at, int depth)
        {
            var path = PropertyPaths.Of(p);
            if (count > 0 && depth <= 0 && PropertyTypes.IsComposite(at(0)))
            {
                _truncated[path] = $"{count} elements, deeper than 'depth'. Read it by its path.";
                return null;
            }

            var items = new JArray();
            while (items.Count < count && items.Count < MaxItems && _left > 0)
            {
                var item = at(items.Count);
                if (items.Count == 0 && item.propertyType == SerializedPropertyType.Enum)
                {
                    AddType(path + "[]", item);
                }

                items.Add(Value(item, depth)!);
            }

            if (items.Count < count)
            {
                _truncated[path] = $"The first {items.Count} of {count} elements are shown. Read the others one by one, such as '{path}[{items.Count}]'; "
                                   + "writing this value back would cut the array.";
            }

            return items;
        }

        private JToken Text(SerializedProperty p)
        {
            var text = p.stringValue ?? "";
            if (text.Length <= MaxText)
            {
                return text;
            }

            _truncated[PropertyPaths.Of(p)] = $"The first {MaxText} of {text.Length} characters are shown.";
            return text.Substring(0, MaxText);
        }

        private JToken Leaf(SerializedProperty p)
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer:
                    return p.numericType == SerializedPropertyNumericType.UInt64 ? new JValue(p.ulongValue) : new JValue(p.longValue);
                case SerializedPropertyType.ArraySize:
                case SerializedPropertyType.FixedBufferSize:
                    return p.intValue;
                case SerializedPropertyType.Boolean:
                    return p.boolValue;
                case SerializedPropertyType.Float:
                    return p.numericType == SerializedPropertyNumericType.Double ? Number(p.doubleValue) : Number(p.floatValue);
                case SerializedPropertyType.Character:
                    return p.intValue == 0 ? "" : ((char)p.intValue).ToString();
                case SerializedPropertyType.Enum:
                    return EnumNames(p);
                case SerializedPropertyType.LayerMask:
                    return Mask(p.intValue, LayerMask.LayerToName);
                case SerializedPropertyType.RenderingLayerMask:
                    return Mask(unchecked((int)p.uintValue), RenderingLayerMask.RenderingLayerToName);
                case SerializedPropertyType.ObjectReference:
                    return Reference(p.objectReferenceValue, p.objectReferenceInstanceIDValue != 0);
                case SerializedPropertyType.ExposedReference:
                    return Reference(p.exposedReferenceValue, false);
                case SerializedPropertyType.EntityId:
                    return Reference(EditorUtility.EntityIdToObject(p.entityIdValue), p.entityIdValue != EntityId.None);
                case SerializedPropertyType.Color:
                    return Color(p.colorValue);
                case SerializedPropertyType.Vector2:
                    return Vector(p.vector2Value.x, p.vector2Value.y);
                case SerializedPropertyType.Vector3:
                    return Vector(p.vector3Value);
                case SerializedPropertyType.Vector4:
                    var v = p.vector4Value;
                    return Vector(v.x, v.y, v.z, v.w);
                case SerializedPropertyType.Quaternion:
                    var q = p.quaternionValue;
                    return Vector(q.x, q.y, q.z, q.w);
                case SerializedPropertyType.Vector2Int:
                    return new JObject { ["x"] = p.vector2IntValue.x, ["y"] = p.vector2IntValue.y };
                case SerializedPropertyType.Vector3Int:
                    return Vector(p.vector3IntValue);
                case SerializedPropertyType.Rect:
                    var rect = p.rectValue;
                    return new JObject
                    {
                        ["x"] = Number(rect.x), ["y"] = Number(rect.y), ["width"] = Number(rect.width), ["height"] = Number(rect.height)
                    };
                case SerializedPropertyType.RectInt:
                    var rectInt = p.rectIntValue;
                    return new JObject { ["x"] = rectInt.x, ["y"] = rectInt.y, ["width"] = rectInt.width, ["height"] = rectInt.height };
                case SerializedPropertyType.Bounds:
                    return new JObject { ["center"] = Vector(p.boundsValue.center), ["size"] = Vector(p.boundsValue.size) };
                case SerializedPropertyType.BoundsInt:
                    return new JObject { ["position"] = Vector(p.boundsIntValue.position), ["size"] = Vector(p.boundsIntValue.size) };
                case SerializedPropertyType.AnimationCurve:
                    return Curve(p);
                case SerializedPropertyType.Gradient:
                    return GradientOf(p.gradientValue);
                case SerializedPropertyType.Hash128:
                    return p.hash128Value.ToString();
                default:
                    _truncated[PropertyPaths.Of(p)] = $"Values of type {p.propertyType} are not supported.";
                    return JValue.CreateNull();
            }
        }

        // JSON has no infinity, but physics joints use it, for example for breakForce.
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

        private static JObject Vector(Vector3 value)
        {
            return Vector(value.x, value.y, value.z);
        }

        private static JObject Vector(Vector3Int value)
        {
            return new JObject { ["x"] = value.x, ["y"] = value.y, ["z"] = value.z };
        }

        private static JObject Color(Color value)
        {
            return new JObject { ["r"] = Number(value.r), ["g"] = Number(value.g), ["b"] = Number(value.b), ["a"] = Number(value.a) };
        }

        private static JToken EnumNames(SerializedProperty p)
        {
            var names = p.enumNames;
            if (p.enumValueIndex >= 0 && p.enumValueIndex < names.Length)
            {
                return names[p.enumValueIndex];
            }

            var parts = PropertyTypes.Decompose(p.intValue, PropertyTypes.EnumValues(p));
            return parts != null ? string.Join(", ", parts.Select(i => names[i])) : (JToken)p.intValue;
        }

        private static JToken Mask(int mask, System.Func<int, string> nameOf)
        {
            if (mask == -1 || mask == 0)
            {
                return mask == 0 ? "Nothing" : "Everything";
            }

            return new JArray(Enumerable.Range(0, 32).Where(i => (mask & (1 << i)) != 0)
                .Select(i => string.IsNullOrEmpty(nameOf(i)) ? new JValue(i) : new JValue(nameOf(i))));
        }

        private JToken Reference(Object? target, bool assigned)
        {
            if (target == null)
            {
                // The object was deleted, or its asset is gone.
                return assigned ? new JObject { ["missing"] = true } : (JToken)JValue.CreateNull();
            }

            var reference = new JObject { ["id"] = _objects.GetId(target), ["name"] = target.name, ["type"] = target.GetType().Name };
            var path = AssetDatabase.GetAssetPath(target);
            if (!string.IsNullOrEmpty(path))
            {
                reference["assetPath"] = path;
            }

            return reference;
        }

        private JToken Curve(SerializedProperty p)
        {
            var curve = p.animationCurveValue;
            if (curve.length > MaxItems)
            {
                _truncated[PropertyPaths.Of(p)] =
                    $"The first {MaxItems} of {curve.length} keys are shown; writing this value back would cut the curve.";
            }

            return new JObject
            {
                ["keys"] = new JArray(curve.keys.Take(MaxItems).Select(Key)),
                ["preWrapMode"] = curve.preWrapMode.ToString(),
                ["postWrapMode"] = curve.postWrapMode.ToString()
            };
        }

        private static JObject Key(Keyframe key)
        {
            var result = new JObject
            {
                ["time"] = Number(key.time), ["value"] = Number(key.value),
                ["inTangent"] = Number(key.inTangent), ["outTangent"] = Number(key.outTangent)
            };
            if (key.weightedMode != WeightedMode.None)
            {
                result["weightedMode"] = key.weightedMode.ToString();
                result["inWeight"] = Number(key.inWeight);
                result["outWeight"] = Number(key.outWeight);
            }

            return result;
        }

        private static JObject GradientOf(Gradient gradient)
        {
            return new JObject
            {
                ["mode"] = gradient.mode.ToString(),
                ["colorKeys"] = new JArray(gradient.colorKeys.Select(k => new JObject { ["color"] = Color(k.color), ["time"] = k.time })),
                ["alphaKeys"] = new JArray(gradient.alphaKeys.Select(k => new JObject { ["alpha"] = k.alpha, ["time"] = k.time }))
            };
        }
    }
}
