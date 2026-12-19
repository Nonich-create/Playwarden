#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Editor.Journal;

namespace UnityAiBridge.Editor.History
{
    /// <summary>
    /// The files of checkpoints: a list <c>&lt;id&gt;.json</c> for each and the contents in <c>blobs</c>, every content once, under the name of
    /// its hash. Knows nothing of Unity: scenes, unsaved work and imports are the business of <see cref="CheckpointService"/>.
    /// One call at a time.
    /// </summary>
    /// <remarks>
    /// Files are read and written in pieces, never as a whole, and by a few background threads, while the caller waits: nobody can change
    /// the project in the editor meanwhile. Version control folders, the contents of links and what an operating system leaves in folders are
    /// neither copied nor touched by a restore.
    /// </remarks>
    internal sealed class CheckpointStore
    {
        public const int MaxKept = 20;

        private const string StateName = "restore.json";
        private const string TemporaryExtension = ".tmp";

        // Left free on the disk, for the editor itself.
        private const long SpareBytes = 200L * 1024 * 1024;
        private const int Workers = 4;
        private const int BufferBytes = 256 * 1024;
        private const int TickMs = 100;
        private const int MaxListed = 5;

        // A virus scanner or an indexer may hold a file for a moment, and an IDE may be writing it.
        private const int Attempts = 6;
        private const int PauseMs = 50;

        // A file written so shortly before the copying may be written again within the resolution of the clock of the disk.
        private static readonly long FreshTicks = TimeSpan.FromSeconds(3).Ticks;

        private static readonly bool IsWindows = Path.DirectorySeparatorChar == '\\';

        private static readonly Regex IdPattern = new Regex(@"^\d{8}-\d{6}-[0-9a-f]{4}$", RegexOptions.CultureInvariant);

        private static readonly HashSet<string> Ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", ".hg", ".svn", ".bzr", ".plastic", ".DS_Store", "Thumbs.db", "desktop.ini"
        };

        private readonly string _projectRoot;
        private readonly string _directory;
        private readonly string _blobs;
        private readonly Func<IReadOnlyList<string>> _excluded;
        private readonly Func<string, long?> _freeBytes;
        private readonly object _gate = new object();

        /// <param name="projectRoot">The folder with Assets.</param>
        /// <param name="directory">Where the checkpoints are kept. Created with the first one.</param>
        /// <param name="excluded">Folders relative to the project that are neither copied nor touched.</param>
        /// <param name="freeBytes">The free space of the disk that a folder is on; null when it cannot be told.</param>
        public CheckpointStore(
            string projectRoot, string directory, Func<IReadOnlyList<string>>? excluded = null, Func<string, long?>? freeBytes = null)
        {
            _projectRoot = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            _directory = directory;
            _blobs = Path.Combine(directory, "blobs");
            _excluded = excluded ?? (() => Array.Empty<string>());
            _freeBytes = freeBytes ?? FreeBytesOf;
        }

        /// <summary>Called with the path before each change of the project. Tests make a restore fail with it.</summary>
        internal Action<string>? Changing { get; set; }

        /// <summary>Called with the path before a restored file is written through to the disk, on any thread. Set only by tests.</summary>
        internal Action<string>? Flushing { get; set; }

        /// <summary>Another one whenever the list of checkpoints or the note about a restore has changed. Main thread.</summary>
        public int Version { get; private set; }

        private string StatePath => Path.Combine(_directory, StateName);

        // ----- the list of checkpoints -----

        /// <summary>The checkpoints, the newest first, without their files.</summary>
        /// <param name="damaged">The ids of those that cannot be read.</param>
        public List<CheckpointInfo> List(out List<string> damaged)
        {
            damaged = new List<string>();
            var result = new List<CheckpointInfo>();
            foreach (var id in Ids())
            {
                try
                {
                    result.Add(ReadInfo(id));
                }
                catch (Exception e) when (IsUnreadable(e))
                {
                    BridgeLog.Trace($"Checkpoint {PathOf(id)} cannot be read: {e.Message}");
                    damaged.Add(id);
                }
            }

            return result.OrderByDescending(c => c.Number).ToList();
        }

        public bool Exists(string id)
        {
            return IdPattern.IsMatch(id) && File.Exists(PathOf(id));
        }

