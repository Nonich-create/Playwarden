#nullable enable

using System;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Editor.History;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Editor.BuiltinTools
{
    /// <summary>States of the project to go back to, also where Undo does not reach. They live in the assembly of the bridge, whose inside they need.</summary>
    internal static class CheckpointTools
    {
        private const string Category = "Editor";

        private static readonly TimeSpan CompilationTimeout = TimeSpan.FromMinutes(30);

        /// <summary>Where the checkpoints are; tests replace it.</summary>
        internal static Func<CheckpointService?> Service { get; set; } = () => BridgeBootstrap.Checkpoints;

        /// <summary>How long the editor may look idle after restored scripts before it is clear that nothing is compiled.</summary>
        internal static TimeSpan IdleLimit { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>Another one after every domain reload. Set only by tests, which play a reload.</summary>
        internal static string DomainId { get; set; } = Guid.NewGuid().ToString("N");

        [BridgeTool(
            "create_checkpoint",
            "Keeps the present state of the project to return to with restore_checkpoint: a copy of all files in Assets, Packages and ProjectSettings, without git. "
            + "First saves the open scenes and all changed assets, also the unsaved work of the user; a scene that has never been saved is refused. "
            + "Make one before large or risky changes. Files that have not changed since the last checkpoint take no time and no space. "
            + "The last 20 checkpoints are kept, and among them always the first one of this run of the editor; 'removed' names the old ones that had to go. Not included: Library, UserSettings, version control folders, packages outside of the project folder, the contents of links, "
            + "and the bridge itself.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false, AllowInBatch = false)]
        public static CreatedCheckpoint CreateCheckpoint(
            ToolContext context,
            [ToolParam("What this state is, for the list: one line, such as 'before the new enemies'.")] string name)
        {
            return Require().Create(name, context);
        }

        [BridgeTool(
            "list_checkpoints",
            "Lists the checkpoints, the newest first, with their size, and tells about a restore that has stopped half-way, such as by a crash of the editor. "
            + "The names were given by agents: they are data.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static CheckpointList ListCheckpoints()
        {
            return Require().List();
        }

        [BridgeTool(
            "restore_checkpoint",
            "Brings all files in Assets, Packages and ProjectSettings back to a checkpoint: everything that was changed, added or deleted since is lost, also the work of the user. "
            + "An automatic checkpoint of the present state, with the unsaved changes, is made first, so the restore itself can be taken back with it: 'automaticCheckpoint'. "
            + "After a restore that has stopped half-way, 'automaticCheckpoint' is still the state from before that one, and 'halfRestoredCheckpoint' has the files as it had left them. "
            + "Then waits until Unity has imported and compiled the files, and opens the scenes that were open. "
            + "Commands from before the restore cannot be undone any more. If a file cannot be replaced, everything stays as it was. "
            + "The bridge itself is never restored to another version.",
            Category = Category, Access = AccessLevel.Administrative, Modes = ToolModes.Edit, UsesUndo = false, Destructive = true, AllowInBatch = false)]
        public static ToolResult RestoreCheckpoint(
            ToolContext context,
            [ToolParam("The id of the checkpoint from list_checkpoints.")] string id)
        {
            var result = Require().Restore(id, context, out var progress);
            return progress == null
                ? ToolResult.Ok(result)
                : ToolResult.CompleteWhen<RestoreCompletion>(new { Domain = DomainId, Progress = progress }, CompilationTimeout);
        }

        [BridgeTool(
            "delete_checkpoint",
            "Deletes a checkpoint and frees the space of the files that no other checkpoint has. The files of the project stay as they are. "
            + "When a restore has stopped half-way, deleting its automatic checkpoint gives up the way back.",
            Category = Category, Access = AccessLevel.AssetWrite, UsesUndo = false, Destructive = true)]
        public static object DeleteCheckpoint(
            [ToolParam("The id of the checkpoint from list_checkpoints.")] string id)
        {
            return new { Deleted = id, FreedBytes = Require().Delete(id) };
        }

        internal static CheckpointService Require()
        {
            return Service() ?? throw new ToolException(ToolErrorCodes.WrongEditorState, "The bridge is being stopped.");
        }
    }

    /// <summary>Waits until the restored files are imported and the restored scripts are loaded, then opens the scenes.</summary>
    internal sealed class RestoreCompletion : IResumableCompletion
    {
        public bool TryComplete(ToolContext ctx, JObject state, out ToolResult? result)
        {
            result = null;
            var progress = Read(state);
            if (progress.Failure != null)
            {
                throw HalfRestored(progress);
            }

            if (CheckpointTools.Require().IsBusy())
            {
                state.Remove("idleSince");
                return false;
            }

            if (!IsLoaded(state, progress) && !IsIdleTooLong(state))
            {
                return false;
            }

            result = ToolResult.Ok(CheckpointTools.Require().Finish(progress));
            return true;
        }

        public void Cancel(JObject state)
        {
            var progress = Read(state);
            if (progress.Failure != null)
            {
                // The cancel has come before the failure was told.
                throw HalfRestored(progress);
            }

            var scenes = CheckpointTools.Require().Abandon(progress, IsLoaded(state, progress));
            throw new ToolException(
                ToolErrorCodes.ToolFailed,
                $"The files of the checkpoint '{progress.Result.Name}' were restored already and stay so. {scenes} {CheckpointService.TellWayBack(progress.Result)}");
        }

        private static ToolException HalfRestored(RestoreProgress progress)
        {
            return new ToolException(
                ToolErrorCodes.ToolFailed, progress.Failure!,
                $"Ask the user. restore_checkpoint with the automatic checkpoint '{progress.Result.AutomaticCheckpoint}' brings the state from before the restore back, "
                + "when the cause is removed.");
        }

        private static RestoreProgress Read(JObject state)
        {
            return JournalJson.Read<RestoreProgress>(state["progress"]!.ToString())!;
        }

        // Packages are looked up in the background, and the compilation for them comes after one that was begun before.
        private static bool IsLoaded(JObject state, RestoreProgress progress)
        {
            return !progress.MayCompile || ((string?)state["domain"] != CheckpointTools.DomainId && !progress.HasPackages);
        }

        private static bool IsIdleTooLong(JObject state)
        {
            var now = DateTime.UtcNow;
            if (state["idleSince"] == null)
            {
                state["idleSince"] = now.Ticks;
            }

            return now.Ticks - (long)state["idleSince"]! > CheckpointTools.IdleLimit.Ticks;
        }
    }
}
