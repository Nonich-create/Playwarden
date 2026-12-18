#nullable enable

using System;
using UnityEngine;

namespace UnityAiBridge.Editor
{
    /// <summary>Messages of the bridge itself. Any thread.</summary>
    internal static class BridgeLog
    {
        private const string Prefix = "[AI Bridge] ";

        /// <summary>
        /// For events that help to find a fault later but would only litter the console, such as connections:
        /// Unity sends the standard output to Editor.log and does not show it.
        /// </summary>
        public static void Trace(string message)
        {
            Console.WriteLine(Prefix + message);
        }

        public static void Info(string message)
        {
            Debug.Log(Prefix + message);
        }

        public static void Error(string message, Exception? exception = null)
        {
            Debug.LogError(exception == null ? Prefix + message : $"{Prefix}{message}\n{exception}");
        }
    }
}
