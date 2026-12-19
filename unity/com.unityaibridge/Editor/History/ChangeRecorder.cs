#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Objects;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;
using FileStates = System.Collections.Generic.IReadOnlyList<(string Path, string Change, bool IsFolder)>;

namespace UnityAiBridge.Editor.History
{
    /// <summary>
    /// Collects what a command has changed and writes it into the command journal: the objects of Undo and of the object change
    /// events, the files that the command has backed up, and what the tool has reported itself. Main thread only.
    /// </summary>
    /// <remarks>
    /// The events of Unity come once per frame, after the tool has returned, and are not tied to a command. So a record is
    /// closed only when the next event has come, or when two updates have passed without one, and the dispatcher does not start a
    /// command that changes something before that: the events of two commands would mix. Commands that only read have no record.
    /// A command that has failed and was rolled back has none either.
    /// A long operation is asked again and again whether it is done. Each of these attempts has a record of its own, which is added to what is known of
    /// the command; one that has done nothing is dropped at once. So what the user changes between two attempts is not taken for the work of the command.
    /// What is known of such an operation is kept in memory until its end, and the journal gets it at most every <see cref="WriteInterval"/>, at the
    /// end, and before the domain is unloaded: an operation may change thousands of objects at every attempt.
    /// What Unity itself does between them, such as an import, is known only for the files that the command has reported.
    /// </remarks>
    internal sealed class ChangeRecorder : IDisposable
    {
        public const int MaxObjects = 40;
        public const int MaxFiles = 40;
        public const int MaxDetails = 6;
        public const int MaxLabels = 4096;

        private const int MaxText = 80;
        private const int MaxDescendants = 200;

        // Updates after the tool has returned that the events are waited for.
        private const int GraceUpdates = 2;

        // Objects of one long operation that are remembered by name. Of more than that only the number is told, and it may be too low.
        private const int MaxTracked = 4096;

        private const string UnknownObject = "(object of an unknown name)";

        private readonly CommandJournal _journal;
        private readonly FileBackupService _files;

        // The last known paths by entity id: an object that is deleted is gone, and the event tells only its id.
        private readonly ObjectLabels _labels;

        // Operations that go on after their tools have returned, by request id.
        private readonly Dictionary<string, Known> _operations = new Dictionary<string, Known>(StringComparer.Ordinal);
        private Recording? _active;
        private bool _disposed;

        /// <param name="labels">The paths of the objects; shared with the feed of the changes, which needs the names of the deleted ones.</param>
        public ChangeRecorder(CommandJournal journal, FileBackupService files, ObjectLabels? labels = null)
        {
            _journal = journal;
            _files = files;
            _labels = labels ?? new ObjectLabels();
            Undo.postprocessModifications += OnModifications;
            ObjectChangeEvents.changesPublished += OnPublished;
        }

        /// <summary>The tool has returned and its record waits for the events of Unity.</summary>
        public bool IsClosing => _active != null && _active.Closing;

        /// <summary>A command that may change something runs, or its record waits for the events of Unity: what changes now is its work.</summary>
        public bool IsActive => _active != null;

        /// <summary>How long the changes of a long operation may be in memory only. Set only by tests.</summary>
        internal TimeSpan WriteInterval { get; set; } = TimeSpan.FromSeconds(3);

        /// <summary>The record of a command is closed, before it is written to the journal; not raised for a command that changed nothing or was reverted.</summary>
        public event Action<ChangeSet>? Closed;

        /// <summary>
        /// The name of an object that the running command has told to be deleted, and that nobody has taken yet; null when there is none.
        /// The event of Unity tells only the id of a deleted object, and the feed of the changes takes the name from here.
        /// </summary>
        internal string? TakeReportedDelete()
        {
            var names = _active?.ReportedDeleteNames;
            if (names == null || names.Count == 0)
            {
                return null;
            }

            return names.Dequeue();
        }

        /// <summary>Starts the record of a command that may change something, before its tool is called.</summary>
        /// <param name="collectObjects">False for a tool whose work Undo does not cover: its objects are not looked at.</param>
        public void Begin(string requestId, string tool, bool collectObjects)
        {
            if (_active != null)
            {
                // Not expected: the dispatcher waits for the record. Whatever is known of it is written now.
                BridgeLog.Trace($"Request {_active.RequestId} ('{_active.Tool}') still waits for the events of Unity when '{tool}' starts, its record is closed.");
                Close(_active, "when the next command started");
            }

            _active = new Recording(requestId, tool, collectObjects);
        }

