#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.PackageManager;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// Which assets the tools may change and where new ones may go. Everything here only checks, so that a refused call
    /// has changed nothing.
    /// </summary>
    internal static class AssetPaths
    {
        private const string AssetsPrefix = "Assets/";
        private const string PackagesPrefix = "Packages/";
        private const string MetaExtension = ".meta";

        // Unity takes these in names on no system that it runs on, or not on Windows.
        private static readonly char[] Forbidden = { '<', '>', ':', '"', '|', '?', '*', '\\' };

        /// <summary>Where the file is on the disk. Most packages are outside of the project.</summary>
        public static string FullPath(string path)
        {
            return PackageOf(path) is { } package
                ? Path.Combine(package.resolvedPath, path.Substring(package.assetPath.Length).TrimStart('/'))
                : Path.Combine(ReferenceIndex.ProjectRoot(), path);
        }

        /// <summary>The path of an existing asset or folder that a tool is about to change.</summary>
        /// <exception cref="ToolException">There is no such asset, or it is not a file of this project.</exception>
        public static string ResolveEditable(ToolContext context, string reference)
        {
            var path = AssetQueryTools.ResolvePath(context, reference);
            if (path == "Assets" || path == "Packages" || (path.StartsWith(PackagesPrefix, StringComparison.Ordinal) && path.Count(c => c == '/') == 1))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{path}' is a root folder and cannot be changed as a whole.", "Name what is in it.");
            }

            RequireInProject(path, path);
            return path;
        }

        /// <summary>The path of an asset that a tool is about to create.</summary>
        /// <param name="destination">The new path; with a '/' at the end, the folder that gets the asset under its present name.</param>
        /// <param name="currentName">The present name of the file or folder, with the extension.</param>
        /// <exception cref="ToolException">The path is not possible, is taken, or its folder does not exist.</exception>
        public static string ResolveNew(string destination, string? currentName = null)
        {
            var path = Normalize(destination, currentName);
            var slash = path.LastIndexOf('/');
            var folder = path.Substring(0, slash);
            if (!AssetDatabase.IsValidFolder(folder))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The folder '{folder}' does not exist{(Directory.Exists(FullPath(folder)) ? " in the asset database of Unity" : "")}.",
                    "Create it with create_folder first.");
            }

            // The folder may be given in another case than it has.
            path = AssetDatabase.GUIDToAssetPath(AssetDatabase.AssetPathToGUID(folder)) + path.Substring(slash);
            RequireInProject(folder, path);
            RequireFree(path, "To put an asset into a folder, end the destination with '/'.");
            return path;
        }

        /// <summary>Puts the path into the form that Unity uses. Does not look at the project.</summary>
        /// <exception cref="ToolException">Unity would not import an asset with such a path, or it is outside of Assets and Packages.</exception>
        public static string Normalize(string path, string? currentName = null)
        {
            var text = (path ?? "").Trim().Replace('\\', '/');
            if (text.EndsWith("/", StringComparison.Ordinal) && currentName != null)
            {
                text += currentName;
            }

            text = text.TrimEnd('/');
            foreach (var prefix in new[] { AssetsPrefix, PackagesPrefix })
            {
                if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    text = prefix + text.Substring(prefix.Length);
                    foreach (var name in text.Split('/'))
                    {
                        if (Objection(name) is { } objection)
                        {
                            throw new ToolException(
                                ToolErrorCodes.InvalidArguments, $"'{path}' cannot be the path of an asset: {objection}.", "Choose another name.");
                        }
                    }

                    return text;
                }
            }

            throw new ToolException(
                ToolErrorCodes.InvalidArguments,
                $"'{path}' is not a path in the project.",
                "Asset paths start with Assets/ and include the file extension, such as Assets/Materials/Wood.mat.");
        }

        /// <exception cref="ToolException">Something has this path.</exception>
        public static void RequireFree(string path, string? hint = null)
        {
            var full = FullPath(path);
            if (File.Exists(full) || Directory.Exists(full) || AssetDatabase.AssetPathExists(path))
            {
                throw new ToolException(
                    ToolErrorCodes.AssetExists, $"'{path}' already exists. Nothing was changed.", "Choose another path. " + (hint ?? ""));
            }

            if (File.Exists(full + MetaExtension))
            {
                // The new asset would silently get the guid of the old one, and an undo would delete the file.
                throw new ToolException(
                    ToolErrorCodes.AssetExists,
                    $"'{path}{MetaExtension}' is left there from another asset. Nothing was changed.",
                    "Choose another path, or call recompile: Unity removes such files when it looks at the disk.");
            }
        }

        /// <summary>For files that run as code or decide what is compiled, also inside of a folder.</summary>
        /// <exception cref="ToolException">The user does not allow changes of scripts.</exception>
        public static void DemandAccess(ToolContext context, params string[] paths)
        {
            if (paths.Any(HasScripts))
            {
                context.Demand(AccessLevel.ScriptWrite);
            }
        }

        public static bool HasScripts(string path)
        {
            return ReferenceIndex.IsScriptLike(path) || FilesOf(path).Any(ReferenceIndex.IsScriptLike);
        }

        /// <summary>Unity would fail half-way, or ask the user in a modal window.</summary>
        /// <exception cref="ToolException">A file is read-only.</exception>
        public static void RequireWritable(string path)
        {
            var locked = FilesOf(path).Where(f => (File.GetAttributes(f) & FileAttributes.ReadOnly) != 0).Take(5).ToList();
            if (locked.Count > 0)
            {
                var root = FullPath(path);
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"These files are read-only on the disk: {string.Join(", ", locked.Select(f => (path + f.Substring(root.Length)).Replace('\\', '/')))}. Nothing was changed.",
                    "A version control system may lock them until they are checked out. Ask the user.");
            }
        }

        /// <summary>The file is in Assets or in a package of the project itself, not in one installed from another place.</summary>
        public static bool IsInProject(string path)
        {
            return !path.StartsWith(PackagesPrefix, StringComparison.Ordinal) || PackageOf(path)?.source == PackageSource.Embedded;
        }

        /// <summary>A package from a registry or from another folder has asset paths like one in the Packages folder of the project.</summary>
        /// <param name="path">What is there already: the asset itself, or the folder that gets a new one.</param>
        /// <param name="shown">The path to name in the message.</param>
        /// <exception cref="ToolException">The path is in a package that is installed from another place.</exception>
        public static void RequireInProject(string path, string shown)
        {
            if (!IsInProject(path))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{shown}' is not in the project: its package is installed from another place, and cannot be changed.",
                    "Copy what you need into Assets with copy_asset, and change the copy.");
            }
        }

        // The file with its .meta file, or all files of the folder, as full paths.
        private static IEnumerable<string> FilesOf(string path)
        {
            var full = FullPath(path);
            var files = Directory.Exists(full) ? Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories)
                : File.Exists(full) ? new[] { full }
                : Enumerable.Empty<string>();
            return File.Exists(full + MetaExtension) ? files.Append(full + MetaExtension) : files;
        }

        private static PackageInfo? PackageOf(string path)
        {
            return path.StartsWith(PackagesPrefix, StringComparison.Ordinal) ? PackageInfo.FindForAssetPath(path) : null;
        }

        private static string? Objection(string name)
        {
            return name.Length == 0 ? "it has an empty part"
                : name[0] == '.' ? "a name must not start with a dot"
                : name.EndsWith("~", StringComparison.Ordinal) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                  || name.Equals("cvs", StringComparison.OrdinalIgnoreCase) ? $"Unity ignores files and folders with the name '{name}'"
                : name.EndsWith(".", StringComparison.Ordinal) || name != name.Trim() ? $"the name '{name}' starts or ends with a space or ends with a dot"
                : name.EndsWith(MetaExtension, StringComparison.OrdinalIgnoreCase) ? "Unity makes .meta files itself"
                : name.IndexOfAny(Forbidden) >= 0 || name.Any(char.IsControl) ? $"the name '{name}' has a character that is not allowed"
                : null;
        }
    }
}
