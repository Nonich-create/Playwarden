#nullable enable

using System;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// The change of the whole project that is under way: of its packages or of its platform. It outlives a reload of the scripts, and ends with the
    /// editor. Nothing that closes the editor, builds, tests or changes packages may come between. Main thread only.
    /// </summary>
    internal static class ProjectChange
    {
        private const string Key = "UnityAiBridge.ProjectChange";

        // A command that the bridge has lost must not lock the project for the rest of the day.
        private static readonly TimeSpan Slack = TimeSpan.FromMinutes(5);

        [InitializeOnLoadMethod]
        private static void Register()
        {
            ProjectActivity.Register(Describe);
        }

        /// <param name="what">A part of a sentence, such as "the packages are being changed".</param>
        /// <param name="timeout">The time after which the command ends in any case.</param>
        public static void Begin(string requestId, string what, TimeSpan timeout)
        {
            SessionState.SetString(Key, new JObject
            {
                ["id"] = requestId, ["what"] = what, ["until"] = (DateTime.UtcNow + timeout + Slack).Ticks
            }.ToString(Newtonsoft.Json.Formatting.None));
        }

        public static void End(string requestId)
        {
            if (RequestId == requestId)
            {
                Clear();
            }
        }

        /// <summary>The command that makes the change; null when there is none.</summary>
        public static string? RequestId => (string?)Read()?["id"];

        public static string? Describe()
        {
            return Read() is { } change ? $"{(string?)change["what"]}, request {(string?)change["id"]}" : null;
        }

        internal static void Clear()
        {
            SessionState.EraseString(Key);
        }

        private static JObject? Read()
        {
            var text = SessionState.GetString(Key, "");
            if (text.Length == 0)
            {
                return null;
            }

            var change = JObject.Parse(text);
            return DateTime.UtcNow.Ticks < (long)change["until"]! ? change : null;
        }
    }
}
