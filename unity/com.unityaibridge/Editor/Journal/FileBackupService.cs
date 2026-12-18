#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using UnityAiBridge.Sdk;
using UnityEngine;

namespace UnityAiBridge.Editor.Journal
{
    /// <summary>What a command has reported about one file or folder.</summary>
    internal sealed class FileChange
    {
        public const string Absent = "absent";
        public const string Folder = "folder";

        /// <summary>Relative to the project, with forward slashes.</summary>
        [JsonProperty(Required = Required.Always)]
        public string Path { get; set; } = "";

        /// <summary>The file was there before the command and its copy is kept.</summary>
        public bool Existed { get; set; }

        /// <summary>The copy includes the .meta file.</summary>
        public bool HasMeta { get; set; }

        /// <summary>SHA-256 of the copy. A copy that does not match is not written into the project.</summary>
        public string? Hash { get; set; }

        /// <summary>SHA-256 of the copy of the .meta file.</summary>
        public string? MetaHash { get; set; }

        /// <summary>
        /// SHA-256 of what the command has left, or <see cref="Absent"/>, or <see cref="Folder"/>. Whatever differs from it
        /// was changed later by somebody else. Null when it is not known, as in a record of an older version.
        /// </summary>
        public string? After { get; set; }

        /// <summary>The same for the .meta file.</summary>
        public string? AfterMeta { get; set; }
    }

    /// <summary>A file that was changed after a command and replaced when the command was undone.</summary>
    internal sealed class ReplacedFile
    {
        /// <summary>Relative to the project.</summary>
        public string Path { get; set; } = "";

        /// <summary>The copy of what was replaced.</summary>
        public string KeptIn { get; set; } = "";
    }

    /// <summary>
    /// Keeps what is needed to bring files back to their state before a command, because Unity's Undo does not
    /// cover files. Copies are in <c>&lt;directory&gt;/&lt;requestId&gt;/</c> and are found again after a domain reload.
    /// </summary>
    internal sealed class FileBackupService
    {
        private const string ManifestName = "manifest.json";
        private const string MetaExtension = ".meta";
        private const string AsideExtension = ".current";
        private const string ReplacedExtension = ".replaced";

        private static readonly string[] Roots = { "Assets", "Packages", "ProjectSettings" };

        private readonly string _projectRoot;
        private readonly string _directory;
        private readonly StringComparison _comparison;
        private readonly IOpenFiles _openFiles;

        // Guards the files of this service. Tools may report from background threads.
        private readonly object _gate = new object();

        /// <param name="projectRoot">The folder with Assets.</param>
        /// <param name="directory">Where the copies are kept. Created when the first file is reported.</param>
        /// <param name="openFiles">Files that must not change under the editor; by default those of the open scenes.</param>
        public FileBackupService(string projectRoot, string directory, IOpenFiles? openFiles = null)
        {
            _openFiles = openFiles ?? new OpenSceneFiles();
            _projectRoot = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            _directory = directory;
            _comparison = Application.platform == RuntimePlatform.LinuxEditor
                ? StringComparison.Ordinal
                : StringComparison.OrdinalIgnoreCase;
        }

        /// <summary>What the tools of one command use. Nothing is written until a tool reports a file.</summary>
        public IFileJournal For(string requestId)
        {
            return new Recorder(this, requestId);
        }

        /// <summary>The files that the command has reported, in the order of the reports.</summary>
        /// <exception cref="IOException">The list cannot be read.</exception>
        public IReadOnlyList<FileChange> GetChanges(string requestId)
        {
            lock (_gate)
            {
                return ReadManifest(requestId);
            }
        }

