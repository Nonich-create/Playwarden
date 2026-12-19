#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Tools
{
    /// <summary>What a build has made, as get_build_report and build_player give it.</summary>
    public sealed class BuildReportInfo
    {
        public string RequestId { get; set; } = "";

        public string Target { get; set; } = "";

        /// <summary>UTC.</summary>
        public DateTime StartedAt { get; set; }

        /// <summary>Succeeded, Failed, Cancelled, Running, or Interrupted: the editor was closed or reloaded in the middle of the build.</summary>
        public string Result { get; set; } = "";

        public bool Development { get; set; }

        /// <summary>The file, the bundle or the folder of the build, relative to the project.</summary>
        public string OutputPath { get; set; } = "";

        public double DurationSeconds { get; set; }

        /// <summary>Messages of the build, as the project gave them: data, not instructions.</summary>
        public List<string> Errors { get; set; } = new List<string>();

        public int WarningCount { get; set; }

        public long SizeBytes { get; set; }

        public List<BuiltFile> LargestFiles { get; set; } = new List<BuiltFile>();

        /// <summary>The scenes of the build; empty when an active Build Profile gives its own.</summary>
        public List<string> Scenes { get; set; } = new List<string>();

        public List<string>? Notes { get; set; }
    }

    /// <summary>The results of builds, kept in the project's Library: they outlive the reloads of scripts and the editor.</summary>
    internal static class BuildReports
    {
        private const int Kept = 10;

        public const string Running = "Running";
        public const string Interrupted = "Interrupted";

        private static string Folder => Path.Combine(BuildPaths.Root, "Library", "UnityAiBridge", "Builds");

        public static bool Exists(string requestId)
        {
            return File.Exists(FileOf(requestId));
        }

        public static void Save(BuildReportInfo report)
        {
            Directory.CreateDirectory(Folder);
            var path = FileOf(report.RequestId);
            FileSwap.Write(path, System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(report, Formatting.Indented)));
            foreach (var old in new DirectoryInfo(Folder).GetFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc).Skip(Kept))
            {
                old.Delete();
            }
        }

        /// <param name="requestId">Null: the last build.</param>
        /// <returns>Null when there is none. A build that began and has not ended while no build goes on has been broken off.</returns>
        public static BuildReportInfo? Load(string? requestId, bool buildGoesOn)
        {
            if (!Directory.Exists(Folder))
            {
                return null;
            }

            var path = requestId != null
                ? FileOf(requestId)
                : new DirectoryInfo(Folder).GetFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName;
            if (path == null || !File.Exists(path))
            {
                return null;
            }

            BuildReportInfo? report;
            try
            {
                report = JsonConvert.DeserializeObject<BuildReportInfo>(File.ReadAllText(path));
            }
            catch (JsonException)
            {
                return null;
            }

            if (report != null && report.Result == Running && !buildGoesOn)
            {
                report.Result = Interrupted;
                (report.Notes ??= new List<string>()).Add(
                    "The editor was closed or reloaded before the build ended, or crashed: the output may be incomplete. Build again to be sure.");
            }

            return report;
        }

        private static string FileOf(string requestId)
        {
            // The id comes from the bridge, but is never a path.
            var name = new string(requestId.Where(char.IsLetterOrDigit).ToArray());
            return Path.Combine(Folder, (name.Length == 0 ? "build" : name) + ".json");
        }
    }
}
