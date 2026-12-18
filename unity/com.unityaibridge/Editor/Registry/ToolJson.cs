#nullable enable

using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using UnityEngine;

namespace UnityAiBridge.Editor.Registry
{
    /// <summary>
    /// JSON form of tool arguments and results. <see cref="SchemaBuilder"/> describes the same form to the agent.
    /// </summary>
    internal static class ToolJson
    {
        public static readonly IContractResolver Contracts = new DefaultContractResolver
        {
            NamingStrategy = new CamelCaseNamingStrategy(false, false)
        };

        private static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
        {
            ContractResolver = Contracts,
            Converters = { new StringEnumConverter(), new UnityStructConverter(), new UnityObjectGuard() },
            // Saves the agent's context; on input null means "not given".
            NullValueHandling = NullValueHandling.Ignore,
            // Strings that look like dates and "$type" keys are data, not instructions for the parser.
            DateParseHandling = DateParseHandling.None,
            MetadataPropertyHandling = MetadataPropertyHandling.Ignore
        };

        public static JToken ToToken(object value)
        {
            // Create, not CreateDefault: a Unity project may change JsonConvert.DefaultSettings.
            return value as JToken ?? JToken.FromObject(value, JsonSerializer.Create(Settings));
        }

        public static object? FromToken(JToken token, Type type)
        {
            return type.IsInstanceOfType(token) ? token : token.ToObject(type, JsonSerializer.Create(Settings));
        }
    }

    /// <summary>
    /// Writes Unity structs by their fields. Left alone, Json.NET would also write computed properties
    /// and fail on the endless <c>Vector3.normalized.normalized</c>.
    /// </summary>
    internal sealed class UnityStructConverter : JsonConverter
    {
        private static readonly Dictionary<Type, string[]> Fields = new Dictionary<Type, string[]>
        {
            [typeof(Vector2)] = new[] { "x", "y" },
            [typeof(Vector3)] = new[] { "x", "y", "z" },
            [typeof(Vector4)] = new[] { "x", "y", "z", "w" },
            [typeof(Quaternion)] = new[] { "x", "y", "z", "w" },
            [typeof(Color)] = new[] { "r", "g", "b", "a" }
        };

        /// <summary>Field names of a supported struct; all are of type float.</summary>
        public static bool TryGetFields(Type type, out string[] fields)
        {
            return Fields.TryGetValue(type, out fields);
        }

        /// <summary>The alpha of a color may be left out and is 1 then.</summary>
        public static bool IsOptional(Type type, string field)
        {
            return type == typeof(Color) && field == "a";
        }

        public override bool CanConvert(Type objectType)
        {
            return Fields.ContainsKey(Nullable.GetUnderlyingType(objectType) ?? objectType);
        }

        public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
        {
            var type = value!.GetType();
            writer.WriteStartObject();
            foreach (var field in Fields[type])
            {
                writer.WritePropertyName(field);
                writer.WriteValue((float)type.GetField(field).GetValue(value));
            }

            writer.WriteEndObject();
        }

        public override object? ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer)
        {
            if (reader.TokenType == JsonToken.Null)
            {
                return null;
            }

            var type = Nullable.GetUnderlyingType(objectType) ?? objectType;
            var body = JObject.Load(reader);
            var value = Activator.CreateInstance(type);
            foreach (var field in Fields[type])
            {
                var token = body[field];
                if (token == null && !IsOptional(type, field))
                {
                    throw new JsonSerializationException($"{type.Name} needs '{field}'.");
                }

                type.GetField(field).SetValue(value, token == null ? 1f : token.Value<float>());
            }

            return value;
        }
    }

    /// <summary>Stops a tool from returning a scene object or an asset as is: that would dump half of the scene.</summary>
    internal sealed class UnityObjectGuard : JsonConverter
    {
        public override bool CanRead => false;

        public override bool CanConvert(Type objectType)
        {
            return typeof(UnityEngine.Object).IsAssignableFrom(objectType);
        }

        public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
        {
            throw new JsonSerializationException(
                $"The result contains a {value!.GetType().Name}. Return its id from ToolContext.Objects.GetId instead.");
        }

        public override object ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer)
        {
            throw new NotSupportedException();
        }
    }
}