        /// <summary>
        /// Notes what the reported files look like now that the command has ended. Never throws: without the note
        /// an undo cannot tell whether a file was changed after the command, and says so.
        /// </summary>
        public void RecordOutcome(string requestId)
        {
            lock (_gate)
            {
                try
                {
                    var changes = ReadManifest(requestId);
                    if (changes.Count == 0)
                    {
                        return;
                    }

                    foreach (var change in changes)
                    {
                        var full = FullPath(change.Path);
                        change.After = TryGetState(full);
                        change.AfterMeta = TryGetState(full + MetaExtension);
                    }

                    WriteManifest(requestId, changes);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    BridgeLog.Error($"The state of the files that request {requestId} has changed was not recorded.", e);
                }
            }
        }

        /// <summary>
        /// Compares the files of commands with what the commands have left. Only the newest command of a file counts:
        /// the undo brings back what the ones before it have left. A .meta file does not count, because Unity
        /// creates and rewrites it by itself after the command.
        /// </summary>
        /// <param name="newestFirst">The ids of the commands.</param>
        /// <returns>
        /// The files changed by somebody else, those whose state was not recorded, and what folders created by the commands
        /// hold besides the files of the commands.
        /// </returns>
        /// <exception cref="IOException">A list of files cannot be read.</exception>
        public (List<string> Changed, List<string> Unrecorded, List<string> Added) FindLaterChanges(IEnumerable<string> newestFirst)
        {
            var changed = new List<string>();
            var unrecorded = new List<string>();
            var added = new List<string>();
            var comparer = _comparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var seen = new HashSet<string>(comparer);
            var created = new HashSet<string>(comparer);
            lock (_gate)
            {
                var changes = newestFirst.SelectMany(ReadManifest).ToList();
                foreach (var change in changes)
                {
                    // The oldest report counts: a file that was there before the first of the commands stays after the undo.
                    if (change.Existed)
                    {
                        created.Remove(change.Path);
                    }
                    else
                    {
                        created.Add(change.Path);
                    }


                    if (!seen.Add(change.Path))
                    {
                        continue;
                    }

                    if (change.After == null)
                    {
                        unrecorded.Add(change.Path);
                        continue;
                    }

                    // A file that cannot be read now is looked at again by Restore. One that is already as before
                    // the command has nothing to lose: an attempt to restore may have stopped half-way.
                    var now = TryGetState(FullPath(change.Path));
                    if (now != null && now != change.After && now != (change.Existed ? change.Hash : FileChange.Absent))
                    {
                        changed.Add(change.Path);
                    }
                }

                foreach (var path in created)
                {
                    FindAdded(path, created, added);
                }
            }

            return (changed, unrecorded, added);
        }

        // Needs the lock. What the folder holds and the undo will not remove. Does nothing for a file.
        private void FindAdded(string folder, HashSet<string> created, List<string> added)
        {
            List<string> entries;
            try
            {
                var full = FullPath(folder);
                if (!Directory.Exists(full))
                {
                    return;
                }

                entries = Directory.EnumerateFileSystemEntries(full).Select(e => folder + "/" + Path.GetFileName(e)).ToList();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                BridgeLog.Trace($"{folder} cannot be read and is not looked through: {e.Message}");
                return;
            }

            var names = new HashSet<string>(entries, created.Comparer);
            foreach (var path in entries.Where(p => !created.Contains(p)))
            {
                if (path.EndsWith(MetaExtension, StringComparison.OrdinalIgnoreCase))
                {
                    var owner = path.Substring(0, path.Length - MetaExtension.Length);
                    if (created.Contains(owner) || names.Contains(owner))
                    {
                        // It comes and goes with its owner.
                        continue;
                    }
                }

                if (created.Any(c => c.StartsWith(path + "/", _comparison)))
                {
                    // A folder on the way to a file of the commands, which have not reported it.
                    FindAdded(path, created, added);
                }
                else
                {
                    added.Add(path);
                }
            }
        }