        /// <summary>Whether the checkpoint can be restored: its list is readable and every content is as it was. Reads all of them.</summary>
        /// <exception cref="OperationCanceledException">Nobody wants to know any more.</exception>
        public bool IsSound(string id, Action<float, string>? progress, CancellationToken token)
        {
            if (!Exists(id))
            {
                return false;
            }

            Checkpoint checkpoint;
            try
            {
                checkpoint = Read(id);
            }
            catch (IOException e)
            {
                BridgeLog.Trace(e.Message);
                return false;
            }

            var damaged = 0;
            ForEach(
                checkpoint.Files.GroupBy(f => f.Hash).Select(g => g.First()).ToList(),
                (file, stop) =>
                {
                    stop.ThrowIfCancellationRequested();
                    if (!IsIntact(file))
                    {
                        Interlocked.Increment(ref damaged);
                    }
                },
                () => progress?.Invoke(0, "Checking the automatic checkpoint of the unfinished restore."),
                token);
            return damaged == 0;
        }

        /// <exception cref="IOException">It cannot be read.</exception>
        public Checkpoint Read(string id)
        {
            try
            {
                return JournalJson.Read<Checkpoint>(File.ReadAllText(PathOf(id), Encoding.UTF8)) ?? throw new JsonSerializationException("The file is empty.");
            }
            catch (Exception e) when (IsUnreadable(e))
            {
                throw new IOException($"The list of files {PathOf(id)} cannot be read: {e.Message}", e);
            }
        }

        /// <summary>What the contents of all checkpoints take on the disk.</summary>
        public long StoredBytes()
        {
            return Directory.Exists(_blobs) ? new DirectoryInfo(_blobs).EnumerateFiles().Sum(f => f.Length) : 0;
        }

        /// <summary>Copies the files of the project. A checkpoint is there as a whole or not at all.</summary>
        /// <param name="checkpoint">Its name and origin; the rest is filled in here. It is on the disk itself, not only in a cache, when this returns.</param>
        /// <param name="progress">Called on this thread.</param>
        /// <returns>How many bytes it has added to the store.</returns>
        /// <exception cref="IOException">There is no space, or a file cannot be read. No checkpoint was made.</exception>
        /// <exception cref="OperationCanceledException">No checkpoint was made.</exception>
        public long Create(Checkpoint checkpoint, Action<float, string>? progress, CancellationToken token)
        {
            Directory.CreateDirectory(_blobs);
            checkpoint.Created = DateTime.UtcNow;
            var infos = List(out _);
            checkpoint.Number = infos.Count == 0 ? 1 : infos.Max(c => c.Number) + 1;
            checkpoint.Id = NewId(checkpoint.Created);

            progress?.Invoke(0, "Looking through the files of the project.");
            checkpoint.Excluded = _excluded().ToList();
            var found = new List<CheckpointFile>();
            try
            {
                Scan(checkpoint, found, null, token);
            }
            catch (UnauthorizedAccessException e)
            {
                throw new IOException(e.Message, e);
            }

            var known = ReadNewest(infos);
            var unread = found.Where(f => !TakeKnown(f, known)).ToList();
            var bytes = unread.Sum(f => f.Size);
            RequireSpace(_directory, bytes, "a copy of the files that have changed since the last checkpoint");

            var added = new ConcurrentBag<CheckpointFile>();
            try
            {
                long done = 0;
                ForEach(
                    unread,
                    (file, stop) =>
                    {
                        var size = file.Size;
                        Store(file, added, stop);
                        Interlocked.Add(ref done, size);
                    },
                    () => progress?.Invoke(
                        bytes == 0 ? 0 : Math.Min(1, (float)Interlocked.Read(ref done) / bytes),
                        $"Copying changed files: {Megabytes(Interlocked.Read(ref done))} of {Megabytes(bytes)} MB."),
                    token);

                checkpoint.Files = found;
                checkpoint.FileCount = found.Count;
                checkpoint.Bytes = found.Sum(f => f.Size);
                WriteJson(PathOf(checkpoint.Id), checkpoint);
            }
            catch
            {
                // Nobody refers to them. What is left all the same goes with the next clean-up.
                foreach (var file in added)
                {
                    TryDelete(BlobPath(file.Hash));
                }

                throw;
            }

            Version++;

            BridgeLog.Trace($"Checkpoint {checkpoint.Id} '{checkpoint.Name}'{(checkpoint.Automatic ? " (automatic)" : "")}: {checkpoint.FileCount} files, "
                            + $"{checkpoint.Bytes} bytes; {unread.Count} files were read, {added.Sum(f => f.Size)} bytes are new in the store.");
            return added.Sum(f => f.Size);
        }

        /// <summary>Forgets the checkpoint and the contents that no other one has.</summary>
        /// <returns>How many bytes are free now.</returns>
        /// <exception cref="IOException">It was not deleted.</exception>
        public long Delete(string id)
        {
            try
            {
                File.Delete(PathOf(id));
            }
            catch (UnauthorizedAccessException e)
            {
                throw new IOException(e.Message, e);
            }

            Version++;
            var freed = RemoveUnused();
            BridgeLog.Trace($"Checkpoint {id} is deleted, {freed} bytes are freed.");
            return freed;
        }

