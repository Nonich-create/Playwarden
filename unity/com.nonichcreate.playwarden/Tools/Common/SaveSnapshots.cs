#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Playwarden.Sdk;
using UnityEditor;
using UnityEngine;

namespace Playwarden.Tools
{
    /// <summary>A snapshot of the saves as the agent sees it in a list.</summary>
    internal sealed class SaveSnapshotInfo
    {
        public string Id { get; set; } = "";

        public string? Label { get; set; }

        /// <summary>UTC.</summary>
        public string? Created { get; set; }

        public int Files { get; set; }

        public long Bytes { get; set; }

        public int Prefs { get; set; }

        /// <summary>False when the game may have had more keys than the snapshot knows.</summary>
        public bool PrefsListed { get; set; }

        /// <summary>True when set_save_data had changed the saves before the snapshot was made, and no restore came between; left out otherwise.</summary>
        public bool? Edited { get; set; }

        /// <summary>True when the snapshot cannot be read, so that it can only be deleted; left out otherwise.</summary>
        public bool? Damaged { get; set; }
    }

    /// <summary>The snapshot.json of a snapshot.</summary>
    internal sealed class SaveSnapshotRecord
    {
        public SaveSnapshotInfo Info { get; set; } = new SaveSnapshotInfo();

        /// <summary>The folder of the saves as <see cref="SaveStore.ShownRoot"/> gives it: another game has another one.</summary>
        public string Root { get; set; } = "";

        /// <summary>Links to other places (relative paths): what is behind them is not in the snapshot.</summary>
        public List<string> Skipped { get; set; } = new List<string>();

        /// <summary>
        /// Keys that could not be listed, as they were before the agent changed them; none when the snapshot knows all keys. They are here and not among
        /// the other keys, because some come later: see <see cref="SaveSnapshots.AddKeys"/>.
        /// </summary>
        public List<SaveSnapshots.StoredPref> NamedPrefs { get; set; } = new List<SaveSnapshots.StoredPref>();

        public string FilesSha256 { get; set; } = "";

        public string PrefsSha256 { get; set; } = "";
    }

    internal sealed class SaveRestore
    {
        public string Snapshot { get; set; } = "";

        public int Files { get; set; }

        public long Bytes { get; set; }

        public int Prefs { get; set; }

        /// <summary>False when keys that the snapshot does not know were left as they are.</summary>
        public bool PrefsListed { get; set; }

        /// <summary>False when the snapshot is deleted.</summary>
        public bool SnapshotKept { get; set; }

        /// <summary>Links to other places among the saves of now: they are left as they are.</summary>
        public List<string> Skipped { get; set; } = new List<string>();

        /// <summary>What could not be cleaned up after the restore; left out otherwise.</summary>
        public string? Note { get; set; }
    }

    /// <summary>
    /// Copies of the saves in the project's Library: a folder for each, named after its id, with the files, the keys and their hashes. They are made
    /// under another name and renamed when they are whole. Main thread only, and only while the game does not run: it would write meanwhile.
    /// </summary>
    /// <remarks>
    /// A restore makes the new folder beside the one of the game and changes their names, so the saves from before are whole until the end:
    /// under their own name or with <see cref="OldSuffix"/>. When the editor dies in between, <see cref="PutBackInterrupted"/> finishes the matter.
    /// </remarks>
    internal static class SaveSnapshots
    {
        public const int MaxSnapshots = 20;

        // Beside the folder of the saves, because only a folder on the same disk can be renamed into its place.
        internal const string NewSuffix = ".pwd-new";
        internal const string OldSuffix = ".pwd-old";

        /// <summary>Saves that a finished restore has replaced: nobody needs them any more.</summary>
        internal const string DoneSuffix = ".pwd-done-";

        private const string RecordFile = "snapshot.json";
        private const string ListFile = "files.json";
        private const string PrefsFile = "prefs.json";
        private const string CopiesFolder = "files";

        /// <summary>A snapshot that is being made or deleted.</summary>
        private const string UnfinishedSuffix = ".tmp";

        // The ids of the snapshots that were made since the editor was started, with commas. SessionState, because a reload of scripts ends no session.
        private const string SessionKey = "Playwarden.saveSnapshots";

        // Is there while the saves are not those of the user but as set_save_data has left them: the folder of the saves, '|' and the id of the snapshot
        // that has those of the user.
        private const string EditedKey = "Playwarden.editedSaves";

        /// <summary>The type of a key that was not there when the snapshot was made.</summary>
        private const string NoType = "none";

        private const int MaxLabel = 100;
        private const int DefaultMaxFiles = 10000;
        private const long Megabyte = 1024 * 1024;
        private const long DefaultMaxBytes = 500 * Megabyte;
        private const int BufferSize = 81920;
        private const int ProgressStep = 50;
        private const int MaxLostNames = 10;
        private const int Attempts = 8;
        private const int Pause = 25;

