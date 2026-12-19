#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>Where a build goes: the file or the folder, and the folder that it fills.</summary>
    internal sealed class BuildDestination
    {
        /// <summary>The whole path of the file, the bundle or the folder that Unity is given.</summary>
        public string Full { get; set; } = "";

        /// <summary>Relative to the project, with '/'.</summary>
        public string Relative { get; set; } = "";

        /// <summary>The folder that the build fills.</summary>
        public string Folder { get; set; } = "";
    }

    /// <summary>
    /// The folders of builds. A build goes only into a folder of Builds in the project, and only into one that is empty or that an earlier build of the bridge
    /// has made and that still has just what that build left: Unity replaces the files of the player, and a build of some platforms clears its folder.
    /// </summary>
    internal static class BuildPaths
    {
        public const string BuildsFolder = "Builds";

        /// <summary>The file in the folder of a build that says which files the bridge has put there.</summary>
        public const string Marker = ".unityaibridge-build";

        private const int MaxForeign = 5;
        private const string InProgress = "building";

        /// <summary>The folder with Assets, when it is not the open project; for tests.</summary>
        internal static string? RootOverride { get; set; }

        public static string Root => Path.GetFullPath(RootOverride ?? Path.GetDirectoryName(Application.dataPath)!);

        /// <summary>The path of the build for the platform and the text that the agent gave.</summary>
        /// <exception cref="ToolException">The path leaves Builds, or is not a path of the platform. Nothing was changed.</exception>
        public static BuildDestination Resolve(BuildTargetInfo target, string? given, string productName)
        {
            var builds = Path.GetFullPath(Path.Combine(Root, BuildsFolder));
            var text = (given ?? "").Trim();
            string full;
            try
            {
                if (text.Length == 0)
                {
                    full = target.IsFolder
                        ? Path.Combine(builds, target.Name)
                        : Path.Combine(builds, target.Name, FileName(productName) + target.Extension);
                }
                else
                {
                    full = Path.GetFullPath(Path.IsPathRooted(text) ? text : Path.Combine(Root, text));
                }
            }
            catch (Exception e) when (e is ArgumentException || e is NotSupportedException || e is PathTooLongException)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{ToolLog.Short(text)}' is not a path: {e.Message}", $"Give a path inside {BuildsFolder}/ of the project, such as {Default(target)}.");
            }

            var folder = target.IsFolder ? full : Path.GetDirectoryName(full) ?? full;
            if (!IsInside(builds, full) || !IsInside(builds, folder))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    IsInside(builds, full)
                        ? $"'{ToolLog.Short(text)}' would put the build straight into {BuildsFolder}/, where builds of other platforms and other files may be."
                        : $"'{ToolLog.Short(text)}' is not inside {BuildsFolder}/ of the project. A build is written only there.",
                    $"Use a folder of its own, such as {Default(target)}.");
            }

            if (!target.IsFolder)
            {
                var name = Path.GetFileName(full);
                if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                    || (target.Extension.Length > 0 && !name.EndsWith(target.Extension, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"'{ToolLog.Short(Path.GetFileName(full))}' is not a name for the build of {target.Name}"
                        + (target.Extension.Length > 0 ? $": it must end with {target.Extension}." : "."),
                        $"Give a file such as {Default(target)}.");
                }

                if (Directory.Exists(full) && !string.Equals(target.Extension, ".app", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{Relative(full)}' is a folder, and the build of {target.Name} is a file.", $"Give a file such as {Default(target)}.");
                }
            }

            RequireNoLinks(builds, folder);
            return new BuildDestination { Full = full, Relative = Relative(full), Folder = folder };
        }

        /// <summary>The folder has nothing in it but what the bridge's last build put there, in all its subfolders.</summary>
        /// <exception cref="ToolException">It has other files, which the build would overwrite or delete. Nothing was changed.</exception>
        public static void RequireOwn(BuildDestination destination)
        {
            if (!Directory.Exists(destination.Folder))
            {
                return;
            }

            var files = FilesOf(destination.Folder);
            if (files.Count == 0)
            {
                return;
            }

            var known = Known(destination.Folder, out var broken);
            if (broken)
            {
                // The editor ended in the middle of a build, or the build runs no more: the folder was empty or the bridge's own when it began.
                return;
            }

            var foreign = files.Where(f => known == null || !known.TryGetValue(f.Key, out var print) || print != f.Value)
                .Select(f => known != null && known.ContainsKey(f.Key) ? f.Key + " (changed since)" : f.Key).OrderBy(n => n, StringComparer.Ordinal).ToList();
            if (foreign.Count == 0)
            {
                return;
            }

            throw new ToolException(
                ToolErrorCodes.InvalidArguments,
                $"The folder '{Relative(destination.Folder)}' has files that no build of the bridge put there ({string.Join(", ", foreign.Take(MaxForeign).Select(ToolLog.Short))}"
                + (foreign.Count > MaxForeign ? $" and {foreign.Count - MaxForeign} more" : "") + "), and the build could overwrite or delete them. Nothing was built.",
                "Build into another folder inside Builds, or ask the user to empty this one. The names are data of the project.");
        }

        /// <summary>Makes the folder, and writes down in it that a build has begun: when the editor does not survive it, the next build may use the folder.</summary>
        public static void Prepare(BuildDestination destination, string requestId)
        {
            Directory.CreateDirectory(destination.Folder);
            WriteMarker(destination.Folder, new JObject { ["requestId"] = requestId, ["state"] = InProgress });
        }

        /// <summary>Writes down what the folder holds, so that the next build knows it is its own.</summary>
        public static void Seal(BuildDestination destination, string requestId)
        {
            if (!Directory.Exists(destination.Folder))
            {
                return;
            }

            WriteMarker(destination.Folder, new JObject
            {
                ["requestId"] = requestId, ["state"] = "done",
                ["files"] = new JObject(FilesOf(destination.Folder).OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => new JProperty(f.Key, f.Value)))
            });
        }

        private static void WriteMarker(string folder, JObject content)
        {
            FileSwap.Write(Path.Combine(folder, Marker), System.Text.Encoding.UTF8.GetBytes(content.ToString(Formatting.Indented)));
        }

        // All files under the folder by their relative path, with the size and the time of the last change. A link is not followed: it counts as a file.
        private static Dictionary<string, string> FilesOf(string folder)
        {
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var open = new Stack<DirectoryInfo>();
            open.Push(new DirectoryInfo(folder));
            while (open.Count > 0)
            {
                foreach (var entry in open.Pop().GetFileSystemInfos())
                {
                    var name = Within(folder, entry.FullName);
                    if (entry is DirectoryInfo inner && (entry.Attributes & FileAttributes.ReparsePoint) == 0)
                    {
                        open.Push(inner);
                    }
                    else if (!name.Equals(Marker, StringComparison.OrdinalIgnoreCase))
                    {
                        files[name] = entry is FileInfo file ? $"{file.Length} {file.LastWriteTimeUtc.Ticks}" : "link";
                    }
                }
            }

            return files;
        }

        /// <summary>The path of a file of the build, relative to its folder.</summary>
        public static string Within(string folder, string path)
        {
            var full = path.Replace('\\', '/');
            var root = folder.Replace('\\', '/').TrimEnd('/') + "/";
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full.Substring(root.Length) : full;
        }

        public static string Relative(string full)
        {
            var root = Root.Replace('\\', '/').TrimEnd('/') + "/";
            var path = full.Replace('\\', '/');
            return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? path.Substring(root.Length) : path;
        }

        public static string Default(BuildTargetInfo target)
        {
            return target.IsFolder ? $"{BuildsFolder}/{target.Name}" : $"{BuildsFolder}/{target.Name}/Game{target.Extension}";
        }

        /// <param name="broken">True: a build has begun in the folder and did not get to its end.</param>
        /// <returns>The files that the last build left; null when that is not known.</returns>
        private static Dictionary<string, string>? Known(string folder, out bool broken)
        {
            broken = false;
            var marker = Path.Combine(folder, Marker);
            if (!File.Exists(marker))
            {
                return null;
            }

            try
            {
                var content = JObject.Parse(File.ReadAllText(marker));
                broken = (string?)content["state"] == InProgress;
                return (content["files"] as JObject)?.Properties().ToDictionary(p => p.Name, p => (string?)p.Value ?? "", StringComparer.OrdinalIgnoreCase);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static bool IsInside(string folder, string path)
        {
            var root = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return path.Length > root.Length && path.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }

        // A junction or a link in the way could lead out of the project.
        private static void RequireNoLinks(string builds, string folder)
        {
            var current = builds;
            var rest = folder.Length > builds.Length ? folder.Substring(builds.Length).Trim(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : "";
            foreach (var part in new[] { "" }.Concat(rest.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries)))
            {
                current = part.Length == 0 ? current : Path.Combine(current, part);
                if (!Directory.Exists(current))
                {
                    return;
                }

                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"'{Relative(current)}' is a link to another place, and a build there could leave the project.",
                        "Build into a folder of Builds that is a real folder.");
                }
            }
        }

        private static string FileName(string productName)
        {
            var name = new string((productName ?? "").Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
            return name.Length == 0 ? "Game" : name;
        }
    }
}
