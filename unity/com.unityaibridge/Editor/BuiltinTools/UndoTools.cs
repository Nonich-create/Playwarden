#nullable enable

using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Sdk;
using UnityEditor;

namespace UnityAiBridge.Editor.BuiltinTools
{
    /// <summary>Tools that need the inside of the bridge and therefore cannot live in the assembly of the other tools.</summary>
    internal static class UndoTools
    {
        [BridgeTool(
            "undo_operation",
            "Reverts what a command has changed, in the scene and in files, by the requestId from its answer. "
            + "Unity undoes only in the reverse order: when something was changed after the command, the answer lists it, "
            + "and includeLater reverts all of that too, also the work of the user. "
            + "Files that somebody else has changed since, and assets changed in the editor and not saved, are copied first, see replacedFiles. There is no redo: repeat the commands instead. "
            + "The scene may still count as not saved afterwards. Commands from before the last start of the editor cannot be undone, "
            + "only a change_packages that was cut off or has failed: it brings back Packages/manifest.json and Packages/packages-lock.json.",
            Category = "Editor", Destructive = true, UsesUndo = false, AllowInBatch = false)]
        public static ToolResult UndoOperation(
            [ToolParam("The requestId of the command to undo.")] string requestId,
            [ToolParam("True: also undo everything that was changed after the command.")] bool includeLater = false)
        {
            var undo = BridgeBootstrap.Undo
                       ?? throw new ToolException(ToolErrorCodes.WrongEditorState, "The bridge is being stopped.");
            var report = undo.Revert(requestId, includeLater, EditorApplication.isPlaying);
            if (report.RestoredFiles != null || report.Problems != null)
            {
                // The editor must learn about the files, and without focus it does not look by itself.
                AssetDatabase.Refresh();
            }

            return ToolResult.Ok(report);
        }
    }
}