        /// <summary>What a tool has told itself, see <see cref="UnityAiBridge.Sdk.ToolContext.ReportChange"/>.</summary>
        public void Report(string requestId, string target, string? before, string? after)
        {
            var recording = _active;
            if (recording == null || recording.RequestId != requestId || recording.Closing || string.IsNullOrEmpty(target))
            {
                return;
            }

            var kind = before == null && after != null ? ChangeKinds.Created
                : after == null && before != null ? ChangeKinds.Deleted
                : ChangeKinds.Changed;
            var detail = before != null && after != null ? Shorten(before) + " -> " + Shorten(after) : null;
            if (kind == ChangeKinds.Deleted)
            {
                recording.ReportedDeletes++;
                recording.ReportedDeleteNames.Enqueue(target);
            }

            Touch(recording, target, kind, detail);
        }

        /// <summary>The tool has returned and its Undo group is closed.</summary>
        /// <param name="discard">The command has failed and what it had changed was reverted: there is nothing to tell.</param>
        /// <param name="waits">Its operation goes on: the files that it has reported may come later.</param>
        public void Complete(string requestId, bool discard, bool waits = false)
        {
            var recording = _active;
            if (recording == null || recording.RequestId != requestId)
            {
                return;
            }

            recording.Closing = true;
            recording.Discarded = discard;
            recording.Waits = waits;
        }

        /// <summary>Starts the record of one attempt to finish an operation. Not while <see cref="IsActive"/>: the changes of two commands would mix.</summary>
        public void BeginAttempt(string requestId, string tool, bool collectObjects)
        {
            Begin(requestId, tool, collectObjects);
            _active!.Attempt = true;
            _active.Group = Undo.GetCurrentGroup();
        }

        /// <summary>The attempt is over. One that has done nothing leaves no record and holds nobody up.</summary>
        /// <param name="files">The files that it has reported.</param>
        /// <param name="finished">There will be no other.</param>
        /// <param name="failed">It has ended with an error; what it had recorded for Undo may be reverted.</param>
        public void EndAttempt(string requestId, IReadOnlyCollection<string> files, bool finished, bool failed)
        {
            var recording = _active;
            if (recording == null || recording.RequestId != requestId || !recording.Attempt)
            {
                return;
            }

            recording.Files = files;
            recording.Finished = finished;
            var steps = recording.CollectObjects && (UndoStack.Read()?.Any(s => s.Group > recording.Group) ?? finished);
            if (failed && recording.CollectObjects && !steps)
            {
                // The events of what was done and reverted are still to come. They are the work of the command and change nothing.
                recording.Forget();
                recording.Closing = true;
            }
            else if (steps || files.Count > 0 || recording.Order.Count > 0)
            {
                recording.Closing = true;
            }
            else
            {
                _active = null;
                if (finished)
                {
                    // Unity may have made the files that the command had reported before.
                    Close(recording, "at the end of the operation");
                }
            }
        }

        /// <summary>Call in every editor update.</summary>
        public void Tick()
        {
            var recording = _active;
            if (recording != null && recording.Closing && (recording.Published || ++recording.Updates >= GraceUpdates))
            {
                Close(recording, recording.Published ? "after the events of Unity" : $"after {GraceUpdates} updates without events");
            }

            foreach (var operation in _operations.Values)
            {
                if (operation.Unwritten && operation.SinceWrite?.Elapsed >= WriteInterval)
                {
                    Write(operation, "while the operation goes on");
                }
            }
        }

        /// <summary>
        /// The editor is about to reload scripts or to close: what is known is written now. A command that is still running
        /// has no record: the next domain will count it as interrupted.
        /// </summary>
        public void Shutdown()
        {
            if (_disposed)
            {
                _active = null;
                return;
            }

            if (_active != null)
            {
                if (_active.Closing)
                {
                    Close(_active, "before the editor stops");
                }
                else
                {
                    _active = null;
                }
            }

            foreach (var operation in _operations.Values.Where(o => o.Unwritten))
            {
                Write(operation, "before the editor stops");
            }

            Dispose();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Undo.postprocessModifications -= OnModifications;
            ObjectChangeEvents.changesPublished -= OnPublished;
        }

