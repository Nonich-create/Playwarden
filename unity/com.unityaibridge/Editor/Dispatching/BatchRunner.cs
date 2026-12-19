#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Editor.BuiltinTools;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;

namespace UnityAiBridge.Editor.Dispatching
{
    /// <summary>One call inside of a batch, as the agent gives it.</summary>
    internal sealed class BatchStep
    {
        [JsonRequired]
        [ToolParam("Name of the tool, such as create_game_object.")]
        public string Tool { get; set; } = "";

        [ToolParam("Arguments of the tool. A value may be the result of an earlier step: \"$steps[0].id\".")]
        public JObject? Args { get; set; }
    }

    /// <summary>What has become of one step.</summary>
    internal sealed class StepAnswer
    {
        public bool Ok { get; set; }

        /// <summary>What the tool has returned. Left out for a step whose changes were reverted: what it names does not exist.</summary>
        public JToken? Data { get; set; }

        public ErrorInfo? Error { get; set; }

        /// <summary>The place of the picture of this step among the pictures of the answer, from 0.</summary>
        public int? Image { get; set; }

        public string? Note { get; set; }
    }

    internal sealed class BatchAnswer
    {
        /// <summary>In the order of the steps. A batch that has stopped gives only those that have run.</summary>
        public List<StepAnswer> Steps { get; set; } = new List<StepAnswer>();

        /// <summary>How many steps were not run; null for none.</summary>
        public int? NotRun { get; set; }

        /// <summary>Everything that the steps had changed is reverted.</summary>
        public bool RolledBack { get; set; }

        /// <summary>Files that a failed step has changed and that are not reverted.</summary>
        public IReadOnlyList<string> RemainingFiles { get; set; } = Array.Empty<string>();
    }

    /// <summary>
    /// Runs the steps of a batch inside of the command that asked for it: one request id, one step of Undo, one record of the history.
    /// The dispatcher makes one for every command and reverts the whole batch when <see cref="Run"/> throws. Main thread only.
    /// </summary>
    /// <remarks>
    /// Every step gets what a command of its own would get: the check of the access and of the mode, its own context with the name and
    /// the level of its tool, its own prefab contents. All steps run without giving the main thread back, so nobody else changes
    /// anything between them. Each changing step has an Undo group of its own until the batch ends: a failed step can be reverted alone,
    /// and Unity drops only the group of a step that has changed a prefab, because the contents are unloaded after it.
    /// </remarks>
    internal sealed class BatchRunner : IDisposable
    {
        public const string ToolName = "execute_batch";
        public const int MaxSteps = 50;
        public const int MaxPictures = 8;

        // Together with the data they have to fit into one message.
        private const int MaxPictureBytes = 12 * 1024 * 1024;

        private readonly string _requestId;
        private readonly bool _dryRun;
        private readonly int? _group;
        private readonly ToolInvoker _invoker;
        private readonly FileBackupService _files;
        private readonly CancellationToken _token;
        private readonly OpenStep _open;
        private readonly Action<AccessLevel> _addLevel;
        private readonly Action<float, string?> _progress;

        private readonly List<StepAnswer> _answers = new List<StepAnswer>();
        private readonly List<ToolDefinition> _tools = new List<ToolDefinition>();
        private readonly List<byte[]> _pictures = new List<byte[]>();
        private readonly HashSet<string> _filesOfFailed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<int> _withFiles = new HashSet<int>();
        private int _pictureBytes;
        private int _count;
        private int? _clearedUndo;
        private StepContext? _current;

        /// <param name="tool">The tool of the step.</param>
        /// <param name="progress">From 0 to 1 within the step.</param>
        public delegate StepContext OpenStep(ToolDefinition tool, Action<float, string?> progress);

