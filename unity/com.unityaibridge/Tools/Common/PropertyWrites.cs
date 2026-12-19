#nullable enable

using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    public sealed class PropertyChange
    {
        public string? Type { get; set; }

        public JToken? Before { get; set; }

        /// <summary>Read back from the object, which may have corrected the value.</summary>
        public JToken? After { get; set; }

        /// <summary>The paths of what is left out of the values, with the reasons.</summary>
        public JToken? Truncated { get; set; }
    }

    /// <summary>Writing of several properties of one object by their paths, with the values before and after.</summary>
    internal static class PropertyWrites
    {
        private const int Depth = 2;

        /// <summary>Reading finds the wrong paths, all of them at once, before anything is written.</summary>
        /// <returns>The values before the change, for <see cref="Compare"/>.</returns>
        /// <exception cref="ToolException">There is nothing to write, or a path is wrong.</exception>
        public static Dictionary<string, JObject> Read(ToolContext context, Object target, Dictionary<string, JToken?> values, string parameter)
        {
            if (values.Count == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{parameter}' is empty.", "Give at least one path with its value.");
            }

            var before = new Dictionary<string, JObject>();
            var problems = new List<ToolException>();
            foreach (var path in values.Keys)
            {
                try
                {
                    before[path] = path.Trim().Length > 0
                        ? context.Properties.Read(target, path, Depth)
                        : throw new ToolException(ToolErrorCodes.InvalidArguments, $"A path in '{parameter}' is empty.");
                }
                catch (ToolException e)
                {
                    problems.Add(e);
                }
            }

            if (problems.Count > 0)
            {
                var hint = string.Join(" ", problems.Select(p => p.Hint).Where(h => h != null).Distinct());
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    string.Join(" ", problems.Select(p => p.Message)) + " Nothing was changed.",
                    hint.Length > 0 ? hint : null);
            }

            return before;
        }

        /// <exception cref="ToolException">A value is wrong. Nothing was changed.</exception>
        public static void Write(ToolContext context, Object target, Dictionary<string, JToken?> values)
        {
            context.Properties.Write(target, "", new JObject(values.Select(p => new JProperty(p.Key, p.Value ?? JValue.CreateNull()))));
        }

        public static Dictionary<string, PropertyChange> Compare(ToolContext context, Object target, Dictionary<string, JObject> before)
        {
            return before.ToDictionary(b => b.Key, b =>
            {
                var after = context.Properties.Read(target, b.Key, Depth);
                return new PropertyChange
                {
                    Type = (string?)after["type"],
                    Before = b.Value["value"],
                    After = after["value"],
                    Truncated = after["truncated"] ?? b.Value["truncated"]
                };
            });
        }
    }
}
