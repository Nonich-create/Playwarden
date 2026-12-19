#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Compilation;

namespace UnityAiBridge.Tools
{
    public sealed class CompilerIssue
    {
        /// <summary>True for an error, false for a warning.</summary>
        public bool IsError { get; set; }

        /// <summary>Null when the compiler names no file.</summary>
        public string? File { get; set; }

        public int? Line { get; set; }

        public int? Column { get; set; }

        public string Message { get; set; } = "";

        public string Assembly { get; set; } = "";
    }

    /// <summary>What a finished compilation has reported.</summary>
    internal sealed class CompilationRecord
    {
        /// <summary>Grows with every compilation since the editor was started.</summary>
        public int Number { get; set; }

        /// <summary>UTC. A file that has changed later may not be in it. The earliest time when it is not known.</summary>
        public DateTime Started { get; set; }

        /// <summary>UTC.</summary>
        public DateTime Finished { get; set; }

        public int ErrorCount { get; set; }

        public int WarningCount { get; set; }

        /// <summary>The errors, then the warnings. When there are too many, the last ones are left out.</summary>
        public List<CompilerIssue> Issues { get; set; } = new List<CompilerIssue>();
    }

    /// <summary>
    /// Remembers the messages of the last compilation in SessionState: a successful one ends with a domain reload,
    /// and the Unity API reports messages only while it compiles. Main thread only.
    /// </summary>
    internal static class CompilationLog
    {
        internal const string Key = "UnityAiBridge.compilation";
        private const int MaxIssues = 1000;

        private static readonly Regex Position = new Regex(@"^.*?\(\d+,\d+\):\s*(error|warning)\s+", RegexOptions.Singleline);

        private static readonly List<CompilerIssue> Reported = new List<CompilerIssue>();
        private static DateTime _started;

        /// <summary>Another one after every domain reload. Set only by tests, which play a reload.</summary>
        public static string DomainId { get; internal set; } = Guid.NewGuid().ToString("N");

        /// <summary>Null when nothing was compiled since the editor was started.</summary>
        public static CompilationRecord? Last
        {
            get
            {
                var text = SessionState.GetString(Key, "");
                try
                {
                    return text.Length == 0 ? null : JObject.Parse(text).ToObject<CompilationRecord>(Serializer());
                }
                catch (JsonException)
                {
                    // Written by another version of the package.
                    return null;
                }
            }
        }

        internal static CompilerIssue Describe(CompilerMessage message, string assemblyPath)
        {
            var file = (message.file ?? "").Replace('\\', '/');
            return new CompilerIssue
            {
                IsError = message.type == CompilerMessageType.Error,
                File = file.Length > 0 ? file : null,
                Line = file.Length > 0 ? message.line : (int?)null,
                Column = file.Length > 0 ? message.column : (int?)null,
                // The position is in the other members.
                Message = Position.Replace(message.message ?? "", "", 1),
                Assembly = Path.GetFileNameWithoutExtension(assemblyPath)
            };
        }

        internal static CompilationRecord Summarize(IReadOnlyList<CompilerIssue> issues, int number, DateTime finished, DateTime started = default)
        {
            return new CompilationRecord
            {
                Number = number,
                Started = started,
                Finished = finished,
                ErrorCount = issues.Count(i => i.IsError),
                WarningCount = issues.Count(i => !i.IsError),
                Issues = issues.OrderBy(i => i.IsError ? 0 : 1).Take(MaxIssues).ToList()
            };
        }

        [InitializeOnLoadMethod]
        private static void Subscribe()
        {
            CompilationPipeline.compilationStarted += _ =>
            {
                Reported.Clear();
                _started = DateTime.UtcNow;
            };
            CompilationPipeline.assemblyCompilationFinished += (path, messages) =>
                Reported.AddRange(messages
                    .Where(m => m.type == CompilerMessageType.Error || m.type == CompilerMessageType.Warning)
                    .Select(m => Describe(m, path)));
            CompilationPipeline.compilationFinished += _ => Save();
        }

        private static void Save()
        {
            var record = Summarize(Reported, (Last?.Number ?? 0) + 1, DateTime.UtcNow, _started);
            SessionState.SetString(Key, JObject.FromObject(record, Serializer()).ToString(Formatting.None));
        }

        // Not the default one: a project may change JsonConvert.DefaultSettings.
        private static JsonSerializer Serializer()
        {
            return JsonSerializer.Create(new JsonSerializerSettings { DateTimeZoneHandling = DateTimeZoneHandling.Utc });
        }
    }
}
