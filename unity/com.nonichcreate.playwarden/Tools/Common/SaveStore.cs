#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Playwarden.Sdk;
using UnityEngine;

namespace Playwarden.Tools
{
    internal sealed class SaveFileInfo
    {
        /// <summary>Relative to the root, with '/'.</summary>
        public string Path { get; set; } = "";

        public long Size { get; set; }

        /// <summary>UTC.</summary>
        public string Modified { get; set; } = "";
    }

    internal sealed class SaveFileContent
    {
        /// <summary>Relative to the root, with '/'.</summary>
        public string Path { get; set; } = "";

        public long Size { get; set; }

        public string Sha256 { get; set; } = "";

        /// <summary>The file has a zero byte or is not valid UTF-8.</summary>
        public bool Binary { get; set; }

        /// <summary>True when the file has more text; left out otherwise.</summary>
        public bool? Truncated { get; set; }

        /// <summary>
        /// The beginning of the file, up to <see cref="SaveStore.TextLimit"/> characters; null when the file is not text. The last one, because the
        /// server cuts off the end of an answer that is too long.
        /// </summary>
        public string? Text { get; set; }
    }

    /// <summary>
    /// The folder where the game keeps its files, <see cref="Application.persistentDataPath"/>. It lies outside the project, and its path has the name of
    /// the user in it: only <see cref="ShownRoot"/> and relative paths go to the agent and into the log. Main thread only.
    /// </summary>
    internal static class SaveStore
    {
        public const int TextLimit = 30000;

        private const int BufferSize = 81920;

        // Windows opens a device for these names, with an extension too.
        private static readonly Regex ReservedName = new Regex(@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Another folder in the place of the one of the game; for tests.</summary>
        internal static string? RootOverride { get; set; }

        private static bool OnWindows => Path.DirectorySeparatorChar == '\\';

        /// <summary>The full path of the folder; it may not exist.</summary>
        public static string Root =>
            Path.GetFullPath(RootOverride ?? Application.persistentDataPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        /// <summary>The root with '/' and with '~' in the place of the folder of the user.</summary>
        public static string ShownRoot => HideUser(Root).Replace('\\', '/');

        /// <summary>The folder itself is a link: what is in it lies in another place.</summary>
        /// <exception cref="ToolException">The folder cannot be read.</exception>
        public static bool RootIsLink => IsLink(Root, ShownRoot, out _);

        /// <summary>All files below the root in the order of their paths; none when there is no such folder.</summary>
        /// <param name="skipped">Links to other places (relative paths): they are not followed, and they are not in the list.</param>
        /// <exception cref="ToolException">A folder cannot be read.</exception>
        public static List<SaveFileInfo> List(out List<string> skipped)
        {
            return List(Root, out skipped, out _);
        }

        /// <summary>The same for a copy of the saves in another folder.</summary>
        /// <param name="root">The full path of the folder, without a separator at the end.</param>
        /// <param name="skipped">Links to other places (relative paths): they are not followed, and they are not in the list.</param>
        /// <param name="folders">All folders below the root (relative paths), a folder before those in it.</param>
        /// <exception cref="ToolException">A folder cannot be read.</exception>
        public static List<SaveFileInfo> List(string root, out List<string> skipped, out List<string> folders)
        {
            var files = new List<SaveFileInfo>();
            skipped = new List<string>();
            folders = new List<string>();
            var open = new Stack<DirectoryInfo>();
            open.Push(new DirectoryInfo(root));
            while (open.Count > 0)
            {
                var folder = open.Pop();
                try
                {
                    foreach (var entry in folder.GetFileSystemInfos())
                    {
                        var relative = Relative(root, entry.FullName);
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            skipped.Add(relative);
                        }
                        else if (entry is DirectoryInfo inner)
                        {
                            folders.Add(relative);
                            open.Push(inner);
                        }
                        else if (entry is FileInfo file && Describe(file, relative) is { } info)
                        {
                            files.Add(info);
                        }
                    }
                }
                catch (DirectoryNotFoundException)
                {
                    // There are no saves yet, or the running game has removed the folder just now.
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    var name = folder.FullName.Length > root.Length ? Relative(root, folder.FullName) : HideUser(root).Replace('\\', '/');
                    throw new ToolException(ToolErrorCodes.ToolFailed, $"The folder '{name}' of the saves cannot be read: {HideUser(e.Message)}");
                }
            }

            files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
            skipped.Sort(StringComparer.Ordinal);
            folders.Sort(StringComparer.Ordinal);
            return files;
        }

        /// <summary>Checks a path that the agent has given. The file need not exist.</summary>
        /// <returns>The path relative to the root, with '/', and the full one.</returns>
        /// <exception cref="ToolException">The path is not a relative one below the root, or a link leads out of it.</exception>
        public static (string Relative, string Full) Resolve(string? path)
        {
            var parts = (path ?? "").Split(OnWindows ? new[] { '/', '\\' } : new[] { '/' });
            if (!parts.All(IsName))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{ToolLog.Short(path)}' is not a path of a file of the saves.",
                    "Give the path relative to the root of the saves, such as slots/slot1.json: not an absolute one, without '..' and without empty parts.");
            }

