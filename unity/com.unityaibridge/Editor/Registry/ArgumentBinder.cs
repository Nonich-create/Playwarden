#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Editor.Registry
{
    /// <summary>Checks the arguments of a call against the tool's schema and turns them into method parameters.</summary>
    internal sealed class ArgumentBinder
    {
        private readonly List<string> _problems = new List<string>();
        private readonly List<string> _hints = new List<string>();
        private readonly Predicate<JToken>? _isLater;

        private ArgumentBinder(Predicate<JToken>? isLater = null)
        {
            _isLater = isLater;
        }

        /// <summary>Values in the order of the method's signature; places of injected parameters are left null.</summary>
        /// <exception cref="ToolException">Lists everything that is wrong, so that the agent can fix it in one go.</exception>
        public static object?[] Bind(ToolDefinition tool, JObject? args)
        {
            args ??= new JObject();
            var binder = new ArgumentBinder();
            binder.CheckObject(args, tool.InputSchema, "");

            // Values are converted only when all of them have the right shape.
            var values = binder._problems.Count == 0 ? binder.Convert(tool, args) : Array.Empty<object?>();
            binder.ThrowProblems(tool);
            return values;
        }

        /// <summary>Checks the names and the shape of arguments of which some are not known yet.</summary>
        /// <param name="isLater">True for a value that is put in later and is not looked at now.</param>
        /// <exception cref="ToolException">Lists everything that is wrong.</exception>
        public static void CheckShape(ToolDefinition tool, JObject? args, Predicate<JToken> isLater)
        {
            var binder = new ArgumentBinder(isLater);
            binder.CheckObject(args ?? new JObject(), tool.InputSchema, "");
            binder.ThrowProblems(tool);
        }

        private void ThrowProblems(ToolDefinition tool)
        {
            if (_problems.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"Invalid arguments for '{tool.Name}': {string.Join("; ", _problems)}.",
                    _hints.Count > 0 ? string.Join(" ", _hints) : null);
            }
        }

        private object?[] Convert(ToolDefinition tool, JObject args)
        {
            var values = new object?[tool.Parameters.Count];
            for (var i = 0; i < values.Length; i++)
            {
                var parameter = tool.Parameters[i];
                if (parameter.Injected)
                {
                    continue;
                }

                var token = args[parameter.Name];
                if (token == null || IsOmitted(token, (JObject)tool.InputSchema["properties"]![parameter.Name]!))
                {
                    values[i] = parameter.DefaultValue;
                    continue;
                }

                try
                {
                    values[i] = ToolJson.FromToken(token, parameter.Type);
                }
                catch (Exception e)
                {
                    // Numbers out of range, and whatever the constructors and setters of a DTO reject.
                    _problems.Add($"'{parameter.Name}' is not accepted: {e.Message.TrimEnd('.')}");
                }
            }

            return values;
        }

        private void Check(JToken value, JObject schema, string path)
        {
            if (_isLater?.Invoke(value) == true)
            {
                return;
            }

            var types = TypesOf(schema);
            if (types.Count > 0 && !types.Any(t => Matches(value, t)))
            {
                _problems.Add($"'{path}' must be {string.Join(" or ", types)}, got {NameOf(value)}");
                return;
            }

            if (schema["enum"] is JArray allowed && value.Type == JTokenType.String
                && !allowed.Any(a => string.Equals((string?)a, (string?)value, StringComparison.OrdinalIgnoreCase)))
            {
                var names = allowed.Where(a => a.Type != JTokenType.Null);
                _problems.Add($"'{path}' must be one of {string.Join(", ", names)}, got '{value}'");
            }
            else if (value is JObject body)
            {
                CheckObject(body, schema, path);
            }
            else if (value is JArray array && schema["items"] is JObject items)
            {
                for (var i = 0; i < array.Count; i++)
                {
                    Check(array[i], items, $"{path}[{i}]");
                }
            }
        }

        private void CheckObject(JObject value, JObject schema, string path)
        {
            var prefix = path.Length == 0 ? "" : path + ".";
            var properties = schema["properties"] as JObject ?? new JObject();
            foreach (var property in value.Properties())
            {
                if (properties[property.Name] is JObject known)
                {
                    if (!IsOmitted(property.Value, known))
                    {
                        Check(property.Value, known, prefix + property.Name);
                    }
                }
                else if (schema["additionalProperties"] is JObject any)
                {
                    Check(property.Value, any, prefix + property.Name);
                }
                else if (schema["additionalProperties"] != null)
                {
                    ReportUnknown(property.Name, prefix, properties);
                }
            }

            foreach (var name in (schema["required"] as JArray ?? new JArray()).Select(n => (string)n!))
            {
                if (value[name] is not { } given || IsOmitted(given, (JObject)properties[name]!))
                {
                    _problems.Add($"'{prefix}{name}' is required");
                }
            }
        }

        private void ReportUnknown(string name, string prefix, JObject properties)
        {
            _problems.Add($"'{prefix}{name}' is unknown");
            var names = properties.Properties().Select(p => p.Name).ToList();
            var closest = NameSuggester.Closest(name, names);
            _hints.Add(closest != null ? $"Did you mean '{prefix}{closest}' instead of '{prefix}{name}'?"
                : names.Count > 0 ? $"Known names: {string.Join(", ", names.Select(n => prefix + n))}."
                : "The tool takes no arguments.");
        }

        // Many clients send null for a parameter they do not want to set.
        private static bool IsOmitted(JToken value, JObject schema)
        {
            var types = TypesOf(schema);
            return value.Type == JTokenType.Null && types.Count > 0 && !types.Contains("null");
        }

        private static List<string> TypesOf(JObject schema)
        {
            return schema["type"] switch
            {
                null => new List<string>(),
                JArray several => several.Select(t => (string)t!).ToList(),
                var one => new List<string> { (string)one! }
            };
        }

        private static bool Matches(JToken value, string type)
        {
            switch (type)
            {
                case "null":
                    return value.Type == JTokenType.Null;
                case "string":
                    return value.Type == JTokenType.String;
                case "boolean":
                    return value.Type == JTokenType.Boolean;
                case "integer":
                    // 5.0 is an integer too.
                    return value.Type == JTokenType.Integer
                           || (value.Type == JTokenType.Float && (double)value % 1 == 0);
                case "number":
                    return value.Type == JTokenType.Integer
                           || (value.Type == JTokenType.Float && !double.IsNaN((double)value) && !double.IsInfinity((double)value));
                case "array":
                    return value.Type == JTokenType.Array;
                case "object":
                    return value.Type == JTokenType.Object;
                default:
                    throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown schema type.");
            }
        }

        private static string NameOf(JToken value)
        {
            return value.Type == JTokenType.Float || value.Type == JTokenType.Integer
                ? $"number {value.ToString(Formatting.None)}"
                : value.Type.ToString().ToLowerInvariant();
        }
    }
}