        private const FileAttributes KeptAttributes = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;

        // \z and not $: a line break at the end is not a part of an id. An id is never a path.
        private static readonly Regex IdPattern = new Regex(@"^[0-9]{8}-[0-9]{6}-[0-9a-f]{6}\z", RegexOptions.CultureInvariant);

        private static readonly JsonSerializerSettings Json = new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            NullValueHandling = NullValueHandling.Ignore,
            // A value of the game that looks like a date stays a text.
            DateParseHandling = DateParseHandling.None
        };

        /// <summary>Another folder in the place of the one in Library; for tests.</summary>
        internal static string? FolderOverride { get; set; }

        /// <summary>The most files of one snapshot; tests make it smaller.</summary>
        internal static int MaxFiles { get; set; } = DefaultMaxFiles;

        /// <summary>The most bytes of one snapshot; tests make it smaller.</summary>
        internal static long MaxBytes { get; set; } = DefaultMaxBytes;

        private static string Folder =>
            FolderOverride ?? Path.Combine(Path.GetDirectoryName(Application.dataPath)!, "Library", "Playwarden", "SaveSnapshots");

        internal static void ResetLimits()
        {
            MaxFiles = DefaultMaxFiles;
            MaxBytes = DefaultMaxBytes;
        }

        /// <returns>The newest first, damaged ones too.</returns>
        public static List<SaveSnapshotInfo> List()
        {
            return Ids().OrderByDescending(id => id, StringComparer.Ordinal)
                .Select(id => ReadRecord(id)?.Info ?? new SaveSnapshotInfo { Id = id, Damaged = true }).ToList();
        }

        /// <summary>The snapshots of this session of the editor that are still there, for the saves that the game has now; the newest first.</summary>
        public static List<SaveSnapshotRecord> OfSession()
        {
            return SessionState.GetString(SessionKey, "").Split(',')
                .Where(id => IdPattern.IsMatch(id) && Directory.Exists(Path.Combine(Folder, id)))
                .Select(ReadRecord)
                .OfType<SaveSnapshotRecord>()
                .Where(record => record.Root == SaveStore.ShownRoot)
                .Reverse()
                .ToList();
        }

        /// <summary>
        /// The snapshot that brings the saves of the user back when the agent changes those of now; null when there is none, and nothing may be changed
        /// before one is made. Between the first change and a restore it is the one from before that change, and not one of what the agent has written since.
        /// Otherwise it has to be of the saves as they are now: the user may have played since an older one was made.
        /// </summary>
        /// <param name="records">Those of <see cref="OfSession"/>.</param>
        /// <param name="playing">The game runs: it may have written already, and no newer snapshot can be made.</param>
        public static SaveSnapshotRecord? OfUser(List<SaveSnapshotRecord> records, bool playing)
        {
            var own = records.Where(r => r.Info.Edited != true).ToList();
            return IsEdited(out var id)
                // When that one was deleted, another of the user, and one of the agent is better than none.
                ? records.FirstOrDefault(r => r.Info.Id == id) ?? own.FirstOrDefault() ?? records.FirstOrDefault()
                : playing ? own.FirstOrDefault() ?? records.FirstOrDefault() : records.FirstOrDefault(IsAsNow);
        }

        /// <summary>From now on the saves are not those of the user any more, until a <see cref="Restore"/>.</summary>
        /// <param name="snapshot">The id of the snapshot that has those of the user.</param>
        public static void MarkEdited(string? snapshot)
        {
            SessionState.SetString(EditedKey, SaveStore.ShownRoot + "|" + snapshot);
        }

        /// <summary>As if the editor had been started again; for tests.</summary>
        internal static void ForgetSession()
        {
            SessionState.EraseString(SessionKey);
            SessionState.EraseString(EditedKey);
        }

        private static bool IsEdited(out string id)
        {
            var mark = SessionState.GetString(EditedKey, "");
            var root = SaveStore.ShownRoot + "|";
            var edited = mark.StartsWith(root, StringComparison.Ordinal);
            id = edited ? mark.Substring(root.Length) : "";
            return edited;
        }

        // By the sizes and the times of the files, which a copy and a restore keep, and by the values of the keys.
        private static bool IsAsNow(SaveSnapshotRecord record)
        {
            var id = record.Info.Id;
            List<SavePref> prefs;
            try
            {
                prefs = ReadPrefs(id, record.PrefsSha256);
            }
            catch (ToolException)
            {
                // Damaged: it brings nothing back.
                return false;
            }

            static IEnumerable<string> Files(List<SaveFileInfo> files) => files.Select(f => $"{f.Path}|{f.Size}|{f.Modified}");
            static IEnumerable<string> Keys(IEnumerable<StoredPref> keys) => keys.Select(k => $"{k.Key}\0{k.Type}\0{k.Value}").OrderBy(k => k, StringComparer.Ordinal);

            if (!Files(SaveStore.List(out _)).SequenceEqual(Files(SaveStore.List(Path.Combine(Folder, id, CopiesFolder), out _, out _))))
            {
                return false;
            }

            var store = SavePrefs.Store;
            store.Save();
            return Keys(store.List(out _).Select(Pack)).SequenceEqual(Keys(prefs.Select(Pack)))
                   && Keys(record.NamedPrefs).SequenceEqual(Keys(record.NamedPrefs.Select(p => ReadNow(p.Key))));
        }