        /// <summary>The path or the name that stands for an object in a history.</summary>
        internal static string LabelOf(GameObject go)
        {
            return ObjectLabels.Of(go);
        }

        // ----- what Unity tells -----

        // The array goes on unchanged: this only watches.
        private UndoPropertyModification[] OnModifications(UndoPropertyModification[] modifications)
        {
            var recording = _active;
            if (recording == null || !recording.CollectObjects)
            {
                return modifications;
            }

            _labels.BeginBatch();
            try
            {
                foreach (var modification in modifications)
                {
                    var target = modification.currentValue.target;
                    if (target != null)
                    {
                        Touch(recording, target, ChangeKinds.Changed, Describe(modification));
                    }
                }
            }
            catch (Exception e)
            {
                BridgeLog.Error($"The property changes of request {recording.RequestId} ('{recording.Tool}') were not recorded.", e);
            }
            finally
            {
                _labels.EndBatch();
            }

            return modifications;
        }

        private void OnPublished(ref ObjectChangeEventStream stream)
        {
            var recording = _active;
            if (recording == null)
            {
                return;
            }

            if (recording.Closing)
            {
                recording.Published = true;
            }

            if (!recording.CollectObjects)
            {
                return;
            }

            _labels.BeginBatch();
            try
            {
                for (var i = 0; i < stream.length; i++)
                {
                    Read(recording, ref stream, i);
                }
            }
            catch (Exception e)
            {
                BridgeLog.Error($"The change events of request {recording.RequestId} ('{recording.Tool}') were not recorded.", e);
            }
            finally
            {
                _labels.EndBatch();
            }
        }

        private void Read(Recording recording, ref ObjectChangeEventStream stream, int index)
        {
            if (!ObjectChangeReader.TryRead(ref stream, index, out var change))
            {
                return;
            }

            switch (change.Kind)
            {
                case RawChangeKind.Created:
                    OnCreated(recording, change.Id);
                    break;
                case RawChangeKind.Destroyed:
                    OnDestroyed(recording, change.Id);
                    break;
                case RawChangeKind.Changed:
                    OnChanged(recording, change.Id, change.Detail);
                    break;
                case RawChangeKind.AssetCreated:
                    OnAsset(recording, change.Id, ChangeKinds.Created);
                    break;
                case RawChangeKind.AssetChanged:
                    OnAsset(recording, change.Id, ChangeKinds.Changed);
                    break;
            }
        }

        private void OnCreated(Recording recording, int id)
        {
            var go = Find(id) as GameObject;
            if (go == null)
            {
                // Created and deleted before the events came.
                recording.Vanished.Add(id);
                return;
            }

            var label = _labels.LabelOf(go);
            _labels.Remember(id, label);
            recording.Created.Add(id);
            var descendants = go.GetComponentsInChildren<Transform>(true);
            for (var i = 1; i < Math.Min(descendants.Length, MaxDescendants); i++)
            {
                _labels.Remember(descendants[i].gameObject.GetEntityId(), _labels.LabelOf(descendants[i].gameObject));
            }

            Touch(recording, label, ChangeKinds.Created, descendants.Length > 1 ? $"with {descendants.Length - 1} {(descendants.Length == 2 ? "object" : "objects")} below it" : null);
        }

        private void OnDestroyed(Recording recording, int id)
        {
            if (recording.Vanished.Remove(id))
            {
                return;
            }

            if (!_labels.TryGet(id, out var label))
            {
                recording.UnknownDeletes++;
                return;
            }

            if (recording.Created.Remove(id))
            {
                // Made and deleted by the same command: nothing is left of it.
                recording.Remove(label);
                return;
            }

            Touch(recording, label, ChangeKinds.Deleted, null);
        }

        private void OnChanged(Recording recording, int id, string? detail)
        {
            var target = Find(id);
            var go = target as GameObject ?? (target as Component)?.gameObject;
            if (go == null)
            {
                return;
            }

            var label = _labels.LabelOf(go);
            _labels.Remember(go.GetEntityId(), label);
            Touch(recording, label, ChangeKinds.Changed, detail);
        }