        /// <summary>Deletes the oldest checkpoints when there are more than <see cref="MaxKept"/>.</summary>
        /// <param name="keep">Checkpoints that must stay, however old they are.</param>
        /// <returns>The deleted ones.</returns>
        public List<CheckpointInfo> Prune(ICollection<string> keep)
        {
            var infos = List(out _);
            var removed = new List<CheckpointInfo>();
            foreach (var info in Enumerable.Reverse(infos).Where(c => !keep.Contains(c.Id)).Take(Math.Max(0, infos.Count - MaxKept)))
            {
                if (TryDelete(PathOf(info.Id)))
                {
                    removed.Add(info);
                }
            }

            if (removed.Count > 0)
            {
                Version++;
                var freed = RemoveUnused();
                BridgeLog.Trace($"Old checkpoints are deleted, {freed} bytes are freed: {string.Join(", ", removed.Select(c => c.Id))}.");
            }

            return removed;
        }

        // ----- a restore -----

        /// <param name="from">What the project is now.</param>
        /// <param name="to">What it has to become.</param>
        public static RestorePlan Compare(Checkpoint from, Checkpoint to)
        {
            // What the old checkpoint did not look into may have been there already. The bridge is not touched wherever it is.
            var unknown = to.Links.Concat(to.Excluded).Concat(from.Excluded).ToList();
            var plan = new RestorePlan();
            foreach (var file in from.Files)
            {
                plan.Present[file.Path] = file;
            }

            // The case of letters counts on every system: a file that was renamed only in its case gets its old name back.
            var wanted = new HashSet<string>(to.Files.Select(f => f.Path), StringComparer.Ordinal);
            plan.Delete.AddRange(from.Files.Where(f => !wanted.Contains(f.Path) && !IsInside(f.Path, unknown)));
            plan.Write.AddRange(to.Files.Where(
                f => !(plan.Present.TryGetValue(f.Path, out var present) && present.Hash == f.Hash) && !IsInside(f.Path, from.Excluded)));

            var folders = new HashSet<string>(from.Folders, StringComparer.Ordinal);
            var wantedFolders = new HashSet<string>(to.Folders, StringComparer.Ordinal);
            plan.CreateFolders.AddRange(to.Folders.Where(f => !folders.Contains(f) && !IsInside(f, from.Excluded)).OrderBy(f => f, StringComparer.Ordinal));
            plan.DeleteFolders.AddRange(
                from.Folders.Where(f => !wantedFolders.Contains(f) && !IsInside(f, unknown)).OrderByDescending(f => f, StringComparer.Ordinal));
            return plan;
        }

        /// <summary>The path is one of these or is below one of them.</summary>
        public static bool IsInside(string path, IEnumerable<string> folders)
        {
            return folders.Any(
                f => path.StartsWith(f, StringComparison.OrdinalIgnoreCase) && (path.Length == f.Length || path[f.Length] == '/'));
        }