        /// <summary>Copies the files and the keys. A snapshot is there as a whole or not at all.</summary>
        /// <exception cref="ToolException">A limit is reached, or something cannot be read or written. No snapshot was made.</exception>
        /// <exception cref="OperationCanceledException">No snapshot was made.</exception>
        public static SaveSnapshotRecord Create(string? label, ToolContext context)
        {
            label = string.IsNullOrWhiteSpace(label) ? null : label!.Trim();
            if (label?.Length > MaxLabel)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'label' has {label.Length} characters, and at most {MaxLabel} are allowed.", "Give a shorter one.");
            }

            var count = Ids().Count;
            if (count >= MaxSnapshots)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"There are {count} snapshots of the saves already, and at most {MaxSnapshots} are kept. No snapshot was made.",
                    "get_save_data lists them. Delete one that is not needed any more with delete_save_snapshot; ask the user about those that you have not made.");
            }

            RequireOwnRoot();
            PutBackInterrupted();
            var files = SaveStore.List(SaveStore.Root, out var skipped, out var folders);
            RequireSize(files.Count, files.Sum(f => f.Size));

            var store = SavePrefs.Store;
            // The names of the keys come from the disk.
            store.Save();
            var prefs = store.List(out var listed);

            var now = DateTime.UtcNow;
            var id = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            var staged = Path.Combine(Folder, id + UnfinishedSuffix);
            var what = "The snapshot";
            try
            {
                RemoveUnfinished();
                var copies = Path.Combine(staged, CopiesFolder);
                Directory.CreateDirectory(copies);
                foreach (var folder in folders)
                {
                    Directory.CreateDirectory(Under(copies, folder));
                }

                var list = new StoredFiles { Folders = folders };
                foreach (var file in files)
                {
                    Advance(context, list.Files.Count, files.Count, "Copying the saves");
                    what = $"The file '{file.Path}' of the saves";
                    var (size, hash) = Copy(Under(SaveStore.Root, file.Path), Under(copies, file.Path));
                    list.Files.Add(new StoredFile { Path = file.Path, Size = size, Sha256 = hash });
                }

                what = "The snapshot";
                var record = new SaveSnapshotRecord
                {
                    Info = new SaveSnapshotInfo
                    {
                        Id = id,
                        Label = label,
                        Created = now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                        Files = list.Files.Count,
                        Bytes = list.Files.Sum(f => f.Size),
                        Prefs = prefs.Count,
                        PrefsListed = listed,
                        Edited = IsEdited(out _) ? true : (bool?)null
                    },
                    Root = SaveStore.ShownRoot,
                    Skipped = skipped,
                    FilesSha256 = WriteJson(Path.Combine(staged, ListFile), list),
                    PrefsSha256 = WriteJson(Path.Combine(staged, PrefsFile), prefs.Select(Pack).ToList())
                };
                WriteJson(Path.Combine(staged, RecordFile), record);
                Move(staged, Path.Combine(Folder, id));
                SessionState.SetString(SessionKey, SessionState.GetString(SessionKey, "") + "," + id);
                return record;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"{what} cannot be copied: {Reason(e)} No snapshot was made.",
                    "The game or another program may hold a file open, or the disk may be full. Try again when that is over.");
            }
            finally
            {
                // It has another name when it is whole.
                TryDelete(staged);
            }
        }

        /// <summary>
        /// Adds keys that are going to be changed to the snapshots that could not list them, with the values of now. Without it a restore would leave them
        /// as the agent has made them. Snapshots that know the keys, or all keys of their time, stay as they are.
        /// </summary>
        /// <exception cref="ToolException">A snapshot is damaged or cannot be written: the keys must not be changed then.</exception>
        public static void AddKeys(List<SaveSnapshotRecord> records, List<string> keys, ToolContext context)
        {
            if (keys.Count == 0)
            {
                return;
            }

            foreach (var record in records.Where(r => !r.Info.PrefsListed))
            {
                var id = record.Info.Id;
                var known = ReadPrefs(id, record.PrefsSha256).Select(p => p.Key).Concat(record.NamedPrefs.Select(p => p.Key));
                var added = keys.Except(known).Select(ReadNow).ToList();
                if (added.Count == 0)
                {
                    continue;
                }

                record.NamedPrefs.AddRange(added);
                record.Info.Prefs += added.Count(p => p.Type != NoType);
                try
                {
                    FileSwap.Write(Path.Combine(Folder, id, RecordFile), ToJson(record));
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    throw new ToolException(
                        ToolErrorCodes.ToolFailed,
                        $"The keys cannot be added to the snapshot '{id}', so a restore would not bring them back: {Reason(e)} Nothing was changed.",
                        "Another program may hold the snapshot open, or the disk may be full. Try again when that is over.");
                }

                ToolLog.Trace($"save snapshot {id}: {added.Count} keys added that could not be listed, request {context.RequestId}");
            }
        }

        /// <summary>To be called before the saves are changed in their place.</summary>
        /// <param name="playing">The game runs: its folder must not be renamed.</param>
        /// <exception cref="ToolException">An earlier restore was interrupted, or the folder is a link, which no snapshot can bring back.</exception>
        public static void RequireWholeSaves(bool playing)
        {
            RequireOwnRoot();
            if (!playing)
            {
                PutBackInterrupted();
            }
            else if (Directory.Exists(SaveStore.Root + OldSuffix))
            {
                throw Interrupted();
            }
        }

        /// <summary>
        /// Brings the files and the keys of the snapshot back. Files that the snapshot does not have are gone afterwards; so are such keys, when the
        /// snapshot knows all keys of its time. Nothing is changed until the whole snapshot has been read and its hashes are right.
        /// </summary>
        /// <param name="keep">False to delete the snapshot when all is back.</param>
        /// <exception cref="ToolException">The saves are as they were before; the message says so when they are not.</exception>
        /// <exception cref="OperationCanceledException">Nothing was changed.</exception>
        public static SaveRestore Restore(string id, bool keep, ToolContext context)
        {
            var folder = RequireFolder(id);
            var record = ReadRecord(id) ?? throw Damaged(id, RecordFile);
            if (record.Root != SaveStore.ShownRoot)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The snapshot '{id}' is of the saves in '{record.Root}', and the game keeps them in '{SaveStore.ShownRoot}' now. Nothing was changed.",
                    "The company or the product name of the project has changed since. Set the old names to restore this snapshot.");
            }

            var list = ReadPart<StoredFiles>(id, ListFile, record.FilesSha256);
            var prefs = ReadPrefs(id, record.PrefsSha256);
            prefs.AddRange(Unpack(record.NamedPrefs.Where(p => p.Type != NoType), id, RecordFile));
            // Also those that were not there: they are deleted.
            var keys = record.Info.PrefsListed ? null : prefs.Select(p => p.Key).Union(record.NamedPrefs.Select(p => p.Key)).ToList();
            var copies = Path.Combine(folder, CopiesFolder);
            foreach (var file in list.Files)
            {
                if (!SaveStore.IsPath(file.Path) || new FileInfo(Under(copies, file.Path)) is var copy && (!copy.Exists || copy.Length != file.Size))
                {
                    throw Damaged(id, file.Path);
                }
            }

            if (list.Folders.FirstOrDefault(f => !SaveStore.IsPath(f)) is { } wrong)
            {
                throw Damaged(id, wrong);
            }

            RequireOwnRoot();
            PutBackInterrupted();
            SaveStore.List(out var links);
            RequireFreeLinks(links, list);

            var fresh = SaveStore.Root + NewSuffix;
            var changed = false;
            try
            {
                CopyBack(id, copies, list, fresh, context);
                context.CancellationToken.ThrowIfCancellationRequested();
                changed = true;
                Exchange(id, fresh, links, prefs, keys, context);
            }
            finally
            {
                // After a failure that could not be reverted a link of the user may be in it.
                if (!changed || !Directory.Exists(SaveStore.Root + OldSuffix))
                {
                    TryDelete(fresh);
                }
            }

            // Also after one with 'edited': whoever changes the saves from here on, the next change by the agent has to look for a snapshot of them again.
            SessionState.EraseString(EditedKey);
            var result = new SaveRestore
            {
                Snapshot = id,
                Files = list.Files.Count,
                Bytes = list.Files.Sum(f => f.Size),
                Prefs = prefs.Count,
                PrefsListed = record.Info.PrefsListed,
                SnapshotKept = true,
                Skipped = links
            };
            result.Note = RemoveOld();
            if (!keep)
            {
                try
                {
                    Delete(id);
                    result.SnapshotKept = false;
                }
                catch (ToolException e)
                {
                    result.Note = (result.Note == null ? "" : result.Note + " ") + e.Message;
                }
            }

            return result;
        }

        /// <summary>Removes the snapshot, a damaged one too.</summary>
        /// <exception cref="ToolException">There is no such snapshot, or it cannot be deleted: it is still whole then.</exception>
        public static void Delete(string id)
        {
            var folder = RequireFolder(id);
            var leaving = folder + UnfinishedSuffix;
            try
            {
                // At once: a snapshot with a part of its files would look like a good one in the list.
                Move(folder, leaving);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"The snapshot '{id}' cannot be deleted: {Reason(e)}",
                    "Another program may hold it open. Try again later.");
            }

            TryDelete(leaving);
        }

        // ----- the restore -----

        private static void CopyBack(string id, string copies, StoredFiles list, string fresh, ToolContext context)
        {
            try
            {
                if (Directory.Exists(fresh))
                {
                    DeleteFolder(new DirectoryInfo(fresh));
                }

                Directory.CreateDirectory(fresh);
                foreach (var folder in list.Folders)
                {
                    Directory.CreateDirectory(Under(fresh, folder));
                }

                for (var i = 0; i < list.Files.Count; i++)
                {
                    Advance(context, i, list.Files.Count, "Copying the snapshot");
                    var file = list.Files[i];
                    if (Copy(Under(copies, file.Path), Under(fresh, file.Path)).Sha256 != file.Sha256)
                    {
                        throw Damaged(id, file.Path);
                    }
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"The snapshot '{id}' cannot be copied beside the saves: {Reason(e)} Nothing was changed.",
                    "Another program may hold a file open, or the disk may be full. Try again when that is over.");
            }
        }

        // Every step can be reverted until the last one is done. Keys: those to delete before, null for all.
        private static void Exchange(string id, string fresh, List<string> links, List<SavePref> prefs, List<string>? keys, ToolContext context)
        {
            var root = SaveStore.Root;
            var old = root + OldSuffix;
            var moves = new List<(string From, string To)>();
            var store = SavePrefs.Store;
            var before = new List<SavePref>();
            var allListed = true;
            var keysTouched = false;

            void Step(string from, string to)
            {
                Move(from, to);
                moves.Add((from, to));
            }

            try
            {
                store.Save();
                before = keys == null ? store.List(out allListed) : keys.Select(store.Get).OfType<SavePref>().ToList();
                if (Directory.Exists(root))
                {
                    Step(root, old);
                }

                foreach (var link in links)
                {
                    var to = Under(fresh, link);
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    Step(Under(old, link), to);
                }

                Step(fresh, root);
                keysTouched = true;
                WritePrefs(keys, prefs);
            }
            catch (Exception e)
            {
                // Any error: the saves of the user must not stay as they are now, half of one state and half of another.
                var left = Revert(moves, keysTouched ? () => PutBackPrefs(keys, before, allListed) : (Func<string?>?)null);
                ToolLog.Trace(
                    $"save snapshot {id} not restored: {e.GetType().Name} after {moves.Count} moves, keys touched {keysTouched}, "
                    + $"reverted {left == null}, request {context.RequestId}: {ToolLog.Short(Reason(e))}");
                var reason = $"The snapshot '{id}' was not restored: {Reason(e)}";
                throw left == null
                    ? new ToolException(
                        ToolErrorCodes.ToolFailed,
                        reason + " The saves are as they were before.",
                        "The game or another program, such as a window of the file manager, may hold the folder of the saves open. Try again when it is closed.")
                    : new ToolException(
                        ToolErrorCodes.ToolFailed,
                        $"{reason} {left}",
                        $"Tell the user. Files from before the restore may be in '{SaveStore.ShownRoot}{OldSuffix}': nothing there is deleted. The snapshot is still there.");
            }
        }

        /// <returns>What could not be brought back; null when all is as it was.</returns>
        private static string? Revert(List<(string From, string To)> moves, Func<string?>? keys)
        {
            var left = new List<string>();
            if (keys?.Invoke() is { } lost)
            {
                left.Add(lost);
            }

            try
            {
                for (var i = moves.Count - 1; i >= 0; i--)
                {
                    Move(moves[i].To, moves[i].From);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                left.Add($"The folder of the saves from before could not be put back: {Reason(e)}");
            }

            return left.Count == 0 ? null : string.Join(" ", left);
        }

        /// <param name="only">The keys to delete before; null for all.</param>
        private static void WritePrefs(List<string>? only, List<SavePref> prefs)
        {
            var store = SavePrefs.Store;
            if (only == null)
            {
                store.DeleteAll();
            }
            else
            {
                only.ForEach(store.Delete);
            }

            prefs.ForEach(store.Set);
            store.Save();
        }

        /// <summary>As <see cref="WritePrefs"/>, but a key that cannot be written does not keep the others from coming back.</summary>
        /// <param name="only">The keys to delete before; null for all.</param>
        /// <param name="allListed">False when there were keys that are not in <paramref name="before"/>.</param>
        /// <returns>What could not be brought back; null when all is as it was. It never throws.</returns>
        private static string? PutBackPrefs(List<string>? only, List<SavePref> before, bool allListed)
        {
            var store = SavePrefs.Store;
            string? reason = null;
            var lost = new List<string>();

            bool Try(Action step)
            {
                try
                {
                    step();
                    return true;
                }
                catch (Exception e)
                {
                    reason ??= Reason(e);
                    return false;
                }
            }

            // First what came with the snapshot, then the old values.
            if (only == null)
            {
                Try(store.DeleteAll);
            }
            else
            {
                only.ForEach(key => Try(() => store.Delete(key)));
            }

            lost.AddRange(before.Where(pref => !Try(() => store.Set(pref))).Select(pref => $"'{ToolLog.Short(pref.Key)}'"));
            Try(store.Save);

            var text = reason == null ? "" : $"The keys of PlayerPrefs from before could not be written back: {reason}";
            if (lost.Count > 0)
            {
                text += $" Lost: {string.Join(", ", lost.Take(MaxLostNames))}{(lost.Count > MaxLostNames ? $" and {lost.Count - MaxLostNames} more" : "")}.";
            }

            if (only == null && !allListed)
            {
                text += " There were also keys of PlayerPrefs that could not be listed, and those are gone.";
            }

            return text.Length == 0 ? null : text.Trim();
        }

        /// <returns>What the agent has to know when the saves from before are still there; null otherwise.</returns>
        private static string? RemoveOld()
        {
            var old = SaveStore.Root + OldSuffix;
            if (!Directory.Exists(old))
            {
                return null;
            }

            // The name says that nobody needs it: only then may it be deleted without a question, now or by a later call.
            var done = SaveStore.Root + DoneSuffix + Guid.NewGuid().ToString("N").Substring(0, 6);
            try
            {
                Move(old, done);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                ToolLog.Trace($"the saves from before a restore are left beside the new ones: {ToolLog.Short(Reason(e))}");
                return $"The replaced saves could not be removed and are in '{SaveStore.ShownRoot}{OldSuffix}'. Ask the user to delete that folder: until then the saves can be neither copied nor restored nor changed.";
            }

            TryDelete(done);
            return null;
        }

        /// <summary>
        /// The editor may have died in a restore. When the folder of the saves is missing, the one from before gets its name back; when both are there,
        /// only the user can tell which one counts.
        /// </summary>
        private static void PutBackInterrupted()
        {
            var root = SaveStore.Root;
            var parent = Path.GetDirectoryName(root);
            if (parent == null || !Directory.Exists(parent))
            {
                return;
            }

            var old = root + OldSuffix;
            var fresh = root + NewSuffix;
            try
            {
                foreach (var done in Directory.GetDirectories(parent).Where(d => Path.GetFileName(d).StartsWith(Path.GetFileName(root) + DoneSuffix, StringComparison.Ordinal)))
                {
                    TryDelete(done);
                }

                if (Directory.Exists(old))
                {
                    // Unity makes the folder again when anybody asks for its path.
                    if (Directory.Exists(root) && !IsEmpty(root))
                    {
                        throw Interrupted();
                    }

                    if (Directory.Exists(fresh))
                    {
                        // They were moved from the old folder; everything else in the new one is a copy.
                        SaveStore.List(fresh, out var links, out _);
                        foreach (var link in links)
                        {
                            Move(Under(fresh, link), Under(old, link));
                        }
                    }

                    Move(old, root);
                    ToolLog.Trace("an earlier restore of the saves was interrupted: the folder from before it is back in its place");
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"An earlier restore was interrupted, and the saves from before it cannot be put back from '{SaveStore.ShownRoot}{OldSuffix}': {Reason(e)}",
                    "Another program may hold a file open. Try again when it is closed.");
            }

            TryDelete(fresh);
        }

        /// <returns>What the agent has to know before the game is started; null when no restore was interrupted.</returns>
        public static string? InterruptedNote()
        {
            return Directory.Exists(SaveStore.Root + OldSuffix)
                ? $"An earlier restore of the saves was not finished: those from before it are in '{SaveStore.ShownRoot}{OldSuffix}'. Do not start the game before "
                  + "snapshot_saves was called in Edit Mode: it puts them back or tells what the user has to do."
                : null;
        }

        private static ToolException Interrupted()
        {
            return new ToolException(
                ToolErrorCodes.ToolFailed,
                $"An earlier restore was interrupted: beside the saves in '{SaveStore.ShownRoot}' there are those from before it in '{SaveStore.ShownRoot}{OldSuffix}'. "
                + "Nothing was changed.",
                "Ask the user which of the two folders to keep. It must have the first name, and the other one must be deleted or moved to another place.");
        }

        // ----- checks -----

        // Renaming would replace the link, and the files behind it would be lost for the game.
        private static void RequireOwnRoot()
        {
            if (SaveStore.RootIsLink)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"The folder of the saves, '{SaveStore.ShownRoot}', is a link to another place. Nothing was changed.",
                    "Snapshots work only with a folder of its own. The user has to copy the saves by hand.");
            }
        }

        private static void RequireSize(int files, long bytes)
        {
            if (files <= MaxFiles && bytes <= MaxBytes)
            {
                return;
            }

            throw new ToolException(
                ToolErrorCodes.InvalidArguments,
                $"The saves have {files} files with {(bytes + Megabyte - 1) / Megabyte} MB, and a snapshot takes at most {MaxFiles} files and {MaxBytes / Megabyte} MB. No snapshot was made.",
                "get_save_data shows what takes the space; ask the user to move away what is no save. Only the number of snapshots gets smaller with delete_save_snapshot.");
        }

        private static void RequireFreeLinks(List<string> links, StoredFiles list)
        {
            foreach (var link in links)
            {
                if (list.Files.Select(f => f.Path).Concat(list.Folders).Any(p => IsAtOrBelow(p, link)) || list.Files.Any(f => IsAtOrBelow(link, f.Path)))
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"'{link}' is a link to another place now, and the snapshot has files of its own there. Nothing was changed.",
                        "Ask the user to remove the link or to move it out of the folder of the saves.");
                }
            }
        }

        // Upper and lower case do not differ on the disks of Windows and macOS.
        internal static bool IsAtOrBelow(string path, string folder)
        {
            return path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);
        }

        private static string RequireFolder(string? id)
        {
            if (id != null && IdPattern.IsMatch(id) && Directory.Exists(Path.Combine(Folder, id)))
            {
                return Path.Combine(Folder, id);
            }

            throw new ToolException(
                ToolErrorCodes.ObjectNotFound, $"There is no snapshot '{ToolLog.Short(id)}' of the saves.", "get_save_data gives the ids in 'snapshots'.");
        }

        private static ToolException Damaged(string id, string part)
        {
            return new ToolException(
                ToolErrorCodes.ToolFailed,
                $"The snapshot '{id}' is damaged: '{ToolLog.Short(part)}' is missing or was changed. Nothing was restored.",
                "Use another snapshot. delete_save_snapshot removes this one.");
        }

        // ----- the store -----

        private static List<string> Ids()
        {
            return Directory.Exists(Folder)
                ? Directory.GetDirectories(Folder).Select(Path.GetFileName).Where(name => IdPattern.IsMatch(name)).ToList()
                : new List<string>();
        }

        // Null when snapshot.json is missing or broken.
        private static SaveSnapshotRecord? ReadRecord(string id)
        {
            try
            {
                var record = JsonConvert.DeserializeObject<SaveSnapshotRecord>(File.ReadAllText(Path.Combine(Folder, id, RecordFile)), Json);
                if (record?.Info != null && record.Info.Id == id)
                {
                    return record;
                }

                ToolLog.Trace($"save snapshot {id} is damaged: {RecordFile} is of no snapshot or of another one");
            }
            catch (Exception e) when (e is JsonException || e is IOException || e is UnauthorizedAccessException)
            {
                ToolLog.Trace($"save snapshot {id} is damaged: cannot read {RecordFile}: {ToolLog.Short(Reason(e))}");
            }

            return null;
        }

        private static T ReadPart<T>(string id, string name, string sha256)
            where T : class
        {
            try
            {
                var bytes = File.ReadAllBytes(Path.Combine(Folder, id, name));
                if (Hash(bytes) == sha256 && JsonConvert.DeserializeObject<T>(Encoding.UTF8.GetString(bytes), Json) is { } part)
                {
                    return part;
                }
            }
            catch (Exception e) when (e is JsonException || e is IOException || e is UnauthorizedAccessException)
            {
                ToolLog.Trace($"save snapshot {id}: cannot read {name}: {ToolLog.Short(Reason(e))}");
            }

            throw Damaged(id, name);
        }

        private static List<SavePref> ReadPrefs(string id, string sha256)
        {
            return Unpack(ReadPart<List<StoredPref>>(id, PrefsFile, sha256), id, PrefsFile);
        }

        private static List<SavePref> Unpack(IEnumerable<StoredPref> stored, string id, string part)
        {
            try
            {
                return stored.Select(Unpack).ToList();
            }
            catch (Exception e) when (e is FormatException || e is OverflowException)
            {
                throw Damaged(id, part);
            }
        }

        private static StoredPref ReadNow(string key)
        {
            return SavePrefs.Store.Get(key) is { } pref ? Pack(pref) : new StoredPref { Key = key, Type = NoType };
        }

        private static StoredPref Pack(SavePref pref)
        {
            return new StoredPref
            {
                Key = pref.Key,
                Type = pref.Type,
                Value = pref.Value is float real ? real.ToString("R", CultureInfo.InvariantCulture) : Convert.ToString(pref.Value, CultureInfo.InvariantCulture)
            };
        }

        private static SavePref Unpack(StoredPref pref)
        {
            object value = pref.Type switch
            {
                SavePref.Int => int.Parse(pref.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture),
                SavePref.Float => float.Parse(pref.Value, NumberStyles.Float, CultureInfo.InvariantCulture),
                SavePref.String => pref.Value,
                _ => throw new FormatException($"PlayerPrefs have no type '{pref.Type}'.")
            };
            return new SavePref { Key = pref.Key, Type = pref.Type, Value = value };
        }

        /// <returns>The hash of what was written.</returns>
        private static string WriteJson(string path, object value)
        {
            var bytes = ToJson(value);
            File.WriteAllBytes(path, bytes);
            return Hash(bytes);
        }

        private static byte[] ToJson(object value)
        {
            return Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(value, Json));
        }

        private static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                return Hex(sha.ComputeHash(bytes));
            }
        }

        private static string Hex(byte[] hash)
        {
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }

        // ----- files -----

        // The path of an error has the name of the user in it, and not every error ends with a full stop.
        internal static string Reason(Exception e)
        {
            return SaveStore.HideUser(e.Message).TrimEnd('.', ' ') + ".";
        }

        private static void Advance(ToolContext context, int done, int all, string text)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (done % ProgressStep == 0)
            {
                context.ReportProgress((float)done / all, $"{text}: {done} of {all} files.");
            }
        }

        private static string Under(string folder, string relative)
        {
            return Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));
        }

        // A file that somebody is writing is refused: its copy could be half of the old text and half of the new one.
        private static (long Size, string Sha256) Copy(string from, string to)
        {
            var buffer = new byte[BufferSize];
            var size = 0L;
            string hash;
            using (var sha = SHA256.Create())
            {
                using (var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var target = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    int count;
                    while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        sha.TransformBlock(buffer, 0, count, null, 0);
                        target.Write(buffer, 0, count);
                        size += count;
                    }
                }

                sha.TransformFinalBlock(buffer, 0, 0);
                hash = Hex(sha.Hash!);
            }

            // The time first: a file that is only for reading keeps the one it has.
            File.SetLastWriteTimeUtc(to, File.GetLastWriteTimeUtc(from));
            var attributes = File.GetAttributes(from) & KeptAttributes;
            if (attributes != 0)
            {
                File.SetAttributes(to, attributes);
            }

            return (size, hash);
        }

        private static bool IsEmpty(string folder)
        {
            return !Directory.EnumerateFileSystemEntries(folder).Any();
        }

        // A link is moved itself, not what it leads to. An empty folder in the new place is replaced: Unity makes the one of the saves again when
        // anybody asks for its path. Windows refuses for a moment while an antivirus or a search index has a file open.
        private static void Move(string from, string to)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if ((File.GetAttributes(from) & FileAttributes.Directory) != 0)
                    {
                        if (Directory.Exists(to) && IsEmpty(to))
                        {
                            Directory.Delete(to);
                        }

                        Directory.Move(from, to);
                    }
                    else
                    {
                        File.Move(from, to);
                    }

                    return;
                }
                catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException) && attempt < Attempts)
                {
                    Thread.Sleep(Pause * attempt);
                }
            }
        }

        private static void RemoveUnfinished()
        {
            if (Directory.Exists(Folder))
            {
                foreach (var folder in Directory.GetDirectories(Folder).Where(f => f.EndsWith(UnfinishedSuffix, StringComparison.Ordinal)))
                {
                    TryDelete(folder);
                }
            }
        }

        // What stays goes with a later call.
        private static void TryDelete(string folder)
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    DeleteFolder(new DirectoryInfo(folder));
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                ToolLog.Trace($"a folder of save snapshots is not removed: {ToolLog.Short(Reason(e))}");
            }
        }

        // Directory.Delete stops at a file that is only for reading. A link goes, and what it leads to stays.
        private static void DeleteFolder(DirectoryInfo folder)
        {
            foreach (var entry in folder.GetFileSystemInfos())
            {
                var link = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
                if (!link && entry is DirectoryInfo inner)
                {
                    DeleteFolder(inner);
                    continue;
                }

                if (!link)
                {
                    AllowDelete(entry);
                }

                entry.Delete();
            }

            AllowDelete(folder);
            folder.Delete();
        }

        private static void AllowDelete(FileSystemInfo entry)
        {
            if ((entry.Attributes & FileAttributes.ReadOnly) != 0)
            {
                entry.Attributes &= ~FileAttributes.ReadOnly;
            }
        }

        /// <summary>The files.json of a snapshot.</summary>
        private sealed class StoredFiles
        {
            public List<string> Folders { get; set; } = new List<string>();

            public List<StoredFile> Files { get; set; } = new List<StoredFile>();
        }

        private sealed class StoredFile
        {
            /// <summary>Relative to the root, with '/'.</summary>
            public string Path { get; set; } = "";

            public long Size { get; set; }

            public string Sha256 { get; set; } = "";
        }

        /// <summary>A key in prefs.json or snapshot.json. The value is a text also for a number: JSON would not keep every float as it is.</summary>
        internal sealed class StoredPref
        {
            public string Key { get; set; } = "";

            public string Type { get; set; } = "";

            public string Value { get; set; } = "";
        }
    }
}
