#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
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

        /// <summary>A folder that was there before the command. Only its .meta file has a copy; its files are reported on their own.</summary>
        [JsonIgnore]
        public bool WasFolder => Existed && Hash == Folder;

        /// <summary>Relative to the project, with forward slashes.</summary>
        [JsonProperty(Required = Required.Always)]
        public string Path { get; set; } = "";

        /// <summary>The file was there before the command and its copy is kept.</summary>
        public bool Existed { get; set; }

        /// <summary>The copy includes the .meta file.</summary>
        public bool HasMeta { get; set; }

        /// <summary>SHA-256 of the copy, or <see cref="Folder"/>. A copy that does not match is not written into the project.</summary>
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

        /// <summary>The command has also written work of somebody else into the file, so what it has left is copied before it is replaced.</summary>
        public bool KeepOnUndo { get; set; }
    }

    /// <summary>
    /// A file with work of somebody else that was replaced when a command was undone: it was changed after the command, or the
    /// command had saved that work together with its own.
    /// </summary>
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
        private const int PlaceAttempts = 6;
        private const int PlaceRetryMs = 50;
        private const string ManifestName = "manifest.json";
        private const string MetaExtension = ".meta";
        private const string AsideExtension = ".current";
        private const string ReplacedExtension = ".replaced";

        /// <summary>The folders whose files belong to the project.</summary>
        internal static readonly string[] Roots = { "Assets", "Packages", "ProjectSettings" };

        // What Place makes out of Path.GetRandomFileName.
        private static readonly Regex StagedName = new Regex(@"^\.[a-z0-9]{8}\.[a-z0-9]{3}\.tmp$", RegexOptions.CultureInvariant);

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

        private StringComparer Comparer => _comparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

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

        /// <summary>One of the reported files or folders differs from what it was before the command, or cannot be read.</summary>
        /// <exception cref="IOException">The list cannot be read.</exception>
        public bool HasChanged(string requestId)
        {
            lock (_gate)
            {
                return ReadManifest(requestId).Any(change =>
                {
                    var full = FullPath(change.Path);
                    return TryGetState(full) != (change.Existed ? change.Hash : FileChange.Absent)
                           || (change.HasMeta && TryGetState(full + MetaExtension) != change.MetaHash);
                });
            }
        }

        /// <summary>
        /// What the command has done to the files and folders that it reported, judged by what they are now. Whatever is as it was
        /// before the command is left out: a copy is made before a change, and the change may not have happened.
        /// </summary>
        /// <returns>
        /// The path relative to the project, what became of it (<c>created</c>, <c>changed</c> or <c>deleted</c>), and whether it is a folder.
        /// The files that Unity creates by itself, the .meta files, are not among them.
        /// </returns>
        /// <exception cref="IOException">The list cannot be read.</exception>
        public IReadOnlyList<(string Path, string Change, bool IsFolder)> DescribeChanges(string requestId)
        {
            lock (_gate)
            {
                var result = new List<(string Path, string Change, bool IsFolder)>();
                foreach (var change in ReadManifest(requestId))
                {
                    var now = TryGetState(FullPath(change.Path));
                    var before = change.Existed ? change.Hash : FileChange.Absent;
                    if (now == null || now == before)
                    {
                        continue;
                    }

                    var folder = now == FileChange.Folder || (now == FileChange.Absent && change.WasFolder);
                    var kind = !change.Existed ? "created" : now == FileChange.Absent ? "deleted" : "changed";
                    result.Add((change.Path, kind, folder));
                }

                return result;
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
            var seen = new HashSet<string>(Comparer);
            var created = new HashSet<string>(Comparer);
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
        /// replacement is in place, and a moved file stays in its new place until it is back in the old one. Main thread only. The caller refreshes the AssetDatabase, also after a failure.
        /// </summary>
        /// <param name="replaced">
        /// When given, what was changed after the command, or is marked to be kept, is copied before it is replaced, and the copies are
        /// added here, also when other files fail. They stay until the journal forgets the command.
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
                // What was there comes back first. The rest goes in reverse: a file created in a new folder before the folder.
                foreach (var i in Enumerable.Range(0, changes.Count).Reverse().OrderBy(i => changes[i].Existed ? 0 : 1))
                {
                    if (failures.ContainsKey(i))
                    {
                        continue;
                    }

                    if (failures.Count > 0 && FindLostOriginal(changes, i, failures) is { } original)
                    {
                        failures.Add(i, $"it stays, because it has the content of {original}, which is not restored");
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

                // Also when some files failed: the ones that are back must not be overwritten from the old memory of the editor.
                SettingsMemory.Reload(_projectRoot, restored);
                PackagesMemory.Resolve(_projectRoot, restored);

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

        // The list is written once: a folder may hold thousands of files.
        private void Report(string requestId, string path, IEnumerable<string> paths, bool copy)
        {
            var added = new List<FileChange>();
            lock (_gate)
            {
                var changes = ReadManifest(requestId);
                var known = new HashSet<string>(changes.Select(c => c.Path), Comparer);
                foreach (var relative in paths)
                {
                    // The first report holds the state before the command, and that is the one to return to.
                    if (known.Add(relative))
                    {
                        var change = copy ? Copy(requestId, changes.Count, relative) : new FileChange { Path = relative };
                        changes.Add(change);
                        added.Add(change);
                    }
                }

                if (added.Count == 0)
                {
                    return;
                }

                Directory.CreateDirectory(DirectoryOf(requestId));
                WriteManifest(requestId, changes);
            }

            var existed = added.Count(c => c.Existed);
            BridgeLog.Trace($"Request {requestId}: {path}: "
                            + (added.Count == 1
                                ? $"{(existed == 1 ? "copied before a change" : "noted as new")}."
                                : $"{existed} files and folders are copied before a change, {added.Count - existed} are noted as new."));
        }

        private void MarkKept(string requestId, string relative)
        {
            lock (_gate)
            {
                var changes = ReadManifest(requestId);
                var change = changes.FirstOrDefault(c => string.Equals(c.Path, relative, _comparison))
                             ?? throw new InvalidOperationException($"'{relative}' is not reported: call Backup or RegisterCreated first.");
                change.KeepOnUndo = true;
                WriteManifest(requestId, changes);
            }
        }

        // Needs the lock. Without a file or folder the change says that there was none.
        private FileChange Copy(string requestId, int index, string relative)
        {
            var change = new FileChange { Path = relative };
            var full = FullPath(relative);
            var isFolder = Directory.Exists(full);
            if (!isFolder && !File.Exists(full))
            {
                return change;
            }

            Directory.CreateDirectory(DirectoryOf(requestId));
            change.Existed = true;
            change.Hash = isFolder ? FileChange.Folder : CopyFile(full, CopyPath(requestId, index, false));
            if (File.Exists(full + MetaExtension))
            {
                change.MetaHash = CopyFile(full + MetaExtension, CopyPath(requestId, index, true));
                change.HasMeta = true;
            }

            return change;
        }

        private static string CopyFile(string path, string copy)
        {
            File.Copy(path, copy, true);
            return HashOf(copy);
        }

        private IEnumerable<string> WithContents(string relative)
        {
            return Contents(FullPath(relative)).Select(rest => relative + rest);
        }

        // Nothing, for the path itself, and for a folder what follows its path for everything below it, such as "/Sub/a.txt",
        // a folder before what is in it. A .meta file goes with its owner.
        private IEnumerable<string> Contents(string full)
        {
            yield return "";
            if (!Directory.Exists(full))
            {
                yield break;
            }

            var names = Directory.GetFileSystemEntries(full).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToList();
            var known = new HashSet<string>(names, Comparer);
            foreach (var name in names)
            {
                if (name.EndsWith(MetaExtension, StringComparison.OrdinalIgnoreCase)
                    && known.Contains(name.Substring(0, name.Length - MetaExtension.Length)))
                {
                    continue;
                }

                foreach (var rest in Contents(Path.Combine(full, name)))
                {
                    yield return "/" + name + rest;
                }
            }
        }

        // The file that was there before the command, is not restored and has the same content as this new one: the command
        // has probably moved it, and the new one may be all that is left of it. Null when there is none.
        private string? FindLostOriginal(List<FileChange> changes, int index, IDictionary<int, string> failures)
        {
            if (changes[index].Existed || !failures.Keys.Any(f => changes[f].Existed && !changes[f].WasFolder))
            {
                return null;
            }

            var state = TryGetState(FullPath(changes[index].Path));
            return failures.Keys.Where(f => changes[f].Existed && !changes[f].WasFolder && changes[f].Hash == state)
                .Select(f => changes[f].Path).FirstOrDefault();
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
                return (change.WasFolder ? null : Check(false, change.Hash)) ?? (change.HasMeta ? Check(true, change.MetaHash) : null);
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

        // Needs the lock. Copies the work of others in the file that is about to be lost.
        private List<ReplacedFile> KeepLaterChanges(string requestId, int index, FileChange change)
        {
            var kept = new List<ReplacedFile>();
            Keep(false, change.KeepOnUndo ? null : change.After, change.Existed ? change.Hash : FileChange.Absent);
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

        /// <summary>A copy on its way to its place, see <see cref="Place"/>. One that is left there was cut off by a crash.</summary>
        internal static bool IsStaged(string name)
        {
            return StagedName.IsMatch(name);
        }

        /// <summary>
        /// Writes the copy over the target. The target is either as it was or complete, also when the disk is full. An equal file is not
        /// touched at all: a new time of writing is enough for Unity to ask about an open scene.
        /// </summary>
        /// <param name="hash">What the copy must contain, see <see cref="HashOf"/>; null when it is not known.</param>
        /// <exception cref="IOException">The target is as it was.</exception>
        internal static void Place(string copy, string target, string? hash = null)
        {
            if (hash == null && SameContent(copy, target))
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
                if (hash != null && HashOf(staged) != hash)
                {
                    throw new IOException("its copy in the store is damaged");
                }

                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        if (File.Exists(target))
                        {
                            File.Replace(staged, target, null);
                        }
                        else
                        {
                            File.Move(staged, target);
                        }

                        return;
                    }
                    catch (IOException e) when (attempt < PlaceAttempts && File.Exists(staged))
                    {
                        // A virus scanner or an indexer reads what has just been written, and lets go of it soon.
                        BridgeLog.Trace($"{target} is in use and is replaced later, attempt {attempt}: {e.Message}");
                        Thread.Sleep(PlaceRetryMs);
                    }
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

        /// <summary>SHA-256 of the content.</summary>
        internal static string HashOf(string path)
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
                if (change.WasFolder)
                {
                    Directory.CreateDirectory(full);
                }
                else
                {
                    Place(CopyPath(requestId, index, false), full);
                }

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
            FileSwap.Put(temporary, path);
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
                var relative = _owner.Normalize(path);
                _owner.Report(_requestId, relative, _owner.WithContents(relative), true);
            }

            public void RegisterCreated(string path)
            {
                var relative = _owner.Normalize(path);
                _owner.Report(_requestId, relative, new[] { relative }, false);
            }

            public void RegisterCopy(string source, string destination)
            {
                var to = _owner.Normalize(destination);
                _owner.Report(_requestId, to, _owner.Contents(Path.Combine(_owner._projectRoot, source)).Select(rest => to + rest), false);
            }

            public void KeepOnUndo(string path)
            {
                _owner.MarkKept(_requestId, _owner.Normalize(path));
            }
        }
    }
}