        /// <summary>
        /// Finds out whether the plan can be carried out and taken back, before the first change: the copies of the files to come are read, and
        /// also those of the files that will be replaced or deleted. A bad one of the latter is made again, because the file is still there.
        /// </summary>
        /// <exception cref="IOException">A copy is damaged, there is no space, or a file cannot be replaced.</exception>
        public void Check(RestorePlan plan, Action<float, string>? progress, CancellationToken token)
        {
            var wanted = plan.Write.GroupBy(f => f.Hash).Select(g => g.First()).ToList();
            var lost = plan.Delete.Concat(plan.Write.Where(f => plan.Present.ContainsKey(f.Path)).Select(f => plan.Present[f.Path]))
                .GroupBy(f => f.Hash).Select(g => g.First()).ToList();
            var damaged = new ConcurrentBag<string>();
            var noWayBack = new ConcurrentBag<string>();
            var checkedCount = 0;
            Verify(wanted, (file, stop) =>
            {
                if (!IsIntact(file))
                {
                    damaged.Add(file.Path);
                }
            });
            if (damaged.Count > 0)
            {
                throw new IOException($"the copies of these files are missing or damaged: {Shorten(damaged.OrderBy(p => p, StringComparer.Ordinal).ToList())}");
            }

            Verify(lost, (file, stop) =>
            {
                if (!IsIntact(file) && !TryStoreAgain(file, stop))
                {
                    noWayBack.Add(file.Path);
                }
            });
            if (noWayBack.Count > 0)
            {
                throw new IOException(
                    "the automatic checkpoint has no good copy of these files, which would be replaced or deleted, so there would be no way back: "
                    + Shorten(noWayBack.OrderBy(p => p, StringComparer.Ordinal).ToList()));
            }

            var redirected = FindRedirected(plan.Write);
            if (redirected != null)
            {
                throw new IOException(
                    $"{redirected} belongs to a package that is now installed from another place, and Unity would write it there; the package has to be removed first");
            }

            // The old file stays until the new one is complete.
            RequireSpace(_projectRoot, plan.Write.Sum(f => f.Size), "the restored files");

            var locked = plan.Write.Where(f => plan.Present.ContainsKey(f.Path)).Concat(plan.Delete)
                .Select(f => (f.Path, Problem: FindLock(FullPath(f.Path)))).Where(f => f.Problem != null).ToList();
            if (locked.Count > 0)
            {
                throw new IOException(
                    $"{(locked.Count == 1 ? "this file" : "these files")} cannot be replaced: {Shorten(locked.Select(f => $"{f.Path} ({f.Problem})").ToList())}");
            }

            void Verify(List<CheckpointFile> files, Action<CheckpointFile, CancellationToken> check)
            {
                ForEach(
                    files,
                    (file, stop) =>
                    {
                        stop.ThrowIfCancellationRequested();
                        check(file, stop);
                        Interlocked.Increment(ref checkedCount);
                    },
                    () => progress?.Invoke(0, $"Checking the copies: {Volatile.Read(ref checkedCount)} files."),
                    token);
            }
        }

        /// <summary>
        /// Replaces, deletes and creates the files of the plan. If a step fails, the steps before it are taken back. A file that another
        /// program has changed since the plan was made is not replaced: nobody has a copy of it.
        /// </summary>
        /// <returns>Folders that had to go and stay, because something is in them that is not in any checkpoint.</returns>
        /// <exception cref="IOException">The project is as it was before.</exception>
        /// <exception cref="HalfRestoredException">Some files are changed, and some are not.</exception>
        public List<string> Apply(RestorePlan plan, Action<float, string>? progress)
        {
            var left = new List<string>();
            var back = new Stack<(string Path, Action Action)>();
            var total = plan.Delete.Count + plan.Write.Count;
            var done = 0;
            var current = "";
            try
            {
                // Deletions first: a file may have become a folder, and the other way round.
                foreach (var file in plan.Delete)
                {
                    Begin(file.Path);
                    var full = FullPath(file.Path);
                    DeleteFile(full);
                    back.Push((file.Path, () => Put(file, full)));
                }

                foreach (var folder in plan.DeleteFolders)
                {
                    current = folder;
                    if (TryDeleteFolder(FullPath(folder)))
                    {
                        back.Push((folder, () => Directory.CreateDirectory(FullPath(folder))));
                    }
                    else
                    {
                        left.Add(folder);
                    }
                }

                foreach (var folder in plan.CreateFolders)
                {
                    current = folder;
                    Directory.CreateDirectory(FullPath(folder));
                    back.Push((folder, () => TryDeleteFolder(FullPath(folder))));
                }

                foreach (var file in plan.Write)
                {
                    Begin(file.Path);
                    var full = FullPath(file.Path);
                    Put(file, full);
                    back.Push((file.Path, plan.Present.TryGetValue(file.Path, out var present)
                        ? () => Put(present, full)
                        : (Action)(() => DeleteFile(full))));
                }
            }
            catch (Exception e)
            {
                // Whatever it is: the project must not stay a mixture.
                var reason = $"{current}: {Describe(e)}";
                BridgeLog.Trace($"A restore failed at {reason}. {back.Count} changes are taken back.");
                var stuck = new List<string>();
                while (back.Count > 0)
                {
                    var (path, action) = back.Pop();
                    try
                    {
                        action();
                    }
                    catch (Exception failure)
                    {
                        stuck.Add($"{path} ({Describe(failure)})");
                    }
                }

                throw stuck.Count == 0
                    ? new IOException(reason, e)
                    : (Exception)new HalfRestoredException($"{reason}. These files could not be put back after that: {Shorten(stuck)}", e);
            }

            return left;

            void Begin(string path)
            {
                current = path;
                if (done++ % 100 == 0)
                {
                    progress?.Invoke((float)done / total, $"Restoring files: {done} of {total}.");
                }

                Changing?.Invoke(path);
                RequireAsPlanned(plan, path);
            }
        }