        /// <param name="group">The Undo group of the command; null when it has none.</param>
        /// <param name="open">Makes the context for a step.</param>
        /// <param name="addLevel">Notes a level that the batch has used: an undo needs it too.</param>
        public BatchRunner(
            string requestId, bool dryRun, int? group, ToolInvoker invoker, FileBackupService files, CancellationToken token,
            OpenStep open, Action<AccessLevel> addLevel, Action<float, string?> progress)
        {
            _requestId = requestId;
            _dryRun = dryRun;
            _group = group;
            _invoker = invoker;
            _files = files;
            _token = token;
            _open = open;
            _addLevel = addLevel;
            _progress = progress;
        }

        /// <summary>At least one step was begun, so there is something to tell about the steps.</summary>
        public bool HasRun => _answers.Count > 0;

        /// <summary>A step has cleared the Undo history of Unity, so the rollback does not reach what was changed before it.</summary>
        public bool UndoCleared => _clearedUndo != null;

        /// <summary>A step has changed something that stays when Play Mode ends, such as a file.</summary>
        public bool OutlivesPlayMode => _tools.Any(t => t.Access != AccessLevel.ReadOnly && !(t.Access == AccessLevel.SceneWrite && t.UsesUndo));

        /// <summary>Checks all steps, then runs them.</summary>
        /// <param name="stopOnError">True: the first failure ends the batch with an exception, and the dispatcher reverts everything.</param>
        /// <exception cref="ToolException">A step cannot be run, or has failed and the batch stops at it.</exception>
        /// <exception cref="OperationCanceledException">The agent has cancelled the batch.</exception>
        public ToolResult Run(IReadOnlyList<BatchStep> steps, bool stopOnError)
        {
            if (_group == null)
            {
                throw new InvalidOperationException("A batch needs an Undo group.");
            }

            CheckAll(steps);
            _count = steps.Count;
            for (var i = 0; i < steps.Count; i++)
            {
                // Also with stopOnError off: the user has stopped the agents, and nothing more is done. The stop first,
                // because it cancels the command too, and the agent should read why.
                _invoker.CheckNotStopped();
                _token.ThrowIfCancellationRequested();
                var error = RunStep(steps[i], i);
                if (error != null && stopOnError)
                {
                    throw new ToolException(error.Code, $"{NameOf(i, steps[i].Tool)} failed: {error.Message}", error.Hint);
                }
            }

            // Asked for while the last step was running.
            _invoker.CheckNotStopped();
            _token.ThrowIfCancellationRequested();
            var answer = new BatchAnswer { Steps = _answers, RolledBack = _dryRun, RemainingFiles = FilesLeftByFailed() };
            return ToolResult.Several(answer, _pictures);
        }

        /// <summary>What the agent is told about a batch that has stopped.</summary>
        /// <param name="rolledBack">The dispatcher has reverted what Undo and the file copies cover.</param>
        public BatchAnswer DescribeStop(bool rolledBack)
        {
            var reverted = rolledBack && _clearedUndo == null;
            for (var i = 0; i < _answers.Count; i++)
            {
                if (reverted && _answers[i].Ok && _tools[i].Access != AccessLevel.ReadOnly)
                {
                    _answers[i].Data = null;
                }

                // Pictures come only with a success.
                _answers[i].Image = null;
            }

            return new BatchAnswer
            {
                Steps = _answers,
                NotRun = _count > _answers.Count ? _count - _answers.Count : (int?)null,
                RolledBack = reverted && !NotCovered().Any(),
                RemainingFiles = ChangedFiles()
            };
        }

        /// <summary>The end of the message about a batch that has stopped.</summary>
        /// <param name="rolledBack">The dispatcher has reverted what Undo and the file copies cover. Otherwise it has told itself what is left.</param>
        /// <param name="replaced">Copies of files with the work of others that the rollback has replaced.</param>
        public string TellStop(bool rolledBack, IReadOnlyList<ReplacedFile> replaced)
        {
            var text = "";
            if (_clearedUndo != null)
            {
                text += $" {NameOf(_clearedUndo.Value, _tools[_clearedUndo.Value].Name)} has cleared the Undo history of Unity, so what the steps up to it have changed in scenes stays.";
            }
            else if (rolledBack && _tools.Any(t => t.Access != AccessLevel.ReadOnly))
            {
                text += " The batch was stopped, and what its steps had changed is reverted.";
            }

            var notCovered = NotCovered().Select(i => NameOf(i, _tools[i].Name)).ToList();
            if (notCovered.Count > 0)
            {
                text += $" Undo does not cover the work of {string.Join(", ", notCovered)}: what was changed in the editor itself may have stayed.";
            }

            if (replaced.Count > 0)
            {
                text += " Files that may hold the work of the user are back to what they were before the batch, and what was saved into them is kept in: "
                        + string.Join(", ", replaced.Select(r => $"{r.KeptIn} ({r.Path})")) + ".";
            }

            return text;
        }

