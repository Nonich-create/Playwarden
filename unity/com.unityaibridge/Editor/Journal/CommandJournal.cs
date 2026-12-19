#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Editor.History;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Editor.Journal
{
    /// <summary>
    /// What the journal knows about a command. Never changed once it is handed out: a new state is a new object.
    /// </summary>
    internal class JournalEntry
    {
        [JsonProperty(Required = Required.Always)]
        public string RequestId { get; set; } = "";

        [JsonProperty(Required = Required.Always)]
        public CommandStatus Status { get; set; }

        public string Tool { get; set; } = "";

        /// <summary>The level of the tool; null in a record of an older version.</summary>
        public AccessLevel? Access { get; set; }

        /// <summary>The levels that the call needed besides that of the tool; null when there are none.</summary>
        public IReadOnlyList<AccessLevel>? Demanded { get; set; }

        /// <summary>
        /// The place of the command in the order of their start. The file does not give it: a record that is
        /// carried over a rotation comes after those of later commands. Null only in a record of an older version.
        /// </summary>
        public long? Sequence { get; set; }

        /// <summary>When the command entered this state, UTC.</summary>
        public DateTime Time { get; set; }

        /// <summary>When the tool was called, UTC.</summary>
        public DateTime Started { get; set; }

        /// <summary>The start of the editor in which the tool was called. Its Undo group means nothing in another one.</summary>
        public string EditorSessionId { get; set; } = "";

        /// <summary>The Undo group opened for the call; null for a tool that records nothing for Undo.</summary>
        public int? UndoGroup { get; set; }

        public bool PlayMode { get; set; }

        /// <summary>The command failed, or was a dry run, and what it had recorded for Undo was reverted.</summary>
        public bool RolledBack { get; set; }

        /// <summary>The command was only tried: what it did was reverted before the answer. Null for any other command.</summary>
        public bool? DryRun { get; set; }

        /// <summary>What the command had changed was reverted later by undo_operation.</summary>
        public bool Undone { get; set; }

        /// <summary>Who sent the command: the name and the session of the client. Null in a record of an older version.</summary>
        public string? Client { get; set; }

        /// <summary>What the command has changed, in a sentence. Null when nothing is known, as in a record of an older version.</summary>
        public string? Summary { get; set; }

        /// <summary>The objects and assets that the command has created, changed or deleted; null when none is known.</summary>
        public IReadOnlyList<ChangedObject>? ChangedObjects { get; set; }

        /// <summary>The files and folders that the command has created, changed or deleted; null when none is known.</summary>
        public IReadOnlyList<ChangedFile>? ChangedFiles { get; set; }

        /// <summary>How many more objects were changed than <see cref="ChangedObjects"/> lists; null for none.</summary>
        public int? ObjectsOmitted { get; set; }

        /// <summary>How many more files were changed than <see cref="ChangedFiles"/> lists; null for none.</summary>
        public int? FilesOmitted { get; set; }

        /// <summary>The state will not change any more.</summary>
        [JsonIgnore]
        public bool IsFinished => CommandJournal.IsFinished(Status);

        public JournalEntry Copy()
        {
            return (JournalEntry)MemberwiseClone();
        }
    }

    /// <summary>
    /// The record of every command that was started: one JSON object per line, and the last line of a command
    /// is its state. Writing is for the main thread, reading for any thread.
    /// </summary>
    /// <remarks>
    /// The journal makes a request id stand for one execution. The line "Running" is on the disk before the tool
    /// is called, so a command is known afterwards even if the editor did not survive it.
    /// Results are stored without the content of images. When the file reaches its limit it becomes the previous
    /// file, the one before it is deleted, and the commands known only from there are forgotten. Only those that
    /// undo_operation can still revert are carried over, up to a half of the limit. An undo must not pass over a later
    /// command, so whatever is older than a forgotten one of these cannot be undone either: see <see cref="CanUndo"/>.
    /// </remarks>
    internal sealed class CommandJournal : IDisposable
    {
        public const string FileName = "journal.jsonl";
        public const string PreviousFileName = "journal.1.jsonl";
        public const long DefaultMaxBytes = 5 * 1024 * 1024;

        // Arguments are kept to tell later what the agent asked for, not to repeat the call.
        private const int MaxStartBytes = 16 * 1024;

        // The text of C# code is kept whole: the user must be able to read what has run.
        private const int MaxCodeStartBytes = 512 * 1024;

        // A larger result is left out when the record is carried over a rotation: the undo does not need it.
        private const int MaxCarriedBytes = 4 * 1024;

        // A virus scanner or an indexer may hold the file for a moment.
        private const int Attempts = 20;
        private const int PauseMs = 25;

        private readonly string _editorSessionId;
        private readonly long _maxBytes;
        private readonly string _path;
        private readonly string _previousPath;

        // Guards everything below.
        private readonly object _gate = new object();
        private readonly Dictionary<string, Slot> _slots = new Dictionary<string, Slot>(StringComparer.Ordinal);
        private Segment _current;
        private Segment _previous;
        private FileStream? _stream;
        private long _nextSequence;

        // The place in the order after the newest forgotten command that could be undone. 0 when there is none.
        private long _undoableFrom;

        // The place in the order after the newest command that has restored a checkpoint. 0 when there is none.
        private long _restoredFrom;
        private bool _closed;

        /// <param name="editorSessionId">Goes into the records of the commands started from now on.</param>
        /// <param name="maxBytes">Size at which the file is rotated.</param>
        /// <exception cref="IOException">The files cannot be read or written.</exception>
        public CommandJournal(string directory, string editorSessionId, long maxBytes = DefaultMaxBytes)
        {
            _editorSessionId = editorSessionId;
            _maxBytes = maxBytes;
            _path = Path.Combine(directory, FileName);
            _previousPath = Path.Combine(directory, PreviousFileName);
            _current = new Segment(_path);
            _previous = new Segment(_previousPath);

            Directory.CreateDirectory(directory);
            Load(_previous);
            var earlier = _slots.Count;
            _stream = Open(Load(_current));
            BridgeLog.Trace($"Command journal {_path}: {_slots.Count} commands, {earlier} of them in the previous file.");
        }

        /// <summary>
        /// Raised on the main thread after the oldest commands were forgotten. Their file copies can be deleted.
        /// </summary>
        public event Action? Rotated;

        public string FilePath => _path;

        /// <summary>The start of the editor that this journal writes for.</summary>
        public string EditorSessionId => _editorSessionId;

        /// <summary>Commands in the order of their start, the oldest first.</summary>
        public IReadOnlyList<JournalEntry> Entries
        {
            get
            {
                lock (_gate)
                {
                    return _slots.Values.Select(s => s.Entry).OrderBy(e => e.Sequence).ToList();
                }
            }
        }

        public static bool IsFinished(CommandStatus status)
        {
            return status == CommandStatus.Succeeded || status == CommandStatus.Failed
                   || status == CommandStatus.Cancelled || status == CommandStatus.Interrupted;
        }

        /// <summary>
        /// A change of packages that was cut off or has failed. It has changed only files, and their copies outlive the editor, so it can be undone
        /// after a restart too: the end of the editor is the very thing that leaves the packages half changed.
        /// </summary>
        public static bool OutlivesTheEditor(JournalEntry entry)
        {
            return entry.Access == AccessLevel.PackageManagement && entry.UndoGroup == null && entry.IsFinished && entry.Status != CommandStatus.Succeeded;
        }

        public bool Contains(string requestId)
        {
            lock (_gate)
            {
                return _slots.ContainsKey(requestId);
            }
        }

        public bool TryGet(string requestId, out JournalEntry entry)
        {
            lock (_gate)
            {
                if (_slots.TryGetValue(requestId, out var slot))
                {
                    entry = slot.Entry;
                    return true;
                }
            }

            entry = null!;
            return false;
        }

        /// <summary>
        /// False when a later command that has changed something is forgotten: an undo would pass over its changes.
        /// </summary>
        public bool CanUndo(JournalEntry entry)
        {
            lock (_gate)
            {
                return entry.Sequence >= _undoableFrom;
            }
        }

        /// <summary>
        /// The command was started before a checkpoint was restored, or has restored it: the files of the project have been replaced as a
        /// whole, and its copies and Undo steps belong to a state that is gone.
        /// </summary>
        public bool IsBehindRestore(JournalEntry entry)
        {
            lock (_gate)
            {
                return entry.Sequence < _restoredFrom;
            }
        }

        /// <summary>
        /// The stored answer of a finished command, images without their content.
        /// Null when the command is unknown, not finished, or its record cannot be read.
        /// </summary>
        public ResultMessage? ReadResult(string requestId)
        {
            lock (_gate)
            {
                if (!_slots.TryGetValue(requestId, out var slot) || !slot.Entry.IsFinished)
                {
                    return null;
                }

                if (slot.Unsaved != null)
                {
                    return slot.Unsaved;
                }

                var place = slot.Full ?? slot.Place;
                try
                {
                    var bytes = ReadBytes(place);
                    return JournalJson.Read<Record>(bytes, 0, bytes.Length)?.Result;
                }
                catch (Exception e) when (IsStorageFailure(e) || e is JsonException)
                {
                    BridgeLog.Error($"The result of request {requestId} cannot be read from the command journal {place.Segment.Path}.", e);
                    return null;
                }
            }
        }

        // An address may have a password in it, such as a git URL of a private package. The journal stays on the disk and is shown in the history.
        private static JToken HideSecrets(JToken value)
        {
            switch (value)
            {
                case JObject obj:
                    return new JObject(obj.Properties().Select(p => new JProperty(p.Name, HideSecrets(p.Value))));
                case JArray array:
                    return new JArray(array.Select(HideSecrets));
                case JValue { Value: string text }:
                    return Secrets.Hide(text);
                default:
                    return value.DeepClone();
            }
        }

        /// <summary>
        /// What the agent sent with the command; a large one is a note that it was not kept. Null when there was nothing, or the record is
        /// forgotten or cannot be read.
        /// </summary>
        public JObject? ReadArgs(string requestId)
        {
            lock (_gate)
            {
                if (!_slots.TryGetValue(requestId, out var slot) || slot.Args == null)
                {
                    return null;
                }

                try
                {
                    var bytes = ReadBytes(slot.Args);
                    return JournalJson.Read<Record>(bytes, 0, bytes.Length)?.Args;
                }
                catch (Exception e) when (IsStorageFailure(e) || e is JsonException)
                {
                    BridgeLog.Error($"The arguments of request {requestId} cannot be read from the command journal {slot.Args.Segment.Path}.", e);
                    return null;
                }
            }
        }

        /// <summary>Writes that the tool is about to be called. The caller calls it only after this has returned.</summary>
        /// <param name="args">What the agent sent; large ones are replaced by a note.</param>
        /// <param name="undoGroup">Null for a tool that records nothing for Undo.</param>
        /// <param name="access">The level of the tool. One that changes something waits until the record is on the disk itself.</param>
        /// <param name="client">Who sent the command; empty when it is not known.</param>
        /// <param name="dryRun">What the command does will be reverted before the answer.</param>
        /// <exception cref="IOException">The record is not written. The tool must not be called.</exception>
        /// <exception cref="InvalidOperationException">The id has been used: the tool must not be called again.</exception>
        public void Start(string requestId, string tool, JObject? args, bool playMode, int? undoGroup, AccessLevel access, string client = "", bool dryRun = false)
        {
            var now = DateTime.UtcNow;
            var entry = new JournalEntry
            {
                RequestId = requestId,
                Status = CommandStatus.Running,
                Tool = tool,
                Access = access,
                Time = now,
                Started = now,
                EditorSessionId = _editorSessionId,
                UndoGroup = undoGroup,
                PlayMode = playMode,
                Client = client.Length > 0 ? client : null,
                DryRun = dryRun ? true : (bool?)null
            };

            bool rotated;
            lock (_gate)
            {
                if (_slots.ContainsKey(requestId))
                {
                    throw new InvalidOperationException($"Request {requestId} is already in the command journal.");
                }

                entry.Sequence = _nextSequence;
                var record = new Record(entry) { Args = args != null && args.Count > 0 ? (JObject)HideSecrets(args) : null };
                var bytes = Serialize(record);
                if (bytes.Length > (access == AccessLevel.CodeExecution ? MaxCodeStartBytes : MaxStartBytes))
                {
                    record.Args = new JObject { ["notKept"] = $"The arguments take about {bytes.Length} bytes, too much for the journal." };
                    bytes = Serialize(record);
                }

                try
                {
                    rotated = Append(entry, bytes, access != AccessLevel.ReadOnly);
                    if (record.Args != null)
                    {
                        _slots[requestId].Args = _slots[requestId].Place;
                    }
                }
                catch (Exception e) when (IsStorageFailure(e) && !(e is IOException))
                {
                    throw new IOException(e.Message, e);
                }
            }

            if (rotated)
            {
                Rotated?.Invoke();
            }
        }

        /// <summary>
        /// Writes that the tool has returned and its operation goes on. Never throws: without the record
        /// the command stays "Running", which is also not finished.
        /// </summary>
        /// <param name="completionType">What will finish the operation, for the reader of the file.</param>
        public void Wait(string requestId, string completionType, DateTime deadline)
        {
            Change(
                requestId,
                entry => entry.Status = CommandStatus.Waiting,
                entry => new Record(entry) { Completion = completionType, Deadline = deadline },
                null);
        }

        /// <summary>Writes that the running call needs one more level. An undo will need it too. Never throws.</summary>
        public void AddDemanded(string requestId, AccessLevel level)
        {
            if (TryGet(requestId, out var known) && (known.Access == level || known.Demanded?.Contains(level) == true))
            {
                return;
            }

            Change(
                requestId,
                entry => entry.Demanded = (entry.Demanded ?? Array.Empty<AccessLevel>()).Append(level).ToList(),
                entry => new Record(entry),
                null);
        }

        /// <summary>
        /// Writes that the running command has restored a checkpoint: neither it nor any command before it can be undone any more.
        /// Never throws: without the record they only look as if they could, until the editor is started again.
        /// </summary>
        public void EndUndo(string requestId)
        {
            lock (_gate)
            {
                _restoredFrom = _nextSequence;
            }

            // Every record carries the place.
            Change(requestId, _ => { }, entry => new Record(entry), null);
        }

        /// <summary>
        /// Writes the outcome. Never throws: an answer that did not reach the disk is kept in memory until this
        /// domain is unloaded, and after that the command counts as interrupted.
        /// </summary>
        /// <param name="status">A finished one.</param>
        public void Finish(string requestId, CommandStatus status, ResultMessage result, bool rolledBack)
        {
            var stored = WithoutSecrets(WithoutImages(result));
            Change(
                requestId,
                entry =>
                {
                    entry.Status = status;
                    entry.RolledBack = rolledBack;
                },
                entry => new Record(entry) { Result = stored },
                stored);
        }

        /// <summary>
        /// Writes that the changes of a finished command are reverted. Its answer stays as it was. Never throws:
        /// without the record the command only looks as if it could still be undone.
        /// </summary>
        public void MarkUndone(string requestId)
        {
            var result = ReadResult(requestId);
            Change(requestId, entry => entry.Undone = true, entry => new Record(entry) { Result = result }, result);
        }

        /// <summary>
        /// Writes what the command has changed. The time of the command stays as it was. Never throws: the command is
        /// done, and what it has changed is only a note about it.
        /// </summary>
        public void SetChanges(string requestId, ChangeSet changes)
        {
            if (!TryGet(requestId, out var known))
            {
                // Forgotten by a rotation.
                return;
            }

            var time = known.Time;
            var result = ReadResult(requestId);
            Change(
                requestId,
                entry =>
                {
                    entry.Time = time;
                    entry.Summary = changes.Summary;
                    entry.ChangedObjects = changes.Objects.Count > 0 ? changes.Objects : null;
                    entry.ChangedFiles = changes.Files.Count > 0 ? changes.Files : null;
                    entry.ObjectsOmitted = changes.ObjectsOmitted > 0 ? changes.ObjectsOmitted : (int?)null;
                    entry.FilesOmitted = changes.FilesOmitted > 0 ? changes.FilesOmitted : (int?)null;
                },
                entry => new Record(entry) { Result = result },
                result);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _closed = true;
                _stream?.Dispose();
                _stream = null;
            }
        }

        private static bool IsStorageFailure(Exception e)
        {
            return e is IOException || e is UnauthorizedAccessException || e is ObjectDisposedException || e is NotSupportedException;
        }

        private void Change(string requestId, Action<JournalEntry> change, Func<JournalEntry, Record> describe, ResultMessage? result)
        {
            // The window of the bridge redraws in an update of the editor, after this call has ended.
            BridgeActivity.Touch();
            var rotated = false;
            lock (_gate)
            {
                if (!_slots.TryGetValue(requestId, out var slot))
                {
                    // Not expected: the record of a running command is carried over every rotation.
                    BridgeLog.Error($"Request {requestId} is not in the command journal {_path}. Its new state is not written.");
                    return;
                }

                var entry = slot.Entry.Copy();
                entry.Time = DateTime.UtcNow;
                change(entry);

                try
                {
                    var record = describe(entry);
                    var bytes = Serialize(record);
                    if (record.Result != null && bytes.Length > _maxBytes)
                    {
                        // One record must fit into one file.
                        result = WithoutData(record.Result, bytes.Length);
                        record.Result = result;
                        bytes = Serialize(record);
                    }

                    rotated = Append(entry, bytes, false);
                }
                catch (Exception e) when (IsStorageFailure(e) || e is JsonException)
                {
                    BridgeLog.Error(
                        $"The command journal {_path} was not written: request {requestId} ('{entry.Tool}') is {entry.Status} "
                        + "only until the next script reload and will count as interrupted after it.", e);
                    slot.Entry = entry;
                    slot.Unsaved = result;
                    // A rotation may have forgotten it before the failure.
                    _slots[requestId] = slot;
                }
            }

            if (rotated)
            {
                Rotated?.Invoke();
            }
        }

        // Needs the lock. True when the file was rotated.
        private bool Append(JournalEntry entry, byte[] bytes, bool durable)
        {
            if (_closed)
            {
                throw new IOException("The command journal is closed.");
            }

            // An earlier failure may have left the file closed.
            _stream ??= Open(null);
            var rotated = _stream.Length > 0 && _stream.Length + bytes.Length > _maxBytes && Rotate();
            var stream = _stream ?? throw new IOException("The command journal is closed.");
            var offset = stream.Length;
            try
            {
                // In one piece: whatever happens, the file gets at most one unfinished line, and it is the last one.
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(durable);
            }
            catch (Exception e) when (IsStorageFailure(e))
            {
                // Open ends an unfinished line before the next record is written.
                stream.Dispose();
                _stream = null;
                throw;
            }

            Remember(entry, _current, offset, bytes.Length);
            return rotated;
        }

        // Needs the lock. False when the files could not be moved: the journal goes on in the same file then.
        private bool Rotate()
        {
            // Only finished commands: one that is not finished is carried over below, wherever its record is.
            var forgotten = _slots.Values.Where(s => s.Place.Segment == _previous && s.Entry.IsFinished).ToList();
            var undoable = ReadUndoable();
            var deleted = _previous;
            _stream!.Dispose();
            _stream = null;
            try
            {
                File.Delete(_previousPath);
                File.Move(_path, _previousPath);
            }
            catch (Exception e) when (IsStorageFailure(e))
            {
                BridgeLog.Error($"The command journal {_path} was not rotated and grows over {_maxBytes} bytes.", e);
                _stream = Open(null);
                return false;
            }

            foreach (var slot in forgotten)
            {
                _slots.Remove(slot.Entry.RequestId);
            }

            foreach (var slot in _slots.Values)
            {
                slot.Full = slot.Full?.Segment == deleted ? null : slot.Full;
                slot.Args = slot.Args?.Segment == deleted ? null : slot.Args;
            }

            // Before the records are written: they tell it to the next domain.
            var carriedIds = new HashSet<string>(undoable.Select(u => u.Entry.RequestId), StringComparer.Ordinal);
            CutUndo(forgotten.Where(s => !carriedIds.Contains(s.Entry.RequestId)));

            _current.Path = _previousPath;
            _previous = _current;
            _current = new Segment(_path);
            _stream = Open(null);

            var carried = 0;
            try
            {
                foreach (var (entry, record, whole) in undoable)
                {
                    var bytes = Serialize(record);
                    var offset = _stream.Length;
                    _stream.Write(bytes, 0, bytes.Length);
                    var known = _slots.TryGetValue(entry.RequestId, out var slot);
                    var (place, unsaved) = (slot?.Place, slot?.Unsaved);
                    Remember(entry, _current, offset, bytes.Length);
                    if (record.Args != null)
                    {
                        _slots[entry.RequestId].Args = _slots[entry.RequestId].Place;
                    }

                    if (!whole && known)
                    {
                        // While the whole record is in the previous file, the answer is read from there.
                        slot!.Full = place;
                        slot.Unsaved = unsaved;
                    }
                }

                // A command that is not finished stays in the newest file. Otherwise a long operation would be
                // forgotten while it is still going on.
                foreach (var slot in _slots.Values.Where(s => !s.Entry.IsFinished).OrderBy(s => s.Entry.Sequence).ToList())
                {
                    // The record itself when it is in the file that was written until now. Anything else is left
                    // from an earlier failure: then what is known about the command is written anew.
                    var bytes = (slot.Place.Segment == _previous ? TryReadBytes(slot) : null) ?? Serialize(new Record(slot.Entry));
                    var offset = _stream.Length;
                    _stream.Write(bytes, 0, bytes.Length);
                    var hasArgs = slot.Args != null && slot.Args == slot.Place;
                    slot.Place = new Place(_current, offset, bytes.Length);
                    slot.Args = hasArgs ? slot.Place : slot.Args;
                    carried++;
                }

                _stream.Flush(true);
            }
            catch (Exception e) when (IsStorageFailure(e))
            {
                // Open ends an unfinished line before the next record is written.
                _stream.Dispose();
                _stream = null;
                CutUndo(forgotten.Where(s => !_slots.ContainsKey(s.Entry.RequestId)));
                throw;
            }

            BridgeLog.Trace($"Command journal {_path} is rotated: {forgotten.Count(s => !_slots.ContainsKey(s.Entry.RequestId))} commands forgotten, "
                            + $"{undoable.Count} carried over because they can be undone, {carried} because they are not finished, "
                            + $"{_slots.Count} known.");
            return true;
        }

        // Needs the lock. The undo must not reach the commands before the given ones, which are forgotten.
        private void CutUndo(IEnumerable<Slot> lost)
        {
            foreach (var slot in lost.Where(s => IsUndoable(s.Entry)))
            {
                _undoableFrom = Math.Max(_undoableFrom, slot.Entry.Sequence!.Value + 1);
            }
        }

        private bool IsUndoable(JournalEntry entry)
        {
            return entry.IsFinished && entry.Access != AccessLevel.ReadOnly && !entry.Undone && !entry.RolledBack
                   && (entry.EditorSessionId == _editorSessionId || OutlivesTheEditor(entry)) && !(entry.Sequence < _restoredFrom);
        }

        // Needs the lock. New records, the oldest first, of those commands that undo_operation can still revert.
        // When there are too many, the newest ones: an undo begins with them. Both files count, although the newer one
        // is not deleted yet: the known commands must have no gap, or the undo of one would pass over a later one.
        private List<(JournalEntry Entry, Record Record, bool Whole)> ReadUndoable()
        {
            var records = new List<(JournalEntry Entry, Record Record, bool Whole)>();
            var total = 0L;
            var candidates = _slots.Values.Select(s => s.Entry)
                .Where(IsUndoable)
                .OrderByDescending(e => e.Sequence);
            foreach (var entry in candidates)
            {
                var record = new Record(entry) { Result = ReadResult(entry.RequestId) };
                var bytes = Serialize(record);
                var whole = record.Result == null || bytes.Length <= MaxCarriedBytes;
                if (!whole)
                {
                    record.Result = WithoutData(record.Result!, bytes.Length);
                    bytes = Serialize(record);
                }

                // The user must be able to read the code as long as the command is listed. The undo comes first: without much space only the code of the
                // newest ones is kept.
                if (entry.Access == AccessLevel.CodeExecution && total + bytes.Length < _maxBytes / 4)
                {
                    record.Args = ReadArgs(entry.RequestId);
                    bytes = Serialize(record);
                }

                total += bytes.Length;
                if (total > _maxBytes / 2)
                {
                    break;
                }

                records.Add((entry, record, whole));
            }

            records.Reverse();
            return records;
        }

        // Returns the length of the part of the file that consists of whole lines.
        private long Load(Segment segment)
        {
            var bytes = Retry(() => File.Exists(segment.Path) ? File.ReadAllBytes(segment.Path) : Array.Empty<byte>());
            var start = 0;
            var broken = 0;
            while (start < bytes.Length)
            {
                var end = Array.IndexOf(bytes, (byte)'\n', start);
                if (end < 0)
                {
                    break;
                }

                if (end > start)
                {
                    var entry = Parse(bytes, start, end - start);
                    if (entry != null)
                    {
                        _undoableFrom = Math.Max(_undoableFrom, entry.UndoableFrom ?? 0);
                        _restoredFrom = Math.Max(_restoredFrom, entry.RestoredFrom ?? 0);
                        // The same state again in the other file is a copy made by a rotation, perhaps a shortened one.
                        var full = _slots.TryGetValue(entry.RequestId, out var known) && known.Place.Segment != segment
                                   && IsSameState(known.Entry, entry)
                            ? known.Place
                            : null;
                        Remember(entry, segment, start, end - start + 1);
                        _slots[entry.RequestId].Full = full;
                        if (entry.Args != null)
                        {
                            entry.Args = null;
                            _slots[entry.RequestId].Args = _slots[entry.RequestId].Place;
                        }
                    }
                    else
                    {
                        broken++;
                    }
                }

                start = end + 1;
            }

            if (broken > 0)
            {
                BridgeLog.Error($"{broken} lines of the command journal {segment.Path} cannot be read and are skipped. "
                                + "A command known only from them may run again if its request is repeated.");
            }

            if (start < bytes.Length)
            {
                // Expected after a crash: the editor stopped in the middle of a write.
                BridgeLog.Trace($"Command journal {segment.Path} ends with an unfinished line of {bytes.Length - start} bytes, it is ignored.");
            }

            return start;
        }

        private static bool IsSameState(JournalEntry a, JournalEntry b)
        {
            return a.Status == b.Status && a.Time == b.Time && a.Undone == b.Undone && a.RolledBack == b.RolledBack;
        }

        private static Line? Parse(byte[] bytes, int offset, int count)
        {
            try
            {
                var entry = JournalJson.Read<Line>(bytes, offset, count);
                return entry != null && entry.RequestId.Length > 0 ? entry : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        // Needs the lock.
        private void Remember(JournalEntry entry, Segment segment, long offset, int length)
        {
            if (!_slots.TryGetValue(entry.RequestId, out var slot))
            {
                entry.Sequence ??= _nextSequence;
                _nextSequence = Math.Max(_nextSequence, entry.Sequence.Value + 1);
                slot = new Slot(entry);
                _slots.Add(entry.RequestId, slot);
            }

            entry.Sequence ??= slot.Entry.Sequence;

            slot.Entry = entry;
            slot.Place = new Place(segment, offset, length);
            slot.Full = null;
            slot.Unsaved = null;
        }

        /// <param name="length">Cuts the file to this length: what follows is an unfinished line. Null keeps all.</param>
        private FileStream Open(long? length)
        {
            return Retry(() =>
            {
                var stream = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
                try
                {
                    if (length != null && stream.Length > length)
                    {
                        stream.SetLength(length.Value);
                    }

                    if (stream.Length > 0)
                    {
                        // A failed write may have left a part of a line. The next record must not continue it.
                        stream.Seek(-1, SeekOrigin.End);
                        if (stream.ReadByte() != '\n')
                        {
                            stream.WriteByte((byte)'\n');
                            stream.Flush();
                        }
                    }

                    stream.Seek(0, SeekOrigin.End);
                    return stream;
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
            });
        }

        private static byte[]? TryReadBytes(Slot slot)
        {
            try
            {
                return ReadBytes(slot.Place);
            }
            catch (Exception e) when (IsStorageFailure(e))
            {
                BridgeLog.Error(
                    $"The record of request {slot.Entry.RequestId} cannot be read from the command journal {slot.Place.Segment.Path} "
                    + "and is written anew without its arguments.", e);
                return null;
            }
        }

        private static byte[] ReadBytes(Place place)
        {
            // The file is open for writing here, and reading must not get in the way of that.
            using (var stream = new FileStream(
                       place.Segment.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var bytes = new byte[place.Length];
                stream.Seek(place.Offset, SeekOrigin.Begin);
                for (var read = 0; read < bytes.Length;)
                {
                    var count = stream.Read(bytes, read, bytes.Length - read);
                    if (count == 0)
                    {
                        throw new EndOfStreamException($"The file is shorter than {place.Offset + place.Length} bytes.");
                    }

                    read += count;
                }

                return bytes;
            }
        }

        // Needs the lock.
        private byte[] Serialize(Record record)
        {
            record.UndoableFrom = _undoableFrom > 0 ? _undoableFrom : (long?)null;
            record.RestoredFrom = _restoredFrom > 0 ? _restoredFrom : (long?)null;
            using (var stream = new MemoryStream())
            {
                JournalJson.Write(stream, record);
                stream.WriteByte((byte)'\n');
                return stream.ToArray();
            }
        }

        private static T Retry<T>(Func<T> action)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return action();
                }
                catch (Exception e) when (attempt < Attempts && (e is IOException || e is UnauthorizedAccessException))
                {
                    Thread.Sleep(PauseMs);
                }
            }
        }

        private static ResultMessage WithoutImages(ResultMessage result)
        {
            if (result.Images == null || result.Images.Count == 0)
            {
                return result;
            }

            var copy = Copy(result);
            // What is left tells that there was an image and of which type.
            copy.Images = result.Images.Select(i => new ImageData { MimeType = i.MimeType, Base64 = "" }).ToList();
            return copy;
        }

        // A tool hides them itself. This is for the one that has forgotten it: the answer to the sender is gone, the journal stays on the disk.
        private static ResultMessage WithoutSecrets(ResultMessage result)
        {
            var dirty = result.Data != null && HasSecrets(result.Data);
            if (!dirty && !HasSecrets(result.Error?.Message) && !HasSecrets(result.Error?.Hint))
            {
                return result;
            }

            var copy = Copy(result);
            copy.Data = dirty ? HideSecrets(result.Data!) : result.Data;
            copy.Error = result.Error == null ? null : new ErrorInfo
            {
                Code = result.Error.Code, Message = Secrets.Hide(result.Error.Message), Hint = result.Error.Hint == null ? null : Secrets.Hide(result.Error.Hint)
            };
            return copy;
        }

        private static bool HasSecrets(JToken value)
        {
            return value is JContainer container ? container.Descendants().OfType<JValue>().Any(v => HasSecrets(v.Value as string)) : HasSecrets((value as JValue)?.Value as string);
        }

        private static bool HasSecrets(string? text)
        {
            return text != null && Secrets.Hide(text) != text;
        }

        private static ResultMessage WithoutData(ResultMessage result, int bytes)
        {
            var copy = Copy(result);
            copy.Data = new JObject { ["notKept"] = $"The result took about {bytes} bytes, too much for the journal." };
            return copy;
        }

        private static ResultMessage Copy(ResultMessage result)
        {
            return new ResultMessage
            {
                RequestId = result.RequestId,
                Ok = result.Ok,
                Data = result.Data,
                Images = result.Images,
                Error = result.Error,
                PlayMode = result.PlayMode,
                Persistent = result.Persistent,
                DryRun = result.DryRun
            };
        }

        /// <summary>One of the two files. The object stays the same when the file is renamed.</summary>
        private sealed class Segment
        {
            public Segment(string path)
            {
                Path = path;
            }

            public string Path { get; set; }
        }

        /// <summary>Where a line is.</summary>
        private sealed class Place
        {
            public Place(Segment segment, long offset, int length)
            {
                Segment = segment;
                Offset = offset;
                Length = length;
            }

            public Segment Segment { get; }

            public long Offset { get; }

            public int Length { get; }
        }

        private sealed class Slot
        {
            public Slot(JournalEntry entry)
            {
                Entry = entry;
            }

            public JournalEntry Entry { get; set; }

            /// <summary>The newest line of the command. The command is known as long as the file with this line exists.</summary>
            public Place Place { get; set; } = null!;

            /// <summary>The line in the previous file that this one is a copy of. The copy may be without the result.</summary>
            public Place? Full { get; set; }

            /// <summary>The newest line with what the agent sent; null when no file has it.</summary>
            public Place? Args { get; set; }

            /// <summary>The answer that could not be written.</summary>
            public ResultMessage? Unsaved { get; set; }
        }

        /// <summary>What is read when the journal is opened.</summary>
        private class Line : JournalEntry
        {
            /// <summary>The value of the journal when the line was written; null for 0.</summary>
            [JsonProperty(Order = 1)]
            public long? UndoableFrom { get; set; }

            /// <summary>The same for the commands before a restored checkpoint.</summary>
            [JsonProperty(Order = 1)]
            public long? RestoredFrom { get; set; }

            /// <summary>What the agent sent. Read only to see that it is there: it does not stay in memory.</summary>
            [JsonProperty(Order = 2)]
            public JObject? Args { get; set; }
        }

        /// <summary>A line of the file. The part declared here does not stay in memory.</summary>
        private sealed class Record : Line
        {
            // Not a list written by hand: a property that is forgotten there would be lost in the file.
            private static readonly PropertyInfo[] Known =
                typeof(JournalEntry).GetProperties().Where(p => p.CanWrite).ToArray();

            // For the reader of the file.
            public Record()
            {
            }

            public Record(JournalEntry entry)
            {
                foreach (var property in Known)
                {
                    property.SetValue(this, property.GetValue(entry));
                }
            }

            [JsonProperty(Order = 1)]
            public string? Completion { get; set; }

            [JsonProperty(Order = 1)]
            public DateTime? Deadline { get; set; }

            [JsonProperty(Order = 2)]
            public ResultMessage? Result { get; set; }
        }
    }
}