        /// <summary>
        /// Brings every reported file back to its state before the command, then removes the copies.
        /// A file that cannot be restored stays as it was: nothing is removed from the project for good before its
        /// replacement is in place. Main thread only. The caller refreshes the AssetDatabase, also after a failure.
        /// </summary>
        /// <param name="replaced">
        /// When given, what was changed after the command is copied before it is replaced, and the copies are added here,
        /// also when other files fail. They stay until the journal forgets the command.
        /// </param>
        /// <param name="left">
        /// When given, a folder created by the command that holds files of others stays and is added here. Otherwise it is a failure.
        /// </param>
        /// <returns>The restored paths, relative to the project.</returns>
        /// <exception cref="IOException">Some files were not restored. The copies are kept.</exception>
        public IReadOnlyList<string> Restore(
            string requestId, ICollection<ReplacedFile>? replaced = null, ICollection<string>? left = null)
        {
            var restored = new List<string>();
            lock (_gate)
            {
                var changes = ReadManifest(requestId);
                var failures = new SortedDictionary<int, string>();
                var kept = new Dictionary<int, List<ReplacedFile>>();
                for (var i = 0; i < changes.Count; i++)
                {
                    if (FindDamage(requestId, i, changes[i]) is { } damage)
                    {
                        failures.Add(i, damage);
                    }
                    else if (replaced != null)
                    {
                        try
                        {
                            kept[i] = KeepLaterChanges(requestId, i, changes[i]);
                        }
                        catch (Exception e)
                        {
                            failures.Add(i, "what it contains now could not be copied: " + Describe(e));
                        }
                    }
                }

                var released = Release(requestId, changes, failures);
                // In reverse: a file created in a new folder goes before the folder.
                for (var i = changes.Count - 1; i >= 0; i--)
                {
                    if (failures.ContainsKey(i))
                    {
                        continue;
                    }

                    try
                    {
                        if (Restore(requestId, i, changes[i]))
                        {
                            restored.Add(changes[i].Path);
                            if (kept.TryGetValue(i, out var copies))
                            {
                                copies.ForEach(replaced!.Add);
                            }
                        }
                        else if (left != null && !failures.Keys.Any(f => changes[f].Path.StartsWith(changes[i].Path + "/", _comparison)))
                        {
                            left.Add(changes[i].Path);
                        }
                        else
                        {
                            failures.Add(i, "the folder is not empty");
                        }
                    }
                    catch (Exception e)
                    {
                        // Whatever it is: the released files still have to come back.
                        failures.Add(i, Describe(e));
                    }
                }

                foreach (var i in released)
                {
                    if (PutBack(requestId, i, changes[i]) is { } problem)
                    {
                        failures[i] = failures.TryGetValue(i, out var failure) ? $"{failure}; {problem}" : problem;
                    }
                }

                if (failures.Count > 0)
                {
                    throw new IOException(
                        $"{failures.Count} of {changes.Count} files are not restored "
                        + $"({string.Join("; ", failures.Select(f => $"{changes[f.Key].Path}: {f.Value}"))}). "
                        + $"Their copies are kept in {DirectoryOf(requestId)}.");
                }

                DeleteCopies(requestId);
            }

            if (restored.Count > 0)
            {
                BridgeLog.Trace($"Request {requestId}: {restored.Count} files are restored: {string.Join(", ", restored)}.");
            }

            return restored;
        }

        /// <summary>Which of these files are there and belong to an open scene. Main thread only.</summary>
        public List<string> FindOpen(IEnumerable<string> paths)
        {
            var open = _openFiles.GetPaths();
            return paths.Where(p => open.Contains(p) && File.Exists(FullPath(p))).ToList();
        }

