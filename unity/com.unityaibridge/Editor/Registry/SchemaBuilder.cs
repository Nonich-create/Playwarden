#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Editor.Registry
{
    /// <summary>
    /// Builds the JSON Schema of tool arguments. <see cref="ArgumentBinder"/> checks calls against it,
    /// so every keyword used here must be supported there.
    /// </summary>
    internal static class SchemaBuilder
    {
        private static readonly HashSet<Type> Integers = new HashSet<Type>
        {
            typeof(int), typeof(long), typeof(short), typeof(byte),
            typeof(uint), typeof(ulong), typeof(ushort), typeof(sbyte)
        };

        private static readonly HashSet<Type> Numbers = new HashSet<Type> { typeof(float), typeof(double), typeof(decimal) };

        /// <exception cref="NotSupportedException">A parameter type cannot be described.</exception>
        public static JObject ForParameters(IEnumerable<ToolParameter> parameters)
        {
            var properties = new JObject();
            var required = new JArray();
            foreach (var parameter in parameters.Where(p => !p.Injected))
            {
                var schema = ForType(parameter.Type);
                Describe(schema, parameter.Description);
                if (parameter.DefaultValue != null)
                {
                    schema["default"] = ToolJson.ToToken(parameter.DefaultValue);
                }

                properties[parameter.Name] = schema;
                if (parameter.Required)
                {
                    required.Add(parameter.Name);
                }
            }

            return ClosedObject(properties, required);
        }

        /// <exception cref="NotSupportedException">The type cannot be described.</exception>
        public static JObject ForType(Type type)
        {
            return Build(type, new HashSet<Type>());
        }

        private static JObject Build(Type type, HashSet<Type> parents)
        {
            var underlying = Nullable.GetUnderlyingType(type);
            if (underlying != null)
            {
                return AllowNull(Build(underlying, parents));
            }

            if (type == typeof(string))
            {
                return OfType("string");
            }

            if (type == typeof(bool))
            {
                return OfType("boolean");
            }

            if (Integers.Contains(type))
            {
                return OfType("integer");
            }

            if (Numbers.Contains(type))
            {
                return OfType("number");
            }

            if (type.IsEnum)
            {
                var schema = OfType("string");
                schema["enum"] = new JArray(Enum.GetValues(type).Cast<object>().Distinct().Select(ToolJson.ToToken));
                return schema;
            }

            if (UnityStructConverter.TryGetFields(type, out var fields))
            {
                return ClosedObject(
                    new JObject(fields.Select(f => new JProperty(f, OfType("number")))),
                    new JArray(fields.Where(f => !UnityStructConverter.IsOptional(type, f))));
            }

            if (type == typeof(JToken))
            {
                return new JObject();
            }

            if (type == typeof(JObject))
            {
                return OfType("object");
            }

            if (type == typeof(JArray))
            {
                return ArrayOf(new JObject());
            }

            return BuildComposite(type, parents);
        }

        private static JObject BuildComposite(Type type, HashSet<Type> parents)
        {
            if (typeof(UnityEngine.Object).IsAssignableFrom(type))
            {
                throw new NotSupportedException(
                    $"{type.Name} cannot be passed as JSON. Take a string and call ToolContext.Objects.Resolve<{type.Name}>.");
            }

            if (!parents.Add(type))
            {
                throw new NotSupportedException($"{type.Name} contains itself. Recursive types are not supported, use JToken.");
            }

            JObject schema;
            var contract = ToolJson.Contracts.ResolveContract(type);
            if (contract is JsonArrayContract { CollectionItemType: { } item } && !(type.IsArray && type.GetArrayRank() > 1))
            {
                schema = ArrayOf(Build(item, parents));
            }
            else if (contract is JsonDictionaryContract { DictionaryValueType: { } value } dictionary
                     && dictionary.DictionaryKeyType == typeof(string))
            {
                schema = OfType("object");
                schema["additionalProperties"] = Build(value, parents);
            }
            else if (contract is JsonObjectContract dto && IsDto(type, dto))
            {
                schema = BuildDto(dto, parents);
            }
            else
            {
                throw new NotSupportedException(
                    $"type {type.Name} is not supported. To have it supplied by the bridge, "
                    + "register it with ToolServices.Register from [InitializeOnLoad].");
            }

            parents.Remove(type);
            return schema;
        }

        private static JObject BuildDto(JsonObjectContract contract, HashSet<Type> parents)
        {
            var properties = new JObject();
            var required = new JArray();
            foreach (var property in contract.Properties)
            {
                var canSet = property.Writable || contract.CreatorParameters.GetClosestMatchProperty(property.PropertyName!) != null;
                if (property.Ignored || !canSet)
                {
                    continue;
                }

                JObject schema;
                try
                {
                    schema = Build(property.PropertyType!, parents);
                }
                catch (NotSupportedException e)
                {
                    throw new NotSupportedException($"{contract.UnderlyingType.Name}.{property.UnderlyingName}: {e.Message}");
                }

                var isRequired = property.IsRequiredSpecified ? property.Required : contract.ItemRequired ?? Required.Default;
                if (isRequired == Required.AllowNull)
                {
                    AllowNull(schema);
                }

                if (isRequired == Required.Always || isRequired == Required.AllowNull)
                {
                    required.Add(property.PropertyName!);
                }

                Describe(schema, property.AttributeProvider?.GetAttributes(typeof(ToolParamAttribute), true)
                    .Cast<ToolParamAttribute>().FirstOrDefault()?.Description);
                properties[property.PropertyName!] = schema;
            }

            return ClosedObject(properties, required);
        }

        private static bool IsDto(Type type, JsonObjectContract contract)
        {
            // Engine and framework classes would get a schema too, but a misleading one.
            var ns = type.Namespace ?? "";
            var isForeign = new[] { "System", "UnityEngine", "UnityEditor" }.Any(p => ns == p || ns.StartsWith(p + "."));
            var canCreate = type.IsValueType || contract.CreatorParameters.Count > 0
                            || (contract.DefaultCreator != null && !contract.DefaultCreatorNonPublic);
            return !isForeign && !type.IsAbstract && canCreate && contract.Converter == null;
        }

        private static JObject OfType(string type)
        {
            return new JObject { ["type"] = type };
        }

        private static JObject ArrayOf(JObject item)
        {
            return new JObject { ["type"] = "array", ["items"] = item };
        }

        private static JObject ClosedObject(JObject properties, JArray required)
        {
            var schema = OfType("object");
            schema["properties"] = properties;
            if (required.Count > 0)
            {
                schema["required"] = required;
            }

            schema["additionalProperties"] = false;
            return schema;
        }

        private static JObject AllowNull(JObject schema)
        {
            if (schema["type"] is JValue type)
            {
                schema["type"] = new JArray(type, "null");
                (schema["enum"] as JArray)?.Add(JValue.CreateNull());
            }

            return schema;
        }

        private static void Describe(JObject schema, string? description)
        {
            if (!string.IsNullOrEmpty(description))
            {
                schema["description"] = description;
            }
        }
    }
}
