#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityAiBridge.Sdk;
using UnityEditor;

namespace UnityAiBridge.Tools
{
    public enum ConsoleMessageType
    {
        /// <summary>Also exceptions, failed assertions and compile errors.</summary>
        Error,
        Warning,
        Log
    }

    internal sealed class ConsoleEntry
    {
        public ConsoleMessageType Type { get; set; }

        public string Message { get; set; } = "";

        public string StackTrace { get; set; } = "";

        public string File { get; set; } = "";

        public int Line { get; set; }

        /// <summary>Local time, to the second. Null when Unity does not tell it.</summary>
        public DateTime? Time { get; set; }
    }

    /// <summary>
    /// The entries of the Console window. Unity has no public API for them. They survive domain reloads, and unlike
    /// the log events they are there also for what happened before the bridge was loaded. Main thread only.
    /// </summary>
    internal static class ConsoleEntries
    {
        private const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        // UnityEditor.ConsoleWindow.ConsoleFlags
        private const int Collapse = 1;
        private const int ErrorPause = 4;
        private const int AllLevels = 0x80 | 0x100 | 0x200;

        // UnityEditor.ConsoleWindow.Mode: Error, Assert, Fatal, AssetImportError, ScriptingError, ScriptCompileError,
        // ScriptingException, GraphCompileError, ScriptingAssertion.
        private const int ErrorModes = 0x1 | 0x2 | 0x10 | 0x40 | 0x100 | 0x800 | 0x20000 | 0x100000 | 0x200000;

        // AssetImportWarning, ScriptingWarning, ScriptCompileWarning.
        private const int WarningModes = 0x80 | 0x200 | 0x1000;

        private static readonly Type? Entries = typeof(EditorWindow).Assembly.GetType("UnityEditor.LogEntries");
        private static readonly Type? Entry = typeof(EditorWindow).Assembly.GetType("UnityEditor.LogEntry");

        /// <summary>The switch Error Pause of the Console window: every error pauses the game. Off when Unity does not tell.</summary>
        public static bool IsErrorPauseOn => Entries?.GetProperty("consoleFlags", Any)?.GetValue(null) is int flags && (flags & ErrorPause) != 0;

        /// <summary>Calls the function for the entries from the newest to the oldest until it returns false.</summary>
        /// <exception cref="ToolException">This version of Unity does not let the console be read.</exception>
        public static void Read(DateTime now, Func<ConsoleEntry, bool> visit)
        {
            var get = Method("GetEntryInternal");
            var getTime = Entries!.GetMethod("GetEntryTimestampInternal", Any);
            var message = Field("message");
            var mode = Field("mode");
            var file = Field("file");
            var line = Field("line");
            var stackStart = Field("callstackTextStartUTF16");

            using (new Unfiltered())
            {
                var count = (int)Method("StartGettingEntries").Invoke(null, null);
                try
                {
                    var raw = Activator.CreateInstance(Entry!, true);
                    var getArguments = new[] { (object)0, raw };
                    var previous = now;
                    for (var row = count - 1; row >= 0; row--)
                    {
                        getArguments[0] = row;
                        if (!(bool)get.Invoke(null, getArguments))
                        {
                            continue;
                        }

                        var timeArguments = new object?[] { row, null };
                        var time = getTime != null && (bool)getTime.Invoke(null, timeArguments)
                            ? ParseTime((string?)timeArguments[1], previous)
                            : null;
                        previous = time ?? previous;

                        var text = (string?)message.GetValue(raw) ?? "";
                        var stack = (int)stackStart.GetValue(raw);
                        var hasStack = stack > 0 && stack <= text.Length;
                        var entry = new ConsoleEntry
                        {
                            Type = TypeOf((int)mode.GetValue(raw)),
                            Message = (hasStack ? text.Substring(0, stack) : text).TrimEnd(),
                            StackTrace = hasStack ? text.Substring(stack).Trim() : "",
                            File = (string?)file.GetValue(raw) ?? "",
                            Line = (int)line.GetValue(raw),
                            Time = time
                        };
                        if (!visit(entry))
                        {
                            return;
                        }
                    }
                }
                finally
                {
                    Method("EndGettingEntries").Invoke(null, null);
                }
            }
        }

        /// <exception cref="ToolException">This version of Unity does not let the console be cleared.</exception>
        public static void Clear()
        {
            Method("Clear").Invoke(null, null);
        }

        internal static ConsoleMessageType TypeOf(int mode)
        {
            return (mode & ErrorModes) != 0 ? ConsoleMessageType.Error
                : (mode & WarningModes) != 0 ? ConsoleMessageType.Warning
                : ConsoleMessageType.Log;
        }

        /// <summary>The console knows only the time of the day. An entry is not newer than the one after it.</summary>
        /// <param name="text">The text of the entry after its time, such as <c>[12:34:56] Message</c>.</param>
        /// <param name="notAfter">The time of the entry after this one.</param>
        internal static DateTime? ParseTime(string? text, DateTime notAfter)
        {
            // Unity gives the whole text with the time before it.
            if (text == null || text.Length < 10 || text[0] != '['
                || !TimeSpan.TryParseExact(text.Substring(1, 8), "hh\\:mm\\:ss", CultureInfo.InvariantCulture, out var timeOfDay))
            {
                return null;
            }

            var time = notAfter.Date + timeOfDay;
            // Entries of other threads may be a little out of order.
            return time > notAfter.AddMinutes(1) ? time.AddDays(-1) : time;
        }

        private static MethodInfo Method(string name)
        {
            return Entries?.GetMethod(name, Any) ?? throw NotSupported("LogEntries." + name);
        }

        private static FieldInfo Field(string name)
        {
            return Entry?.GetField(name, Any) ?? throw NotSupported("LogEntry." + name);
        }

        private static ToolException NotSupported(string member)
        {
            return new ToolException(
                ToolErrorCodes.ToolFailed,
                $"The console of Unity {UnityEngine.Application.unityVersion} cannot be used: it has no {member}.",
                "Compile errors are still available from get_compilation_status.");
        }

        /// <summary>
        /// The filters of the Console window also apply to the code that reads it. Turns them off and back on.
        /// </summary>
        private sealed class Unfiltered : IDisposable
        {
            private readonly PropertyInfo _flags;
            private readonly int _oldFlags;
            private readonly string _oldText;

            public Unfiltered()
            {
                _flags = Entries?.GetProperty("consoleFlags", Any) ?? throw NotSupported("LogEntries.consoleFlags");
                _oldFlags = (int)_flags.GetValue(null);
                _oldText = (string?)Method("GetFilteringText").Invoke(null, null) ?? "";
                var flags = (_oldFlags | AllLevels) & ~Collapse;
                if (flags != _oldFlags)
                {
                    _flags.SetValue(null, flags);
                }

                SetText("");
            }

            public void Dispose()
            {
                if ((int)_flags.GetValue(null) != _oldFlags)
                {
                    _flags.SetValue(null, _oldFlags);
                }

                SetText(_oldText);
            }

            private void SetText(string text)
            {
                if (_oldText.Length > 0)
                {
                    Method("SetFilteringText").Invoke(null, new object[] { text });
                }
            }
        }
    }
}
