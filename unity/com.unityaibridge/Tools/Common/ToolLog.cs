#nullable enable

using System;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// Events of tools that help to find a fault later but would only litter the console: Unity sends the standard
    /// output to Editor.log and does not show it. Same form as the log of the bridge itself. Any thread.
    /// </summary>
    internal static class ToolLog
    {
        private const string Prefix = "[AI Bridge] ";

        public static void Trace(string message)
        {
            Console.WriteLine(Prefix + message);
        }

        /// <summary>A value for a line of the log: one line, not longer than 100 characters.</summary>
        public static string Short(object? value)
        {
            var text = (value?.ToString() ?? "null").Replace('\n', ' ').Replace('\r', ' ');
            return text.Length > 100 ? text.Substring(0, 100) + "..." : text;
        }
    }
}