        /// <summary>
        /// Returns the files that were set aside when the editor died in the middle of <see cref="Restore(string, ICollection{ReplacedFile}, ICollection{string})"/>.
        /// Call before anything else uses this service.
        /// </summary>
        public void PutBackInterrupted()
        {
            lock (_gate)
            {
                if (!Directory.Exists(_directory))
                {
                    return;
                }

                foreach (var requestId in Directory.GetDirectories(_directory).Select(Path.GetFileName).Where(IsRequestId))
                {
                    if (!HasAside(requestId))
                    {
                        continue;
                    }

                    try
                    {
                        var changes = ReadManifest(requestId);
                        for (var i = 0; i < changes.Count; i++)
                        {
                            if (PutBack(requestId, i, changes[i]) is { } problem)
                            {
                                BridgeLog.Error($"{changes[i].Path} was being restored when the editor stopped, request {requestId}: {problem}.");
                            }
                        }
                    }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                    {
                        BridgeLog.Error($"Files that were set aside in {DirectoryOf(requestId)} are not put back.", e);
                    }
                }
            }
        }

        /// <summary>Removes the copies of the commands that the journal has forgotten.</summary>
        public void Prune(Func<string, bool> isKnown)
        {
            var removed = 0;
            lock (_gate)
            {
                if (!Directory.Exists(_directory))
                {
                    return;
                }

                foreach (var directory in Directory.GetDirectories(_directory))
                {
                    // A folder with another kind of name is not ours.
                    var requestId = Path.GetFileName(directory);
                    if (IsRequestId(requestId) && !isKnown(requestId) && DeleteDirectory(requestId))
                    {
                        removed++;
                    }
                }
            }

            if (removed > 0)
            {
                BridgeLog.Trace($"File copies of {removed} forgotten commands are removed from {_directory}.");
            }
        }

        /// <summary>Turns a path given by a tool into one relative to the project.</summary>
        /// <exception cref="ToolException">The path is not inside Assets, Packages or ProjectSettings.</exception>
        internal string Normalize(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw Refuse(path, "it is empty");
            }

            string full;
            try
            {
                full = Path.GetFullPath(Path.Combine(_projectRoot, path));
            }
            catch (Exception e) when (e is ArgumentException || e is NotSupportedException || e is PathTooLongException)
            {
                throw Refuse(path, e.Message);
            }

