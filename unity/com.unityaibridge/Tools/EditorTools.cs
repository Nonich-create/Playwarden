#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    public sealed class CompilationStatus
    {
        /// <summary>A compilation is going on; the rest is about the one before it.</summary>
        public bool Compiling { get; set; }

        /// <summary>The scripts compile. False: the editor works with the code from before the errors.</summary>
        public bool Succeeded { get; set; }

        /// <summary>True: no script has changed, and nothing was compiled.</summary>
        public bool? UpToDate { get; set; }

        /// <summary>Local time. Null when nothing was compiled since the editor was started.</summary>
        public string? LastCompiled { get; set; }

        public int ErrorCount { get; set; }

        public int WarningCount { get; set; }

        /// <summary>The number of issues of the asked kinds.</summary>
        public int Total { get; set; }

        public string? NextCursor { get; set; }

        public List<CompilerIssue> Issues { get; set; } = new List<CompilerIssue>();
    }

    public sealed class PlayModeStatus
    {
        public bool Playing { get; set; }

        public bool Paused { get; set; }

        /// <summary>False: the editor was in this mode already.</summary>
        public bool Changed { get; set; }

        /// <summary>What the agent has to know about the game, such as why it stands still.</summary>
        public string? Note { get; set; }
    }

    /// <summary>Compilation and Play Mode.</summary>
    public static class EditorTools
    {
        private const string Category = "Editor";
        private const int MaxErrorsInMessage = 20;

        // Big projects take minutes. The answer of the call does not wait that long: the server gives up sooner,
        // and the agent asks for the outcome with get_operation.
        private static readonly TimeSpan CompilationTimeout = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan PlayModeTimeout = TimeSpan.FromMinutes(10);

        [BridgeTool(
            "get_compilation_status",
            "Whether the scripts of the project compile, and the errors and warnings of the last compilation. "
            + "It does not look for changed files: after a change of scripts call recompile instead.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static CompilationStatus GetCompilationStatus(
            [ToolParam("True: give warnings too, after the errors.")] bool includeWarnings = false,
            [ToolParam("The most issues to return, up to 500.")] int limit = Paging.DefaultLimit,
            [ToolParam("The nextCursor of the previous answer, to get the next part.")] string? cursor = null)
        {
            return Describe(CompilationLog.Last, includeWarnings, Paging.Parse(limit, cursor));
        }

        [BridgeTool(
            "recompile",
            "Imports files changed on the disk, compiles the scripts and waits until the new code works in the editor. "
            + "Call it after every change of C# files. Gives the compile errors, or upToDate when there was nothing to compile. "
            + "New components and new tools of the project can be used after it. The rest of the errors is in get_compilation_status.",
            Category = Category, Access = AccessLevel.ScriptWrite, Modes = ToolModes.Edit, UsesUndo = false, AllowInBatch = false)]
        public static ToolResult Recompile()
        {
            var number = CompilationLog.Last?.Number ?? 0;
            AssetDatabase.Refresh();
            if (!EditorApplication.isCompiling && (CompilationLog.Last?.Number ?? 0) == number)
            {
                if (!EditorUtility.scriptCompilationFailed)
                {
                    var status = Describe(CompilationLog.Last, false, Paging.Parse(Paging.DefaultLimit, null));
                    status.UpToDate = true;
                    return ToolResult.Ok(status);
                }

                if (CompilationLog.Last?.ErrorCount > 0)
                {
                    // Still the same errors: Unity does not compile again until a file changes.
                    return ToolResult.Ok(Describe(CompilationLog.Last, false, Paging.Parse(Paging.DefaultLimit, null)));
                }

                CompilationPipeline.RequestScriptCompilation();
            }

            return ToolResult.CompleteWhen<RecompileCompletion>(
                new { Number = number, Domain = CompilationLog.DomainId }, CompilationTimeout);
        }

        [BridgeTool(
            "enter_play_mode",
            "Starts the game in the editor and waits until it runs. Refused with the list of errors when scripts do not compile. "
            + "When the answer says paused, nothing moves in the game, and the note tells why. "
            + "What is changed in the scene in Play Mode is lost when it ends.",
            Category = Category, UsesUndo = false, AllowInBatch = false)]
        public static ToolResult EnterPlayMode()
        {
            if (EditorApplication.isPlaying)
            {
                var kept = PlayMode.KeepRunning();
                var status = PlayMode.Describe(false);
                if (kept)
                {
                    status.Note = "The game was set to stand still without the focus. It now runs in the background until it ends."
                                  + (status.Note != null ? " " + status.Note : "");
                }

                return ToolResult.Ok(status);
            }

            // Unity leaves Prefab Mode when the game starts, if a component of the prefab runs in the editor too.
            PrefabMode.RequireSaved("the start of the game may close it");

            // Without focus the editor does not notice changed files, and the game would run with the old code.
            AssetDatabase.Refresh();
            if (EditorApplication.isCompiling)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    "Scripts have changed and are being compiled. The game is not started.",
                    "Call recompile, which waits for the end of the compilation, then enter_play_mode again.");
            }

            if (EditorUtility.scriptCompilationFailed)
            {
                throw RefusePlay(CompilationLog.Last);
            }

            PlayMode.RunInBackground();
            EditorApplication.EnterPlaymode();
            return ToolResult.CompleteWhen<PlayModeCompletion>(new { Play = true, RequestedAt = DateTime.UtcNow.Ticks }, PlayModeTimeout);
        }

        [BridgeTool(
            "exit_play_mode",
            "Stops the game and waits until the scene is back in its state from before Play Mode.",
            Category = Category, UsesUndo = false, AllowInBatch = false)]
        public static ToolResult ExitPlayMode()
        {
            if (!EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode)
            {
                return ToolResult.Ok(PlayMode.Describe(false));
            }

            EditorApplication.ExitPlaymode();
            return ToolResult.CompleteWhen<PlayModeCompletion>(new { Play = false, RequestedAt = DateTime.UtcNow.Ticks }, PlayModeTimeout);
        }

        internal static CompilationStatus Describe(CompilationRecord? last, bool includeWarnings, PageRequest page)
        {
            var issues = last == null
                ? new List<CompilerIssue>()
                : last.Issues.Where(i => i.IsError || includeWarnings).ToList();
            return new CompilationStatus
            {
                Compiling = EditorApplication.isCompiling,
                Succeeded = !EditorUtility.scriptCompilationFailed,
                LastCompiled = last?.Finished.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                ErrorCount = last?.ErrorCount ?? 0,
                WarningCount = last?.WarningCount ?? 0,
                Total = issues.Count,
                Issues = Paging.Slice(issues, page, out var next),
                NextCursor = next
            };
        }

        internal static ToolException RefusePlay(CompilationRecord? last)
        {
            return RefuseErrors("The game cannot be started", last);
        }

        /// <param name="what">What cannot be done, such as "The game cannot be started".</param>
        /// <param name="last">The compilation with the errors; null when they are not known.</param>
        internal static ToolException RefuseErrors(string what, CompilationRecord? last)
        {
            var errors = last == null ? new List<CompilerIssue>() : last.Issues.Where(i => i.IsError).ToList();
            var list = string.Join("\n", errors.Take(MaxErrorsInMessage)
                .Select(e => e.File != null ? $"{e.File}({e.Line},{e.Column}): {e.Message}" : e.Message));
            var count = last?.ErrorCount ?? 0;
            return new ToolException(
                ToolErrorCodes.WrongEditorState,
                what + ": the scripts do not compile."
                + (count > 0 ? $" {count} errors:\n{list}" : "")
                + (count > MaxErrorsInMessage ? $"\n... and {count - MaxErrorsInMessage} more, see get_compilation_status." : ""),
                count > 0 ? "Fix the errors and call recompile." : "Call recompile to get the errors.");
        }
    }

    /// <summary>Waits until the new code is loaded or the compilation has failed.</summary>
    internal sealed class RecompileCompletion : IResumableCompletion
    {
        // Between the end of a compilation and the reload, and between a request and its start, the editor looks idle.
        private static readonly TimeSpan IdleLimit = TimeSpan.FromSeconds(10);

        public bool TryComplete(ToolContext ctx, JObject state, out ToolResult? result)
        {
            result = null;
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
            {
                state.Remove("idleSince");
                return false;
            }

            var last = CompilationLog.Last;
            var compiled = last != null && last.Number > (int)state["number"]!;
            var reloaded = (string?)state["domain"] != CompilationLog.DomainId;
            if (reloaded || (compiled && last!.ErrorCount > 0) || (compiled && IsIdleTooLong(state)))
            {
                // In the last case Unity has found the new assemblies equal to the old ones and loads nothing.
                result = ToolResult.Ok(EditorTools.Describe(last, false, Paging.Parse(Paging.DefaultLimit, null)));
                return true;
            }

            if (IsIdleTooLong(state))
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    "The compilation did not start, or it was stopped.",
                    "Read the console with get_console_logs.");
            }

            return false;
        }

        public void Cancel(JObject state)
        {
            // Unity cannot stop a compilation. It goes on, and nobody waits for it.
        }

        private static bool IsIdleTooLong(JObject state)
        {
            var now = DateTime.UtcNow;
            if (state["idleSince"] == null)
            {
                state["idleSince"] = now.Ticks;
            }

            return now.Ticks - (long)state["idleSince"]! > IdleLimit.Ticks;
        }
    }

    /// <summary>Waits until the editor has changed its mode.</summary>
    internal sealed class PlayModeCompletion : IResumableCompletion
    {
        // The change starts in the update after the request.
        private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(5);

        public bool TryComplete(ToolContext ctx, JObject state, out ToolResult? result)
        {
            var isPlaying = EditorApplication.isPlaying;
            var changing = EditorApplication.isPlayingOrWillChangePlaymode != isPlaying;
            bool done;
            if ((bool)state["play"]!)
            {
                // After the first frame the Start methods have run, and their errors are in the console.
                done = isPlaying && !changing && (Time.frameCount > 1 || EditorApplication.isPaused);
                if (!isPlaying && !changing && !EditorApplication.isCompiling
                    && DateTime.UtcNow.Ticks - (long)state["requestedAt"]! > StartLimit.Ticks)
                {
                    PlayMode.ForgetBackground();
                    throw new ToolException(
                        ToolErrorCodes.ToolFailed,
                        "Unity did not start the game, or the game was stopped at once.",
                        "Read the reason with get_console_logs.");
                }
            }
            else
            {
                done = !isPlaying && !changing;
            }

            result = done ? ToolResult.Ok(PlayMode.Describe(true)) : null;
            return done;
        }

        public void Cancel(JObject state)
        {
            if ((bool)state["play"]!)
            {
                PlayMode.ForgetBackground();
                EditorApplication.ExitPlaymode();
            }
        }
    }
}