            var relative = string.Join("/", parts);
            var current = Root;
            var exists = true;
            foreach (var part in parts)
            {
                current = Path.Combine(current, part);
                if (exists && IsLink(current, relative, out exists))
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"'{relative}' leads through a link to another place ('{part}').",
                        "Only files that lie in the folder of the saves itself can be used.");
                }
            }

            return (relative, current);
        }

        /// <exception cref="ToolException">The path is not valid, there is no such file, or it cannot be read.</exception>
        public static SaveFileContent Read(string? path)
        {
            var (relative, full) = Resolve(path);
            if (Directory.Exists(full))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{relative}' is a folder.", "Call the tool without 'file' to see the files in it.");
            }

            try
            {
                // The game may have the file open, or replace it meanwhile.
                using (var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    return Read(relative, stream);
                }
            }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
            {
                throw new ToolException(
                    ToolErrorCodes.ObjectNotFound, $"There is no file '{relative}' in the saves.", "Call the tool without 'file' to see the files.");
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"The file '{relative}' of the saves cannot be read: {HideUser(e.Message)}",
                    "The game or another program may hold it open. Try again later or end the game.");
            }
        }

        /// <returns>The beginning of the text with at most <paramref name="limit"/> characters; a pair of surrogates is not torn apart.</returns>
        public static string Cut(string text, int limit)
        {
            if (text.Length <= limit)
            {
                return text;
            }

            return text.Substring(0, char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit);
        }

        /// <summary>Puts '~' in the place of the folder of the user, wherever a text has it.</summary>
        internal static string HideUser(string text)
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('/', '\\');
            return home.Length == 0 ? text : Regex.Replace(text, Regex.Escape(home) + @"(?![^\\/'"":\s])", "~", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        // One pass: the file may be large, and the hash needs all of it anyway.
        private static SaveFileContent Read(string relative, Stream stream)
        {
            var bytes = new byte[BufferSize];
            var chars = new char[BufferSize + 1];
            var decoder = new UTF8Encoding(false, true).GetDecoder();
            var text = new StringBuilder();
            var size = 0L;
            var characters = 0L;
            var binary = false;
            using (var sha = SHA256.Create())
            {
                int count;
                do
                {
                    count = stream.Read(bytes, 0, bytes.Length);
                    size += count;
                    sha.TransformBlock(bytes, 0, count, null, 0);
                    if (binary || Array.IndexOf(bytes, (byte)0, 0, count) >= 0)
                    {
                        binary = true;
                        continue;
                    }

                    try
                    {
                        // The end of the file flushes the decoder: a character that is cut off there is an error too.
                        var decoded = decoder.GetChars(bytes, 0, count, chars, 0, count == 0);
                        characters += decoded;
                        text.Append(chars, 0, Math.Min(decoded, TextLimit + 1 - text.Length));
                    }
                    catch (DecoderFallbackException)
                    {
                        binary = true;
                    }
                }
                while (count > 0);

                sha.TransformFinalBlock(bytes, 0, 0);
                return new SaveFileContent
                {
                    Path = relative,
                    Size = size,
                    Sha256 = BitConverter.ToString(sha.Hash!).Replace("-", "").ToLowerInvariant(),
                    Binary = binary,
                    Text = binary ? null : Cut(text.ToString(), TextLimit),
                    Truncated = !binary && characters > TextLimit ? true : (bool?)null
                };
            }
        }

        // Null when the running game has removed the file just now.
        private static SaveFileInfo? Describe(FileInfo file, string relative)
        {
            try
            {
                return new SaveFileInfo
                {
                    Path = relative,
                    Size = file.Length,
                    Modified = file.LastWriteTimeUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
                };
            }
            catch (FileNotFoundException)
            {
                return null;
            }
        }

        private static bool IsLink(string full, string relative, out bool exists)
        {
            exists = true;
            try
            {
                return (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
            {
                exists = false;
                return false;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"'{relative}' of the saves cannot be read: {HideUser(e.Message)}");
            }
        }

        /// <returns>
        /// True for a relative path with '/' that stays below the folder it is put on. Also for a name such as aux.dat: Windows 11 has files with it,
        /// and a snapshot that has taken one must be fit to be restored.
        /// </returns>
        internal static bool IsPath(string? path)
        {
            return path != null && path.Split('/').All(IsPlainName);
        }

        private static bool IsName(string part)
        {
            return IsPlainName(part) && !(OnWindows && ReservedName.IsMatch(part));
        }

        private static bool IsPlainName(string part)
        {
            if (part.Length == 0 || part == "." || part == ".." || part.IndexOf('\0') >= 0)
            {
                return false;
            }

            // Windows drops dots and spaces at the end of a name, so ".. " would be "..", and takes "a:b" for a stream of the file a.
            return !OnWindows
                   || (part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                       && part.IndexOf(':') < 0
                       && !part.EndsWith(".", StringComparison.Ordinal)
                       && !part.EndsWith(" ", StringComparison.Ordinal));
        }

        private static string Relative(string root, string full)
        {
            return full.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace(Path.DirectorySeparatorChar, '/');
        }
    }
}
