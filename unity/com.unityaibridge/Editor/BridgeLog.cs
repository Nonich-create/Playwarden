#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;

namespace UnityAiBridge.Editor
{
    /// <summary>How serious a line of the log of the bridge is.</summary>
    internal enum BridgeLogLevel
    {
        Info,
        Notice,
        Error
    }

    /// <summary>One line that the window of the bridge shows.</summary>
    internal sealed class BridgeLogLine
    {
        public BridgeLogLine(DateTime time, BridgeLogLevel level, string text)
        {
            Time = time;
            Level = level;
            Text = text;
        }

        /// <summary>UTC.</summary>
        public DateTime Time { get; }

        public BridgeLogLevel Level { get; }

        public string Text { get; }
    }

    /// <summary>Messages of the bridge itself. Any thread.</summary>
    internal static class BridgeLog
    {
        private const string Prefix = "[AI Bridge] ";
        private const int KeptLines = 200;
        private const int MaxLineLength = 600;

        private static readonly object Gate = new object();
        private static readonly Queue<BridgeLogLine> Recent = new Queue<BridgeLogLine>();

        /// <summary>
        /// For events that help to find a fault later but would only litter the console, such as connections:
        /// Unity sends the standard output to Editor.log and does not show it.
        /// </summary>
        public static void Trace(string message)
        {
            Console.WriteLine(Prefix + message);
        }

        /// <summary>
        /// For what the user should see in the window of the bridge and not in the console: a call that was refused.
        /// It goes to Editor.log too.
        /// </summary>
        public static void Notice(string message)
        {
            Trace(message);
            Remember(BridgeLogLevel.Notice, message);
        }

        public static void Info(string message)
        {
            Debug.Log(Prefix + message);
            Remember(BridgeLogLevel.Info, message);
        }

        public static void Error(string message, Exception? exception = null)
        {
            Debug.LogError(exception == null ? Prefix + message : $"{Prefix}{message}\n{exception}");
            Remember(BridgeLogLevel.Error, exception == null ? message : $"{message} {exception.GetType().Name}: {exception.Message}");
        }

        /// <summary>The last lines of this domain, the oldest first.</summary>
        public static IReadOnlyList<BridgeLogLine> Lines()
        {
            lock (Gate)
            {
                return new List<BridgeLogLine>(Recent);
            }
        }

        /// <summary>Forgets the lines that the window shows. The console and Editor.log keep theirs.</summary>
        public static void Clear()
        {
            lock (Gate)
            {
                Recent.Clear();
            }

            BridgeActivity.Touch();
        }

        private static void Remember(BridgeLogLevel level, string text)
        {
            lock (Gate)
            {
                // A message may carry what an agent or a project has written.
                Recent.Enqueue(new BridgeLogLine(DateTime.UtcNow, level, text.Length > MaxLineLength ? text.Substring(0, MaxLineLength) + "..." : text));
                while (Recent.Count > KeptLines)
                {
                    Recent.Dequeue();
                }
            }

            BridgeActivity.Touch();
        }
    }
}