            // After GetFullPath there is no ".." left, so the start of the path tells where it is.
            var prefix = _projectRoot + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, _comparison))
            {
                throw Refuse(path, "it is outside of the project");
            }

            var relative = full.Substring(prefix.Length).Replace('\\', '/').TrimEnd('/');
            var slash = relative.IndexOf('/');
            if (slash < 0 || !Roots.Any(root => string.Equals(root, relative.Substring(0, slash), _comparison)))
            {
                throw Refuse(path, "it is not inside Assets, Packages or ProjectSettings");
            }

            return relative;
        }

        private static ToolException Refuse(string? path, string reason)
        {
            return new ToolException(
                ToolErrorCodes.InvalidArguments,
                $"Path '{path}' cannot be changed through the bridge: {reason}.",
                "Use a path inside Assets, Packages or ProjectSettings of the project, such as Assets/Scripts/Player.cs.");
        }

        private void Report(string requestId, string path, bool copy)
        {
            var relative = Normalize(path);
            var change = new FileChange { Path = relative };
            lock (_gate)
            {
                var changes = ReadManifest(requestId);
                if (changes.Any(c => string.Equals(c.Path, relative, _comparison)))
                {
                    // The first report holds the state before the command, and that is the one to return to.
                    return;
                }

                var full = FullPath(relative);
                if (copy && Directory.Exists(full))
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"'{relative}' is a folder. Only files can be backed up.",
                        "Back up the files of the folder one by one.");
                }

                var directory = DirectoryOf(requestId);
                Directory.CreateDirectory(directory);
                if (copy && File.Exists(full))
                {
                    File.Copy(full, CopyPath(requestId, changes.Count, false), true);
                    change.Hash = HashOf(CopyPath(requestId, changes.Count, false));
                    change.Existed = true;
                    if (File.Exists(full + MetaExtension))
                    {
                        File.Copy(full + MetaExtension, CopyPath(requestId, changes.Count, true), true);
                        change.MetaHash = HashOf(CopyPath(requestId, changes.Count, true));
                        change.HasMeta = true;
                    }
                }

                changes.Add(change);
                WriteManifest(requestId, changes);
            }

            BridgeLog.Trace($"Request {requestId}: file {relative} is {(change.Existed ? "copied before a change" : "noted as new")}.");
        }

        // Needs the lock. Why the file cannot be restored from its copies; null when it can.
        private string? FindDamage(string requestId, int index, FileChange change)
        {
            if (!change.Existed)
            {
                return null;
            }

            try
            {
                return Check(false, change.Hash) ?? (change.HasMeta ? Check(true, change.MetaHash) : null);
            }
            catch (Exception e)
            {
                return "its copy cannot be read: " + Describe(e);
            }

            string? Check(bool meta, string? hash)
            {
                var copy = CopyPath(requestId, index, meta);
                var what = meta ? "the copy of its .meta file" : "its copy";
                return !File.Exists(copy) ? what + " is missing"
                    : hash != null && HashOf(copy) != hash ? what + " is damaged"
                    : null;
            }
        }

        // Needs the lock. Copies what was written into the file after the command and is about to be lost.
        private List<ReplacedFile> KeepLaterChanges(string requestId, int index, FileChange change)
        {
            var kept = new List<ReplacedFile>();
            Keep(false, change.After, change.Existed ? change.Hash : FileChange.Absent);
            // A .meta file that the command has not left behind was made by Unity. One without a copy is not replaced.
            if (change.AfterMeta != FileChange.Absent && (change.HasMeta || !change.Existed))
            {
                Keep(true, change.AfterMeta, change.HasMeta ? change.MetaHash : FileChange.Absent);
            }

            return kept;

            void Keep(bool meta, string? after, string? before)
            {
                var path = change.Path + (meta ? MetaExtension : "");
                var full = FullPath(path);
                if (!File.Exists(full))
                {
                    return;
                }

                var now = HashOf(full);
                if (now == after || now == before)
                {
                    return;
                }

                // An attempt before this one may have left its own copy.
                var copy = ReplacedPath(requestId, index, meta, 0);
                for (var number = 1; File.Exists(copy) && HashOf(copy) != now; number++)
                {
                    copy = ReplacedPath(requestId, index, meta, number);
                }

                if (!File.Exists(copy))
                {
                    try
                    {
                        File.Copy(full, copy);
                    }
                    catch
                    {
                        File.Delete(copy);
                        throw;
                    }
                }

                kept.Add(new ReplacedFile { Path = path, KeptIn = copy });
            }
        }

        // Needs the lock. Moves away the files that Unity watches and that are about to change, so that Unity sees them
        // go and come back. Each of the returned files has to be given to PutBack, whatever happens in between.
        private List<int> Release(string requestId, List<FileChange> changes, IDictionary<int, string> failures)
        {
            var released = new List<int>();
            var open = changes.Count > 0 ? _openFiles.GetPaths() : new HashSet<string>();
            for (var i = 0; i < changes.Count; i++)
            {
                if (failures.ContainsKey(i) || !changes[i].Existed || !open.Contains(changes[i].Path))
                {
                    continue;
                }

                var full = FullPath(changes[i].Path);
                try
                {
                    if (SameContent(CopyPath(requestId, i, false), full)
                        && (!changes[i].HasMeta || SameContent(CopyPath(requestId, i, true), full + MetaExtension)))
                    {
                        continue;
                    }

                    released.Add(i);
                    SetAside(full, AsidePath(requestId, i, false));
                    // With the file: alone it would be reported in the console.
                    SetAside(full + MetaExtension, AsidePath(requestId, i, true));
                }
                catch (Exception e)
                {
                    failures.Add(i, Describe(e));
                }
            }

            if (released.All(failures.ContainsKey))
            {
                return released;
            }

            try
            {
                _openFiles.Refresh();
                BridgeLog.Trace($"Request {requestId}: files of open scenes are set aside before they are restored: "
                                + $"{string.Join(", ", released.Select(i => changes[i].Path))}.");
            }
            catch (Exception e)
            {
                foreach (var i in released.Where(i => !failures.ContainsKey(i)))
                {
                    failures.Add(i, "Unity could not be told about the change: " + Describe(e));
                }
            }

            return released;
        }

        // A move needs no disk space and either happens or does not.
        private static void SetAside(string path, string aside)
        {
            if (File.Exists(path))
            {
                File.Delete(aside);
                File.Move(path, aside);
            }
        }

        // Needs the lock. Returns what was set aside wherever nothing has taken its place. Gives the problem, or null.
        private string? PutBack(string requestId, int index, FileChange change)
        {
            foreach (var meta in new[] { false, true })
            {
                var aside = AsidePath(requestId, index, meta);
                if (!File.Exists(aside))
                {
                    continue;
                }

                var full = FullPath(change.Path) + (meta ? MetaExtension : "");
                try
                {
                    if (File.Exists(full))
                    {
                        File.Delete(aside);
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    File.Move(aside, full);
                    BridgeLog.Trace($"Request {requestId}: {full} is put back as it was before the attempt to restore it.");
                }
                catch (Exception e)
                {
                    return $"what it contained is kept in {aside} and could not be put back: {Describe(e)}";
                }
            }

            return null;
        }

        // The target is either as it was or complete, also when the disk is full. An equal file is not touched at all:
        // a new time of writing is enough for Unity to ask about an open scene.
        private static void Place(string copy, string target)
        {
            if (SameContent(copy, target))
            {
                return;
            }

            var folder = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(folder);
            // Unity does not import files with such a name.
            var staged = Path.Combine(folder, "." + Path.GetRandomFileName() + ".tmp");
            try
            {
                File.Copy(copy, staged);
                if (File.Exists(target))
                {
                    File.Replace(staged, target, null);
                }
                else
                {
                    File.Move(staged, target);
                }
            }
            finally
            {
                File.Delete(staged);
            }
        }

        private static bool SameContent(string a, string b)
        {
            return File.Exists(a) && File.Exists(b) && new FileInfo(a).Length == new FileInfo(b).Length && HashOf(a) == HashOf(b);
        }

        // Null when it cannot be read.
        private static string? TryGetState(string path)
        {
            try
            {
                return File.Exists(path) ? HashOf(path)
                    : Directory.Exists(path) ? FileChange.Folder
                    : FileChange.Absent;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                BridgeLog.Trace($"{path} cannot be read and is not compared: {e.Message}");
                return null;
            }
        }

        private static string HashOf(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
            }
        }

        private static string Describe(Exception e)
        {
            return e is IOException || e is UnauthorizedAccessException ? e.Message : $"{e.GetType().Name}: {e.Message}";
        }

        // Needs the lock. False when a folder that the command has created is not empty.
        private bool Restore(string requestId, int index, FileChange change)
        {
            var full = FullPath(change.Path);
            if (change.Existed)
            {
                Place(CopyPath(requestId, index, false), full);
                if (change.HasMeta)
                {
                    Place(CopyPath(requestId, index, true), full + MetaExtension);
                }

                return true;
            }

            if (Directory.Exists(full))
            {
                if (Directory.EnumerateFileSystemEntries(full).Any())
                {
                    return false;
                }

                Directory.Delete(full);
            }
            else if (File.Exists(full))
            {
                File.Delete(full);
            }

            if (File.Exists(full + MetaExtension))
            {
                File.Delete(full + MetaExtension);
            }

            return true;
        }

        // Needs the lock.
        private List<FileChange> ReadManifest(string requestId)
        {
            var path = Path.Combine(DirectoryOf(requestId), ManifestName);
            if (!File.Exists(path))
            {
                return new List<FileChange>();
            }

            try
            {
                return JournalJson.Read<List<FileChange>>(File.ReadAllText(path, Encoding.UTF8)) ?? new List<FileChange>();
            }
            catch (JsonException e)
            {
                throw new IOException($"The list of file copies {path} cannot be read: {e.Message}", e);
            }
        }

        // Needs the lock.
        private void WriteManifest(string requestId, List<FileChange> changes)
        {
            // Through a temporary file: a list cut in the middle would make the copies useless.
            var path = Path.Combine(DirectoryOf(requestId), ManifestName);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JournalJson.ToText(changes), new UTF8Encoding(false));
            if (File.Exists(path))
            {
                File.Replace(temporary, path, null);
            }
            else
            {
                File.Move(temporary, path);
            }
        }

        // Needs the lock. After a restore: everything but the later changes that it has replaced.
        private void DeleteCopies(string requestId)
        {
            var directory = DirectoryOf(requestId);
            if (!Directory.Exists(directory) || !Directory.EnumerateFiles(directory, "*" + ReplacedExtension).Any())
            {
                DeleteDirectory(requestId);
                return;
            }

            try
            {
                // The list first: without it the rest means nothing, and with it the copies must be there.
                File.Delete(Path.Combine(directory, ManifestName));
                foreach (var file in Directory.GetFiles(directory).Where(f => !f.EndsWith(ReplacedExtension, StringComparison.Ordinal)))
                {
                    File.Delete(file);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                BridgeLog.Trace($"File copies in {directory} are not removed: {e.Message}");
            }
        }

        // Needs the lock.
        private bool DeleteDirectory(string requestId)
        {
            var directory = DirectoryOf(requestId);
            try
            {
                if (HasAside(requestId))
                {
                    BridgeLog.Trace($"File copies in {directory} are not removed: they include a file that is missing in the project.");
                }
                else if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, true);
                    return true;
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                BridgeLog.Trace($"File copies in {directory} are not removed: {e.Message}");
            }

            return false;
        }

        private string FullPath(string relative)
        {
            return Path.Combine(_projectRoot, relative.Replace('/', Path.DirectorySeparatorChar));
        }

        // Short names: a copy must not fail where the original path is near the length limit of the system.
        private string CopyPath(string requestId, int index, bool meta)
        {
            return Path.Combine(DirectoryOf(requestId), index + (meta ? ".meta.bak" : ".bak"));
        }

        // Where the current file waits while its old content is being restored.
        private string AsidePath(string requestId, int index, bool meta)
        {
            return Path.Combine(DirectoryOf(requestId), index + (meta ? MetaExtension : "") + AsideExtension);
        }

        // What somebody else had written into the file after the command.
        private string ReplacedPath(string requestId, int index, bool meta, int number)
        {
            return Path.Combine(
                DirectoryOf(requestId), index + (meta ? MetaExtension : "") + (number == 0 ? "" : "." + number) + ReplacedExtension);
        }

        private bool HasAside(string requestId)
        {
            var directory = DirectoryOf(requestId);
            return Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*" + AsideExtension).Any();
        }

        private string DirectoryOf(string requestId)
        {
            // The id comes from the client and becomes a part of a path.
            if (!IsRequestId(requestId))
            {
                throw new ArgumentException($"Request id '{requestId}' cannot name a folder.", nameof(requestId));
            }

            return Path.Combine(_directory, requestId);
        }

        private static bool IsRequestId(string name)
        {
            return name.Length > 0 && name.All(c =>
                (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-');
        }

        private sealed class Recorder : IFileJournal
        {
            private readonly FileBackupService _owner;
            private readonly string _requestId;

            public Recorder(FileBackupService owner, string requestId)
            {
                _owner = owner;
                _requestId = requestId;
            }

            public void Backup(string path)
            {
                _owner.Report(_requestId, path, true);
            }

            public void RegisterCreated(string path)
            {
                _owner.Report(_requestId, path, false);
            }
        }
    }
}
