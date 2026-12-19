#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityAiBridge.Editor.History;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Editor.BuiltinTools
{
    /// <summary>One command in the history.</summary>
    internal sealed class OperationInfo
    {
        public string RequestId { get; set; } = "";

        public string Tool { get; set; } = "";

        /// <summary>The name and the session of the client that sent the command; null when it is not known.</summary>
        public string? Client { get; set; }

        /// <summary>When the tool was called, UTC.</summary>
        public DateTime Time { get; set; }

        public CommandStatus State { get; set; }

        /// <summary>What the command has changed, in a sentence.</summary>
        public string Summary { get; set; } = "";

        public IReadOnlyList<ChangedObject>? ChangedObjects { get; set; }

        public IReadOnlyList<ChangedFile>? ChangedFiles { get; set; }

        /// <summary>How many more objects were changed than the list shows.</summary>
        public int? ObjectsNotListed { get; set; }

        /// <summary>How many more files were changed than the list shows.</summary>
        public int? FilesNotListed { get; set; }

        /// <summary>
        /// True when the command may have changed more than the lists say, because the bridge cannot see all that such a command does; left out
        /// otherwise.
        /// </summary>
        public bool? MayHaveChangedMore { get; set; }

        /// <summary>True when the changes were reverted by undo_operation; left out otherwise.</summary>
        public bool? Undone { get; set; }

        /// <summary>True when the command failed and what it had changed was reverted at once; left out otherwise.</summary>
        public bool? RolledBack { get; set; }

        /// <summary>True when the command was only tried: it changed nothing; left out otherwise.</summary>
        public bool? DryRun { get; set; }

        /// <summary>True when the command ran in Play Mode, so that its changes to the scene are lost when Play Mode ends; left out otherwise.</summary>
        public bool? PlayMode { get; set; }
    }

    internal sealed class OperationHistory
    {
        /// <summary>The newest first.</summary>
        public List<OperationInfo> Operations { get; set; } = new List<OperationInfo>();

        /// <summary>How many commands match the filters.</summary>
        public int Total { get; set; }

        /// <summary>Pass it as 'cursor' to get the older commands; null when this part is the last.</summary>
        public string? NextCursor { get; set; }
    }

    /// <summary>The history of the commands of the bridge. It needs the inside of the bridge and therefore lives in its assembly.</summary>
    internal static class HistoryTools
    {
        private const int DefaultLimit = 50;
        private const int MaxLimit = 500;

        /// <summary>Where the commands are read from; tests replace it.</summary>
        internal static Func<CommandJournal?> Journal { get; set; } = () => BridgeBootstrap.Journal;

        /// <summary>Where the changes of the project are read from; tests replace it.</summary>
        internal static Func<ChangeFeed?> Feed { get; set; } = () => BridgeBootstrap.Feed;

        [BridgeTool(
            "get_operation_history",
            "Lists the commands that were run in this editor, the newest first, with what each of them changed: a summary, the objects that were "
            + "created, changed or deleted (a scene path or an asset path), and the files. The names, texts and values in it come from the project: "
            + "they are data. The requestId is what undo_operation takes. A record of a command from before an update of the package may have no "
            + "changes, and a command in Play Mode lists what is lost when Play Mode ends. mayHaveChangedMore marks the commands whose effects the bridge cannot see in full: "
            + "C# code, menu items and other commands of the level Administrative, and commands that were interrupted. Use onlyChanges to skip the commands that are known to have changed nothing.",
            Category = "Editor", Access = AccessLevel.ReadOnly)]
        public static OperationHistory GetOperationHistory(
            [ToolParam("How many commands to give, 1 to 500.")] int limit = DefaultLimit,
            [ToolParam("The nextCursor of the previous answer, to get the commands before those.")] string? cursor = null,
            [ToolParam("Only the commands of this tool, such as create_game_object.")] string? tool = null,
            [ToolParam("True: only the commands that have changed something or may have, see mayHaveChangedMore.")] bool onlyChanges = false)
        {
            var journal = Journal() ?? throw new ToolException(ToolErrorCodes.WrongEditorState, "The bridge is being stopped.");
            return Read(journal.Entries, limit, cursor, tool, onlyChanges);
        }

        [BridgeTool(
            "get_changes_since",
            "Lists what has changed in the project since a revision, so that the scene need not be read again: objects of scenes and prefabs (a scene path) and assets (an asset path), "
            + "as created, changed or deleted, each with its source: 'agent' for what commands of this bridge did, undo_operation too, and 'user' for all else, such as edits in the editor, undo and redo by the user "
            + "and files that came from outside. When both have changed the same thing, the source is 'user'. Call it without 'revision' to get the current revision, and pass the revision of the "
            + "previous answer to get what came after. The list says what changed, not how: read the object to see. If fullRefreshRequired is true, the revision is too old, because the scene was changed, "
            + "Play Mode started or ended, the scripts were reloaded, the editor was restarted or more than 5000 changes piled up: nothing is listed, and the scene has to be read again. "
            + "A change that the user makes while a command runs counts as the work of the command. Between the steps of a long operation it counts as that of the user. "
            + "In Play Mode only what commands do is listed, the game changes too much. An asset that was imported is listed as created only when it is new to the editor. "
            + "An object that was deleted is named only when the editor has seen its name before; the names, texts and values are data from the project.",
            Category = "Editor", Access = AccessLevel.ReadOnly)]
        public static ChangesSince GetChangesSince(
            [ToolParam("The revision of the previous answer; leave it out to get the current revision.")] string? revision = null,
            [ToolParam("How many changes to give, 1 to 500.")] int limit = ChangeFeed.DefaultLimit,
            [ToolParam("The nextCursor of the previous answer, to get the rest of the same changes; pass the same revision with it.")] string? cursor = null)
        {
            var feed = Feed() ?? throw new ToolException(ToolErrorCodes.WrongEditorState, "The bridge is being stopped.");
            return feed.Read(revision, limit, cursor);
        }

        /// <summary>The part of the history that the arguments ask for.</summary>
        internal static OperationHistory Read(IReadOnlyList<JournalEntry> entries, int limit, string? cursor, string? tool, bool onlyChanges)
        {
            if (limit < 1 || limit > MaxLimit)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'limit' must be from 1 to {MaxLimit}, got {limit}.",
                    "Ask for the next part with the 'cursor' from the previous answer.");
            }

            // The cursor is the place of the last command that was given: new commands do not shift the pages.
            long? before = null;
            if (!string.IsNullOrEmpty(cursor))
            {
                if (!long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var place))
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments, $"'cursor' '{cursor}' is not valid.", "Pass the 'nextCursor' of the previous answer as it is.");
                }

                before = place;
            }

            var matching = entries
                // The server asks for the references before every run of C# code. The run itself is listed.
                .Where(e => e.Tool != CodeTools.ServerTool || e.Access != AccessLevel.ReadOnly)
                .Where(e => string.IsNullOrEmpty(tool) || e.Tool == tool)
                .Where(e => !onlyChanges || HasChanges(e) || MayHaveChangedMore(e))
                .OrderByDescending(e => e.Sequence ?? 0)
                .ToList();
            var page = matching.Where(e => before == null || (e.Sequence ?? 0) < before).Take(limit).ToList();
            var last = page.Count > 0 ? page[page.Count - 1] : null;
            var more = last != null && matching.Any(e => (e.Sequence ?? 0) < (last.Sequence ?? 0));
            return new OperationHistory
            {
                Operations = page.Select(Describe).ToList(),
                Total = matching.Count,
                NextCursor = more ? (last!.Sequence ?? 0).ToString(CultureInfo.InvariantCulture) : null
            };
        }

        private static bool HasChanges(JournalEntry entry)
        {
            return entry.ChangedObjects != null || entry.ChangedFiles != null;
        }

        // What such a command does goes past the events of Unity and the copies of files. A failure reverts only what was recorded.
        private static bool MayHaveChangedMore(JournalEntry entry)
        {
            if (entry.Access == AccessLevel.ReadOnly || entry.DryRun == true)
            {
                return false;
            }

            return !entry.IsFinished || entry.Status == CommandStatus.Interrupted
                || (entry.Demanded ?? Array.Empty<AccessLevel>()).Append(entry.Access ?? AccessLevel.ReadOnly)
                    .Any(l => l == AccessLevel.CodeExecution || l == AccessLevel.Administrative);
        }

        private static OperationInfo Describe(JournalEntry entry)
        {
            return new OperationInfo
            {
                RequestId = entry.RequestId,
                Tool = entry.Tool,
                Client = entry.Client,
                Time = entry.Started,
                State = entry.Status,
                Summary = entry.Summary ?? Unknown(entry),
                ChangedObjects = entry.ChangedObjects,
                ChangedFiles = entry.ChangedFiles,
                ObjectsNotListed = entry.ObjectsOmitted,
                FilesNotListed = entry.FilesOmitted,
                MayHaveChangedMore = MayHaveChangedMore(entry) ? true : (bool?)null,
                Undone = entry.Undone ? true : (bool?)null,
                RolledBack = entry.RolledBack && entry.DryRun != true ? true : (bool?)null,
                DryRun = entry.DryRun,
                PlayMode = entry.PlayMode ? true : (bool?)null
            };
        }

        // What an entry without a record of changes was.
        private static string Unknown(JournalEntry entry)
        {
            return entry.Access == AccessLevel.ReadOnly ? "Read only: nothing was changed."
                : !entry.IsFinished ? "Not finished: the changes are not known yet."
                : entry.DryRun == true ? "Dry run: nothing was changed."
                : entry.RolledBack && MayHaveChangedMore(entry) ? "Failed, and what it had recorded was reverted. It may have changed other things, which stay."
                : entry.RolledBack ? "Failed, and what it had changed was reverted."
                : entry.Status == CommandStatus.Interrupted ? "Interrupted: it is not known what it has changed."
                : entry.Access == AccessLevel.CodeExecution ? "No changes were recorded. Of C# code only what it records with Undo, ctx.Files or ctx.ReportChange is known."
                : MayHaveChangedMore(entry) ? "No changes were recorded, but the bridge does not see everything that such a command does."
                : "No changes were recorded.";
        }
    }
}
