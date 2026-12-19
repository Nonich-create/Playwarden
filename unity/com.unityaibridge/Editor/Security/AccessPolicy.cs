#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityEditor;

namespace UnityAiBridge.Editor.Security
{
    /// <summary>
    /// What the user allows agents to do in this project. Stored in EditorPrefs, out of reach of file edits.
    /// Reading is safe on any thread, creating and changing only on the main one.
    /// </summary>
    internal sealed class AccessPolicy
    {
        private static readonly AccessLevel[] DefaultLevels =
        {
            AccessLevel.ReadOnly, AccessLevel.SceneWrite, AccessLevel.AssetWrite, AccessLevel.ScriptWrite
        };

        private static AccessPolicy? _current;

        private readonly string _prefsKey;

        // Never changed in place, only replaced.
        private volatile Rules _rules;

        public AccessPolicy(string prefsKey)
        {
            _prefsKey = prefsKey;
            _rules = Load(prefsKey);
        }

        /// <summary>The policy of the open project. The first read must be on the main thread.</summary>
        public static AccessPolicy Current =>
            _current ??= new AccessPolicy($"UnityAiBridge.{ProjectIdentity.InstanceId}.access");

        public bool IsLevelEnabled(AccessLevel level) => _rules.Levels.Contains(level);

        public bool IsCategoryEnabled(string category) => !_rules.DisabledCategories.Contains(category);

        public bool IsToolEnabled(string toolName) => !_rules.DisabledTools.Contains(toolName);

        /// <exception cref="ToolException">The tool is turned off; the message names the switch.</exception>
        public void Demand(ToolDefinition tool)
        {
            var rules = _rules;
            var (what, name) =
                !rules.Levels.Contains(tool.Access) ? ("access level", tool.Access.ToString())
                : rules.DisabledCategories.Contains(tool.Category) ? ("category", tool.Category)
                : rules.DisabledTools.Contains(tool.Name) ? ("tool", tool.Name)
                : default;
            if (what != null)
            {
                throw Denied($"Tool '{tool.Name}' is not allowed: the {what} '{name}' is turned off.", name);
            }
        }

        /// <summary>For a level above that of the tool, which the call turned out to need.</summary>
        /// <exception cref="ToolException">The level is turned off; the message names the switch.</exception>
        public void Demand(string toolName, AccessLevel level)
        {
            if (!IsLevelEnabled(level))
            {
                throw Denied($"This call of '{toolName}' is not allowed: it needs the access level '{level}', which is turned off.", level.ToString());
            }
        }

        public void SetLevel(AccessLevel level, bool enabled)
        {
            Change(rules => Toggle(rules.Levels, level, enabled), $"access level '{level}'", enabled);
        }

        public void SetCategory(string category, bool enabled)
        {
            Change(rules => Toggle(rules.DisabledCategories, category, !enabled), $"category '{category}'", enabled);
        }

        public void SetTool(string toolName, bool enabled)
        {
            Change(rules => Toggle(rules.DisabledTools, toolName, !enabled), $"tool '{toolName}'", enabled);
        }

        private static ToolException Denied(string message, string name)
        {
            return new ToolException(
                ToolErrorCodes.AccessDenied, message, $"Only the user can turn it on: Unity Preferences > AI Bridge > {name}.");
        }

        private static bool Toggle<T>(HashSet<T> set, T item, bool include)
        {
            return include ? set.Add(item) : set.Remove(item);
        }

        private void Change(Func<Rules, bool> change, string what, bool enabled)
        {
            var rules = new Rules(_rules.Levels, _rules.DisabledCategories, _rules.DisabledTools);
            if (!change(rules))
            {
                return;
            }

            EditorPrefs.SetString(_prefsKey, rules.ToJson());
            _rules = rules;
            BridgeLog.Info($"The user turned {(enabled ? "on" : "off")} {what}.");
        }

        private static Rules Load(string prefsKey)
        {
            var json = EditorPrefs.GetString(prefsKey, "");
            if (json.Length == 0)
            {
                return new Rules(DefaultLevels, Array.Empty<string>(), Array.Empty<string>());
            }

            try
            {
                return Rules.FromJson(json);
            }
            catch (Exception e) when (e is JsonException || e is ArgumentException || e is InvalidCastException)
            {
                // Defaults could allow more than the user did.
                BridgeLog.Error($"Access settings '{prefsKey}' cannot be read, all tools are turned off. "
                                + "Turn on the levels you need in Preferences > AI Bridge.", e);
                return new Rules(Array.Empty<AccessLevel>(), Array.Empty<string>(), Array.Empty<string>());
            }
        }

        private sealed class Rules
        {
            public Rules(IEnumerable<AccessLevel> levels, IEnumerable<string> disabledCategories, IEnumerable<string> disabledTools)
            {
                Levels = new HashSet<AccessLevel>(levels);
                DisabledCategories = new HashSet<string>(disabledCategories, StringComparer.OrdinalIgnoreCase);
                DisabledTools = new HashSet<string>(disabledTools, StringComparer.Ordinal);
            }

            public HashSet<AccessLevel> Levels { get; }

            public HashSet<string> DisabledCategories { get; }

            public HashSet<string> DisabledTools { get; }

            public static Rules FromJson(string json)
            {
                var body = JObject.Parse(json);
                return new Rules(
                    Strings(body, "levels").Select(n => (AccessLevel)Enum.Parse(typeof(AccessLevel), n)),
                    Strings(body, "disabledCategories"),
                    Strings(body, "disabledTools"));
            }

            public string ToJson()
            {
                return new JObject
                {
                    ["levels"] = new JArray(Levels.Select(l => l.ToString())),
                    ["disabledCategories"] = new JArray(DisabledCategories),
                    ["disabledTools"] = new JArray(DisabledTools)
                }.ToString(Formatting.None);
            }

            private static IEnumerable<string> Strings(JObject body, string name)
            {
                return body[name] is JArray array
                    ? array.Select(t => (string?)t ?? "")
                    : throw new JsonSerializationException($"'{name}' is missing.");
            }
        }
    }
}