        private void OnAsset(Recording recording, int id, string kind)
        {
            var asset = Find(id);
            if (asset == null || asset is GameObject go && !EditorUtility.IsPersistent(go))
            {
                return;
            }

            Touch(recording, asset, kind, null);
        }

        // ----- the record -----

        private void Touch(Recording recording, Object target, string kind, string? detail)
        {
            var go = target as GameObject ?? (target as Component)?.gameObject;
            if (go != null)
            {
                int id = go.GetEntityId();
                if (!recording.Labels.TryGetValue(id, out var label))
                {
                    label = _labels.LabelOf(go);
                    recording.Labels[id] = label;
                }

                _labels.Remember(id, label);
                Touch(recording, label, kind, detail);
                return;
            }

            var path = AssetDatabase.GetAssetPath(target);
            Touch(recording, path.Length > 0 ? path : $"{target.GetType().Name} '{target.name}'", kind, detail);
        }

        private static void Touch(Recording recording, string label, string kind, string? detail)
        {
            if (!recording.ByLabel.TryGetValue(label, out var entry))
            {
                entry = new ChangedObject { Target = label, Change = kind };
                recording.ByLabel.Add(label, entry);
                recording.Order.Add(entry);
            }
            else if (kind == ChangeKinds.Deleted)
            {
                if (entry.Change == ChangeKinds.Created)
                {
                    // Made and deleted by the same command.
                    recording.Remove(label);
                    return;
                }

                entry.Change = ChangeKinds.Deleted;
                entry.Details = null;
            }
            else if (kind == ChangeKinds.Created && entry.Change == ChangeKinds.Deleted)
            {
                // Replaced by an object of the same name.
                entry.Change = ChangeKinds.Changed;
            }
            else if (kind == ChangeKinds.Created && entry.Change == ChangeKinds.Changed)
            {
                // The values of a new object were set before the event of its creation came.
                entry.Change = ChangeKinds.Created;
                entry.Details = null;
            }

            // What is set in a new object is a part of its creation.
            if (detail != null && entry.Change != ChangeKinds.Deleted && !(entry.Change == ChangeKinds.Created && kind == ChangeKinds.Changed)
                && (entry.Details?.Count ?? 0) < MaxDetails && entry.Details?.Contains(detail) != true)
            {
                (entry.Details ??= new List<string>()).Add(detail);
            }
        }

        private static Object? Find(int id)
        {
            EntityId entity = id;
            return EditorUtility.EntityIdToObject(entity);
        }

        private static string Describe(UndoPropertyModification modification)
        {
            var target = modification.currentValue.target;
            return $"{target.GetType().Name}.{modification.currentValue.propertyPath}: "
                   + $"{ValueOf(modification.previousValue)} -> {ValueOf(modification.currentValue)}";
        }

        private static string ValueOf(PropertyModification value)
        {
            return value.objectReference != null ? $"'{value.objectReference.name}'" : Shorten(value.value ?? "null");
        }

        private static string Shorten(string text)
        {
            text = text.Replace('\n', ' ').Replace('\r', ' ');
            return text.Length > MaxText ? text.Substring(0, MaxText) + "..." : text;
        }

        // ----- closing -----

        private void Close(Recording recording, string when)
        {
            if (_active == recording)
            {
                _active = null;
            }

            if (recording.Discarded)
            {
                BridgeLog.Trace($"Request {recording.RequestId} ('{recording.Tool}') was reverted: no changes are recorded.");
                return;
            }

            try
            {
                var own = OwnWork(recording, out var described);
                if (own.Files.Count + own.Objects.Count > 0)
                {
                    Closed?.Invoke(own);
                }

                var known = Join(recording);
                if (!recording.Attempt || recording.Finished || known.SinceWrite == null || known.SinceWrite.Elapsed >= WriteInterval)
                {
                    Write(known, when, described);
                }
            }
            catch (Exception e)
            {
                // A note about a command that is done: it must not break the editor.
                BridgeLog.Error($"The changes of request {recording.RequestId} ('{recording.Tool}') were not written to the command journal.", e);
            }
            finally
            {
                if (recording.Finished)
                {
                    _operations.Remove(recording.RequestId);
                }
            }
        }

