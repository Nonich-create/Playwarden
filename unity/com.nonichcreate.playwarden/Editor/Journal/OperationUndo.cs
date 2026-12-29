#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Playwarden.Editor.Objects;
using Playwarden.Editor.Security;
using Playwarden.Sdk;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Playwarden.Editor.Journal
{
    /// <summary>What was reverted.</summary>
    internal sealed class UndoReport
    {
        /// <summary>The commands, the newest first.</summary>
        public List<UndoneOperation> Undone { get; set; } = new List<UndoneOperation>();

        /// <summary>Changes of the user or of other scripts that were reverted along with the commands.</summary>
        public List<string>? OtherChanges { get; set; }

        /// <summary>Files that are back to their state before the commands.</summary>
        public List<string>? RestoredFiles { get; set; }

        /// <summary>Copies of the work of others that was in the restored files: written after the commands, or saved by them together with their own.</summary>
        public List<ReplacedFile>? ReplacedFiles { get; set; }

        /// <summary>What the caller should know although everything is reverted.</summary>
        public List<string>? Notes { get; set; }

        /// <summary>What could not be reverted.</summary>
        public List<string>? Problems { get; set; }
    }

    internal sealed class UndoneOperation
    {
        public string RequestId { get; set; } = "";

        public string Tool { get; set; } = "";
    }

    /// <summary>
    /// Reverts a command together with everything that was done after it: Unity has one linear Undo stack,
    /// and the files follow it in the reverse order of the commands. Main thread only.
    /// </summary>
    internal sealed class OperationUndo
    {
        private const int MaxListed = 20;

        // Clicking an object is a step on the stack too. Reverting it loses no work.
        private static readonly Regex SelectionStep = new Regex("^(Select |Deselect |Selection Change|Clear Selection)");

        private readonly CommandJournal _journal;
        private readonly FileBackupService _files;
        private readonly AccessPolicy? _policy;
        private readonly Func<IReadOnlyList<UndoStep>?> _readSteps;

        /// <param name="policy">
        /// For an agent: files are restored only when the user still allows the commands that have changed them. Null for the user, whom the levels
        /// do not limit.
        /// </param>
        /// <param name="readSteps">Reads the Undo stack; by default <see cref="UndoStack.Read"/>.</param>
        public OperationUndo(
            CommandJournal journal, FileBackupService files, AccessPolicy? policy, Func<IReadOnlyList<UndoStep>?>? readSteps = null)
        {
            _journal = journal;
            _files = files;
            _policy = policy;
            _readSteps = readSteps ?? UndoStack.Read;
        }

        /// <summary>
        /// The command has changed something that <see cref="Revert"/> would bring back, or may have done so when
        /// the Undo stack cannot be read. It need not be finished.
        /// </summary>
        /// <exception cref="IOException">The list of its files cannot be read.</exception>
        public static bool HasChanges(CommandJournal journal, FileBackupService files, string requestId)
        {
            // A copy made before a change that did not happen is not a change.
            return Collect(journal, files, requestId, UndoStack.Read(), out _)[0].HasSteps || files.HasChanged(requestId);
        }

        /// <param name="includeLater">Also revert what was done after the command.</param>
        /// <param name="isPlaying">The editor is in Play Mode.</param>
        /// <exception cref="ToolException">Nothing was reverted.</exception>
        public UndoReport Revert(string requestId, bool includeLater, bool isPlaying)
        {
            var entry = Find(requestId, isPlaying);
            var steps = _readSteps();
            var all = Collect(_journal, _files, requestId, steps, out var others);

            var target = all[0];
            if (!target.HasChanges)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    // Without an Undo group the tool may have changed what stays, such as the saves of the game.
                    entry.PlayMode && !isPlaying && entry.UndoGroup != null
                        ? $"There is nothing to undo: '{entry.Tool}' was called in Play Mode, and its changes were lost when Play Mode ended."
                        : $"There is nothing to undo: '{entry.Tool}' changed nothing that can be reverted, or it was already undone in the editor.");
            }

            var later = all.Skip(1).Where(o => o.HasChanges).ToList();
            var unfinished = later.FirstOrDefault(o => !o.Entry.IsFinished);
            if (unfinished != null)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"'{unfinished.Entry.Tool}' was started later and is not finished, request {unfinished.Entry.RequestId}. Nothing was undone.",
                    "Wait for it with get_operation, or stop it with cancel_operation.");
            }

            var earlier = IsEarlier(_journal, entry);
            var mixed = earlier ? later.FirstOrDefault(o => o.HasSteps) : null;
            if (mixed != null)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"'{mixed.Entry.Tool}' has changed the same files later, and objects too, request {mixed.Entry.RequestId}. Nothing was undone.",
                    "Undo that command first, then repeat undo_operation for this one.");
            }

            var newestFirst = Enumerable.Reverse(later).Append(target).ToList();
            DemandAccess(newestFirst);
            RequireNoUnsavedPrefab(newestFirst);
            OpenUiDocuments.RequireSaved(newestFirst.SelectMany(o => o.Files), "Unity would ask the user which version to keep", "Nothing was undone.");
            var unsaved = FindUnsaved(newestFirst);
            if (includeLater)
            {
                SaveUnsaved(unsaved);
            }

            // Before the first change: a later change of a file is nowhere else.
            var (changedFiles, unrecorded, addedFiles) = _files.FindLaterChanges(newestFirst.Select(o => o.Entry.RequestId));

            // A command that has changed only files still has its place among the steps.
            var from = earlier ? null : entry.UndoGroup ?? later.Select(o => o.Entry.UndoGroup).FirstOrDefault(g => g != null);
            others = from == null ? new List<UndoStep>() : others.Where(s => s.Group > from && !SelectionStep.IsMatch(s.Name)).ToList();
            var mayHaveOthers = steps == null && from != null && Undo.GetCurrentGroup() > from + 1;
            if (!includeLater && (later.Count > 0 || others.Count > 0 || mayHaveOthers || changedFiles.Count > 0 || addedFiles.Count > 0 || unsaved.Count > 0))
            {
                throw RefuseLater(entry, later, others, mayHaveOthers, changedFiles, addedFiles, unsaved);
            }

            if (from != null)
            {
                Undo.RevertAllDownToGroup(from.Value);
            }

            var report = new UndoReport { OtherChanges = others.Count > 0 ? others.Select(s => s.Name).ToList() : null };
            if (unrecorded.Count > 0)
            {
                (report.Notes ??= new List<string>()).Add(
                    "It is not known whether these files were changed after the commands, because their state was not recorded: "
                    + $"{Shorten(unrecorded)}. Whatever was replaced in them is kept, see replacedFiles.");
            }

            RestoreFiles(newestFirst, report);
            BridgeLog.Trace($"Request {requestId} ('{entry.Tool}') is undone, Undo group {from?.ToString() ?? "none"}: "
                            + $"{report.Undone.Count} commands, {others.Count} other changes, {report.RestoredFiles?.Count ?? 0} files, "
                            + $"{report.ReplacedFiles?.Count ?? 0} later versions kept, "
                            + $"{report.Problems?.Count ?? 0} problems.");
            return report;
        }

        private static bool IsEarlier(CommandJournal journal, JournalEntry entry)
        {
            return entry.EditorSessionId != journal.EditorSessionId;
        }

        // The command and everything after it that is not undone, the oldest first. "others" gets the steps of the user
        // and of other scripts. For a command from before the last start of the editor, which has only files, only those count that have changed
        // the same files, whenever it was.
        private static List<Operation> Collect(
            CommandJournal journal, FileBackupService files, string requestId, IReadOnlyList<UndoStep>? steps, out List<UndoStep> others)
        {
            var entries = journal.Entries;
            var index = IndexOf(entries, requestId);
            var earlier = IsEarlier(journal, entries[index]);
            var operations = entries.Skip(index)
                .Where(e => !e.Undone && (earlier || !IsEarlier(journal, e)))
                .Select(e => new Operation(e, files.GetChanges(e.RequestId).Select(c => c.Path).ToList()))
                .ToList();
            if (earlier)
            {
                operations = operations.Where(o => o.Entry.RequestId == requestId || o.SharesFilesWith(operations[0])).ToList();
            }

            others = Assign(steps, operations);
            return operations;
        }

        // The undo writes the same files as the commands, so an agent needs the same permission.
        private void DemandAccess(IEnumerable<Operation> operations)
        {
            if (_policy == null)
            {
                return;
            }
            foreach (var operation in operations.Where(o => o.HasFiles))
            {
                var entry = operation.Entry;
                // An older version did not record the level. This is the lowest one that is for files.
                var levels = (entry.Demanded ?? Array.Empty<AccessLevel>()).Prepend(entry.Access ?? AccessLevel.AssetWrite);
                foreach (var level in levels.Where(l => !_policy.IsLevelEnabled(l)))
                {
                    throw new ToolException(
                        ToolErrorCodes.AccessDenied,
                        $"The files changed by '{entry.Tool}' (request {entry.RequestId}) cannot be restored: "
                        + $"the access level '{level}' is turned off. Nothing was undone.",
                        $"Only the user can turn it on: Unity Preferences > Playwarden > {level}.");
                }
            }
        }

        // Unity would ask the user in a modal window whether to load the restored file.
        private static void RequireNoUnsavedPrefab(IEnumerable<Operation> operations)
        {
            var open = operations.SelectMany(o => o.Files).FirstOrDefault(PrefabScope.HasUnsavedStage);
            if (open != null)
            {
                throw new ToolException(
                    ToolErrorCodes.SceneDirty,
                    $"'{open}' is open in Prefab Mode with unsaved changes and cannot be restored. Nothing was undone.",
                    "Ask the user to save or to discard them.");
            }
        }

        // Assets that somebody has changed in the editor after the commands, without saving. The files do not show it, and Unity drops
        // such a change when the file is replaced. A command saves what it changes, so this is the work of somebody else.
        private static List<string> FindUnsaved(IEnumerable<Operation> operations)
        {
            var files = new HashSet<string>(
                operations.SelectMany(o => o.Files).Where(f => !f.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase);
            return files.Count == 0
                ? new List<string>()
                : Resources.FindObjectsOfTypeAll<Object>().Where(o => EditorUtility.IsPersistent(o) && EditorUtility.IsDirty(o))
                    .Select(o => (Object: o, Path: AssetDatabase.GetAssetPath(o)))
                    // What an importer has made cannot be saved at all.
                    .Where(a => files.Contains(a.Path)
                                && (AssetDatabase.IsNativeAsset(a.Object) || a.Path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)))
                    .Select(a => a.Path).Distinct().ToList();
        }

        // Into the files, where the undo finds them as a later change and keeps a copy.
        private static void SaveUnsaved(List<string> paths)
        {
            foreach (var path in paths)
            {
                AssetDatabase.SaveAssetIfDirty(new GUID(AssetDatabase.AssetPathToGUID(path)));
                if (AssetDatabase.LoadAllAssetsAtPath(path).Any(o => o != null && EditorUtility.IsDirty(o)))
                {
                    throw new ToolException(
                        ToolErrorCodes.WrongEditorState,
                        $"'{path}' has changes made in the editor that are not saved, and Unity did not save them now, so no copy of them can be kept. Nothing was undone.",
                        "Version control or a script of the project may have refused the save. Ask the user to save or to discard these changes.");
                }
            }

            if (paths.Count > 0)
            {
                BridgeLog.Trace($"Changes that were not saved are written before the undo, to keep a copy of them: {Shorten(paths)}.");
            }
        }

        // The command, when it is one that can be undone at all.
        private JournalEntry Find(string requestId, bool isPlaying)
        {
            if (!_journal.TryGet(requestId, out var entry))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The editor has not executed a command with the id '{requestId}', or its record is too old and deleted.",
                    "Give the requestId from the answer of the command.");
            }

            if (IsEarlier(_journal, entry) && !CommandJournal.OutlivesTheEditor(entry))
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"'{entry.Tool}' was executed before the editor was started again, and Unity keeps no Undo history between its starts.",
                    "Change the objects back with other commands.");
            }

            if (!entry.IsFinished)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"'{entry.Tool}' is not finished.",
                    "Wait for it with get_operation, or stop it with cancel_operation.");
            }

            if (entry.Undone || entry.RolledBack)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    entry.DryRun == true ? $"There is nothing to undo: '{entry.Tool}' was a dry run, and what it did was reverted at once."
                        : entry.Undone ? $"'{entry.Tool}' is already undone."
                        : $"'{entry.Tool}' failed, and what it had recorded was reverted at once.");
            }

            if (_journal.IsBehindRestore(entry))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{entry.Tool}' cannot be undone: a checkpoint was restored after it or by it, and the files of the project were replaced as a whole.",
                    "list_checkpoints shows the states that can be restored, also the one from right before that restore.");
            }

            if (!_journal.CanUndo(entry))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{entry.Tool}' is too old to be undone: the records of some commands after it are deleted, and their changes would be passed over.",
                    "Change the objects back with other commands.");
            }

            if (isPlaying && !entry.PlayMode)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"'{entry.Tool}' was called in Edit Mode and cannot be undone in Play Mode: leaving Play Mode would bring its changes back.",
                    "Call exit_play_mode first.");
            }

            return entry;
        }

        // Gives every step on the stack to the command that has made it. Returns the steps of others.
        private static List<UndoStep> Assign(IReadOnlyList<UndoStep>? steps, List<Operation> operations)
        {
            var others = new List<UndoStep>();
            if (steps == null)
            {
                // Without the stack: whatever had a group may have changed something.
                foreach (var operation in operations)
                {
                    operation.HasSteps = operation.Entry.UndoGroup != null;
                }

                return others;
            }

            foreach (var step in steps)
            {
                // A long operation gets a group for every attempt to finish it, and the journal knows only the first one.
                var owner = operations.FirstOrDefault(o => o.Entry.UndoGroup == step.Group)
                            ?? operations.LastOrDefault(o => o.Entry.UndoGroup < step.Group && step.Name == UndoScope.NamePrefix + o.Entry.Tool);
                if (owner != null)
                {
                    owner.HasSteps = true;
                }
                else
                {
                    others.Add(step);
                }
            }

            return others;
        }

        private static ToolException RefuseLater(
            JournalEntry entry, List<Operation> later, List<UndoStep> others, bool mayHaveOthers, List<string> changedFiles, List<string> addedFiles,
            List<string> unsaved)
        {
            var list = later.Select(o => $"{o.Entry.Tool} (request {o.Entry.RequestId})")
                .Concat(others.Select(s => $"'{s.Name}' (made in the editor, not by a command)"))
                .ToList();
            var text = "";
            if (list.Count > 0)
            {
                text += $" Later changes, {list.Count} in all, would be undone too: {Shorten(list)}.";
            }
            else if (mayHaveOthers)
            {
                text += " Something was changed in the editor after it, and this version of Unity does not tell what.";
            }

            if (changedFiles.Count > 0)
            {
                text += " These files were changed after the commands by somebody else, such as the user, an IDE or git, "
                        + $"and would be replaced or deleted: {Shorten(changedFiles)}.";
            }

            if (addedFiles.Count > 0)
            {
                text += " Folders created by the commands hold files of somebody else, such as the user, an IDE or git. "
                        + $"These files and their folders would stay: {Shorten(addedFiles)}.";
            }

            if (unsaved.Count > 0)
            {
                text += " These assets were changed in the editor after the commands, such as by the user, and are not saved; "
                        + $"the changes would be lost: {Shorten(unsaved)}.";
            }

            return new ToolException(
                ToolErrorCodes.InvalidArguments,
                $"'{entry.Tool}' is not the last change.{text} Nothing was undone.",
                "Changes are undone only in the reverse order. Repeat with includeLater: true if all of this may be lost"
                + (others.Count > 0 || changedFiles.Count > 0 || addedFiles.Count > 0 || unsaved.Count > 0 ? "; ask the user first, because some of it may be the user's work." : ".")
                + (changedFiles.Count > 0 || unsaved.Count > 0 ? " The present content of the files is copied then, and the answer names the copies." : ""));
        }

        private static string Shorten(List<string> list)
        {
            return string.Join(", ", list.Take(MaxListed)) + (list.Count > MaxListed ? $" and {list.Count - MaxListed} more" : "");
        }

        private void RestoreFiles(List<Operation> newestFirst, UndoReport report)
        {
            var replaced = new List<ReplacedFile>();
            var left = new List<string>();
            var failed = new List<Operation>();
            foreach (var operation in newestFirst)
            {
                var entry = operation.Entry;
                var obstacle = failed.FirstOrDefault(operation.SharesFilesWith);
                if (obstacle != null)
                {
                    // Its files would be overwritten when the newer command is restored at the next attempt.
                    failed.Add(operation);
                    (report.Problems ??= new List<string>()).Add(
                        $"{entry.Tool} (request {entry.RequestId}): its files are not restored, because "
                        + $"{obstacle.Entry.Tool} (request {obstacle.Entry.RequestId}) has changed the same ones and has to be restored before it. "
                        + "Repeat undo_operation for this request with includeLater: true.");
                    continue;
                }

                try
                {
                    var restored = _files.Restore(entry.RequestId, replaced, left);
                    if (restored.Count > 0)
                    {
                        (report.RestoredFiles ??= new List<string>()).AddRange(restored.Except(report.RestoredFiles));
                    }
                }
                catch (Exception e)
                {
                    // Whatever it is: the rest has to be reverted, and the caller has to learn what is left.
                    // The copies are kept and the command is not marked, so it can be undone again.
                    failed.Add(operation);
                    BridgeLog.Error($"Files of '{entry.Tool}' were not restored, request {entry.RequestId}.", e);
                    (report.Problems ??= new List<string>()).Add($"{entry.Tool} (request {entry.RequestId}): {e.Message}");
                    continue;
                }

                report.Undone.Add(new UndoneOperation { RequestId = entry.RequestId, Tool = entry.Tool });
            }

            // Only now: a record may rotate the journal, which forgets old commands together with their copies.
            // The oldest first, because it is the next to be forgotten.
            foreach (var operation in Enumerable.Reverse(report.Undone))
            {
                _journal.MarkUndone(operation.RequestId);
            }

            if (replaced.Count > 0)
            {
                report.ReplacedFiles = replaced;
            }

            var open = report.RestoredFiles == null ? new List<string>() : _files.FindOpen(report.RestoredFiles);
            if (open.Count > 0)
            {
                // The command may have saved one scene over the file of another, and Unity does not give a scene its old path back.
                (report.Notes ??= new List<string>()).Add(
                    $"These files are restored, but the scenes that are open from them stay as they are: {Shorten(open)}. "
                    + "Saving such a scene writes over the restored file. If the file is to be kept, save the scene with another path.");
            }

            if (left.Count > 0)
            {
                (report.Notes ??= new List<string>()).Add(
                    "These folders were created by the commands and stay, because they are not empty: "
                    + $"{Shorten(left.Distinct().ToList())}. What is in them was not made by the commands.");
            }
        }

        private static int IndexOf(IReadOnlyList<JournalEntry> entries, string requestId)
        {
            for (var i = 0; i < entries.Count; i++)
            {
                if (entries[i].RequestId == requestId)
                {
                    return i;
                }
            }

            throw new InvalidOperationException($"Request {requestId} is not in the journal.");
        }

        private sealed class Operation
        {
            private readonly List<string> _files;

            public Operation(JournalEntry entry, List<string> files)
            {
                Entry = entry;
                _files = files;
            }

            public JournalEntry Entry { get; }

            public bool HasFiles => _files.Count > 0;

            public IReadOnlyList<string> Files => _files;

            /// <summary>Its changes are on the Undo stack.</summary>
            public bool HasSteps { get; set; }

            public bool HasChanges => HasSteps || HasFiles;

            /// <summary>Also when one has a folder and the other something inside of it.</summary>
            public bool SharesFilesWith(Operation other)
            {
                return _files.Any(a => other._files.Any(b => IsSameOrInside(a, b) || IsSameOrInside(b, a)));
            }

            private static bool IsSameOrInside(string path, string folder)
            {
                return path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
                       && (path.Length == folder.Length || path[folder.Length] == '/');
            }
        }
    }
}