        /// <summary>Unloads the prefab contents of a step that was interrupted. Never throws.</summary>
        public void Dispose()
        {
            _current?.Prefabs.Dispose();
            _current = null;
        }

        // ----- before the first step -----

        private void CheckAll(IReadOnlyList<BatchStep> steps)
        {
            if (steps == null || steps.Count == 0 || steps.Count > MaxSteps)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"A batch has from 1 to {MaxSteps} steps, got {steps?.Count ?? 0}. Nothing was changed.",
                    steps?.Count > MaxSteps ? "Split it into several batches. The ids from the answer of one can be used in the next." : "Give at least one step.");
            }

            var problems = new List<(string Text, ToolException Error)>();
            var withoutDryRun = new List<string>();
            for (var i = 0; i < steps.Count; i++)
            {
                try
                {
                    var tool = CheckOne(steps[i], i);
                    if (_dryRun && !tool.SupportsDryRun && tool.Access != AccessLevel.ReadOnly)
                    {
                        withoutDryRun.Add(tool.Name);
                    }
                }
                catch (ToolException e)
                {
                    problems.Add(($"{NameOf(i, steps[i]?.Tool)}: {e.Message}", e));
                }
            }

            if (problems.Count > 0)
            {
                var hints = problems.Select(p => p.Error.Hint).Where(h => h != null).Distinct().ToList();
                throw new ToolException(
                    problems[0].Error.Code,
                    $"The batch was not started, nothing was changed. {string.Join(" ", problems.Select(p => p.Text))}",
                    hints.Count > 0 ? string.Join(" ", hints) : null);
            }

