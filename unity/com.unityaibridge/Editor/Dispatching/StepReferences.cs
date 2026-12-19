#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Editor.Dispatching
{
    /// <summary>
    /// Values in the arguments of a batch that come from the results of earlier steps: <c>$steps[0].id</c>, <c>$steps[1].copies[0].copy.id</c>.
    /// Only a whole string is a reference, and it is replaced by the value as it is, also by an object or a number.
    /// A string that begins with <c>$$steps[</c> stands for itself without the first sign.
    /// </summary>
    internal static class StepReferences
    {
        private const string Start = "$steps[";
        private const string Escaped = "$" + Start;

        private static readonly Regex Form = new Regex(
            @"\A\$steps\[(?<step>[0-9]{1,4})\](?<path>(\.[\w$-]+|\[[0-9]{1,9}\])*)\z", RegexOptions.CultureInvariant);

        private static readonly Regex Part = new Regex(@"\.(?<name>[\w$-]+)|\[(?<index>[0-9]+)\]", RegexOptions.CultureInvariant);

        public static bool IsReference(JToken value)
        {
            return TextOf(value)?.StartsWith(Start, StringComparison.Ordinal) == true;
        }

        /// <summary>The arguments have a reference, or a string that must lose its escape.</summary>
        public static bool HasAny(JObject? args)
        {
            return args != null && args.DescendantsAndSelf().Any(v => IsReference(v) || IsEscaped(v));
        }

        /// <summary>Finds references that cannot work, before anything is run.</summary>
        /// <param name="step">The index of the step that has the arguments.</param>
        /// <exception cref="ToolException">A reference has a wrong form, or leads to this step or a later one.</exception>
        public static void Check(JObject? args, int step)
        {
            foreach (var value in args?.DescendantsAndSelf().Where(IsReference) ?? Enumerable.Empty<JToken>())
            {
                var text = TextOf(value)!;
                var match = Form.Match(text);
                if (!match.Success)
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"'{text}' is not a reference to the result of a step.",
                        "Write $steps[0].id, or $steps[0].copies[1].copy.id. To give a text that begins so, write $$steps[.");
                }

                if (IndexOf(match) >= step)
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"'{text}' leads to a step that has not run before steps[{step}].",
                        "A step can use only the results of the steps before it; the first one is $steps[0].");
                }
            }
        }

        /// <summary>Puts the values in. The given arguments stay as they are.</summary>
        /// <param name="results">What the steps before this one have returned; null for a step that has failed.</param>
        /// <exception cref="ToolException">A step has no such value.</exception>
        public static JObject Resolve(JObject? args, IReadOnlyList<(bool Ok, JToken? Data)> results)
        {
            return (JObject)Replace(args ?? new JObject(), results);
        }

        private static JToken Replace(JToken value, IReadOnlyList<(bool Ok, JToken? Data)> results)
        {
            switch (value)
            {
                case JObject body:
                    return new JObject(body.Properties().Select(p => new JProperty(p.Name, Replace(p.Value, results))));
                case JArray array:
                    return new JArray(array.Select(v => Replace(v, results)));
                default:
                    return IsReference(value) ? Read(TextOf(value)!, results)
                        : IsEscaped(value) ? new JValue(TextOf(value)!.Substring(1))
                        : value.DeepClone();
            }
        }

        private static JToken Read(string text, IReadOnlyList<(bool Ok, JToken? Data)> results)
        {
            var match = Form.Match(text);
            var step = IndexOf(match);
            var (ok, data) = results[step];
            if (!ok)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{text}' has no value: steps[{step}] failed.", "Leave this step out, or correct the one before.");
            }

            var value = data;
            var place = $"$steps[{step}]";
            foreach (Match part in Part.Matches(match.Groups["path"].Value))
            {
                var next = part.Groups["name"].Success
                    ? (value as JObject)?[part.Groups["name"].Value]
                    : value is JArray array && int.Parse(part.Groups["index"].Value, CultureInfo.InvariantCulture) is var i && i < array.Count ? array[i] : null;
                if (next == null)
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments, $"'{text}' has no value: '{place}' has no '{part.Value.TrimStart('.')}'.", $"'{place}' {Describe(value)}");
                }

                value = next;
                place += part.Value;
            }

            return value?.DeepClone() ?? throw new ToolException(
                ToolErrorCodes.InvalidArguments, $"'{text}' has no value: steps[{step}] returned no data.");
        }

        private static string Describe(JToken? value)
        {
            return value switch
            {
                null => "returned no data.",
                JObject body => body.Count == 0 ? "is an empty object." : $"has: {string.Join(", ", body.Properties().Select(p => p.Name))}. Members that are null are left out.",
                JArray array => $"is a list of {array.Count}; the first index is 0.",
                _ => $"is a {value.Type.ToString().ToLowerInvariant()}."
            };
        }

        private static int IndexOf(Match match)
        {
            return int.Parse(match.Groups["step"].Value, CultureInfo.InvariantCulture);
        }

        private static bool IsEscaped(JToken value)
        {
            return TextOf(value)?.StartsWith(Escaped, StringComparison.Ordinal) == true;
        }

        private static string? TextOf(JToken value)
        {
            return value.Type == JTokenType.String ? (string?)value : null;
        }
    }
}