        // Adds the record to what is known of its command.
        private Known Join(Recording recording)
        {
            if (!_operations.TryGetValue(recording.RequestId, out var known))
            {
                // The call itself, or the first attempt after a reload.
                known = new Known(recording.RequestId, recording.Tool);
                if (recording.Attempt)
                {
                    known.Read(_journal.TryGet(recording.RequestId, out var entry) ? entry : null);
                }

                if (recording.Attempt || recording.Waits)
                {
                    _operations.Add(recording.RequestId, known);
                }
            }

            known.AllFiles = !recording.Attempt || recording.Finished;
            known.OfAttempt = recording.Attempt;
            known.Files.UnionWith(recording.Files);
            known.UnknownDeletes += Math.Max(0, recording.UnknownDeletes - recording.ReportedDeletes);
            known.Unwritten = true;
            var beyond = 0;
            foreach (var added in recording.Order)
            {
                if (recording.Attempt && known.Objects.Order.Count >= MaxTracked && !known.Objects.ByLabel.ContainsKey(added.Target))
                {
                    beyond++;
                    continue;
                }

                foreach (var detail in added.Details?.Cast<string?>() ?? new string?[] { null })
                {
                    Touch(known.Objects, added.Target, added.Change, detail);
                }
            }

            if (beyond > 0)
            {
                known.Beyond = Math.Max(known.Beyond, known.Objects.Order.Count + beyond - MaxObjects);
            }

            return known;
        }

        private void Write(Known known, string when, FileStates? described = null)
        {
            known.Unwritten = false;
            if (known.OfAttempt)
            {
                known.SinceWrite = Stopwatch.StartNew();
            }

            try
            {
                var entry = _journal.TryGet(known.RequestId, out var found) ? found : null;
                var set = Build(known, entry, described);
                if (set == null || IsKnown(set, entry))
                {
                    return;
                }

                _journal.SetChanges(known.RequestId, set);
                BridgeLog.Trace($"Request {known.RequestId} ('{known.Tool}') changed: {set.Summary} Recorded {when}.");
            }
            catch (Exception e)
            {
                // A note about a command that is done: it must not break the editor.
                BridgeLog.Error($"The changes of request {known.RequestId} ('{known.Tool}') were not written to the command journal.", e);
            }
        }

        // What this record alone has, for those who want to know whose a change is. A file that is imported later is the work of the command too.
        // "described" is what the files of the command are now, when it was asked for: comparing a big file takes long enough to do it once.
        private ChangeSet OwnWork(Recording recording, out FileStates? described)
        {
            described = null;
            var paths = new List<string>(recording.Files);
            try
            {
                if (!recording.Attempt)
                {
                    if (recording.Waits)
                    {
                        paths.AddRange(_files.GetChanges(recording.RequestId).Select(c => c.Path));
                    }
                    else
                    {
                        described = _files.DescribeChanges(recording.RequestId);
                        paths.AddRange(described.Select(c => c.Path));
                    }
                }
            }
            catch (System.IO.IOException e)
            {
                BridgeLog.Trace($"The files of request {recording.RequestId} cannot be listed: {e.Message}");
            }

            return new ChangeSet
            {
                Objects = recording.Order.ToList(),
                Files = paths.Distinct().Select(p => new ChangedFile { Path = p, Change = ChangeKinds.Changed }).ToList()
            };
        }

        private static bool IsKnown(ChangeSet set, JournalEntry? known)
        {
            return known != null && known.Summary == set.Summary && (known.ObjectsOmitted ?? 0) == set.ObjectsOmitted && (known.FilesOmitted ?? 0) == set.FilesOmitted
                && JournalJson.ToText(known.ChangedObjects ?? Array.Empty<ChangedObject>()) == JournalJson.ToText(set.Objects)
                && JournalJson.ToText(known.ChangedFiles ?? Array.Empty<ChangedFile>()) == JournalJson.ToText(set.Files);
        }