            if (withoutDryRun.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"A dry run of this batch is not possible, because these tools do not support it: {string.Join(", ", withoutDryRun.Distinct())}. Nothing was changed.",
                    "Leave them out, or run the batch without dryRun: when a step fails, the batch is rolled back.");
            }
        }

        private ToolDefinition CheckOne(BatchStep step, int index)
        {
            if (step == null || string.IsNullOrEmpty(step.Tool))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "'tool' is missing.", "Every step is an object with 'tool' and 'args'.");
            }

            if (step.Tool == ToolName)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "A batch cannot be a step of a batch.", "Put its steps into this one.");
            }

            if (step.Tool == CodeTools.ServerTool)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{CodeTools.ServerTool}' is not allowed in a batch.", "Call it on its own, so that the user can see each run of C# code.");
            }

            var tool = _invoker.Find(step.Tool);
            if (tool.Destructive)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{tool.Name}' can destroy data and is not allowed in a batch.",
                    "Call destructive tools on their own, so that the user can see each of these calls.");
            }

            if (!tool.AllowInBatch || tool.IsAsync)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{tool.Name}' is not allowed in a batch: it may go on after its call has returned, or needs a command of its own.",
                    "Call such tools on their own, before or after the batch.");
            }

            ToolInvoker.CheckMode(tool, EditorApplication.isPlaying);
            StepReferences.Check(step.Args, index);
            if (StepReferences.HasAny(step.Args))
            {
                // The values are not known yet; what can be wrong without them is found now.
                ArgumentBinder.CheckShape(tool, step.Args, StepReferences.IsReference);
            }
            else
            {
                ArgumentBinder.Bind(tool, step.Args);
            }

            return tool;
        }

        // ----- one step -----

        // Null when it has succeeded.
        private ErrorInfo? RunStep(BatchStep step, int index)
        {
            var tool = _invoker.Find(step.Tool);
            var changes = tool.Access != AccessLevel.ReadOnly;
            var answer = new StepAnswer();
            _tools.Add(tool);
            _answers.Add(answer);
            if (changes)
            {
                _addLevel(tool.Access);
            }

            _progress((float)index / _count, NameOf(index, tool.Name));
            var context = _open(tool, (value, text) => _progress(
                (index + Math.Min(Math.Max(value, 0), 1)) / _count, NameOf(index, tool.Name) + (text != null ? ": " + text : "")));
            _current = context;
            var group = changes ? OpenGroup() : (int?)null;
            var mayClearUndo = changes && !tool.UsesUndo && UndoStack.HasStepsSince(_group!.Value);
            try
            {
                var args = StepReferences.Resolve(step.Args, _answers.Take(index).Select(a => (a.Ok, a.Data)).ToList());
                // The access once more: the user may have turned the tool off since the batch was sent.
                var call = _invoker.Prepare(tool.Name, args);
                // A tool that may wait is refused before, so this one is done.
                var result = _invoker.InvokeAsync(call, context.Context).GetAwaiter().GetResult();
                if (result.Completion != null)
                {
                    StopCompletion(tool.Name, _requestId, result.Completion);
                    throw new ToolException(
                        ToolErrorCodes.ToolFailed,
                        $"'{tool.Name}' goes on after its call has returned, and a batch cannot wait for it. It was told to stop.",
                        "Call it on its own. Its author should declare it with AllowInBatch = false.");
                }

                var data = result.Data == null ? null : ToolJson.ToToken(result.Data);
                // So that the next steps find what is new in the prefab.
                context.Prefabs.Save();
                context.Prefabs.Dispose();
                Undo.FlushUndoRecordObjects();
                answer.Ok = true;
                answer.Data = data;
                AddPicture(answer, result.Png);
                if (context.Paths.Count > 0)
                {
                    _withFiles.Add(index);
                }

                context.Succeed();
            }
            catch (Exception e)
            {
                if (group != null)
                {
                    // Before the contents of a prefab are unloaded: the steps back work on them.
                    Undo.FlushUndoRecordObjects();
                    Undo.RevertAllDownToGroup(group.Value);
                }

                context.Prefabs.Dispose();
                _filesOfFailed.UnionWith(context.Paths);
                answer.Error = ResultMessages.Describe(_requestId, tool.Name, e, _token);
                BridgeLog.Trace($"Request {_requestId}: {NameOf(index, tool.Name)} of {_count} failed: {answer.Error.Code}.");
                if (answer.Error.Code == ErrorCodes.Cancelled)
                {
                    // Not a failure of the step: the whole batch is to stop.
                    throw new OperationCanceledException(_token);
                }
            }
            finally
            {
                _current = null;
                // Also when the step was cancelled and the batch ends here: the answer must not tell that everything is reverted.
                if (mayClearUndo && !UndoStack.HasStepsSince(_group!.Value))
                {
                    _clearedUndo = index;
                }
            }

            return answer.Error;
        }

        // The name is that of the batch: a step that stays alone on the stack must be found as its work.
        private static int OpenGroup()
        {
            Undo.IncrementCurrentGroup();
            Undo.SetCurrentGroupName(UndoScope.NamePrefix + ToolName);
            return Undo.GetCurrentGroup();
        }

        private void AddPicture(StepAnswer answer, byte[]? png)
        {
            if (png == null)
            {
                return;
            }

            if (_pictures.Count >= MaxPictures || _pictureBytes + png.Length > MaxPictureBytes)
            {
                answer.Note = $"The picture is left out: a batch returns at most {MaxPictures} pictures, and {MaxPictureBytes / 1024 / 1024} MB of them.";
                return;
            }

            answer.Image = _pictures.Count;
            _pictures.Add(png);
            _pictureBytes += png.Length;
        }

        /// <summary>Tells an operation that nobody will wait for to stop. Never throws.</summary>
        public static void StopCompletion(string tool, string requestId, PendingCompletion completion)
        {
            try
            {
                ((IResumableCompletion)Activator.CreateInstance(completion.Type)).Cancel((JObject)ToolJson.ToToken(completion.State));
            }
            catch (Exception e)
            {
                BridgeLog.Error($"Tool '{tool}' could not stop the operation that it has begun, request {requestId}.", e);
            }
        }

        // ----- the answer -----

        // Steps that have done something which neither Undo nor the copies of files bring back. A tool without Undo that has reported
        // files has done its work in them.
        private IEnumerable<int> NotCovered()
        {
            return Enumerable.Range(0, _tools.Count)
                .Where(i => _answers[i].Ok && _tools[i].Access != AccessLevel.ReadOnly && !_tools[i].UsesUndo && !_withFiles.Contains(i));
        }

        private IReadOnlyList<string> FilesLeftByFailed()
        {
            return _filesOfFailed.Count == 0 ? Array.Empty<string>() : (IReadOnlyList<string>)ChangedFiles().Where(IsOfFailed).ToList();
        }

        // A step may have reported a folder as a whole.
        private bool IsOfFailed(string path)
        {
            return _filesOfFailed.Any(f => path.Equals(f, StringComparison.OrdinalIgnoreCase) || path.StartsWith(f + "/", StringComparison.OrdinalIgnoreCase));
        }

        private IReadOnlyList<string> ChangedFiles()
        {
            try
            {
                return _dryRun ? Array.Empty<string>() : (IReadOnlyList<string>)_files.DescribeChanges(_requestId).Select(c => c.Path).ToList();
            }
            catch (IOException e)
            {
                BridgeLog.Error($"The files that the batch has changed cannot be listed, request {_requestId}.", e);
                return _filesOfFailed.ToList();
            }
        }

        private static string NameOf(int index, string? tool)
        {
            return string.IsNullOrEmpty(tool) ? $"steps[{index}]" : $"steps[{index}] ('{tool}')";
        }
    }

    /// <summary>The file journal of the command, which also notes the files that one step has reported.</summary>
    internal sealed class StepFiles : IFileJournal
    {
        private readonly IFileJournal _journal;
        private readonly Func<string, string> _normalize;
        private readonly List<string> _paths = new List<string>();

        /// <param name="normalize">Makes a path relative to the project.</param>
        public StepFiles(IFileJournal journal, Func<string, string> normalize)
        {
            _journal = journal;
            _normalize = normalize;
        }

        public IReadOnlyCollection<string> Paths => _paths;

        public void Backup(string path)
        {
            _journal.Backup(path);
            _paths.Add(_normalize(path));
        }

        public void RegisterCreated(string path)
        {
            _journal.RegisterCreated(path);
            _paths.Add(_normalize(path));
        }

        public void RegisterCopy(string source, string destination)
        {
            _journal.RegisterCopy(source, destination);
            _paths.Add(_normalize(destination));
        }

        public void KeepOnUndo(string path)
        {
            _journal.KeepOnUndo(path);
        }
    }

    /// <summary>What one step works with.</summary>
    internal sealed class StepContext
    {
        private readonly List<(string Target, string? Before, string? After)> _reports;
        private readonly Action<string, string?, string?> _report;

        /// <param name="reports">What the step has told the history; it gets there only when the step succeeds.</param>
        public StepContext(
            ToolContext context, PrefabScope prefabs, IReadOnlyCollection<string> paths,
            List<(string Target, string? Before, string? After)> reports, Action<string, string?, string?> report)
        {
            Context = context;
            Prefabs = prefabs;
            Paths = paths;
            _reports = reports;
            _report = report;
        }

        public ToolContext Context { get; }

        public PrefabScope Prefabs { get; }

        /// <summary>The files that the step has reported, relative to the project.</summary>
        public IReadOnlyCollection<string> Paths { get; }

        public void Succeed()
        {
            foreach (var (target, before, after) in _reports)
            {
                _report(target, before, after);
            }
        }
    }
}