        /// <summary>
        /// Writes the restored files through to the disk itself. Until then they may be only in a cache, and a loss of power would take them, whatever a
        /// note says. All at once at the end, because that is cheaper than one after the other.
        /// </summary>
        /// <returns>False when a file could not be written through. The files are in their places all the same.</returns>
        public bool Flush(RestorePlan plan, Action<float, string>? progress)
        {
            var done = 0;
            try
            {
                ForEach(
                    plan.Write,
                    (file, _) =>
                    {
                        Flushing?.Invoke(file.Path);
                        FlushFile(FullPath(file.Path));
                        Interlocked.Increment(ref done);
                    },
                    () => progress?.Invoke(1, $"Writing the files to the disk: {Volatile.Read(ref done)} of {plan.Write.Count}."),
                    CancellationToken.None);
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                BridgeLog.Trace($"The restored files are not all written through to the disk: {e.Message}");
                return false;
            }
        }

        private static void FlushFile(string full)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    using (var stream = new FileStream(full, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 1))
                    {
                        stream.Flush(true);
                        return;
                    }
                }
                catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException) && attempt < Attempts)
                {
                    Thread.Sleep(PauseMs);
                }
            }
        }

        /// <summary>What is left of copies that a stopped editor did not finish.</summary>
        public void RemoveLeftovers()
        {
            var leftovers = new List<string>();
            try
            {
                Scan(new Checkpoint(), new List<CheckpointFile>(), leftovers, CancellationToken.None);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                BridgeLog.Trace($"The project is not searched for unfinished copies: {e.Message}");
            }

            leftovers.ForEach(p => TryDelete(FullPath(p)));
        }

        /// <summary>The restore that was begun and is not finished; null when there is none.</summary>
        public RestoreState? ReadState()
        {
            try
            {
                return File.Exists(StatePath) ? JournalJson.Read<RestoreState>(File.ReadAllText(StatePath, Encoding.UTF8)) : null;
            }
            catch (Exception e) when (IsUnreadable(e))
            {
                BridgeLog.Error($"The state of the last restore of a checkpoint, {StatePath}, cannot be read.", e);
                return null;
            }
        }

        /// <exception cref="IOException">It is not written.</exception>
        public void WriteState(RestoreState state)
        {
            WriteJson(StatePath, state);
            Version++;
        }

        /// <summary>The restore is finished.</summary>
        /// <returns>False when the file is still there: the bridge would go on to tell about an unfinished restore.</returns>
        public bool ClearState()
        {
            if (!File.Exists(StatePath))
            {
                return true;
            }

            try
            {
                DeleteFile(StatePath);
                Version++;
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                BridgeLog.Error($"The note about a restore, {StatePath}, is not deleted.", e);
                return false;
            }
        }

        // ----- files of the project -----

        private void Scan(Checkpoint into, List<CheckpointFile> files, List<string>? leftovers, CancellationToken token)
        {
            foreach (var root in FileBackupService.Roots)
            {
                var info = new DirectoryInfo(FullPath(root));
                if (!info.Exists)
                {
                    continue;
                }

                if (IsLink(info))
                {
                    throw new IOException($"the folder {root} is a link to another place, perhaps to another project, whose files must not be changed from here");
                }

                Scan(info, root);
            }

            void Scan(DirectoryInfo folder, string path)
            {
                token.ThrowIfCancellationRequested();
                foreach (var entry in folder.GetFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal))
                {
                    var name = path + "/" + entry.Name;
                    if (Ignored.Contains(entry.Name) || into.Excluded.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (IsLink(entry))
                    {
                        into.Links.Add(name);
                    }
                    else if (entry is DirectoryInfo inner)
                    {
                        into.Folders.Add(name);
                        Scan(inner, name);
                    }
                    else if (FileBackupService.IsStaged(entry.Name))
                    {
                        leftovers?.Add(name);
                    }
                    else
                    {
                        var file = (FileInfo)entry;
                        files.Add(new CheckpointFile { Path = name, Size = file.Length, Time = file.LastWriteTimeUtc.Ticks });
                    }
                }
            }
        }

        private static bool IsLink(FileSystemInfo entry)
        {
            return (entry.Attributes & FileAttributes.ReparsePoint) != 0;
        }

        private void RequireAsPlanned(RestorePlan plan, string path)
        {
            var now = new FileInfo(FullPath(path));
            var same = plan.Present.TryGetValue(path, out var present)
                ? now.Exists && now.Length == present.Size && now.LastWriteTimeUtc.Ticks == present.Time
                : !now.Exists;
            if (!same)
            {
                throw new IOException("another program has changed the file while the checkpoint was being restored");
            }
        }

        // Null when the file can be replaced.
        private static string? FindLock(string full)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if ((File.GetAttributes(full) & FileAttributes.ReadOnly) != 0)
                    {
                        return "it is read-only, version control may have locked it";
                    }

                    using (new FileStream(full, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
                    {
                        return null;
                    }
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    if (attempt >= Attempts)
                    {
                        return "it is in use or protected: " + e.Message;
                    }

                    Thread.Sleep(PauseMs);
                }
            }
        }

        private static void DeleteFile(string full)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Delete(full);
                    return;
                }
                catch (Exception e) when (attempt < Attempts && (e is IOException || e is UnauthorizedAccessException))
                {
                    Thread.Sleep(PauseMs);
                }
            }
        }

        // False when it is not empty or is in use: an empty folder that stays does no harm.
        private static bool TryDeleteFolder(string full)
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(full).Any())
                {
                    return false;
                }

                Directory.Delete(full);
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                BridgeLog.Trace($"The folder {full} is not deleted: {e.Message}");
                return false;
            }
        }

        // ----- the store -----

        private IEnumerable<string> Ids()
        {
            return Directory.Exists(_directory)
                ? Directory.GetFiles(_directory, "*.json").Select(Path.GetFileNameWithoutExtension).Where(id => IdPattern.IsMatch(id)).ToList()
                : new List<string>();
        }

        private string NewId(DateTime now)
        {
            while (true)
            {
                var id = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 4);
                if (!File.Exists(PathOf(id)))
                {
                    return id;
                }
            }
        }

        // The list of files may take megabytes, and the description is before it.
        private CheckpointInfo ReadInfo(string id)
        {
            using (var text = new StreamReader(PathOf(id), Encoding.UTF8))
            using (var json = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None })
            {
                var head = new JObject();
                if (!json.Read() || json.TokenType != JsonToken.StartObject)
                {
                    throw new JsonReaderException("It is not a JSON object.");
                }

                while (json.Read() && json.TokenType == JsonToken.PropertyName)
                {
                    var name = (string)json.Value!;
                    if (name == "folders" || name == "files")
                    {
                        break;
                    }

                    json.Read();
                    head[name] = JToken.ReadFrom(json);
                }

                return JournalJson.Read<CheckpointInfo>(head.ToString(Formatting.None))!;
            }
        }

        private (Dictionary<string, CheckpointFile> Files, long Until) ReadNewest(List<CheckpointInfo> newestFirst)
        {
            foreach (var info in newestFirst)
            {
                try
                {
                    return (Read(info.Id).Files.ToDictionary(f => f.Path, StringComparer.Ordinal), info.Created.Ticks - FreshTicks);
                }
                catch (Exception e) when (e is IOException || e is ArgumentException)
                {
                    BridgeLog.Trace($"Checkpoint {info.Id} is not compared with the project: {e.Message}");
                }
            }

            return (new Dictionary<string, CheckpointFile>(), 0);
        }

        private bool TakeKnown(CheckpointFile file, (Dictionary<string, CheckpointFile> Files, long Until) known)
        {
            if (!known.Files.TryGetValue(file.Path, out var old) || old.Size != file.Size || old.Time != file.Time || file.Time >= known.Until
                || !IsStored(old))
            {
                return false;
            }

            file.Hash = old.Hash;
            return true;
        }

        // Fills in what the file was when it was copied.
        private void Store(CheckpointFile file, ConcurrentBag<CheckpointFile> added, CancellationToken token)
        {
            var full = FullPath(file.Path);
            for (var attempt = 1; ; attempt++)
            {
                var temporary = Path.Combine(_blobs, Guid.NewGuid().ToString("N") + TemporaryExtension);
                try
                {
                    var before = new FileInfo(full);
                    var (size, time) = (before.Length, before.LastWriteTimeUtc.Ticks);
                    var hash = CopyAndHash(full, temporary, token, out var copied);
                    var after = new FileInfo(full);
                    if (copied != size || after.Length != size || after.LastWriteTimeUtc.Ticks != time)
                    {
                        throw new IOException("another program is writing it");
                    }

                    (file.Hash, file.Size, file.Time) = (hash, size, time);
                    Keep(temporary, file, added);
                    return;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    if (attempt >= Attempts)
                    {
                        throw new IOException($"{file.Path} cannot be copied: {e.Message}", e);
                    }

                    Thread.Sleep(PauseMs);
                }
                finally
                {
                    TryDelete(temporary);
                }
            }
        }

        // The copy is on the disk itself when this returns: the list of a checkpoint must never name a content that a loss of power takes away,
        // and the next checkpoints rely on it without reading it again.
        private static string CopyAndHash(string source, string target, CancellationToken token, out long copied)
        {
            copied = 0;
            using (var sha = SHA256.Create())
            using (var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1))
            using (var to = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1))
            {
                var buffer = new byte[(int)Math.Max(1, Math.Min(BufferBytes, from.Length + 1))];
                for (int read; (read = from.Read(buffer, 0, buffer.Length)) > 0; copied += read)
                {
                    token.ThrowIfCancellationRequested();
                    sha.TransformBlock(buffer, 0, read, null, 0);
                    to.Write(buffer, 0, read);
                }

                sha.TransformFinalBlock(buffer, 0, 0);
                to.Flush(true);
                return BitConverter.ToString(sha.Hash).Replace("-", "");
            }
        }

        // The fresh copy is dropped only for one whose content has been read and is right.
        private void Keep(string temporary, CheckpointFile file, ConcurrentBag<CheckpointFile> added)
        {
            // Outside of the lock, so that the threads do not wait for each other.
            if (IsIntact(file))
            {
                return;
            }

            lock (_gate)
            {
                // Another thread may have stored the same content meanwhile.
                if (IsIntact(file))
                {
                    return;
                }

                var blob = BlobPath(file.Hash);
                if (File.Exists(blob))
                {
                    BridgeLog.Trace($"The damaged copy {blob} of {file.Path} is replaced by a good one.");
                    File.Delete(blob);
                    File.Move(temporary, blob);
                    return;
                }

                File.Move(temporary, blob);
                added.Add(file);
            }
        }

        // The content itself, not only its length.
        private bool IsIntact(CheckpointFile file)
        {
            try
            {
                return IsStored(file) && FileBackupService.HashOf(BlobPath(file.Hash)) == file.Hash;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                BridgeLog.Trace($"The copy {file.Hash} of {file.Path} cannot be read: {e.Message}");
                return false;
            }
        }

        // Only when the file of the project still has the content that the copy should have.
        private bool TryStoreAgain(CheckpointFile file, CancellationToken token)
        {
            var now = new CheckpointFile { Path = file.Path };
            try
            {
                Store(now, new ConcurrentBag<CheckpointFile>(), token);
            }
            catch (IOException e)
            {
                BridgeLog.Trace($"The copy {file.Hash} is damaged and cannot be made again: {e.Message}");
                return false;
            }

            return now.Hash == file.Hash;
        }

        // Never leaves a damaged copy in the project: the file is then not written, and the caller is told.
        private void Put(CheckpointFile file, string full)
        {
            var now = new FileInfo(full);
            if (!now.Exists || now.Length != file.Size || FileBackupService.HashOf(full) != file.Hash)
            {
                FileBackupService.Place(BlobPath(file.Hash), full, file.Hash);
            }
        }

        /// <summary>The text of a file in a checkpoint.</summary>
        /// <exception cref="IOException">The copy is missing or damaged.</exception>
        public string ReadText(CheckpointFile file)
        {
            return IsIntact(file)
                ? File.ReadAllText(BlobPath(file.Hash), Encoding.UTF8)
                : throw new IOException($"the copies of these files are missing or damaged: {file.Path}");
        }

        /// <summary>Stores a content that is in no file of the project. It goes with the next clean-up.</summary>
        /// <returns>The path with the new content.</returns>
        /// <exception cref="IOException">It is not stored.</exception>
        public CheckpointFile StoreText(string path, string text)
        {
            var source = Path.Combine(_blobs, Guid.NewGuid().ToString("N") + TemporaryExtension);
            var copy = Path.Combine(_blobs, Guid.NewGuid().ToString("N") + TemporaryExtension);
            try
            {
                File.WriteAllText(source, text, new UTF8Encoding(false));
                var hash = CopyAndHash(source, copy, CancellationToken.None, out var size);
                var file = new CheckpointFile { Path = path, Hash = hash, Size = size };
                Keep(copy, file, new ConcurrentBag<CheckpointFile>());
                return file;
            }
            catch (UnauthorizedAccessException e)
            {
                throw new IOException(e.Message, e);
            }
            finally
            {
                TryDelete(source);
                TryDelete(copy);
            }
        }

        private bool IsStored(CheckpointFile file)
        {
            var blob = new FileInfo(BlobPath(file.Hash));
            return blob.Exists && blob.Length == file.Size;
        }

        // Does nothing when a list cannot be read: nobody knows what it refers to.
        private long RemoveUnused()
        {
            if (!Directory.Exists(_blobs))
            {
                return 0;
            }

            var used = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (var id in Ids())
                {
                    used.UnionWith(Read(id).Files.Select(f => f.Hash));
                }
            }
            catch (IOException e)
            {
                BridgeLog.Trace($"Contents that no checkpoint needs are not deleted: {e.Message}");
                return 0;
            }

            return new DirectoryInfo(_blobs).GetFiles().Where(f => !used.Contains(f.Name)).Sum(f =>
            {
                var size = f.Length;
                return TryDelete(f.FullName) ? size : 0;
            });
        }

        private void RequireSpace(string folder, long bytes, string what)
        {
            if (bytes > 0 && _freeBytes(folder) is { } free && free < bytes + SpareBytes)
            {
                throw new IOException(
                    $"the disk has too little free space: {Megabytes(free)} MB are free, and {what} may take {Megabytes(bytes)} MB "
                    + $"({Megabytes(SpareBytes)} MB more have to stay free)");
            }
        }

        private static long? FreeBytesOf(string folder)
        {
            try
            {
                return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))).AvailableFreeSpace;
            }
            catch (Exception e) when (e is ArgumentException || e is IOException || e is UnauthorizedAccessException)
            {
                // A network folder has no drive. The copying itself will tell.
                BridgeLog.Trace($"The free space for {folder} is not known: {e.Message}");
                return null;
            }
        }

        // The file is there as a whole or not at all, also after a loss of power.
        private static void WriteJson(string path, object value)
        {
            var temporary = path + TemporaryExtension;
            try
            {
                using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    JournalJson.Write(stream, value);
                    stream.Flush(true);
                }

                if (File.Exists(path))
                {
                    File.Replace(temporary, path, null);
                }
                else
                {
                    File.Move(temporary, path);
                }
            }
            catch (UnauthorizedAccessException e)
            {
                throw new IOException(e.Message, e);
            }
            finally
            {
                TryDelete(temporary);
            }
        }

        // The caller waits, but its thread stays free for the progress. A failure or a cancellation stops the rest.
        private static void ForEach(List<CheckpointFile> files, Action<CheckpointFile, CancellationToken> action, Action tick, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (files.Count == 0)
            {
                return;
            }

            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var options = new ParallelOptions { MaxDegreeOfParallelism = Workers, CancellationToken = stop.Token };
                var work = Task.Run(() => Parallel.ForEach(files, options, (file, loop) =>
                {
                    if (!loop.IsStopped)
                    {
                        action(file, stop.Token);
                    }
                }));
                try
                {
                    while (!work.Wait(TickMs))
                    {
                        tick();
                    }
                }
                catch (AggregateException e)
                {
                    token.ThrowIfCancellationRequested();
                    ExceptionDispatchInfo.Capture(e.Flatten().InnerExceptions[0]).Throw();
                }
                finally
                {
                    if (!work.IsCompleted)
                    {
                        stop.Cancel();
                        ((IAsyncResult)work).AsyncWaitHandle.WaitOne();
                    }
                }
            }
        }

        private static bool TryDelete(string path)
        {
            try
            {
                File.Delete(path);
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                BridgeLog.Trace($"{path} is not deleted: {e.Message}");
                return false;
            }
        }

        private static bool IsUnreadable(Exception e)
        {
            return e is IOException || e is UnauthorizedAccessException || e is JsonException;
        }

        private static string Describe(Exception e)
        {
            return e is IOException || e is UnauthorizedAccessException ? e.Message : $"{e.GetType().Name}: {e.Message}";
        }

        private static string Shorten(List<string> list)
        {
            return string.Join(", ", list.Take(MaxListed)) + (list.Count > MaxListed ? $" and {list.Count - MaxListed} more" : "");
        }

        private static string Megabytes(long bytes)
        {
            return (bytes / 1048576.0).ToString("0.#", CultureInfo.InvariantCulture);
        }

        // Unity sends a path in Packages/<name> to the place where the package is installed, also an absolute one: to the shared cache or to
        // a folder of the user outside of the project. A path in this form goes to Windows as it is.
        private string FullPath(string relative)
        {
            var full = Path.Combine(_projectRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            return IsWindows && (relative + "/").StartsWith("Packages/", StringComparison.Ordinal) && !full.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"\\?\" + full
                : full;
        }

        // Where there is no such form, or it does not work.
        private string? FindRedirected(IEnumerable<CheckpointFile> files)
        {
            return files.Select(f => f.Path).FirstOrDefault(p =>
            {
                var full = FullPath(p);
                return p.StartsWith("Packages/", StringComparison.Ordinal)
                       && !string.Equals(Path.GetFullPath(full).Replace('\\', '/'), full.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);
            });
        }

        private string PathOf(string id)
        {
            return Path.Combine(_directory, id + ".json");
        }

        private string BlobPath(string hash)
        {
            return Path.Combine(_blobs, hash);
        }
    }
}
