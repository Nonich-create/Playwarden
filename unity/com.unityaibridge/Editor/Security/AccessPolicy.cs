#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityEditor;

namespace UnityAiBridge.Editor.Security
{
    /// <summary>
    /// What the user allows agents to do in this project. Stored in EditorPrefs, so no change of a file of the project turns a switch. It is no
    /// wall against code: a script of the project and the code of execute_csharp run with all rights of the editor and can do what any switch
    /// forbids, turn the switches and lift the stop too. Whoever allows ScriptWrite or CodeExecution allows everything.
    /// Reading is safe on any thread, creating and changing only on the main one.
    /// </summary>
    internal sealed class AccessPolicy
    {
        private static readonly AccessLevel[] DefaultLevels =
        {
            AccessLevel.ReadOnly, AccessLevel.SceneWrite, AccessLevel.AssetWrite, AccessLevel.ScriptWrite
        };

        private const string StopSuffix = ".stopped";

        private static AccessPolicy? _current;

        private readonly string _prefsKey;

        // Never changed in place, only replaced.
        private volatile Rules _rules;

        // Null while the agents may work. Never changed in place, only replaced.
        private volatile StopRecord? _stop;

        private int _refusedWhileStopped;

        public AccessPolicy(string prefsKey)
        {
            _prefsKey = prefsKey;
            _rules = Load(prefsKey);
            _stop = LoadStop(prefsKey + StopSuffix);
        }

        /// <summary>Raised on the main thread after every change of a switch or of the stop.</summary>
        public event Action? Changed;

        /// <summary>
        /// The user has stopped the agents, and they stay stopped until the user takes it back: also after a script reload and
        /// after the editor is restarted. Any thread.
        /// </summary>
        public bool IsStopped => _stop != null;

        /// <summary>How many calls were refused because of the stop, since the domain was loaded.</summary>
        public int RefusedWhileStopped => Volatile.Read(ref _refusedWhileStopped);

        /// <summary>When the agents were stopped, UTC; null while they are not.</summary>
        public DateTime? StoppedAt => _stop?.At;

        /// <summary>Why the agents were stopped, as the user did it; null while they are not.</summary>
        public string? StopReason => _stop?.Reason;

        /// <summary>The policy of the open project. The first read must be on the main thread.</summary>
        public static AccessPolicy Current =>
            _current ??= new AccessPolicy($"UnityAiBridge.{ProjectIdentity.InstanceId}.access");

        public bool IsLevelEnabled(AccessLevel level) => _rules.Levels.Contains(level);

        public bool IsCategoryEnabled(string category) => !_rules.DisabledCategories.Contains(category);

        public bool IsToolEnabled(string toolName) => !_rules.DisabledTools.Contains(toolName);

        /// <exception cref="ToolException">The agents are stopped, or the tool is turned off; the message names the switch.</exception>
        public void Demand(ToolDefinition tool)
        {
            CheckNotStopped();
            var rules = _rules;
            var (what, name) =
                !rules.Levels.Contains(tool.Needs) ? ("access level", tool.Needs.ToString())
                : rules.DisabledCategories.Contains(tool.Category) ? ("category", tool.Category)
                : rules.DisabledTools.Contains(tool.PublicName) ? ("tool", tool.PublicName)
                : default;
            if (what != null)
            {
                throw Denied($"Tool '{tool.PublicName}' is not allowed: the {what} '{name}' is turned off.", name);
            }
        }

        /// <summary>For a level above that of the tool, which the call turned out to need.</summary>
        /// <exception cref="ToolException">The agents are stopped, or the level is turned off; the message names the switch.</exception>
        public void Demand(string toolName, AccessLevel level)
        {
            CheckNotStopped();
            if (!IsLevelEnabled(level))
            {
                throw Denied($"This call of '{toolName}' is not allowed: it needs the access level '{level}', which is turned off.", level.ToString());
            }
        }

        /// <summary>For every call, before anything else: a stopped agent gets nothing done. Any thread.</summary>
        /// <exception cref="ToolException">The user has stopped the agents.</exception>
        public void CheckNotStopped()
        {
            var stop = _stop;
            if (stop != null)
            {
                Interlocked.Increment(ref _refusedWhileStopped);
                BridgeActivity.Touch();
                throw new ToolException(
                    ToolErrorCodes.AgentStopped,
                    "The user has stopped all agents with Emergency Stop in the Unity AI Bridge window, so no command is run. Nothing was changed.",
                    "Tell the user and wait: only the user can lift it, with Start in Window > Unity AI Bridge. Repeating the command does not help.");
            }
        }

        /// <summary>
        /// Stops the agents until <see cref="Resume"/>. Only the window of the user calls it. Main thread.
        /// </summary>
        /// <param name="reason">How the user did it, for the log and the window.</param>
        public void Stop(string reason)
        {
            if (_stop != null)
            {
                return;
            }

            Volatile.Write(ref _refusedWhileStopped, 0);
            var record = new StopRecord(DateTime.UtcNow, reason);
            EditorPrefs.SetString(_prefsKey + StopSuffix, record.ToJson());
            _stop = record;
            BridgeLog.Info($"The user stopped all agents: {reason}.");
            Raise();
        }

        /// <summary>Lets the agents work again. Only the user's Start button calls it: no tool and no batch has a way to. Main thread.</summary>
        public void Resume()
        {
            if (_stop == null)
            {
                return;
            }

            EditorPrefs.DeleteKey(_prefsKey + StopSuffix);
            _stop = null;
            BridgeLog.Info("The user let the agents work again.");
            Raise();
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
            Raise();
        }

        private void Raise()
        {
            BridgeActivity.Touch();
            Changed?.Invoke();
        }

        // A stop that cannot be read stays a stop: the user has to press Start to be sure.
        private static StopRecord? LoadStop(string key)
        {
            if (!EditorPrefs.HasKey(key))
            {
                return null;
            }

            try
            {
                var body = JObject.Parse(EditorPrefs.GetString(key, ""));
                return new StopRecord((DateTime)body["at"]!, (string?)body["reason"] ?? "");
            }
            catch (Exception e) when (e is JsonException || e is ArgumentException || e is InvalidCastException || e is FormatException || e is NullReferenceException)
            {
                BridgeLog.Error($"The stop of the agents '{key}' cannot be read, so they stay stopped. Press Start in Window > Unity AI Bridge to let them work.", e);
                return new StopRecord(DateTime.UtcNow, "unknown");
            }
        }

        private sealed class StopRecord
        {
            public StopRecord(DateTime at, string reason)
            {
                At = at.ToUniversalTime();
                Reason = reason;
            }

            public DateTime At { get; }

            public string Reason { get; }

            public string ToJson()
            {
                return new JObject { ["at"] = At, ["reason"] = Reason }.ToString(Formatting.None);
            }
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