        // "entry" is what the journal has already.
        private ChangeSet? Build(Known known, JournalEntry? entry, FileStates? described)
        {
            var files = new List<ChangedFile>();
            try
            {
                files.AddRange((described ?? _files.DescribeChanges(known.RequestId)).Select(
                    f => new ChangedFile { Path = f.IsFolder ? f.Path + "/" : f.Path, Change = f.Change }));
                if (!known.AllFiles)
                {
                    // A file that was reported and not changed yet may have been changed by the user meanwhile.
                    files.RemoveAll(f => !known.HasFile(f.Path));
                }

                known.Files.UnionWith(files.Select(f => f.Path));
            }
            catch (System.IO.IOException e)
            {
                BridgeLog.Trace($"The files of request {known.RequestId} cannot be listed: {e.Message}");
                files.AddRange(entry?.ChangedFiles ?? Array.Empty<ChangedFile>());
            }

            // An asset that is a file is told by its file.
            var filePaths = new HashSet<string>(files.Select(f => f.Path.TrimEnd('/')), StringComparer.OrdinalIgnoreCase);
            var objects = known.Objects.Order.Where(o => !filePaths.Contains(o.Target)).ToList();
            if (known.UnknownDeletes > 0)
            {
                objects.Add(new ChangedObject
                {
                    Target = UnknownObject, Change = ChangeKinds.Deleted, Count = known.UnknownDeletes > 1 ? known.UnknownDeletes : (int?)null
                });
            }

            // Nobody knows which those from before a reload were: they are taken for the same ones, as far as there are enough.
            var omitted = Math.Max(0, objects.Count - MaxObjects);
            var more = Math.Max(0, known.Beyond - omitted);
            if (objects.Count == 0 && files.Count == 0 && more == 0 && entry?.Summary == null)
            {
                return null;
            }

            return new ChangeSet
            {
                // Copies: the journal keeps them, and the operation goes on.
                Objects = objects.Take(MaxObjects).Select(Copy).ToList(),
                Files = files.Take(MaxFiles).ToList(),
                ObjectsOmitted = omitted + more,
                FilesOmitted = Math.Max(0, files.Count - MaxFiles),
                Summary = Summarize(objects, files, more)
            };
        }

        private static ChangedObject Copy(ChangedObject o)
        {
            return new ChangedObject { Target = o.Target, Change = o.Change, Details = o.Details?.ToList(), Count = o.Count };
        }

        // "more": objects from earlier of which only the number is known.
        private static string Summarize(IReadOnlyCollection<ChangedObject> objects, IReadOnlyCollection<ChangedFile> files, int more)
        {
            var parts = new List<string>();
            foreach (var kind in new[] { ChangeKinds.Created, ChangeKinds.Changed, ChangeKinds.Deleted })
            {
                var count = objects.Where(o => o.Change == kind).Sum(o => o.Count ?? 1);
                if (count > 0)
                {
                    parts.Add($"{kind} {count.ToString(CultureInfo.InvariantCulture)} {(count == 1 ? "object" : "objects")}");
                }
            }

            foreach (var kind in new[] { ChangeKinds.Created, ChangeKinds.Changed, ChangeKinds.Deleted })
            {
                var count = files.Count(f => f.Change == kind && !f.Path.EndsWith("/", StringComparison.Ordinal));
                if (count > 0)
                {
                    parts.Add($"{kind} {count.ToString(CultureInfo.InvariantCulture)} {(count == 1 ? "file" : "files")}");
                }

                count = files.Count(f => f.Change == kind && f.Path.EndsWith("/", StringComparison.Ordinal));
                if (count > 0)
                {
                    parts.Add($"{kind} {count.ToString(CultureInfo.InvariantCulture)} {(count == 1 ? "folder" : "folders")}");
                }
            }

            if (more > 0)
            {
                parts.Add($"{more.ToString(CultureInfo.InvariantCulture)} more {(more == 1 ? "object" : "objects")}");
            }

            if (parts.Count == 0)
            {
                return "Nothing is left of the changes.";
            }

            var text = string.Join(", ", parts);
            return char.ToUpperInvariant(text[0]) + text.Substring(1) + ".";
        }

        /// <summary>What is known of a command: its own record and those of all attempts to finish its operation.</summary>
        private sealed class Known
        {
            public Known(string requestId, string tool)
            {
                RequestId = requestId;
                Tool = tool;
                Objects = new Recording(requestId, tool, true);
            }

            public string RequestId { get; }

            public string Tool { get; }

            /// <summary>All of them, also those that the journal does not list, so that none is counted twice.</summary>
            public Recording Objects { get; }

