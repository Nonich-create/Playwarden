#nullable enable

using System.Collections.Generic;
using UnityAiBridge.Editor.Dispatching;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Editor.BuiltinTools
{
    /// <summary>Several calls in one command. It needs the inside of the bridge and therefore lives in its assembly.</summary>
    internal static class BatchTools
    {
        // Destructive, although no destructive tool is let in: the client sees one call of this tool, and not which tools it runs.
        // Without the mark a client that asks before some of those tools would be led past its question.
        [BridgeTool(
            BatchRunner.ToolName,
            "Runs up to 50 tool calls as one command: one step of Undo, one record in the history, one requestId for undo_operation. "
            + "Use it for many small changes that belong together. A value in 'args' may come from the result of an earlier step: \"$steps[0].id\", as the whole string. "
            + "It can change whatever its steps can, also assets and scripts: every step needs the access level and the switches of its own tool, "
            + "and all of them are checked before the first step runs. Not allowed as a step: tools that are destructive (they delete, or open and close scenes), tools that wait "
            + "(such as recompile, enter_play_mode, attach_script, input, clicks, and pictures of the game or of UI documents), create_checkpoint, execute_csharp, and another batch. "
            + "The answer has 'steps' in their order, each with 'ok' and 'data' or 'error'. "
            + "When a step fails, the batch stops, and the changes of objects and files are reverted ('rolledBack'); 'remainingFiles' lists files that are not back.",
            Category = "Editor", Destructive = true, SupportsDryRun = true)]
        public static ToolResult ExecuteBatch(
            ToolContext context,
            [ToolParam("The calls in their order, from 1 to 50.")] List<BatchStep> steps,
            [ToolParam("False: goes on after a failed step and reverts nothing but the objects that this step has changed; its files are in 'remainingFiles'.")] bool stopOnError = true)
        {
            return ((BatchRunner)context.Host!).Run(steps, stopOnError);
        }
    }
}