            /// <summary>The files that the operation has reported or changed. A folder may end with a slash.</summary>
            public HashSet<string> Files { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            /// <summary>Every file that was reported counts, not only those of <see cref="Files"/>.</summary>
            public bool AllFiles { get; set; }

            public bool OfAttempt { get; set; }

            public int UnknownDeletes { get; set; }

            /// <summary>How many objects there are at least that the journal does not list, when not all of them are in <see cref="Objects"/>.</summary>
            public int Beyond { get; set; }

            /// <summary>The journal does not have everything.</summary>
            public bool Unwritten { get; set; }

            /// <summary>Time since an attempt was written to the journal; null before the first one.</summary>
            public Stopwatch? SinceWrite { get; set; }

            public void Read(JournalEntry? entry)
            {
                Files.UnionWith((entry?.ChangedFiles ?? Array.Empty<ChangedFile>()).Select(f => f.Path));
                Beyond = entry?.ObjectsOmitted ?? 0;
                foreach (var old in entry?.ChangedObjects ?? Array.Empty<ChangedObject>())
                {
                    if (old.Target == UnknownObject)
                    {
                        UnknownDeletes += old.Count ?? 1;
                        continue;
                    }

                    var copy = Copy(old);
                    Objects.ByLabel[copy.Target] = copy;
                    Objects.Order.Add(copy);
                }
            }

            /// <summary>The file or a folder that it is in is one of <see cref="Files"/>.</summary>
            public bool HasFile(string path)
            {
                for (var end = path.Length; end > 0; end = path.LastIndexOf('/', end - 1))
                {
                    if (Files.Contains(path.Substring(0, end)))
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        /// <summary>The record of one command.</summary>
        private sealed class Recording
        {
            public Recording(string requestId, string tool, bool collectObjects)
            {
                RequestId = requestId;
                Tool = tool;
                CollectObjects = collectObjects;
            }

            public string RequestId { get; }

            public string Tool { get; }

            public bool CollectObjects { get; private set; }

            /// <summary>One attempt to finish an operation, not the call that has started it.</summary>
            public bool Attempt { get; set; }

            /// <summary>The Undo group before the attempt.</summary>
            public int Group { get; set; }

            /// <summary>The files that the attempt has reported.</summary>
            public IReadOnlyCollection<string> Files { get; set; } = Array.Empty<string>();

            /// <summary>The operation is over.</summary>
            public bool Finished { get; set; }

            /// <summary>The call has returned, and its operation goes on.</summary>
            public bool Waits { get; set; }

            /// <summary>The tool has returned.</summary>
            public bool Closing { get; set; }

            public bool Discarded { get; set; }

            /// <summary>Events have come since the tool has returned.</summary>
            public bool Published { get; set; }

            public int Updates { get; set; }

            public Dictionary<string, ChangedObject> ByLabel { get; } = new Dictionary<string, ChangedObject>(StringComparer.Ordinal);

            public List<ChangedObject> Order { get; } = new List<ChangedObject>();

            /// <summary>Objects that the command has made, by entity id.</summary>
            public HashSet<int> Created { get; } = new HashSet<int>();

            /// <summary>Objects that were already gone when their creation was published.</summary>
            public HashSet<int> Vanished { get; } = new HashSet<int>();

            public Dictionary<int, string> Labels { get; } = new Dictionary<int, string>();

            /// <summary>The names of the deleted objects that the tool has told, which the feed of the changes has not taken yet.</summary>
            public Queue<string> ReportedDeleteNames { get; } = new Queue<string>();

            /// <summary>Deleted objects whose names are not known.</summary>
            public int UnknownDeletes { get; set; }

            /// <summary>Deleted objects that the tool has named by itself; they are some of the unknown ones.</summary>
            public int ReportedDeletes { get; set; }

            /// <summary>Its changes are reverted: nothing is told about objects, also not about those whose events are still to come.</summary>
            public void Forget()
            {
                CollectObjects = false;
                ByLabel.Clear();
                Order.Clear();
                UnknownDeletes = 0;
            }

            public void Remove(string label)
            {
                if (ByLabel.TryGetValue(label, out var entry))
                {
                    ByLabel.Remove(label);
                    Order.Remove(entry);
                }
            }
        }
    }
}
